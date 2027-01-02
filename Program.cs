using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
#if ORBIT_NETWORK_PREVIEW
        bool networkPreview = true;
#else
        bool networkPreview = args is ["--network-preview"];
#endif
#if ORBIT_MOBILE_PREVIEW
        bool mobilePreview = true;
#else
        bool mobilePreview = args is ["--mobile-preview"];
#endif
#if ORBIT_GAME_PREVIEW
        bool gamePreview = true;
#else
        bool gamePreview = args is ["--game-preview"];
#endif
        if (args is ["--watch-taskbar", ..])
        {
            if (!networkPreview && !mobilePreview && !gamePreview &&
                args is [_, var owner, var token] && int.TryParse(owner, out int pid) && Guid.TryParseExact(token, "N", out var id))
                TaskbarRecovery.Watch(pid, id);
            return;
        }

        bool preview = !networkPreview && !mobilePreview && !gamePreview && args.Length >= 2 && args[0] == "--preview";
        string mutex = mobilePreview ? @"Local\OrbitLauncher.MobilePreview" :
            gamePreview ? @"Local\OrbitLauncher.GamePreview" :
            networkPreview ? @"Local\OrbitLauncher.NetworkPreview" : @"Local\OrbitLauncher";
        // Create the activation event before taking the mutex. A second launch
        // during sign-in can signal it while the first instance loads its profile.
        bool regular = !preview && !mobilePreview && !networkPreview && !gamePreview;
        bool messenger = args is ["--messenger"] || OrbitComponents.TransportOnly && args.Length == 0;
        bool launcher = args is ["--launcher"];
        if (regular && (messenger || launcher) && !OrbitComponents.CanLaunch(messenger ? "--messenger" : "--launcher")) return;
        using var activate = regular && OrbitComponents.Transport
            ? new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OrbitLauncher.ShowTransport") : null;
        using var openLauncher = regular && OrbitComponents.Desktop
            ? new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OrbitLauncher.ShowLauncher") : null;
        using var instance = new Mutex(true, mutex, out var first);
        if (!first && !preview)
        {
            if (messenger) activate?.Set();
            else if (launcher) openLauncher?.Set();
            return;
        }
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            if (regular)
            {
                OrbitDiagnostics.Start(Path.Combine(Catalog.Data, "Diagnostics"),
                    OrbitComponents.TransportOnly ? "messenger" : OrbitComponents.Transport ? "complete" : "launcher");
                OrbitDiagnostics.Record("app","launch", args is [LoginStartup.LoginArgument] ? "login" :
                    messenger ? "messenger" : launcher ? "launcher" : "normal");
                AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                {
                    if (e.ExceptionObject is Exception error) OrbitDiagnostics.Failure("app","unhandled",error);
                    OrbitDiagnostics.Current?.Flush();
                };
                // Record only control categories inside Orbit. No text, key values, screen
                // coordinates, element names, window captions or other processes.
                EventManager.RegisterClassHandler(typeof(System.Windows.Controls.Primitives.ButtonBase),
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent,
                    new RoutedEventHandler((sender, _) => OrbitDiagnostics.Record("ui",
                        sender is System.Windows.Controls.Primitives.ToggleButton ? "toggle" : "button")), true);
                EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.ClickEvent,
                    new RoutedEventHandler((sender, e) =>
                    {
                        if (ReferenceEquals(sender, e.OriginalSource)) OrbitDiagnostics.Record("ui","menu-item");
                    }), true);
            }
            MenuTheme.Install(app);
            if (mobilePreview) Catalog.UseMobilePreviewProfile();
            else if (gamePreview) Catalog.UseGamePreviewProfile();
            else if (networkPreview) Catalog.UseNetworkPreviewProfile();
            else if (!preview) TaskbarRecovery.RecoverPrevious();
            using var orbit = new OrbitSession(app, preview, networkPreview);
            using var shutdown = preview || networkPreview || mobilePreview || gamePreview ? null :
                new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OrbitLauncher.Shutdown");
            var wait = shutdown is null ? null : ThreadPool.RegisterWaitForSingleObject(shutdown,
                (_, _) => app.Dispatcher.BeginInvoke(orbit.RequestExit), null, Timeout.Infinite, true);
            bool login = args is [LoginStartup.LoginArgument];
            var activation = activate == null ? null : ThreadPool.RegisterWaitForSingleObject(activate,
                (_, _) => app.Dispatcher.BeginInvoke(orbit.PresentTransport), null, Timeout.Infinite, false);
            var home = openLauncher == null ? null : ThreadPool.RegisterWaitForSingleObject(openLauncher,
                (_, _) => app.Dispatcher.BeginInvoke(orbit.PresentLauncher), null, Timeout.Infinite, false);
            app.Startup += (_, _) =>
            {
                if ((!OrbitComponents.Transport && (mobilePreview || networkPreview)) || (!OrbitComponents.Desktop && gamePreview))
                    app.Shutdown();
                else if (mobilePreview) orbit.StartMobilePreview();
                else if (gamePreview) orbit.StartGamePreview();
                else if (networkPreview) orbit.StartNetworkPreview();
                else
                {
                    orbit.Start(preview ? args[1] : null, preview && args.Length > 2 ? args[2] : null, login);
                    if (regular && !OrbitComponents.TransportOnly)
                    {
                        if (messenger) orbit.PresentTransport();
                        else if (launcher) orbit.PresentLauncher();
                    }
                }
            };
            try { app.Run(); }
            finally { wait?.Unregister(null); activation?.Unregister(null); home?.Unregister(null); }
        }
        finally
        {
            if (regular) OrbitDiagnostics.Stop();
            if (first) instance.ReleaseMutex();
        }
    }

}

