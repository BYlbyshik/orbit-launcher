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
        if (!status.Established || closed) return;
        var storage=NetworkPreferences;
        var slot=storage.ActiveNetwork;
        var previous=storage.Networks.GetValueOrDefault(slot);
        var next=new NetworkSlot(status.Room,status.Name,status.Admin && (publish??ShouldPublish(status.Room)));
        if (previous==next) return;
        storage.Networks[slot]=next;
        SaveNetworks?.Invoke();
    }

    internal void ForgetCurrentSlot()
    {
        if (NetworkPreferences.Networks.Remove(NetworkPreferences.ActiveNetwork)) SaveNetworks?.Invoke();
    }

    internal void SwitchNetwork(Guid slot)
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
            SelectPage(true);
        }
        finally { changingNetworkSlot=false; }
    }
}

internal sealed partial class GroupNetworkWindow
{
    Button profilePicker=null!;
    void SwitchToRoom(string room)
    {
        foreach (var item in Host.NetworkPreferences.Networks)
            if (item.Value?.Room==room) { PickSlot(item.Key);return; }
        PickSlot(Guid.NewGuid());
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
            var option=new MenuItem {Header=slot.Name, IsChecked=key==settings.ActiveNetwork,IsEnabled=key!=settings.ActiveNetwork};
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
