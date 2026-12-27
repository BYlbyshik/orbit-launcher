using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Standalone fixture for Check-MixedNetwork.ps1. The source and destination of
// the VPN leg are loopback aliases. The real adapter gate is tested separately
// and is never bypassed by production code. No camera, microphone or VPN starts.
static class MixedNetworkChecks
{
    internal static void Require(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException(step);
    }

    internal static void Pass(string step) => File.AppendAllText("result.txt", "PASS " + step + Environment.NewLine);

    static LocalMessenger Client(string name, IPAddress address)
    {
        Require(IPAddress.IsLoopback(address), "Fixture must use loopback");
        using var created = ChatIdentity.Create();
        byte[] bytes = created.Export(X509ContentType.Pfx);
        X509Certificate2 certificate;
        try { certificate = new(bytes, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        var client = new LocalMessenger(Path.Combine(Catalog.Data, name), certificate, () => [address], 0);
        client.Rename(name);
        client.Enable(true);
        Require(client.Listening && !client.Discovering, "Isolated listener");
        return client;
    }

    static async Task<int> Main(string[] args)
    {
        if (args is not ["--mixed-network-check"] ||
            !Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-mixed-", StringComparison.Ordinal)) return 2;
        try
        {
            typeof(Catalog).GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, Path.Combine(Environment.CurrentDirectory, "test-data"));
            LocalMessenger.CheckOrbitPriority();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var a = Client("Host", IPAddress.Loopback);
            using var b = Client("LAN", IPAddress.Loopback);
            using var c = Client("Orbit", IPAddress.Parse("127.0.0.2"));
            await a.CheckMixedIdentity(b, c, timeout.Token);
            await CheckGroup(a, b, c, timeout.Token);
            return 0;
        }
        catch (Exception ex)
        {
            File.AppendAllText("result.txt", "FAIL " + ex.GetType().Name + " " + ex.Message + Environment.NewLine);
            return 1;
        }
    }

    static async Task CheckGroup(LocalMessenger a, LocalMessenger b, LocalMessenger c, CancellationToken token)
    {
        b.AddContact(c.ContactCode());
        c.AddContact(b.ContactCode());
        var room = a.CreateGroup("Mixed", [b.Id, c.Id]);
        Require(await a.InviteGroup(room.Id, token) == 2, "Two invitations");
        b.DecideGroup(room.Id, true);
        c.DecideGroup(room.Id, true);
        LocalMessenger[] clients = [a, b, c];
        foreach (var sender in clients)
        {
            string body = "from " + sender.Profile.Name;
            Require(await sender.SendGroup(room.Id, body, token), "Deliver group text");
            foreach (var peer in clients.Where(other => other != sender))
                Require(peer.Profile.Messages.Count(m => !m.Outgoing && m.Peer == sender.Id &&
                    m.GroupId == room.Id && m.Text == body) == 1, "Exactly one copy per recipient");
        }
        Pass("Three-way group invitations and messages on both routes");

        var session = Guid.NewGuid();
        var members = clients.ToDictionary(p => p, _ => Guid.NewGuid());
        var calls = clients.ToDictionary(p => p, _ => new ConcurrentQueue<ChatCallSignal>());
        foreach (var client in clients)
            client.CallSignalReceived += calls[client].Enqueue;
        async Task Signal(LocalMessenger from, LocalMessenger to, ChatCallAction action, string? sdp = null)
        {
            var target = action == ChatCallAction.Invite ? (Guid?)null : members[to];
            Require(await from.SendCall(to.Id, session, action, sdp, token, room.Id,
                member:members[from], target:target), "Send " + action);
            Require(calls[to].TryDequeue(out var result) && result.Action == action && result.Group == room.Id &&
                result.Session == session && result.Member == members[from] && result.Target == target &&
                result.Peer == from.Id && result.Description == sdp && result.ScreenAudio, "Receive " + action);
        }

        Require(await a.CoordinateGroupCall(room,session,token) == null, "Reserve a new call");
        a.AdvertiseGroupCall(room.Id,session);
        a.ClearGroupCallProposal(session);
        foreach (var peer in new[]{ b, c })
        {
            await Signal(a, peer, ChatCallAction.Invite);
            Require(await peer.FindGroupCall(room,token) == session, "Find the same active call");
            await Signal(peer, a, ChatCallAction.Join);
            await Signal(a, peer, ChatCallAction.Ready);
            peer.AdvertiseGroupCall(room.Id, session);
        }
        await Signal(c,b,ChatCallAction.Join);
        await Signal(b,c,ChatCallAction.Ready);
        // Synthetic SDP exercises the real call signaling, not an audio encoder.
        foreach (var (left,right) in new[]{ (a,b), (a,c), (b,c) })
        {
            await Signal(left, right, ChatCallAction.Offer, "v=0\r\ns=synthetic-offer\r\n");
            await Signal(right, left, ChatCallAction.Answer, "v=0\r\ns=synthetic-answer\r\n");
        }
        var lan = await a.CallAddresses(b.Id, token);
        var vpn = await a.CallAddresses(c.Id, token);
        Require(lan.Contains("127.0.0.1") && vpn.Contains("127.0.0.2") && !vpn.Contains("127.0.0.1"),
            "Authenticated addresses supplied to WebRTC, excluding the stale address");
        Pass("Shared call ID, joins and offer/answer on three edges, correct per-peer WebRTC addresses");

        await Signal(a,b,ChatCallAction.End);
        await Signal(a,c,ChatCallAction.End);
        a.RetireGroupCall(session);
        a.Enable(false);
        Require(await b.FindGroupCall(room, token) == session, "Call survives group creator leaving");
        await Signal(b,c,ChatCallAction.End);
        await Signal(c,b,ChatCallAction.End);
        b.RetireGroupCall(session);
        c.RetireGroupCall(session);
        Require(calls.Values.All(q => q.IsEmpty), "No duplicate signaling");
        Pass("Creator disconnected, remaining pair found the session and ended normally");
    }
}

sealed partial class LocalMessenger
{
    internal static void CheckOrbitPriority()
    {
        // This instance is never enabled. The nine IPs exist only in this array.
        var fake = Enumerable.Range(1,9).Select(slot => IPAddress.Parse("10.215.1." + slot)).ToArray();
        using var sample = new LocalMessenger(Path.Combine(Catalog.Data,"many"),ChatIdentity.Create(),() => fake,0);
        sample.PreferOrbitAdapter(fake[8].ToString());
        MixedNetworkChecks.Require(sample.AddressSet().SequenceEqual(fake.Take(7).Append(fake[8])),
            "Priority for active Orbit adapter with eight other addresses");
        sample.PreferOrbitAdapter(null);
        MixedNetworkChecks.Require(!sample.Listening && sample.AddressSet().SequenceEqual(fake.Take(8)),
            "Restore original order without extra binding");
        MixedNetworkChecks.Pass("Listener priority for a ninth adapter, original order restored");
    }

    internal async Task CheckMixedIdentity(LocalMessenger b, LocalMessenger c, CancellationToken token)
    {
        void Check(bool ok,string step) => MixedNetworkChecks.Require(ok,step);
        var source = routes.Single();
        var lan = b.routes.Single();
        var vpn = c.routes.Single();
        Check(source.IsValid && lan.IsValid && vpn.IsValid && IPAddress.IsLoopback(source.Ip!) &&
            IPAddress.IsLoopback(lan.Ip!) && IPAddress.IsLoopback(vpn.Ip!), "Loopback fixture");
        Task<string?> Identify() => ConfirmOrbitEndpoint(source.Ip!, vpn.Ip!, source.Port, vpn.Port, token);
        AddContact(b.ContactCode());
        b.AddContact(ContactCode());
        Check(await Ping(b.Id, token), "LAN known");
        Check(!UsesOrbitAdapter(source.Ip!,vpn.Ip!), "Reject non-Orbit interface in production");
        Check(await Identify() == null, "Unknown VPN contact rejected");
        // Simulate a known contact with an obsolete address which now belongs to B.
        AddContact(new ChatContact(c.Id, "Orbit", [lan]).Code());
        SetContactAlias(c.Id, "My alias");
        Check(await Identify() == null, "One-sided trust rejected");
        Check(!await Ping(c.Id, token), "Certificate mismatch on stale address rejected");
        c.AddContact(ContactCode());
        SetContactBlocked(c.Id,true);
        Check(await Identify() == null, "Local block");
        SetContactBlocked(c.Id,false);
        c.SetContactBlocked(Id,true);
        Check(await Identify() == null, "Remote block");
        c.SetContactBlocked(Id,false);
        var matched = await Identify();
        Check(matched == c.Id, "Known VPN contact over a custom listener port");
        UseOrbitRoute(matched!,vpn);
        Check(await Ping(c.Id,token) && Profile.Contacts.Length == 2 &&
            Contact(c.Id) is { Alias:"My alias" } saved && saved.Routes.SequenceEqual([lan]) &&
            !Discovering && !b.Discovering && !c.Discovering, "Only the in-memory route changed");
        MixedNetworkChecks.Pass("Mutual TLS and ACK, unknown, stale, one-way and blocked peers, custom port, profile preserved");
    }
}
