using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Android uses OG3's text and media channels. Advertising a desktop native
// pipe to it would also redirect file, group and call RPCs it cannot handle.
sealed partial class LocalMessenger
{
    sealed record RoomProof(byte[] Certificate, byte[] Proof, string Platform);
    internal sealed record RoomPrincipal(string Contact, string Platform);

    static byte[] RoomProofInput(string binding, string room, string from, string to, string id, string platform) =>
        Encoding.UTF8.GetBytes($"Orbit/RoomChat/1\n{binding}\n{room}\n{from}\n{to}\n{id}\n{platform}");

    internal string CreateRoomProof(string binding, string room, string self, string member)
    {
        using var key = certificate.GetECDsaPrivateKey() ?? throw new CryptographicException();
        var content = RoomProofInput(binding, room, self, member, Id, "windows");
        var signature = key.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return JsonSerializer.Serialize(new RoomProof(certificate.RawData, signature, "windows"));
    }

    internal RoomPrincipal? CheckRoomProof(string raw, string binding, string room, string self, string member)
    {
        try
        {
            if (binding.Length != 64 || !binding.All(char.IsAsciiHexDigit) || raw.Length is < 1 or > 2400 ||
                !CoordinationPeer.ValidId(room,24) || !CoordinationPeer.ValidId(self,24) ||
                !CoordinationPeer.ValidId(member,24) || member == self ||
                JsonSerializer.Deserialize<RoomProof>(raw) is not
                { Platform: "android" or "windows", Certificate.Length: > 0 and <= 1660, Proof.Length: >= 8 and <= 72 } input ||
                X509Certificate2.GetCertContentType(input.Certificate) != X509ContentType.Cert) return null;
            using var cert = new X509Certificate2(input.Certificate);
            string id = ChatIdentity.Fingerprint(cert);
            var now = DateTime.UtcNow;
            if (id == Id || !cert.RawData.AsSpan().SequenceEqual(input.Certificate) ||
                now < cert.NotBefore.ToUniversalTime() || now > cert.NotAfter.ToUniversalTime()) return null;
            using var key = cert.GetECDsaPublicKey();
            if (key == null || key.KeySize != 256 ||
                !key.VerifyData(RoomProofInput(binding,room,member,self,id,input.Platform), input.Proof,
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) return null;
            return new(id,input.Platform);
        }
        catch (Exception ex) when (OrbitChatPipe.Failure(ex)) { return null; }
    }

    // Only remember an existing, unblocked contact. Persisting a history
    // reference never enrolls a contact or creates a live route on its own.
    internal bool RememberRoomChat(string room, string member, string contact, CancellationToken token)
    {
        bool ok = false;
        Change(value =>
        {
            if (disposed || token.IsCancellationRequested || IsBlocked(value,contact) ||
                !value.Contacts.Any(c=>c.Id == contact)) return value;
            var old = value.RoomLinks.FirstOrDefault(x=>x.Room == room && x.Member == member);
            if (old != null) { ok = old.Contact == contact; return value; }
            ok = true;
            return value with { RoomLinks = value.RoomLinks.Append(new ChatRoomLink(room,member,contact)).TakeLast(512).ToArray() };
        });
        return ok;
    }

    internal sealed class RoomDelivery(string peer, Func<Guid,string,CancellationToken,Task<bool>> send)
    {
        internal readonly string Peer = peer;
        internal readonly Func<Guid,string,CancellationToken,Task<bool>> Send = send;
    }
    readonly ConcurrentDictionary<RoomDelivery,byte> roomDeliveries = new();
    RoomDelivery? MobileRoute(string peer)
    {
        if (roomDeliveries.IsEmpty) return null;
        foreach (var route in roomDeliveries)
            if (route.Key.Peer == peer && Contact(peer) != null) return route.Key;
        return null;
    }

    internal bool UseRoomMedia(string peer) => !RecentLan(peer) && !HasOrbitRoute(peer) && MobileRoute(peer) != null;

    internal void RegisterRoomDelivery(RoomDelivery route)
    {
        lock (networkLock)
        {
            if (disposed || Contact(route.Peer) == null || !roomDeliveries.TryAdd(route,0)) return;
            listening ??= new CancellationTokenSource();
            deliveryDelays.TryRemove((route.Peer,route.Peer),out _);
        }
        OrbitDiagnostics.Record("chat","route","mobile-online");
        WakeOutbox();
        Changed?.Invoke();
    }

    internal void RemoveRoomDelivery(RoomDelivery route)
    {
        lock (networkLock)
        {
            if (!roomDeliveries.TryRemove(route,out _)) return;
            if (!Listening) StopChatBudget();
        }
        OrbitDiagnostics.Record("chat","route","mobile-offline");
        Changed?.Invoke();
    }

    async Task<Frame?> DeliverMobileText(RoomDelivery path, Frame request, CancellationToken cancel)
    {
        if (request.Kind != "text" || request.GroupId != null || request.Text is not { } text ||
            !NetworkCoordination.ValidText(text) || cancel.IsCancellationRequested ||
            !roomDeliveries.ContainsKey(path) || Contact(path.Peer)==null) return null;
        return await path.Send(request.Id,text,cancel).ConfigureAwait(false) ? new Frame(1,"ack",request.Id) : null;
    }
}

internal sealed partial class GroupNetworkWindow
{
    sealed class RoomCheck(LocalMessenger service, string room, string self, GroupMember member)
    {
        internal readonly LocalMessenger Service = service;
        internal readonly string Room = room, Self = self, Member = member.ID, Ticket = member.Ticket, Binding = member.ChatBinding;
        internal readonly CancellationTokenSource Stop = new();
        internal string? Signed, Checked;
        internal LocalMessenger.RoomPrincipal? Principal;
        internal LocalMessenger.RoomDelivery? Route;
        internal string? Contact;
        internal bool Advertised, Busy;
        internal long Retry;
        internal void Detach()
        {
            Contact = null;
            if (Route != null) Service.RemoveRoomDelivery(Route);
            Route = null;
        }
    }

