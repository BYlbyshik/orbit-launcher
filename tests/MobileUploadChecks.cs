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

// Populate only the boundary rows, then let the production append/trim code
// retire them. No network peer or user history is needed to fill the limits.
sealed partial class LocalMessenger
{
    internal static void CheckCrossedOffers(LocalMessenger left, LocalMessenger right)
    {
        var sides = new[] { (left, right), (right, left) };
        string digest = new('A', 64);
        bool Send(LocalMessenger from, string to, Guid batch) =>
            from.QueueAttachment(to, "fixture.bin", "fixture.bin", 1, digest, 0, null, ChatCacheKind.File, batch);
        void Reserved(LocalMessenger from, string to)
        {
            var before = from.Profile;
            try { Send(from, to, Guid.NewGuid()); }
            catch (InvalidOperationException) when (ReferenceEquals(before, from.Profile)) { return; }
            throw new InvalidOperationException("Reserved inbound slot was consumed");
        }

        foreach (var (sender, receiver) in sides)
        {
            var others = Enumerable.Range(0, 6).Select(i => $"extra-{i}").ToArray();
            sender.Change(p => p with { Contacts = others.Append(receiver.Id).Select(id =>
                new ChatContact(id, "Fixture", Array.Empty<ChatRoute>())).ToArray() });
            var batch = Guid.NewGuid();
            Send(sender, receiver.Id, batch);
            Send(sender, receiver.Id, Guid.NewGuid());
            Reserved(sender, receiver.Id);
            if (Send(sender, receiver.Id, batch)) throw new InvalidOperationException("Duplicate at per-peer limit");

            var four = sender.CreateGroup("Four", others.Take(4)).Conversation;
            var two = sender.CreateGroup("Two", others.Skip(4)).Conversation;
            Send(sender, four, Guid.NewGuid());
            Send(sender, four, Guid.NewGuid());
            Reserved(sender, two); // a whole batch of two would consume the last global slot
            Send(sender, others[4], Guid.NewGuid());
            Reserved(sender, others[5]);
            if (sender.Profile.Attachments.Length != 11 || Send(sender, receiver.Id, batch))
                throw new InvalidOperationException("Partial group or duplicate at global limit");
        }

        foreach (var (sender, receiver) in sides)
        {
            var outgoing = sender.Profile.Attachments.Where(row => row.Outgoing && row.Peer == receiver.Id).ToArray();
            Frame? Deliver(ChatAttachment row) => receiver.ReceiveFileControl(sender.Id,
                new Frame(1, "file-offer", Guid.NewGuid(), File: new FilePacket(row.Id, row.Name, row.Length, row.Digest)));
            if (Deliver(outgoing[0])?.File?.State != ChatFileState.Offered ||
                Deliver(outgoing[0])?.File?.State != ChatFileState.Offered || Deliver(outgoing[1]) != null ||
                receiver.Profile.Attachments.Length != 12 || receiver.Profile.Attachments.Count(row => row.Peer == sender.Id) != 3)
                throw new InvalidOperationException("Crossed offers failed or exceeded queue limits");
        }

        // Simulate listener generations with no sockets or routes. Only a current
        // receipt for a still-pending file can release the reserved outgoing slot.
        left.Change(p => p with { Attachments = p.Attachments.Where(row => row.Outgoing && row.Peer == right.Id).ToArray() });
        var item = left.Profile.Attachments.First();
        using var old = new CancellationTokenSource();
        left.listening = old;
        left.RememberOfferReply(item, old, ChatFileState.Offered);
        left.listening = new CancellationTokenSource();
        left.RememberOfferReply(item, old, ChatFileState.Offered);
        Reserved(left, right.Id);
        left.RememberOfferReply(item, left.listening, ChatFileState.Offered);
        left.RememberOfferReply(item, left.listening, null);
        Reserved(left, right.Id);
        left.RememberOfferReply(item, left.listening, ChatFileState.Offered);
        Send(left, right.Id, Guid.NewGuid());
        Reserved(left, right.Id);
    }

