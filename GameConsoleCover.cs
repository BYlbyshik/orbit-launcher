using System;
using System.Windows;
using System.Windows.Media;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    (Color Back, Color Tint, Color Accent)? coverPalette;

    // A single frozen vector drawing per palette, reused across all missing covers.
    // No bitmap downloads, per-frame rendering loop or per-title art cache.
    void SetDefaultCover(Color back, Color tint, Color accent)
    {
        if (!GlassEnabled)
        {
            coverPalette = null;
            Resources["ConsoleDefaultCover"] = Resources["ConsoleHero"];
            return;
        }
        if (coverPalette == (back, tint, accent)) return;
        coverPalette = (back, tint, accent);
        var bounds = new Rect(0, 0, 1440, 768);
        var planet = new Point(1014, 321);
        const double radius = 226;
        var light = Blend(accent, Colors.White, .78);
        var mid = Blend(tint, accent, .53);
        var shadow = Blend(back, Colors.Black, .60);
        var sky = new DrawingGroup { ClipGeometry = new RectangleGeometry(bounds) };

        static RadialGradientBrush Radial(params GradientStop[] stops) => new(new GradientStopCollection(stops))
        {
            Center = new Point(.5, .5), GradientOrigin = new Point(.5, .5), RadiusX = .5, RadiusY = .5
        };
        static SolidColorBrush Ink(Color c, byte alpha) => new(WithAlpha(c, alpha));

        using (var dc = sky.Open())
        {
            dc.DrawRectangle(new LinearGradientBrush(Blend(back, tint, .28), shadow, 48), null, bounds);
            dc.DrawEllipse(Radial(new(mid, 0), new(WithAlpha(mid, 116), .48), new(WithAlpha(tint, 0), 1)),
                null, new Point(950, 270), 840, 620);
            // Small, fixed star field. Leave the lower left quiet for two-line titles.
            var stars = new StreamGeometry();
            using (var pen = stars.Open())
            {
                var random = new Random(41);
                for (int i = 0; i < 145; ++i)
                {
                    double x = random.NextDouble() * bounds.Width, y = random.NextDouble() * bounds.Height;
                    double r = .5 + random.NextDouble() * 1.24;
                    pen.BeginFigure(new Point(x - r, y), true, true);
                    pen.LineTo(new Point(x, y - r), false, false);
                    pen.LineTo(new Point(x + r, y), false, false);
                    pen.LineTo(new Point(x, y + r), false, false);
                }
            }
            dc.DrawGeometry(Ink(light, 156), null, stars);
            dc.DrawEllipse(Radial(new(WithAlpha(accent, 0), 0), new(accent, .51),
                new(WithAlpha(accent, 72), .68), new(WithAlpha(mid, 0), 1)), null, planet, 444, 444);
            var tilt = new RotateTransform(-19, planet.X, planet.Y);
            void Ring(double x, double y, double width, Color color, byte opacity) =>
                dc.DrawEllipse(null, new Pen(Ink(color, opacity), width), planet, x, y);
            void Rings()
            {
                Ring(608, 91, 1.2, light, 110);
                Ring(551, 79, 2, accent, 155);
                Ring(531, 74, 12, mid, 68);
                Ring(499, 68, 3.2, light, 200);
                Ring(488, 65, 1, light, 142);
            }
            dc.PushTransform(tilt);
            Rings();
            dc.Pop();
            var sphere = Radial(new(shadow, 0), new(Blend(shadow, mid, .1), .51),
                new(Blend(shadow, mid, .45), .79), new(mid, .95), new(light, 1));
            sphere.GradientOrigin = new Point(.93, .95);
            dc.DrawEllipse(sphere, null, planet, radius, radius);
            dc.DrawEllipse(new LinearGradientBrush(WithAlpha(back, 0), shadow, 42), null, planet, radius, radius);
            dc.PushTransform(tilt);
            dc.PushClip(new EllipseGeometry(planet, radius, radius));
            dc.PushClip(new RectangleGeometry(new Rect(planet.X - 620, planet.Y, 1240, 150)));
            Rings();
            dc.Pop();
            dc.Pop();
            dc.Pop();
            var moon = new Point(640, 175);
            var moonShade = Radial(new(mid, 0), new(Blend(mid, back, .5), .7), new(light, 1));
            moonShade.GradientOrigin = new Point(.92, .8);
            dc.DrawEllipse(moonShade, null, moon, 29, 29);
            dc.DrawEllipse(Radial(new(light, 0), new(WithAlpha(accent, 50), .19),
                new(WithAlpha(mid, 0), 1)), null, new Point(864, 152), 144, 125);
            dc.DrawRectangle(new LinearGradientBrush(new GradientStopCollection
            {
                new(WithAlpha(back, 224), 0), new(WithAlpha(back, 165), .31), new(WithAlpha(back, 0), .54)
            }, new Point(0, .74), new Point(1, .26)), null, bounds);
        }
        Resources["ConsoleDefaultCover"] = Frozen(new DrawingBrush(sky)
        {
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds, Stretch = Stretch.UniformToFill,
            AlignmentX = AlignmentX.Right, AlignmentY = AlignmentY.Center
        });
    }
}
