using System.Windows;
using System.Collections.Generic;

namespace Orbit;

sealed partial class OrbitSession
{
    void OpenGroupNetwork()
    {
        if (exiting || preview || !TransportWindow.Available) return;
        HideLauncherImmediately();
        ConnectionCenter().PresentNetwork();
    }

    async void RestoreGroupNetwork()
    {
        if (preview || networkPreview || !TransportWindow.Available) return;
        try
        {
            var active=settings.ActiveNetwork;
            var folder=NetworkSlot.Folder(active);
            var profile=await System.Threading.Tasks.Task.Run(()=>CoordinationProfile.Read(folder));
            if (exiting || settings.ActiveNetwork!=active) return;
            var slot=settings.Networks?.GetValueOrDefault(active);
            bool start=slot?.ShouldStart(profile) ??
                profile is {Enabled:true, Startup:true, Own:not null};
            if (start)
                ConnectionCenter().EnsureNetwork().StartHidden();
        }
        catch (System.Exception ex) when (ex is System.Security.Cryptography.CryptographicException or
            System.IO.InvalidDataException or System.IO.IOException or System.UnauthorizedAccessException or System.Text.Json.JsonException) { }
    }
}

sealed partial class TransportWindow
{
    GroupNetworkWindow? network;
    bool networkVisible, invitationWaiting;
    internal bool DirectActive => ActiveMediaShowing && IsActive;

    internal GroupNetworkWindow EnsureNetwork()
    {
        if (network != null) return network;
        network = new GroupNetworkWindow(this) { Visibility = Visibility.Collapsed };
        System.Windows.Controls.Panel.SetZIndex(network, 2);
        pages.Children.Add(network);
        return network;
    }

    internal void PresentNetwork()
    {
        SelectPage(true);
        BringForward();
        network?.RefreshPanel();
    }

    internal void NetworkClosed(GroupNetworkWindow panel)
    {
        if (panel != network) return;
        if (RemoteSelected && networkVisible) ReturnToChats();
        DropRoomViews();
        pages.Children.Remove(panel);
        network = null;
        invitationWaiting = false;
        if (closed || changingNetworkSlot) return;
        SetNetworkBadge();
        if (networkVisible)
        {
            if (localPage != null) PresentLocal(localPage, false);
            else if (session != null) SelectPage(false);
            else
            {
                Hide();
                networkVisible = false;
                HasVisitedPage = false;
                stage.Visibility = Visibility.Visible;
            }
        }
        DrawTabs();
    }

    internal void NetworkInvite(bool pending)
    {
        invitationWaiting = pending;
        DrawTabs();
        // An invitation must never steal the active chat or interrupt a camera preview.
        if (closed || !pending || IsVisible || session != null || localPage != null) return;
        SelectPage(true);
        ShowActivated = false;
        try { Show(); }
        finally { ShowActivated = true; }
    }

    void SelectPage(bool group)
    {
        if (closed) return;
        if (pages.Visibility == Visibility.Collapsed) CollapseCall();
        requestedThread = null;
        HideRemote();
        HasVisitedPage = true;
        localVisible = false;
        if (localPage != null) localPage.Visibility = Visibility.Collapsed;
        if (group) prepareKind = null;
        else prepareGroup = false;
        networkVisible = group;
        SetNetworkBadge();
        stage.Visibility = group ? Visibility.Collapsed : Visibility.Visible;
        if (group)
        {
            UpdateSlot(slot=>slot with {Offline=false});
            var panel = EnsureNetwork();
            panel.ShowNetworkMain();
            panel.Visibility = Visibility.Visible;
            panel.RefreshPanel();
        }
        else
        {
            if (network != null) network.Visibility = Visibility.Collapsed;
            if (IsLoaded && session == null) Open();
            if (State.Verified) ShowConnectedDirect();
        }
        DrawTabs();
        UpdateVisibility();
    }
}
