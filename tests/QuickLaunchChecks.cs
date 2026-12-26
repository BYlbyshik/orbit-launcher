using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    internal static async Task CheckWindowDeck(RunningApp app)
    {
        static void Check(bool success, string step)
        {
            if (!success) throw new InvalidOperationException("Window picker: " + step);
        }
        var source = app.Windows.Single();
        Check(RunningApps.CanPreview(source) && !RunningApps.CanPreview(source with { OwnerProcessId = 0 }) &&
            !RunningApps.CanPreview(source with { InBackground = true }), "window identity");
        Check(!RunningApps.ClosePreview(source with { ProcessStarted = source.ProcessStarted + 1 }), "stale PID close");
        foreach (bool compact in new[] { false, true })
        {
            var host = new Window { Width = 900, Height = compact ? 242 : 570, ShowInTaskbar = false, Opacity = 0,
                WindowStyle = WindowStyle.None, ShowActivated = false, IsHitTestVisible = false };
            using var deck = new WindowDeck(host, compact, "Test");
            try
            {
                host.Content = deck;
                if (compact) Native.PrepareWindowPicker(new System.Windows.Interop.WindowInteropHelper(host).EnsureHandle());
                host.Show();
                host.UpdateLayout();
                var fake = Enumerable.Range(1, 10).Select(i => source with { Handle = 0, Title = "Окно " + i }).ToArray();
                deck.SetRows(new[] { app with { Windows = new[] { source }.Concat(fake).ToArray() } });
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(deck.PageSize is >= 1 and <= 8 && deck.ActiveCount == 1, "DWM first page " + deck.ActiveCount);
                var renamed = source with { Title = "Новое название" };
                deck.SetRows(new[] { app with { Windows = new[] { renamed }.Concat(fake).ToArray() } });
                Check(deck.ActiveCount == 1, "title change did not recreate thumbnail");
                deck.HandlePad(0x0200);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(deck.Index == deck.PageSize && deck.ActiveCount == 0, "page release");
                RunningWindow? selected = null;
                deck.Picked += row => selected = row.Window;
                deck.HandlePad(0x1000);
                Check(selected == fake[deck.PageSize - 1], "exact selection");
                deck.HandlePad(0x0100);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(deck.ActiveCount == 1, "page return");
                deck.Suspend(true);
                Check(deck.ActiveCount == 0, "pause");
                deck.Suspend(false);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Check(deck.ActiveCount == 1, "resume");
                host.Hide();
                Check(deck.ActiveCount == 0, "hide");
                deck.Dispose();
                Check(deck.ActiveCount == 0, "dispose");
            }
            finally { host.Close(); }
        }
        Console.WriteLine("DWM: live child HWND, desktop and game pages, exact selection, suspend, hide and disposal passed.");
    }

    static async Task CheckArtworkCache()
    {
        const int width = 512, height = 288, count = 112;
        const long cost = width * height * 4;
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
            new byte[width * height * 4], width * 4);
        bitmap.Freeze();
        var small = new IconMemoryCache(cost * 2, 4);
        small.Remember("a", bitmap);
        small.Remember("b", bitmap);
        _ = small.TryGet("A", out _);
        small.Remember("c", bitmap);
        if (small.TryGet("b", out _) || !small.TryGet("a", out _) || small.Size != (cost * 2, 2))
            throw new InvalidOperationException("Artwork eviction order");
        for (int i = 0; i < 10; i++) small.Remember("missing" + i, null);
        if (small.Size != (0L, 4)) throw new InvalidOperationException("Unbounded misses");

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var encoded = new MemoryStream();
        encoder.Save(encoded);
        var bytes = encoded.ToArray();
        string folder = Directory.CreateDirectory("covers").FullName;
        var owner = new Border();
        int loaded = 0, abandoned = 0;
        using var skip = new CancellationTokenSource();
        for (int i = 0; i < count; i++)
        {
            string path = Path.Combine(folder, i + ".png");
            File.WriteAllBytes(path, bytes);
            var item = new Item("cover", path, path);
            IconLoader.Bind(owner, item, _ => ++abandoned, width, token: skip.Token);
            IconLoader.Bind(owner, item, _ => ++loaded, width);
        }
        skip.Cancel();
        await IconLoader.DrainPreview();
        var usage = Catalog.Icons.Size;
        if (abandoned != 0 || loaded != count || usage.Bytes > 32L * 1024 * 1024 ||
            usage.Bytes < 30L * 1024 * 1024 || usage.Count > 512)
            throw new InvalidOperationException($"Artwork cache {usage}, loaded {loaded}, abandoned {abandoned}");
        Console.WriteLine($"Art: {count * cost / 1048576} MiB decoded, {usage.Bytes / 1048576.0:F1} MiB held by cache, cancellation and LRU passed.");
    }

    internal static async Task CheckBoards()
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Board: " + step);
        }
        var state = new Preferences { GameConsoleTheme = GameConsoleTheme.Violet, ContinuousMonitoring = false };
        var cover = File.Exists("fixture-cover.png") ? Path.GetFullPath("fixture-cover.png") : null;
        var entries = new[] { "Перигей", "Ледяное море", "Вне орбиты", "Свет маяка", "Кварц", "Лира", "Плато", "Азимут", "Океан" }
            .Select((title, i) => new GameConsoleEntry("fixture-" + i, title, "В библиотеке", GameConsoleKind.Steam,
                new Item(title, "steam://rungameid/99999" + i, cover)
                    { SteamInstallDirectory = i == 0 ? Path.GetFullPath(".") : null })).ToArray();
        var board = new MobileBoardPreview(445, _ => { });
        var cells = new[] { new MobilePanelCell(Guid.NewGuid(), 2, 1, WidgetMetric.Gpu),
            new MobilePanelCell(Guid.NewGuid(), 2, 1, WidgetMetric.Cpu), new MobilePanelCell(Guid.NewGuid(), 1, 1, WidgetMetric.Memory),
            new MobilePanelCell(Guid.NewGuid(), 1, 2, WidgetMetric.DiskActive), new MobilePanelCell(Guid.NewGuid(), 2, 2, WidgetMetric.DiskUsed) };
        var size = new Size(840, 445);
        for (int scale = 85; scale <= 125; scale += 5)
        {
            board.Render(true, cells, new System.Collections.Generic.Dictionary<Guid, Item>(), scale);
            board.Measure(size);
            board.Arrange(new Rect(size));
            board.UpdateLayout();
            void Verify(DependencyObject node)
            {
                if (node is Button { Content: Border card } tile)
                    Check(Math.Abs(tile.ActualWidth - card.ActualWidth) < 1 && Math.Abs(tile.ActualHeight - card.ActualHeight) < 1,
                        "phone widget fills the selectable tile");
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Verify(VisualTreeHelper.GetChild(node, i));
            }
            Verify(board);
            if (scale != 100) continue;
            var bitmap = new RenderTargetBitmap(840, 445, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(board);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var target = File.Create("board.png");
            encoder.Save(target);
        }

        var window = new GameConsoleWindow(0, state, _ => Task.CompletedTask, _ => { }, () => { }, () => Catalog.Save(state),
            new AuraMusicBridge(Directory.CreateDirectory("fixture-player").FullName), new AppAudioSession(() => null))
        { ShowActivated = false, Opacity = 0, ShowInTaskbar = false, IsHitTestVisible = false };
        window.Activated += (_, _) => window.controller.Stop();
        try
        {
            window.Show();
            window.controller.Stop();
            window.Width = 1280;
            window.Height = 720;
            window.UpdateLayout();
            window.SetEntries(entries);
            window.ShowCategory(GameConsoleKind.Steam);
            var e = new RoutedEventArgs();
            string key = window.SelectedProfileKey!;
            window.OpenMeterEditor(window, e);
            window.TogglePresetScope(window, e);
            window.CycleMeterInterval(window, e);
            window.ToggleBackgroundHistory(window, e);
            window.ChangeMeterWidth(window, e);
            window.CommitMeterPreset(window, e);
            var persisted = Catalog.Load().GameConsoleTelemetry!;
            Check(persisted.For(key.ToUpperInvariant()).Layout(GameConsolePreset.Balanced) is
                { IntervalSeconds: 5, Cards: [{ Wide: true }, ..] } && persisted.For(key).BackgroundCharts, "game profile persisted");
            Check(!persisted.BackgroundCharts && persisted.Layout(GameConsolePreset.Balanced).IntervalSeconds == 2, "shared profile changed");
            window.OpenMeterEditor(window, e);
            window.TogglePresetScope(window, e);
            Check(window.drafts[window.editingPreset].IntervalSeconds == 2 && !window.editingBackground, "shared draft");
            window.TogglePresetScope(window, e);
            Check(window.drafts[window.editingPreset].IntervalSeconds == 5 && window.editingBackground, "private draft");
            window.CancelMeterEditor(window, e);
            window.Library.SelectedIndex = 1;
            Check(window.liveLayout?.IntervalSeconds == 2 && !window.liveBackground, "profile leaked into second game");
            window.Library.SelectedIndex = 0;
            Check(window.liveLayout?.IntervalSeconds == 5, "return to profile");
            window.OpenMeterEditor(window, e);
            window.TogglePresetScope(window, e);
            window.CommitMeterPreset(window, e);
            Check(!Catalog.Load().GameConsoleTelemetry!.Profiles.ContainsKey(key), "return to shared settings");
            static void Click(Panel panel, string tag) => panel.Children.OfType<Button>()
                .Single(x => Equals(x.Tag, tag)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void VerifyRow(string label)
            {
                window.UpdateLayout();
                Check(window.BoardClock.IsVisible && window.BoardClock.ActualWidth >= 95, "clock at " + label);
                if (cover != null) Check(window.BoardPhoto.IsVisible && window.BoardPhoto.ActualWidth >= 83, "photo at " + label);
                var cards = window.Metrics.Children.OfType<Border>().Where(b => b.IsVisible).ToArray();
                Check(cards.Length > 0 && cards.Length == window.readings.Count(row => row.OnPage), "active cards " + label);
                Check(cards.Sum(b => b.ActualWidth + b.Margin.Right) <= window.Metrics.ActualWidth + 1,
                    $"clipped row {label}, {cards.Sum(b => b.ActualWidth + b.Margin.Right)} > {window.Metrics.ActualWidth}");
                foreach (var b in cards)
                {
                    var content = (StackPanel)b.Child;
                    Check(content.ActualHeight <= b.ActualHeight - 7, $"clipped content {label}, {content.ActualHeight} in {b.ActualHeight}");
                }
                Check(window.PresetButton.IsVisible && window.PresetButton.ActualWidth >= 42, "preset shortcut " + label);
            }
            Check(new GameConsoleAppearance(ClockWidth: -5, PhotoWidth: 450, PhotoAnchor: 90).Normalize()
                is { ClockWidth: 70, PhotoWidth: 200, PhotoAnchor: 4 }, "invalid widget options");
            window.appearance = window.appearance with { Picture = cover };
            window.FitLayout();
            if (cover != null) await GameConsoleChecks.Until(() => window.BoardPhoto.Background is ImageBrush);
            window.AnimateConsoleEntry(false);
            await Task.Delay(540);
            foreach (var (w, h) in new[] { (3440, 1440), (1920,1080), (1280,720), (800,540) })
            {
                await window.CaptureQuick("console-" + w, w, h);
                Check(window.HeroCard.ActualHeight > 70 && window.LibraryCard.ActualHeight > 70, "cards at " + w);
                Check(window.ConsoleShell.ActualWidth <= 1561, "center width at " + w);
                VerifyRow(w.ToString());
                Check(window.meterPageCount == 1, "balanced must fit " + w);
            }
            await window.CheckRunEditor();
            window.ToggleBoardSize(window, e);
            await window.CaptureQuick("wide", 3440, 1440);
            Check(window.ConsoleShell.ActualWidth > 3000, "full width");
            window.ToggleBoardSize(window, e);
            window.ToggleAppearance(window, e);
            Click(window.AppearanceTabs, "Widgets");
            window.ClockWidthSlider.Value = 125;
            window.PhotoWidthSlider.Value = 155;
            Click(window.PhotoAnchors, "8");
            await Task.Delay(200);
            await window.CaptureQuick("widgets", 1600, 960);
            window.UpdateLayout();
            Check(window.AppearanceWidgets.IsVisible && !window.AppearanceStyle.IsVisible, "widget tab");
            window.SaveAppearance(window, e);
            Check(Catalog.Load().GameConsoleAppearance is { ClockWidth: 125, PhotoWidth: 155, PhotoAnchor: 8 }, "widgets saved");
            window.ToggleAppearance(window, e);
            Click(window.AppearanceTabs, "Widgets");
            window.ClockWidthSlider.Value = 70;
            window.PhotoWidthSlider.Value = 60;
            Click(window.PhotoAnchors, "0");
            window.ToggleBoardClock(window, e);
            Check(!window.BoardClock.IsVisible && !window.boardClockTimer.IsEnabled, "hidden clock");
            window.CancelAppearance(window, e);
            Check(window.appearance is { ShowClock: true, ClockWidth: 125, PhotoWidth: 155, PhotoAnchor: 8 }, "cancel widget edit");
            if (cover != null) Check(window.BoardPhoto.Background is ImageBrush { AlignmentX: AlignmentX.Right, AlignmentY: AlignmentY.Bottom },
                "reverted picture framing");
            state.GameConsolePreset = GameConsolePreset.Detailed;
            window.ApplyPreset();
            await window.CaptureQuick("widgets-small", 800, 540);
            VerifyRow("small detailed");
            Check(window.meterPageCount == 1, "five default cards fit beside widgets");
            var all = Enum.GetValues<WidgetMetric>().Where(m => m != WidgetMetric.Default)
                .Select((m,i) => new GameConsoleMeter(m, (i % 3) switch { 0 => WidgetView.Chart, 1 => WidgetView.Bar, _ => WidgetView.Number },
                    Wide: i % 2 == 0)).ToArray();
            window.telemetry.BackgroundCharts = true;
            window.telemetry.Presets[state.GameConsolePreset] = new(all);
            window.ApplyPreset();
            window.CheckForeground(false);
            await window.CaptureQuick("widgets-paged", 800, 540);
            Check(window.meterPageCount > 1, "ten mixed cards need pages");
            foreach (var scale in new[] { 85, 100, 140 })
            foreach (var (w,h) in new[] { (720,480), (800,540), (1024,768), (1280,720), (1920,1080), (3440,1440) })
            {
                window.Width = w;
                window.Height = h;
                window.appearance = window.appearance with { Scale = scale, SafeArea = scale == 140 ? 6 : 0 };
                window.UpdateLayout();
                window.FitLayout();
                window.UpdateLayout();
                var seen = new System.Collections.Generic.List<WidgetMetric>();
                int start = window.meterPage;
                for (int page = 0; page < window.meterPageCount; page++)
                {
                    VerifyRow($"{w}x{h}@{scale} page {page}");
                    seen.AddRange(window.readings.Where(r => r.OnPage).Select(r => r.Card.Metric));
                    Check(window.readings.All(r => window.ShouldSample(r) == (r.View == WidgetView.Chart)),
                        "inactive window samples only continuous graphs");
                    if (window.meterPageCount > 1)
                        window.MeterPageButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                Check(window.meterPage == start && seen.Count == all.Length && seen.Distinct().Count() == all.Length, "all cards reachable");
            }
            Console.WriteLine("Widget sizing, crop, cancellation, 18 layouts, meter pages and background chart checks passed.");
            Console.WriteLine("Phone preview, profile isolation, clock, photo and responsive console checks passed.");
        }
        finally { window.Close(); }
    }

    internal static async Task CheckQuickLaunch(bool screenshots)
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Quick launch: " + step);
        }
        var state = new Preferences { GameConsoleTheme = GameConsoleTheme.Aurora };
        string? cover = File.Exists("fixture-cover.png") ? Path.GetFullPath("fixture-cover.png") : null;
        var local = new Item("Перигей", "steam://rungameid/9999917", cover);
        var game = new GameConsoleEntry(local.Target, local.Name, "Установлено в Steam", GameConsoleKind.Steam, local);
        var app = new GameConsoleEntry("pen", "Блокнот", "Windows", GameConsoleKind.Apps, new Item("Блокнот", "fixture:notes"));
        var pack = new GameConsoleEntry("pack", "Долина", "Сборка 1.8", GameConsoleKind.Packs,
            Target: new ImLauncherTarget("launch", Guid.NewGuid(), "Долина", "Сборка 1.8", "Играть"));
        var server = new GameConsoleEntry("join", "Долина", "Северный сервер", GameConsoleKind.Packs,
            Target: new ImLauncherTarget("join", Guid.NewGuid(), "Долина", "Северный сервер", "Войти"));
        var library = new[] { game, app, pack, server }.Concat(
            Enumerable.Range(1, 1500).Select(i => new GameConsoleEntry("demo:" + i, "Маяк " + i,
                "Windows", GameConsoleKind.Apps))).ToArray();
        int launches = 0, resumes = 0;
        GameConsoleEntry? launched = null;
        var window = new GameConsoleWindow(0, state, entry =>
        {
            launched = entry;
            launches++;
            return Task.CompletedTask;
        }, _ => { }, () => { }, () => Catalog.Save(state),
            new AuraMusicBridge(Directory.CreateDirectory("fixture-player").FullName), new AppAudioSession(() => null))
        { ShowActivated = false, Opacity = 0, ShowInTaskbar = false, IsHitTestVisible = false };
        window.ResumeGameRequested += () => { ++resumes; return Task.CompletedTask; };
        // Feed deterministic controller packets independently of devices attached to the test PC.
        window.Activated += (_, _) => window.controller.Stop();
        Task Settle() => GameConsoleChecks.Until(() => window.quickQuery is null);
        void Press(ushort key)
        {
            window.HandleController(key);
            window.HandleController(0);
        }
        try
        {
            window.Show();
            window.controller.Stop();
            window.Width = 1280;
            window.Height = 720;
            window.UpdateLayout();
            window.SetEntries(library);
            window.CheckPadCategories();
            window.ShowCategory(GameConsoleKind.Packs);
            await GameConsoleChecks.Until(() => window.HeroArtwork.Background is ImageBrush);
            Check(window.heroBitmap is { IsFrozen:true, PixelWidth:1440 } && window.HeroIcon.Source is DrawingImage, "launcher artwork");
            Check(window.HeroCard.Background is not DrawingBrush, "fallback visible behind launcher art");
            window.ShowCategory(GameConsoleKind.Steam);
            window.ToggleHeroPin(window, new RoutedEventArgs());
            Check(state.GameQuickPins.SequenceEqual(new[] { game.Key }), "hero pin");
            window.ToggleAppearance(window, new RoutedEventArgs());
            window.SelectScene(new Button { Tag = "Matte" }, new RoutedEventArgs());
            Check(!window.GlassEnabled && window.SceneLayer.Visibility == Visibility.Collapsed, "matte option");
            Check(window.HeroCard.Background is not DrawingBrush, "matte option retained fallback drawing");
            window.CancelAppearance(window, new RoutedEventArgs());
            await GameConsoleChecks.Until(() => window.SceneArtwork.Background is ImageBrush);
            Check(window.GlassEnabled && window.appearance.Backdrop == GameConsoleBackdrop.Silk, "restore default material");
            await window.CheckPaintEditor(screenshots && cover != null);
            // WPF can promote a hidden test host to active when an editor restores keyboard focus.
            window.SetConsoleActivity(false);
            window.HandleController(0);
            Press(0x0080);
            Check(window.WindowsOpen && window.metersHidden && window.windowRefresh == null &&
                window.ConsoleShell.Visibility == Visibility.Collapsed,
                $"inactive picker state open={window.WindowsOpen}, metersHidden={window.metersHidden}, timer={window.windowRefresh != null}");
            Press(0x2000);
            Check(!window.WindowsOpen && window.WindowLayer.Children.Count == 0 && !window.metersHidden, "picker back");
            window.UpdateActivity();
            window.controller.Stop();
            if (screenshots && cover != null)
            {
                window.ToggleAppearance(window, new RoutedEventArgs());
                window.SelectScene(new Button { Tag = "Game" }, new RoutedEventArgs());
                await GameConsoleChecks.Until(() => window.SceneArtwork.Background is ImageBrush { ImageSource: BitmapSource { PixelWidth: <= 48 } });
                window.SaveAppearance(window, new RoutedEventArgs());
                Check(Catalog.Load().GameConsoleAppearance?.Backdrop == GameConsoleBackdrop.Game, "save cover material");
                await GameConsoleChecks.Until(() => window.ScenePrevious.Background is null);
                await window.CaptureQuick("quick-scene", 1280, 720);
                window.ToggleAppearance(window, new RoutedEventArgs());
                window.SelectScene(new Button { Tag = "Silk" }, new RoutedEventArgs());
                window.SaveAppearance(window, new RoutedEventArgs());
                await GameConsoleChecks.Until(() => window.SceneArtwork.Background is ImageBrush { ImageSource: BitmapSource { PixelWidth: > 48 } });
                await GameConsoleChecks.Until(() => window.ScenePrevious.Background is null);
            }
            window.testController = null;
            Press(0x0040);
            Check(!window.QuickOpen, "held button bypassed neutral state");
            Press(0x0040);
            await Settle();
            window.UpdateLayout();
            Check(window.QuickOpen && window.metersHidden && !window.musicTimer.IsEnabled &&
                window.quickMatches.Length == library.Length && window.quickCards.Count == window.quickCapacity &&
                window.quickCards.Count is >= 2 and <= 24, "visible page and idle music");
            window.ToggleQuickHome(window, new RoutedEventArgs());
            Check(Catalog.Load().GameQuickHome && Catalog.Load().GameQuickPins.Single() == game.Key, "saved options");
            window.MoveQuickPage(1);
            Check(window.quickPage == 1 && window.quickIndex == window.quickCapacity, "next page");
            window.MoveQuickPage(-1);
            Press(0x0200);
            await Settle();
            Check(window.quickMatches.SequenceEqual(new[] { game }), "favorites");
            Press(0x4000);
            await Settle();
            Check(window.quickMatches.Length == 0 && window.QuickEmpty.Visibility == Visibility.Visible,
                $"empty favorites: {window.quickMatches.Length}, {window.QuickEmpty.Visibility}, pins {state.GameQuickPins.Count}");
            Press(0x0100);
            await Settle();
            Press(0x4000);
            await Settle();
            if (screenshots)
            {
                var sample = new[] { "Зенит", "Метеор", "Кварц", "Радио", "Атлас", "Маяк", "Терминал", "Линии" };
                window.SetEntries(library[..4].Concat(sample.Select((name, i) =>
                    new GameConsoleEntry("sample:" + i, name, "Windows", GameConsoleKind.Apps))).ToArray());
                window.SetGameRun(game, false, false);
                await Settle();
                Check(Equals(window.QuickAction.Content, "Продолжить"), "contextual resume");
                await window.CaptureQuick("quick-wide", 1280, 720);
                window.SetGameRun(null, false, false);
                window.SetEntries(library);
                await Settle();
            }
            Press(0x8000);
            window.UpdateLayout();
            Check(window.quickEditing && window.quickKeys.Count == 48 &&
                QuickRussian.Length == 44 && QuickLatin.Length == 44, "keyboard");
            Press(0x1000);
            Press(0x0010);
            Press(0x0200);
            window.TypeQuickKey(QuickLatin.IndexOf('a'));
            Check(window.QuickSearch.Text == "й a", "mixed language typing");
            Press(0x4000);
            Check(window.QuickSearch.Text == "й ", "erase");
            Press(0x0100);
            window.QuickSearch.Text = "Маяк 5";
            window.QuickSearch.Text = "Долина";
            window.QuickSearch.Text = "пер";
            await Settle();
            Check(window.quickMatches.SequenceEqual(new[] { game }), "superseded query");
            if (screenshots)
            {
                await window.CaptureQuick("quick-keys", 1280, 720);
                await window.CaptureQuick("quick-small", 800, 540);
                await window.CaptureQuick("quick-compact", 720, 480);
            }
            Press(0x2000);
            Check(!window.quickEditing && window.QuickOpen, "first back");
            window.QuickSearch.Text = "СЕРВЕР дол";
            window.OpenQuickEntry(game);
            Check(launches == 0, "input changed under card");
            await Settle();
            Check(window.quickMatches.SequenceEqual(new[] { server }), "search by linked server");
            Check(Equals(window.QuickAction.Content, "Войти"), "linked server action");
            window.SetEntries(new[] { app, server, pack });
            await Settle();
            window.OpenQuickEntry(game);
            Check(launches == 0, "removed entry");
            Press(0x2000);
            Check(!window.QuickOpen && !window.metersHidden && window.QuickGrid.Children.Count == 0, "second back");
            Press(0x0040);
            Press(0x0200);
            await Settle();
            Check(window.quickMatches.Length == 0, "removed favorite");
            Press(0x0100);
            await Settle();
            window.SelectQuickCard(Array.IndexOf(window.quickMatches, server));
            Check(Equals(window.QuickAction.Content, "Войти") && window.lensEntry == server, "change contextual action");
            window.QuickActionClick(window, new RoutedEventArgs());
            Check(launches == 1 && launched == server && window.Library.SelectedItem as GameConsoleEntry == server &&
                window.WindowState == WindowState.Minimized, "server launch");
            window.SetGameRun(app, false, false);
            window.ToggleQuick(window, new RoutedEventArgs());
            Check(window.quickQuery == null && window.quickMatches.Length == 0 && window.quickCards.Count == 0,
                "quick launch requested while minimized must wait until restore");
            window.WindowState = WindowState.Normal;
            window.CheckForeground(true);
            window.controller.Stop();
            await Settle();
            Check(window.quickMatches.FirstOrDefault() == app, "current first after returning from game");
            window.OpenQuickEntry(app);
            Check(launches == 1 && resumes == 1, "resume");
            Console.WriteLine("Quick launch: 1504 entries, saved pins, keyboard, pages, search races, removal, server and resume passed.");
        }
        finally { window.Close(); }
        await CheckArtworkCache();
    }

    async Task CheckPaintEditor(bool capture)
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Paint editor: " + step);
        }
        static void Press(Panel group, string tag) => group.Children.OfType<Button>().Single(b => Equals(b.Tag, tag))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Color BrushColor(string name) => ((SolidColorBrush)Resources["Console" + name]).Color;
        var e = new RoutedEventArgs();
        ToggleAppearance(this, e);
        foreach (var preset in Enum.GetNames<GameConsoleTheme>())
        {
            Press(ThemeChoices, preset);
            Check(OrbitPalette.Contrast(BrushColor("Accent"), BrushColor("Panel")) >= 4.5, "preset contrast " + preset);
            Check(themeThumbs[theme].Last is { } thumb && thumb.Accent == BrushColor("Accent") &&
                thumb.Back == BrushColor("Back") && thumb.Control == BrushColor("Control") &&
                thumb.Text == BrushColor("Text") && thumb.Panel == BrushColor("Panel"), "preview " + preset);
            var phone = new MobileAppearance(Opacity: 55, Shade: 15, Wallpaper: new string('A', 64));
            var colors = ConsoleColors(Enum.Parse<GameConsoleTheme>(preset));
            var look = phone.WithTheme(Enum.Parse<GameConsoleTheme>(preset));
            Check(look == (phone with { Background = colors.Back, Surface = colors.Panel, Accent = colors.Accent })
                && look == MobileAppearance.Normalize(look), "phone preset and retained photo " + preset);
        }
        Press(ThemeChoices, "Crimson");
        Press(AppearanceTabs, "Colors");
        Press(ColorParts, "Accent");
        Press(AccentSources, "Scene");
        await GameConsoleChecks.Until(() => SceneImage != null && coverAccents.TryGetValue(SceneImage, out _));
        Check(AccentImage == SceneImage && SceneImage == silk && wallpaper == null && ImageTint(SceneImage) != null &&
            BrushColor("Back") == ConsoleColor("#060406") &&
            OrbitPalette.Contrast(BrushColor("Accent"), BrushColor("Panel")) >= 4.5, "scene tint and retained dark base");
        if (capture) await CaptureQuick("accent-scene", 960, 600);
        SaveAppearance(this, e);
        Check(Catalog.Load().GameConsoleAppearance?.AccentSource == GameConsoleAccent.Scene, "saved scene source");
        ToggleAppearance(this, e);
        var sampled = BrushColor("Accent");
        Press(SceneChoices, "Matte");
        Check(AccentImage == null && BrushColor("Accent") != sampled, "matte restores theme color");
        CancelAppearance(this, e);
        await GameConsoleChecks.Until(() => BrushColor("Accent") == sampled);
        ToggleAppearance(this, e);
        Press(AppearanceTabs, "Colors");
        Press(AccentSources, "Theme");
        Press(AppearanceTabs, "Style");
        Check(BrushColor("Back").R < 10 && BrushColor("Glow").R > 150, "red");
        if (capture)
        {
            await CaptureQuick("themes", 1600, 900);
            await CaptureQuick("themes-small", 800, 560);
            SaveAppearance(this, e);
            await CaptureQuick("crimson", 1280, 720);
            ToggleAppearance(this, e);
        }
        Press(ThemeChoices, "Violet");
        Check(BrushColor("Glow").B > 200 && BrushColor("Back").R < 10, "violet");
        if (capture)
        {
            SaveAppearance(this, e);
            await CaptureQuick("violet", 1280, 720);
            ToggleAppearance(this, e);
        }
        GlassDensitySlider.Value = 93;
        SceneLightSlider.Value = 5;
        Press(AppearanceTabs, "Colors");
        foreach (var part in Enum.GetValues<PaintPart>())
        {
            Press(ColorParts, part.ToString());
            if (part == PaintPart.Accent) Press(AccentSources, "Custom");
            ConsoleAccentHex.Text = "#ACq";
            Check(!AppearanceSaveButton.IsEnabled, "reject malformed " + part);
            ConsoleAccentHex.Text = "#623";
            Check(AppearanceSaveButton.IsEnabled && PartHex(part) == "#662233", "edit " + part);
            ResetPaintPart(this, e);
        }
        Press(ColorParts, "Glow");
        ConsoleAccentHex.Text = "#AC33CC";
        Check(BrushColor("Glow") == ConsoleColor("#AC33CC") && GlassDensity == 93, "independent tint");
        if (capture)
        {
            await CaptureQuick("palette", 1600, 900);
            await CaptureQuick("palette-small", 960, 600);
        }
        Press(AppearanceTabs, "Style");
        Press(ThemeChoices, "Crimson");
        Check(paint.Glow is null && SceneLight == 13 && GlassDensity == 82, "isolate presets");
        Check(themeThumbs[GameConsoleTheme.Violet].Last?.Tint == ConsoleColor("#AC33CC") &&
            themeThumbs[GameConsoleTheme.Crimson].Last?.Tint != ConsoleColor("#AC33CC"), "inactive customized preview");
        if (capture) await CaptureQuick("custom-themes", 1280, 720);
        Press(ThemeChoices, "Violet");
        Check(paint.Glow == "#AC33CC" && SceneLight == 5 && GlassDensity == 93, "restore draft");
        Press(AppearanceTabs, "Colors");
        Press(ColorParts, "Control");
        ConsoleAccentHex.Text = "#FFFFFF";
        Check(PartHex(PaintPart.Control) == "#FFFFFF" && OrbitPalette.Contrast(BrushColor("Text"), BrushColor("Control")) >= 4.5,
            "contrast with a bright custom button");
        ResetPaintPart(this, e);
        SaveAppearance(this, e);
        Check(Catalog.Load().GameConsolePaints?["Violet"] == paint, "round trip");
        ToggleAppearance(this, e);
        ResetThemePaint(this, e);
        CancelAppearance(this, e);
        Check(paint.Glow == "#AC33CC" && SceneLight == 5, "cancel reset");
        ToggleAppearance(this, e);
        Check(themeThumbs[GameConsoleTheme.Violet].Last?.Tint == ConsoleColor("#AC33CC"), "restore gallery on cancel");
        ResetAppearance(this, e);
        Check(theme == GameConsoleTheme.Violet && paint.Glow == "#AC33CC" && paint.Light == null, "layout reset keeps colors");
        ResetThemePaint(this, e);
        Press(ThemeChoices, "Aurora");
        SaveAppearance(this, e);
        Check(Catalog.Load().GameConsolePaints == null, "remove empty presets");
        Check(new GameConsolePaint(Glow:"<bad>", Density:-42, Light:190).Normalize() is
            { Glow: null, Density: 25, Light: 100 }, "sanitize");
        Width = 1280;
        Height = 720;
        UpdateLayout();
        Console.WriteLine("Themes: 6 presets, 9 colors, HEX, independent glass, persistence, reset and rollback passed.");
    }

    async Task CaptureQuick(string file, int width, int height)
    {
        Width = width;
        Height = height;
        UpdateLayout();
        await IconLoader.DrainPreview();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        UpdateLayout();
        var content = (FrameworkElement)Content;
        Content = null;
        var scene = new Border { Background = Background, Child = content };
        foreach (System.Collections.DictionaryEntry entry in Resources) scene.Resources[entry.Key] = entry.Value;
        System.Windows.Documents.TextElement.SetForeground(scene, Foreground);
        System.Windows.Documents.TextElement.SetFontFamily(scene, FontFamily);
        var size = new Size(width, height);
        scene.Measure(size);
        scene.Arrange(new Rect(size));
        scene.UpdateLayout();
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(scene);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var target = File.Create(file + ".png");
        png.Save(target);
        scene.Child = null;
        Content = content;
    }
}
