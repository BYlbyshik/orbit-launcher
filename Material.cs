using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Data;

namespace Orbit;

static class Material
{
    static string? cachedPath;
    static BitmapSource? cachedImage;

    public static BitmapSource LoadImage(string path)
    {
        if (cachedPath == path && cachedImage is not null) return cachedImage;
        using var stream = path == "Orbit.Satin.png"
            ? typeof(Material).Assembly.GetManifestResourceStream(path) ?? throw new FileNotFoundException(path)
            : File.OpenRead(path);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 1600;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        cachedPath = path;
        return cachedImage = image;
    }

    static GradientStop ThemedStop(ThemeTone tone, Color fallback, double offset)
    {
        var brush = OrbitPalette.Chrome(tone, fallback);
        var stop = new GradientStop(brush.Color, offset);
        BindingOperations.SetBinding(stop, GradientStop.ColorProperty,
            new Binding(nameof(SolidColorBrush.Color)) { Source = brush });
        return stop;
    }

    public static Brush Edge() => new LinearGradientBrush(new GradientStopCollection
    {
        ThemedStop(ThemeTone.Edge, Color.FromArgb(172, 190, 208, 250), 0),
        ThemedStop(ThemeTone.Edge, Color.FromArgb(65, 140, 157, 202), .37),
        ThemedStop(ThemeTone.Edge, Color.FromArgb(92, 111, 130, 179), 1)
    }, 82);

    public static Brush RubyEdge()
    {
        var edge = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(188, 255, 202, 205), 0), new(Color.FromArgb(84, 255, 43, 69), .21),
            new(Color.FromArgb(55, 243, 181, 185), .72), new(Color.FromArgb(192, 255, 43, 69), 1)
        }, new Point(.12, 0), new Point(.86, 1));
        edge.Freeze();
        return edge;
    }

    public static Border Sheen()
    {
        var light = new RadialGradientBrush
        {
            Center = new Point(.12, 0), GradientOrigin = new Point(.12, 0), RadiusX = .72, RadiusY = .36
        };
        light.GradientStops.Add(ThemedStop(ThemeTone.Glow, Color.FromArgb(48, 166, 189, 255), 0));
        light.GradientStops.Add(ThemedStop(ThemeTone.Glow, Color.FromArgb(0, 255, 255, 255), 1));
        var layer = Visuals.Panel(light, 29);
        layer.IsHitTestVisible = false;
        return layer;
    }

    public static Brush Surface(string? mode, string? custom, string? tint = null)
    {
        if (OrbitPalette.FollowsWindows || OrbitPalette.IsLight || OrbitPalette.UsesDarkPalette && mode is not ("glass" or "custom"))
            return WindowsSurface(mode, custom);

        Color theme = Visuals.ReadThemeColor(tint) ?? Color.FromRgb(32, 38, 63);
        Color Tone(byte alpha, double scale) => Color.FromArgb(alpha,
            (byte)Math.Clamp(theme.R * scale, 0, 130), (byte)Math.Clamp(theme.G * scale, 0, 130),
            (byte)Math.Clamp(theme.B * scale, 0, 130));
        var glass = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0), EndPoint = new Point(1, 1),
            GradientStops = new GradientStopCollection
            {
                new(Tone(245, 1.22), 0),
                new(Tone(238, .95), .54),
                new(Tone(245, .63), 1)
            }
        };
        if (mode == "glass") return glass;
        string path = mode == "custom" && custom is not null
            ? custom : "Orbit.Satin.png";

        BitmapSource artwork;
        try { artwork = LoadImage(path); }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or UnauthorizedAccessException)
        {
            return glass;
        }

        var bounds = new Rect(0, 0, 760, 570);
        var image = new ImageBrush(artwork) { Stretch = Stretch.UniformToFill, Opacity = .84 };
        var veil = new LinearGradientBrush
        {
            StartPoint = new Point(0, .35), EndPoint = new Point(1, .7),
            GradientStops = new GradientStopCollection
            {
                new(Tone(214, .49), 0),
                new(Tone(160, .60), .56),
                new(Tone(83, .78), 1)
            }
        };
        var scene = new DrawingGroup();
        var outline = new RectangleGeometry(bounds);
        scene.Children.Add(new GeometryDrawing(glass, null, outline));
        scene.Children.Add(new GeometryDrawing(image, null, outline));
        scene.Children.Add(new GeometryDrawing(veil, null, outline));
        var brush = new DrawingBrush(scene) { Stretch = Stretch.Fill };
        brush.Freeze();
        return brush;
    }

    static BitmapSource? neutralSatin;

    static Brush WindowsSurface(string? mode, string? custom)
    {
        var glass = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0), EndPoint = new Point(1, 1),
            GradientStops = new GradientStopCollection
            {
                ThemedStop(ThemeTone.Surface, Color.FromArgb(248, 40, 48, 72), 0),
                ThemedStop(ThemeTone.Window, Color.FromArgb(244, 32, 38, 63), .48),
                ThemedStop(ThemeTone.Inset, Color.FromArgb(250, 22, 27, 45), 1)
            }
        };
        if (mode == "glass") return glass;

        BitmapSource artwork;
        bool photo = mode == "custom" && custom is not null;
        try
        {
            if (photo) artwork = LoadImage(custom!);
            else
            {
                if (neutralSatin is null)
                {
                    var neutral = new FormatConvertedBitmap(LoadImage("Orbit.Satin.png"), PixelFormats.Gray8, null, 0);
                    neutral.Freeze();
                    neutralSatin = neutral;
                }
                artwork = neutralSatin;
            }
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or UnauthorizedAccessException)
        { return glass; }

        var image = new ImageBrush(artwork) { Stretch = Stretch.UniformToFill, Opacity = photo ? .22 : .17 };
        var veil = new LinearGradientBrush(new GradientStopCollection
        {
            ThemedStop(ThemeTone.Window, Color.FromArgb(83, 32, 38, 63), 0),
            ThemedStop(ThemeTone.Glow, Color.FromArgb(25, 117, 129, 165), .56),
            ThemedStop(ThemeTone.Inset, Color.FromArgb(71, 22, 27, 45), 1)
        }, 68);

        var bounds = new RectangleGeometry(new Rect(0, 0, 760, 570));
        var scene = new DrawingGroup();
        scene.Children.Add(new GeometryDrawing(glass, null, bounds));
        scene.Children.Add(new GeometryDrawing(image, null, bounds));
        scene.Children.Add(new GeometryDrawing(veil, null, bounds));
        return new DrawingBrush(scene) { Stretch = Stretch.Fill };
    }
}
