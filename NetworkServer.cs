using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Orbit;

sealed partial class TransportWindow
{
    internal Func<Task<LocalMessenger>>? LoadContacts;
    internal GroupNetworkWindow? CoordinationPanel => network is { HasProfile:true } ? network : null;

    // Opening the common settings must not reconnect an offline room. Only
    // enter its Telegram controls after the user explicitly asks for them.
    internal async Task<GroupNetworkWindow?> TelegramPanel(Window owner, CancellationToken token)
    {
        if (CoordinationPanel is {} loaded) return loaded;
        if (CurrentSlot is { Missing:false, Revoked:false } slot)
        {
            if (MessageBox.Show(owner, $"Открыть сеть «{slot.Name}» для настройки Telegram? Orbit попробует восстановить связи с участниками. VPN останется выключен.",
                "Координация",MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)!=MessageBoxResult.Yes)
                return null;
            UpdateSlot(s=>s with { Offline=false });
        }
        var target=EnsureNetwork();
        target.StartHidden();
        return await target.WaitForCoordination(token);
    }
}

internal sealed partial class GroupNetworkWindow
{
    readonly TaskCompletionSource<bool> coordinationLoaded=new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal async Task<GroupNetworkWindow> WaitForCoordination(CancellationToken token)
    {
        if (!await coordinationLoaded.Task.WaitAsync(TimeSpan.FromSeconds(18),token) || meshClosed || !meshLoaded)
            throw new InvalidOperationException("Сетевой модуль недоступен. Откройте «Сети» и повторите.");
        return this;
    }

    internal NetworkCoordination? Telegram => coordinator;
    internal event Action? CoordinationChanged;
    internal bool TelegramAvailable => !meshClosed && meshLoaded && !mesh.Revoked && !mesh.Joining && joining==null;
    internal string RoomName => mesh.Established ? mesh.Name : "";

    string SharedServer => mesh.Established && mesh.Managed && !mesh.NeedsApproval && !mesh.Revoked &&
        Host.CurrentSlot is {Restorable:true} slot && slot.Room==mesh.Room && slot.Self==mesh.Self
            ? Host.LocalService?.Invoke()?.NetworkCoordinator ?? "" : "";

    internal string ServerSummary
    {
        get
        {
            if (!mesh.Established) return "После вступления в сеть Orbit сможет восстановить связь с её участниками.";
            if (mesh.Revoked || !mesh.Managed || mesh.NeedsApproval) return "Нужно подтверждённое участие в сети.";
            if (syncError!="") return syncError;
            if (mesh.Stun=="") return "Для связи через интернет включите STUN в настройках сети на обоих устройствах.";
            return mesh.Coordination;
        }
    }

    bool synchronizing;
    bool routeUncertain;
    string syncError="";
    (string Room,string Self,string Origin,string Pauses) appliedRoute;
    long retryRoute;

    // The local contact profile owns the sole checked origin. Only the URL
    // and member pauses reach the room process. Chat keys, Telegram tokens
    // and room permission decisions never cross this interface.
    internal async void SyncCoordinator(bool changed=false)
    {
        if (synchronizing || meshClosed || !meshLoaded) return;
        if (changed) retryRoute=0;
        if (Environment.TickCount64<retryRoute) return;
        synchronizing=true;
        try
        {
            while (!meshClosed && meshLoaded)
            {
                if (!mesh.Established || mesh.Revoked)
                {
                    appliedRoute=default;
                    routeUncertain=false;
                    syncError="";
                    return;
                }
                // A background room can be restored before Chats has ever
                // opened. Load the shared preference without waiting for a
                // live peer or an incoming LAN message to open the profile.
                if (Host.LocalService?.Invoke()==null && Host.LoadContacts is {} load &&
                    Host.CurrentSlot is {Restorable:true} && mesh.Members.Any(m=>m.Approved))
                {
                    try { await load(); }
                    catch (Exception ex) when (OrbitSession.ChatError(ex))
                    {
                        syncError="Не удалось загрузить настройки сервера. Повторим через 15 секунд.";
                        retryRoute=Environment.TickCount64+15000;
                        return;
                    }
                    if (meshClosed || !meshLoaded || !mesh.Established || mesh.Revoked) return;
                }
                string origin=SharedServer;
                var paused=origin.Length==0 ? Array.Empty<string>() :
                    mesh.Members.Where(m=>m.Approved && ReconnectPaused(m.ID))
                        .Select(m=>m.ID).Order(StringComparer.Ordinal).ToArray();
                var next=(mesh.Room, mesh.Self, origin, string.Join(",",paused));
                if (!routeUncertain && next==appliedRoute) return;
                if (!routeUncertain && origin.Length==0 && string.IsNullOrEmpty(appliedRoute.Origin))
                {
                    appliedRoute=next;
                    return;
                }
                // A failed HTTP response does not imply the old route is
                // still in effect. Always resend the current preference.
                routeUncertain=true;
                var status=await MeshCommand("coordinator",code:origin,paused:paused);
                if (meshClosed || !meshLoaded || mesh.Room!=next.Room || mesh.Self!=next.Self) return;
                if (status==null || status.Error!="")
                {
                    syncError="Не удалось применить настройки сети. Повторим через 15 секунд.";
                    retryRoute=Environment.TickCount64+15000;
                    return;
                }
                appliedRoute=next;
                routeUncertain=false;
                syncError="";
                // A second change can arrive while awaiting the local POST.
            }
        }
        finally { synchronizing=false; }
    }
}
