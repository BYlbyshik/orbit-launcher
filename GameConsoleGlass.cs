using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    bool GlassEnabled => appearance.Backdrop != GameConsoleBackdrop.Matte && !SystemParameters.HighContrast;
    GameConsoleAppearance SavedConsoleAppearance() =>
        (settings.GameConsoleAppearance ?? new(Backdrop: GameConsoleBackdrop.Silk)).Normalize();

    CancellationTokenSource? sceneRequest;
    GameConsoleBackdrop? sceneChoice;
    BitmapSource? sceneCover, silk, wallpaper;
    readonly Dictionary<string, BitmapSource> quickCovers = new(StringComparer.Ordinal);
    int sceneRevision;

    void SelectScene(object sender, RoutedEventArgs e)
    {
        if (!appearanceOpen || sender is not Button { Tag: string tag } ||
            !Enum.TryParse<GameConsoleBackdrop>(tag, out var mode)) return;
        if (mode == GameConsoleBackdrop.Desktop) { wallpaper = null; sceneChoice = null; }
        appearance = appearance with { Backdrop = mode };
        if (mode == GameConsoleBackdrop.Liquid && theme != GameConsoleTheme.Crimson)
        {
            StashConsolePaint();
            theme = GameConsoleTheme.Crimson;
            UsePaint(paints.GetValueOrDefault(theme.ToString()) ?? new());
            return;
        }
        SyncAppearanceEditor();
        ApplyTheme(animate: true);
    }

    void PaintScene(Color back)
    {
        SceneLayer.Visibility = GlassEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (GlassEnabled)
        {
            byte Shade(double weight) => (byte)Math.Round(255 * (1 - SceneLight / 100d * weight));
            SceneTint.Background = Frozen(new LinearGradientBrush(new GradientStopCollection
            {
                new(WithAlpha(back, Shade(.57)), 0), new(WithAlpha(back, Shade(1)), .40), new(WithAlpha(back, Shade(.52)), 1)
            }, new Point(.5, 0), new Point(.5, 1)));
            var rim = ((SolidColorBrush)Resources["ConsoleGlow"]).Color;
            Resources["ConsoleGlassEdge"] = paint.Edge != null ? FindResource("ConsoleEdge") :
                Frozen(new LinearGradientBrush(new GradientStopCollection
            {
                new(WithAlpha(Blend(rim, Colors.White, DeepTheme ? .32 : .9), 119), 0),
                new(WithAlpha(Blend(rim, Colors.White, .68), 35), .49), new(WithAlpha(Blend(rim, Colors.White, .48), 74), 1)
            }, new Point(.2, 0), new Point(.72, 1)));
        }
        else Resources["ConsoleGlassEdge"] = FindResource("ConsoleEdge");
        PaintLiquidGlass();
        UpdateScene();
    }

    void StopScene()
    {
        sceneRequest?.Cancel();
        sceneRequest = null;
        sceneRevision++;
        sceneChoice = null;
        sceneCover = null;
        wallpaper = silk = null;
        transitions.Finish(SceneArtwork);
        ScenePrevious.Background = SceneArtwork.Background = null;
    }

    // No continuous blur or desktop captures. Prepare an immutable, small backdrop
    // only when the user changes the source or settles on a different game.
    async void UpdateScene()
    {
        if (closed || libraryPaused) return;
        if (!GlassEnabled)
        {
            if (sceneChoice is not null) StopScene();
            return;
        }
        var mode = appearance.Backdrop;
        var cover = mode == GameConsoleBackdrop.Game
            ? QuickOpen && lensEntry != null ? quickCovers.GetValueOrDefault(lensEntry.Key) : heroBitmap
            : null;
        if (sceneChoice == mode && ReferenceEquals(sceneCover, cover)) return;
        sceneChoice = mode;
        sceneCover = cover;
        sceneRequest?.Cancel();
        using var request = new CancellationTokenSource();
        sceneRequest = request;
        int revision = ++sceneRevision;
        try
        {
            var token = request.Token;
            if (mode == GameConsoleBackdrop.Game && SceneArtwork.Background != null)
                await Task.Delay(130, token);
            BitmapSource? bitmap = null;
            if (cover is { IsFrozen: true })
                bitmap = await Task.Run(() => SoftenCover(cover), token);
            if (mode == GameConsoleBackdrop.Desktop)
            {
                bitmap = wallpaper ?? await Task.Run(() => ReadSceneImage(true), token);
                if (token.IsCancellationRequested) return;
                wallpaper = bitmap;
            }
            if (mode == GameConsoleBackdrop.Liquid)
            {
                bitmap = await (liquidImage ??= LiquidImage());
                if (token.IsCancellationRequested) return;
            }
            if (bitmap == null)
            {
                bitmap = silk ?? await Task.Run(() => ReadSceneImage(false), token);
                if (token.IsCancellationRequested) return;
                silk = bitmap;
            }
            if (closed || token.IsCancellationRequested || bitmap is null || revision != sceneRevision) return;
            if (SceneArtwork.Background is ImageBrush current && ReferenceEquals(current.ImageSource, bitmap)) return;

            var previous = SceneArtwork.Background;
            transitions.Finish(SceneArtwork);
            ScenePrevious.Background = null;
            SceneArtwork.Background = Frozen(new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill });
            if (appearance.AccentSource == GameConsoleAccent.Scene)
            {
                if (coverAccents.TryGetValue(bitmap, out _)) ApplyTheme(animate: true);
                else ReadImageAccent();
            }
            if (ConsoleMotion && IsConsoleForeground && previous != null)
            {
                ScenePrevious.Background = previous;
                transitions.Fade(SceneArtwork, 0, 260, () =>
                {
                    if (ReferenceEquals(ScenePrevious.Background, previous)) ScenePrevious.Background = null;
                });
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (sceneRequest == request) sceneRequest = null;
        }
    }

    Task<BitmapSource?>? launcherArt;

    async void ShowLauncherArt(GameConsoleEntry entry)
    {
        var bitmap = await (launcherArt ??= Task.Run(() => ReadSceneImage(false, "Orbit.Gateway.png")));
        if (closed || bitmap == null || !ReferenceEquals(entry, Library.SelectedItem)) return;
        if (libraryPaused) { heroPending = true; return; }
        HeroArtwork.Background = Frozen(new ImageBrush(bitmap)
        {
            Stretch = Stretch.UniformToFill, AlignmentX = AlignmentX.Right, AlignmentY = AlignmentY.Center
        });
        SetHeroBitmap(bitmap);
        if (IsConsoleForeground && ConsoleMotion)
            transitions.Fade(HeroArtwork, .70, 150);
    }

    static BitmapSource? ReadSceneImage(bool desktop, string bundled = "Orbit.Satin.png")
    {
        try
        {
            using var stream = desktop
                ? File.OpenRead(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "Microsoft", "Windows", "Themes", "TranscodedWallpaper"))
                : typeof(GameConsoleWindow).Assembly.GetManifestResourceStream(bundled);
            if (stream == null || stream.Length is <= 0 or > 48 * 1024 * 1024) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = desktop ? 320 : 1440;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or
            InvalidOperationException or ArgumentException or FormatException or System.Runtime.InteropServices.COMException)
        { return null; }
    }

    static BitmapSource? SoftenCover(BitmapSource cover)
    {
        try
        {
            double ratio = Math.Min(1, 48d / Math.Max(cover.PixelWidth, cover.PixelHeight));
            var reduced = new TransformedBitmap(cover, new ScaleTransform(ratio, ratio));
            reduced.Freeze();
            return reduced;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or
            System.Runtime.InteropServices.COMException) { return null; }
    }
}
