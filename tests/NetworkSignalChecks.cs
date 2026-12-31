using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static Orbit.TransportChecks;

namespace Orbit;

// Two independent chat certificates and random loopback ports. No discovery,
// VPN adapter, system certificate store, profile or remote service is used.
static class NetworkSignalChecks
{
    internal static LocalMessenger Client(string name)
    {
        using var created = ChatIdentity.Create();
        byte[] bytes = created.Export(X509ContentType.Pfx);
        X509Certificate2 certificate;
        try { certificate = new(bytes, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        var client = new LocalMessenger(Path.Combine(Catalog.Data, name), certificate,
            () => [System.Net.IPAddress.Loopback], 0);
        client.Rename(name);
        client.Enable(true);
        return client;
    }

    internal static async Task Run()
    {
        Step("LAN network signals over mutually authenticated loopback with two disposable profiles");
        using var left = Client("Left");
        using var right = Client("Right");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var received = new ConcurrentQueue<(string Id, string Data)>();
        right.NetworkSignal += (peer, data) => received.Enqueue((peer, data));
        left.AddContact(right.ContactCode());
        Verify(!await left.SendNetworkSignal(right.Id, "OneWay", token) && received.IsEmpty);
        right.AddContact(left.ContactCode());
        string payload = "Az-_" + new string('7', 42996);
        Verify(!await left.SendNetworkSignal(right.Id, payload + "0", token));
        Verify(!await left.SendNetworkSignal(right.Id, "bad/data", token));
        Verify(!await left.SendNetworkSignal(right.Id, "stop", new CancellationToken(true)));
        Verify(await left.SendNetworkSignal(right.Id, payload, token));
        Verify(received.TryDequeue(out var first) && first == (left.Id, payload) && received.IsEmpty);
        Verify(right.Online(left.Id) && left.Online(right.Id));
        Verify(!await right.SendNetworkSignal(left.Id, "NoListener", token));
        left.NetworkSignal += (peer, data) => received.Enqueue((peer, data));
        Verify(await right.SendNetworkSignal(left.Id, "Reply", token));
        Verify(received.TryDequeue(out var reply) && reply == (right.Id, "Reply"));

        Step("Signal replay suppression, invalid envelopes, independent spam limit and contact revocation");
        right.CheckSignalLimits(left.Id);
        Verify(received.Count == 8);
        Verify(!await left.SendNetworkSignal(right.Id, "TooMany", token));
        Verify(await left.Ping(right.Id, token));
        left.SetContactBlocked(right.Id, true);
        Verify(!await left.SendNetworkSignal(right.Id, "Blocked", token));
        Verify(!await right.SendNetworkSignal(left.Id, "Blocked", token));
        left.SetContactBlocked(right.Id, false);
        left.RemoveContact(right.Id);
        Verify(!await right.SendNetworkSignal(left.Id, "Removed", token));
        Verify(!await left.SendNetworkSignal(right.Id, "Removed", token));
        Verify(received.Count == 8 && left.Profile.Messages.Length == 0 && right.Profile.Messages.Length == 0);
        Verify(left.Profile.Receipts.Length == 0 && right.Profile.Receipts.Length == 0);
        Verify(!File.ReadAllText(Path.Combine(Catalog.Data, "Right", "profile.json")).Contains(payload));
        await CheckAvatars();
    }

    static async Task CheckAvatars()
    {
        Step("LAN avatars: only an open peer fetches a 256px JPEG, change/delete via ping, no history");
        Verify(Path.GetFullPath(Catalog.Data) == Path.Combine(Environment.CurrentDirectory, "synthetic-profile"));
        using var left = Client("PicLeft");
        using var right = Client("PicRight");
        left.AddContact(right.ContactCode());
        right.AddContact(left.ContactCode());
        using var budget = new CancellationTokenSource(12500);
        string peer = right.Id, key = "lan:" + peer;
        var old = ChatAvatars.OwnBytes();
        var pixels = new byte[256*256*3];
        byte[] Picture(byte color)
        {
            Array.Fill(pixels,color);
            return ChatAvatars.Encode(BitmapSource.Create(256,256,96,96,PixelFormats.Bgr24,null,pixels,256*3));
        }
        async Task AwaitPhoto(string hash)
        {
            while (ChatAvatars.CachedHash(key) != hash) await Task.Delay(45,budget.Token);
        }
        try
        {
            ChatAvatars.SaveOwn(Picture(48));
            string first = ChatAvatars.Revision;
            Verify(first.Length == 64 && await right.Ping(left.Id,budget.Token));
            left.RequestChatAvatar(peer);
            left.RequestChatAvatar("");
            await Task.Delay(250,budget.Token);
            Verify(ChatAvatars.CachedHash(key) == "");
            left.RequestChatAvatar(peer);
            await AwaitPhoto(first);
            ChatAvatars.SaveOwn(Picture(176));
            string second = ChatAvatars.Revision;
            // No manual ping here. The profile-change notification must wake
            // presence even if an earlier presence exchange is still finishing.
            Verify(first != second);
            await AwaitPhoto(second);
            ChatAvatars.SaveOwn(null);
            Verify(await right.Ping(left.Id,budget.Token));
            await AwaitPhoto("");
            left.RequestChatAvatar("");
            Verify(left.Profile.Messages.Length == 0 && right.Profile.Messages.Length == 0);
            ChatAvatars.SaveOwn(Picture(48));
            right.CheckAvatarAccess(left.Id, first);
        }
        finally
        {
            left.RequestChatAvatar("");
            ChatAvatars.SaveOwn(old);
        }
    }
}

sealed partial class LocalMessenger
{
    internal void CheckAvatarAccess(string peer, string hash)
    {
        Step("LAN avatars: invalid envelopes, replay, unchanged conditional request, rate and permission");
        incomingLimits.TryRemove(peer, out _);
        var ask = new Frame(1, AvatarGet, Guid.NewGuid(), Text:hash);
        Verify(ProcessChatFrame(peer,ask) == null); // not accepted by any non-LAN transport
        Verify(!ValidAvatarHash(null) && !ValidAvatarHash(hash.ToUpperInvariant()));
        Verify(!ValidAvatar(hash,new byte[AvatarLimit+1]));
        Verify(!ValidAvatar(new string('f',64),ChatAvatars.OwnBytes()));
        Verify(!RepliesTo(ask, new Frame(1,"ack",ask.Id)));
        Verify(AnswerAvatar(peer,ask with { GroupId=Guid.NewGuid() }) == null);
        Verify(AnswerAvatar(peer,ask with { Text=new string('A',64) }) == null);
        Verify(AnswerAvatar(peer,ask) is { Kind:AvatarResponse, Text:null } reply && reply.AvatarHash == hash);
        Verify(AnswerAvatar(peer,ask) == null);
        for (int i=1; i<8; i++) Verify(AnswerAvatar(peer,ask with { Id=Guid.NewGuid() }) != null);
        Verify(AnswerAvatar(peer,ask with { Id=Guid.NewGuid() }) == null);
        SetContactBlocked(peer,true);
        Verify(AnswerAvatar(peer,ask with { Id=Guid.NewGuid(), Text="" }) == null);
        SetContactBlocked(peer,false);
        Verify(AnswerAvatar(peer,ask with { Id=Guid.NewGuid(), Text="" }) is { Text:{ Length:>0 } });
        RemoveContact(peer);
        Verify(AnswerAvatar(peer,ask with { Id=Guid.NewGuid(), Text="" }) == null);
    }

    internal void CheckSignalLimits(string peer)
    {
        // Reset the clock-dependent budget only in the throwaway test copy.
        incomingLimits.TryRemove(peer, out _);
        var frame = new Frame(1, NetworkSignalKind, Guid.NewGuid(), Text: "Request");
        Verify(ReceiveFrame(peer, frame with { Text = "bad.data" }) == null);
        Verify(ReceiveFrame(peer, frame with { GroupId = Guid.NewGuid() }) == null);
        Verify(ReceiveFrame(peer, frame) == "ack" && ReceiveFrame(peer, frame) == "ack");
        for (int i = 1; i < 8; ++i)
            Verify(ReceiveFrame(peer, frame with { Id = Guid.NewGuid() }) == "ack");
        Verify(ReceiveFrame(peer, frame with { Id = Guid.NewGuid() }) == null);
    }
}
