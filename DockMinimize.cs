using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

sealed partial class OrbitSession
{
    const uint MinimizeStart = 0x0016;
    delegate void MinimizeCallback(nint hook, uint type, nint window, int objectId, int childId, uint thread, uint time);
    readonly List<(DockEntry Entry, FrameworkElement Icon)> dockFlightTargets = new();
    MinimizeCallback? minimizeCallback;
    nint minimizeHook;
    nint lastMinimized;
    long lastMinimizedAt;

    void StartMinimizeEffects()
    {
        if (minimizeHook != 0) return;
        minimizeCallback = (_, _, window, objectId, childId, _, _) =>
        {
            if (window == 0 || objectId != 0 || childId != 0 || exiting || DesktopWorkPaused || !settings.DockEffects ||
                settings.MinimizeEffect == DockMinimizeEffect.Off || !SystemParameters.ClientAreaAnimation) return;
            app.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => AnimateMinimize(window));
        };
        minimizeHook = SetWinEventHook(MinimizeStart, MinimizeStart, 0, minimizeCallback, 0, 0, 2);
    }

    void StopMinimizeEffects()
    {
        if (minimizeHook != 0) UnhookWinEvent(minimizeHook);
        minimizeHook = 0;
        minimizeCallback = null;
    }

    void AnimateMinimize(nint window)
    {
        if (exiting || !dock.IsVisible || DesktopWorkPaused || settings.MinimizeEffect == DockMinimizeEffect.Off ||
            !settings.DockEffects || !SystemParameters.ClientAreaAnimation) return;
        var now = Environment.TickCount64;
        if (window == lastMinimized && now - lastMinimizedAt < 400) return;
        var group = runningApps.FirstOrDefault(app => app.Windows.Any(entry => entry.Handle == window));
        var tracked = group?.Windows.FirstOrDefault(entry => entry.Handle == window);
        if (group is null || tracked is null || RunningApps.WindowCenter(tracked) is not { } center) return;
        var target = dockFlightTargets.FirstOrDefault(slot => slot.Entry.WindowGroup is { } key
            ? string.Equals(group.Key, key, StringComparison.OrdinalIgnoreCase) : RunningApps.Matches(slot.Entry.Item, group));
        if (target.Icon is null || !target.Icon.IsLoaded || PresentationSource.FromVisual(target.Icon) is null) return;

        lastMinimized = window;
        lastMinimizedAt = now;
        dockHoldUntil = now + 800;
        UpdateProximity();
        Point end = target.Icon.PointToScreen(new Point(target.Icon.ActualWidth / 2, target.Icon.ActualHeight / 2));
        end.Y -= dockSlide.Y * VisualTreeHelper.GetDpi(dock).DpiScaleY;
        PlayDockFlight(target.Entry.Item, center, end, settings.MinimizeEffect);
    }

    FrameworkElement DockMinimizeOptions()
    {
        var mode = new MonitorPicker<DockMinimizeEffect>(new[]
        {
            (DockMinimizeEffect.Off, "Выкл"), (DockMinimizeEffect.Glide, "Скольжение"),
            (DockMinimizeEffect.Fold, "Сжатие")
        }, settings.MinimizeEffect);
        mode.Changed += () => { settings.MinimizeEffect = mode.Value; Save(); };
        return mode.Control;
    }

    [DllImport("user32.dll")]
    static extern nint SetWinEventHook(uint min, uint max, nint module, MinimizeCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    static extern bool UnhookWinEvent(nint hook);
}
