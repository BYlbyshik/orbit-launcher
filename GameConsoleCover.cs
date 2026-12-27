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
        var sky = Blend(themeColor, hue, DeepTheme && index != 5 ? .52 : .87);
        var night = Blend(back, Color.FromRgb(6, 12, 31), .65);
        if (index % 4 == 1 && index != 5) return quickSkies[index] = OrbitSky(night, themeColor, sky, small: true);

        var bounds = new Rect(0, 0, 480, 300);
        var art = new DrawingGroup { ClipGeometry = new RectangleGeometry(bounds) };
        var rng = new Random(index * 127 + 41);
        bool ocean = index % 4 == 2 || index is 4 or 5;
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
            double radius = index == 5 ? 87 : ocean ? 63 : 27 + rng.Next(35);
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
                        double y = 164 + layer * 29 - Math.Abs(x - sun.X) * (index == 5 ? .08 : .28) + peak + rng.Next(-6, 7);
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
        var planet = new Point(small ? 867 : 1014, 326);
        const double radius = 231;
        var light = Blend(accent, Colors.White, .85);
        var mid = Blend(tint, accent, .67);
        var shadow = Blend(Blend(back, Color.FromRgb(8, 8, 23), .55), Colors.Black, .38);
        var atmosphere = Blend(mid, Colors.White, .28);
        var sunset = new Point(planet.X - radius * .75, planet.Y - radius * .66);
        var sky = new DrawingGroup { ClipGeometry = new RectangleGeometry(bounds) };

        static RadialGradientBrush Radial(params GradientStop[] stops) => new(new GradientStopCollection(stops))
        {
            Center = new Point(.5, .5), GradientOrigin = new Point(.5, .5), RadiusX = .5, RadiusY = .5
        };
        static SolidColorBrush Ink(Color c, byte alpha) => new(WithAlpha(c, alpha));

        using (var dc = sky.Open())
        {
            dc.DrawRectangle(new LinearGradientBrush(Blend(shadow, mid, .18), shadow, 64), null, bounds);
            dc.DrawEllipse(Radial(new(mid, 0), new(WithAlpha(mid, 77), .58), new(WithAlpha(tint, 0), 1)),
                null, sunset, 685, 480);
            // Three soft filaments of reflected light, under a fixed starfield.
            var tilt = new RotateTransform(-17, planet.X, planet.Y);
            dc.PushTransform(tilt);
            for (int i = 0; i < 3; i++)
                dc.DrawEllipse(Radial(new(WithAlpha(accent, 92), 0), new(WithAlpha(accent, 0), 1)),
                    null, new Point(planet.X - 260 + 250 * i, planet.Y - 169 + i * 95), 836, 108 + i * 66);
            dc.Pop();
            var stars = new StreamGeometry();
            using (var pen = stars.Open())
            {
                var random = new Random(41);
                for (int i = 0; i < 435; ++i)
                {
                    double x = random.NextDouble() * bounds.Width, y = random.NextDouble() * bounds.Height;
                    double size = random.NextDouble();
                    double r = .44 + size * size * 1.32;
                    pen.BeginFigure(new Point(x - r, y), true, true);
                    pen.LineTo(new Point(x, y - r), false, false);
                    pen.LineTo(new Point(x + r, y), false, false);
                    pen.LineTo(new Point(x, y + r), false, false);
                }
            }
            dc.DrawGeometry(Ink(light, 169), null, stars);
            void Flare(Point at, double strength)
            {
                var haze = Radial(new(light, 0), new(WithAlpha(atmosphere, 148), .14),
                    new(WithAlpha(accent, 56), .36), new(WithAlpha(mid, 0), 1));
                dc.DrawEllipse(haze, null, at, strength * 1.5, strength);
                var rays = Radial(new(Colors.White, 0), new(WithAlpha(light, 86), .22), new(WithAlpha(mid, 0), 1));
                dc.DrawEllipse(rays, null, at, strength * 3.8, strength * .049);
                dc.DrawEllipse(rays, null, at, strength * .14, strength * .62);
                dc.DrawEllipse(Ink(Colors.White, 249), null, at, strength * .058, strength * .058);
            }
            Flare(new Point(258, 186), 14);
            Flare(new Point(1204, 403), 25);
            Flare(new Point(1290, 105), 11);
            dc.DrawEllipse(Radial(new(WithAlpha(accent, 0), 0), new(mid, .48),
                new(WithAlpha(accent, 129), .54), new(WithAlpha(mid, 0), 1)), null, planet, 479, 479);

            // The ring plane is drawn in two passes so the rear arc vanishes
            // behind the sphere. Thin bands stay sharp at large display sizes.
            void Rings()
            {
                void Ring(double size, double width, Color color, byte opacity) =>
                    dc.DrawEllipse(null, new Pen(Ink(color, opacity), width), planet, size, size * .176);
                Ring(631, 1, light, 97);
                Ring(581, 2.2, atmosphere, 154);
                Ring(559, 1, light, 98);
                Ring(534, 9.5, mid, 53);
                Ring(526, 1.5, light, 170);
                Ring(512, 3.8, light, 232);
                Ring(508, 1, accent, 179);
                Ring(498, 1.3, light, 137);
                Ring(467, 11, mid, 40);
                Ring(439, 1.2, light, 134);
                Ring(415, 1.5, accent, 98);
            }
            dc.PushTransform(tilt);
            Rings();
            dc.Pop();
            var sphere = Radial(new(shadow, 0), new(Blend(shadow, mid, .074), .44),
                new(Blend(shadow, mid, .32), .69), new(mid, .87), new(atmosphere, .96), new(light, 1));
            sphere.GradientOrigin = new Point(.836, .825);
            dc.DrawEllipse(sphere, null, planet, radius, radius);
            var smoke = new LinearGradientBrush(new GradientStopCollection
            {
                new(WithAlpha(shadow, 0), .20), new(WithAlpha(shadow, 171), .41), new(shadow, .63),
                new(Blend(shadow, mid, .17), .85), new(mid, 1)
            }, new Point(0, 0), new Point(1, 1));
            dc.DrawEllipse(smoke, null, planet, radius, radius);
            var atmosphereRing = Radial(new(WithAlpha(mid, 0), .92), new(WithAlpha(mid, 66), .99),
                new(WithAlpha(light, 165), 1));
            dc.DrawEllipse(atmosphereRing, null, planet, radius, radius);
            // Subtle cloud bands curve around the globe, fading at the terminator.
            dc.PushClip(new EllipseGeometry(planet, radius, radius));
            dc.PushTransform(tilt);
            var bands = new StreamGeometry();
            using (var path = bands.Open())
            {
                var random = new Random(84);
                for (int i = 0; i < 72; i++)
                {
                    var y = planet.Y - 218 + random.NextDouble() * 430;
                    var arc = y + random.NextDouble() * 15 + 62;
                    path.BeginFigure(new Point(planet.X - 249, y), false, false);
                    path.BezierTo(new Point(planet.X - 136, arc), new Point(planet.X + 94, arc),
                        new Point(planet.X + 246, y + 23), true, false);
                }
            }
            dc.DrawGeometry(null, new Pen(new LinearGradientBrush(WithAlpha(light, 32), WithAlpha(mid, 0), 20), 1.4), bands);
            dc.PushClip(new RectangleGeometry(new Rect(planet.X - 620, planet.Y, 1240, 150)));
            Rings();
            dc.Pop();
            dc.Pop();
            dc.Pop();
            Flare(sunset, 89);
            var moonShade = Radial(new(shadow, 0), new(Blend(shadow, mid, .32), .77), new(mid, .94), new(light, 1));
            moonShade.GradientOrigin = new Point(.105, .69);
            dc.DrawEllipse(moonShade, null, new Point(planet.X - 378, planet.Y - 105), 41, 41);
            dc.DrawEllipse(moonShade, null, new Point(planet.X - 441, planet.Y - 64), 9, 9);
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
