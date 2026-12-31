using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Orbit;

// An advert is not an invitation. Only a previously authenticated transport
// can deliver it. No address, STUN server, profile, or connection code in ads.
internal sealed record RoomSignal(string Type,string Room="",string Name="",bool Internet=false,
    string Run="",string Code="")
{
    public override string ToString() => nameof(RoomSignal);
    internal string Encode() => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this))
        .TrimEnd('=').Replace('+','-').Replace('/','_');
    static byte[] Decode(string s) => Convert.FromBase64String(
        s.Replace('-','+').Replace('_','/').PadRight((s.Length+3)/4*4,'='));
    internal static RoomSignal? Read(string payload)
    {
        if (payload.Length is < 1 or > 43000 || !payload.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_')) return null;
        try
        {
            if (JsonSerializer.Deserialize<RoomSignal>(Decode(payload)) is not
                {Room:not null,Name:not null,Run:not null,Code:not null} v) return null;
            if (v.Type=="profile")
                return v == new RoomSignal("profile",Name:v.Name) && v.Name.Length is > 0 and <= 48 &&
                    v.Name.Trim()==v.Name && !v.Name.Any(c=>char.IsControl(c) ||
                    char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format) ? v : null;
            if (v.Type=="query") return v==new RoomSignal("query") ? v : null;
            if (v.Room.Length!=24 || !v.Room.All(char.IsAsciiHexDigit)) return null;
            if (v.Type=="resume")
                return v.Name=="" && !v.Internet && CoordinationPeer.ValidId(v.Run,24) &&
                    v.Code.Length is > 0 and <=30000 ? v : null;
            if (v.Type=="withdraw") return v==new RoomSignal("withdraw",v.Room) ? v : null;
            if (v.Name.Length is 0 or > 60 || v.Name!=v.Name.Trim() ||
                v.Name.Any(c=>char.IsControl(c) || char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format)) return null;
            if (v.Type=="show") return v.Run=="" && v.Code=="" ? v : null;
            if (!Guid.TryParseExact(v.Run,"N",out _)) return null;
            if (v.Type is "ask" or "decline") return v.Code=="" ? v : null;
            if (v.Type is not ("offer" or "reply") ||
                OrbitJoinCode.Parse(v.Code) is not {Network:true} code || code.Value!=v.Code ||
                code.Answer!=(v.Type=="reply")) return null;
            // Bind automatic delivery to the exact network and route the user
            // picked. The core still validates the full card and session.
            using var card = JsonDocument.Parse(Decode(code.Value[4..]));
            var root=card.RootElement;
            if (root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("Room",out var room) ||
                room.GetString()!=v.Room || !root.TryGetProperty("Name",out var name) || name.GetString()!=v.Name ||
                (root.TryGetProperty("Extended",out var flag) && flag.GetBoolean())!=v.Internet) return null;
            return v;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { return null; }
    }
}

sealed partial class OrbitSession
{
    void ReceiveLanSignal(string peer,string data)
    {
        if (exiting || app.Dispatcher.HasShutdownStarted) return;
        _=app.Dispatcher.InvokeAsync(()=>transportWindow?.ReceiveSignal(peer,data));
    }

    void ConnectDirectory(TransportWindow center)
    {
        center.LocalService=()=>localChat;
        center.LoadContacts=GetLocalChat;
        center.PrepareContacts=()=>PrepareOrbitContacts(center);
        center.NetworkPreferences=settings;
        settings.Networks??=new();
        center.SaveNetworks=Save;
        var contacts=new ChatPresenceView(service=>service.Profile.Contacts.Select(c=>c.Id),
            center.RefreshNetworkDirectory,false);
        center.WatchDirectory=visible=>WatchChatPresence(contacts,visible);
        var reconnect=new ChatPresenceView(_=>center.ReturnContacts(),()=>{});
        center.WatchReturnContacts=visible=>WatchChatPresence(reconnect,visible);
        center.Closed+=(_,_)=>{WatchChatPresence(contacts,false);WatchChatPresence(reconnect,false);};
    }
}

sealed partial class TransportWindow
{
    internal Func<LocalMessenger?>? LocalService;
    internal Action<bool>? WatchDirectory;
    internal Action<bool>? WatchReturnContacts;
    internal IEnumerable<string> ReturnContacts() => network?.WaitingContacts() ?? [];
    bool networkUpdates;
    string? DirectPeer => ready && State.Verified && !State.Paused && link>=0 ? "direct/"+link : null;
    readonly Dictionary<string,(RoomSignal Signal,long Expiry)> cards = new(StringComparer.Ordinal);
    readonly SemaphoreSlim signalSenders = new(3,3);
    readonly CancellationTokenSource signalLifetime = new();

    internal string? NetworkPeerName(string peer)
    {
        if (peer.StartsWith("direct/",StringComparison.Ordinal))
            return peer==DirectPeer ? "Собеседник по прямой связи" : null;
        if (LocalService?.Invoke() is not { Listening:true } service || service.IsBlocked(peer)) return null;
        return service.Profile.Contacts.FirstOrDefault(c=>c.Id==peer)?.DisplayName;
    }

    internal IEnumerable<string> NetworkPeers()
    {
        if (DirectPeer is {} direct && NativePeer(DirectThread) == null) yield return direct;
        if (LocalService?.Invoke() is {Listening:true} service)
            foreach (var friend in service.Profile.Contacts)
                if (service.Online(friend.Id)) yield return friend.Id;
    }

    internal async Task<bool> SendSignal(string peer,RoomSignal message)
    {
        if (closed || NetworkPeerName(peer)==null) return false;
        string data=message.Encode();
        if (data.Length>43000) return false;
        if (peer==DirectPeer) return Post("network|"+link+"|"+data);
        if (LocalService?.Invoke() is not {} service) return false;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(signalLifetime.Token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await signalSenders.WaitAsync(limit.Token);
            try { return await service.SendNetworkSignal(peer,data,limit.Token); }
            finally { signalSenders.Release(); }
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or
            System.IO.IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException)
        { return false; }
    }

    internal void ReceiveSignal(string peer,string data)
    {
        if (closed || NetworkPeerName(peer)==null || RoomSignal.Read(data) is not {} msg) return;
        if (msg.Type=="resume")
        {
            if (peer!=DirectPeer) network?.ReceiveReturn(peer,msg);
            return;
        }
        if (msg.Type=="profile")
        {
            if (peer==DirectPeer && pairedName!=msg.Name)
            {
                pairedName=msg.Name;
                InboxChanged();
            }
            return;
        }
        if (msg.Type=="show")
        {
            bool different=!cards.TryGetValue(peer,out var old) || old.Signal!=msg;
            cards[peer]=(msg,Environment.TickCount64+80000);
            if (!different) return;
        }
        else if (msg.Type=="withdraw")
        {
            if (!cards.TryGetValue(peer,out var ad) || ad.Signal.Room!=msg.Room) return;
            cards.Remove(peer);
        }
        else { network?.OnSignal(peer,msg); return; }
        network?.RefreshDirectory();
        SetNetworkBadge();
    }

    internal IEnumerable<(string Peer,RoomSignal Room)> VisibleNetworks() =>
        cards.Where(c=>c.Value.Expiry>Environment.TickCount64 && NetworkPeerName(c.Key)!=null &&
             (c.Key != DirectPeer || NativePeer(DirectThread) == null))
             .Select(c=>(c.Key,c.Value.Signal));

    internal void SetNetworkBadge()
    {
        if (closed) return;
        bool update = network?.HasRequests==true || !networkVisible && VisibleNetworks().Any();
        if (networkUpdates==update) return;
        networkUpdates=update;
        DrawTabs();
    }

    internal void RefreshNetworkDirectory()
    {
        if (closed) return;
        foreach (var peer in cards.Where(c=>c.Value.Expiry<=Environment.TickCount64 ||
                     NetworkPeerName(c.Key)==null).Select(c=>c.Key).ToArray())
        {
            cards.Remove(peer);
            network?.RefreshDirectory();
        }
        network?.RefreshPeers();
        SetNetworkBadge();
    }
}