    internal void CheckOfferLimits(string peer)
    {
        var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        void Expect(int index, ChatFileState? expected, string kind = "file-offer")
        {
            var packet = kind == "file-cancel" ? new FilePacket(ids[index]) :
                new FilePacket(ids[index], "fixture.bin", 1, new string('A', 64));
            var request = new Frame(1, kind, Guid.NewGuid(), File: packet);
            var reply = ReceiveFileControl(peer, request);
            if (expected is null ? reply is not null || Profile.Attachments.Any(row => row.Id == packet.Id) :
                reply is null || !FileReplyMatches(request, reply) || reply.File!.State != expected)
                throw new InvalidOperationException($"Unexpected receipt for {kind} {index}: {reply?.File?.State}");
        }

        Change(p => p with { Attachments = Enumerable.Range(0, PendingFileLimit).Select(i =>
            new ChatAttachment(Guid.NewGuid(), $"other-{i}", "pending.bin", 1, new string('B', 64),
                DateTimeOffset.UtcNow, false)).ToArray() });
        Expect(0, null); // global queue full
        Change(p => p with { Attachments = Array.Empty<ChatAttachment>() });
        for (int i = 0; i < 3; i++) Expect(i, ChatFileState.Offered);
        Expect(3, null); // peer queue full
        DeclineFile(ids[0]);
        Expect(0, ChatFileState.Declined);
        Expect(3, ChatFileState.Offered);
        DeclineFile(ids[1]);
        Expect(4, null); // rate limit, despite a free queue slot
        Expect(3, ChatFileState.Offered);
        Expect(5, null, "file-cancel"); // cannot acknowledge an unknown ID without recording it
        if (Profile.FileCancellations.Length != 0) throw new InvalidOperationException("Cancellation bypassed the budget");
        Expect(2, ChatFileState.Cancelled, "file-cancel"); // an existing offer can always be cancelled
        Expect(2, ChatFileState.Cancelled);
        incomingLimits.TryRemove(peer, out _); // simulate a new budget window without sleeping
        Expect(5, ChatFileState.Cancelled, "file-cancel");
        Expect(5, ChatFileState.Cancelled, "file-cancel");
        Expect(5, ChatFileState.Cancelled); // the delayed offer must not reappear
        Expect(4, ChatFileState.Offered);
        Expect(4, ChatFileState.Offered);
        if (Profile.Attachments.Length != 5 || Profile.Attachments.Any(row => row.Id == ids[5]) ||
            Profile.FileCancellations.Single() != new ChatReceipt(ids[5], peer, null))
            throw new InvalidOperationException("Duplicate or resurrected file offer");
    }

