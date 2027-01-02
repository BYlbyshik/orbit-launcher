using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;

namespace Orbit;

// Exercises both sides of the binary RPC boundary with disposable identities and
// staging paths. Only the final route switch uses sockets (mutual TLS on loopback).
sealed partial class LocalMessenger
{
    static void RequireFile(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException(step);
    }

    static LocalMessenger FileClient(string directory)
    {
        using var created = ChatIdentity.Create();
        byte[] bytes = created.Export(X509ContentType.Pfx);
        X509Certificate2 certificate;
        try { certificate = new(bytes, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return new LocalMessenger(Path.GetFullPath(directory), certificate, () => [IPAddress.Loopback], 0);
    }

    static async Task<int> Main(string[] args)
    {
        if (args is not ["--orbit-file-check"] ||
            !Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-files-", StringComparison.Ordinal)) return 2;
        try
        {
            typeof(Catalog).GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, Path.Combine(Environment.CurrentDirectory, "test-data"));
            using var timeout = new CancellationTokenSource(60000);
            OrbitDiagnostics.Start(Path.Combine(Environment.CurrentDirectory, "test-logs"), "messenger");
            try { await CheckFilePipe(timeout.Token); }
            finally { OrbitDiagnostics.Stop(); }
            foreach (string mode in new[] { "resume", "empty", "cancel", "bad-content", "voice", "photo", "lan" })
            {
                using var sender = FileClient(mode + "-a");
                using var recipient = FileClient(mode + "-b");
                sender.Change(p => p with { Contacts = [new ChatContact(recipient.Id, "B", [])] });
                recipient.Change(p => p with { Contacts = [new ChatContact(sender.Id, "A", [])] });
                await sender.CheckOrbitFile(recipient, mode, timeout.Token);
                File.AppendAllText("result.txt", "PASS " + mode + Environment.NewLine);
            }
            return 0;
        }
        catch (Exception ex)
        {
            File.AppendAllText("result.txt", "FAIL " + ex.GetType().Name + " " + ex.Message + Environment.NewLine);
            return 1;
        }
    }

    sealed class FileWire(Channel<byte[]> input, Channel<byte[]> output, string binding) : IOrbitChatWire
    {
        internal readonly TaskCompletionSource BlockStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string?> Binding(CancellationToken token) => Task.FromResult<string?>(binding);
        public Task<OrbitIceServer?> Ice(CancellationToken token) => Task.FromResult<OrbitIceServer?>(null);
        public async Task<byte[]?> Receive(CancellationToken token) => await input.Reader.ReadAsync(token);
        public async Task<bool> Send(byte[] packet, CancellationToken token)
        {
            if (packet.Length > 8192 && BlockStarted.TrySetResult()) await Release.Task.WaitAsync(token);
            return output.Writer.TryWrite(packet);
        }
    }

    static async Task CheckFilePipe(CancellationToken token)
    {
        using var a = FileClient("pipe-a");
        using var b = FileClient("pipe-b");
        var qa = Channel.CreateBounded<byte[]>(32);
        var qb = Channel.CreateBounded<byte[]>(32);
        string binding = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var ab = new FileWire(qa, qb, binding);
        var ba = new FileWire(qb, qa, binding);
        var left = new OrbitChatPipe(a, ab, "", "", () => { });
        var right = new OrbitChatPipe(b, ba, "", "", () => { });
        left.Start();
        right.Start();
        try
        {
            while (!a.HasOrbitRoute(b.Id) || !b.HasOrbitRoute(a.Id)) await Task.Delay(20, token);
            RequireFile(!a.LanListening && !b.LanListening, "unexpected IP route");
            var data = RandomNumberGenerator.GetBytes(OrbitFileBlock * 10 + 3);
            await File.WriteAllBytesAsync("pipe.bin", data, token);
            await a.OfferFile(b.Id, "pipe.bin", token);
            while (!b.Profile.Attachments.Any()) await Task.Delay(25, token);
            var offer = b.Profile.Attachments.Single();
            RequireFile(offer.State == ChatFileState.Offered && offer.Path == null && !ab.BlockStarted.Task.IsCompleted,
                "unauthorized body before consent");
            b.AcceptFile(offer.Id, Path.GetFullPath("pipe.out"));
            await ab.BlockStarted.Task.WaitAsync(token);
            RequireFile(await a.Send(b.Id, "during file", token) && b.Profile.Messages.Single().Text == "during file" &&
                !File.Exists("pipe.out"), "message stalled behind upload");
            ab.Release.TrySetResult();
            while (a.Profile.Attachments.Single().State != ChatFileState.Complete) await Task.Delay(40, token);
            RequireFile(b.Profile.Attachments.Single().State == ChatFileState.Complete &&
                data.SequenceEqual(File.ReadAllBytes("pipe.out")), "native file integrity");
            CheckTransferDiagnostics("during file","pipe.bin","pipe.out",a.Id,b.Id,binding,
                offer.Id.ToString("N"),offer.Id.ToString(),offer.Digest,Environment.CurrentDirectory);
            File.AppendAllText("result.txt", "PASS native OrbitChatPipe with concurrent text, no LAN" + Environment.NewLine);
        }
        finally
        {
            ab.Release.TrySetResult();
            left.Stop();
            right.Stop();
            while (!left.Finished || !right.Finished) await Task.Delay(10, token);
        }
    }

    static void CheckTransferDiagnostics(params string[] secrets)
    {
        string path = Path.GetFullPath("diagnostics.zip");
        RequireFile(OrbitDiagnostics.Current!.Export(path) > 0, "missing diagnostic records");
        using var archive = ZipFile.OpenRead(path);
        RequireFile(archive.Entries.Count == 2, "unexpected file in diagnostic archive");
        string Read(string entry)
        {
            using var reader = new StreamReader(archive.GetEntry(entry)!.Open());
            return reader.ReadToEnd();
        }
        string json = Read("events.jsonl"), summary = Read("summary.txt");
        RequireFile(!secrets.Any(s => json.Contains(s,StringComparison.OrdinalIgnoreCase) ||
            summary.Contains(s,StringComparison.OrdinalIgnoreCase)), "private data in diagnostic archive");
        var records = json.Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<OrbitDiagnostics.Entry>(line)!).ToArray();
        RequireFile(records.Any(e => e is {Area:"chat", Action:"route", Result:"direct-online"}) &&
            records.Any(e => e is {Area:"chat", Action:"delivery", Result:"ack" or "recovered"}) &&
            records.Any(e => e is {Area:"transfer", Action:"accept"}) &&
            records.Any(e => e is {Area:"transfer", Action:"download", Result:"complete"}),
            "diagnostic route, receipt or transfer stages missing");
        File.AppendAllText("result.txt", "PASS chat and transfer diagnostic export without content, paths or identities" + Environment.NewLine);
    }

    async Task CheckOrbitFile(LocalMessenger recipient, string mode, CancellationToken token)
    {
        string source = Path.GetFullPath(mode + ".bin"), destination = Path.GetFullPath(mode + ".out");
        if (mode == "voice")
        {
            var pcm = new byte[VoiceClip.BytesPerSecond * 2];
            var held = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            VoiceClip voice;
            try { voice = VoiceClip.FromRecording(held.AddrOfPinnedObject(), pcm.Length); }
            finally { held.Free(); }
            await OfferVoiceClip(recipient.Id, voice, token, null);
        }
        else if (mode == "photo")
        {
            var jpeg = new System.Windows.Media.Imaging.JpegBitmapEncoder();
            jpeg.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
                48, 48, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null, new byte[48 * 48 * 3], 48 * 3)));
            using var buffer = new MemoryStream();
            jpeg.Save(buffer);
            await OfferChatPhoto(recipient.Id, buffer.ToArray(), "Fixture", token);
        }
        else
        {
            await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(mode == "empty" ? 0 : 7 * OrbitFileBlock + 51), token);
            await OfferFile(recipient.Id, source, token);
        }
        var offer = Profile.Attachments.Single();
        var control = new Frame(1, "file-offer", Guid.NewGuid(), Text:offer.Caption, File:
            new FilePacket(offer.Id, offer.Name, offer.Length, offer.Digest, Voice:offer.Voice, Photo:offer.Photo));
        RequireFile(recipient.ReceiveFileControl(Id, control)?.File?.State == ChatFileState.Offered, "offer");
        var first = OrbitBlock(offer, -1, 0);
        RequireFile(await recipient.ReceiveOrbitFile(Id, first, token) is null && recipient.Profile.Attachments.Single().Path is null,
            "no write before consent");
        if (mode == "voice") recipient.AcceptVoiceClip(offer.Id);
        else if (mode == "photo") recipient.AcceptChatPhoto(offer.Id);
        else recipient.AcceptFile(offer.Id, destination);
        var accepted = recipient.Profile.Attachments.Single();
        destination = accepted.Path!;
        RequireFile(accepted.State == ChatFileState.Accepted && recipient.ReceiveFileControl(Id, control)?.File?.State == ChatFileState.Accepted &&
            UpdateFileState(offer, ChatFileState.Accepted), "consent");
        RequireFile(await recipient.ReceiveOrbitFile(recipient.Id, first, token) is null &&
            await recipient.ReceiveOrbitFile(Id, OrbitBlock(offer with { GroupId = Guid.NewGuid() }, -1, 0), token) is null &&
            await recipient.ReceiveOrbitFile(Id, OrbitBlock(offer, offer.Length, 1), token) is null &&
            await recipient.ReceiveOrbitFile(Id, OrbitBlock(offer, 0, OrbitFileBlock + 1), token) is null &&
            await recipient.ReceiveOrbitFile(Id, OrbitBlock(offer, -1, 1), token) is null &&
            await recipient.ReceiveOrbitFile(Id, OrbitBlock(offer, -3, 0), token) is null &&
            new FileInfo(PartPath(accepted)).Length == 0, "peer, group and bounds");
        int dropped = 0;
        long resumed = -1;
        async Task<byte[]?> ExchangeBlock(string peer, byte[] request, CancellationToken t)
        {
            RequireFile(peer == recipient.Id, "wrong target");
            long offset = BinaryPrimitives.ReadInt64BigEndian(request.AsSpan(33));
            if (mode == "bad-content" && offset == 0) request[^1] ^= 0x7f;
            byte[]? reply = await recipient.ReceiveOrbitFile(Id, request, t);
            if (offset == 0 && mode is "resume" or "lan" or "cancel")
            {
                byte[]? repeated = await recipient.ReceiveOrbitFile(Id, request, t);
                RequireFile(reply != null && repeated != null && repeated.SequenceEqual(reply) &&
                    new FileInfo(PartPath(accepted)).Length == OrbitFileBlock, "duplicate block");
                dropped++;
                return null;
            }
            if (offset == -1 && dropped > 0) resumed = BinaryPrimitives.ReadInt64BigEndian(reply!.AsSpan(17));
            return reply;
        }
        async Task Attempt()
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var file = File.OpenRead(offer.Path!);
            await UploadOrbitFile(offer, file, budget, ExchangeBlock);
        }
        await Attempt();
        if (mode == "cancel")
        {
            recipient.CancelFile(offer.Id);
            RequireFile(await recipient.ReceiveOrbitFile(Id, first, token) is null && !File.Exists(PartPath(accepted)) &&
                !File.Exists(destination), "cancellation");
            return;
        }
        if (mode == "bad-content")
        {
            RequireFile(recipient.Profile.Attachments.Single().State == ChatFileState.Failed &&
                !File.Exists(destination) && !File.Exists(PartPath(accepted)), "corrupt data published");
            return;
        }
        if (mode == "resume")
        {
            await Attempt();
            RequireFile(dropped == 1 && resumed == OrbitFileBlock, "resume from acknowledged prefix");
        }
        if (mode == "lan")
        {
            RequireFile(dropped == 1, "missing Orbit prefix");
            recipient.Enable(true);
            AddContact(recipient.ContactCode());
            Enable(true);
            while (Profile.Attachments.Single().State != ChatFileState.Complete)
                await Task.Delay(60, token);
        }
        RequireFile(Profile.Attachments.Single().State == ChatFileState.Complete &&
            recipient.Profile.Attachments.Single().State == ChatFileState.Complete &&
            !File.Exists(PartPath(accepted)) && File.ReadAllBytes(destination).SequenceEqual(File.ReadAllBytes(offer.Path!)),
            "delivery and integrity");
    }
}
