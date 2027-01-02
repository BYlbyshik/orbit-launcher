using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    // One authenticated identity, potentially several simultaneous paths.
    // The certificate is the same one used for LAN mutual TLS. We only exchange
    // proofs inside a verified Orbit edge, never in LAN discovery or room ads.
    readonly ConcurrentDictionary<OrbitChatPipe, string> orbitRoutes = new();
    sealed record IdentityProof(byte[] Certificate, byte[] Proof, string Name);
    static byte[] ProofInput(string binding, string name, string fingerprint) =>
        Encoding.UTF8.GetBytes("Orbit/ChatIdentity/1\n" + binding + "\n" + fingerprint + "\n" + name);

    internal byte[] OrbitProof(string binding)
    {
        var name = Profile.Name;
        using var key = certificate.GetECDsaPrivateKey() ?? throw new CryptographicException();
        return JsonSerializer.SerializeToUtf8Bytes(new IdentityProof(certificate.RawData,
            key.SignData(ProofInput(binding,name,Id),HashAlgorithmName.SHA256),name));
    }

    internal string? ConfirmOrbitProof(byte[] proof, string binding, string room, string member, CancellationToken token, string? expectedPeer = null)
    {
        token.ThrowIfCancellationRequested();
        if (binding.Length != 64 || !binding.All(char.IsAsciiHexDigit) ||
            proof.Length > 4079 || JsonSerializer.Deserialize<IdentityProof>(proof) is not
            { Certificate.Length: >0 and <=2048, Proof.Length:64, Name.Length: >0 and <=48 } identity ||
            string.IsNullOrWhiteSpace(identity.Name) || identity.Name.Any(char.IsControl) ||
            X509Certificate2.GetCertContentType(identity.Certificate) != X509ContentType.Cert) return null;
        using var cert = new X509Certificate2(identity.Certificate);
        string peer = ChatIdentity.Fingerprint(cert);
        if (expectedPeer != null && (peer != expectedPeer || !KnowsOrbitContact(peer))) return null;
        if (peer == Id || IsBlocked(peer) || !cert.RawData.AsSpan().SequenceEqual(identity.Certificate)) return null;
        using var key = cert.GetECDsaPublicKey();
        if (key == null || key.KeySize != 256 || !key.VerifyData(ProofInput(binding,identity.Name,peer),
            identity.Proof,HashAlgorithmName.SHA256)) return null;
        return BindOrbitContact(peer,identity.Name,room,member,token) ? peer : null;
    }

    internal string? SavedOrbitContact(string room, string member)
    {
        var profile = Profile;
        return profile.RoomLinks.FirstOrDefault(x => x.Room == room && x.Member == member)?.Contact;
    }

    internal bool BindOrbitContact(string id, string name, string room, string member, CancellationToken token)
    {
        bool ok = false;
        Change(value =>
        {
            if (token.IsCancellationRequested || disposed || IsBlocked(value,id)) return value;
            var links = value.RoomLinks;
            var prior = room.Length > 0 ? links.FirstOrDefault(x => x.Room == room && x.Member == member) : null;
            // Do not redirect a previous contact's history if the friend
            // replaced their profile or a different device joins this slot.
            if (prior != null && prior.Contact != id) return value;
            var peers = value.Contacts;
            if (peers.All(c => c.Id != id))
            {
                if (peers.Length >= ContactLimit || prior != null) return value;
                peers = peers.Append(new ChatContact(id,name,[])).ToArray();
            }
            if (room.Length > 0 && prior == null)
                links = links.Append(new ChatRoomLink(room,member,id)).TakeLast(512).ToArray();
            ok = true;
            return links == value.RoomLinks && peers == value.Contacts ? value :
                value with { Contacts=peers, RoomLinks=links };
        });
        return ok;
    }

    internal bool ImportOrbitText(string peer,NetworkTextLine[] history,int unread)
    {
        bool ok = false;
        Change(value =>
        {
            if (IsBlocked(value,peer) || value.Contacts.All(c=>c.Id != peer)) return value;
            var ids = history.Reverse().Where(x=>!x.Mine).Take(unread).Select(x=>x.Id).ToHashSet();
            foreach (var line in history)
            {
                if (!Guid.TryParseExact(line.Id,"N",out var id) || id == Guid.Empty ||
                    !NetworkCoordination.ValidText(line.Body)) continue;
                var receipt = new ChatReceipt(id,peer,null);
                if (value.Messages.Any(m=>m.Peer==peer && m.Id==id && m.GroupId==null && m.Outgoing==line.Mine) ||
                    (!line.Mine && value.Receipts.Contains(receipt)) ||
                    (line.Mine && (ConflictingSubmission(value,id,null) || value.Messages.Any(m=>m.Id==id && m.Outgoing)))) continue;
                value=Append(value,new ChatMessage(id,peer,line.Body,line.At.ToUniversalTime(),line.Mine,true)
                    { Unread=!line.Mine && ids.Contains(line.Id) });
                if (!line.Mine) value=value with { Receipts=value.Receipts.Append(receipt).TakeLast(4096).ToArray() };
            }
            ok=true;
            return value;
        });
        return ok;
    }

    internal bool RegisterOrbit(OrbitChatPipe pipe)
    {
        lock (networkLock)
        {
            if (disposed || !pipe.Current || pipe.Peer is not { } id || Contact(id) == null) return false;
            listening ??= new CancellationTokenSource();
            orbitRoutes[pipe] = id;
            deliveryDelays.Clear();
        }
        OrbitDiagnostics.Record("chat","route",pipe.Room.Length == 0 ? "direct-online" : "room-online");
        WakeOutbox();
        WakeFiles();
        WakeNameSync();
        Changed?.Invoke();
        return true;
    }

    internal void UnregisterOrbit(OrbitChatPipe pipe)
    {
        lock (networkLock)
        {
            if (!orbitRoutes.TryRemove(pipe,out _)) return;
            if (!Listening) StopChatBudget();
        }
        OrbitDiagnostics.Record("chat","route",pipe.Room.Length == 0 ? "direct-offline" : "room-offline");
        Changed?.Invoke();
    }

    internal bool HasOrbitRoute(string peer) => OrbitRoute(peer) != null;
    OrbitChatPipe? OrbitRoute(string peer)
    {
        if (orbitRoutes.IsEmpty || Contact(peer) == null) return null;
        OrbitChatPipe? best = null;
        foreach (var (pipe,id) in orbitRoutes)
        {
            if (id != peer || !pipe.Current) continue;
            // Both ends make the same choice if a direct session and a room
            // coexist. A pair's private media relay is scoped to one edge.
            if (best == null || pipe.Room.Length > 0 && (best.Room.Length == 0 ||
                string.CompareOrdinal(pipe.Room,best.Room)<0)) best = pipe;
        }
        return best;
    }

    bool RecentLan(string peer) => LanListening && seen.TryGetValue(peer,out var stamp) &&
        Environment.TickCount64 - stamp < 30000 && VerifiedRoutes(peer,30000).Any();
    internal enum PathKind { Unknown, Lan, Vpn, Network }

    internal PathKind ChatRouteKind(string peer)
    {
        if (RecentLan(peer) && VerifiedRoutes(peer,30000).FirstOrDefault() is { } route)
            return route.Address.StartsWith("10.215.",StringComparison.Ordinal) ? PathKind.Vpn : PathKind.Lan;
        return HasOrbitRoute(peer) || MobileRoute(peer)!=null ? PathKind.Network : PathKind.Unknown;
    }

    internal string ChatPath(string peer) => PathLabel(ChatRouteKind(peer));

    internal static string PathLabel(PathKind path) => path switch
    {
        PathKind.Lan => "На связи · локальная сеть",
        PathKind.Vpn => "На связи · VPN",
        PathKind.Network => "На связи · Orbit Network",
        _ => "На связи"
    };

    internal async Task<bool> VerifyCallLan(string peer, CancellationToken token)
    {
        if (!LanListening || Contact(peer) is not { } friend) return false;
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(400);
        using var connection = await Fastest(friend, probe.Token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (connection == null || !LanListening || Contact(peer) == null)
        {
            OrbitDiagnostics.Record("call","lan-probe",probe.IsCancellationRequested ? "timeout" : "unavailable");
            seen.TryRemove(peer,out _);
            return false;
        }
        OrbitDiagnostics.Record("call","lan-probe","reachable");
        RememberRoute(peer, connection.Route);
        return true;
    }

    internal async Task<OrbitIceServer?> OrbitIce(string peer, CancellationToken token, bool answering = false,
        CallMediaPath? previous = null)
    {
        token.ThrowIfCancellationRequested();
        if (Contact(peer) == null) throw new InvalidOperationException("Контакт недоступен.");
        var pipe = OrbitRoute(peer);
        if (pipe == null && (answering || (previous != CallMediaPath.Orbit && LanListening))) return null;

        // A successful TCP handshake is not evidence that LAN media survived.
        // During ICE repair try the other verified path first, per participant.
        // The answerer must always match the offer, never negotiate a second call.
        bool tryLanFirst = !answering && (previous == CallMediaPath.Orbit ||
            previous == null && RecentLan(peer));
        if (tryLanFirst && await VerifyCallLan(peer,token).ConfigureAwait(false)) return null;
        OrbitIceServer? ice = null;
        if (pipe != null)
        {
            ice = await pipe.Ice(token).ConfigureAwait(false);
            if (ice == null && pipe.Current)
            {
                await Task.Delay(150,token).ConfigureAwait(false);
                ice = await pipe.Ice(token).ConfigureAwait(false);
            }
        }
        token.ThrowIfCancellationRequested();
        if (ice != null && pipe == OrbitRoute(peer)) return ice;
        if (!answering && !tryLanFirst && await VerifyCallLan(peer,token).ConfigureAwait(false)) return null;
        OrbitDiagnostics.Record("call","orbit-media",pipe == null ? "no-route" : "unavailable");
        throw new InvalidOperationException("Не удалось открыть медиаканал Orbit.");
    }

    Task<byte[]?> OrbitFileRequest(string peer,byte[] request,CancellationToken token) =>
        OrbitRoute(peer)?.Send(request,true,token) ?? Task.FromResult<byte[]?>(null);

    internal Task<byte[]?> OnOrbitFile(OrbitChatPipe pipe,string peer,byte[] request,CancellationToken token) =>
        pipe.Current && orbitRoutes.TryGetValue(pipe,out var id) && id == peer && Contact(peer) != null
            ? ReceiveOrbitFile(peer,request,token) : Task.FromResult<byte[]?>(null);

    // Transport carries the same frame and receipt IDs as LAN. Do not copy
    // LAN addresses or listen ports across an internet-only connection.
    Frame WithOrbitName(Frame frame) => frame with
    {
        AdvertisedName = Profile.Name, NameRevision = Math.Max(1,Profile.NameRevision), ListenPort=0, Addresses=null
    };

    internal byte[]? OnOrbitFrame(OrbitChatPipe pipe,string peer,byte[] packet)
    {
        try
        {
            if (!pipe.Current || !orbitRoutes.TryGetValue(pipe,out var id) || id != peer || Contact(peer) == null ||
                JsonSerializer.Deserialize<Frame>(packet) is not { Version:1, Kind:not null } frame ||
                frame.Id == Guid.Empty || frame.ListenPort != 0 || frame.Addresses != null) return null;
            var reply = ProcessChatFrame(peer,frame);
            if (reply == null || !pipe.Current || Contact(peer) == null) return null;
            RememberName(peer,frame);
            return JsonSerializer.SerializeToUtf8Bytes(WithOrbitName(reply));
        }
        catch (Exception ex) when (OrbitChatPipe.Failure(ex)) { return null; }
    }

    async Task<Frame?> DeliverChatFrame(ChatContact contact, Frame request,CancellationToken token)
    {
        string peer = contact.Id;
        async Task<Frame?> Local(CancellationToken cancel)
        {
            if (!LanListening) return null;
            var result = request.Kind is "text" or "group-text" or "ping" or "group-call-state" or "direct-call-state" or "file-offer" or "file-cancel" or RepeatableCall
                ? await FirstReceipt(contact, request, cancel).ConfigureAwait(false)
                : await ExchangeOnRoute(Fastest(contact,cancel),request,cancel,
                    request.Kind == NetworkSignalKind ? (_,_) => Task.FromResult(Contact(peer) != null) : null).ConfigureAwait(false);
            if (result == null || cancel.IsCancellationRequested) return null;
            seen[peer] = Environment.TickCount64;
            RememberRoute(peer,result.Route);
            if (result.Reply.ListenPort == result.Route.Port) RememberRouteHints(peer,result.Reply);
            ObserveAvatar(peer,result.Reply);
            return result.Reply;
        }
        if (OrbitRoute(peer) is not { } pipe)
        {
            if (request.Kind != "text" || request.GroupId != null || MobileRoute(peer) is not { } phone ||
                !NetworkCoordination.ValidText(request.Text ?? "")) return await Local(token).ConfigureAwait(false);
            // Give a known nearby route a head start. Do not start a parallel
            // copy via LAN once an OG3 send has been admitted to the queue.
            if (RecentLan(peer))
            {
                using var headStart = CancellationTokenSource.CreateLinkedTokenSource(token);
                headStart.CancelAfter(550);
                try
                {
                    if (await Local(headStart.Token).ConfigureAwait(false) is { } receipt) return receipt;
                }
                catch (Exception ex) when (NetworkError(ex) && !token.IsCancellationRequested) { }
            }
            token.ThrowIfCancellationRequested();
            return await DeliverMobileText(phone,request,token).ConfigureAwait(false);
        }
        async Task<Frame?> Native(CancellationToken cancel)
        {
            var bytes = await pipe.Send(JsonSerializer.SerializeToUtf8Bytes(WithOrbitName(request)),false,cancel).ConfigureAwait(false);
            if (bytes == null || Contact(peer) == null || !pipe.Current) return null;
            return JsonSerializer.Deserialize<Frame>(bytes) is { Version:1 } reply && reply.Id == request.Id &&
                RepliesTo(request,reply) ? reply : null;
        }
        if (!LanListening || !CandidateRoutes(contact).Any() && contact.TailnetName == null)
            return await Native(token).ConfigureAwait(false);

        // A live LAN path gets a short head start. A stale address must not
        // hold up the call or outbox. Both paths use the same receipt ID.
        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool localFirst = RecentLan(peer) || request.Kind == "ping";
        var first = localFirst ? Local(race.Token) : Native(race.Token);
        if (await Task.WhenAny(first,Task.Delay(160,race.Token)).ConfigureAwait(false) == first &&
            await first.ConfigureAwait(false) is { } immediate) return immediate;
        token.ThrowIfCancellationRequested();
        if (request.Kind == RepeatableCall)
            OrbitDiagnostics.Record("chat","try-fallback",localFirst ? "orbit" : "lan");
        var second = localFirst ? Native(race.Token) : Local(race.Token);
        var winner = await Task.WhenAny(first,second).ConfigureAwait(false);
        var response = await winner.ConfigureAwait(false);
        if (response == null) return await (winner == first ? second : first).ConfigureAwait(false);
        race.Cancel();
        // A successful fallback invalidates stale LAN presence immediately.
        if (winner == (localFirst ? second : first)) seen.TryRemove(peer,out _);
        return response;
    }
}
