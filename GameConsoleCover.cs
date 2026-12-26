using System;
using System.Windows;
using System.Windows.Media;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    (Color Back, Color Tint, Color Accent)? coverPalette;

    // Missing covers should be recognizable at a glance. Twelve shared, immutable
    // drawings replace per-game initial letters without downloading artwork.
    readonly DrawingBrush?[] quickSkies = new DrawingBrush?[12];
    (Color Theme, Color Back, bool Deep)? quickPalette;

    DrawingBrush QuickLandscape(uint seed, Color themeColor, Color back)
    {
        if (quickPalette != (themeColor, back, DeepTheme))
        {
            Array.Clear(quickSkies);
            quickPalette = (themeColor, back, DeepTheme);
        }
        int index = (int)(seed % quickSkies.Length);
        if (quickSkies[index] is { } cached) return cached;
        var hue = (index % 6) switch
        {
            0 => Color.FromRgb(94, 210, 233), 1 => Color.FromRgb(255, 139, 111),
            2 => Color.FromRgb(136, 158, 255), 3 => Color.FromRgb(241, 130, 212),
            4 => Color.FromRgb(75, 224, 169), _ => Color.FromRgb(250, 193, 113)
        };
        var sky = Blend(themeColor, hue, DeepTheme ? .43 : .82);
        var night = Blend(back, Color.FromRgb(6, 12, 31), .65);
        if (index % 4 == 1) return quickSkies[index] = OrbitSky(night, themeColor, sky, small: true);

        var bounds = new Rect(0, 0, 480, 300);
        var art = new DrawingGroup { ClipGeometry = new RectangleGeometry(bounds) };
        var rng = new Random(index * 127 + 41);
        bool ocean = index % 4 == 2;
        var light = Blend(sky, Colors.White, .78);
        var sun = new Point(175 + rng.Next(142), ocean ? 154 : 108 + rng.Next(46));
        using (var dc = art.Open())
        {
            dc.DrawRectangle(new LinearGradientBrush(new GradientStopCollection
            {
                new(night, 0), new(Blend(night, sky, .49), .32), new(sky, .57), new(night, 1)
            }, new Point(.5, 0), new Point(.5, 1)), null, bounds);
            var glow = new RadialGradientBrush(WithAlpha(light, 190), WithAlpha(sky, 0));
            dc.DrawEllipse(glow, null, sun, 190, 152);
            var white = new SolidColorBrush(WithAlpha(light, 185));
            for (int i = 0; i < 38; ++i)
            {
                double r = .45 + rng.NextDouble() * 1.05;
                dc.DrawEllipse(white, null, new Point(rng.Next(480), rng.Next(118)), r, r);
            }
            double radius = ocean ? 63 : 27 + rng.Next(35);
            dc.DrawEllipse(new LinearGradientBrush(Colors.White, WithAlpha(light, 62), 90), null, sun, radius, radius);
            if (index % 4 == 3)
                dc.DrawEllipse(null, new Pen(white, 1.6), sun, radius + 11, radius + 11);
            for (int layer = 0; layer < 4; layer++)
            {
                var ridge = new StreamGeometry();
                using (var path = ridge.Open())
                {
                    path.BeginFigure(new Point(0, 310), true, true);
                    for (int x = 0; x <= 480; x += 8)
                    {
                        double peak = Math.Sin(x / 39d + index + layer) * 17 + Math.Sin(x / 17d + layer * 4) * 9;
                        double y = 164 + layer * 29 - Math.Abs(x - sun.X) * .28 + peak + rng.Next(-6, 7);
                        path.LineTo(new Point(x, y), true, false);
                    }
                    path.LineTo(new Point(480, 310), true, false);
                }
                dc.DrawGeometry(new LinearGradientBrush(Blend(night, sky, .63 - layer * .19), night, 75), null, ridge);
                if (!ocean || layer != 1) continue;
                dc.DrawRectangle(new LinearGradientBrush(Blend(night, sky, .6), night, 90), null, new Rect(0, 168, 480, 140));
                for (int i = 0; i < 36; ++i)
                    dc.DrawRectangle(white, null, new Rect(sun.X - 30 + rng.Next(45), 168 + rng.Next(64), rng.Next(7, 37), 1));
            }
        }
        return quickSkies[index] = Frozen(new DrawingBrush(art) { Stretch = Stretch.UniformToFill });
    }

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
        Resources["ConsoleDefaultCover"] = OrbitSky(back, tint, accent);
    }

    static DrawingBrush OrbitSky(Color back, Color tint, Color accent, bool small = false)
    {
        var bounds = new Rect(0, 0, 1440, 768);
        var planet = new Point(small ? 775 : 1014, 321);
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
            if (!small) dc.DrawRectangle(new LinearGradientBrush(new GradientStopCollection
            {
                new(WithAlpha(back, 224), 0), new(WithAlpha(back, 165), .31), new(WithAlpha(back, 0), .54)
            }, new Point(0, .74), new Point(1, .26)), null, bounds);
        }
        return Frozen(new DrawingBrush(sky)
        {
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds, Stretch = Stretch.UniformToFill,
            AlignmentX = small ? AlignmentX.Center : AlignmentX.Right, AlignmentY = AlignmentY.Center
        });
    }
}
