using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

// Compiled only in the temporary Android outbox test. No production profile,
// discovery, user certificate store, microphones, shortcuts or installed apps.
static class ChatOutboxChecks
{
    const string Name = "OrbitTest.bin";
    static long interruptedAt;
    static int uploads;
    static int textAttempts;
    sealed record Revocation(string Stage, string Old, string Fresh)
    {
        internal int Attempts;
    }

    static readonly Revocation[] revocations =
    {
        new("withdraw", "withdrawn", "fresh"),
        new("offline", "offlineold", "offlinenew")
    };
    static Guid lastRequest;
    static bool restart;
    static volatile bool assistantMedia;
    static readonly ConcurrentQueue<Guid> photoViews = new();
    static readonly ConcurrentQueue<Guid> cameraUploads = new();
    static readonly ConcurrentQueue<Guid> wavAttempts = new();
    static readonly ConcurrentQueue<Guid> wavReceipts = new();

    // Called only by the disposable host. The first request of each kind
    // gets the normal "busy" response, without consuming an upload slot.
    internal static bool MediaBusy(string? kind, string? media, Guid photo, Guid request)
    {
        if (!assistantMedia) return false;
        if (kind == "chat-photo") cameraUploads.Enqueue(request);
        if (kind == "chat-photo-view")
        {
            photoViews.Enqueue(photo);
            return photoViews.Count == 1;
        }
        if (kind != "chat-sound" || media != "audio") return false;
        wavAttempts.Enqueue(request);
        return wavAttempts.Count == 1;
    }

    internal static bool LoseMediaReceipt(string? kind, string? media, Guid request, string result)
    {
        if (!assistantMedia || kind != "chat-sound" || media != "audio" || result != "queued") return false;
        wavReceipts.Enqueue(request);
        return wavReceipts.Count == 1;
    }

    static async Task WaitForStop(string stage)
    {
        long until = Environment.TickCount64 + 18000;
        while (!File.Exists(stage + "-stopped"))
        {
            if (File.Exists("cancel") || Environment.TickCount64 >= until)
            {
                Mark("restart-expired", stage);
                throw new EndOfStreamException("Emulator did not stop at " + stage);
            }
            await Task.Delay(40).ConfigureAwait(false);
        }
    }

    // Drop only the initial attempt *before* Process can persist it. Any replay
    // reaches the normal access/queue checks and independently fails the count.
    internal static async Task<bool> WithdrawBeforeProcess(string? text)
    {
        var check = revocations.FirstOrDefault(row => row.Old == text);
        if (!restart || check == null || Interlocked.Increment(ref check.Attempts) != 1) return false;
        Mark(check.Stage + "-held");
        await WaitForStop(check.Stage).ConfigureAwait(false);
        Mark(check.Stage + "-intercepted");
        return true;
    }

    // The PC has already stored the text. Suppress the initial ACK and both quick retries,
    // requiring the phone to resume only when an authenticated chat read succeeds.
    internal static async Task<bool> LoseReceipt(Guid request)
    {
        int attempt = Interlocked.Increment(ref textAttempts);
        if (attempt == 1) lastRequest = request;
        if (attempt <= 3) Mark("lost-reply-" + attempt);
        else Mark("reply-recovered", request == lastRequest ? "same-id" : "different-id");
        // Hold the final unanswered submission until the old process has
        // actually disappeared. It must not be able to retry before restart.
        if (restart && attempt == 3)
        {
            await WaitForStop("text").ConfigureAwait(false);
            Mark("text-interrupted");
        }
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

    internal static void UploadPaused()
    {
        if (restart) Mark("file-interrupted");
    }

    internal static async Task<int> Checkpoint(long position, int count, Stream connection)
    {
        const int boundary = 1024 * 1024;
        if (position < boundary) return Math.Min(count, boundary - (int)position);
        if (Interlocked.CompareExchange(ref interruptedAt, position, 0) != 0) return count;
        Mark("paused", position.ToString());
        // Keep the first upload pending until a separate text has reached
        // the second local peer. Limit the wait to less than the read timeout.
        long until = Environment.TickCount64 + 17000;
        while (!File.Exists("text-arrived") && !File.Exists("cancel") && Environment.TickCount64 < until)
            await Task.Delay(50).ConfigureAwait(false);
        if (!File.Exists("text-arrived")) Mark("upload-pause-expired");
        if (restart) await WaitForStop("file").ConfigureAwait(false);
        connection.Dispose();
        throw new EndOfStreamException("Synthetic upload interruption");
    }

    // The guest samples both halves of this image inside the chat card.
    static byte[] TwoTonePhoto()
    {
        const int width = 640, height = 360;
        byte[] rgb = new byte[width * height * 3];
        for (int i = 0; i < width * height; i++)
        {
            bool left = i % width < width / 2;
            rgb[3 * i] = left ? (byte)0 : (byte)255;
            rgb[3 * i + 1] = left ? (byte)170 : (byte)84;
            rgb[3 * i + 2] = left ? (byte)181 : (byte)63;
        }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, rgb, width * 3);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }

