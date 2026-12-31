using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    // One exchange per local profile, just as for manual OG3/GA3. The run ID
    // separates consecutive requests from the same friend. The host token is
    // still mandatory for the verification and permission steps.
    sealed class Joining(string peer,RoomSignal ad,bool owner)
    {
        internal readonly string Peer=peer;
        internal readonly RoomSignal Request=ad;
        internal readonly bool Owner=owner;
        internal string? Ticket,Member;
        internal bool Sent, Busy, Share;
        internal readonly long Started=Environment.TickCount64;
        internal string Alias="",Route="";
        internal bool Matches(string sender,RoomSignal msg) =>
            Peer==sender && Request==(msg with {Type="ask",Code=""});
    }

    readonly Dictionary<string,(RoomSignal Request,long Expires)> applications = new();
    readonly Dictionary<string,long> announced = new(), queried = new();
    readonly Dictionary<string,(string Run,long Until)> handled = new();
    readonly Dictionary<string,string> connectedNames = new();
    RoomSignal? advertising;
    Joining? joining;
    bool watchDirectory;
    internal bool HasRequests => applications.Count>0 || meshLoaded && (mesh.Offers.Length>0 ||
        mesh.Members.Any(m=>HasBindingRequest(m) || NetworkRoster.IncomingVPN(m)) ||
        mesh.Directory.Any(d=>d.Incoming && NetworkRoster.IsCurrent(mesh,d)));
    bool CanJoin => !manualBusy && meshLoaded && mesh.Pending==null && !mesh.Joining &&
        coordinator?.Visiting!=true && joining==null && !meshClosed;
    bool ViaDirectory(GroupPending p) => joining is {} flow &&
        (flow.Ticket==p.Ticket || flow.Ticket==null && flow.Busy);

    void PublishDirectory(bool publish)
    {
        if (publish && !mesh.Admin) return;
        Host.RememberNetwork(mesh,publish);
        RefreshDirectoryStatus(mesh);
        RefreshDirectory();
    }

    void StopDirectory()
    {
        if (watchDirectory) Host.WatchDirectory?.Invoke(false);
        watchDirectory=false;
        if (advertising!=null)
            foreach (var id in announced.Keys.ToArray())
                _=Host.SendSignal(id,new("withdraw",advertising.Room));
        advertising=null;
        applications.Clear();
        joining=null;
        Host.SetNetworkBadge();
    }

    internal void RefreshPeers()
    {
        if (meshClosed || !meshLoaded || Failed) return;
        long now=Environment.TickCount64;
        foreach (var peer in Host.NetworkPeers().ToArray())
        {
            if (advertising!=null && (!announced.TryGetValue(peer,out var stamp) || now-stamp>=40000))
            {
                announced[peer]=now;
                _=Host.SendSignal(peer,advertising);
            }
            if (IsVisible && Host.WindowState!=WindowState.Minimized &&
                (!queried.TryGetValue(peer,out var sent) || now-sent>=35000))
            {
                queried[peer]=now;
                _=Host.SendSignal(peer,new("query"));
            }
        }
        foreach (var map in new[]{announced,queried})
            foreach (var key in map.Keys.Where(k=>Host.NetworkPeerName(k)==null).ToArray()) map.Remove(key);
    }

    long directoryTick;
    void RefreshDirectoryStatus(GroupStatus s)
    {
        if (meshClosed) return;
        var current = s.Admin && Host.ShouldPublish(s.Room)
            ? new RoomSignal("show",s.Room,s.Name,s.Stun!="") : null;
        bool changed=advertising!=current;
        if (changed)
        {
            if (advertising!=null)
                foreach (var peer in announced.Keys.ToArray())
                    _=Host.SendSignal(peer,new("withdraw",advertising.Room));
            announced.Clear();
            applications.Clear();
            advertising=current;
            RefreshDirectory();
        }
        bool watch=advertising!=null || IsVisible && Host.WindowState!=WindowState.Minimized;
        if (watch!=watchDirectory)
        {
            watchDirectory=watch;
            Host.WatchDirectory?.Invoke(watch);
            changed=true;
        }
        long now=Environment.TickCount64;
        if (changed || now>=directoryTick)
        {
            directoryTick=now+4000;
            foreach (var peer in applications.Where(x=>x.Value.Expires<=now || Host.NetworkPeerName(x.Key)==null)
                .Select(x=>x.Key).ToArray())
            {
                applications.Remove(peer);
                RefreshDirectory();
            }
            foreach (var peer in handled.Where(x=>x.Value.Until<=now).Select(x=>x.Key).ToArray()) handled.Remove(peer);
            Host.RefreshNetworkDirectory();
        }
        if (joining is not {} flow || flow.Busy) return;
        if (flow.Ticket==null)
        {
            if (s.Pending!=null || now-flow.Started>120000 || Host.NetworkPeerName(flow.Peer)==null)
                EndRequest(flow,"Заявка больше не активна. Попробуйте ещё раз.");
            return;
        }
        if (s.Pending is not {} p || p.Ticket!=flow.Ticket)
        {
            if (flow.Member is {} id && s.Room==flow.Request.Room &&
                s.Members.Any(m=>m.ID==id && m.Linked && m.Ticket==flow.Ticket))
            {
                connectedNames[flow.Peer]=id;
                if (flow.Sent && s.Managed && !s.Revoked && s.Members.Any(m=>m.ID==id && m.Approved) &&
                    Host.LocalService?.Invoke() is {Listening:true} chat && chat.KnowsOrbitContact(flow.Peer))
                    Host.UpdateSlot(slot=>slot.Room!=s.Room || slot.Self!=s.Self ? slot :
                        slot with {ReturnPeers=new(slot.ReturnPeers??new()) { [id]=flow.Peer }});
            }
            EndRequest(flow,"");
            return;
        }
        if (p.Peer!="") flow.Member=p.Peer;
        if (!flow.Sent && p.Stage==(flow.Owner?"offer":"answer") && p.Code.Length>0)
        {
            flow.Sent=true;
            _=SendCard(flow,p.Code);
        }
    }

    void EndRequest(Joining flow,string problem)
    {
        if (joining!=flow || meshClosed) return;
        joining=null;
        drawnPage="";
        if (IsVisible) DrawMesh();
        Host.SetNetworkBadge();
        if (problem!="") MeshNotice(problem);
    }

    async Task SendCard(Joining flow,string code)
    {
        if (!await Host.SendSignal(flow.Peer,flow.Request with {Type=flow.Owner?"offer":"reply",Code=code}))
            EndRequest(flow,"Не удалось доставить код другу. Можно обменяться кодами вручную.");
    }

    internal void OnSignal(string peer,RoomSignal msg)
    {
        if (meshClosed || !meshLoaded || Failed) return;
        long now=Environment.TickCount64;
        if (msg.Type=="query")
        {
            if (advertising!=null && (!announced.TryGetValue(peer,out var stamp)||now-stamp>=3000))
            {
                announced[peer]=now;
                _=Host.SendSignal(peer,advertising);
            }
            return;
        }
        if (mesh.Admin && msg.Type=="ask")
        {
            if (advertising==null || advertising!=(msg with {Type="show",Run=""}) ||
                handled.TryGetValue(peer,out var last) && last.Until>now && last.Run==msg.Run ||
                applications.ContainsKey(peer) || joining?.Peer==peer || applications.Count>=32) return;
            applications[peer]=(msg,now+120000);
            RefreshDirectory();
            return;
        }
        if (msg.Type=="decline" && applications.TryGetValue(peer,out var waiting) && waiting.Request==(msg with {Type="ask"}))
        {
            applications.Remove(peer);
            RefreshDirectory();
        }
        if (joining is not {} flow || !flow.Matches(peer,msg) || flow.Busy) return;
        if (msg.Type=="decline" && flow.Ticket==null)
        {
            EndRequest(flow,"Друг отклонил заявку.");
            return;
        }
        if ((now-flow.Started>120000 && flow.Ticket==null) || manualBusy || coordinator?.Visiting==true) return;
        if (msg.Type=="offer" && !flow.Owner && flow.Ticket==null && mesh.Pending==null &&
            !mesh.Joining && (!mesh.Established || mesh.Room==msg.Room))
            _=StartExchange(flow,"answer",msg.Code);
        else if (msg.Type=="reply" && flow.Owner && flow.Sent &&
            mesh.Pending is {Stage:"offer"} p && p.Ticket==flow.Ticket)
            _=StartExchange(flow,"finish",msg.Code);
    }

    async Task StartExchange(Joining flow,string action,string code="")
    {
        if (flow!=joining || flow.Busy || meshClosed || (flow.Owner && !mesh.Admin)) return;
        flow.Busy=true;
        RefreshDirectory();
        MeshManual(action,"");
        var result=await MeshCommand(action,code:code,ticket:flow.Ticket??"",alias:flow.Alias,stun:flow.Route,share:flow.Share);
        flow.Busy=false;
        if (meshClosed || joining!=flow) return;
        if (result?.Pending is not {Coordinated:false} ticket || result.Error!="" || flow.Ticket!=null && flow.Ticket!=ticket.Ticket)
        {
            EndRequest(flow,result?.Error is {Length:>0} error ? error : "Не удалось обменяться кодами. Повторите запрос.");
            return;
        }
        flow.Ticket=ticket.Ticket;
        if (ticket.Peer!="") flow.Member=ticket.Peer;
        RefreshDirectoryStatus(result);
    }

    async Task RequestAccess(string peer,RoomSignal ad,string alias,string route,bool share=false)
    {
        if (!CanJoin || !Host.VisibleNetworks().Contains((peer,ad)) ||
            mesh.Established && (mesh.Room!=ad.Room || mesh.Stun!=route) || ad.Internet!=(route!="")) return;
        var request=ad with {Type="ask",Run=Guid.NewGuid().ToString("N")};
        var flow=joining=new Joining(peer,request,false){Alias=alias,Route=route,Share=share};
        MeshPage("home");
        if (!await Host.SendSignal(peer,request))
            EndRequest(flow,"Не удалось отправить заявку. Проверьте, что у друга открыт Orbit.");
    }

    void AnswerRequest(string peer,RoomSignal msg,bool accept)
    {
        if (!applications.TryGetValue(peer,out var app) || app.Request!=msg ||
            accept && (!mesh.Admin || !CanJoin || app.Expires<=Environment.TickCount64 || Host.NetworkPeerName(peer)==null ||
                advertising!=(msg with {Type="show",Run=""}))) return;
        applications.Remove(peer);
        handled[peer]=(msg.Run,Environment.TickCount64+180000);
        if (!accept)
        {
            _=Host.SendSignal(peer,msg with {Type="decline"});
            RefreshDirectory();
            return;
        }
        joining=new Joining(peer,msg,true);
        _=StartExchange(joining,"offer");
    }
}
