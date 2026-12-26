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
            GameConsoleTheme = GameConsoleTheme.Crimson,
            GameConsoleAppearance = new(Backdrop: GameConsoleBackdrop.Liquid, Glow: 85),
            ContinuousMonitoring = false, CallNotifications = false, UseWindowsAccent = false
        };
        var fixture = new GameConsoleWindow(0, config, (_, _) => throw new Exception("Unexpected launch"),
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
            await fixture.ExerciseCovers();
        }
        finally { fixture.Close(); }
    }

    async Task ExerciseCovers()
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
        await CaptureQuick("ruby-compact", 960, 600);
        await CaptureQuick("ruby-wide", 2560, 1080);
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
