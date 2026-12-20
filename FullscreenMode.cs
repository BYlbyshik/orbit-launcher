using System;
using System.Windows;
using System.Windows.Threading;

namespace Orbit;

sealed partial class OrbitSession
{
    const uint ForegroundChanged = 3;
    nint foregroundHook;
    MinimizeCallback? foregroundCallback;
    bool checkingForeground;

    bool UseMotion => !fullscreen && SystemParameters.ClientAreaAnimation;

    void StartForegroundMonitor()
    {
        foregroundCallback = (_, _, _, _, _, _, _) =>
        {
            if (exiting || checkingForeground) return;
            checkingForeground = true;
            app.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                checkingForeground = false;
                RefreshFullscreen();
            });
        };
        foregroundHook = SetWinEventHook(ForegroundChanged, ForegroundChanged, 0, foregroundCallback, 0, 0, 2);
    }

    void StopForegroundMonitor()
    {
        if (foregroundHook != 0) UnhookWinEvent(foregroundHook);
        foregroundHook = 0;
        foregroundCallback = null;
    }

    bool RefreshFullscreen()
    {
        if (preview || exiting) return false;
        nint active = Native.GetForegroundWindow();
        if (active == 0 || Native.IsOwnWindow(active)) return false;
        bool activeFullscreen = Native.IsFullscreenWindow(active);
        if (activeFullscreen == fullscreen) return false;
        ApplyFullscreen(activeFullscreen);
        return true;
    }

    void ApplyFullscreen(bool active)
    {
        fullscreen = active;
        islandTimer.Interval = TimeSpan.FromMilliseconds(active ? 1000 : 250);
        RefreshMusicSampling();
        if (active)
        {
            proximity.Stop();
            widgetTimer.Stop();
            steamTimer.Stop();
            SetDockVisible(false, immediate: true);
            if (!modal) HideLauncher();
            LayoutIsland();
            CloseDockFlights();
            desktop.SetSuspended(true);
            taskbar.Disable();
            compact = false;
            dockHoldUntil = trayHoldUntil = 0;
            trayReveal = 0;
        }
        else
        {
            widgetTimer.Start();
            steamTimer.Start();
            LayoutWindows();
            if (dock.IsVisible) RefreshRunningDock();
            app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!fullscreen && !exiting) desktop.SetSuspended(false);
            });
        }

        ApplyLauncherMaterial();
        island?.RefreshCountdown();
    }

    void MaintainWindows()
    {
        if (RefreshFullscreen() || fullscreen) return;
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
            if (refreshAfterMenu && !fullscreen) RenderResults();
            UpdateProximity();
        });
    }
}
