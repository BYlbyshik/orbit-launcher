using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Orbit;

// Built only into the isolated Windows test project. The scripts keep the app's
// production lifecycle, suppressing activation and visible painting on the host.
sealed partial class OrbitSession
{
    static T? SettingsPart<T>(DependencyObject root, Func<T, bool> match) where T : FrameworkElement
    {
        if (root is T part && match(part)) return part;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (SettingsPart(VisualTreeHelper.GetChild(root, i), match) is { } found) return found;
        return null;
    }

    Border CapturePaletteSettings(int width, int height, string? shot = null, string? query = null)
    {
        // Only the isolated profile's settings panel, never the desktop or real shortcuts.
        if (settingsGroup == SettingsGroup.Mobile && (mobileHost != null || settings.MobileShortcuts.Count != 0 ||
            settings.MobileLook.Wallpaper != null || phonePage == PhonePage.Connection))
            throw new InvalidOperationException("Phone screenshots require synthetic offline panels only.");
        var canvas = new Border
        {
            Background = DesktopLiquid ? backdrop?.Background : Visuals.Brush(settings.ThemeBackground),
            Child = SettingsPage(), Padding = new Thickness(22)
        };
        var size = new Size(width, height);
        canvas.Measure(size);
        canvas.Arrange(new Rect(size));
        canvas.UpdateLayout();
        if (query != null)
        {
            var box = SettingsPart<TextBox>(canvas, box => AutomationProperties.GetName(box) == "Найти настройку")
                ?? throw new InvalidOperationException("Settings search missing.");
            box.Text = query;
            canvas.UpdateLayout();
        }
        if (settingsGroup == SettingsGroup.Mobile)
        {
            var board = SettingsPart<MobileBoardPreview>(canvas, preview => preview.ActualWidth > 0)
                ?? throw new InvalidOperationException("Phone preview missing.");
            var bounds = board.TransformToAncestor(canvas).TransformBounds(new Rect(board.RenderSize));
            if (bounds.Width < 320 || bounds.Height < 235 || bounds.Bottom > height || bounds.Right > width ||
                SettingsPart<TextBlock>(board, t => t.Text == "36%") is null)
                throw new InvalidOperationException($"Phone preview clipped or missing sample data: {bounds}.");
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(canvas);
        var pixels = new int[width * height];
        bitmap.CopyPixels(pixels,width * 4,0);
        if (pixels.Distinct().Take(20).Count() < 20) throw new InvalidOperationException("Blank settings image.");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        shot ??= DesktopLiquid ? "liquid" : "theme";
        using var output = File.Create($"desktop-{shot}-{width}.png");
        encoder.Save(output);
        return canvas;
    }

    void CheckSettingsNavigation()
    {
        var before = (settingsGroup, appearancePage, phonePage, phoneLandscape, settings.MobileLandscape, settings.MobilePortrait);
        try
        {
            settings.MobileLandscape = new()
            {
                new(Guid.NewGuid(), 2, 1, WidgetMetric.Cpu), new(Guid.NewGuid(), 2, 1, WidgetMetric.Gpu),
                new(Guid.NewGuid(), 2, 1, WidgetMetric.Memory), new(Guid.NewGuid(), 2, 1, Status: MobileStatusWidget.Aura),
                new(Guid.NewGuid(), 2, 1, WidgetMetric.DiskUsed), new(Guid.NewGuid(), 2, 1, Status: MobileStatusWidget.Call)
            };
            settings.MobilePortrait = settings.MobileLandscape.Select((cell, index) =>
                index % 2 == 0 ? cell : cell with { Columns = 1 }).ToList();
            phoneLandscape = true;
            var canvas = CapturePaletteSettings(920, 660, "settings-search", "прозрачность");
            void Search(string query, string label)
            {
                var box = SettingsPart<TextBox>(canvas, field => AutomationProperties.GetName(field) == "Найти настройку")
                    ?? throw new InvalidOperationException("Lost search field.");
                box.Text = query;
                canvas.UpdateLayout();
                var result = SettingsPart<Button>(canvas, b => AutomationProperties.GetName(b) == label)
                    ?? throw new InvalidOperationException($"No settings result for {query}.");
                result.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                canvas.UpdateLayout();
                if (box.Text.Length != 0) throw new InvalidOperationException("Settings search did not dismiss.");
            }
            Search("ДОКа прозрачность", "Оформление · Прозрачность дока");
            if (settingsGroup != SettingsGroup.Appearance || appearancePage != AppearancePage.Colors)
                throw new InvalidOperationException("Search did not open the colour page.");
            Search("раскладка", "Телефон · Панель запуска");
            if (settingsGroup != SettingsGroup.Mobile || phonePage != PhonePage.Panel || mobileHost != null)
                throw new InvalidOperationException("Phone panel route started a host or selected the wrong tab.");
            CapturePaletteSettings(1100, 850, "phone-panel");
            Search("обои телефон", "Телефон · Оформление телефона");
            if (settingsGroup != SettingsGroup.Mobile || phonePage != PhonePage.Style)
                throw new InvalidOperationException("Search did not select phone appearance.");
            phoneLandscape = false;
            CapturePaletteSettings(850, 885, "phone-portrait");
            Console.WriteLine("Settings search, nested routes and synthetic phone previews passed.");
        }
        finally
        {
            (settingsGroup, appearancePage, phonePage, phoneLandscape, settings.MobileLandscape, settings.MobilePortrait) = before;
        }
    }

    internal async Task CheckWindowsCycle()
    {
        static void Check(bool success, string detail)
        {
            if (!success) throw new InvalidOperationException("Desktop/console cycle: " + detail);
        }
        static Button? Named(DependencyObject root, string caption)
        {
            if (root is Button b && AutomationProperties.GetName(b).StartsWith(caption, StringComparison.Ordinal))
                return b;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                if (Named(VisualTreeHelper.GetChild(root, i), caption) is { } button) return button;
            return null;
        }
        static void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await GameConsoleWindow.CheckExitShortcuts();
        bool installed = DesktopPreview.StableRunning();
        Check(otherDock == installed, "coexistence");
        otherDock = true;
        nextDockOwnerCheck = long.MaxValue;
        launcher.ShowActivated = false;
        launcher.ShowInTaskbar = false;
        chrome.Opacity = 0;
        launcher.IsHitTestVisible = false;
        _ = new WindowInteropHelper(launcher).EnsureHandle();
        Native.MakeOverlayClickThrough(new WindowInteropHelper(launcher).Handle);
        Start(null, null, login: false);
        await GameConsoleChecks.Until(() => launcher.IsVisible && !appsLoading && !steamLoading);
        Check(desktopReady && monitor.IsEnabled && !updateTimer.IsEnabled, "startup timers");
        Check(!dock.IsVisible && !compact && windowsKey is null, "preview interfered with the installed desktop");
        Check(desktopGameShortcut is not null, "no free F9 shortcut for the desktop preview");
        settingsGroup = SettingsGroup.Appearance;
        Open("Настройки");
        launcher.UpdateLayout();
        Check(settings.GameFollowTheme && PhoneFollowsTheme, "new profile should follow Orbit");
        Press(Named(chrome, "Игровой режим · Цвета Orbit") ?? throw new InvalidOperationException("Game link missing"));
        launcher.UpdateLayout();
        Press(Named(chrome, "Телефон · Цвета Orbit") ?? throw new InvalidOperationException("Phone link missing"));
        launcher.UpdateLayout();
        Check(!settings.GameFollowTheme && !PhoneFollowsTheme, "explicit independent palettes");
        var originalMobile = settings.MobileLook;
        var originalGame = settings.GameConsoleTheme;
        Press(Named(chrome, "Жидкое стекло") ?? throw new InvalidOperationException("Liquid swatch missing."));
        launcher.UpdateLayout();
        if (!SystemParameters.HighContrast)
        {
            await GameConsoleChecks.Until(() => backdrop?.Background is ImageBrush { ImageSource: BitmapSource { PixelWidth: 1680 } });
            Check(DesktopLiquid && Catalog.Load().DesktopLiquid && settings.GameConsoleTheme == originalGame &&
                settings.MobileLook == originalMobile, "liquid preset isolation");
            CapturePaletteSettings(1000, 715);
            CapturePaletteSettings(685, 740);
            SetBackdrop("glass");
            Check(desktopLiquidImage == null && backdrop?.Background is not ImageBrush, "respect manual background");
            SetBackdrop("satin");
            launcher.UpdateLayout();
            Press(Named(chrome, "Общая тема · Жидкое стекло") ?? throw new InvalidOperationException("Share glass missing."));
            launcher.UpdateLayout();
            Check(settings.GameConsoleAppearance?.Backdrop == GameConsoleBackdrop.Liquid &&
                settings.MobileLook == originalMobile.WithTheme(GameConsoleTheme.Crimson), "shared glass and phone colors");
            settings.MobileLook = originalMobile;
            settings.GameConsoleAppearance = null;
            settings.GameConsoleTheme = originalGame;
        }
        Press(Named(chrome, "Рубин") ?? throw new InvalidOperationException("Ruby swatch missing."));
        launcher.UpdateLayout();
        Check(!DesktopLiquid && desktopLiquidImage is null, "liquid leaked into ruby");
        Check(settings.MobileLook == originalMobile && settings.GameConsoleTheme == originalGame,
            "selecting a desktop theme also changed another surface");
        var cards = Visuals.Chrome(ThemeTone.Surface, "#A72C3B55");
        var red = cards.Color;
        Check(OrbitPalette.UsesDarkPalette && red.R > red.B && red.A == 0xA7, "red cards or opacity");
        ApplyWindowsPalette(Color.FromRgb(25, 117, 203), true);
        Check(!OrbitPalette.UsesDarkPalette && OrbitPalette.IsLight && cards.Color != red, "return to Windows");
        ApplyAccent();
        Check(OrbitPalette.UsesDarkPalette && !OrbitPalette.FollowsWindows && cards.Color == red, "restore dark palette");
        CapturePaletteSettings(1000, 715);
        CapturePaletteSettings(685, 740);
        Press(Named(chrome, "Общая тема · Рубин") ?? throw new InvalidOperationException("Theme action missing."));
        launcher.UpdateLayout();
        Check(settings.GameConsoleTheme == GameConsoleTheme.Crimson &&
            settings.MobileLook == originalMobile.WithTheme(GameConsoleTheme.Crimson) &&
            Named(chrome, "Общая тема · Рубин") is { IsEnabled: false }, "one-shot theme not applied");
        CheckSettingsNavigation();
        Open();
        var identity = await GetLocalChat();
        var phone = mobileHost = new MobileHost(MobileFolder, System.Net.IPAddress.Loopback, DispatchMobileLaunch, port: 0);
        string invitation = phone.NewInvitation();
        var process = System.Diagnostics.Process.GetCurrentProcess();
        string? shortcut = desktopGameShortcut;
        var references = new System.Collections.Generic.List<WeakReference>();
        int observers = MobileOptionsChanged?.GetInvocationList().Length ?? 0;
        async Task Visit(int i)
        {
            launcher.UpdateLayout();
            if (i == 0)
            {
                var games = Named(chrome, "Игровой режим") ?? Named(chrome, "Game mode");
                Check(games != null, "missing footer action");
                Press(games!);
            }
            else
            {
                bool handled = false;
                WindowMessage(dockSource!.Handle, 0x312, DesktopGames, 0, ref handled);
                Check(handled, "desktop shortcut dispatch");
            }
            await GameConsoleChecks.Until(() => gameConsole is { IsVisible: true } && !consoleReading);
            var active = gameConsole!;
            Check(!launcher.IsVisible && !dock.IsVisible && active.ExitHint.Text.Contains(shortcut!) &&
                active.DesktopShortcut == shortcut && !exiting, "shell still visible or shortcut changed");
            active.CheckForeground(true);
            Check(active.CheckColdMeters(), "warm-up scheduled an immediate hardware poll");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(DesktopWorkPaused && !steamTimer.IsEnabled && !updateTimer.IsEnabled && !widgetTimer.IsEnabled &&
                !proximity.IsEnabled && !dock.IsVisible, "desktop polling in console");
            Press(active.PhoneButton);
            Check(active.PhoneOpen && active.PhoneBody.Content is not null &&
                ReferenceEquals(phone, mobileHost), "phone panel");
            active.ClosePhone();
            active.OpenChatForCheck();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(active.IsChatPanelActive && ReferenceEquals(identity, await GetLocalChat()), "chat panel");
            references.Add(new WeakReference(active));
            if (i == 1) active.ExitFromChatForCheck();
            else active.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(gameConsole is null && !exiting && !DesktopWorkPaused && !dock.IsVisible &&
                !updateTimer.IsEnabled && steamTimer.IsEnabled && !gameRunWatch.IsEnabled &&
                !active.IsChatPanelActive && !active.IsConsoleForeground && !consoleReading &&
                ReferenceEquals(phone, mobileHost) && ReferenceEquals(identity, localChat), "exit cleanup");
            ReopenDesktopPreview();
            Check(launcher.IsVisible && !dock.IsVisible && desktopGameShortcut == shortcut, "reopen");
        }
        for (int i = 0; i < 3; i++) await Visit(i);
        Console.WriteLine($"Windows cycle: cold start, footer, {shortcut}, phone panel, chat, shared profile, timers, exit, reopen x3 passed. Installed copy detected: {installed}.");
        var bar = new MenuWidget { Kind = MenuWidgetKind.System, View = WidgetView.Bar, Metric = WidgetMetric.Memory };
        settings.FavoriteWidgets.Add(bar);
        BuildLauncher();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(widgetTimer.IsEnabled && widgetTimer.Interval == TimeSpan.FromSeconds(1) &&
            visibleWidgetUpdates.Count > 0, "visible widget did not restart");
        HideLauncherImmediately();
        await Task.Delay(750);
        settings.FavoriteWidgets.Remove(bar);
        Check(visibleWidgetUpdates.Count == 0, "hidden widget retained");
        Console.WriteLine($"Hidden timers: music {musicTimer.IsEnabled}, proximity {proximity.IsEnabled}, game {gameRunWatch.IsEnabled}, island {islandTimer.IsEnabled}, widgets {widgetTimer.IsEnabled}, update {updateTimer.IsEnabled}, deactivate {deactivateCheck.IsEnabled}, foreground {foregroundWatch.IsEnabled}.");
        Check(!musicTimer.IsEnabled && !proximity.IsEnabled && !gameRunWatch.IsEnabled &&
            !islandTimer.IsEnabled && !widgetTimer.IsEnabled && !updateTimer.IsEnabled &&
            !deactivateCheck.IsEnabled && !foregroundWatch.IsEnabled, "hidden surface timer leak");
        for (int period = 0; period < 3; period++)
        {
            long start = GC.GetTotalAllocatedBytes();
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Task.Delay(4000);
            process.Refresh();
            var busy = process.TotalProcessorTime - cpu;
            Console.WriteLine($"Desktop idle {period + 1} (temporary profile, dock suppressed): {busy.TotalMilliseconds:F0} ms CPU in {clock.Elapsed.TotalSeconds:F2}s, {process.WorkingSet64 / (1024d * 1024):F1} MiB working set, {(GC.GetTotalAllocatedBytes()-start)/1024} KiB allocated.");
        }
        // Diagnostic collections belong only in the test. Allow queued unload callbacks to run first.
        for(int pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        Console.WriteLine($"Closed consoles retained: {references.Count(r => r.IsAlive)}/{references.Count}; phone observers: {MobileOptionsChanged?.GetInvocationList().Length ?? 0} (desktop baseline {observers}).");
        Check(references.All(r => !r.IsAlive), "closed console retained: " +
            string.Join(", ", references.Select((value, i) => value.IsAlive ? i + 1 : 0)));
        Check((MobileOptionsChanged?.GetInvocationList().Length ?? 0) <= observers, "phone panel observer retained");
        settings.ContinuousMonitoring = true;
        await CheckChartSleep();
        desktopReady = true;
        settings.ContinuousMonitoring = false;
        OpenGameConsole();
        await GameConsoleChecks.Until(() => gameConsole is { IsVisible: true } && !consoleReading);
        var settled = gameConsole!;
        settled.CheckForeground(true);
        await GameConsoleChecks.Until(() => settled.SettledMeters());
        settled.Close();
        Console.WriteLine("Desktop theme button, continuous history while hidden and delayed hardware readings after settling passed.");
    }
}

sealed partial class GameConsoleWindow
{
    bool SendExitForCheck()
    {
        bool handled = false;
        WindowMessage(source?.Handle ?? 0, 0x0312, ExitHotkey, 0, ref handled);
        return handled;
    }

    internal void ExitFromChatForCheck()
    {
        // Dispatch in process. No keystrokes or window messages go to the desktop.
        if (!hotkey) { ExitConsole(this, new RoutedEventArgs()); return; }
        if (!SendExitForCheck()) throw new InvalidOperationException("Exit shortcut ignored over the chat panel.");
    }

    internal static async Task CheckExitShortcuts()
    {
        var chords = new[] { (0x4003u, 0x47u, "Ctrl+Alt+G"), (0x4007u, 0x47u, "Ctrl+Alt+Shift+G"),
            (0x4007u, 0x7Au, "Ctrl+Alt+Shift+F11") };
        // These windows never create an HWND. Collision simulation cannot reserve a system shortcut.
        for (int blocked = 0; blocked <= chords.Length; blocked++)
        {
            var panel = new GameConsoleWindow(0, new Preferences(), (_, _) => Task.FromResult(MobileLaunchOutcome.Accepted),
                _ => { }, () => { }, () => { }, new AuraMusicBridge(Path.GetFullPath("fixture-player")),
                new AppAudioSession(() => null));
            int attempts = 0, closedCount = 0;
            panel.Closed += (_, _) => closedCount++;
            panel.RegisterExitShortcut(123, (handle, id, modifiers, key) =>
            {
                if (handle != 123 || id != ExitHotkey || attempts >= chords.Length ||
                    (modifiers, key) != (chords[attempts].Item1, chords[attempts].Item2))
                    throw new InvalidOperationException("Unexpected exit hotkey or retry order.");
                return attempts++ == blocked;
            });
            bool available = blocked < chords.Length;
            string expected = available ? $"Выход  Esc / {chords[blocked].Item3} / B" : "Выход  Esc / B (в окне)";
            if (attempts != Math.Min(blocked + 1, chords.Length) || panel.ExitHint.Text != expected ||
                panel.SendExitForCheck() != available)
                throw new InvalidOperationException("Wrong exit key, hint or collision handling.");
            if (!available)
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (panel.closed) throw new InvalidOperationException("Unregistered shortcut closed the console.");
                panel.BackOrExit();
            }
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (!panel.closed || closedCount != 1 || panel.SendExitForCheck())
                throw new InvalidOperationException("Console exit or stale shortcut cleanup failed.");
        }
        Console.WriteLine("Game exit: primary, both fallback shortcuts, total collision and local exit passed.");
    }

    internal GameConsoleTheme SavedThemeForCheck() => theme;
    internal bool SettledMeters() => !sampling && readings.Length > 0 && readings.All(row => row.Monitor.Revision > 0);
    internal bool CheckColdMeters() => !sampling && readings.Length > 0 &&
        readings.All(row => row.Monitor.Revision == 0) && (!sampler.IsEnabled || sampler.Interval.TotalMilliseconds > 0);
    internal void CheckForeground(bool value) => SetConsoleActivity(value);
    internal void OpenChatForCheck() => ToggleChatPanel();
}