    internal void TrimForCheck(Guid text, Guid file, Guid groupBatch, ChatAttachment sample)
    {
        var stamp = DateTimeOffset.UnixEpoch;
        ChatMessage Incoming() => new(Guid.NewGuid(), sample.Peer, "incoming", stamp, false, true);
        ChatAttachment Received() => new(Guid.NewGuid(), sample.Peer, "received.bin", 1, sample.Digest,
            stamp.AddSeconds(1), false, ChatFileState.Complete);
        var retired = sample with { Id = Guid.NewGuid(), BatchId = file, Path = null, Stamp = stamp,
            State = ChatFileState.Complete };
        var first = retired with { Id = Guid.NewGuid(), BatchId = groupBatch, GroupId = Guid.NewGuid() };
        var last = first with { Id = Guid.NewGuid(), Peer = "second", State = ChatFileState.Offered };
        Change(p => p with
        {
            Messages = p.Messages.Select(row => row.Id == text ? row with { Delivered = true } : row)
                .Concat(Enumerable.Range(0, HistoryLimit - 1).Select(_ => Incoming())).ToArray(),
            Attachments = new[] { retired, first, last }
                .Concat(Enumerable.Range(0, FileHistoryLimit - PendingFileLimit).Select(_ => Received()))
                .Concat(p.Attachments).ToArray()
        });
        Change(p => Append(p, Incoming()));
        Change(p => AppendAttachments(p, new[] { Received() }));
        if (Profile.DeletedSubmissions.Contains(groupBatch) ||
            Profile.Attachments.Single(row => row.BatchId == groupBatch) != last)
            throw new InvalidOperationException("a partially delivered group was retired");
        Change(p => ReplaceAttachment(p, last with { State = ChatFileState.Complete }));
        Change(p => AppendAttachments(p, new[] { Received() }));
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
        using (var left = new LocalMessenger(Path.GetFullPath("left"), Certificate(), () => Array.Empty<IPAddress>(), 0))
        using (var right = new LocalMessenger(Path.GetFullPath("right"), Certificate(), () => Array.Empty<IPAddress>(), 0))
        {
            LocalMessenger.CheckCrossedOffers(left, right);
            Console.WriteLine("Crossed offline offers, atomic group capacity, replay and stale session receipts passed.");
        }
        using (var receiver = new LocalMessenger(Path.GetFullPath("offer-limits"), Certificate(), () => Array.Empty<IPAddress>(), 0))
        {
            receiver.AddContact(peer.ContactCode());
            receiver.CheckOfferLimits(peer.Id);
            Console.WriteLine("Global, per-peer and rate-limited offers, real declines and early cancellation retries passed.");
        }
        var activeChat = chat;
        using var host = new MobileHost(Path.GetFullPath("phone"), IPAddress.Loopback,
            (_, _, _) => Task.FromResult(MobileLaunchOutcome.Forbidden), port: 0, testIdentity: Certificate(),
            openChat: (_, _) => Task.FromResult<LocalMessenger?>(activeChat));
        string code = host.NewInvitation();
        using var inviteInfo = JsonDocument.Parse(Convert.FromBase64String(code[(code.IndexOf(':') + 1)..]));
        string invite = inviteInfo.RootElement.GetProperty("invite").GetString()!;
        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Guid device = Guid.NewGuid();
        const int mb = 1024 * 1024;
        var body = new byte[8 * mb];
        new Random(11).NextBytes(body);
        string digest = Convert.ToHexString(SHA256.HashData(body));

        async Task<SslStream> Connect(object request, MobileHost? endpoint = null)
        {
            endpoint ??= host;
            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(endpoint.Address.Address, endpoint.Address.Port, token);
                var stream = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
                    cert != null && ChatIdentity.Fingerprint(cert) == endpoint.Fingerprint);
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
        async Task CheckPanelIcons()
        {
            var a = new MobileShortcut(Guid.NewGuid(), new Item("Moon", $"ImLauncher|launch|{Guid.NewGuid():D}"));
            var b = new MobileShortcut(Guid.NewGuid(), new Item("Meteor", $"ImLauncher|join|{Guid.NewGuid():D}"));
            var all = new[] { a, b };
            var artwork = await MobilePanelIcons.Prepare(all, new(), () => false);
            Check(artwork.Count == 2 && artwork[a.Id].Hash != artwork[b.Id].Hash, "rendered assets");
            var rows = new[] { new MobilePanelCell(a.Id, 2, 2), new MobilePanelCell(b.Id) };
            host.UpdateShortcuts(all, landscapeLayout: rows, landscapeGrid: new(10, 4, 115), artwork: artwork);
            using var panelStream = await Connect(new { version = 1, kind = "panel", device, key });
            var panel = await Read(panelStream, token);
            var grid = panel.GetProperty("landscapeGrid");
            Check(grid.GetProperty("columns").GetInt32() == 10 && grid.GetProperty("rows").GetInt32() == 4 &&
                grid.GetProperty("iconScale").GetInt32() == 115 &&
                panel.GetProperty("portraitGrid").GetProperty("columns").GetInt32() == 0, "grid options");
            var tile = panel.GetProperty("tiles")[0];
            Check(tile.GetProperty("iconHash").GetString() == artwork[a.Id].Hash &&
                Convert.FromBase64String(tile.GetProperty("icon").GetString()!).Length <= MobileHost.MaximumIconBytes,
                "legacy preview / image hash");
            Guid revision = panel.GetProperty("panelRevision").GetGuid();
            object Batch(string secret, params Guid[] ids) => new { version = 1, kind = "panel-icons",
                device, key = secret, iconIds = ids, panelRevision = revision };
            await Expect(Batch(new string('F', 64), a.Id), "denied");
            await Expect(Batch(key, a.Id, a.Id), "denied");
            await Expect(Batch(key, Guid.NewGuid()), "changed");
            using var icons = await Connect(Batch(key, b.Id, a.Id));
            var header = await Read(icons, token);
            Check(State(header) == "icons", "icon response");
            int index = 0;
            foreach (var id in new[] { b.Id, a.Id })
            {
                var png = new byte[header.GetProperty("iconLengths")[index++].GetInt32()];
                await icons.ReadExactlyAsync(png, token);
                Check(png.Length <= 270336 && Convert.ToHexString(SHA256.HashData(png)) == artwork[id].Hash &&
                    BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == 256, "HD PNG order, digest and dimensions");
            }
            host.UpdateShortcuts(all, landscapeLayout: rows, landscapeGrid: new(10, 3, 115));
            await Expect(Batch(key, a.Id), "changed");
            Check(host.CurrentArtwork().Count == 2, "editing geometry evicted icons");
            host.UpdateShortcuts(new[] { a with { App = b.App } });
            Check(host.CurrentArtwork().Count == 0, "replaced or hidden tile retained previous icon");
            host.UpdateShortcuts(Array.Empty<MobileShortcut>());
            Console.WriteLine("Panel TLS: PNG batches, legacy previews, authorization, geometry and stale revisions passed.");
        }
        await CheckPanelIcons();
        async Task<Guid?> PanelGrant(MobileHost? endpoint = null)
        {
            using var stream = await Connect(new { version = 1, kind = "panel", device, key }, endpoint);
            var panel = await Read(stream, token);
            Check(State(panel) == "panel", "panel unavailable");
            return panel.TryGetProperty("chatGrant", out var grant) ? grant.GetGuid() : null;
        }
        static object WithGrant(object request, Guid grant)
        {
            var fields = JsonSerializer.SerializeToNode(request)!.AsObject();
            fields["chatGrant"] = grant;
            return fields;
        }
        var originalGrant = await PanelGrant() ?? throw new InvalidOperationException("missing chat grant");
        Check(originalGrant != Guid.Empty, "new pair did not get a fresh grant");
        object FileRequest(Guid requestId, string? fileDigest, string text = "Снимок") =>
            new { version = 1, kind = "chat-file", device, key, requestId, fileDigest,
                fileName = "fixture.bin", length = body.Length, text, conversation = peer.Id };

        async Task<SslStream> Upload(Guid id, int expected, string? hash, Guid? grant = null)
        {
            var request = FileRequest(id, hash);
            var stream = await Connect(grant.HasValue ? WithGrant(request, grant.Value) : request);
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
        Check(await PanelGrant() is null && host.Devices.Single().ChatGrant == Guid.Empty, "revoked grant exposed");
        Check(Blobs() == 1, "paused transfer survived revocation");
        host.SetChatPermission(device, true);
        var renewed = await PanelGrant() ?? throw new InvalidOperationException("missing renewed grant");
        Check(renewed != originalGrant && renewed != Guid.Empty, "grant not rotated after permission change");
        await Expect(WithGrant(TextRequest(Guid.NewGuid()), originalGrant), "denied");
        await Expect(WithGrant(FileRequest(first, digest), originalGrant), "denied");
        await Expect(WithGrant(FileRequest(first, digest), renewed), "queued");
        using (var active = await Upload(bad, 0, digest, renewed))
        {
            await active.WriteAsync(body.AsMemory(0, mb), token);
            host.SetChatPermission(device, false);
            host.SetChatPermission(device, true);
            Check(State(await Read(active, token)) == "denied", "active transfer missed a brief revocation");
            await Wait(() => host.UploadCount(false) == 0);
        }
        var current = await PanelGrant() ?? throw new InvalidOperationException("missing current grant");
        host.SetChatPermission(device, true);
        Check(current != renewed && await PanelGrant() == current, "redundant permission change rotated a grant");
        Check(Blobs() == 1 && chat.Profile.Attachments.Length == 1, "active transfer survived revocation");
        Console.WriteLine("Digest, metadata, expiry and permission checks passed.");

        using (var legacy = await Upload(Guid.NewGuid(), 0, null))
        {
            await legacy.WriteAsync(body, token);
            Check(State(await Read(legacy, token)) == "queued", "legacy upload");
        }
        object TextRequest(Guid requestId) => new { version = 1, kind = "chat-send", device, key,
            requestId, text = "retry", conversation = peer.Id };
        object PhotoRequest(Guid requestId) => new { version = 1, kind = "chat-photo", device, key,
            requestId, length = 16384, conversation = peer.Id };
        object SoundRequest(Guid requestId, string media) => new { version = 1, kind = "chat-sound", device, key,
            requestId, media, length = 16384, fileName = "fixture.mp3", conversation = peer.Id };
        Guid textRequest = Guid.NewGuid(), fileRequest = Guid.NewGuid(), groupBatch = Guid.NewGuid();
        Guid textId = MobileChats.MessageId(device, textRequest), fileId = MobileChats.MessageId(device, fileRequest);
        var pending = chat.QueueMessage(peer.Id, "pending");
        chat.QueueMessage(peer.Id, "retry", textId);
        await Expect(WithGrant(TextRequest(textRequest), renewed), "denied");
        await Expect(WithGrant(TextRequest(textRequest), Guid.Empty), "denied");
        await Expect(WithGrant(PhotoRequest(textRequest), renewed), "denied");
        await Expect(WithGrant(SoundRequest(textRequest, "voice"), renewed), "denied");
        await Expect(WithGrant(TextRequest(textRequest), current), "queued");
        await Expect(TextRequest(textRequest), "queued");
        await Expect(TextRequest(first), "invalid");
        await Expect(PhotoRequest(first), "invalid");
        await Expect(PhotoRequest(textRequest), "invalid");
        await Expect(SoundRequest(textRequest, "voice"), "invalid");
        await Expect(SoundRequest(textRequest, "audio"), "invalid");
        await Expect(FileRequest(textRequest, null), "invalid");
        await Expect(FileRequest(textRequest, digest), "invalid");

        chat.TrimForCheck(textId, fileId, groupBatch, offer);
        chat.Dispose();
        using var reopened = new LocalMessenger(profile, Certificate(), () => new[] { IPAddress.Loopback }, 0);
        activeChat = reopened;
        Check(reopened.Profile.DeletedSubmissions.ToHashSet().SetEquals(new[] { textId, fileId, groupBatch }) &&
            reopened.Profile.Messages.Any(row => row.Id == pending.Id && row.Waiting) &&
            !reopened.Profile.Messages.Any(row => row.Id == textId) &&
            !reopened.Profile.Attachments.Any(row => row.BatchId == fileId || row.BatchId == groupBatch),
            "lost or incorrect retirement records after restart");
        await Expect(TextRequest(textRequest), "invalid");
        await Expect(PhotoRequest(fileRequest), "invalid");
        await Expect(SoundRequest(fileRequest, "voice"), "invalid");
        await Expect(SoundRequest(fileRequest, "audio"), "invalid");
        await Expect(FileRequest(fileRequest, null), "invalid");
        await Expect(FileRequest(fileRequest, digest), "invalid");
        await Expect(FileRequest(first, digest), "queued");
        Console.WriteLine("Cross-kind retries, eviction, group copies and restart replay protection passed.");
        for (int i = 0; i < 5; i++)
            await Interrupt(Guid.NewGuid(), Math.Min(i, 3));
        Check(Blobs() == 6, "four paused uploads should remain alongside the two queued files");
        host.Dispose();
        Check(Blobs() == 2 && reopened.Profile.Attachments.Count(row => row.Pending) == 2, "cleanup touched queued attachments");
        Console.WriteLine("Legacy upload, bounded staging and shutdown cleanup passed.");
        using var restarted = new MobileHost(Path.GetFullPath("phone"), IPAddress.Loopback,
            (_, _, _) => Task.FromResult(MobileLaunchOutcome.Forbidden), port: 0, testIdentity: Certificate());
        Check(restarted.Devices.Single().ChatGrant == current, "chat grant lost on restart");
        Check(await PanelGrant(restarted) is null, "Launcher exposed Messenger grants");
        using (var disabled = await Connect(new { version = 1, kind = "chat-list", device, key, chatGrant = current }, restarted))
            Check(State(await Read(disabled, token)) == "denied", "Launcher must deny the saved Messenger grant");
        Console.WriteLine("Launcher keeps the paired device but refuses Messenger access.");
        string oldFolder = Path.GetFullPath("old-pair");
        Directory.CreateDirectory(oldFolder);
        var oldPair = new { device = new { id = device, name = "Old fixture", pairedAt = DateTimeOffset.UtcNow,
            canLaunch = false, canUseChats = true }, keyHash = Convert.ToHexString(SHA256.HashData(Convert.FromHexString(key))) };
        File.WriteAllBytes(Path.Combine(oldFolder, "devices.json"), JsonSerializer.SerializeToUtf8Bytes(new[] { oldPair }));
        using var oldHost = new MobileHost(oldFolder, IPAddress.Loopback,
            (_, _, _) => Task.FromResult(MobileLaunchOutcome.Forbidden), port: 0, testIdentity: Certificate(),
            openChat: (_, _) => Task.FromResult<LocalMessenger?>(reopened));
        Check(await PanelGrant(oldHost) == Guid.Empty, "old profile not assigned the explicit empty grant");
        using var list = await Connect(new { version = 1, kind = "chat-list", device, key, chatGrant = Guid.Empty }, oldHost);
        Check(State(await Read(list, token)) == "chats", "empty grant rejected on an old profile");
        Console.WriteLine("Permission rotation, live revocation, legacy commands, old profiles and grant persistence passed.");
    }
}
