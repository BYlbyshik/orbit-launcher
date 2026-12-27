using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    static WeakReference<Task<BitmapSource>>? sharedLiquid;
    Task<BitmapSource>? liquidImage;
    // Both surfaces request this from the same UI dispatcher. Reuse an in-flight
    // job and let the last active surface own the lifetime of the frozen image.
    internal static Task<BitmapSource> LiquidImage()
    {
        if (sharedLiquid != null && sharedLiquid.TryGetTarget(out var existing) && !existing.IsFaulted)
            return existing;
        var job = Task.Run(RenderLiquid);
        sharedLiquid = new(job);
        return job;
    }
    bool LiquidEnabled => GlassEnabled && appearance.Backdrop == GameConsoleBackdrop.Liquid;

    void PaintLiquidGlass()
    {
        if (!LiquidEnabled) { Resources["LiquidSheen"] = Brushes.Transparent; return; }
        Color ruby = ((SolidColorBrush)Resources["ConsoleAccent"]).Color;
        Resources["LiquidSheen"] = Frozen(new LinearGradientBrush(new GradientStopCollection
        {
            new(WithAlpha(Colors.White, 38), 0), new(WithAlpha(Colors.White, 7), .32),
            new(WithAlpha(ruby, 2), .73), new(WithAlpha(ruby, 23), 1)
        }, new Point(.12, 0), new Point(.26, 1)));
        if (!followOrbit && paint.Edge == null)
            Resources["ConsoleGlassEdge"] = Frozen(new LinearGradientBrush(new GradientStopCollection
            {
                new(Color.FromArgb(159, 255, 222, 222), 0), new(WithAlpha(ruby, 62), .23),
                new(Color.FromArgb(39, 242, 205, 206), .59), new(WithAlpha(ruby, 182), 1)
            }, new Point(.1, 0), new Point(.81, 1)));
    }

    // One static refraction map generated off the UI thread on first use.
    // Analytic folds keep the background independent of the desktop and display DPI.
    static BitmapSource RenderLiquid()
    {
        const int width = 1680, height = 960;
        var pixels = new byte[width * height * 4];
        static double Falloff(double x) => 1 / (1 + x * x);
        static byte Channel(double x) => (byte)Math.Clamp(x, 0, 255);
        for (int x = 0; x < width; x++)
        {
            double u = (double)x / width;
            double flow = Math.Cos(5.2 * u + .36);
            double edge = .48 + .36 * flow + .115 * Math.Sin(9 * u + .4);
            double fold = .41 - .37 * Math.Sin(5.6 * u - .13) + .11 * Math.Cos(10 * u);
            double arc = .99 - .61 * Math.Sin(3.9 * u - 1.67);
            double thickness = .032 + .135 * (.5 + .5 * Math.Cos(7 * u - 2));
            double side = Math.Pow(Math.Abs(2 * u - 1), 1.6);
            double brightness = .33 + .59 * side;
            for (int y = 0, i = 4 * x; y < height; y++, i += width * 4)
            {
                double v = (double)y / height;
                double d = (v - edge) / thickness, f = v - fold, a = v - arc;
                // Broad reflected red light, a dark inner bevel and fine white caustics.
                double glow = Falloff(3.9 * d) + .36 * Falloff(d + 1.6) + .5 * Falloff(7 * f);
                double red = 1.12 * Falloff((d + .27) * 2.8) + .42 * Falloff((d - 1) * 5.2);
                red += .78 * Falloff(23 * (f - .04)) + .61 * Falloff(17 * (a + .04));
                double rim = Falloff(580 * (v - edge)) + .44 * Falloff(260 * (f + .01)) +
                    .72 * Falloff(390 * a) + .24 * Falloff(810 * (v - edge - .93 * thickness));
                double black = (.88 - .71 * Falloff(19 * (f + .105))) * (1 - .84 * Falloff(5.8 * (d - .49)));
                double energy = brightness * black * (red + glow * .39);
                double shine = brightness * (rim + .14 * Falloff(12 * (d + .16)));
                double grain = ((unchecked((uint)(i * 1103515245 + y * 12345)) >> 28) - 7.5) * .17;
                pixels[i] = Channel(12 + energy * 34 + shine * 172 + grain);
                pixels[i + 1] = Channel(4 + energy * 6 + shine * 150 + grain);
                pixels[i + 2] = Channel(9 + energy * 223 + shine * 229 + grain);
                pixels[i + 3] = 255;
            }
        }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        image.Freeze();
        return image;
    }

    void HighlightLiquid(object sender, RoutedEventArgs e) => LiquidPulse(sender, false);
    void PressLiquid(object sender, RoutedEventArgs e) => LiquidPulse(sender, true);

    void LiquidPulse(object sender, bool press)
    {
        if (!GlassEnabled || !ConsoleMotion || !IsConsoleForeground || sender is not Button button ||
            !button.IsEnabled || button.Template?.FindName("Glint", button) is not Border gleam) return;
        Color tint = ((SolidColorBrush)Resources["ConsoleAccent"]).Color;
        var source = new RadialGradientBrush(new GradientStopCollection
        {
            new(WithAlpha(Blend(tint, Colors.White, .85), 118), 0), new(WithAlpha(tint, 87), .35),
            new(WithAlpha(tint, 0), 1)
        }) { RadiusX = press ? .9 : .61, RadiusY = press ? 1.6 : 1.18 };
        transitions.Finish(gleam);
        gleam.Background = source;
        transitions.Start(gleam, press ? 295 : 510, left =>
        {
            double t = 1 - left;
            var center = press ? new Point(.5, .57) : new Point(-.25 + 1.46 * t, .15 + .35 * t);
            source.Center = source.GradientOrigin = center;
            gleam.Opacity = press ? left : Math.Sin(t * Math.PI) * .82;
        }, quadratic: true, completed: () => { gleam.Background = null; gleam.Opacity = 0; });
    }
}
