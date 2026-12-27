using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    // Frozen brushes are shared between the hero, lists and widgets. The art
    // remains a pair of existing image layers. No live backdrop capture or blur.
    void PaintShowcase(Color back, Color panel, Color control, Color accent, Color text, Color muted,
        Color hover, Color ink)
    {
        bool light = OrbitPalette.Contrast(Colors.Black, panel) > OrbitPalette.Contrast(Colors.White, panel);
        bool glass = GlassEnabled;
        static LinearGradientBrush Surface(params GradientStop[] stops) =>
            Frozen(new LinearGradientBrush(new GradientStopCollection(stops), new Point(0, 0), new Point(.85, 1)));
        Color Tint(Color original, Color highlight, double weight) =>
            WithAlpha(Blend(original, highlight, glass ? weight : 0), original.A);
        Color rim = light ? Colors.Black : Colors.White;
        Resources["ConsoleDockSurface"] = Surface(
            new(Tint(panel, rim, light ? .018 : .074), 0), new(panel, .36),
            new(Tint(panel, accent, .042), 1));
        Resources["ConsoleRowSurface"] = Surface(
            new(Tint(control, rim, light ? .012 : .04), 0),
            new(Tint(control, panel, .45), 1));
        Resources["ConsoleRowSelected"] = Surface(
            new(Tint(hover, accent, .10), 0), new(hover, .46),
            new(Tint(hover, panel, .52), 1));
        Resources["ConsoleRowEdge"] = glass && (followOrbit || paint.Edge == null)
            ? Surface(new(WithAlpha(rim, light ? (byte)31 : (byte)49), 0), new(WithAlpha(rim, 12), .6),
                new(WithAlpha(rim, 22), 1))
            : Resources["ConsoleEdge"];
        var highlight = Tint(accent, Colors.White, ink == Colors.White ? .04 : .27);
        if (OrbitPalette.Contrast(ink, highlight) < 4.5) highlight = accent;
        Resources["ConsoleLaunchFill"] = Surface(new(highlight, 0), new(accent, .66),
            new(Tint(accent, ink == Colors.White ? Colors.Black : Colors.White, .055), 1));
        Resources["ConsolePlayRim"] = Surface(new(WithAlpha(Colors.White, 164), 0),
            new(WithAlpha(Colors.White, 26), .52), new(WithAlpha(Colors.White, 79), 1));
        // The hero needs a solid baseline independent of a cover's luminance.
        // Leave the upper area clear, especially when using a light Orbit palette.
        Color shade = OrbitPalette.Contrast(back, text) >= 4.5 ? back : WithAlpha(panel, 255);
        Resources["ConsoleHeroForeground"] = Frozen(new SolidColorBrush(text));
        Resources["ConsoleHeroSecondary"] = Frozen(new SolidColorBrush(Blend(muted, text, .56)));
        Resources["ConsoleHeroWash"] = Frozen(new LinearGradientBrush(new GradientStopCollection
        {
            new(WithAlpha(shade, 0), .02), new(WithAlpha(shade, 12), .30),
            new(WithAlpha(shade, light ? (byte)141 : (byte)115), .59),
            new(WithAlpha(shade, 222), .80), new(WithAlpha(shade, 249), 1)
        }, new Point(.62, .05), new Point(.42, 1)));
    }

    void PaintLibrarySelection(GameConsoleKind kind, int count)
    {
        LibraryCount.Text = count.ToString();
        foreach (var (button, tab) in new[] { (SteamButton, GameConsoleKind.Steam), (AppsButton, GameConsoleKind.Apps), (PacksButton, GameConsoleKind.Packs) })
        {
            bool selected = tab == kind;
            if (selected) button.SetResourceReference(BackgroundProperty, "ConsoleLaunchFill");
            else button.Background = Brushes.Transparent;
            button.SetResourceReference(ForegroundProperty, selected ? "ConsoleInk" : "ConsoleMuted");
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, selected ? "Выбрано" : "");
        }
    }

    void HighlightLibraryRow(object sender, RoutedEventArgs e)
    {
        if (!CanMoveHero || !GlassEnabled || libraryPaused || sender is not ListBoxItem { IsLoaded: true } row ||
            row.Template?.FindName("Glint", row) is not Border gleam) return;
        transitions.Start(gleam, 215, left => gleam.Opacity = .18 * left, quadratic: true);
    }

    void BrowseHero(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || Library.Items.Count < 2 || !LibraryCard.IsVisible ||
            libraryPaused || resumingGame || launching) return;
        int next = (Library.SelectedIndex + Library.Items.Count + (Equals(button.Tag, "-1") ? -1 : 1)) % Library.Items.Count;
        Library.SelectedIndex = next;
        Library.ScrollIntoView(Library.Items[next]);
    }

    void ClearLibraryFilter(object sender, RoutedEventArgs e)
    {
        LibrarySearch.Clear();
        LibrarySearch.Focus();
    }

    // WPF scales each radius independently if it exceeds half a side, turning
    // long buttons into ovals. Measure the actual pill, including text scaling.
    void FitCapsule(object sender, SizeChangedEventArgs e)
    {
        var border = (Border)sender;
        double radius = Math.Min(e.NewSize.Width, e.NewSize.Height) * .5;
        if (border.CornerRadius.TopLeft != radius) border.CornerRadius = new CornerRadius(radius);
    }

    // On wide monitors, keep transport, volume and queue close to the track.
    // Retain both original controls (including focus, audio and meter bindings)
    // while moving between the regular dashboard and the quick launcher.
    double ArrangeShowcaseFooter(double width)
    {
        bool joined = width >= 1560 && !QuickWidgetsActive && !metersHidden &&
            MusicBar.Parent == ConsoleShell && MusicBar.Visibility == Visibility.Visible;
        double playerWidth = joined ? Math.Clamp(Math.Floor(width * .36), 720, 1160) : double.NaN;
        double playerHeight = joined ? (double)Resources["ConsoleMeterHeight"] : double.NaN;
        double gap = joined ? playerWidth + 12 : 0;
        int row = joined ? 3 : 2;
        if (Grid.GetRow(MusicBar) != row) Grid.SetRow(MusicBar, row);
        MusicBar.HorizontalAlignment = joined ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        MusicBar.VerticalAlignment = joined ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        if (!MusicBar.Width.Equals(playerWidth)) MusicBar.Width = playerWidth;
        if (!MusicBar.Height.Equals(playerHeight)) MusicBar.Height = playerHeight;
        if (MetricsStrip.Margin.Left != gap) MetricsStrip.Margin = new Thickness(gap, 0, 0, 0);
        return width - gap;
    }

    void FitLibraryArtwork()
    {
        if (televisionShelf || consoleTextScale <= 0) return;
        double width = Library.ActualWidth, height = Library.ActualHeight;
        if (width <= 0 || height <= 0) return;
        // Keep six covers visible in roomy libraries without changing row
        // heights when filtering a list or switching to a smaller category.
        const int spacing = 6;
        double available = Math.Max(0, Math.Floor(height) - 4);
        double minimum = Math.Max(39, Math.Ceiling(39 * consoleTextScale));
        double rows = Math.Clamp(Math.Floor(available / (minimum + spacing)), 1, 6);
        double size = Math.Clamp(Math.Floor(available / rows) - spacing, minimum, 172);
        double targetWidth = Math.Min(width * .32, Math.Max(64, (size - 10) * 1.92));
        bool details = size >= 59 * consoleTextScale;
        // Keep geometry local to the list. Resizing should not invalidate the
        // whole window, and a detached preview must use its own viewport.
        var sizes = Library.Resources;
        void Set(string key, object value)
        {
            if (!Equals(sizes[key], value)) sizes[key] = value;
        }
        Set("ConsoleLibraryName", Math.Round((details ? width > 750 ? 21 : 18 : 16) * consoleTextScale, 1));
        Set("ConsoleLibraryDetail", details ? Visibility.Visible : Visibility.Collapsed);
        Set("ConsoleLibraryRowHeight", size);
        Set("ConsoleThumbHeight", size - 10);
        Set("ConsoleThumbWidth", Math.Floor(targetWidth));
        Set("ConsoleThumbAction", Math.Round(Math.Clamp(size * .57, 28, 54)));
    }
}
