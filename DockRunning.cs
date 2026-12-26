using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    sealed record DockEntry(Item Item, string? WindowGroup = null);
    IReadOnlyList<RunningApp> runningApps = Array.Empty<RunningApp>();
    IReadOnlyList<string> shownRunningKeys = Array.Empty<string>();
    readonly List<(DockEntry Entry, Border Light)> dockIndicators = new();
    readonly List<ScrollViewer> dockStrips = new();

    IEnumerable<DockEntry> VisibleDockEntries()
    {
        var pins = settings.Pins.Where(item => !Hidden(item)).Take(10).ToArray();
        foreach (var pin in pins) yield return new DockEntry(pin);
        if (!settings.ShowRunningApps) yield break;
        foreach (var running in runningApps)
        {
            if (pins.Any(pin => RunningApps.Matches(pin, running))) continue;
            if (settings.HiddenItems.Any(hidden => RunningApps.Matches(hidden, running))) continue;
            yield return new DockEntry(running.Item, running.Key);
        }
    }

    RunningApp? WindowGroupFor(DockEntry entry) => runningApps.FirstOrDefault(app => entry.WindowGroup is not null
        ? string.Equals(entry.WindowGroup, app.Key, StringComparison.OrdinalIgnoreCase)
        : RunningApps.Matches(entry.Item, app));

    volatile bool scanningWindows;
    int appActivation;
    readonly Dictionary<string, long> recentLaunches = new(StringComparer.OrdinalIgnoreCase);
    long nextActivationNotice;

    bool DockPointerHeld => Mouse.Captured is DependencyObject captured && ReferenceEquals(Window.GetWindow(captured), dock);

    async void RefreshRunningDock()
    {
        if (!desktopReady || scanningWindows || exiting || DesktopWorkPaused) return;
        scanningWindows = true;
        try
        {
            var previous = runningApps;
            var snapshot = await System.Threading.Tasks.Task.Run(() => RunningApps.IncludeBackground(RunningApps.Snapshot(), previous));
            if (dock.Dispatcher.HasShutdownStarted) return;
            await dock.Dispatcher.InvokeAsync(() =>
            {
                if (exiting || DesktopWorkPaused) return;
                runningApps = snapshot;
                RefreshDockPicker();
                var visible = VisibleDockEntries().Where(entry => entry.WindowGroup is not null)
                    .Select(entry => entry.WindowGroup!).ToArray();
                if (dockPicker == null && !MenuTheme.IsMenuOpen && !dock.IsMouseOver && !DockPointerHeld &&
                    !launcher.IsVisible && !shownRunningKeys.SequenceEqual(visible, StringComparer.OrdinalIgnoreCase))
                {
                    BuildDock();
                    PlaceWindows();
                }
                else UpdateDockIndicators();
            }, System.Windows.Threading.DispatcherPriority.Background);
        }
        finally { scanningWindows = false; }
    }

    void UpdateDockIndicators()
    {
        nint foreground = RunningApps.GetForegroundWindow();
        foreach (var (entry, light) in dockIndicators)
        {
            var group = WindowGroupFor(entry);
            light.Visibility = group is null ? Visibility.Hidden : Visibility.Visible;
            bool active = group?.Windows.Any(window => window.Handle == foreground) == true;
            light.Width = active ? 12 : 4;
            light.Opacity = active ? 1 : group?.Windows.All(window => window.InBackground) == true ? .44 : .72;
        }
    }

    void ActivateDockEntry(DockEntry entry, FrameworkElement origin)
    {
        var group = entry.WindowGroup is { } key
            ? runningApps.FirstOrDefault(app => string.Equals(key, app.Key, StringComparison.OrdinalIgnoreCase))
            : null;
        _ = ActivateApp(entry.Item, origin, group);
    }

    async Task ActivateApp(Item item, FrameworkElement? origin = null, RunningApp? group = null, RunningWindow? selected = null,
        Action<string>? launchError = null)
    {
        int request = Interlocked.Increment(ref appActivation);
        bool Current() => !Volatile.Read(ref exiting) && request == Volatile.Read(ref appActivation);
        bool starting = false;
        try
        {
            if (MenuTheme.IsMenuOpen) await Dispatcher.Yield(DispatcherPriority.Input);
            if (!Current()) return;

            var snapshot = runningApps;
            var (target, hasInstance) = await Task.Run(() => Current()
                ? RunningApps.ResolveActivation(item, snapshot, group, selected) : default);
            if (!Current()) return;

            if (target is not null)
            {
                var restored = await Task.Run(() => RunningApps.Restore(target, Current));
                if (!Current()) return;
                HideLauncherImmediately();
                if (restored is WindowActivation.Background or WindowActivation.Unavailable &&
                    await OpenBackgroundAura()) return;
                if (Current() && restored != WindowActivation.Foreground)
                    ReportActivation(item, restored, launchError);
                RefreshRunningDock();
                return;
            }

            if (hasInstance)
            {
                HideLauncherImmediately();
                if (!await OpenBackgroundAura() && Current()) ReportActivation(item, WindowActivation.Background, launchError);
                return;
            }

            if (item.Target.Length == 0) { RefreshRunningDock(); return; }
            long now = Environment.TickCount64;
            foreach (string expired in recentLaunches.Where(pair => now - pair.Value >= 1800).Select(pair => pair.Key).ToArray())
                recentLaunches.Remove(expired);
            if (recentLaunches.ContainsKey(item.Target)) return;

            recentLaunches[item.Target] = now;
            starting = true;
            HideLauncher();
            if (origin is not null) ShowDockLaunch(item, origin);
            await Task.Run(() => Catalog.Launch(item));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
        {
            if (starting) recentLaunches.Remove(item.Target);
            if (!Current()) return;
            string message = "Не удалось открыть «" + item.Name + "». " + ex.Message;
            if (launchError is not null) launchError(message);
            else if (gamePreviewActive) gameConsole?.ShowFailure(message);
            else if (mobilePreviewActive)
            {
                mobileStatus = message;
                MobileOptionsChanged?.Invoke();
            }
            else
            {
                Open();
                Report(message);
            }
        }

        async Task<bool> OpenBackgroundAura()
        {
            var result = await Task.Run(() => AuraAppLauncher.OpenFromShortcut(item, Current));
            if (!Current() || result is null) return false;
            if (result == AuraLaunchResult.Failed)
            {
                if (launchError is not null) launchError("Не удалось открыть AURA.");
                else Report("Не удалось открыть AURA.");
            }
            else RefreshRunningDock();
            return true;
        }
    }

    void ReportActivation(Item item, WindowActivation result, Action<string>? launchError)
    {
        string message = result switch
        {
            WindowActivation.Background => $"«{item.Name}» работает в фоне. Если значок в трее, откройте приложение через него.",
            WindowActivation.Busy => $"«{item.Name}» пока не отвечает. Повторите, когда окно станет доступно.",
            WindowActivation.Unavailable => $"Окно «{item.Name}» изменилось. Нажмите на значок ещё раз.",
            _ => $"Окно «{item.Name}» можно выбрать на панели задач."
        };
        if (launchError is not null) { launchError(message); return; }
        Report(message);
        long now = Environment.TickCount64;
        if (result == WindowActivation.AttentionRequired || preview || !tray.Visible || now < nextActivationNotice) return;
        nextActivationNotice = now + 2500;
        tray.ShowBalloonTip(2200, "Orbit", message, System.Windows.Forms.ToolTipIcon.Info);
    }

    ContextMenu DockContextMenu(DockEntry entry, FrameworkElement origin)
    {
        var menu = new ContextMenu();
        void Fill()
        {
            menu.Items.Clear();
            if (WindowGroupFor(entry) is { } group)
            {
                var windows = group.Windows.Where(window => window.Handle != 0).ToArray();
                foreach (var window in windows)
                {
                    string caption = window.Title.Length <= 70 ? window.Title : window.Title[..67] + "…";
                    AddMenu(menu, window.InBackground ? "В фоне: " + caption : caption,
                        () => _ = ActivateApp(entry.Item, origin, group, window));
                }
                if (group.Windows.Any(window => window.InBackground))
                    AddMenu(menu, "Перейти в системный трей", RevealNotificationArea);
                if (menu.Items.Count > 0) menu.Items.Add(new Separator());
                var foreground = RunningApps.GetForegroundWindow();
                var current = windows.FirstOrDefault(window => window.Handle == foreground) ?? windows.FirstOrDefault();
                if (current is not null && !current.InBackground)
                    AddMenu(menu, "Закрыть окно", () => { if (!RunningApps.Close(current)) Report("Окно уже закрыто или недоступно."); });
                if (windows.Count(window => !window.InBackground) > 1)
                    AddMenu(menu, "Закрыть все окна", () =>
                    {
                        foreach (var window in windows.Where(window => !window.InBackground)) RunningApps.Close(window);
                    });
                if (RunningApps.CanTerminate(group))
                {
                    var terminate = new MenuItem { Header = "Завершить задачу…", Foreground = Chrome(ThemeTone.Danger, "#FFB1BA") };
                    terminate.Click += (_, _) => EndDockTask(entry);
                    menu.Items.Add(terminate);
                }
                if (entry.Item.Target.Length > 0) menu.Items.Add(new Separator());
            }
            if (entry.Item.Target.Length == 0) return;
            var actions = ItemMenu(entry.Item);
            while (actions.Items.Count > 0)
            {
                object menuItem = actions.Items[0];
                actions.Items.RemoveAt(0);
                menu.Items.Add(menuItem);
            }
        }
        Fill();
        menu.Opened += (_, _) => Fill();
        return menu;
    }

    void RevealNotificationArea()
    {
        HideLauncher();
        trayHoldUntil = Environment.TickCount64 + 4500;
        UpdateProximity();
        WindowsKey.FocusNotificationArea();
    }

    void EndDockTask(DockEntry entry)
    {
        if (WindowGroupFor(entry) is not { } group || !RunningApps.CanTerminate(group)) return;
        bool previous = modal;
        modal = true;
        try
        {
            if (MessageBox.Show(dock, $"Принудительно завершить «{entry.Item.Name}»? Несохранённые данные могут быть потеряны.",
                "Завершение задачи", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            var (requested, failed) = RunningApps.Terminate(group);
            Report(failed > 0 ? "Не все процессы удалось завершить. Возможно, Windows ограничила доступ."
                : requested > 0 ? "Запрошено завершение задачи." : "Задача уже закрыта.");
            if (failed > 0) MessageBox.Show(dock, "Не все процессы удалось завершить.", "Orbit", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally { modal = previous; }
    }

    ScrollViewer DockStrip(UIElement content, HorizontalAlignment alignment)
    {
        var strip = new ScrollViewer
        {
            Content = content, HorizontalAlignment = alignment,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false, Padding = new Thickness(0, 5, 0, 0)
        };
        strip.PreviewMouseWheel += (_, e) =>
        {
            if (strip.ScrollableWidth <= 0) return;
            strip.ScrollToHorizontalOffset(strip.HorizontalOffset - e.Delta / 2.0);
            e.Handled = true;
        };
        dockStrips.Add(strip);
        return strip;
    }

    void SizeDockStrips(double areaWidth)
    {
        double max = Math.Max(30, (areaWidth / dockScale.ScaleX - 176) / 2);
        foreach (var strip in dockStrips) strip.MaxWidth = max;
    }
}
