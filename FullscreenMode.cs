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
    double lastDockBottom;
    bool fullscreenCoversPrimary;
    readonly DispatcherTimer foregroundWatch = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(125) };

    bool desktopReady, desktopPaused, previousChartsPaused, previousConsoleQuiet, previousFullscreen;
    nint fullscreenWindow;
    bool ConsoleQuiet => GameRequiresQuiet || gameConsole?.IsConsoleForeground == true;
    bool DesktopWorkPaused => fullscreen || ConsoleQuiet;
    bool UseMotion => !DesktopWorkPaused && OrbitPalette.MotionEnabled;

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

    bool RefreshFullscreen() => ApplyForegroundWindow(Native.GetForegroundWindow());

    bool ApplyForegroundWindow(nint active)
    {
        if (preview || networkPreview || exiting) return false;
        ObserveConsoleGame(active);
        if (desktopReady)
        {
            if (active != 0 && !Native.IsOwnWindow(active))
            {
                if (fullscreenPeek) HideLauncherImmediately();
                fullscreenWindow = Native.IsFullscreenWindow(active, out fullscreenCoversPrimary) ? active : 0;
            }
            else if (fullscreenWindow != 0 && !Native.IsFullscreenWindow(fullscreenWindow, out fullscreenCoversPrimary))
                fullscreenWindow = 0;
            fullscreen = fullscreenWindow != 0;
        }
        return ApplyDesktopFocus();
    }

    bool ApplyDesktopFocus()
    {
        if (exiting) return false;
        UpdateConsoleRun();
        bool active = DesktopWorkPaused;
        bool changed = active != desktopPaused;
        if (!changed && previousChartsPaused == GamePausesCharts &&
            previousConsoleQuiet == ConsoleQuiet && previousFullscreen == fullscreen) return false;
        OrbitDiagnostics.Record("game","focus",fullscreen ? (fullscreenCoversPrimary ? "primary" : "other") :
            ConsoleQuiet ? "console" : "desktop");
        desktopPaused = active;
        previousConsoleQuiet = ConsoleQuiet;
        previousChartsPaused = GamePausesCharts;
        previousFullscreen = fullscreen;
        UpdateChatPresencePolling();
        RefreshIncomingCallNotice();
        // A stand-alone console has no shell windows and must never touch the user's taskbar.
        if (!desktopReady) return true;
        SetDesktopTimers(active);
        if (active && changed)
        {
            HideLauncherImmediately();
            SetDockVisible(false, immediate: true);
            proximity.Stop();
        }
        else if (changed)
        {
            // A game can minimize when the launcher takes focus. Restore desktop
            // stacking and resolve the current taskbar shape before the first frame.
            if (fullscreenPeek)
            {
                fullscreenPeek = false;
                dock.Topmost = settings.DockTopmost;
            }
            LayoutDock();
            SetDockVisible(!settings.AutoHideDock, immediate: true);
            UpdateProximityTimer();
        }

        RefreshMusicSampling();
        ApplyLauncherMaterial();
        if (pendingFullscreenMaintenance) return true;
        pendingFullscreenMaintenance = true;
        app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            pendingFullscreenMaintenance = false;
            if (exiting) return;
            islandTimer.Interval = TimeSpan.FromMilliseconds(DesktopWorkPaused ? 1000 : 250);
            if (DesktopWorkPaused)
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
                LayoutIsland();
                UpdateProximity();
                desktop.SetSuspended(false);
                if (pendingSteam) _ = LoadSteam();
            }
            island?.RefreshCountdown();
        });
        return true;
    }

    void SetDesktopTimers(bool paused)
    {
        ScheduleWidgetTimer(paused);
        if (paused)
        {
            steamTimer.Stop();
            updateTimer.Stop();
        }
        else
        {
            steamTimer.Start();
            if (!desktopPreview) updateTimer.Start();
        }
    }

    void MaintainWindows()
    {
        bool changed = RefreshFullscreen();
        CheckConsoleGameLifetime();
        if (changed) return;
        if (DesktopWorkPaused)
        {
            if (fullscreenPeek && (SystemParameters.WorkArea != lastWorkArea ||
                DockBottom(lastWorkArea) != lastDockBottom || dock.Content is FrameworkElement { IsMeasureValid: false }))
                PlaceWindows();
            return;
        }
        var area = SystemParameters.WorkArea;
        long now = Environment.TickCount64;
        UpdateDockOwner(now);
        if (area != lastWorkArea || now >= nextShellLayout || dock.Content is FrameworkElement { IsMeasureValid: false })
            LayoutWindows();
        if (dock.IsVisible) RefreshRunningDock();
    }

    void UpdateProximityTimer()
    {
        if (!preview && !otherDock && !DesktopWorkPaused && (settings.AutoHideDock || compact && settings.AutoHideTray))
            proximity.Start();
        else proximity.Stop();
    }

    void OnContextMenuClosed()
    {
        if (exiting) return;
        app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (exiting || MenuTheme.IsMenuOpen) return;
            if (refreshAfterMenu && !DesktopWorkPaused && launcher.IsVisible) RenderResults();
            UpdateProximity();
        });
    }
}
