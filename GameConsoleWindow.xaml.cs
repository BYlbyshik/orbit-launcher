using System;
using System.Globalization;
using System.Linq;

using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Orbit;

enum GameConsoleKind { Steam, Apps, Packs }
enum GameConsoleTheme { Graphite, Aurora, Sunset, Crimson, Violet, Obsidian }
enum GameConsolePreset { Minimal, Balanced, Detailed }
sealed record GameConsoleEntry(string Key, string Name, string Detail, GameConsoleKind Kind, Item? App = null, ImLauncherTarget? Target = null)
{
    public string Mark => Name.Length == 0 ? "" : StringInfo.GetNextTextElement(Name).ToUpper(CultureInfo.CurrentCulture);
    internal string? MobileKey => Target is null ? App?.Target : MobileImLauncher.Key(Target);
    internal Item? PhoneTile => Target is null ? App : MobileImLauncher.Tile(Target);
}

sealed partial class GameConsoleWindow : Window
{
    const int ExitHotkey = 31;
    const int ChatHotkey = 32;
    const int ResumeHotkey = 33;
    internal static readonly (uint Modifiers, string Label)[] GameShortcuts =
        { (0x4003u, "Ctrl+Alt+F9"), (0x4007u, "Ctrl+Alt+Shift+F9") };
    internal string? DesktopShortcut { get; init; }
    internal Func<Func<bool>, Task<MusicOpenResult?>>? OpenPlayer { get; init; }
    readonly nint anchor;
    readonly Func<GameConsoleEntry, Func<bool>?, Task<MobileLaunchOutcome>> launch;
    readonly Action<string?> chat;
    readonly Action refresh;
    readonly Action save;
    readonly Preferences settings;
    readonly DispatcherTimer controller = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(100) };
    readonly DispatcherTimer searchDelay = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(125) };
    GameConsoleEntry[] entries = Array.Empty<GameConsoleEntry>();
    GameConsoleKind category;
    readonly string?[] categorySelections = new string?[3];
    GameConsoleTheme theme;
    HwndSource? source;
    bool hotkey, gameChatHotkey, closed, loading = true, loadedOnce, consoleActive, changingLibrary;
    GameConsoleEntry? launchRequest;
    bool launching => launchRequest is not null;
    string consoleChatShortcut = "Ctrl+T";

    long nextDirection;

    internal GameConsoleWindow(nint anchor, Preferences settings,
        Func<GameConsoleEntry, Func<bool>?, Task<MobileLaunchOutcome>> launch, Action<string?> chat, Action refresh, Action save,
        AuraMusicBridge? music = null, IAppAudioSession? audio = null)
    {
        this.anchor = anchor;
        this.launch = launch;
        this.chat = chat;
        this.refresh = refresh;
        this.save = save;
        this.settings = settings;
        telemetry = settings.GameConsoleTelemetry ??= new() { BackgroundCharts = settings.ContinuousMonitoring };
        theme = Enum.IsDefined(settings.GameConsoleTheme) ? settings.GameConsoleTheme : GameConsoleTheme.Graphite;
        followOrbit = settings.GameFollowTheme;
        appearance = SavedConsoleAppearance();
        LoadConsolePaints();
        musicBridge = music ?? new();
        auraAudio = audio ?? new AppAudioSession(AuraAppLauncher.FindExecutable);
        InitializeComponent();
        if (!OrbitComponents.Transport) ChatButton.Visibility = QuickChat.Visibility = Visibility.Collapsed;
        consolePress = new CallPress(ConsoleCallFrame);
        ConfigureAppearanceEditor();
        ApplyTheme();
        ConfigureQuick();
        FitLayout();
        ConfigurePlayer();
        ConfigureThread();
        ShowCategory(GameConsoleKind.Steam);
        boardClockTimer.Tick += (_, _) => RefreshBoardClock();
        sampler.Tick += (_, _) => Sample();
        controller.Tick += (_, _) => PollController();
        searchDelay.Tick += (_, _) =>
        {
            searchDelay.Stop();
            ShowCategory(category, (Library.SelectedItem as GameConsoleEntry)?.Key);
        };
        SourceInitialized += (_, _) => StartWindow();
        Activated += (_, _) => UpdateActivity();
        Deactivated += (_, _) => UpdateActivity();
        IsVisibleChanged += (_, _) => UpdateActivity();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal && source is not null)
                Native.PlaceFullscreenConsole(source.Handle, source.Handle);
            UpdateActivity();
        };
        SizeChanged += (_, _) => FitLayout();
        HeroCard.SizeChanged += (_, _) => FitHero();
        Library.SizeChanged += (_, _) => FitLibraryArtwork();
        PreviewKeyDown += (_, e) =>
        {
            QuickInputChanged(false);
            if (gameIsland is { } island && island.HandleKey(e.Key, e.IsRepeat))
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (!e.IsRepeat) ToggleWindows(this, e);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (!e.IsRepeat) ToggleAppearance(this, e);
                e.Handled = true;
                return;
            }
            if (WindowsOpen)
            {
                if (e.Key == Key.Escape) { if (!e.IsRepeat) CloseWindows(); e.Handled = true; }
                else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.T or Key.K or Key.P or Key.F)
                    CloseWindows(false);
                else { e.Handled = windowDeck!.HandleKey(e.Key); return; }
            }
            if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (!e.IsRepeat) ToggleQuick(this, e);
                e.Handled = true;
                return;
            }
            if (HandleQuickKeyboard(e)) { e.Handled = true; return; }
            if (OrbitComponents.Transport && e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                if (!e.IsRepeat) TogglePhone(this, e);
                return;
            }
            if (OrbitComponents.Transport && e.Key == Key.T && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                if (!e.IsRepeat) { LeaveQuickFor(QuickDestination.Chat); ClosePhone(); ToggleChatPanel(); }
                return;
            }
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                if (IsChatPanelActive)
                {
                    if (ReplyKeyboardOpen) ShowReplyKeyboard(false, focus: false);
                    LeaveThread(false);
                    ConsoleChatSearch.Focus();
                    ConsoleChatSearch.SelectAll();
                    return;
                }
                ClosePhone();
                CloseRunEditor(returnFocus: false);
                CloseQueue(returnFocus: false);
                CloseMeterEditor(focus: false);
                CloseChatPanel(returnFocus: false);
                CloseAppearance(commit: false, returnFocus: false);
                LibrarySearch.Focus();
                LibrarySearch.SelectAll();
                return;
            }
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            BackOrExit();
        };
        Closing += (_, _) => StopWindow();
        OrbitPalette.Changed += OnOrbitPaletteChanged;
    }

    readonly GameMotion transitions = new();

    internal void Present()
    {
        gameIsland?.Close();
        bool entering = !IsVisible || WindowState == WindowState.Minimized;
        bool home = !IsVisible && settings.GameQuickHome;
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
        if (WindowsOpen) windowDeck!.FocusCurrent();
        else if (home && !QuickOpen) ToggleQuick(this, new RoutedEventArgs());
        else if (QuickOpen) { if (quickEditing) FocusQuickKey(); else FocusQuickResult(); }
        else if (PhoneOpen) ClosePhoneButton.Focus();
        else if (runEditorOpen) QuietOption.Focus();
        else if (appearanceOpen) (widgetsTab ? BoardClockButton : islandTab ? IslandEdges.Children[0] :
            followOrbit ? OrbitThemeButton : colorsTab ? ColorParts.Children[(int)paintPart] : SeparateThemeButton).Focus();
        else if (meterEditorOpen) FocusMeterList();
        else if (chatPanelOpen) FocusChatList();
        else if (queueOpen) CloseQueueButton.Focus();
        else FocusLibrary();
        // Creating the HWND, restoring a minimized window and binding the library
        // can take longer than the animation itself. Start on the ready scene.
        if (entering && IsConsoleForeground) AnimateConsoleEntry(QuickOpen);
    }

    internal void SetLoading()
    {
        loading = true;
        StatusLine.ToolTip = null;
        if (entries.Length == 0) EmptyLibrary.Text = "Читаем локальные библиотеки…";
        StatusLine.Text = "Обновляем библиотеку…";
    }

    internal void SetEntries(GameConsoleEntry[] next)
    {
        if (closed) return;
        if (libraryPaused) { pendingEntries = next; return; }
        loading = false;
        var old = (Library.SelectedItem as GameConsoleEntry)?.Key;
        entries = next;
        if (!loadedOnce && trackedEntry is { } current && entries.Any(item => item.Key == current.Key))
        {
            category = current.Kind;
            old = current.Key;
        }
        if (!loadedOnce && !entries.Any(item => item.Kind == category))
            category = entries.FirstOrDefault()?.Kind ?? category;
        loadedOnce = true;
        ShowCategory(category, old);
        if (QuickOpen) UpdateQuick(QuickGrid.IsKeyboardFocusWithin || old is null && QuickSearch.Text.Length == 0,
            quickMatches.ElementAtOrDefault(quickIndex)?.Key);
        StatusLine.Text = "";
        StatusLine.ToolTip = null;
    }

    internal void ShowFailure(string message, bool restoreWindow = true)
    {
        if (closed) return;
        if (restoreWindow)
        {
            CloseWindows(false);
            CloseQuick(false);
            Present();
        }
        StatusLine.Text = message;
        StatusLine.ToolTip = message;
    }

    void RegisterExitShortcut(nint handle, Func<nint, int, uint, uint, bool> register)
    {
        // Reserve only one chord and leave every existing binding untouched.
        foreach (var (modifiers, key, label) in new[] { (0x4003u, Key.G, "Ctrl+Alt+G"),
            (0x4007u, Key.G, "Ctrl+Alt+Shift+G"), (0x4007u, Key.F11, "Ctrl+Alt+Shift+F11") })
        {
            if (!register(handle, ExitHotkey, modifiers, (uint)KeyInterop.VirtualKeyFromKey(key))) continue;
            hotkey = true;
            ExitHint.Text = $"Выход  Esc / {label} / B";
            return;
        }
        ExitHint.Text = "Выход  Esc / B (в окне)";
        ExitHint.ToolTip = "Глобальное сочетание недоступно. Вернитесь в Orbit и нажмите «Выйти в Windows».";
    }

    void StartWindow()
    {
        nint handle = new WindowInteropHelper(this).Handle;
        source = HwndSource.FromHwnd(handle);
        source?.AddHook(WindowMessage);
        RegisterExitShortcut(handle, Native.RegisterHotKey);
        if (OrbitComponents.Transport)
        {
            foreach (var (modifiers, key, label) in new[] { (0x4003u, Key.F10, "Ctrl+Alt+F10"),
                (0x4007u, Key.F10, "Ctrl+Alt+Shift+F10") })
            {
                if (!Native.RegisterHotKey(handle, ChatHotkey, modifiers, (uint)KeyInterop.VirtualKeyFromKey(key))) continue;
                gameChatHotkey = true;
                consoleChatShortcut = label;
                ExitHint.Text = $"Чаты  {label}   ·   {ExitHint.Text}";
                break;
            }
        }
        if (DesktopShortcut is not null) resumeShortcut = DesktopShortcut;
        else foreach (var (modifiers, label) in GameShortcuts)
        {
            if (!Native.RegisterHotKey(handle, ResumeHotkey, modifiers, (uint)KeyInterop.VirtualKeyFromKey(Key.F9))) continue;
            resumeShortcut = label;
            break;
        }
        if (resumeShortcut != null) ExitHint.Text = $"Игра ↔ Orbit  {resumeShortcut}   ·   {ExitHint.Text}";
        PaintChatBadge();
        baseExitHint = ExitHint.Text;
        ConfigureIslandHotkey();
        Native.PlaceFullscreenConsole(handle, anchor);
    }

    nint WindowMessage(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312 && (int)wParam == ExitHotkey && hotkey && !closed)
        {
            handled = true;
            Dispatcher.BeginInvoke(() => { if (!closed) Close(); });
        }
        else if (message == 0x0312 && (int)wParam == ChatHotkey)
        {
            handled = true;
            Dispatcher.BeginInvoke(RevealIslandChats);
        }
        else if (message == 0x0312 && (int)wParam == IslandHotkey && islandShortcut is not null)
        {
            handled = true;
            Dispatcher.BeginInvoke(ToggleIsland);
        }
        else if (message == 0x0312 && (int)wParam == ResumeHotkey)
        {
            handled = true;
            Dispatcher.BeginInvoke(SwitchGameFocus);
        }
        else if (message == 0x007E && WindowState == WindowState.Normal)
            Dispatcher.BeginInvoke(() => { if (!closed && WindowState == WindowState.Normal) Native.PlaceFullscreenConsole(handle, handle); });
        return 0;
    }

    internal void SwitchGameFocus()
    {
        if (closed) return;
        if (IsConsoleForeground && trackedEntry is not null) { CloseWindows(false); RequestGameResume(); }
        else Present();
    }

    void StopWindow()
    {
        closed = true;
        OrbitPalette.Changed -= OnOrbitPaletteChanged;
        transitions.FinishAll();
        boardClockTimer.Stop();
        gameIsland?.Close();
        PauseThread();
        ReleaseThreadMedia();
        CloseWindows(false);
        StopScene();
        pendingEntries = null;
        CancelArt(ref heroRequest);
        CancelArt(ref thumbnailRequest);
        pendingThumbnails.Clear();
        quickQuery?.Cancel();
        ReleaseQuickArt();
        UpdateChatPanelActivity();
        if (consoleActive)
        {
            consoleActive = false;
            ForegroundChanged?.Invoke(false);
        }
        sampler.Stop();
        pendingQuickHover.Stop();
        SyncController();
        searchDelay.Stop();
        SetPlayerActivity(false);
        ReleaseReadings();
        if (source is not { IsDisposed: false } live) return;
        if (islandShortcut is not null) Native.UnregisterHotKey(live.Handle, IslandHotkey);
        if (hotkey) Native.UnregisterHotKey(live.Handle, ExitHotkey);
        if (gameChatHotkey) Native.UnregisterHotKey(live.Handle, ChatHotkey);
        if (DesktopShortcut is null && resumeShortcut is not null) Native.UnregisterHotKey(live.Handle, ResumeHotkey);
        live.RemoveHook(WindowMessage);
    }

    void UpdateActivity()
    {
        bool active = !closed && IsVisible && IsActive && WindowState == WindowState.Normal;
        if (Topmost != active) Topmost = active;
        SetConsoleActivity(active);
    }

    void SetConsoleActivity(bool active)
    {
        if (!active)
        {
            pendingQuickHover.Stop();
            if (consoleActive || WindowState == WindowState.Minimized) transitions.FinishAll();
        }
        bool changed = active != consoleActive;
        if (changed) gameIsland?.Close();
        if (changed && active) Interlocked.Increment(ref playerActivationEpoch);
        if (changed && active) firstMeterDeadline = Environment.TickCount64 + 250;
        consoleActive = active;
        if (changed) SyncController();
        RefreshBoardClock();
        if (active) ResumeLibrary();
        else if (changed) PauseLibrary();
        if (changed) ConfigureIslandHotkey();
        if (changed && WindowsOpen) SetWindowsActive(active);
        UpdateConsolePlayerActivity();
        if (!changed) return;
        UpdateChatPanelActivity();
        ForegroundChanged?.Invoke(active);
        UpdateMeterActivity();
        if (!active || !IsConsoleForeground) return;
        RefreshMeters();
    }

    void ShowCategory(GameConsoleKind kind, string? selected = null)
    {
        if (category != kind)
        {
            if (Library.SelectedItem is GameConsoleEntry previous) categorySelections[(int)category] = previous.Key;
            selected ??= categorySelections[(int)kind];
        }
        category = kind;
        string filter = LibrarySearch.Text.Trim();
        var visible = entries.Where(item => item.Kind == kind && (filter.Length == 0 ||
            item.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ||
            item.Detail.Contains(filter, StringComparison.CurrentCultureIgnoreCase))).ToArray();
        changingLibrary = true;
        Library.ItemsSource = visible;
        Library.SelectedItem = visible.FirstOrDefault(item => item.Key == selected) ?? visible.FirstOrDefault();
        changingLibrary = false;
        PaintLibrarySelection(kind, visible.Length);
        EmptyLibrary.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyLibrary.Text = loading ? "Читаем локальные библиотеки…" : filter.Length > 0 ? "Совпадений нет." : kind switch
        {
            GameConsoleKind.Steam => "Установленные игры Steam не найдены.",
            GameConsoleKind.Packs => "Открой ImLauncher один раз, чтобы появилась библиотека сборок и серверов.",
            _ => "Приложения не найдены."
        };
        SetHero();
    }

    void SetHero()
    {
        CancelArt(ref heroRequest);
        heroPending = libraryPaused;
        if (closed || libraryPaused) return;
        var selected = Library.SelectedItem as GameConsoleEntry;
        PaintHeroPin();
        AnimateHeroCaption(selected?.Key);
        HeroIcon.Source = null;
        HeroIcon.Visibility = Visibility.Collapsed;
        HeroTitle.Text = selected?.Name ?? "Библиотека";
        HeroTitle.ToolTip = selected?.Name;
        HeroPosition.Text = $"{Library.SelectedIndex + 1:00}  /  {Library.Items.Count:00}";
        SourceSymbol.Data = (Geometry)Resources[selected?.Kind switch
        {
            GameConsoleKind.Apps => "ConsoleAppGlyph",
            GameConsoleKind.Packs => "ConsoleBoxGlyph",
            _ => "ConsolePadGlyph"
        }];
        FitHero();
        PlayButton.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateLaunchButtons();
        ApplyPreset();
        if (selected is { Kind: GameConsoleKind.Steam, App: { IconPath: not null } item })
        {
            var token = BeginHeroRead();
            IconLoader.Bind(HeroArtwork, item, icon => CompleteHeroRead(icon), size: 960, token: token,
                missing: () => CompleteHeroRead(null));
            HoldHeroUntilReady(token);
        }
        else if (selected is { Target: not null, PhoneTile: { } tile })
        {
            HeroIcon.Source = MobileImLauncher.Icon(tile);
            FitHero();
            var token = BeginHeroRead();
            ShowLauncherArt(token);
            HoldHeroUntilReady(token);
        }
        else
        {
            SetHeroArtwork(null);
            if (selected?.App is not { } app) return;
            var token = BeginHeroRead();
            IconLoader.Bind(HeroIcon, app, icon =>
            {
                heroPending = false;
                HeroIcon.Source = icon;
                FitHero();
            }, size: 96, square: selected.Kind == GameConsoleKind.Steam, token: token,
                missing: () => heroPending = false);
        }
    }

    void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!changingLibrary) SetHero();
    }

    void SearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = LibrarySearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearLibrarySearch.Visibility = LibrarySearch.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        searchDelay.Stop();
        if (libraryPaused) { filterPending = true; return; }
        searchDelay.Start();
    }

    void BindThumbnail(object sender, RoutedEventArgs e) => BindThumbnail((Border)sender);
    void ThumbnailEntryChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var thumbnail = (Border)sender;
        if (thumbnail.IsLoaded) BindThumbnail(thumbnail);
    }

    void BindThumbnail(Border thumbnail)
    {
        if (closed) return;
        thumbnail.Background = null;
        if (pendingThumbnails.Add(thumbnail)) thumbnail.Unloaded += ForgetThumbnail;
        if (libraryPaused) return;
        if (thumbnail.DataContext is GameConsoleEntry { Kind: GameConsoleKind.Steam } steam && !SystemParameters.HighContrast)
            thumbnail.Background = QuickBackdrop(steam);
        if (thumbnail.DataContext is GameConsoleEntry { Target: not null, PhoneTile: { } tile })
        {
            ForgetThumbnail(thumbnail, null);
            thumbnail.Background = new ImageBrush(MobileImLauncher.Icon(tile))
            {
                Stretch = Stretch.Uniform,
                Viewport = televisionShelf ? new Rect(.22, .06, .56, .48) : new Rect(.17, .15, .66, .7)
            };
            return;
        }
        if (thumbnail.DataContext is not GameConsoleEntry { App: { } item } entry)
        {
            ForgetThumbnail(thumbnail, null);
            return;
        }
        thumbnailRequest ??= new CancellationTokenSource();
        bool cover = entry.Kind == GameConsoleKind.Steam && item.IconPath is not null;
        IconLoader.Bind(thumbnail, item, icon =>
        {
            if (closed || !ReferenceEquals(thumbnail.DataContext, entry)) return;
            ForgetThumbnail(thumbnail, null);
            thumbnail.Background = new ImageBrush(icon)
            {
                Stretch = cover ? Stretch.UniformToFill : Stretch.Uniform,
                Viewport = cover ? new Rect(0, 0, 1, 1) :
                    televisionShelf ? new Rect(.22, .06, .56, .48) : new Rect(.17, .15, .66, .7)
            };
        }, size: televisionShelf || cover ? 256 : 96, square: !cover && entry.Kind == GameConsoleKind.Steam,
            token: thumbnailRequest.Token, missing: () =>
            {
                if (ReferenceEquals(thumbnail.DataContext, entry)) ForgetThumbnail(thumbnail, null);
            });
    }
    void SelectSteam(object sender, RoutedEventArgs e) => ShowCategory(GameConsoleKind.Steam);
    void SelectApps(object sender, RoutedEventArgs e) => ShowCategory(GameConsoleKind.Apps);
    void SelectPacks(object sender, RoutedEventArgs e) => ShowCategory(GameConsoleKind.Packs);
    void RefreshLibrary(object sender, RoutedEventArgs e) => refresh();
    void ExitConsole(object sender, RoutedEventArgs e) => Close();

    void MinimizeConsole()
    {
        PauseLibrary();
        WindowState = WindowState.Minimized;
        UpdateActivity();
    }

    void Play(object sender, RoutedEventArgs e) => LaunchSelected();
    void PlayFromRow(object sender, RoutedEventArgs e)
    {
        // Recycled containers may represent another game by the time the mouse is released.
        if (sender is Button { DataContext: GameConsoleEntry entry } && ReferenceEquals(entry, Library.SelectedItem))
            LaunchSelected();
    }

    void LibraryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || Library.SelectedItem is null) return;
        e.Handled = true;
        if (!e.IsRepeat) LaunchSelected();
    }

    void DoubleClickEntry(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(Library, origin) is ListBoxItem { IsSelected: true } row &&
            ReferenceEquals(row.DataContext, Library.SelectedItem)) LaunchSelected();
    }

    void LaunchSelected()
    {
        if (libraryPaused || launching || resumingGame || appearanceOpen || meterEditorOpen ||
            runEditorOpen || Library.SelectedItem is not GameConsoleEntry selected || LaunchPending(selected)) return;
        if (trackedEntry?.Key == selected.Key) { RequestGameResume(); return; }
        StartEntry(selected);
    }

    async void StartEntry(GameConsoleEntry selected) => await StartEntryAsync(selected, null);

    async Task<MobileLaunchOutcome> StartEntryAsync(GameConsoleEntry selected, Func<bool>? allowed)
    {
        if (closed || allowed?.Invoke() == false) return MobileLaunchOutcome.Forbidden;
        if (launching || resumingGame || LaunchPending(selected)) return MobileLaunchOutcome.Busy;
        StatusLine.Text = "";
        StatusLine.ToolTip = null;
        launchIssue = null;
        launchRequest = selected;
        try
        {
            UpdateLaunchButtons();
            if (CanMoveHero && selected.Key == (Library.SelectedItem as GameConsoleEntry)?.Key)
            {
                transitions.Fade(HeroKind, .45, 170);
                if (LiquidEnabled && appearance.Glow > 0) SweepHeroGlass();
            }
            LaunchStarting?.Invoke(selected);
            // A successful shell request may still be waiting on Steam, a JVM or a
            // confirmation dialog. Only the foreground observer can confirm the handoff.
            var result = await launch(selected, allowed);
            if (allowed is null && launchIssue is null && result != MobileLaunchOutcome.Accepted)
                ReportLaunchIssue(selected, result == MobileLaunchOutcome.Busy
                    ? "Запуск уже выполняется. Подождите немного."
                    : "Не удалось запустить приложение. Проверьте библиотеку и повторите.");
            return result;
        }
        finally
        {
            launchRequest = null;
            if (!closed) UpdateLaunchButtons();
        }
    }

    void FocusLibrary()
    {
        if (Library.SelectedItem is not { } item)
        {
            (category == GameConsoleKind.Apps ? AppsButton : category == GameConsoleKind.Packs ? PacksButton : SteamButton).Focus();
            return;
        }
        Library.ScrollIntoView(item);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!closed && IsActive && !QuickOpen && Library.IsVisible && !appearanceOpen && ReferenceEquals(item, Library.SelectedItem) &&
                Library.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row) row.Focus();
        });
    }

    void HandleController(int pressed, ushort buttons, AuraMusic? observedPlayer)
    {
        if (pressed != 0) QuickInputChanged(true);
        if (gameIsland?.HandlePad(pressed) == true) return;
        if ((pressed & 0x0080) != 0) { ToggleWindows(this, new RoutedEventArgs()); return; }
        if (WindowsOpen)
        {
            if ((pressed & 0x2000) != 0) CloseWindows();
            else windowDeck!.HandlePad(pressed);
            return;
        }
        if ((pressed & 0x2000) != 0) { BackOrExit(); return; }
        if (runEditorOpen && !PhoneOpen && !QuickOpen)
        {
            HandleRunPad(pressed, buttons);
            return;
        }
        if ((pressed & 0x0040) != 0 && !appearanceOpen && !meterEditorOpen && !runEditorOpen && !PhoneOpen)
        {
            ToggleQuick(this, new RoutedEventArgs());
            return;
        }
        if (QuickOpen)
        {
            if ((pressed & 0x0020) != 0) ShowQuickChat(this, new RoutedEventArgs());
            else HandleQuickPad(pressed, buttons);
            return;
        }
        if (PhoneOpen)
        {
            if ((pressed & 0x0020) != 0) { ClosePhone(); if (!chatPanelOpen) ToggleChatPanel(); }
            else HandlePhoneController(pressed, buttons);
            return;
        }
        if ((pressed & 0x0010) != 0 && trackedEntry is not null) { RequestGameResume(); return; }
        if ((pressed & 0x0020) != 0) { ToggleChatPanel(); return; }
        if (HandleReplyPad(pressed, buttons)) return;
        const int triggers = GameController.LT | GameController.RT;
        if (Library.IsVisible && !libraryPaused && (pressed & triggers) != 0)
        {
            if ((buttons & triggers) == triggers) return;
            int step = (pressed & GameController.RT) != 0 ? 1 : -1;
            int count = categorySelections.Length;
            ShowCategory((GameConsoleKind)(((int)category + step + count) % count));
            FocusLibrary();
            return;
        }
        if (HandlePlayerController(pressed, observedPlayer)) return;
        if ((pressed & 0x1000) != 0)
        {
            if (LibrarySearch.IsKeyboardFocused && !appearanceOpen && !meterEditorOpen && !runEditorOpen)
            {
                ToggleQuick(this, new RoutedEventArgs());
                QuickSearch.Text = LibrarySearch.Text;
                QuickSearch.CaretIndex = QuickSearch.Text.Length;
                SetQuickKeys(true);
                return;
            }
            if (StartControllerColorEdit()) return;
            if (Keyboard.FocusedElement is ButtonBase { IsEnabled: true } button)
            {
                if (button is ToggleButton option) option.IsChecked = option.IsChecked != true;
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
            else if (meterEditorOpen && MeterEditorList.IsKeyboardFocusWithin) ChooseMeter();
            else if (chatPanelOpen && ConsoleChatList.IsKeyboardFocusWithin) OpenSelectedConsoleChat();
            else if (Library.IsKeyboardFocusWithin) LaunchSelected();
            return;
        }
        int direction = buttons & 0xf;
        if (direction == 0 || Keyboard.FocusedElement is not UIElement focused) return;
        if (!DirectionReady(pressed)) return;
        if (AdjustAppearanceOnController(focused, direction) || AdjustMusicOnController(focused, direction)) return;
        if (televisionShelf)
        {
            if (Library.IsKeyboardFocusWithin && direction is 4 or 8 && ShiftTelevisionSelection(direction == 4 ? -1 : 1))
            {
                FocusLibrary();
                return;
            }
            if (Library.IsKeyboardFocusWithin && direction == 1 && PlayButton.IsVisible) { PlayButton.Focus(); return; }
            if (HeroActionBox.IsKeyboardFocusWithin && direction == 2) { FocusLibrary(); return; }
        }
        FocusNavigationDirection move = direction switch
        {
            1 => FocusNavigationDirection.Up, 2 => FocusNavigationDirection.Down,
            4 => FocusNavigationDirection.Left, 8 => FocusNavigationDirection.Right,
            _ => FocusNavigationDirection.Next
        };
        if (chatPanelOpen && ConsoleChatList.IsKeyboardFocusWithin && direction is 1 or 2)
        {
            int row = ConsoleChatList.SelectedIndex + (direction == 1 ? -1 : 1);
            if (row >= 0 && row < ConsoleChatList.Items.Count)
            {
                ConsoleChatList.SelectedIndex = row;
                FocusChatList();
                return;
            }
        }
        if (meterEditorOpen && MeterEditorList.IsKeyboardFocusWithin && direction is 1 or 2 && MeterEditorList.Items.Count > 0)
        {
            MeterEditorList.SelectedIndex = Math.Clamp(MeterEditorList.SelectedIndex + (direction == 1 ? -1 : 1), 0, MeterEditorList.Items.Count - 1);
            FocusMeterList();
        }
        else if (!televisionShelf && Library.IsKeyboardFocusWithin && direction is 1 or 2 && Library.Items.Count > 0)
        {
            if (direction == 1 && Library.SelectedIndex == 0) { LibrarySearch.Focus(); return; }
            Library.SelectedIndex = Math.Clamp(Library.SelectedIndex + (direction == 1 ? -1 : 1), 0, Library.Items.Count - 1);
            FocusLibrary();
        }
        else if (!televisionShelf && Library.IsKeyboardFocusWithin && direction == 4 && PlayButton.IsVisible) PlayButton.Focus();
        else if (!televisionShelf && (ReferenceEquals(focused, RunProfileButton) ||
            ReferenceEquals(focused, PlayButton) && !RunProfileButton.IsVisible) && direction == 8 && HeroPin.IsVisible) HeroPin.Focus();
        else if (ReferenceEquals(focused, HeroPin) && direction == 8 && HeroNavigator.IsVisible) HeroBackButton.Focus();
        else if (!televisionShelf && direction == 8 && Library.IsVisible &&
            (ReferenceEquals(focused, HeroPin) || ReferenceEquals(focused, HeroForwardButton))) FocusLibrary();
        else focused.MoveFocus(new TraversalRequest(move));
    }


}