    readonly Dictionary<string,RoomCheck> roomChecks = new(StringComparer.Ordinal);

    bool Current(RoomCheck check) => !meshClosed && meshLoaded && !check.Stop.IsCancellationRequested &&
        Host.LocalService?.Invoke() == check.Service && mesh.Room == check.Room && mesh.Self == check.Self &&
        mesh.Established && mesh.Managed && !mesh.Revoked && !mesh.NeedsApproval &&
        mesh.Members.Any(m=>m.ID == check.Member && m.Linked && m.Approved && m.Ticket == check.Ticket &&
            m.ChatBinding == check.Binding);

    void DropCheck(RoomCheck check)
    {
        roomChecks.Remove(check.Member);
        check.Stop.Cancel();
        check.Detach();
        check.Stop.Dispose();
    }

    void ClearRoomChecks()
    {
        foreach (var item in roomChecks.Values.ToArray()) DropCheck(item);
    }

    internal string? ActiveRoomContact(string member)
    {
        if (roomChecks.TryGetValue(member,out var check) && check.Contact is { } id && Current(check) &&
            check.Service.KnowsOrbitContact(id)) return id;
        return null;
    }

    string? DirectoryContact(string member)
    {
        if (Host.CurrentSlot is not {Restorable:true} slot || slot.Room != mesh.Room || slot.Self != mesh.Self ||
            slot.ReturnPeers?.GetValueOrDefault(member) is not { } id || Host.LocalService?.Invoke() is not { } service ||
            !service.KnowsOrbitContact(id)) return null;
        return id;
    }

    void ReconcileRoomChecks()
    {
        foreach (var check in roomChecks.Values.ToArray())
            if (!Current(check)) DropCheck(check);
        if (!mesh.Managed || mesh.Revoked || mesh.NeedsApproval || Host.LocalService?.Invoke() is not { } service) return;
        foreach (var member in RemoteMembers)
        {
            if (!member.Linked || !member.Approved || member.Ticket.Length == 0 || member.ChatBinding.Length != 64) continue;
            if (!roomChecks.TryGetValue(member.ID,out var c))
                roomChecks[member.ID] = c = new(service,mesh.Room,mesh.Self,member);
            if (c.Contact is { } old && (!service.KnowsOrbitContact(old) || c.Checked != member.ChatProof)) c.Detach();
            if (c.Busy || Environment.TickCount64 < c.Retry) continue;
            if (!c.Advertised || member.ChatProof != "" && (member.ChatProof != c.Checked ||
                c.Contact == null && c.Principal is { } proof && service.KnowsOrbitContact(proof.Contact)))
                _ = ExchangeRoomIdentity(c,member.ChatProof);
        }
    }

