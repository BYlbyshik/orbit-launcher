using System;
using System.Windows;
using System.Windows.Threading;

namespace Orbit;

sealed partial class OrbitSession
{
    const uint ForegroundChanged = 3;
    nint foregroundHook;
    MinimizeCallback? foregroundCallback;
    bool checkingForeground, pendingFullscreenMaintenance, fullscreenPeek;
    long nextShellLayout;
    Rect lastWorkArea;
    readonly DispatcherTimer foregroundWatch = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(125) };

    bool UseMotion => !fullscreen && SystemParameters.ClientAreaAnimation;

    void StartForegroundMonitor()
    {
        foregroundWatch.Tick += (_, _) => RefreshFullscreen();
        foregroundCallback = (_, _, _, _, _, _, _) => QueueForegroundCheck();
        foregroundHook = SetWinEventHook(ForegroundChanged, ForegroundChanged, 0, foregroundCallback, 0, 0, 2);
    }

    void QueueForegroundCheck()
    {
        if (exiting || checkingForeground) return;
        checkingForeground = true;
        app.Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
        {
            checkingForeground = false;
            RefreshFullscreen();
        });
    }

    void StopForegroundMonitor()
    {
        foregroundWatch.Stop();
        if (foregroundHook != 0) UnhookWinEvent(foregroundHook);
        foregroundHook = 0;
        foregroundCallback = null;
    }

    bool RefreshFullscreen()
    {
        if (preview || networkPreview || exiting) return false;
        nint active = Native.GetForegroundWindow();
        if (active == 0 || Native.IsOwnWindow(active)) return false;
        return HandleExternalForeground(Native.IsFullscreenWindow(active));
    }

    bool HandleExternalForeground(bool activeFullscreen)
    {
        // Returning to the same game is a focus change even if the mode stays fullscreen.
        if (fullscreenPeek) HideLauncherImmediately();
        if (activeFullscreen == fullscreen) return false;
        ApplyFullscreen(activeFullscreen);
        return true;
    }

    void ApplyFullscreen(bool active)
    {
        fullscreen = active;
        UpdateChatPresencePolling();
        RefreshIncomingCallNotice();
        if (active)
        {
            HideLauncherImmediately();
            SetDockVisible(false, immediate: true);
            proximity.Stop();
            widgetTimer.Stop();
            steamTimer.Stop();
        }
        else
        {
            // Recover the dock before restoring desktop widgets and checking the Windows taskbar.
            PlaceWindows();
            SetDockVisible(!settings.AutoHideDock, immediate: true);
            widgetTimer.Start();
            steamTimer.Start();
            UpdateProximityTimer();
        }

        RefreshMusicSampling();
        ApplyLauncherMaterial();
        if (pendingFullscreenMaintenance) return;
        pendingFullscreenMaintenance = true;
        app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            pendingFullscreenMaintenance = false;
            if (exiting) return;
            islandTimer.Interval = TimeSpan.FromMilliseconds(fullscreen ? 1000 : 250);
            if (fullscreen)
            {
                CloseDockFlights();
                taskbar.Disable();
                compact = false;
                dockHoldUntil = trayHoldUntil = 0;
                trayReveal = 0;
                desktop.SetSuspended(true);
                LayoutIsland();
            }
            else
            {
                LayoutWindows();
                desktop.SetSuspended(false);
                if (pendingSteam) _ = LoadSteam();
            }
            island?.RefreshCountdown();
        });
    }

    void MaintainWindows()
    {
        if (RefreshFullscreen() || fullscreen) return;
        var area = SystemParameters.WorkArea;
        long now = Environment.TickCount64;
        if (area != lastWorkArea || now >= nextShellLayout || dock.Content is FrameworkElement { IsMeasureValid: false })
            LayoutWindows();
        if (dock.IsVisible) RefreshRunningDock();
    }

    void UpdateProximityTimer()
    {
        if (!preview && !fullscreen && (settings.AutoHideDock || compact && settings.AutoHideTray))
            proximity.Start();
        else proximity.Stop();
    }

    void OnContextMenuClosed()
    {
        if (exiting) return;
        app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (exiting || MenuTheme.IsMenuOpen) return;
            if (refreshAfterMenu && !fullscreen && launcher.IsVisible) RenderResults();
            UpdateProximity();
        });
    }
}