sealed partial class OrbitSession : IDisposable
{
    readonly Application app;
    readonly bool preview;
    readonly bool networkPreview;
    readonly Window dock = Floating("Orbit · панель");
    readonly Window launcher = Floating("Orbit");
    readonly DockPanel chrome = new();
    readonly Taskbar taskbar = new();
    readonly DispatcherTimer monitor = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(950) };
    readonly DispatcherTimer steamTimer = new() { Interval = TimeSpan.FromMinutes(2) };
    readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(95) };
    readonly System.Windows.Forms.NotifyIcon tray = new();
    readonly Preferences settings;
    readonly List<Item> favorites;
    Item? dragging;
    readonly DesktopWidgets desktop;
    IReadOnlyList<Item> apps = Array.Empty<Item>();
    IReadOnlyList<Item> games = Array.Empty<Item>();
    HwndSource? dockSource;
    Border? shell;
    Border? backdrop, launcherSheen;
    bool DesktopLiquid => settings.DesktopLiquid && !settings.UseWindowsAccent && !SystemParameters.HighContrast;
    Task<BitmapSource>? desktopLiquidImage;
    Brush? launcherMaterial;
    (string? Mode, string? Path, string? Tint, bool Windows) launcherMaterialKey;
    readonly TranslateTransform fly = new();
    readonly ScaleTransform grow = new(1, 1);
    readonly ScaleTransform dockScale = new(1, 1);
    readonly TranslateTransform dockSlide = new();
    readonly DispatcherTimer proximity = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(70) };
    readonly DispatcherTimer deactivateCheck = new() { Interval = TimeSpan.FromMilliseconds(105) };
    readonly DispatcherTimer dockSizeSave = new() { Interval = TimeSpan.FromMilliseconds(220) };
    bool dockWanted;
    bool fullscreen;
    double trayReveal;
    long trayHoldUntil;
    long dockHoldUntil;
    int appColumns;
    const double DefaultDockScale = .78;
    const int MinimumDockPercent = 75;
    const int MaximumDockPercent = 195;
    double dockHeight = 70;
    bool dismissing;
    int launcherMotion;
    bool refreshAfterMenu;
    int resultGeneration;
    TextBox? search;
    TextBlock? feedback;
    ScrollViewer? results;
    Item? firstResult;
    const string FavoritesPage = "Избранное";
    const string HiddenPage = "Скрытые приложения";
    string page = FavoritesPage;
    string query = "";
    string notice = "";
    bool appsLoading;
    bool steamLoading, pendingSteam, catalogDirty;
    bool compact;
    bool hotkeyRegistered;
    WindowsKey? windowsKey;
    bool exiting;

    public OrbitSession(Application app, bool preview, bool networkPreview = false, bool desktopPreview = false)
    {
        this.app = app;
        this.preview = preview;
        this.networkPreview = networkPreview;
        this.desktopPreview = desktopPreview;
        settings = preview ? new() : Catalog.Load();
        if (desktopPreview) PrepareDesktopPreview();
        favorites = settings.Favorites ??= new List<Item>(settings.Pins);
        ApplyAccent();
        OrbitPalette.Changed += ThemeChanged;
        desktop = new DesktopWidgets(settings, Save, Launch,
            entry => BuildWidget(new List<MenuWidget>(), entry.Widget, entry), Accent);
        dock.ShowActivated = false;
        dock.Topmost = settings.DockTopmost;
        dock.SizeToContent = SizeToContent.WidthAndHeight;
        dock.SourceInitialized += (_, _) =>
        {
            dockSource = HwndSource.FromHwnd(new WindowInteropHelper(dock).Handle);
            dockSource?.AddHook(WindowMessage);
            if (!preview && !networkPreview)
            {
                if (OrbitComponents.Desktop)
                {
                    ConfigureLauncherKey();
                    BindGameShortcut();
                }
                if (OrbitComponents.Transport) ConfigureChatHotkey();
            }
        };
        launcher.Topmost = true;
        UpdateMenuSize(SystemParameters.WorkArea, SystemParameters.WorkArea.Height - 90);
        var motion = new TransformGroup();
        motion.Children.Add(grow);
        motion.Children.Add(fly);
        chrome.RenderTransformOrigin = new Point(.5, 1);
        chrome.RenderTransform = motion;
        launcher.Content = chrome;
        launcher.Deactivated += (_, _) => Dispatcher.CurrentDispatcher.BeginInvoke(CheckLauncherFocus,
            fullscreenPeek ? DispatcherPriority.Send : DispatcherPriority.Input);
        deactivateCheck.Tick += (_, _) => CheckLauncherFocus();
        launcher.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                HideLauncher();
                e.Handled = true;
            }
        };
        launcher.Closing += (_, e) => { if (!exiting) { e.Cancel = true; HideLauncher(); } };
        monitor.Tick += (_, _) => MaintainWindows();
        gameRunWatch.Tick += (_, _) => TickConsoleRun();
        proximity.Tick += (_, _) => UpdateProximity();
        widgetTimer.Tick += (_, _) => SampleWidgets();
        musicTimer.Tick += (_, _) => SampleMusic();
        islandTimer.Tick += (_, _) => UpdateIslandTimer();
        updateTimer.Tick += (_, _) => UpdateTick();
        dockSizeSave.Tick += (_, _) => { dockSizeSave.Stop(); Save(); };
        steamTimer.Tick += async (_, _) => await LoadSteam();
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RenderResults(); };
    }

    static Window Floating(string title) => new()
    {
        Title = title, WindowStyle = WindowStyle.None, AllowsTransparency = true,
        Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
        FontFamily = new FontFamily("Segoe UI Variable, Segoe UI"),
        UseLayoutRounding = true, SnapsToDevicePixels = true, WindowStartupLocation = WindowStartupLocation.Manual
    };

    public async void Start(string? previewPath, string? previewMode, bool login)
    {
        if (!preview && OrbitComponents.TransportOnly)
        {
            StartTransport(login);
            return;
        }
        if (previewPath is not null && previewMode == "docs-local-chat")
        {
            PreviewLocalChat(previewPath);
            app.Shutdown();
            return;
        }
        if (previewPath is not null && previewMode == "docs-voice-overlay")
        {
            PreviewVoiceOverlay(previewPath);
            app.Shutdown();
            return;
        }
        if (previewPath is not null && previewMode is "island" or "island-timer" or "island-note")
        {
            PreviewIsland(previewPath, previewMode);
            app.Shutdown();
            return;
        }
        bool docs = previewMode?.StartsWith("docs-", StringComparison.Ordinal) == true;
        if (previewMode == "small") UpdateMenuSize(new Rect(0, 0, 1280, 720), 640);
        UpdateDockScale(previewMode == "small" ? 1280 : SystemParameters.WorkArea.Width);
        if (previewMode == "running") runningApps = await Task.Run(RunningApps.Snapshot);
        if (docs) SetDocumentationPreview(previewMode!);
        if (previewMode is "docs-theme-light" or "docs-theme-dark")
            ApplyWindowsPalette(Color.FromRgb(25, 117, 203), previewMode == "docs-theme-light");
        if (previewMode == "appearance-windows")
        {
            settings.UseWindowsAccent = true;
            ApplyAccent();
        }
        // Resolve the Win hook and any fallback before drawing the handle.
        if (!preview) _ = new WindowInteropHelper(dock).EnsureHandle();
        BuildDock();
        desktopReady = !preview;
        if (!preview)
        {
            dockWanted = !otherDock && !settings.AutoHideDock && !Native.IsFullscreenWindow(Native.GetForegroundWindow());
            dock.Opacity = dockWanted ? 1 : 0;
            dockSlide.Y = dockWanted ? 0 : dockHeight;
            if (dockWanted) dock.Show();
            if (!otherDock) StartMinimizeEffects();
            StartForegroundMonitor();
            MenuTheme.MenuClosed += OnContextMenuClosed;
            SetupTray();
            if (OrbitComponents.Transport)
            {
                ResumeLocalChat();
                RestoreGroupNetwork();
            }
            RestoreMobileNetwork();
            monitor.Start();
            ScheduleWidgetTimer(paused: false);
            if (!desktopPreview) updateTimer.Start();
            steamTimer.Start();
            MaintainWindows();
            if (DesktopWorkPaused) desktop.SetSuspended(true);
            desktop.Refresh();
            _ = app.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (!exiting && !DesktopWorkPaused && builtPage is null) BuildLauncher();
            });
            if (windowsKey?.Active != true && !hotkeyRegistered && notice.Length == 0)
                notice = "Сочетание занято. Выберите другое в настройках Orbit.";
            if (desktopPreview && settings.PreviewStartInGames) OpenGameConsole();
            else if (desktopPreview || login && settings.OpenLauncherAtLogin && !WinOnlyActive) Open();
        }
        if (login) await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!docs) await LoadApps();
        if (previewPath is not null)
        {
            if (previewMode == "widget-library")
            {
                var library = Panel(Chrome(ThemeTone.Window, "#172137"), 0, new Thickness(18));
                library.Child = WidgetLibraryBody(_ => { }, () => { });
                var librarySize = new Size(670, 505);
                library.Measure(librarySize);
                library.Arrange(new Rect(librarySize));
                library.UpdateLayout();
                SavePreview(library, previewPath, (int)librarySize.Width, (int)librarySize.Height);
                app.Shutdown();
                return;
            }
            if (previewMode == "search") query = "7-Zip";
            if (previewMode is "settings" or "appearance" or "appearance-windows" or "updates")
            {
                page = "Настройки";
                if (previewMode is "appearance" or "appearance-windows") settingsGroup = SettingsGroup.Appearance;
                if (previewMode == "updates") settingsGroup = SettingsGroup.Updates;
            }
            if (previewMode == "game-cover")
            {
                settings.Steam = true;
                await LoadSteam();
                if (games.FirstOrDefault(item => item.IconPath is not null) is { } sample) favorites.Add(sample);
                settings.GameStyle = FavoriteGameStyle.FullCover;
            }
            if (previewMode is "workspace" or "monitoring")
            {
                var sampleSection = new MenuSection
                {
                    Title = "Работа",
                    Items = new() { new("Проводник", "explorer.exe"), new("Справка Windows", "https://support.microsoft.com/windows") },
                    Widgets = Enum.GetValues<MenuWidgetKind>().Where(kind => kind is not (MenuWidgetKind.Steam or MenuWidgetKind.Picture or MenuWidgetKind.Custom or MenuWidgetKind.GitHub or MenuWidgetKind.Music or MenuWidgetKind.Html))
                        .Select(kind => new MenuWidget { Kind = kind, Content = kind == MenuWidgetKind.Note ? "Проверить макеты и собрать обновление." : "" }).ToList()
                };
                settings.Sections.Add(sampleSection);
                page = SectionPage(sampleSection);
                if (previewMode == "monitoring")
                {
                    settings.ContinuousMonitoring = true;
                    sampleSection.Widgets = new()
                    {
                        new() { Kind = MenuWidgetKind.System, Metric = WidgetMetric.Cpu, View = WidgetView.Chart, IntervalSeconds = 1 },
                        new() { Kind = MenuWidgetKind.System, Metric = WidgetMetric.Memory, View = WidgetView.Bar },
                        new() { Kind = MenuWidgetKind.Storage, Metric = WidgetMetric.DiskActive, View = WidgetView.Chart, IntervalSeconds = 1 },
                        new() { Kind = MenuWidgetKind.Storage, Metric = WidgetMetric.DiskRead, View = WidgetView.Chart, IntervalSeconds = 1 },
                        new() { Kind = MenuWidgetKind.Network, Metric = WidgetMetric.Download, View = WidgetView.Chart, IntervalSeconds = 1 }
                    };
                    for (int pass = 0; pass < 3; pass++)
                    {
                        SampleWidgets();
                        await Task.Delay(1050);
                    }
                }
            }
            if (previewMode is "steam" or "favorite-game")
            {
                settings.Steam = true;
                await LoadSteam();
                if (previewMode == "steam") page = "Steam";
                else if (games.FirstOrDefault() is { } sample) favorites.Add(sample);
                Console.WriteLine($"Steam: {games.Count} installed, {games.Count(game => game.LastPlayed > 0)} recently played");
            }
            BuildLauncher();
            await IconLoader.DrainPreview();
            var content = (UIElement)launcher.Content;
            var size = new Size(Math.Round(launcher.Width), Math.Round(launcher.Height));
            content.Measure(size);
            content.Arrange(new Rect(size));
            content.UpdateLayout();
            SavePreview(content, previewPath, (int)size.Width, (int)size.Height);
            var dockContent = (UIElement)dock.Content;
            dockContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var bounds = dockContent.DesiredSize;
            dockContent.Arrange(new Rect(bounds));
            SavePreview(dockContent, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(previewPath))!, "dock.png"),
                (int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height));
            app.Shutdown();
            return;
        }
        await LoadSteam();
    }

    static void SavePreview(Visual content, string path, int width, int height)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    async Task LoadApps()
    {
        if (appsLoading) return;
        appsLoading = true;
        try
        {
            var work = new TaskCompletionSource<IReadOnlyList<Item>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { work.SetResult(Catalog.Apps()); }
                catch (Exception ex) { work.SetException(ex); }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            apps = await work.Task;
        }
        catch (Exception ex) { Report("Ошибка каталога. " + ex.Message); }
        finally { appsLoading = false; CatalogResultsChanged(); }
    }

    async Task LoadSteam()
    {
        if (steamLoading) return;
        if (DesktopWorkPaused && !preview) { pendingSteam = true; return; }
        pendingSteam = false;
        if (!settings.Steam) { games = Array.Empty<Item>(); RefreshSteamWidgets(); CatalogResultsChanged(steam: true); return; }
        steamLoading = true;
        try
        {
            var found = await Task.Run(Catalog.SteamGames);
            if (settings.Steam) games = found;
        }
        catch (Exception ex) { Report("Ошибка чтения Steam. " + ex.Message); }
        finally { steamLoading = false; if (!DesktopWorkPaused) RefreshSteamWidgets(); CatalogResultsChanged(steam: true); }
    }

    void CatalogResultsChanged(bool steam = false)
    {
        if (!steam && !consoleReading && gameConsole is not null) FillConsoleLibrary();
        if (exiting || query.Length == 0 && (!steam || page != "Steam")) return;
        if (preview || launcher.IsVisible && !DesktopWorkPaused) RenderResults();
        else catalogDirty = true;
    }

    internal void PresentLauncher()
    {
        if (!exiting && OrbitComponents.Desktop) Open();
    }

    void SetupTray()
    {
        tray.Icon = OrbitComponents.TrayIcon;
        tray.Text = desktopPreview ? "Orbit 3.0 · " + HotkeyLabel() : OrbitComponents.Edition;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        var showLauncher = menu.Items.Add(desktopPreview ? "Открыть Orbit 3.0" : "Orbit Launcher", null, (_, _) => Open());
        menu.Opening += (_, _) => showLauncher.Visible = !WinOnlyActive;
        if (!desktopPreview && OrbitComponents.Transport)
            menu.Items.Add("Orbit Messenger", null, (_, _) => PresentTransport());
        menu.Items.Add("Настройки Orbit", null, (_, _) => Open("Настройки"));
        menu.Items.Add("Игровой режим · Бета" + (desktopGameShortcut is null ? "" : "    " + desktopGameShortcut), null, (_, _) => OpenGameConsole());
        var islandItem = menu.Items.Add("Показать остров", null, (_, _) => ToggleIsland());
        menu.Opening += (_, _) => islandItem.Text = $"{(settings.IslandEnabled ? "Скрыть" : "Показать")} «{IslandName}»";
        menu.Items.Add("Добавить виджет на рабочий стол", null, (_, _) => OpenWidgetLibrary(null));
        menu.Items.Add(desktopPreview ? "Завершить Orbit 3.0" : "Выйти", null, (_, _) => Exit());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => Toggle();
        tray.Visible = true;
    }

    nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x312 && wParam == 1) { Toggle(); handled = true; }
        else if (message == 0x312 && wParam == ChatHotkeyRegistration) { ChatHotkeyPressed(); handled = true; }
        else if (message == 0x312 && wParam == DesktopGames && desktopGameShortcut is not null)
        {
            handled = true;
            app.Dispatcher.BeginInvoke(SwitchGameMode, DispatcherPriority.Input);
        }
        return 0;
    }

    void ConfigureLauncherKey()
    {
        if (preview || dockSource is null) return;
        if (!desktopPreview && (settings.UseWindowsKey || settings.WinOnlyLauncher) && windowsKey?.Active == true) return;
        bool requestedWin = !desktopPreview && (settings.UseWindowsKey || settings.WinOnlyLauncher);
        windowsKey?.Dispose();
        windowsKey = null;
        if (hotkeyRegistered) Native.UnregisterHotKey(dockSource.Handle, 1);
        hotkeyRegistered = false;
        if (requestedWin)
        {
            var dispatcher = launcher.Dispatcher;
            windowsKey = new WindowsKey(() =>
            {
                if (dispatcher.HasShutdownStarted) return;
                nint invokedFrom = Native.GetForegroundWindow();
                dispatcher.BeginInvoke(() =>
                {
                    if (modal || exiting) return;
                    nint current = Native.GetForegroundWindow();
                    if (current != 0 && current != invokedFrom && !Native.IsOwnWindow(current)) return;
                    Toggle(fromWin: true);
                }, DispatcherPriority.Input);
            });
            if (windowsKey.Active) { Report(""); return; }
            windowsKey.Dispose();
            windowsKey = null;
            if (settings.WinOnlyLauncher)
            {
                settings.WinOnlyLauncher = false;
                Save();
            }
        }
        hotkeyRegistered = Register(settings.Modifiers, settings.Hotkey);
        Report(requestedWin ? (hotkeyRegistered
            ? "Клавиша Win недоступна. Работает запасное сочетание."
            : "Клавиша Win и запасное сочетание недоступны.")
            : hotkeyRegistered ? "" : "Это сочетание недоступно.");
    }

    bool Register(uint modifiers, string key, int id = 1) =>
        dockSource is not null && Enum.TryParse<Key>(key, out var value) && value != Key.None &&
        Native.RegisterHotKey(dockSource.Handle, id, modifiers | 0x4000, (uint)KeyInterop.VirtualKeyFromKey(value));

    string HotkeyLabel() => windowsKey?.Active == true || preview && settings.UseWindowsKey
        ? "Win" : desktopPreview && !hotkeyRegistered ? "Через трей" : ShortcutLabel(settings.Modifiers, settings.Hotkey);

    static string ShortcutLabel(uint modifiers, string key) => string.Join(" + ", new[]
    {
        (modifiers & 2) != 0 ? "Ctrl" : "",
        (modifiers & 1) != 0 ? "Alt" : "",
        (modifiers & 4) != 0 ? "Shift" : "",
        (modifiers & 8) != 0 ? "Win" : "",
        key == "Space" ? "Пробел" : key
    }.Where(part => !string.IsNullOrEmpty(part)));

    double PreferredDockScale(double width)
    {
        if (settings.DockScalePercent is int percent)
            return DefaultDockScale * Math.Clamp(percent, MinimumDockPercent, MaximumDockPercent) / 100;
        return settings.DockSize switch
        {
            "large" => 1.5,
            "auto" => Math.Clamp(1.13 + (width - 1280) / 4400, 1.03, 1.5),
            _ => DefaultDockScale
        };
    }

    void UpdateDockScale(double width)
    {
        double baseWidth = Math.Max(340, Math.Ceiling(Math.Min(10, settings.Pins.Count) / 2.0) * 112 + 114);
        double scale = Math.Min(PreferredDockScale(width), Math.Max(.42, (width - 24) / baseWidth));
        dockScale.ScaleX = dockScale.ScaleY = scale;
        SizeDockStrips(width);
    }

    void UpdateMenuSize(Rect area, double availableHeight)
    {
        double width = settings.MenuWidthPercent is int widthPercent
            ? area.Width * Math.Clamp(widthPercent, 30, 99) / 100
            : Math.Clamp(778 + (area.Width - 1280) * .23, 760, 1190);
        double height = settings.MenuHeightPercent is int heightPercent
            ? availableHeight * Math.Clamp(heightPercent, 30, 99) / 100
            : Math.Clamp(area.Height * .64, 490, 760);
        launcher.Width = Math.Max(260, Math.Min(area.Width - 24, width));
        launcher.Height = Math.Max(240, Math.Min(availableHeight - 18, height));
        int columns = Math.Clamp((int)((launcher.Width - 48) / 111), 3, 10);
        if (columns == appColumns) return;
        appColumns = columns;
        if (launcher.IsVisible) RenderResults();
    }

    void LayoutWindows()
    {
        if (!OrbitComponents.Desktop) return;
        LayoutDock();
        LayoutIsland();
        UpdateProximityTimer();
        UpdateProximity();
    }

    void LayoutDock()
    {
        if (!DesktopWorkPaused)
        {
            if (!desktopPreview && settings.CompactTaskbar) compact = taskbar.TryCompact(settings.AutoHideTray ? trayReveal : 1);
            else { taskbar.Disable(); compact = false; }
        }

        nextShellLayout = Environment.TickCount64 + (settings.CompactTaskbar && !compact ? 1000 : 3500);
        PlaceWindows();
    }

    double DockBottom(Rect area) =>
        (DesktopWorkPaused ? fullscreen && fullscreenCoversPrimary : compact)
            ? SystemParameters.PrimaryScreenHeight - 3 : area.Bottom - 8;

    void PlaceWindows()
    {
        var area = lastWorkArea = SystemParameters.WorkArea;
        var dpi = VisualTreeHelper.GetDpi(dock);
        UpdateDockScale(area.Width);
        var surface = (FrameworkElement)dock.Content;
        if (!surface.IsMeasureValid) surface.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = surface.DesiredSize.Width;
        dockHeight = surface.DesiredSize.Height;
        lastDockBottom = DockBottom(area);
        dock.Left = Math.Round((area.Left + (area.Width - width) / 2) * dpi.DpiScaleX) / dpi.DpiScaleX;
        dock.Top = lastDockBottom - dockHeight;
        UpdateMenuSize(area, dock.Top - area.Top);
        launcher.Left = area.Left + (area.Width - launcher.Width) / 2;
        launcher.Top = Math.Max(area.Top, dock.Top - launcher.Height - 8);
    }

    void UpdateProximity()
    {
        if (otherDock || dock.Content is not FrameworkElement surface) return;
        if (DesktopWorkPaused) { SetDockVisible(fullscreenPeek, immediate: true); return; }
        bool autoTray = compact && settings.AutoHideTray;
        if (!settings.AutoHideDock && !autoTray) { SetDockVisible(true); return; }

        var cursor = System.Windows.Forms.Cursor.Position;
        var screen = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        var dpi = VisualTreeHelper.GetDpi(dock);
        double left = dock.Left * dpi.DpiScaleX;
        double right = left + surface.DesiredSize.Width * dpi.DpiScaleX;
        double top = dock.Top * dpi.DpiScaleY;
        double margin = dockWanted ? 46 : 24;
        bool dockNear = cursor.X >= left - margin && cursor.X <= right + margin &&
            cursor.Y >= top - margin && cursor.Y < screen.Bottom;
        long now = Environment.TickCount64;
        if (dockNear || (surface.IsMouseOver && dockWanted)) dockHoldUntil = now + 190;
        SetDockVisible(!settings.AutoHideDock || launcher.IsVisible || dockNear || now < dockHoldUntil ||
            DockPointerHeld || MenuTheme.IsMenuOpen || dockPicker != null);

        if (!autoTray) return;
        bool trayNear = taskbar.IsNear(cursor, trayReveal > 0);
        if (trayNear)
            trayHoldUntil = Math.Max(trayHoldUntil, now + (System.Windows.Forms.Control.MouseButtons == System.Windows.Forms.MouseButtons.None ? 260 : 1200));
        double target = trayNear || now < trayHoldUntil ? 1 : 0;
        double next = !OrbitPalette.MotionEnabled ? target :
            trayReveal < target ? Math.Min(target, trayReveal + .28) : Math.Max(target, trayReveal - .23);
        if (next == trayReveal) return;
        trayReveal = next;
        compact = taskbar.TryCompact(trayReveal);
    }

    void SetDockVisible(bool show, bool immediate = false)
    {
        if (otherDock) { show = false; immediate = true; }
        if (show != dockWanted) OrbitDiagnostics.Record("dock",show ? "show" : "hide",
            fullscreenPeek ? "game" : immediate ? "immediate" : "desktop");
        if (!show) CloseDockPicker();
        if (dock.Content is UIElement surface) surface.IsHitTestVisible = show;
        if (immediate)
        {
            if (!show && !dockWanted && !dock.IsVisible) return;
            dockWanted = show;
            dock.BeginAnimation(UIElement.OpacityProperty, null);
            dockSlide.BeginAnimation(TranslateTransform.YProperty, null);
            dock.Opacity = show ? 1 : 0;
            dockSlide.Y = show ? 0 : dockHeight;
            if (show && !dock.IsVisible) dock.Show();
            else if (!show && dock.IsVisible) dock.Hide();
            return;
        }
        if (show == dockWanted)
        {
            if (!show && dock.Opacity == 0 && dock.IsVisible) dock.Hide();
            return;
        }

        dockWanted = show;
        bool animated = UseMotion;
        double duration = animated ? (show ? 290 : 195) : 1;
        if (show && !dock.IsVisible)
        {
            dockSlide.Y = dockHeight;
            dock.Show();
        }

        var fade = Motion(show ? 1 : 0, duration);
        fade.Completed += (_, _) => { if (!dockWanted && dock.IsVisible) dock.Hide(); };
        dock.BeginAnimation(UIElement.OpacityProperty, fade);
        dockSlide.BeginAnimation(TranslateTransform.YProperty,
            Motion(show ? 0 : dockHeight, duration));
    }

    void BuildDock()
    {
        if (!OrbitComponents.Desktop && !preview) return;
        CloseDockPicker();
        SetButtonTheme(settings.ThemeButtons, settings.ButtonOpacity);
        var row = new Grid();
        var motion = new DockMotion(() => UseMotion);
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        dockIndicators.Clear();
        dockFlightTargets.Clear();
        dockStrips.Clear();
        var rightStrip = DockStrip(right, HorizontalAlignment.Left);
        Grid.SetColumn(rightStrip, 2);
        row.Children.Add(DockStrip(left, HorizontalAlignment.Right));
        row.Children.Add(rightStrip);
        SizeDockStrips(SystemParameters.WorkArea.Width);
        var entries = VisibleDockEntries().ToArray();
        shownRunningKeys = entries.Where(entry => entry.WindowGroup is not null).Select(entry => entry.WindowGroup!).ToArray();
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var item = entry.Item;
            var art = AppIcon(item, 31);
            var card = new Grid { Height = 41, Width = 36, IsHitTestVisible = false };
            var button = Button(card, null, padding: new Thickness(9, settings.DockEffects ? 23 : 3, 9, 3));
            var icon = settings.DockEffects ? motion.Wrap(art, Accent, button, card) : art;
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            card.Children.Add(icon);
            var light = Panel(Accent, 2);
            light.Width = light.Height = 4;
            light.HorizontalAlignment = HorizontalAlignment.Center;
            light.VerticalAlignment = VerticalAlignment.Bottom;
            light.IsHitTestVisible = false;
            card.Children.Add(light);
            dockIndicators.Add((entry, light));
            dockFlightTargets.Add((entry, art));
            button.Click += (_, _) => { LaunchFeedback(card); ActivateDockEntry(entry, art); };
            button.ToolTip = new ToolTip { Content = item.Name, Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
                VerticalOffset = -5, IsHitTestVisible = false };
            ToolTipService.SetInitialShowDelay(button, 600);
            button.ContextMenu = DockContextMenu(entry, art);
            if (settings.DockWindowPreviews) AttachDockPicker(button, entry);
            (i % 2 == 0 ? left : right).Children.Add(button);
        }
        UpdateDockIndicators();

        var handleFace = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        handleFace.Children.Add(Glyph("\uE70E", 12, Accent));
        var grip = Panel(Accent, 2);
        grip.Width = 21;
        grip.Height = 3;
        grip.Margin = new Thickness(0, 5, 0, 0);
        handleFace.Children.Add(grip);
        bool winOnly = WinOnlyActive;
        if (winOnly)
        {
            handleFace.Children.Clear();
            handleFace.Children.Add(Label("Win", 13, Accent, true));
        }
        var handle = Button(handleFace, () => Toggle(), Chrome(ThemeTone.Control, "#303953"));
        handle.Focusable = handle.IsTabStop = !winOnly;
        handle.Cursor = winOnly ? Cursors.Arrow : Cursors.Hand;
        handle.Width = 80;
        handle.Height = 43;
        var pull = new TranslateTransform();
        handleFace.RenderTransform = pull;
        handle.Margin = new Thickness(6, 0, 6, 0);
        handle.ToolTip = winOnly ? "Меню открывается только клавишей Win" : "Потяните вверх · " + HotkeyLabel();
        Point? start = null;
        handle.PreviewMouseLeftButtonDown += (_, _) =>
        {
            if (WinOnlyActive) return;
            var cursor = System.Windows.Forms.Cursor.Position;
            start = new Point(cursor.X, cursor.Y);
        };
        handle.PreviewMouseMove += (_, e) =>
        {
            if (start is not { } origin || e.LeftButton != MouseButtonState.Pressed) return;
            double distance = (origin.Y - System.Windows.Forms.Cursor.Position.Y) / VisualTreeHelper.GetDpi(dock).DpiScaleY;
            if (UseMotion) pull.Y = -Math.Clamp(distance / 3, 0, 8);
            if (distance < 18) return;
            e.Handled = true;
            start = null;
            pull.Y = 0;
            handle.ReleaseMouseCapture();
            Open(pullDistance: distance);
        };
        handle.PreviewMouseLeftButtonUp += (_, _) => { start = null; pull.Y = 0; };
        handle.LostMouseCapture += (_, _) => { start = null; pull.Y = 0; };
        handle.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(handle, 1);
        row.Children.Add(handle);

        var surface = Panel(Brushes.Transparent, 19);
        surface.IsHitTestVisible = preview || dockWanted;
        var layers = new Grid();
        surface.Child = layers;
        var dockSkin = Panel(Material.Surface("glass", null, settings.ThemeBackground), 19,
            stroke: DesktopLiquid ? Material.RubyEdge() : Material.Edge());
        if (DesktopLiquid) dockSkin.Child = motion.CreateReflection();
        dockSkin.Margin = new Thickness(0, settings.DockEffects ? 14 : 0, 0, 0);
        dockSkin.Opacity = Math.Clamp(settings.DockOpacity, .35, 1);
        dockSkin.IsHitTestVisible = false;
        layers.Children.Add(dockSkin);
        row.Margin = new Thickness(8, 4, 8, 6);
        layers.Children.Add(row);
        surface.MinWidth = 340;
        surface.LayoutTransform = dockScale;
        surface.RenderTransform = dockSlide;
        if (settings.DockEffects) motion.Attach(surface);
        EnableDrop(surface, AddDock, acceptFiles: true);
        var menu = new ContextMenu();
        AddMenu(menu, "Настройки Orbit", () => Open("Настройки"));
        AddMenu(menu, "Закрепить файл или папку", () => PickTarget(AddDock));
        AddMenu(menu, "Перейти в системный трей", RevealNotificationArea);
        AddMenu(menu, "Выход", Exit);
        surface.ContextMenu = menu;
        dock.Content = surface;
    }

    void Toggle(bool fromWin = false)
    {
        if (WinOnlyActive && !fromWin) return;
        if (launcher.IsVisible && !dismissing) HideLauncher();
        else Open(fromWin: fromWin);
    }

    string? builtPage;

    void Open(string tab = FavoritesPage, double pullDistance = 0, bool fromWin = false)
    {
        if (OrbitComponents.TransportOnly)
        {
            if (tab == "Настройки") OpenTransportSettings();
            else PresentTransport();
            return;
        }
        if (!CanShowLauncher(tab, fromWin, launcher.IsVisible && !dismissing)) return;
        OrbitDiagnostics.Record("ui",tab == "Настройки" ? "settings" : "launcher",
            fromWin ? "win" : pullDistance > 0 ? "pull" : "open");
        CloseDockPicker();
        RefreshFullscreen();
        bool needsBuild = builtPage != tab || query.Length != 0;
        page = tab;
        query = "";
        PlaceWindows();
        if (needsBuild) BuildLauncher();
        else if (!DesktopWorkPaused && (catalogDirty || refreshAfterMenu)) RenderResults();

        if (DesktopWorkPaused)
        {
            fullscreenPeek = true;
            dock.Topmost = true;
            SetDockVisible(true, immediate: true);
        }
        if (!launcher.IsVisible)
        {
            launcher.Show();
            Reveal(pullDistance);
        }
        if (dismissing) Reveal(pullDistance);
        if (!DesktopWorkPaused) UpdateProximity();
        launcher.Activate();
        if (!preview) foregroundWatch.Start();
        search?.Focus();
    }

    static DoubleAnimation Motion(double value, double milliseconds) => new(value, TimeSpan.FromMilliseconds(milliseconds))
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
    };

    void Reveal(double pullDistance)
    {
        bool opening = !dismissing;
        int transition = ++launcherMotion;
        dismissing = false;
        chrome.IsHitTestVisible = true;
        if (!UseMotion)
        {
            SetLauncherFrame(1);
            return;
        }

        bool transform = launcher.Width * launcher.Height < 1_600_000;
        chrome.CacheMode = transform ? new BitmapCache(1) : null;
        double distance = Math.Clamp(launcher.Height * .095 - pullDistance * .8, 8, 49);
        var fade = Motion(1, 180);
        var slide = Motion(0, 260);
        var widen = Motion(1, 260);
        var unfold = Motion(1, 260);
        fade.From = opening ? 0 : launcher.Opacity;
        slide.From = opening ? distance : fly.Y;
        widen.From = opening && transform ? .956 : grow.ScaleX;
        unfold.From = opening && transform ? .908 : grow.ScaleY;
        slide.Completed += (_, _) =>
        {
            if (transition == launcherMotion) SetLauncherFrame(1);
        };
        launcher.BeginAnimation(UIElement.OpacityProperty, fade);
        fly.BeginAnimation(TranslateTransform.YProperty, slide);
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, widen);
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, unfold);
    }

    void CheckLauncherFocus()
    {
        if (!preview && launcher.IsVisible && (fullscreenPeek || !launcher.IsActive))
            RefreshFullscreen();
        if (preview || !launcher.IsVisible || launcher.IsActive || modal || dragging is not null || draggingWidget is not null)
        {
            deactivateCheck.Stop();
            return;
        }

        if (MenuTheme.IsMenuOpen || (System.Windows.Forms.Control.MouseButtons & System.Windows.Forms.MouseButtons.Left) != 0)
        {
            deactivateCheck.Start();
            return;
        }
        HideLauncher();
    }

    void SetLauncherFrame(double opacity)
    {
        launcher.BeginAnimation(UIElement.OpacityProperty, null);
        fly.BeginAnimation(TranslateTransform.YProperty, null);
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        launcher.Opacity = opacity;
        fly.Y = 0;
        grow.ScaleX = grow.ScaleY = 1;
        chrome.CacheMode = null;
    }

    void HideLauncher()
    {
        deactivateCheck.Stop();
        if (!launcher.IsVisible) return;
        if (!UseMotion)
        {
            HideLauncherImmediately();
            return;
        }
        if (dismissing) return;
        OrbitDiagnostics.Record("ui","launcher","hide");
        dismissing = true;
        int transition = ++launcherMotion;
        chrome.IsHitTestVisible = false;
        bool transform = launcher.Width * launcher.Height < 1_600_000;
        chrome.CacheMode = transform ? new BitmapCache(1) : null;
        var fade = Motion(0, 188);
        fade.From = launcher.Opacity;
        var slide = Motion(Math.Clamp(launcher.Height * .095, 15, 49), 188);
        slide.From = fly.Y;
        var narrow = Motion(transform ? .956 : 1, 188);
        narrow.From = grow.ScaleX;
        var fold = Motion(transform ? .908 : 1, 188);
        fold.From = grow.ScaleY;
        fade.Completed += (_, _) =>
        {
            if (transition != launcherMotion) return;
            launcher.Hide();
            foregroundWatch.Stop();
            SetLauncherFrame(0);
            dismissing = false;
            UpdateProximity();
        };
        launcher.BeginAnimation(UIElement.OpacityProperty, fade);
        fly.BeginAnimation(TranslateTransform.YProperty, slide);
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, narrow);
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, fold);
    }

    void HideLauncherImmediately()
    {
        deactivateCheck.Stop();
        foregroundWatch.Stop();
        bool pairedDock = fullscreenPeek;
        fullscreenPeek = false;
        if (launcher.IsVisible)
        {
            if (!dismissing) OrbitDiagnostics.Record("ui","launcher","hide-now");
            ++launcherMotion;
            dismissing = false;
            launcher.Hide();
            searchTimer.Stop();
            CancelSearch();
            chrome.IsHitTestVisible = false;
            SetLauncherFrame(0);
        }
        if (pairedDock)
        {
            SetDockVisible(false, immediate: true);
            dock.Topmost = settings.DockTopmost;
        }
    }

    void AnimateResults()
    {
        if (results is null || !UseMotion) return;
        var shift = new TranslateTransform();
        results.RenderTransform = shift;
        var easing = Motion(0, 225);
        easing.From = 8;
        shift.BeginAnimation(TranslateTransform.YProperty, easing);
        results.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.25, 1, TimeSpan.FromMilliseconds(155)));
    }

    void ApplyLauncherMaterial()
    {
        if (backdrop is null || launcherSheen is null) return;
        bool liquid = DesktopLiquid && settings.MenuBackground == "satin";
        if (!liquid) desktopLiquidImage = null;
        if (DesktopWorkPaused) backdrop.Background = Chrome(ThemeTone.Window, "#182137");
        else if (liquid)
        {
            desktopLiquidImage ??= GameConsoleWindow.LiquidImage();
            backdrop.Background = Chrome(ThemeTone.Window, "#14050A");
            ApplyLiquidImage(backdrop, desktopLiquidImage);
        }
        else
        {
            var key = (settings.MenuBackground, settings.BackgroundPath, settings.ThemeBackground, OrbitPalette.FollowsWindows);
            if (launcherMaterial is null || key != launcherMaterialKey)
            {
                launcherMaterial = Material.Surface(settings.MenuBackground, settings.BackgroundPath, settings.ThemeBackground);
                launcherMaterialKey = key;
            }
            backdrop.Background = launcherMaterial;
        }
        backdrop.Opacity = DesktopWorkPaused ? 1 : settings.Opacity;
        launcherSheen.Visibility = DesktopWorkPaused ? Visibility.Collapsed : Visibility.Visible;
    }

    async void ApplyLiquidImage(Border target, Task<BitmapSource> job)
    {
        try
        {
            var image = await job;
            if (exiting || DesktopWorkPaused || target != backdrop || job != desktopLiquidImage || !DesktopLiquid) return;
            var brush = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            target.Background = brush;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            if (desktopLiquidImage == job) desktopLiquidImage = null;
        }
    }

    void BuildLauncher()
    {
        if (OrbitComponents.TransportOnly && !preview)
        {
            if (transportSettings is { } dialog) dialog.Content = TransportSettingsContent();
            return;
        }
        builtPage = page;
        resultGeneration++;
        CancelSearch();
        displayedSearch = null;
        SetButtonTheme(settings.ThemeButtons, settings.ButtonOpacity);
        search = null;
        results = null;
        firstResult = null;
        shell = Panel(Brushes.Transparent, 29);
        chrome.Children.Clear();
        chrome.Children.Add(shell);
        var layers = new Grid();
        shell.Child = layers;
        backdrop = Panel(Brushes.Transparent, 29, stroke: DesktopLiquid ? Material.RubyEdge() : Material.Edge());
        launcherSheen = Material.Sheen();
        ApplyLauncherMaterial();
        layers.Children.Add(backdrop);
        layers.Children.Add(launcherSheen);
        var body = new DockPanel { Margin = new Thickness(25, 23, 25, 18) };
        layers.Children.Add(body);

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(top, Dock.Top);
        body.Children.Add(top);
        bool inSettings = page == "Настройки";
        bool inHidden = page == HiddenPage;
        var settingsButton = Button(Glyph(inSettings || inHidden ? "\uE72B" : "\uE713", 17),
            () => Open(inHidden ? "Настройки" : inSettings ? FavoritesPage : "Настройки"), OrbitGlass.Surface());
        settingsButton.BorderBrush = OrbitGlass.Rim();
        settingsButton.Width = settingsButton.Height = 50;
        settingsButton.Margin = new Thickness(10, 0, 0, 0);
        settingsButton.ToolTip = inHidden ? "К настройкам" : inSettings ? "К избранному" : "Настройки";
        System.Windows.Automation.AutomationProperties.SetName(settingsButton, (string)settingsButton.ToolTip);
        DockPanel.SetDock(settingsButton, Dock.Right);
        top.Children.Add(settingsButton);

        var footer = new StackPanel { Margin = new Thickness(0, 7, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        var footerStatus = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        footer.Children.Add(footerStatus);
        footer.Children.Add(SystemActionsBar());
        var hotkey = Label((desktopPreview ? "Orbit 3.0   ·   " : "") + Ui("Esc  Закрыть   ·   ", "Esc  Close   ·   ") + HotkeyLabel(), 11.5, Muted);
        DockPanel.SetDock(hotkey, Dock.Right);
        footerStatus.Children.Add(hotkey);
        feedback = Label(notice.Length > 0 ? notice : Ui("Правый клик — действия", "Right-click for actions"), 11, Muted);
        feedback.TextTrimming = TextTrimming.CharacterEllipsis;
        var messages = new StackPanel();
        messages.Children.Add(feedback);
        AddDesktopResume(messages);
        footerStatus.Children.Add(messages);

        if (inSettings || inHidden)
        {
            top.Children.Add(Label(page, 28, bold: true));
            body.Children.Add(inHidden ? HiddenItemsPage() : SettingsPage());
            return;
        }

        var lenses = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var enterKey = Panel(Chrome(ThemeTone.Control, "#3B697DA4"), 7, new Thickness(7, 3, 7, 3));
        enterKey.Child = Label("↵", 13, Muted);
        enterKey.ToolTip = "Enter — открыть первый результат";
        var clear = Button(Glyph("\uE711", 12, Muted), () =>
        {
            if (search is null) return;
            search.Clear();
            search.Focus();
        }, padding: new Thickness(7, 5, 7, 5));
        clear.Margin = new Thickness(0, 0, 5, 0);
        clear.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(clear, "Очистить поиск");
        lenses.Children.Add(clear);
        lenses.Children.Add(enterKey);
        var magnify = Glyph("\uE721", 17, Accent);
        magnify.Margin = new Thickness(0, 0, 11, 0);
        var searchPanel = Input(out var searchBox, page == "Steam" ? "Найти игру Steam" :
            Ui("Поиск приложений, игр и ссылок", "Search apps, games and links"),
            Accent, query, magnify, lenses);
        search = searchBox;
        searchPanel.Height = 54;
        top.Children.Add(searchPanel);
        searchBox.TextChanged += (_, _) =>
        {
            query = searchBox.Text;
            resultGeneration++;
            CancelSearch();
            displayedSearch = null;
            firstResult = null;
            clear.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            searchTimer.Stop();
            searchTimer.Start();
        };
        searchBox.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await LaunchSearchResult();
        };

        var navigation = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(navigation, Dock.Top);
        body.Children.Add(navigation);
        var activeSection = ActiveSection;
        if (page == FavoritesPage || activeSection is not null)
        {
            var add = SectionActions(activeSection);
            DockPanel.SetDock(add, Dock.Right);
            navigation.Children.Add(add);
        }
        else
        {
            var addSection = Button(Label("＋ Раздел", 13, Accent, true), NewSection, Chrome(ThemeTone.Control, "#39495880"));
            DockPanel.SetDock(addSection, Dock.Right);
            navigation.Children.Add(addSection);
        }
        var tabs = new WrapPanel();
        var tabScroller = new ScrollViewer
        {
            Content = tabs, MaxHeight = 82, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false
        };
        tabScroller.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        var rail = Panel(Chrome(ThemeTone.Inset, "#64172436"), 19, new Thickness(4), OrbitGlass.Rim());
        rail.HorizontalAlignment = HorizontalAlignment.Left;
        rail.Margin = new Thickness(0, 0, 9, 0);
        rail.Child = tabScroller;
        navigation.Children.Add(rail);
        foreach (var (id, title, section) in MenuTabs())
        {
            bool current = page == id;
            var caption = Label(title, 13, current ? Text : Muted, true);
            caption.MaxWidth = 160;
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            var tabLabel = new DockPanel();
            var tabIcon = Glyph(id == FavoritesPage ? "\uE735" : id == LocalChatPage ? "\uE8BD" :
                section is null ? "\uE7FC" : "\uE8B7", 13, current ? Accent : Muted);
            tabIcon.Margin = new Thickness(0, 0, 7, 0);
            tabLabel.Children.Add(tabIcon);
            tabLabel.Children.Add(caption);
            var button = Button(tabLabel, () =>
            {
                if (id == LocalChatPage) { OpenCommunicationCenter(); return; }

                if (page == id && query.Length == 0) { search?.Focus(); return; }
                page = id;
                query = "";
                BuildLauncher();
                search?.Focus();
                AnimateResults();
            }, current ? OrbitGlass.Surface(true) : Brushes.Transparent, new Thickness(12, 7, 12, 7));
            button.BorderBrush = current ? OrbitGlass.Rim() : Brushes.Transparent;
            System.Windows.Automation.AutomationProperties.SetName(button, title);
            button.Margin = new Thickness(1);
            button.ToolTip = title;
            if (section is not null) button.ContextMenu = SectionMenu(section);
            if (id == FavoritesPage || section is not null) EnableDrop(button, item =>
            {
                if (section is null) PlaceFavorite(item); else AddToSection(section, item);
                if (page != id || query.Length > 0) Open(id);
            }, acceptFiles: true);
            if (id == FavoritesPage || section is not null)
                EnableWidgetDrop(button, widget =>
                {
                    TransferWidget(section?.Widgets ?? settings.FavoriteWidgets, widget);
                    if (page != id) Open(id);
                });
            tabs.Children.Add(button);
        }

        results = new ScrollViewer
        {
            Background = Brushes.Transparent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        results.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        body.Children.Add(results);
        if (page == FavoritesPage || activeSection is not null) EnableDrop(results, item =>
        {
            if (activeSection is null) PlaceFavorite(item); else AddToSection(activeSection, item);
        }, acceptFiles: true);
        if (page == FavoritesPage || activeSection is not null)
            EnableWidgetDrop(results, widget => TransferWidget(activeSection?.Widgets ?? settings.FavoriteWidgets, widget));

        RenderResults();
    }

    void RenderResults(double? scrollOffset = null)
    {
        if (MenuTheme.IsMenuOpen && !preview) { refreshAfterMenu = true; return; }
        refreshAfterMenu = false;
        catalogDirty = false;
        if (results is not { } target) return;
        CancelSearch();
        int generation = ++resultGeneration;
        firstResult = null;
        displayedSearch = null;
        string term = query.Trim();

        if (term.Length > 0 && (page != "Steam" || settings.Steam))
        {
            QueueSearch(target, term, generation);
            return;
        }

        var list = new StackPanel();
        target.Content = list;
        if (page == "Steam")
        {
            if (!settings.Steam)
            {
                list.Children.Add(Empty("Библиотека Steam выключена", "Включите сканирование для быстрого запуска игр.",
                    Button(Label("Открыть настройки", 13, Dark, true), () => Open("Настройки"), Accent)));
            }
            else
            {
                var installed = games.Where(item => !Hidden(item)).ToArray();
                var recent = installed.Where(item => item.LastPlayed > 0).Take(6).ToArray();
                AddSection(list, "Недавно в Steam", recent, true);
                AddSection(list, "Установленные игры", installed, true);
                if (firstResult is null) list.Children.Add(Empty(steamLoading ? "Сканирование Steam…" : "Игры не найдены",
                    "Orbit показывает установленные игры из локальных библиотек Steam."));
            }
        }
        else
        {
            var section = ActiveSection;
            var widgets = section?.Widgets ?? settings.FavoriteWidgets;
            AddWorkspace(list, section);
            if (firstResult is null && !widgets.Any(OrbitComponents.Includes)) list.Children.Add(Empty("Здесь пока пусто",
                "Перетащите приложение, файл или ссылку либо добавьте карточку и виджет через кнопку «Добавить»."));
        }

        if (scrollOffset is double offset) target.ScrollToVerticalOffset(offset);
        else target.ScrollToTop();
    }

    void AddSection(StackPanel target, string title, IReadOnlyList<Item> items, bool game = false, int? total = null, bool featured = false)
    {
        if (items.Count == 0) return;
        firstResult ??= items[0];
        if (title.Length > 0)
        {
            var heading = new DockPanel { Margin = new Thickness(3, 0, 12, 8) };
            var count = Label((total ?? items.Count).ToString(), 11, Muted);
            DockPanel.SetDock(count, Dock.Right);
            heading.Children.Add(count);
            heading.Children.Add(Label(title, 16, bold: true));
            target.Children.Add(heading);
        }
        int columns = featured ? Math.Min(Math.Max(2, items.Count), Math.Clamp(appColumns / 2, 2, 5))
            : game ? settings.GameCardShape == CardShape.Wide
                ? Math.Clamp((int)((launcher.Width - 48) / 280), 1, 7)
                : Math.Max(2, appColumns / 2) : appColumns;
        var cards = new System.Windows.Controls.Primitives.UniformGrid
        {
            Columns = columns, Margin = new Thickness(0, 0, 2, featured ? 19 : 10)
        };
        target.Children.Add(cards);
        int next = 0;
        int generation = resultGeneration;
        int batch = preview ? items.Count : Math.Max(columns, 6);
        void AddCards()
        {
            if (exiting || generation != resultGeneration) return;
            int end = Math.Min(next + batch, items.Count);
            long started = Stopwatch.GetTimestamp();
            do { cards.Children.Add(CreateCard(items[next++], featured, game)); }
            while (next < end && (preview || Stopwatch.GetElapsedTime(started).TotalMilliseconds < 4));
            if (next < items.Count)
                launcher.Dispatcher.BeginInvoke(AddCards, DispatcherPriority.Background);
        }
        AddCards();
    }

    Button CreateCard(Item item, bool featured, bool game)
    {
        var name = Label(item.Name, 11.5, Text, featured);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        FrameworkElement art;
        bool favoriteGame = featured && IsGame(item);
        CardShape shape = game || featured ? ShapeFor(item) : CardShape.Regular;
        bool cover = (game || favoriteGame && settings.GameStyle != FavoriteGameStyle.Icon) && item.IconPath is not null;
        bool fullCover = cover && favoriteGame && settings.GameStyle == FavoriteGameStyle.FullCover;
        if (cover && !fullCover)
        {
            var thumbnail = Panel(Chrome(ThemeTone.Inset, "#252B45"), 10, stroke: Chrome(ThemeTone.Edge, "#40C5CBE5"));
            thumbnail.Width = shape switch
            {
                CardShape.Square => 78,
                CardShape.Wide => launcher.Width < 680 ? 154 : 222,
                _ => launcher.Width < 680 ? 108 : 142
            };
            thumbnail.Child = AppIcon(item with { IconPath = null }, 37);
            IconLoader.Bind(thumbnail, item, source =>
            {
                thumbnail.Child = null;
                thumbnail.Background = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
            }, size: 192);
            art = thumbnail;
        }
        else if (favoriteGame)
        {
            var square = Panel(Chrome(ThemeTone.Inset, "#34415B79"), 11, new Thickness(3), Chrome(ThemeTone.Edge, "#489AAECD"));
            square.Width = square.Height = 45;
            square.Child = AppIcon(item, 37, square: true);
            art = square;
        }
        else art = AppIcon(item, game ? 51 : featured ? 45 : 39);
        art.Height = cover && shape == CardShape.Wide ? 61 : game ? 53 : featured ? 45 : 39;
        art.HorizontalAlignment = HorizontalAlignment.Center;
        var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        name.TextAlignment = TextAlignment.Center;
        name.TextWrapping = TextWrapping.Wrap;
        name.LineHeight = 14;
        name.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        name.MaxHeight = 28;
        name.Margin = new Thickness(0, 7, 0, 0);
        content.Children.Add(art);
        content.Children.Add(name);

        var fill = featured ? Chrome(ThemeTone.Surface, "#3596A5D1") : game ? Chrome(ThemeTone.Surface, "#285B669C") : Brushes.Transparent;
        var button = Button(content, null, fill, new Thickness(featured ? 10 : 4, 5, featured ? 9 : 4, 5));
        button.Click += (_, _) => { LaunchFeedback(button); Launch(item); };
        button.Height = featured ? 104 : game ? 101 : 86;
        button.BorderBrush = featured ? Chrome(ThemeTone.Edge, "#438D9BC4") : Brushes.Transparent;
        if (shape == CardShape.Square)
        {
            button.Width = button.Height;
            button.HorizontalAlignment = HorizontalAlignment.Center;
            button.VerticalAlignment = VerticalAlignment.Center;
        }
        if (fullCover)
        {
            if (shape != CardShape.Wide) button.MaxWidth = 290;
            System.Windows.Automation.AutomationProperties.SetName(button, item.Name);
            IconLoader.Bind(button, item, source =>
            {
                button.Content = null;
                button.Background = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
                button.BorderBrush = Brushes.Transparent;
            }, size: 368);
        }
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Margin = new Thickness(0, 0, featured ? 8 : 5, 5);
        button.ToolTip = IsWeb(item) ? item.Target : item.Name;
        button.ContextMenuOpening += (_, e) =>
        {
            if (button.ContextMenu is not null) return;
            e.Handled = true;
            var menu = ItemMenu(item);
            menu.PlacementTarget = button;
            menu.Placement = e.CursorLeft < 0 ? System.Windows.Controls.Primitives.PlacementMode.Center
                : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            button.ContextMenu = menu;
            menu.IsOpen = true;
        };
        EnableDrag(button, item);
        if (!fullCover) InteractiveIcon(art, button, featured ? 1.09 : 1.15, featured ? 2 : 3);
        return button;
    }


    static Border Empty(string title, string description, Button? button = null)
    {
        var card = Panel(Chrome(ThemeTone.Surface, "#252B46"), 15, new Thickness(16), Line);
        var text = new StackPanel();
        text.Children.Add(Label(title, 16, bold: true));
        var details = Label(description, 12, Muted);
        details.TextWrapping = TextWrapping.Wrap;
        details.Margin = new Thickness(0, 5, 0, 0);
        text.Children.Add(details);
        if (button is not null)
        {
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 10, 0, 0);
            text.Children.Add(button);
        }
        card.Child = text;
        return card;
    }

    Panel SettingsGroupPage()
    {
        if (settingsGroup == SettingsGroup.Updates) return desktopPreview ? DesktopPreviewInfo() : UpdatePage();
        var panel = new StackPanel();
        void Section(string title, string detail, FrameworkElement control)
        {
            var block = Panel(OrbitGlass.Surface(), 16, new Thickness(15, 12, 15, 12), OrbitGlass.Rim());
            block.Margin = new Thickness(0, 0, 5, 6);
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var heading = Label(title, 14, Text, true);
            heading.TextWrapping = TextWrapping.Wrap;
            labels.Children.Add(heading);
            var description = Label(detail, 11.5, Muted);
            description.TextWrapping = TextWrapping.Wrap;
            description.Margin = new Thickness(0, 4, 0, 0);
            labels.Children.Add(description);
            row.Children.Add(labels);
            control.VerticalAlignment = VerticalAlignment.Center;
            control.HorizontalAlignment = HorizontalAlignment.Right;
            row.Children.Add(control);
            void Adapt()
            {
                bool stacked = block.ActualWidth < 535;
                Grid.SetColumn(control, stacked ? 0 : 1);
                Grid.SetRow(control, stacked ? 1 : 0);
                control.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                control.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(16, 0, 0, 0);
            }
            block.SizeChanged += (_, e) => { if (e.WidthChanged) Adapt(); };
            Adapt();
            block.Child = row;
            panel.Children.Add(block);
        }

        Button Switch(bool on, Action flip)
        {
            var button = Button(Label(on ? "Включено" : "Выключено", 11.5, on ? Dark : Text, true),
                () => { flip(); Save(); BuildLauncher(); }, on ? Accent : Chrome(ThemeTone.Control, "#393F5D"),
                new Thickness(12, 6, 12, 6));
            button.MinWidth = 91;
            return button;
        }

        switch (settingsGroup)
        {
            case SettingsGroup.Window:
            {
                Section("Ширина окна", "Доля рабочей ширины экрана.", MenuSizeSlider(horizontal: true));
                Section("Высота окна", "Доля пространства над доком.", MenuSizeSlider(horizontal: false));
                Section("Размер окна автоматически", "Подобрать ширину и высоту по экрану.",
                    Button(Label("Сбросить размер", 12), () =>
                    {
                        settings.MenuWidthPercent = settings.MenuHeightPercent = null;
                        Save();
                        if (preview) UpdateMenuSize(SystemParameters.WorkArea, SystemParameters.WorkArea.Height - 90);
                        else LayoutWindows();
                        BuildLauncher();
                    }, Chrome(ThemeTone.Control, "#393F5D")));
                var key = Button(Label(HotkeyLabel(), 12, Accent, true), () => { }, Chrome(ThemeTone.Control, "#393F5D"));
                key.Click += (_, _) => { key.Content = Label("Нажмите сочетание", 12, Accent); key.Focus(); };
                key.PreviewKeyDown += (_, e) =>
                {
                    var candidate = e.Key == Key.System ? e.SystemKey : e.Key;
                    var mods = Keyboard.Modifiers;
                    if (candidate == Key.Escape || mods == ModifierKeys.None || candidate is Key.LeftCtrl or Key.RightCtrl or
                        Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
                    e.Handled = true;
                    uint flags = (uint)mods;
                    if (dockSource is null) return;
                    if (hotkeyRegistered) Native.UnregisterHotKey(dockSource.Handle, 1);
                    if (!Register(flags, candidate.ToString()))
                    {
                        hotkeyRegistered = Register(settings.Modifiers, settings.Hotkey);
                        Report("Это сочетание недоступно. Попробуйте другое.");
                        key.Content = Label(HotkeyLabel(), 12, Accent, true);
                        return;
                    }
                    hotkeyRegistered = true;
                    settings.Modifiers = flags;
                    settings.Hotkey = candidate.ToString();
                    if (desktopPreview) tray.Text = "Orbit 3.0 · " + HotkeyLabel();
                    Report("Горячая клавиша сохранена.");
                    Save();
                    BuildDock();
                    BuildLauncher();
                };
                if (!desktopPreview) Section(WinOnlyTitle,
                    "Экспериментально. Меню открывается только одиночным нажатием Win. Настройки остаются доступны из трея и по ПКМ на доке.",
                    WinOnlyControl());
                if (!desktopPreview && !WinOnlyActive) Section("Открывать по Win", "Одиночное нажатие открывает Orbit. Сочетания Windows сохраняются.",
                    Switch(settings.UseWindowsKey, () => { settings.UseWindowsKey = !settings.UseWindowsKey; ConfigureLauncherKey(); BuildDock(); }));
                if (ShowLauncherShortcut)
                    Section("Горячая клавиша", "Выберите сочетание для вызова Orbit.", key);
                if (desktopPreview)
                    Section("Начинать с игр", "При открытии Orbit 3.0 сразу показывать игровую библиотеку. Выход из неё возвращает на рабочий стол.",
                        Switch(settings.PreviewStartInGames, () => settings.PreviewStartInGames = !settings.PreviewStartInGames));
                break;
            }
            case SettingsGroup.Dock:
            {
                if (desktopPreview && otherDock)
                    Section("Док Orbit 3.0", "Сейчас работает док установленной версии. После её закрытия док 3.0 появится автоматически.", Label("Ожидание", 12, Muted));
                if (!desktopPreview) Section("Компактная панель Windows", "Экспериментально. Для основной панели внизу экрана; системный трей остаётся на месте.",
                    Switch(settings.CompactTaskbar, () =>
                    {
                        settings.CompactTaskbar = !settings.CompactTaskbar;
                        LayoutWindows();
                        Report(settings.CompactTaskbar && !compact ? "Компактный режим недоступен для текущей панели Windows." : "");
                    }));
                var dockSizes = new StackPanel { Orientation = Orientation.Horizontal };
                double displayWidth = SystemParameters.WorkArea.Width;
                var dockSlider = new Slider
                {
                    Minimum = MinimumDockPercent, Maximum = MaximumDockPercent, TickFrequency = 1,
                    IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, SmallChange = 1, LargeChange = 10,
                    Value = Math.Round(100 * PreferredDockScale(displayWidth) / DefaultDockScale),
                    Width = 142, VerticalAlignment = VerticalAlignment.Center
                };
                System.Windows.Automation.AutomationProperties.SetName(dockSlider, "Размер дока");
                var dockPercent = Label($"{dockSlider.Value:0}%", 12, Accent, true);
                dockPercent.Width = 44;
                dockPercent.TextAlignment = TextAlignment.Right;
                var scalePreview = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(42) };
                void ApplyDockScale()
                {
                    scalePreview.Stop();
                    if (preview) UpdateDockScale(SystemParameters.WorkArea.Width);
                    else LayoutWindows();
                }
                scalePreview.Tick += (_, _) => ApplyDockScale();
                dockSlider.Unloaded += (_, _) => { if (scalePreview.IsEnabled) ApplyDockScale(); };
                dockSlider.ValueChanged += (_, e) =>
                {
                    settings.DockScalePercent = (int)Math.Round(e.NewValue);
                    dockPercent.Text = $"{settings.DockScalePercent}%";
                    if (!scalePreview.IsEnabled) scalePreview.Start();
                    dockSizeSave.Stop();
                    dockSizeSave.Start();
                };
                dockSizes.Children.Add(dockSlider);
                dockSizes.Children.Add(dockPercent);
                Section("Размер дока", "Масштаб панели и значков.", dockSizes);
                Section("Запущенные приложения", "Показывать открытые окна, включая незакреплённые приложения.",
                    Switch(settings.ShowRunningApps, () => { settings.ShowRunningApps = !settings.ShowRunningApps; BuildDock(); }));
                Section("Миниатюры окон", "При наведении на значок можно выбрать или закрыть конкретное окно.",
                    Switch(settings.DockWindowPreviews, () => { settings.DockWindowPreviews = !settings.DockWindowPreviews; BuildDock(); }));
                Section("Эффекты дока", "Иконки приподнимаются рядом с курсором.",
                    Switch(settings.DockEffects, () => { settings.DockEffects = !settings.DockEffects; BuildDock(); }));
                Section("Сворачивание в док", "Переход окна к иконке приложения при сворачивании.", DockMinimizeOptions());
                Section("Скрывать док", "Док появляется, когда курсор приближается к нижней части экрана по центру.",
                    Switch(settings.AutoHideDock, () =>
                    {
                        settings.AutoHideDock = !settings.AutoHideDock;
                        UpdateProximityTimer();
                        UpdateProximity();
                    }));
                Section("Скрывать системный трей", "В компактном режиме трей выезжает в правом углу.",
                    Switch(settings.AutoHideTray, () => { settings.AutoHideTray = !settings.AutoHideTray; LayoutWindows(); }));
                Section("Док поверх окон", "Скрывается при полноэкранной игре или видео.",
                    Switch(settings.DockTopmost, () => { settings.DockTopmost = !settings.DockTopmost; dock.Topmost = settings.DockTopmost; }));
                break;
            }
            case SettingsGroup.Island:
            {
                Section(IslandName, "Музыка, таймер, быстрый запуск и заметка.",
                    Switch(settings.IslandEnabled, ToggleIsland));
                Section("Поведение", "Расположение, размер, раскрытие и источник музыки.", IslandOptions());
                break;
            }
            case SettingsGroup.Appearance:
            {
                if (OrbitComponents.Desktop) panel.Children.Add(AppearanceNavigation());
                if (!OrbitComponents.Desktop || appearancePage == AppearancePage.Theme)
                {
                    AddThemeSettings(panel, Section);
                    break;
                }
                if (appearancePage == AppearancePage.Colors)
                {
                AddColorSettings(Section);
                var slider = new Slider { Minimum = .6, Maximum = 1, Value = settings.Opacity, Width = 125 };
                slider.ValueChanged += (_, _) =>
                {
                    settings.Opacity = slider.Value;
                    if (backdrop is not null) backdrop.Opacity = slider.Value;
                    dockSizeSave.Stop();
                    dockSizeSave.Start();
                };
                Section("Прозрачность окна", "Видимость рабочего стола сквозь меню.", slider);
                var backgrounds = new StackPanel { Orientation = Orientation.Horizontal };
                backgrounds.Children.Add(Button(Label("Стекло", 12), () => SetBackdrop("glass"), Chrome(ThemeTone.Control, "#393F5D")));
                backgrounds.Children.Add(Button(Label("Атлас", 12), () => SetBackdrop("satin"), Chrome(ThemeTone.Control, "#393F5D")));
                backgrounds.Children.Add(Button(Label("Фото…", 12, Accent), PickBackdrop, Chrome(ThemeTone.Control, "#393F5D")));
                Section("Фон меню", "Мягкий градиент, атлас или своё изображение.", backgrounds);
                break;
                }
                var gameStyles = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (var (value, label) in new[]
                {
                    (FavoriteGameStyle.Icon, "Значок"), (FavoriteGameStyle.Cover, "Обложка"), (FavoriteGameStyle.FullCover, "На всю карточку")
                })
                {
                    var choice = Button(Label(label, 12, value == settings.GameStyle ? Accent : Text),
                        () => { settings.GameStyle = value; Save(); BuildLauncher(); }, Chrome(ThemeTone.Control, "#393F5D"), new Thickness(7, 5, 7, 5));
                    choice.Margin = new Thickness(3, 0, 0, 0);
                    gameStyles.Children.Add(choice);
                }
                Section("Карточки игр", "Значок или обложка в избранном и своих разделах.", gameStyles);
                Section("Форма карточек игр", "В избранном, своих разделах и Steam.",
                    CardShapeChoices(settings.GameCardShape, value => settings.GameCardShape = value));
                Section("Форма карточек приложений", "В избранном и своих разделах.",
                    CardShapeChoices(settings.AppCardShape, value => settings.AppCardShape = value));
                break;
            }
            case SettingsGroup.Apps:
            {
                Section("Библиотека Steam", "Установленные игры и недавние запуски из локальных файлов Steam.",
                    Switch(settings.Steam, () => { settings.Steam = !settings.Steam; _ = LoadSteam(); }));
                Section("Приложения и игры", "Пересканировать меню приложений и библиотеки Steam.",
                    Button(Label("Обновить", 12), async () => { await LoadApps(); await LoadSteam(); Report("Каталог обновлён."); }, Chrome(ThemeTone.Control, "#393F5D")));
                Section("ImLauncher", "Добавьте виджет, чтобы запускать сборки Minecraft и серверы.",
                    Button(Label("Релизы ImLauncher ↗", 12), OpenImLauncherReleases, Chrome(ThemeTone.Control, "#393F5D")));
                Section("Скрытые приложения", "Вернуть приложения и игры в меню и поиск.",
                    Button(Label($"Управлять · {settings.HiddenItems.Count}", 12), () => Open(HiddenPage), Chrome(ThemeTone.Control, "#393F5D")));
                break;
            }
            case SettingsGroup.Desktop:
            {
                Section("Часы на рабочем столе", "Перетащите за верхнюю полоску, чтобы поменять положение.",
                    Switch(settings.Clock, () => { settings.Clock = !settings.Clock; if (!preview) desktop.Refresh(); }));
                Section("Настольные часы", "Оформление, размер, положение и раскрытие даты.", ClockOptions());
                Section("Библиотека виджетов", "Выберите плеер, часы, фото или свой HTML-виджет.",
                    Button(Label("Добавить виджет", 12), () => OpenWidgetLibrary(null), Chrome(ThemeTone.Control, "#393F5D")));
                Section("Обои Windows", "Выберите JPG, PNG или BMP.",
                    Button(Label("Выбрать", 12), Wallpaper, Chrome(ThemeTone.Control, "#393F5D")));
                Section("Закрепить на рабочем столе", "Файл, фото, программа, папка или ссылка.",
                    Button(Label("Добавить", 12), () => PickTarget(AddDesktop), Chrome(ThemeTone.Control, "#393F5D")));
                break;
            }
            case SettingsGroup.Mobile:
            {
                panel.Children.Add(MobileOptions());
                break;
            }
            case SettingsGroup.System:
            {
                if (!desktopPreview) panel.Children.Add(DiagnosticsCard());
                if (!desktopPreview) Section("Запуск вместе с Windows", "Orbit открывается при входе в вашу учётную запись.",
                        StartupControl());
                if (OrbitComponents.Desktop)
                    Section("Постоянный мониторинг", "Собирать историю графиков при скрытом меню, в том числе в играх. В выключенном режиме доступны числа и шкалы.",
                        Switch(settings.ContinuousMonitoring, ChangeMonitoringMode));
                if (OrbitComponents.Transport)
                {
                    Section("Горячая клавиша чатов", "Нажмите кнопку и введите сочетание. Delete отключает, Esc отменяет.",
                        ChatHotkeyEditor());
                    Section("Входящие звонки", "Показывать сообщение с кнопками ответа при закрытом меню.",
                        Switch(settings.CallNotifications, () =>
                        {
                            settings.CallNotifications = !settings.CallNotifications;
                            RefreshIncomingCallNotice();
                        }));
                    Section("Звонки поверх полноэкранных окон", "Также показывать сообщение поверх полноэкранных приложений.",
                        Switch(settings.CallNotificationsInFullscreen, () =>
                        {
                            settings.CallNotificationsInFullscreen = !settings.CallNotificationsInFullscreen;
                            RefreshIncomingCallNotice();
                        }));
                }

                if (desktopPreview)
                {
                    Section("Orbit 3.0", "Закрыть только эту тестовую версию и отключить её пульт.", Button(Label("Завершить", 12), Exit, Chrome(ThemeTone.Control, "#393F5D")));
                    break;
                }
                var remover = Path.Combine(AppContext.BaseDirectory, "OrbitUninstall.exe");
                var uninstall = Button(Label("Удалить", 12, Chrome(ThemeTone.Danger, "#FFC1C7"), true), () =>
                {
                    if (!InstalledBySetup)
                    {
                        MessageBox.Show("Установка Orbit изменилась. Откройте список установленных приложений Windows.",
                            "Удаление Orbit", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    try { Process.Start(new ProcessStartInfo(remover) { UseShellExecute = false }); }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    { MessageBox.Show("Не удалось запустить удаление. " + ex.Message, "Orbit", MessageBoxButton.OK, MessageBoxImage.Error); }
                }, Brush("#4C3A4B"));
                uninstall.IsEnabled = InstalledBySetup;
                System.Windows.Automation.AutomationProperties.SetName(uninstall, "Удалить Orbit");
                Section("Удалить Orbit", uninstall.IsEnabled
                    ? "Открывает деинсталлятор Windows-версии Orbit."
                    : "Доступно в версии, установленной через Orbit Setup.", uninstall);
                break;
            }
        }
        return panel;
    }

    bool modal;

    void SetBackdrop(string mode, string? path = null)
    {
        settings.MenuBackground = mode;
        settings.BackgroundPath = path;
        launcherMaterial = null;
        Save();
        BuildLauncher();
    }

    void PickBackdrop()
    {
        modal = true;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Изображения|*.jpg;*.jpeg;*.png;*.bmp" };
            if (dialog.ShowDialog(launcher) != true) return;
            _ = Material.LoadImage(dialog.FileName);
            SetBackdrop("custom", dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
        {
            Report("Не удалось открыть выбранное изображение.");
        }
        finally { modal = false; launcher.Activate(); }
    }

    void Wallpaper()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Изображения|*.jpg;*.jpeg;*.png;*.bmp" };
        modal = true;
        try
        {
            if (dialog.ShowDialog(launcher) != true) return;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(dialog.FileName);
            bmp.EndInit();
            Directory.CreateDirectory(Catalog.Data);
            var path = Path.Combine(Catalog.Data, "wallpaper.bmp");
            var encoder = new BmpBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var stream = File.Create(path)) encoder.Save(stream);
            Report(Native.SystemParametersInfo(0x14, 0, path, 3) ? "Обои обновлены." : "Windows не приняла выбранные обои.");
        }
        catch (Exception ex) { Report(ex.Message); }
        finally { modal = false; launcher.Activate(); }
    }

    void PickTarget(Action<Item> add)
    {
        var (input, body) = CreateEditor("Закрепить в Orbit");
        var fieldSurface = Input(out var field, "Путь к файлу, папке или веб-ссылка", Accent);
        field.MaxLength = 4096;
        body.Children.Add(fieldSurface);
        var validation = Label("", 12, Chrome(ThemeTone.Danger, "#FFC1C7"));
        validation.Margin = new Thickness(0, 7, 0, 0);
        validation.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(validation);
        field.TextChanged += (_, _) => validation.Text = "";
        EnableDrop(fieldSurface, item => field.Text = item.Target, acceptFiles: true);

        var actions = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        body.Children.Add(actions);
        Item? selected = null;
        void Confirm()
        {
            string target = field.Text.Trim().Trim('"');
            if (File.Exists(target) || Directory.Exists(target)) selected = Catalog.FromPath(Path.GetFullPath(target));
            else selected = DroppedLinks.Parse(target);
            if (selected is not null) input.DialogResult = true;
            else validation.Text = "Укажите существующий путь или ссылку, начинающуюся с https:// или http://.";
        }
        var keep = Button(Label("Закрепить", 13, Dark, true), Confirm, Accent);
        keep.IsDefault = true;
        DockPanel.SetDock(keep, Dock.Right);
        actions.Children.Add(keep);
        var browse = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(browse);
        browse.Children.Add(Button(Label("Файл…", 13), () =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog();
            if (dialog.ShowDialog(input) == true) field.Text = dialog.FileName;
        }));
        browse.Children.Add(Button(Label("Папка…", 13), () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog();
            if (dialog.ShowDialog(input) == true) field.Text = dialog.FolderName;
        }));
        if (ShowEditor(input, field) && selected is not null) add(selected);
    }

    ScrollViewer HiddenItemsPage()
    {
        var list = new StackPanel();
        if (settings.HiddenItems.Count == 0)
            list.Children.Add(Empty("Список пуст", "Ненужное приложение можно скрыть через правый клик по карточке."));
        foreach (var item in settings.HiddenItems.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 8, 7) };
            var restore = Button(Label("Вернуть", 12, Accent, true), () =>
            {
                settings.HiddenItems.RemoveAll(x => SameTarget(x, item));
                Save();
                BuildDock();
                BuildLauncher();
            }, Chrome(ThemeTone.Control, "#303953"));
            System.Windows.Automation.AutomationProperties.SetName(restore, "Вернуть " + item.Name);
            DockPanel.SetDock(restore, Dock.Right);
            row.Children.Add(restore);
            var icon = AppIcon(item, 27);
            icon.Margin = new Thickness(0, 0, 10, 0);
            row.Children.Add(icon);
            var name = Label(item.Name, 14);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(name);
            var card = Panel(Chrome(ThemeTone.Surface, "#36546087"), 13, new Thickness(10));
            card.Child = row;
            list.Children.Add(card);
        }
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        return scroll;
    }

    void EnableDrag(Button button, Item item)
    {
        Point? start = null;
        button.PreviewMouseLeftButtonDown += (_, e) => start = e.GetPosition(button);
        button.PreviewMouseLeftButtonUp += (_, _) => start = null;
        button.LostMouseCapture += (_, _) => start = null;
        button.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || start is not { } origin) return;
            Vector offset = e.GetPosition(button) - origin;
            if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            e.Handled = true;
            button.ReleaseMouseCapture();
            dragging = item;
            bool animated = OrbitPalette.MotionEnabled;
            double opacity = button.Opacity;
            if (animated) button.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(.54, TimeSpan.FromMilliseconds(105)));
            try
            {
                DragDrop.DoDragDrop(button, new DataObject("Orbit.FavoriteDrag", item.Target), DragDropEffects.Copy);
            }
            finally
            {
                dragging = null;
                if (animated) button.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(155)));
            }
        };
    }

    void EnableDrop(FrameworkElement target, Action<Item> add, bool acceptFiles = false)
    {
        target.AllowDrop = true;
        var feedback = DropFeedback.Track(target);
        target.DragLeave += (_, _) => feedback(false);
        target.DragOver += (_, e) =>
        {
            if (dragging is null && (!acceptFiles ||
                !(e.Data.GetDataPresent(DataFormats.FileDrop) || DroppedLinks.HasSupportedFormat(e.Data)))) return;
            e.Effects = (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy
                : (e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link : DragDropEffects.None;
            feedback(e.Effects != DragDropEffects.None);
            e.Handled = true;
        };
        target.Drop += (_, e) =>
        {
            feedback(false);
            if (dragging is { } item)
            {
                e.Handled = true;
                add(item);
            }
            else if (acceptFiles)
            {
                if (DroppedLinks.Read(e.Data) is { } link)
                {
                    e.Handled = true;
                    add(link);
                    if (launcher.IsVisible) launcher.Activate();
                }
                else if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
                {
                    e.Handled = true;
                    foreach (string file in files.Where(path => File.Exists(path) || Directory.Exists(path)))
                        add(Catalog.FromPath(file));
                    if (launcher.IsVisible) launcher.Activate();
                }
            }
        };
    }

    void PlaceFavorite(Item item, Item? before = null)
    {
        if (Hidden(item) || before is not null && SameTarget(item, before)) return;
        int previous = favorites.FindIndex(x => SameTarget(x, item));
        int destination = before is null ? -1 : favorites.FindIndex(x => SameTarget(x, before));
        if (previous >= 0)
        {
            if (destination < 0) return;
            (favorites[previous], favorites[destination]) = (favorites[destination], favorites[previous]);
        }
        else favorites.Add(item);
        Save();
        RenderResults();
        if (previous < 0) Report("Добавлено в избранное.");
    }

    ContextMenu ItemMenu(Item item)
    {
        var menu = new ContextMenu();
        if (RunningApps.CanShowLocation(item))
            AddMenu(menu, "Показать в проводнике", async () =>
            {
                if (!await Task.Run(() => RunningApps.ShowLocation(item)))
                    Report("Не удалось найти файл или открыть его папку.");
            });
        if (favorites.Any(x => SameTarget(x, item)))
        {
            AddMenu(menu, "Убрать из избранного", () =>
            {
                favorites.RemoveAll(x => SameTarget(x, item));
                settings.FavoriteTilePositions.Remove(AppTile(item));
                Save();
                RenderResults();
            });
        }
        else AddMenu(menu, "Добавить в избранное", () => PlaceFavorite(item));
        if (settings.Sections.Count > 0)
        {
            var sections = new MenuItem { Header = "Добавить в раздел" };
            foreach (var section in settings.Sections)
            {
                if (section.Items.Any(x => SameTarget(x, item))) continue;
                var entry = new MenuItem { Header = section.Title };
                entry.Click += (_, _) => AddToSection(section, item);
                sections.Items.Add(entry);
            }
            if (sections.Items.Count > 0) menu.Items.Add(sections);
        }
        if (ActiveSection is { } current && current.Items.Any(x => SameTarget(x, item)))
            AddMenu(menu, "Убрать из раздела", () =>
            {
                current.Items.RemoveAll(x => SameTarget(x, item));
                current.TilePositions.Remove(AppTile(item));
                Save();
                RenderResults();
            });
        if (Pinned(item))
        {
            AddMenu(menu, "Убрать из дока", () =>
            {
                settings.Pins.RemoveAll(x => SameTarget(x, item));
                Save(); BuildDock(); RenderResults();
            });
            AddMenu(menu, "Переместить к началу дока", () =>
            {
                settings.Pins.RemoveAll(x => SameTarget(x, item));
                settings.Pins.Insert(0, item);
                Save(); BuildDock(); RenderResults();
            });
        }
        else AddMenu(menu, "Закрепить в доке", () => AddDock(item));
        AddMenu(menu, "Закрепить на рабочем столе", () => AddDesktop(item));
        AddMenu(menu, "Скрыть в Orbit", () =>
        {
            if (Hidden(item)) return;
            settings.HiddenItems.Add(item);
            Save();
            BuildDock();
            RenderResults();
            Report("Скрыто. Вернуть можно в настройках Orbit.");
        });
        return menu;
    }

    internal static void AddMenu(ContextMenu menu, string title, Action run)
    {
        var entry = new MenuItem { Header = title };
        entry.Click += (_, _) => run();
        menu.Items.Add(entry);
    }

    static bool SameTarget(Item a, Item b) => string.Equals(a.Target, b.Target, StringComparison.OrdinalIgnoreCase);
    static bool IsGame(Item item) => item.Target.StartsWith("steam:", StringComparison.OrdinalIgnoreCase);
    static bool IsWeb(Item item) => item.Target.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ||
        item.Target.StartsWith("http:", StringComparison.OrdinalIgnoreCase);
    bool Hidden(Item item) => settings.HiddenItems.Any(x => SameTarget(x, item));
    bool Pinned(Item item) => settings.Pins.Any(x => SameTarget(x, item));

    void AddDock(Item item)
    {
        if (Pinned(item)) return;
        if (settings.Pins.Count >= 10) { Report("В доке уже 10 элементов."); return; }
        settings.Pins.Add(item);
        Save();
        BuildDock();
        RenderResults();
    }

    void AddDesktop(Item item)
    {
        int n = settings.Desktop.Count;
        settings.Desktop.Add(new(item, 32 + n % 6 * 116, 161 + n / 6 * 92));
        Save();
        desktop.Refresh();
        Report("Закреплено на рабочем столе.");
    }

    void Launch(Item item) => _ = ActivateApp(item);

    void Save()
    {
        if (preview) return;
        try { Catalog.Save(settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Report("Настройки не сохранены. " + ex.Message); }
    }

    void Report(string message)
    {
        notice = message;
        if (feedback is not null) feedback.Text = message;
        PaintDesktopResume();
    }

    void Exit() => RequestExit();

    internal void RequestExit()
    {
        if (exiting) return;
        exiting = true;
        app.Shutdown();
    }

    public void Dispose()
    {
        exiting = true;
        OrbitPalette.Changed -= ThemeChanged;
        CloseDockPicker();
        gameConsole?.Close();
        gameRunWatch.Stop();
        monitor.Stop();
        proximity.Stop();
        updateTimer.Stop();
        StopWindowsAccent();
        StopMinimizeEffects();
        StopForegroundMonitor();
        MenuTheme.MenuClosed -= OnContextMenuClosed;
        CloseDockFlights();
        updateLifetime.Cancel();
        if (dockSource is { IsDisposed: false } source)
        {
            if (chatHotkey) Native.UnregisterHotKey(source.Handle, ChatHotkeyRegistration);
            if (hotkeyRegistered) Native.UnregisterHotKey(source.Handle, 1);
            if (desktopGameShortcut is not null) Native.UnregisterHotKey(source.Handle, DesktopGames);
        }

        transportWindow?.Close();
        StopChatPresence();
        WatchMobileNetwork(false);
        mobileHost?.Dispose();
        mobileHost = null;
        localCall?.Shutdown();
        if (localChat is { } chat)
        {
            chat.CallSignalReceived -= OnCallSignal;
            chat.NetworkSignal -= ReceiveLanSignal;
            chat.Changed -= QueueChatPresenceRender;
            chat.Changed -= QueueUnreadDockRefresh;
            chat.Dispose();
        }
        windowsKey?.Dispose();
        deactivateCheck.Stop();
        widgetTimer.Stop();
        musicTimer.Stop();
        islandTimer.Stop();
        foreach (var state in monitors.Values) _ = Task.Run(state.Dispose);
        monitors.Clear();
        if (dockSizeSave.IsEnabled)
        {
            dockSizeSave.Stop();
            Save();
        }
        steamTimer.Stop();
        searchTimer.Stop();
        CancelSearch();
        taskbar.Dispose();
        island?.Dispose();
        desktop.Dispose();
        tray.Dispose();
    }
}
