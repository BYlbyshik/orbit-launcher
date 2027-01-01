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
            await CheckUnified(timeout.Token);
            return 0;
        }
        catch (Exception ex)
        {
            File.AppendAllText("result.txt", "FAIL " + ex.GetType().Name + " " + ex.Message + Environment.NewLine);
            return 1;
        }
    }

    sealed class Wire(string binding) : IOrbitChatWire
    {
        internal readonly System.Threading.Channels.Channel<byte[]> Inbox = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
        internal Wire Other = null!;
        internal bool LoseReceipt;
        internal bool IceUnavailable;
        internal int IceRequests;
        public Task<string?> Binding(CancellationToken token) => Task.FromResult<string?>(binding);
        public Task<bool> Send(byte[] packet, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (LoseReceipt && packet[0] == 3) return Task.FromResult(true);
            return Task.FromResult(Other.Inbox.Writer.TryWrite(packet));
        }
        public async Task<byte[]?> Receive(CancellationToken token) => await Inbox.Reader.ReadAsync(token);
        public Task<OrbitIceServer?> Ice(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref IceRequests);
            return Task.FromResult<OrbitIceServer?>(IceUnavailable ? null : new("loop","u","p","self","peer"));
        }
    }

    static async Task CheckCallRepair(LocalMessenger a, LocalMessenger b, Wire fromB, CancellationToken token)
    {
        int requests = fromB.IceRequests;
        Require(await b.Ping(a.Id,token) && await b.VerifyCallLan(a.Id,token), "Two authenticated paths");
        Require(await b.OrbitIce(a.Id,token,previous:CallMediaPath.Local) != null &&
            fromB.IceRequests == requests+1, "Broken LAN media switches to Orbit despite reachable LAN signaling");
        Require(await b.OrbitIce(a.Id,token,previous:CallMediaPath.Orbit) == null &&
            fromB.IceRequests == requests+1, "Broken Orbit media switches to verified LAN");
        Require(await b.OrbitIce(a.Id,token,answering:true) != null, "Orbit answer follows the offer");
        fromB.IceUnavailable = true;
        Require(await b.OrbitIce(a.Id,token,previous:CallMediaPath.Local) == null,
            "Unavailable Orbit gateway retains verified LAN");
        bool rejected = false;
        try { await b.OrbitIce(a.Id,token,answering:true); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected, "An Orbit answer cannot silently publish LAN candidates");
        fromB.IceUnavailable = false;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        requests = fromB.IceRequests;
        bool stopped = false;
        try { await b.OrbitIce(a.Id,cancelled.Token,previous:CallMediaPath.Local); }
        catch (OperationCanceledException) { stopped = true; }
        Require(stopped && requests == fromB.IceRequests,"Cancellation cannot allocate a media path");
        Pass("ICE repair switches paths per participant, respects answer type and cancellation");
    }

    static async Task CheckUnified(CancellationToken token)
    {
        using var a = Client("First",IPAddress.Loopback);
        using var b = Client("Second",IPAddress.Loopback);
        using var c = Client("Third",IPAddress.Loopback);
        b.Rename("Sam");
        c.Rename("Sam");
        a.AddContact(b.ContactCode());
        b.AddContact(a.ContactCode());
        a.SetContactAlias(b.Id,"Friend");
        async Task Wait(Func<bool> done)
        {
            while (!done()) await Task.Delay(20,token);
        }
        async Task Text(LocalMessenger sender,LocalMessenger receiver,string body)
        {
            var next = sender.QueueMessage(receiver.Id,body);
            await Wait(()=>sender.Profile.Messages.Any(m=>m.Id == next.Id && m.Delivered));
            Require(receiver.Profile.Messages.Count(m=>m.Id == next.Id && m.Peer == sender.Id && !m.Outgoing) == 1, "Exactly one copy of " + body);
        }
        async Task<(OrbitChatPipe Left,OrbitChatPipe Right, Wire Back)> Join(LocalMessenger x, LocalMessenger y, string group)
        {
            var binding = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var p = new Wire(binding);
            var q = new Wire(binding);
            p.Other = q;
            q.Other = p;
            var l = new OrbitChatPipe(x,p,group,y.Id,()=>{});
            var r = new OrbitChatPipe(y,q,group,x.Id,()=>{});
            l.Start();
            r.Start();
            await Wait(()=>l.Current && r.Current && x.HasOrbitRoute(y.Id) && y.HasOrbitRoute(x.Id));
            return (l,r,q);
        }
        await Text(a,b,"LAN");
        string testBinding = new string('1',64);
        Require(a.ConfirmOrbitProof(b.OrbitProof(testBinding),new string('2',64),"r","b",token)==null,"Reject stale session proof");
        Require(a.ConfirmOrbitProof(a.OrbitProof(testBinding),testBinding,"r","a",token)==null,"Reject reflected identity");
        var ab = await Join(a,b,"room");
        var ac = await Join(a,c,"room");
        Require(a.Profile.Contacts.Length == 2 && a.Profile.Contacts.Single(x=>x.Id==b.Id).Alias == "Friend" &&
            a.SavedOrbitContact("room",b.Id) == b.Id && a.SavedOrbitContact("room",c.Id)==c.Id, "Same nickname has two different identities");
        Require(a.ConfirmOrbitProof(c.OrbitProof(testBinding),testBinding,"room",b.Id,token)==null,"No reassignment");
        Pass("Signed session identity, two same-name contacts, preserving an alias, no remapping");
        Require(await a.OrbitIce(b.Id,token)==null,"Authenticated LAN preferred");
        await CheckCallRepair(a,b,ab.Back,token);
        b.Enable(false);
        Require(await a.OrbitIce(b.Id,token)!=null,"Fail over from a stale LAN route before making the call");
        Require(await a.OrbitIce(b.Id,token,previous:CallMediaPath.Orbit)!=null,
            "Stale host address cannot replace a verified Orbit edge");
        Require(!await b.VerifyCallLan(a.Id,token) && await b.OrbitIce(a.Id,token,previous:CallMediaPath.Orbit)!=null,
            "LAN disabled stays disabled during ICE repair");
        a.Enable(false);
        c.Enable(false);
        await Text(a,b,"Orbit");
        await Text(b,a,"Return");
        var bc = await Join(b,c,"room");
        Require(a.Listening && b.Listening && c.Listening && !a.LanListening && !b.LanListening && !c.LanListening,
            "No LAN listeners and no VPN");
        await CheckGroup(a,b,c,token,true);
        a.Enable(true);
        b.Enable(true);
        a.AddContact(b.ContactCode());
        b.AddContact(a.ContactCode());
        ab.Back.LoseReceipt = true;
        await Text(a,b,"Retry");
        ab.Back.LoseReceipt = false;
        Require(a.Profile.Contacts.Length==2 && b.Profile.Messages.Count(m=>m.Peer==a.Id && m.GroupId==null)==4,
            "Lost direct receipt, same frame retried via TLS exactly once");
        Pass("LAN to Orbit and back, duplicate suppression across competing paths");
        a.SetContactBlocked(b.Id,true);
        Require(!a.HasOrbitRoute(b.Id) && !await a.Ping(b.Id,token),"Block overrides native route");
        bool blocked = false;
        try { await a.OrbitIce(b.Id,token,previous:CallMediaPath.Local); }
        catch (InvalidOperationException) { blocked = true; }
        Require(blocked && !await a.VerifyCallLan(b.Id,token),"Block prevents ICE repair on both routes");
        a.SetContactBlocked(b.Id,false);
        a.Enable(false);
        b.Enable(false);
        foreach (var route in new[]{ab,ac,bc}) {route.Left.Stop(); route.Right.Stop();}
        await Wait(()=>!a.Listening && !b.Listening && !c.Listening);
        var saved=ChatProfileStorage.Load(Path.Combine(Catalog.Data,"First","profile.json"));
        Require(saved.RoomLinks.Any(x=>x.Room=="room" && x.Contact==b.Id) &&
            saved.Messages.Count(x=>x.Peer==b.Id && x.GroupId==null)==4,"Saved unified history and membership");
        var offline = a.QueueMessage(b.Id,"offline");
        var direct = await Join(a,b,"");
        await Wait(()=>a.Profile.Messages.Any(m=>m.Id==offline.Id && m.Delivered));
        Require(b.Profile.Messages.Count(m=>m.Id==offline.Id)==1 && a.Profile.Contacts.Length==2,"Outbox drained to same identity on direct pair");
        direct.Left.Stop();
        direct.Right.Stop();
        Pass("History retained offline, block enforced and outbox resumed through another path");
    }

    static async Task CheckGroup(LocalMessenger a, LocalMessenger b, LocalMessenger c, CancellationToken token, bool orbit = false)
    {
        if (!orbit) { b.AddContact(c.ContactCode()); c.AddContact(b.ContactCode()); }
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
        async Task CheckRoster(LocalMessenger viewer, params LocalMessenger[] participants)
        {
            var roster = await viewer.GroupCallMembers(room.Id, token);
            if (participants.Length == 0) Require(roster == null, "No stale group call after everyone leaves");
            else Require(roster?.Session == session && roster.Members.Length == participants.Length &&
                roster.Members.ToHashSet().SetEquals(participants.Select(p => p.Id)), "Only confirmed participants in the group call");
        }
        await CheckRoster(c, a);
        // A competing session must neither replace the selected call nor
        // prevent a delayed answer from its actual participants.
        var separate=Guid.NewGuid();
        b.AdvertiseGroupCall(room.Id,separate);
        Require(await c.CheckGroupJoin(room,session,token)==null,"Join session A in a split call");
        Require(await c.CheckGroupJoin(room,separate,token)==null,"Join session B in a split call");
        Require(await c.CheckGroupJoin(room,Guid.NewGuid(),token)!=null,"Reject an expired Join click");
        b.RetireGroupCall(separate);
        Pass("Join checks the displayed session even with a competing active call");
        foreach (var peer in new[]{ b, c })
        {
            await Signal(a, peer, ChatCallAction.Invite);
            if (peer == c) await CheckRoster(c, a, b);
            Require(await peer.FindGroupCall(room,token) == session, "Find the same active call");
            await Signal(peer, a, ChatCallAction.Join);
            await Signal(a, peer, ChatCallAction.Ready);
            peer.AdvertiseGroupCall(room.Id, session);
        }
        await Signal(c,b,ChatCallAction.Join);
        await Signal(b,c,ChatCallAction.Ready);
        await CheckRoster(b, a, b, c);
        Require(await b.GroupCallMembers(Guid.NewGuid(), token) == null, "No roster in an unknown group");
        // Synthetic SDP exercises the real call signaling, not an audio encoder.
        foreach (var (left,right) in new[]{ (a,b), (a,c), (b,c) })
        {
            await Signal(left, right, ChatCallAction.Offer, "v=0\r\ns=synthetic-offer\r\n");
            await Signal(right, left, ChatCallAction.Answer, "v=0\r\ns=synthetic-answer\r\n");
        }
        var lan = await a.CallAddresses(b.Id, token);
        var vpn = await a.CallAddresses(c.Id, token);
        if (orbit) Require(lan.Length == 0 && vpn.Length == 0 && await a.OrbitIce(b.Id,token) != null, "Orbit-only media route");
        else Require(lan.Contains("127.0.0.1") && vpn.Contains("127.0.0.2") && !vpn.Contains("127.0.0.1"),
            "Authenticated addresses supplied to WebRTC, excluding the stale address");
        Pass("Shared call ID, joins and offer/answer on three edges, correct per-peer WebRTC addresses");

        await Signal(a,b,ChatCallAction.End);
        await Signal(a,c,ChatCallAction.End);
        a.RetireGroupCall(session);
        await CheckRoster(c, b, c);
        if (!orbit) a.Enable(false);
        Require(await b.FindGroupCall(room, token) == session, "Call survives group creator leaving");
        await Signal(b,c,ChatCallAction.End);
        await Signal(c,b,ChatCallAction.End);
        b.RetireGroupCall(session);
        c.RetireGroupCall(session);
        await CheckRoster(b);
        Pass("Group call roster excludes unanswered invites, follows joins and departures, clears at end");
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