    static void CheckPortraitJpeg(byte[] jpeg)
    {
        Require(jpeg.Length >= 128 && jpeg[0] == 0xff && jpeg[1] == 0xd8 && jpeg[2] == 0xff,
            "camera did not deliver a JPEG");
        using var buffer = new MemoryStream(jpeg, writable: false);
        // Inspect the actual encoded frame. A thumbnail, EXIF rotation or
        // resizing here could conceal a sideways or oversized camera upload.
        var decoder = new JpegBitmapDecoder(buffer, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        Require(decoder.Frames.Count == 1, "unexpected camera frame count");
        var frame = decoder.Frames[0];
        Require(frame.PixelHeight > frame.PixelWidth, "rear camera returned a sideways image in portrait");
        Require(frame.PixelHeight <= 1600, "camera image exceeds the 1600-pixel limit");
        var gray = new FormatConvertedBitmap(frame, PixelFormats.Gray8, null, 0);
        var samples = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(samples, gray.PixelWidth, 0);
        double mean = samples.Average(value => (double)value);
        Require(samples.Average(value => (value - mean) * (value - mean)) > 16,
            "blank synthetic camera frame");
    }

    static async Task CheckAssistantMedia(LocalMessenger pc, LocalMessenger peer, Guid device,
        Func<Func<bool>, string, Task> until, CancellationToken token)
    {
        await peer.OfferChatPhoto(pc.Id, TwoTonePhoto(), "OrbitPhoto", token);
        await until(() => pc.Profile.Attachments.Any(f => !f.Outgoing && f.Photo), "photo offer");
        var photo = pc.Profile.Attachments.Single(f => f.Photo);
        Require(photo.State == ChatFileState.Offered && photo.Path == null && pc.FileProgress(photo.Id) == 0 &&
            photoViews.IsEmpty, "photo before consent");
        Mark("photo-offer");
        await until(() => photoViews.Count >= 2 &&
            pc.Profile.Attachments.Any(f => f.Id == photo.Id && f.State == ChatFileState.Complete), "photo retry");
        Require(photoViews.All(id => id == photo.Id), "wrong photo request");
        Mark("photo-loaded");

        const string audioName = "OrbitTest.wav";
        await until(() => wavReceipts.Count >= 2 &&
            peer.Profile.Attachments.Any(f => !f.Outgoing && f.Name == audioName), "WAV retry and offer");
        var audio = peer.Profile.Attachments.Single(f => f.Name == audioName);
        Require(audio.State == ChatFileState.Offered && audio.Path == null && peer.FileProgress(audio.Id) == 0,
            "WAV before consent");
        peer.AcceptChatAudio(audio);
        await until(() => peer.Profile.Attachments.Any(f => f.Id == audio.Id && f.State == ChatFileState.Complete),
            "WAV after consent");
        var copy = peer.Profile.Attachments.Single(f => f.Name == audioName);
        var original = pc.Profile.Attachments.Single(f => f.Outgoing && f.InlineAudio);
        var bytes = await File.ReadAllBytesAsync(copy.Path!, token);
        Require(copy.InlineAudio && bytes.Length == 96044 && ChatAudio.ValidHeader(audioName, bytes, bytes.Length) &&
            bytes.Skip(44).All(b => b == 0) && bytes.SequenceEqual(await File.ReadAllBytesAsync(original.Path!, token)),
            "synthetic WAV did not arrive intact");
        Mark("wav-recovered");
        await until(() => File.Exists("camera-discarded"), "private camera preview and draft discard");
        Guid request = wavAttempts.First();
        Require(request != Guid.Empty && original.BatchId == MobileChats.MessageId(device, request) &&
            wavAttempts.Count == 3 && wavReceipts.Count == 2 && wavAttempts.Concat(wavReceipts).All(id => id == request),
            "WAV request changed or unexpected retry count");
        Require(cameraUploads.IsEmpty && pc.Profile.Attachments.Length == 2 && peer.Profile.Attachments.Length == 2 &&
            pc.Profile.Attachments.Count(f => f.Outgoing && f.InlineAudio) == 1 &&
            peer.Profile.Attachments.Count(f => !f.Outgoing && f.InlineAudio) == 1,
            "duplicate audio or private camera draft left the device");
        Mark("camera-private");

        await until(() => File.Exists("camera-send") && peer.Profile.Attachments.Any(f => !f.Outgoing && f.Photo),
            "rear camera offer");
        var offer = peer.Profile.Attachments.Single(f => !f.Outgoing && f.Photo);
        Require(offer.State == ChatFileState.Offered && offer.Path == null && peer.FileProgress(offer.Id) == 0,
            "camera photo before consent");
        peer.AcceptChatPhoto(offer.Id);
        await until(() => peer.Profile.Attachments.Any(f => f.Id == offer.Id && f.State == ChatFileState.Complete) &&
            pc.Profile.Attachments.Any(f => f.Id == offer.Id && f.State == ChatFileState.Complete), "camera delivery");
        var received = peer.Profile.Attachments.Single(f => f.Id == offer.Id);
        var jpeg = await File.ReadAllBytesAsync(received.Path!, token);
        CheckPortraitJpeg(jpeg);
        Mark("camera-delivered");
        await until(() => File.Exists("camera-cleared"), "camera composer cleared");
        var sent = pc.Profile.Attachments.Single(f => f.Outgoing && f.Photo);
        Require(cameraUploads.Count == 1 && cameraUploads.TryPeek(out Guid capture) && capture != Guid.Empty &&
            sent.BatchId == MobileChats.MessageId(device, capture) && sent.Id == received.Id &&
            sent.Digest == Convert.ToHexString(SHA256.HashData(jpeg)) &&
            pc.Profile.Attachments.Length == 3 && peer.Profile.Attachments.Length == 3,
            "camera upload duplicated or changed in transit");
    }

    internal static async Task Run()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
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
        restart = File.Exists("outbox-restart");
        assistantMedia = File.Exists("assistant-media");
        Require(host.Approve(pending.Id, allowLaunch: false, allowChat: true), "approval");
        await Until(() => host.PhoneOnline(pending.Id), "phone online");
        Mark("paired");
        if (assistantMedia)
        {
            await CheckAssistantMedia(pc, peer, pending.Id, Until, limit.Token);
            host.Revoke(pending.Id);
            Mark("passed");
            return;
        }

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
        Require(uploads == 2 && interruptedAt == 1024 * 1024 && offset == interruptedAt.ToString() &&
            File.ReadAllText("offset-1") == "0", "resumed offset differs from accepted bytes");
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
        if (restart)
        {
            await Until(() => File.Exists("text-reopened"), "second restart in the original chat");
            Require(!File.Exists("restart-expired") && File.Exists("file-reopened") &&
                File.Exists("file-interrupted") && File.Exists("text-interrupted"), "relaunch checkpoints");
        }
        await Task.Delay(800);
        Require(textAttempts == 4 && File.ReadAllText("reply-recovered") == "same-id", "retry ID changed");
        string[] texts = { "before", "during", "after" };
        Require(pc.Profile.Messages.Where(m => m.Outgoing).Select(m => m.Text).SequenceEqual(texts) &&
            peer.Profile.Messages.Where(m => !m.Outgoing).Select(m => m.Text).SequenceEqual(texts) &&
            pc.Profile.Attachments.Count(f => f.Name == Name) == 1 &&
            peer.Profile.Attachments.Count(f => f.Name == Name) == 1 && uploads == 2,
            "duplicate submission, wrong order or extra upload");
        if (restart)
        {
            foreach (var check in revocations)
            {
                string stage = check.Stage;
                Mark(stage + "-ready");
                await Until(() => File.Exists(stage + "-intercepted"), "stopped before storing " + check.Old);
                Require(!pc.Profile.Messages.Any(m => m.Text == check.Old) && !Received(check.Old),
                    check.Old + " reached storage before revocation");
                host.SetChatPermission(pending.Id, false);
                // In the offline case the process stays stopped until both
                // changes are committed. It never observes a denied panel.
                if (stage == "offline") host.SetChatPermission(pending.Id, true);
                Mark(stage + "-interrupted");
                await Until(() => File.Exists(stage + "-reopened"), stage + " relaunch");
                Require(Volatile.Read(ref check.Attempts) == 1, "replay at startup: " + check.Old);
                if (stage == "withdraw")
                {
                    host.SetChatPermission(pending.Id, true);
                    Mark("chat-restored");
                }
                await Until(() => Received(check.Fresh) && File.Exists(check.Fresh + "-visible"),
                    "new text after permission restored: " + check.Fresh);
                texts = texts.Append(check.Fresh).ToArray();
                Require(Volatile.Read(ref check.Attempts) == 1 &&
                    !revocations.Any(row => Volatile.Read(ref row.Attempts) > 1) &&
                    pc.Profile.Messages.Where(m => m.Outgoing).Select(m => m.Text).SequenceEqual(texts) &&
                    peer.Profile.Messages.Where(m => !m.Outgoing).Select(m => m.Text).SequenceEqual(texts),
                    stage + " revoked submission was replayed or new text was duplicated");
            }
        }
        host.Revoke(pending.Id);
        Mark("passed");
    }
}
