using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Orbit;

// Local handles only. No path is ever derived from a name, room ID or packet.
// The original profile stays in its existing folder. Other profiles are isolated.
sealed record NetworkSlot(string Room,string Name,bool Publish)
{
    // Older preferences only contain Room, Name and Publish. The core confirms
    // the local identity and membership state on the first successful load.
    public string Self { get; init; } = "";
    public bool Revoked { get; init; }
    public bool Missing { get; init; }
    // Store only preferences and verified membership references, never an
    // invitation, ephemeral session, endpoint or the running adapter state.
    public bool ReturnOnStart { get; init; } = true;
    public bool Offline { get; init; }
    public bool? HasPeers { get; init; }
    public string[] Paused { get; init; } = [];
    // A verified directory exchange can supply a rendezvous route even when
    // the peer is a phone without a native desktop chat pipe. This hint never
    // links chat histories and cannot grant network or VPN permissions.
    public Dictionary<string,string> ReturnPeers { get; init; } = new();
    internal bool Restorable => !Missing && !Revoked && !Offline &&
        CoordinationPeer.ValidId(Room,24) && CoordinationPeer.ValidId(Self,24);
    internal bool ShouldStart(CoordinationProfile profile)
    {
        if (!Restorable) return false;
        if (profile.Enabled) return profile.Startup && profile.Own!=null && profile.Room==Room && profile.Self==Self;
        return ReturnOnStart && (Publish || HasPeers!=false);
    }
    internal static string Folder(Guid slot) => slot==Guid.Empty
        ? Path.Combine(Catalog.Data,"group-network")
        : Path.Combine(Catalog.Data,"group-network","profiles",slot.ToString("N"));
}

sealed partial class TransportWindow
{
    internal Preferences NetworkPreferences = new();
    internal Action? SaveNetworks;
    bool changingNetworkSlot;
    internal bool ShouldPublish(string room) =>
        NetworkPreferences.Networks.GetValueOrDefault(NetworkPreferences.ActiveNetwork) is {Publish:true} profile &&
        profile.Room==room;

    internal void RememberNetwork(GroupStatus status,bool? publish=null)
    {
        if (closed) return;
        var storage=NetworkPreferences;
        var slot=storage.ActiveNetwork;
        var previous=storage.Networks.GetValueOrDefault(slot);
        NetworkSlot next;
        if (status.Established)
        {
            var source=previous?.Room==status.Room && previous.Self==status.Self
                ? previous : new NetworkSlot(status.Room,status.Name,false);
            var paused=source.Paused??[];
            if (paused.Length>0 && paused.Any(id=>!status.Members.Any(m=>m.ID==id && m.Approved)))
                paused=paused.Where(id=>status.Members.Any(m=>m.ID==id && m.Approved)).ToArray();
            var routes=source.ReturnPeers??new();
            if (routes.Count>0 && (status.Revoked || routes.Keys.Any(id=>!status.Members.Any(m=>m.ID==id && m.Approved))))
                routes=status.Revoked ? new() : routes.Where(x=>status.Members.Any(m=>m.ID==x.Key && m.Approved))
                    .ToDictionary(x=>x.Key,x=>x.Value);
            next=source with { Name=status.Name, Self=status.Self, Revoked=status.Revoked, Missing=false,
                Publish=status.Admin && (publish??ShouldPublish(status.Room)), Paused=paused, ReturnPeers=routes,
                HasPeers=status.Managed && !status.NeedsApproval && status.Members.Any(m=>m.Approved) };
        }
        else if (previous!=null && !status.Joining && status.Room=="" && status.Error=="")
            next=previous with { Missing=true, Publish=false };
        else return;
        if (previous==next) return;
        storage.Networks[slot]=next;
        SaveNetworks?.Invoke();
    }

    internal NetworkSlot? CurrentSlot => NetworkPreferences.Networks.GetValueOrDefault(NetworkPreferences.ActiveNetwork);
    internal void UpdateSlot(Func<NetworkSlot,NetworkSlot> change)
    {
        if (closed || CurrentSlot is not {} slot) return;
        var next=change(slot);
        if (slot==next) return;
        NetworkPreferences.Networks[NetworkPreferences.ActiveNetwork]=next;
        SaveNetworks?.Invoke();
    }

    internal void ForgetCurrentSlot()
    {
        if (NetworkPreferences.Networks.Remove(NetworkPreferences.ActiveNetwork)) SaveNetworks?.Invoke();
    }

