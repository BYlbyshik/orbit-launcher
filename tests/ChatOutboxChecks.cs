using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Compiled only in the temporary Android outbox test. No production profile,
// discovery, user certificate store, microphones, shortcuts or installed apps.
static class ChatOutboxChecks
{
    const string Name = "OrbitTest.bin";
    static long interruptedAt;
    static int uploads;
    static int textAttempts;
    static Guid lastRequest;

    // The PC has already stored the text. Suppress the initial ACK and both quick retries,
    // requiring the phone to resume only when an authenticated chat read succeeds.
    internal static bool LoseReceipt(Guid request)
    {
        int attempt = Interlocked.Increment(ref textAttempts);
        if (attempt == 1) lastRequest = request;
        if (attempt <= 3) Mark("lost-reply-" + attempt);
        else Mark("reply-recovered", request == lastRequest ? "same-id" : "different-id");
        return attempt <= 3;
    }

    static X509Certificate2 Identity()
    {
        using var created = ChatIdentity.Create();
        byte[] bytes = created.Export(X509ContentType.Pfx);
        try { return new(bytes, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    static LocalMessenger Client(string name)
    {
        var client = new LocalMessenger(Path.GetFullPath(name), Identity(), () => new[] { IPAddress.Loopback }, 0);
        client.Rename(name);
        client.Enable(true);
        return client;
    }

    static void Require(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException("Android chat outbox: " + step);
    }

    static void Mark(string marker, string text = "ok") => File.WriteAllText(marker, text);

    // Check both the size accepted on the failed attempt and the actual
    // starting offset selected by the PC on the next authenticated request.
    internal static void BeginUpload(long offset)
    {
        int attempt = Interlocked.Increment(ref uploads);
        Mark("offset-" + attempt, offset.ToString());
    }

    internal static async Task Checkpoint(long position, Stream connection)
    {
        if (position < 1024 * 1024 || Interlocked.CompareExchange(ref interruptedAt, position, 0) != 0) return;
        Mark("paused", position.ToString());
        // Keep the first upload pending until a separate text has reached
        // the second local peer. Limit the wait to less than the read timeout.
        long until = Environment.TickCount64 + 17000;
        while (!File.Exists("text-arrived") && !File.Exists("cancel") && Environment.TickCount64 < until)
            await Task.Delay(50).ConfigureAwait(false);
        if (!File.Exists("text-arrived")) Mark("upload-pause-expired");
        connection.Dispose();
        throw new EndOfStreamException("Synthetic upload interruption");
    }

    internal static async Task Run()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        async Task Until(Func<bool> ready, string checkpoint)
        {
            while (!ready())
            {
                if (File.Exists("cancel") || limit.IsCancellationRequested)
                    throw new TimeoutException("Stopped at " + checkpoint);
                await Task.Delay(60);
            }
        }

        using var pc = Client("Station");
        using var peer = Client("Mira");
        pc.AddContact(peer.ContactCode());
        peer.AddContact(pc.ContactCode());
        using var host = new MobileHost("host", IPAddress.Loopback,
            (_, _, _) => Task.FromResult(MobileLaunchOutcome.Forbidden), port: 0, testIdentity: Identity(),
            openChat: (_, _) => Task.FromResult<LocalMessenger?>(pc));
        var payload = new byte[8 * 1024 * 1024];
        for (int i = 0; i < payload.Length; ++i)
            payload[i] = (byte)((i * 31 + (i >> 8) * 11 + (i >> 16) * 7) & 255);
        await File.WriteAllBytesAsync(Name, payload);
        string code = host.NewInvitation();
        int split = code.IndexOf(':') + 1;
        var config = JsonNode.Parse(Convert.FromBase64String(code[split..]))!;
        config["host"] = "10.0.2.2";
        Mark("invite-code", code[..split] + Convert.ToBase64String(Encoding.UTF8.GetBytes(config.ToJsonString())));
        await Until(() => host.Pending != null, "pending");
        var pending = host.Pending!;
        Mark("comparison", pending.Comparison);
        await Until(() => File.Exists("approve"), "comparison");
        Require(host.Approve(pending.Id, allowLaunch: false, allowChat: true), "approval");
        await Until(() => host.PhoneOnline(pending.Id), "phone online");
        Mark("paired");

        bool Received(string text) => peer.Profile.Messages.Any(m => !m.Outgoing && m.Text == text);
        await Until(() => Received("before"), "first message");
        Mark("first-text");
        if (File.Exists("voice-draft"))
        {
            await Until(() => peer.Profile.Attachments.Any(f => !f.Outgoing && f.Voice), "voice offer");
            var message = peer.Profile.Attachments.Single(f => f.Voice);
            Require(message.State == ChatFileState.Offered && message.Path == null, "voice before consent");
            peer.AcceptVoiceClip(message.Id);
            await Until(() => peer.Profile.Attachments.Any(f => f.Id == message.Id && f.State == ChatFileState.Complete),
                "voice delivery");
            var copy = peer.Profile.Attachments.Single(f => f.Voice);
            var original = pc.Profile.Attachments.Single(f => f.Voice);
            var wav = await File.ReadAllBytesAsync(copy.Path!);
            Require(VoiceClip.ValidHeader(wav, wav.Length) && VoiceClip.ValidSize(wav.Length) &&
                wav.SequenceEqual(await File.ReadAllBytesAsync(original.Path!)), "voice bytes");
            Mark("voice-received", wav.Length.ToString());
        }
        await Until(() => Received("during"), "message while uploading");
        Require(interruptedAt > 0 && uploads == 1 && !pc.Profile.Attachments.Any(f => f.Name == Name) &&
            !peer.Profile.Attachments.Any(f => f.Name == Name), "text waited for the upload");
        Mark("text-arrived");
        await Until(() => peer.Profile.Attachments.Any(f => !f.Outgoing && f.Name == Name), "file offer");
        string offset = await File.ReadAllTextAsync("offset-2");
        Require(!File.Exists("upload-pause-expired"), "text was not delivered while upload was paused");
        Require(uploads == 2 && offset == interruptedAt.ToString(), "resumed offset differs from accepted bytes");
        var offer = peer.Profile.Attachments.Single(f => f.Name == Name);
        Require(offer.State == ChatFileState.Offered && offer.Path == null && peer.FileProgress(offer.Id) == 0,
            "no payload before consent");
        string received = Path.GetFullPath("received.bin");
        peer.AcceptFile(offer.Id, received);
        await Until(() => peer.Profile.Attachments.Any(f => f.Id == offer.Id && f.State == ChatFileState.Complete),
            "delivery after consent");
        Require((await File.ReadAllBytesAsync(received)).SequenceEqual(payload), "file bytes");
        Mark("delivered", offset);
        await Until(() => Received("after"), "text after recovery");
        await Until(() => File.Exists("reply-recovered"), "text receipt after losing three replies");
        await Task.Delay(800);
        Require(textAttempts == 4 && File.ReadAllText("reply-recovered") == "same-id", "retry ID changed");
        string[] texts = { "before", "during", "after" };
        Require(pc.Profile.Messages.Where(m => m.Outgoing).Select(m => m.Text).SequenceEqual(texts) &&
            peer.Profile.Messages.Where(m => !m.Outgoing).Select(m => m.Text).SequenceEqual(texts) &&
            pc.Profile.Attachments.Count(f => f.Name == Name) == 1 &&
            peer.Profile.Attachments.Count(f => f.Name == Name) == 1 && uploads == 2,
            "duplicate submission, wrong order or extra upload");
        host.Revoke(pending.Id);
        Mark("passed");
    }
}
