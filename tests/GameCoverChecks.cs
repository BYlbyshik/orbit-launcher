using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    internal static async Task CheckCoverTransitions()
    {
        var config = new Preferences
        {
            GameFollowTheme = false, GameConsoleTheme = GameConsoleTheme.Crimson,
            GameConsoleAppearance = new(Backdrop: GameConsoleBackdrop.Liquid, Glow: 85),
            ContinuousMonitoring = false, CallNotifications = false, UseWindowsAccent = false
        };
        int launches = 0;
        var delayed = new TaskCompletionSource<MobileLaunchOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new GameConsoleWindow(0, config, (_, _) => ++launches switch
            {
                1 => delayed.Task,
                2 => Task.FromResult(MobileLaunchOutcome.Accepted),
                _ => throw new Exception("Unexpected duplicate launch")
            },
            _ => { }, () => { }, () => { }, new AuraMusicBridge(Directory.CreateDirectory("fixture-player").FullName),
            new AppAudioSession(() => null))
        {
            ShowInTaskbar = false, ShowActivated = false, IsHitTestVisible = false, Opacity = 0
        };
        try
        {
            fixture.Show();
            fixture.Width = 1440;
            fixture.Height = 810;
            fixture.UpdateLayout();
            fixture.CheckForeground(true);
            fixture.controller.Stop();
            await fixture.ExerciseCovers(delayed);
            await fixture.ExerciseThemeLink();
        }
        finally { fixture.Close(); }
    }

    async Task ExerciseThemeLink()
    {
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Shared theme: " + step);
        }
        static void Press(System.Windows.Controls.Button button) =>
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        Color BrushColor(string name) => ((SolidColorBrush)Resources["Console" + name]).Color;
        int commits = 0;
        AppearanceCommitted += () => commits++;

        // Reuse the hidden cover fixture. Clear only the presentation profile, without
        // replacing its injected controller, synthetic audio or file-backed test art.
        settings.GameFollowTheme = new Preferences().GameFollowTheme;
        settings.GameConsoleAppearance = null;
        settings.GameConsolePaints = new() { ["Crimson"] = new(Back: "#180910", Glow: "#AB1223") };
        ReloadSavedAppearance();
        Width = 3440;
        Height = 1440;
        UpdateLayout();
        FitLayout();
        UpdateLayout();
        await GameConsoleChecks.Until(() => quickQuery == null && quickCards.Count >= 4);
        Check(followOrbit && appearance.FullWidth && ConsoleShell.Margin.Left < 100 &&
            QuickLayer.ActualWidth > 3000 && QuickGrid.Columns > 6, "fresh ultrawide layout");
        var card = quickCards[0];
        var light = Color.FromRgb(13, 118, 163);
        var dark = Color.FromRgb(184, 141, 244);
        gameIsland = new GameIsland(this, 0, "Test", appearance, null, false);
        OrbitPalette.Apply(light, true, light, animate: false);
        Check(BrushColor("Back") == OrbitPalette.Chrome(ThemeTone.Window, "#0F131C").Color &&
            BrushColor("Accent") == OrbitPalette.Accent.Color && !ConsoleMotion && !transitions.Running &&
            OrbitPalette.Contrast(BrushColor("Text"), BrushColor("Editor")) >= 4.5, "light palette and motion");
        Check(quickCards[0] == card && ((SolidColorBrush)gameIsland.Resources["ConsoleText"]).Color == BrushColor("Text"),
            "island recolored without rebuilding cards");
        gameIsland.Close();
        gameIsland = null;
        Press(QuickThemeButton);
        Check(appearanceOpen && !QuickOpen && ThemeChoices.Visibility == Visibility.Collapsed, "settings from quick launch");
        Press(SeparateThemeButton);
        Check(ThemeChoices.Visibility == Visibility.Visible && !followOrbit && settings.GameFollowTheme &&
            BrushColor("Back") == ConsoleColor("#180910"), "manual preview preserves previous colors");
        OrbitPalette.Apply(dark, false, dark, animate: false);
        Check(BrushColor("Back") == ConsoleColor("#180910"), "preview insulated from changes");
        CancelAppearance(this, new RoutedEventArgs());
        Check(QuickOpen && commits == 0 && followOrbit && BrushColor("Accent") == dark &&
            BrushColor("Back") == OrbitPalette.Chrome(ThemeTone.Window, "#0F131C").Color, "cancel restores current Orbit theme");
        Press(QuickThemeButton);
        Press(SeparateThemeButton);
        ToggleBoardSize(this, new RoutedEventArgs());
        Press(AppearanceSaveButton);
        Check(commits == 1 && !settings.GameFollowTheme && !appearance.FullWidth && ConsoleShell.Margin.Left > 500 &&
            settings.GameConsolePaints?["Crimson"].Glow == "#AB1223", "manual theme and centered layout persisted");
        OrbitPalette.Apply(light, true, light);
        Check(BrushColor("Back") == ConsoleColor("#180910"), "manual theme independent");
        Press(QuickThemeButton);
        Press(OrbitThemeButton);
        Press(AppearanceSaveButton);
        Check(commits == 2 && settings.GameFollowTheme && BrushColor("Accent") == light &&
            settings.GameConsolePaints?["Crimson"].Back == "#180910" &&
            settings.GameConsoleAppearance is { FullWidth: false }, "link keeps custom colors and explicit centering");
        CloseQuick(false);
        await CaptureQuick("light-library", 1366, 768);
        OrbitPalette.Apply(dark, false, dark, animate: false);
        ToggleAppearance(this, new RoutedEventArgs());
        await CaptureQuick("violet-settings", 1920, 1080);
        CancelAppearance(this, new RoutedEventArgs());
        Console.WriteLine("Shared theme: ultrawide, quick launch, island, reduced motion, preview/cancel and manual colors passed.");
    }

    async Task ExerciseCovers(TaskCompletionSource<MobileLaunchOutcome> delayed)
    {
        static void Check(bool value, string step)
        {
            if (!value) throw new InvalidOperationException("Cover: " + step);
        }

        GameConsoleEntry Game(int index, string title, bool missing = false)
        {
            string path = Path.GetFullPath("landscape-" + index + ".png");
            if (!missing)
            {
                var scene = new DrawingVisual();
                using (var draw = scene.RenderOpen())
                    draw.DrawRectangle(QuickLandscape((uint)index, Colors.Crimson, Color.FromRgb(10, 5, 14)),
                        null, new Rect(0, 0, 960, 540));
                var bitmap = new RenderTargetBitmap(960, 540, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(scene);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(path);
                encoder.Save(output);
            }
            var item = new Item(title, "fixture:planet-" + index, path);
            return new(item.Target, title, "Библиотека игр", GameConsoleKind.Steam, item);
        }

        var games = new[] { Game(1, "Красная орбита"), Game(2, "Край облаков"), Game(7, "Маяк"),
            Game(8, "Полярная ночь", true), Game(4, "Глубина"), Game(5, "Рассвет") };
        SetEntries(games);
        UpdateLayout();
        await IconLoader.DrainPreview();
        await GameConsoleChecks.Until(() => sceneRequest == null && !transitions.Running);
        Check(heroBitmap != null && !heroPending && !pendingThumbnails.Any(), "first art and missing thumbnail");
        var first = heroBitmap;
        Library.SelectedIndex = 1;
        Check(HeroTitle.Text == games[1].Name && heroPending, "synchronous text and pending disk read");
        if (CanMoveHero) Check(heroBitmap == first && HeroArtwork.Background != null, "flash on cold read");
        await IconLoader.DrainPreview();
        Check(heroBitmap != null && heroBitmap != first && !heroPending, "second cover");
        var second = heroBitmap;
        await GameConsoleChecks.Until(() => !transitions.Running);
        Library.SelectedIndex = 0;
        if (CanMoveHero)
        {
            Check(HeroPrevious.Background is ImageBrush old && old.ImageSource == second &&
                HeroArtwork.Background is ImageBrush next && next.ImageSource == first, "two-layer fade");
            Check(HeroReflection.Background != null && HeroCaption.Opacity < 1, "ruby sweep");
        }
        for (int i = 0; i < 50; i++) Library.SelectedIndex = (i + 1) % 2;
        Library.SelectedIndex = 2;
        Library.SelectedIndex = 1;
        await IconLoader.DrainPreview();
        Check(heroBitmap == second && HeroTitle.Text == games[1].Name, "stale response changed the selection");
        Library.SelectedIndex = 0;
        CheckForeground(false);
        Check(!transitions.Running && HeroPrevious.Background == null && HeroReflection.Background == null &&
            HeroCaption.Opacity == 1 && HeroArtwork.Opacity == 1 && heroBitmap == first, "paused with stale state");
        CheckForeground(true);
        controller.Stop();
        Library.SelectedIndex = 3;
        await IconLoader.DrainPreview();
        Check(heroBitmap == null && HeroArtwork.Background == null && !heroPending, "failed artwork did not settle");
        Library.SelectedIndex = 0;
        await GameConsoleChecks.Until(() => !transitions.Running);
        var saved = appearance;
        appearance = saved with { Motion = false };
        Library.SelectedIndex = 1;
        Library.SelectedIndex = 3;
        Check(!heroPending && heroBitmap == null && !transitions.Running && HeroPrevious.Background == null &&
            HeroReflection.Background == null && HeroCaption.Opacity == 1, "cached miss or reduced motion");
        appearance = saved;
        Library.SelectedIndex = 0;
        await GameConsoleChecks.Until(() => !transitions.Running);
        await CaptureQuick("ruby-library", 1440, 810);
        var game = games[0];
        UpdateLayout();
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        static System.Windows.Controls.Button? RowAction(DependencyObject node)
        {
            if (node is System.Windows.Controls.Button { Name: "RowPlay", IsVisible: true } button) return button;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                if (RowAction(VisualTreeHelper.GetChild(node, i)) is { } child) return child;
            return null;
        }
        var action = RowAction(Library) ?? throw new InvalidOperationException("Selected game has no row action");
        Check(ReferenceEquals(action.DataContext, game) && Equals(action.ToolTip, PlayButton.Content) &&
            action.IsEnabled, "row action and selection disagree");
        var dispatch = StartEntryAsync(game, null);
        Check(!dispatch.IsCompleted && WindowState == WindowState.Normal && !PlayButton.IsEnabled && !action.IsEnabled &&
            Equals(PlayButton.Content, "Запуск…") && !libraryPaused, "console hidden before shell acknowledgement");
        Check(await StartEntryAsync(game, null) == MobileLaunchOutcome.Busy, "duplicate while starting");
        delayed.SetResult(MobileLaunchOutcome.Unavailable);
        Check(await dispatch == MobileLaunchOutcome.Unavailable && PlayButton.IsEnabled &&
            Equals(PlayButton.Content, "Повторить") && HeroDetail.Text.Contains("Не удалось") &&
            WindowState == WindowState.Normal && ReferenceEquals(Library.SelectedItem, game), "failure did not leave a retryable selection");
        Check(await StartEntryAsync(game, null) == MobileLaunchOutcome.Accepted &&
            launchIssue is null && WindowState == WindowState.Normal, "shell acknowledgement alone minimized Orbit");
        SetGameRun(null, false, false, game, game.Key);
        Check(!PlayButton.IsEnabled && LaunchPending(game) && HeroDetail.Text.Contains("Ждём"), "waiting for game window");
        await GameConsoleChecks.Until(() => !transitions.Running);
        await CaptureQuick("ruby-launch", 1440, 810);
        SetGameRun(null, false, false);
        Console.WriteLine("Launch: delayed response, duplicate, retry, pending foreground and visible console passed.");
        await CaptureQuick("ruby-compact", 960, 600);
        await CaptureQuick("ruby-wide", 2560, 1080);
        appearance = appearance with { FullWidth = true };
        FitLayout();
        await CaptureQuick("ruby-ultrawide", 3440, 1440);
        Check(ConsoleShell.ActualWidth > 3000 && LibraryCard.IsVisible && HeroCard.IsVisible,
            "ultrawide library was forced back to centered mode");
        OpenQuick(null);
        await GameConsoleChecks.Until(() => quickQuery == null && quickCards.Count >= 4);
        // Measuring the new stage can replace the grid after the initial batch was queued.
        // Wait for that grid's subscribers as well, including negative icon cache hits.
        UpdateLayout();
        await IconLoader.DrainPreview();
        await GameConsoleChecks.Until(() => quickQuery == null && quickCards.Count >= 4 &&
            outstandingQuickIcons == 0);
        Check(outstandingQuickIcons == 0, "missing tile counted as a pending disk read");
        var firstCard = quickCards[0];
        CheckForeground(false);
        CheckForeground(true);
        Check(quickQuery == null && quickCards[0] == firstCard, "rebuilt completed quick grid on resume");
        Console.WriteLine("Covers: cold read, cache hit, 50 rapid changes, stale reply, interruption, reduced motion and missing tiles passed.");
    }
}
