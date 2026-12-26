using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Test-only observation of the writer lifecycle. All requests use the production TLS framing.
sealed partial class MobileHost
{
    internal int UploadCount(bool paused)
    {
        lock (gate) return uploads.Values.Count(upload => (upload.Idle != null) == paused);
    }

    internal void ExpireUploadForCheck()
    {
        lock (gate) uploads.Values.Single().Idle!.Change(0, Timeout.Infinite);
    }
}

static class MobileUploadChecks
{
    static async Task<int> Main()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await Run(limit.Token); return 0; }
        catch (Exception failure) { Console.Error.WriteLine(failure); return 1; }
    }

    static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidOperationException(detail);
    }

    static X509Certificate2 Certificate()
    {
        using var identity = ChatIdentity.Create();
        byte[] bytes = identity.Export(X509ContentType.Pfx);
        try { return new(bytes, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    static async Task<JsonElement> Read(SslStream stream, CancellationToken token)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        int size = BinaryPrimitives.ReadInt32BigEndian(header);
        Check(size is > 0 and <= 65536, "bad response size");
        byte[] raw = new byte[size];
        await stream.ReadExactlyAsync(raw, token);
        using var frame = JsonDocument.Parse(raw);
        return frame.RootElement.Clone();
    }

    static async Task Run(CancellationToken token)
    {
        string profile = Path.GetFullPath("profile");
        using var chat = new LocalMessenger(profile, Certificate(), () => new[] { IPAddress.Loopback }, 0);
        using var peer = new LocalMessenger(Path.GetFullPath("peer"), Certificate(), () => new[] { IPAddress.Loopback }, 0);
        peer.Enable(true);
        chat.AddContact(peer.ContactCode());
        using var host = new MobileHost(Path.GetFullPath("phone"), IPAddress.Loopback,
            (_, _, _) => Task.FromResult(MobileLaunchOutcome.Forbidden), port: 0, testIdentity: Certificate(),
            openChat: (_, _) => Task.FromResult<LocalMessenger?>(chat));
        string code = host.NewInvitation();
        using var inviteInfo = JsonDocument.Parse(Convert.FromBase64String(code[(code.IndexOf(':') + 1)..]));
        string invite = inviteInfo.RootElement.GetProperty("invite").GetString()!;
        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Guid device = Guid.NewGuid();
        const int mb = 1024 * 1024;
        var body = new byte[8 * mb];
        new Random(11).NextBytes(body);
        string digest = Convert.ToHexString(SHA256.HashData(body));

        async Task<SslStream> Connect(object request)
        {
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(host.Address.Address, host.Address.Port, token);
                var stream = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
                    cert != null && ChatIdentity.Fingerprint(cert) == host.Fingerprint);
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, token);
                byte[] data = JsonSerializer.SerializeToUtf8Bytes(request);
                byte[] header = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
                await stream.WriteAsync(header, token);
                await stream.WriteAsync(data, token);
                return stream;
            }
            catch { client.Dispose(); throw; }
        }

        static string? State(JsonElement reply) => reply.GetProperty("state").GetString();
        async Task Expect(object request, string expected)
        {
            using var stream = await Connect(request);
            string? actual = State(await Read(stream, token));
            Check(actual == expected, $"expected {expected}, got {actual}");
        }
        async Task Wait(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(20, token);
        }

        await Expect(new { version = 1, kind = "begin", device, key, invite, name = "Fixture" }, "pending");
        Check(host.Approve(device, allowLaunch: false, allowChat: true), "pair approval");
        object FileRequest(Guid requestId, string? fileDigest, string text = "Снимок") =>
            new { version = 1, kind = "chat-file", device, key, requestId, fileDigest,
                fileName = "fixture.bin", length = body.Length, text, conversation = peer.Id };

        async Task<SslStream> Upload(Guid id, int expected, string? hash)
        {
            var stream = await Connect(FileRequest(id, hash));
            var reply = await Read(stream, token);
            Check(State(reply) == "upload", "expected upload, got " + State(reply));
            int position = reply.TryGetProperty("fileOffset", out var value) ? value.GetInt32() : 0;
            Check(position == expected, $"offset {position}, expected {expected}");
            return stream;
        }

        async Task Interrupt(Guid id, int currentPaused = 0)
        {
            using (var stream = await Upload(id, 0, digest))
                await stream.WriteAsync(body.AsMemory(0, mb), token);
            await Wait(() => host.UploadCount(false) == 0 && host.UploadCount(true) == currentPaused + 1);
        }

        int Blobs() => Directory.GetFiles(Path.Combine(profile, "file-attachments"), "*.blob").Length;
        var first = Guid.NewGuid();
        await Interrupt(first);
        using (var resumed = await Upload(first, mb, digest.ToLowerInvariant()))
        {
            await Expect(FileRequest(first, digest), "busy");
            await resumed.WriteAsync(body.AsMemory(mb), token);
            // The desktop commits the file, but the client never reads the acknowledgment.
            await Wait(() => chat.Profile.Attachments.Length == 1);
        }
        await Expect(FileRequest(first, digest), "queued");
        await Expect(FileRequest(first, digest, "Changed caption"), "invalid");
        var offer = chat.Profile.Attachments.Single();
        Check(offer.State == ChatFileState.Offered && offer.Outgoing && Blobs() == 1 &&
            File.ReadAllBytes(offer.Path!).SequenceEqual(body), "wrong bytes or duplicate offer");
        Console.WriteLine("8 MiB: resumed at 1 MiB, rejected concurrent writer, replayed lost receipt without a body.");

        var bad = Guid.NewGuid();
        await Expect(FileRequest(bad, "bad"), "invalid");
        using (var corrupt = await Upload(bad, 0, new string('0', 64)))
        {
            await corrupt.WriteAsync(body, token);
            Check(State(await Read(corrupt, token)) == "invalid", "digest mismatch accepted");
        }
        await Interrupt(bad);
        await Expect(FileRequest(bad, digest, "Different"), "invalid");
        Check(Blobs() == 1 && chat.Profile.Attachments.Length == 1, "failed payload retained");
        await Interrupt(bad);
        host.ExpireUploadForCheck();
        await Wait(() => Blobs() == 1);

        await Interrupt(bad);
        host.SetChatPermission(device, false);
        await Expect(FileRequest(bad, digest), "denied");
        Check(Blobs() == 1, "paused transfer survived revocation");
        host.SetChatPermission(device, true);
        using (var active = await Upload(bad, 0, digest))
        {
            await active.WriteAsync(body.AsMemory(0, mb), token);
            host.SetChatPermission(device, false);
            host.SetChatPermission(device, true);
            await Wait(() => host.UploadCount(false) == 0);
        }
        Check(Blobs() == 1 && chat.Profile.Attachments.Length == 1, "active transfer survived revocation");
        Console.WriteLine("Digest, metadata, expiry and permission checks passed.");

        using (var legacy = await Upload(Guid.NewGuid(), 0, null))
        {
            await legacy.WriteAsync(body, token);
            Check(State(await Read(legacy, token)) == "queued", "legacy upload");
        }
        for (int i = 0; i < 5; i++)
            await Interrupt(Guid.NewGuid(), Math.Min(i, 3));
        Check(Blobs() == 6, "four paused uploads should remain alongside the two queued files");
        host.Dispose();
        Check(Blobs() == 2 && chat.Profile.Attachments.Length == 2, "cleanup touched queued attachments");
        Console.WriteLine("Legacy upload, bounded staging and shutdown cleanup passed.");
    }
}