    internal void SwitchNetwork(Guid slot,OrbitJoinCode? invitation=null)
    {
        if (closed || changingNetworkSlot || slot==NetworkPreferences.ActiveNetwork) return;
        changingNetworkSlot=true;
        try
        {
            CancelPending();
            prepareGroup=false;
            network?.Close();
            NetworkPreferences.ActiveNetwork=slot;
            SaveNetworks?.Invoke();
            if (invitation==null) SelectPage(true);
            else
            {
                // Reuse the normal code picker. Loading the saved profile never
                // submits an answer or confirms a connection on the user's behalf.
                entry.Text=invitation.Value;
                entryBar.Visibility=Visibility.Visible;
                SubmitDraft();
            }
        }
        finally { changingNetworkSlot=false; }
    }
}

internal sealed partial class GroupNetworkWindow
{
    Button profilePicker=null!;
    (Guid Id,NetworkSlot Profile)? SavedNetwork(string room,string target="")
    {
        var storage=Host.NetworkPreferences;
        if (room.Length!=24 || room==mesh.Room) return null;
        (Guid Id,NetworkSlot Profile)? fallback=null;
        foreach (var (id,profile) in storage.Networks)
        {
            if (id==storage.ActiveNetwork || profile is not {Revoked:false,Missing:false} || profile.Room!=room) continue;
            if (target.Length>0 && profile.Self==target) return (id,profile);
            fallback??=(id,profile);
        }
        return fallback;
    }

    bool OpenSavedInvitation(string raw)
    {
        if (ReadInvite(raw) is not {} card || SavedNetwork(card.Room,card.Target) is not {} match ||
            OrbitJoinCode.Parse(raw) is not {} invitation) return false;
        if (manualBusy || mesh.Pending!=null || joining!=null || coordinator?.Visiting==true)
        { MeshNotice("Сначала завершите обмен приглашениями."); return true; }
        string warning=mesh.Established ? " Текущие соединения этой сети закроются." : "";
        if (MeshAsk($"Сеть «{match.Profile.Name}» уже сохранена. Открыть её с вашим прежним адресом и перенести код?{warning}\n\nПодключение нужно будет подтвердить отдельно.") &&
            !meshClosed && !manualBusy && mesh.Pending==null && joining==null &&
            SavedNetwork(card.Room,card.Target)?.Id==match.Id)
            Host.SwitchNetwork(match.Id,invitation);
        return true;
    }

    void SwitchToRoom(string room)
    {
        PickSlot(SavedNetwork(room)?.Id??Guid.NewGuid());
    }

    void PickSlot(Guid slot)
    {
        if (slot==Host.NetworkPreferences.ActiveNetwork || meshClosed) return;
        if (manualBusy || mesh.Pending!=null || joining!=null || coordinator?.Visiting==true)
        { MeshNotice("Сначала завершите обмен приглашениями.");return; }
        if ((mesh.Established || meshFormEdited?.Invoke()==true || !string.IsNullOrWhiteSpace(meshCodeField?.Text)) &&
            !MeshAsk("Сменить сеть? Текущие соединения VPN и чаты этой сети отключатся. Адрес, участники и разрешения сохранятся. Несохранённые изменения формы будут потеряны."))
            return;
        Host.SwitchNetwork(slot);
    }

    void ChooseNetwork()
    {
        var menu=new ContextMenu { PlacementTarget=profilePicker,
            Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var settings=Host.NetworkPreferences;
        foreach (var (key,slot) in settings.Networks.Where(p=>p.Value!=null).OrderBy(p=>p.Value.Name))
        {
            var detail=slot.Self is {Length:24} && settings.Networks.Any(p=>p.Key!=key && p.Value?.Name==slot.Name) ?
                "   ·   ID "+DeviceTag(slot.Self) : "";
            detail+=slot.Revoked ? "   ·   Доступ отозван" : slot.Missing ? "   ·   Нет профиля" : "";
            var option=new MenuItem {Header=slot.Name+detail, IsChecked=key==settings.ActiveNetwork,IsEnabled=key!=settings.ActiveNetwork};
            option.Click+=(_,_)=>PickSlot(key);
            menu.Items.Add(option);
        }
        if (mesh.Established)
        {
            menu.Items.Add(new Separator());
            OrbitSession.AddMenu(menu,"Создать или добавить сеть…",()=>PickSlot(Guid.NewGuid()));
        }
        if (menu.Items.Count>0) menu.IsOpen=true;
    }
}
