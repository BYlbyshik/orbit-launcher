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
        var pinned = pins.Select(pin => RunningApps.DockGroup(pin, runningApps)).OfType<RunningApp>()
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var running in runningApps)
        {
            if (pinned.Contains(running.Key)) continue;
            if (settings.HiddenItems.Any(hidden => RunningApps.Matches(hidden, running))) continue;
            yield return new DockEntry(running.Item, running.Key);
        }
    }

    RunningApp? WindowGroupFor(DockEntry entry) => entry.WindowGroup is { } key
        ? runningApps.FirstOrDefault(app => string.Equals(key, app.Key, StringComparison.OrdinalIgnoreCase))
        : RunningApps.DockGroup(entry.Item, runningApps);

    volatile bool scanningWindows;
    int appActivation;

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
        _ = ActivateApp(entry.Item, origin, group, runningOnly: entry.WindowGroup is not null);
    }

    async Task<WindowActivation> ActivateApp(Item item, FrameworkElement? origin = null, RunningApp? group = null, RunningWindow? selected = null,
        Action<string>? launchError = null, bool runningOnly = false, Func<bool>? allowed = null, bool fromConsole = false)
    {
        if (allowed?.Invoke() == false) return WindowActivation.Unavailable;
        OrbitDiagnostics.Record("dock","activate",fromConsole ? "console" : runningOnly ? "running" : "open");
        // A Steam URI can be pinned independently of the console. Prefer the
        // confirmed process, including during a window recreation gap.
        if (!fromConsole && group == null && selected == null && !runningOnly &&
            item.Target.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
        {
            MobileLaunchOutcome? resumed = null;
            if (gameRun is { Entry.Kind: GameConsoleKind.Steam } run &&
                item.Target.Equals(run.Entry.MobileKey, StringComparison.OrdinalIgnoreCase))
            {
                if (run.Waiting) return WindowActivation.Busy;
                if (run.Window != null) resumed = await ResumeConsoleGame(allowed);
            }
            else if (desktopGame is { Entry.Kind: GameConsoleKind.Steam } saved &&
                item.Target.Equals(saved.Entry.MobileKey, StringComparison.OrdinalIgnoreCase))
                resumed = await ResumeDesktopGame(saved, allowed);
            if (resumed.HasValue)
            {
                if (resumed == MobileLaunchOutcome.Accepted)
                {
                    HideLauncherImmediately();
                    return WindowActivation.Foreground;
                }
                return resumed == MobileLaunchOutcome.Busy ? WindowActivation.Busy : WindowActivation.Unavailable;
            }
        }
        int request = Interlocked.Increment(ref appActivation);
        bool Current() => !Volatile.Read(ref exiting) && request == Volatile.Read(ref appActivation) &&
            (allowed == null || allowed());
        string? reservation = null;
        bool launched = false;
        try
        {
            if (MenuTheme.IsMenuOpen) await Dispatcher.Yield(DispatcherPriority.Input);
            if (!Current()) return WindowActivation.Unavailable;

            var snapshot = runningApps;
            var restored = await Task.Run(() => RunningApps.ActivateExisting(item, Current, snapshot, group, selected,
                () => dock.Dispatcher.InvokeAsync(() => { if (Current()) HideLauncherImmediately(); }).Task,
                () => PrepareNotificationArea(Current)));
            if (!Current()) return WindowActivation.Unavailable;
            if (restored is { } result)
            {
                if (OrbitDiagnostics.Enabled) OrbitDiagnostics.Record("dock","restore",result.ToString().ToLowerInvariant());
                if (result != WindowActivation.Foreground) ReportActivation(item, result, launchError);
                RefreshRunningDock();
                return result;
            }

            // A running-only tile can outlive its process while the pointer holds
            // the dock still. It must never become an implicit launcher.
            if (runningOnly || group != null || item.Target.Length == 0) { RefreshRunningDock(); return WindowActivation.Unavailable; }
            reservation = RunningApps.ReserveLaunch(item);
            if (reservation is null) return WindowActivation.Busy;
            HideLauncher();
            if (origin is not null) ShowDockLaunch(item, origin);
            launched = await Task.Run(() =>
            {
                if (!Current()) return false;
                Catalog.Launch(item);
                return true;
            });
            OrbitDiagnostics.Record("dock","launch",launched ? "ok" : "cancelled");
            return launched ? WindowActivation.Foreground : WindowActivation.Unavailable;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
        {
            OrbitDiagnostics.Failure("dock","launch",ex);
            if (!Current()) return WindowActivation.Unavailable;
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
            return WindowActivation.Unavailable;
        }
        finally
        {
            if (reservation is not null) RunningApps.FinishLaunch(reservation, launched);
        }
    }

    void ReportActivation(Item item, WindowActivation result, Action<string>? launchError)
    {
        string message = result switch
        {
            WindowActivation.Ambiguous => $"В папке «{item.Name}» открыто несколько программ. Выберите нужное окно через Alt+Tab.",
            WindowActivation.Background => $"«{item.Name}» работает, но не показало окно. Повторите через несколько секунд.",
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
                bool background = group.Windows.Any(window => window.InBackground);
                bool client = System.IO.Path.GetFileName(group.Executable).ToLowerInvariant() is
                    "steam.exe" or "steamwebhelper.exe" or "aura.exe";
                if (client || background)
                    AddMenu(menu, client ? "Показать главное окно" : "Вернуть из фона",
                        () => _ = ActivateApp(entry.Item, origin, group, runningOnly: true));
                var windows = group.Windows.Where(window => window.Handle != 0).ToArray();
                foreach (var window in windows)
                {
                    if (client && window.InBackground) continue;
                    string caption = window.Title.Length <= 70 ? window.Title : window.Title[..67] + "…";
                    AddMenu(menu, window.InBackground ? "В фоне: " + caption : caption,
                        () => _ = ActivateApp(entry.Item, origin, group, window));
                }
                if (background && !client)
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
                if (entry.Item.Target.Length > 0 && menu.Items.Count > 0 && menu.Items[menu.Items.Count-1] is not Separator)
                    menu.Items.Add(new Separator());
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

    // Let our own compact tray finish revealing before asking Explorer for its
    // visible buttons. Don't send a shortcut, move the cursor or take focus.
    async Task PrepareNotificationArea(Func<bool> current)
    {
        bool revealing = await dock.Dispatcher.InvokeAsync(() =>
        {
            if (!current() || !compact || !settings.AutoHideTray || otherDock || DesktopWorkPaused || desktopPreview)
                return false;
            trayHoldUntil = Math.Max(trayHoldUntil, Environment.TickCount64 + TrayActivation.ShellBudgetMs + 350);
            UpdateProximity();
            return trayReveal < 1;
        });
        if (revealing) await Task.Delay(235).ConfigureAwait(false);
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