    async Task ExchangeRoomIdentity(RoomCheck c, string remote)
    {
        c.Busy = true;
        var token = c.Stop.Token;
        try
        {
            if (!c.Advertised)
            {
                c.Signed ??= await Task.Run(()=>c.Service.CreateRoomProof(c.Binding,c.Room,c.Self,c.Member),token);
                if (!Current(c)) return;
                var result = await MeshCommand("chat-proof",c.Signed,c.Member,c.Ticket,c.Binding);
                if (!Current(c) || result is not {Error:""}) { c.Retry=Environment.TickCount64+2500; return; }
                c.Advertised=true;
                remote=mesh.Members.First(m=>m.ID==c.Member).ChatProof;
            }
            if (remote.Length == 0) return;
            if (remote != c.Checked)
            {
                c.Principal=await Task.Run(()=>c.Service.CheckRoomProof(remote,c.Binding,c.Room,c.Self,c.Member),token);
                c.Checked=remote;
            }
            if (!Current(c) || c.Principal is not { } proof || !c.Service.KnowsOrbitContact(proof.Contact)) return;
            string id=proof.Contact;
            if (DirectoryContact(c.Member) is { } pinned && pinned!=id ||
                c.Service.SavedOrbitContact(c.Room,c.Member) is { } saved && saved!=id ||
                Host.NativePeer(ThreadKey(c.Member)) is { } native && native!=id)
            { c.Retry=long.MaxValue; return; }
            if (!await Task.Run(()=>c.Service.RememberRoomChat(c.Room,c.Member,id,token),token) ||
                !Current(c) || !c.Service.KnowsOrbitContact(id) || !mesh.Members.Any(m=>m.ID==c.Member && m.ChatProof==remote)) return;
            c.Contact=id;
            if (proof.Platform=="android")
            {
                c.Route=new(id,(message,text,cancel)=>Dispatcher.InvokeAsync(
                    ()=>SendRoomMessage(c,message,text,cancel),System.Windows.Threading.DispatcherPriority.Normal,cancel).Task.Unwrap());
                c.Service.RegisterRoomDelivery(c.Route);
            }
            ImportRoomText(c.Member);
            Host.RoomContactReady(ThreadKey(c.Member),id);
        }
        catch (Exception ex) when (OrbitChatPipe.Failure(ex)) { c.Retry=Environment.TickCount64+5000; }
        finally { c.Busy=false; }
    }

    // Continue using the same message ID across a route switch. The group
    // send response only means queued. Delivery needs a matching remote ACK.
    async Task<bool> SendRoomMessage(RoomCheck check, Guid message, string text, CancellationToken cancel)
    {
        bool Ready() => !cancel.IsCancellationRequested && Current(check) && check.Contact is { } id &&
            check.Service.KnowsOrbitContact(id) && check.Service.Profile.Messages.Any(m=>m.Id==message &&
                m.Outgoing && m.Waiting && m.GroupId==null && m.Peer==id && m.Text==text);
        string key=message.ToString("N");
        bool Received() => mesh.Members.Any(m=>m.ID==check.Member && m.Ticket==check.Ticket &&
            m.TextReceipts.Contains(key,StringComparer.OrdinalIgnoreCase));
        if (!Ready()) return false;
        if (Received()) return true;
        var code=JsonSerializer.Serialize(new { ID=key, Text=text });
        var result=await MeshCommand("text",code,check.Member,check.Ticket);
        if (!Ready() || result==null) return false;
        if (Received()) return true;
        if (result.Error.Length>0) return false;
        foreach (int delay in new[]{100,220,440,750,1000,1000})
        {
            await Task.Delay(delay,cancel);
            if (!Ready()) return false;
            if (!Received() && meshGate.CurrentCount!=0) await MeshCommand("");
            if (Ready() && Received()) return true;
        }
        return false;
    }
}

sealed partial class TransportWindow
{
    internal void RoomContactReady(string key, string id)
    {
        InboxChanged();
        if (SelectedThread==key && !State.HasCall && ActiveRoomCall==null &&
            network?.LookupThread(key) is { IncomingCall:false,IncomingFile:false }) OpenContact?.Invoke(id);
    }

    internal bool OpenContactMedia(string contact)
    {
        if (network==null) return false;
        var item=network.RemoteMembers.FirstOrDefault(m=>m.Linked && m.Approved && m.MediaReady &&
            network.ActiveRoomContact(m.ID)==contact);
        if (item==null) return false;
        SelectThread(network.ThreadKey(item.ID),true);
        return true;
    }
}
