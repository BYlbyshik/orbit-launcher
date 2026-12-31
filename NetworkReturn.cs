using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    NetworkLanResume? lanResume;
    readonly NetworkRoutePriority localPriority=new();
    bool PreferLocalRoute(string member)
    {
        if (lanResume?.Connecting(member)==true) return true;
        if (ReturnContact(member,false) is not {} id || Host.LocalService?.Invoke() is not {} chat) return false;
        return localPriority.Prefer(member,chat.Online(id),Environment.TickCount64);
    }
    string returnStarting="";
    bool IsReturning(string ticket) => mesh.Pending is {Coordinated:true} auto && auto.Ticket==ticket ||
        coordinator?.AutoTicket(ticket)==true || lanResume?.Owns(ticket)==true ||
        returnStarting!="" && mesh.Pending is {} p && p.Ticket==ticket && p.Peer==returnStarting;

    bool LocalPause(string member) => Host.CurrentSlot?.Paused?.Contains(member)==true;
    bool ReconnectPaused(string member) => LocalPause(member) || coordinator?.Peer(member)?.Paused==true;

    // Pause every route for one device, including saved Telegram bindings
    // while the bot is turned off.
    void SetReconnectPause(string member,bool pause)
    {
        if (meshClosed || !mesh.Established || mesh.Revoked ||
            !mesh.Members.Any(m=>m.ID==member && m.Approved)) return;
        if (coordinator?.Peer(member)!=null)
        {
            if (pause) coordinator.Manual("disconnect",member);
            else coordinator.Resume(member);
        }
        if (LocalPause(member)!=pause) PauseLocal(member,pause);
        else SyncCoordinator(true);
    }

    void PauseLocal(string member,bool pause)
    {
        if (!CoordinationPeer.ValidId(member,24) || LocalPause(member)==pause) return;
        Host.UpdateSlot(slot=>slot with {Paused=pause ? [..slot.Paused??[],member] :
            (slot.Paused??[]).Where(id=>id!=member).ToArray()});
        SyncCoordinator(true);
        drawnPage="";
        if (IsVisible) DrawMesh();
    }

    void ManualReturn(string action,string peer)
    {
        if (action=="disconnect" || action=="cancel" && mesh.Pending is {} pending && IsReturning(pending.Ticket))
            PauseLocal(peer.Length==0 ? mesh.Pending?.Peer??"" : peer,true);
        if (action is "offer" or "offer-member" or "answer" or "recover" or "create" or "leave")
            lanResume?.Interrupt();
    }

    void SetNetworkStartup(bool enabled)
    {
        Host.UpdateSlot(slot=>slot with {ReturnOnStart=enabled,Offline=false});
        if (coordinator is {Enabled:true} c && c.Startup!=enabled) c.SetStartup(enabled);
    }

    FrameworkElement ReturnSettings()
    {
        var title=MeshText("Возвращаться в эту сеть при запуске Orbit",14,Text,true);
        title.Margin=default;
        var toggle=new CheckBox { Content=title,Foreground=Text, Margin=new Thickness(0,12,0,4),
            IsChecked=coordinator is {Enabled:true} c ? c.Startup : Host.CurrentSlot?.ReturnOnStart!=false };
        System.Windows.Automation.AutomationProperties.SetName(toggle,title.Text);
        toggle.Click+=(_,_)=>SetNetworkStartup(toggle.IsChecked==true);
        return MeshStack(toggle,MeshText("Сначала Orbit ищет устройство в локальной сети. Если оно не ответит, используются включённые способы координации. VPN включается вручную.",13,Muted));
    }

    // Only a proven chat identity or the TLS contact that exchanged the
    // confirmed membership ticket can deliver a resume signal. The core
    // authenticates the member again. Never match a nickname or IP.
    string? ReturnContact(string member,bool online)
    {
        if (meshClosed || !meshLoaded || !mesh.Established || mesh.NeedsApproval || mesh.Revoked || !mesh.Managed ||
            joining!=null || manualBusy || coordinator?.Visiting==true || IsVisible && meshPage!="home" && mesh.Pending==null ||
            Host.CurrentSlot is not {Restorable:true} slot || slot.Room!=mesh.Room || slot.Self!=mesh.Self ||
            LocalPause(member) || !mesh.Members.Any(m=>m.ID==member && m.Approved && !m.Linked) ||
            Host.LocalService?.Invoke() is not {Listening:true} chat) return null;
        // A pause applies to both routes. Never race the shared ticket once
        // a bot handshake has already started.
        if (coordinator?.Peer(member)?.Paused==true || online && coordinator?.AutoBusy==true) return null;
        string? id=chat.SavedOrbitContact(mesh.Room,member) ?? slot.ReturnPeers?.GetValueOrDefault(member);
        return id!=null && chat.KnowsOrbitContact(id) && (!online || chat.Online(id)) ? id : null;
    }

    internal IEnumerable<string> WaitingContacts()
    {
        foreach (var m in mesh.Members)
            if (!m.Linked && ReturnContact(m.ID,false) is {} id) yield return id;
    }

    internal void ReceiveReturn(string sender,RoomSignal message)
    {
        if (message.Room==mesh.Room && ReturnContact(message.Run,true)==sender)
            lanResume?.Receive(message.Run,message.Code);
    }

    Task<bool> SendReturn(string member,string payload) =>
        ReturnContact(member,true) is {} id ?
            Host.SendSignal(id,new RoomSignal("resume",mesh.Room,Run:mesh.Self,Code:payload)) :
            Task.FromResult(false);

    async Task<GroupStatus?> ReturnCommand(string action,string code,string peer,string ticket,string session)
    {
        if (meshClosed) return null;
        bool start=action is "offer" or "answer";
        if (action!="cancel" && (ReturnContact(peer,true)==null || start && mesh.Pending!=null)) return null;
        if (start) returnStarting=peer;
        try { return await MeshCommand(action,code:code,peer:peer,ticket:ticket,session:session); }
        finally { if (start) returnStarting=""; }
    }

    void UpdateReturn(GroupStatus state)
    {
        if (meshClosed) return;
        localPriority.Trim(state);
        lanResume??=new NetworkLanResume(ReturnCommand,SendReturn,id=>ReturnContact(id,true)!=null);
        lanResume.Update(state);
        Host.WatchReturnContacts?.Invoke(WaitingContacts().Any());
    }
}
