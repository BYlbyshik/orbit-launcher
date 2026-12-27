using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows.Data;
using System.Windows;
using System.Windows.Media;

namespace Orbit;

enum ThemeTone { Text, Muted, AccentInk, Window, Surface, Inset, Control, Selected, Popup, Edge, Glow, Danger, Data }

static class OrbitPalette
{
    static readonly Dictionary<(ThemeTone Tone, Color Legacy), Swatch> BrushesByTone = new();
    static readonly Dictionary<SolidColorBrush, (ThemeTone Tone, Color Legacy)> OriginalColors = new();
    static readonly Swatch AccentSwatch = new((Color)ColorConverter.ConvertFromString(Preferences.DefaultAccent));
    internal static SolidColorBrush Accent => AccentSwatch.Brush;
    static Color? windowsAccent;
    static CustomPalette? manual;
    static bool light;
    static bool motion = true;
    internal static bool UsesDarkPalette => manual is { Light: false };
    internal static bool FollowsWindows => windowsAccent.HasValue;
    internal static bool IsLight => light;
    internal static bool MotionEnabled => motion && SystemParameters.ClientAreaAnimation;
    internal static event Action? Changed;

    static Color Mix(Color a, Color b, double weight)
    {
        byte Channel(byte x, byte y) => (byte)Math.Round(x + (y - x) * weight);
        return Color.FromRgb(Channel(a.R, b.R), Channel(a.G, b.G), Channel(a.B, b.B));
    }

    // One set of roles for custom colours, including mid-tone and light backgrounds.
    // Store only the input in Preferences. Never write a contrast correction back to it.
    sealed record CustomPalette(Color Back, Color Buttons, Color Accent, bool Light)
    {
        public static CustomPalette From(Color back, Color? buttons, Color accent)
        {
            bool pale = Luminance(back) >= .185;
            var ground = pale ? Colors.White : Colors.Black;
            Color Limit(Color color, double threshold)
            {
                for (int i = 0; i <= 20; i++)
                {
                    Color next = Mix(color, ground, i / 20d);
                    if (pale ? Luminance(next) >= threshold : Luminance(next) <= threshold) return next;
                }
                return ground;
            }
            back = Limit(back, pale ? .65 : .085);
            var control = buttons ?? Tone(ThemeTone.Control, 255, accent, pale);
            if (pale ? Luminance(control) < .36 : Luminance(control) > .19)
                control = Mix(back, control, .35);
            control = Limit(control, pale ? .57 : .115);
            Color readable = ReadableDataColor(accent, pale == (Luminance(control) < Luminance(back)) ? control : back, pale);
            return new(back, control, readable, pale);
        }

        internal Color Resolve(ThemeTone tone, Color legacy)
        {
            var panel = Mix(Mix(Back, Buttons, .43), Colors.White, Light ? .16 : .035);
            var ink = Light ? Colors.Black : Colors.White;
            var result = tone switch
            {
                ThemeTone.Window => Back,
                ThemeTone.Surface => panel,
                ThemeTone.Inset => Mix(Back, Buttons, .26),
                ThemeTone.Control => Buttons,
                ThemeTone.Selected => Mix(Buttons, Accent, Light ? .14 : .17),
                ThemeTone.Popup => Mix(panel, Buttons, .22),
                ThemeTone.Glow => Mix(Accent, Colors.White, .20),
                ThemeTone.Edge => Mix(Accent, ink, Light ? .14 : .34),
                ThemeTone.Text => Mix(ink, Accent, Light ? .24 : .055),
                ThemeTone.Muted => ReadableDataColor(Mix(ink, Buttons, Light ? .38 : .26), panel, Light),
                ThemeTone.AccentInk => Contrast(Colors.White, Accent) > Contrast(Colors.Black, Accent)
                    ? Colors.White : Colors.Black,
                ThemeTone.Danger => Light ? Color.FromRgb(157, 26, 53) : Color.FromRgb(255, 171, 177),
                ThemeTone.Data => ReadableDataColor(legacy, panel, Light),
                _ => legacy
            };
            return Color.FromArgb(legacy.A, result.R, result.G, result.B);
        }
    }
    internal static (ThemeTone Tone, Color Legacy) ButtonColor(SolidColorBrush brush) =>
        OriginalColors.TryGetValue(brush, out var original) ? original : (ThemeTone.Control, brush.Color);

    internal static SolidColorBrush Chrome(ThemeTone tone, string legacy) =>
        Chrome(tone, (Color)ColorConverter.ConvertFromString(legacy));

    internal static SolidColorBrush Chrome(ThemeTone tone, Color legacy)
    {
        if (BrushesByTone.TryGetValue((tone, legacy), out var swatch)) return swatch.Brush;
        swatch = new Swatch(Resolve(tone, legacy));
        BrushesByTone.Add((tone, legacy), swatch);
        OriginalColors.Add(swatch.Brush, (tone, legacy));
        return swatch.Brush;
    }

    static Color Resolve(ThemeTone tone, Color legacy)
    {
        if (manual is not null) return manual.Resolve(tone, legacy);
        if (windowsAccent is not { } accent) return legacy;
        if (tone != ThemeTone.Data) return Tone(tone, legacy.A, accent, light);
        var surface = Tone(ThemeTone.Surface, 255, accent, light);
        return ReadableDataColor(legacy, surface, light);
    }

    internal static Color ReadableDataColor(Color color, Color surface, bool lightMode)
    {
        int target = lightMode ? 0 : 255;
        for (int step = 0; step <= 32; step++)
        {
            byte Shift(byte value) => (byte)(value + (target - value) * step / 32);
            var candidate = Color.FromRgb(Shift(color.R), Shift(color.G), Shift(color.B));
            if (Contrast(candidate, surface) >= 4.5) return candidate;
        }
        return lightMode ? Colors.Black : Colors.White;
    }

    internal static void Apply(Color? seed, bool lightMode, Color accent, Color? back = null,
        Color? buttons = null, bool animate = true)
    {
        var next = seed is null && back is { } color ? CustomPalette.From(color, buttons, accent) : null;
        var effective = next?.Accent ?? accent;
        lightMode = next?.Light ?? lightMode;
        if (windowsAccent == seed && light == lightMode && manual == next &&
            AccentSwatch.Color == effective && motion == animate) return;
        manual = next;
        windowsAccent = seed;
        light = lightMode;
        motion = animate;
        AccentSwatch.Color = effective;
        foreach (var (key, swatch) in BrushesByTone)
            swatch.Color = Resolve(key.Tone, key.Legacy);
        Changed?.Invoke();
    }

    sealed class Swatch : INotifyPropertyChanged
    {
        Color color;
        internal readonly SolidColorBrush Brush = new();
        public event PropertyChangedEventHandler? PropertyChanged;

        public Swatch(Color initial)
        {
            color = initial;
            // Keep resource brushes live when a WPF template would otherwise freeze them.
            BindingOperations.SetBinding(Brush, SolidColorBrush.ColorProperty, new Binding(nameof(Color)) { Source = this });
        }

        public Color Color
        {
            get => color;
            set
            {
                if (color == value) return;
                color = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Color)));
            }
        }
    }

    internal static Color Tone(ThemeTone tone, byte alpha, Color seed, bool lightMode)
    {
        var (baseLevel, tint) = tone switch
        {
            ThemeTone.Text      => lightMode ? (20, .09) : (248, .07),
            ThemeTone.Muted     => lightMode ? (49, .15) : (216, .10),
            ThemeTone.AccentInk => lightMode ? (255, 0d) : (16, .04),
            ThemeTone.Window    => lightMode ? (251, .13) : (24, .20),
            ThemeTone.Surface   => lightMode ? (251, .08) : (46, .22),
            ThemeTone.Inset     => lightMode ? (216, .12) : (22, .19),
            ThemeTone.Control   => lightMode ? (225, .18) : (52, .26),
            ThemeTone.Selected  => lightMode ? (211, .31) : (54, .24),
            ThemeTone.Popup     => lightMode ? (249, .09) : (35, .22),
            ThemeTone.Edge      => lightMode ? (105, .33) : (155, .39),
            ThemeTone.Glow      => lightMode ? (192, .54) : (191, .43),
            ThemeTone.Danger    => lightMode ? (30, .32) : (231, .28),
            _                   => (128, 0d)
        };
        if (tone == ThemeTone.Danger) seed = Color.FromRgb(206, 41, 58);
        byte Channel(byte amount) => (byte)Math.Round(baseLevel * (1 - tint) + amount * tint);
        return Color.FromArgb(alpha, Channel(seed.R), Channel(seed.G), Channel(seed.B));
    }

    internal static double Luminance(Color color) => .2126 * color.ScR + .7152 * color.ScG + .0722 * color.ScB;

    internal static double Contrast(Color left, Color right)
    {
        double a = Luminance(left), b = Luminance(right);
        return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
    }

    internal static void RegisterResources(ResourceDictionary resources)
    {
        resources["OrbitText"] = Chrome(ThemeTone.Text, "#F1F4FF");
        resources["OrbitAccent"] = Accent;
        resources["OrbitMenu"] = Chrome(ThemeTone.Popup, "#FC20283F");
        resources["OrbitTip"] = Chrome(ThemeTone.Popup, "#EE20283F");
        resources["OrbitMenuEdge"] = Chrome(ThemeTone.Edge, "#7489A8");
        resources["OrbitTipEdge"] = Chrome(ThemeTone.Edge, "#637998");
        resources["OrbitDivider"] = Chrome(ThemeTone.Edge, "#547585A8");
        resources["OrbitMenuArrow"] = Chrome(ThemeTone.Muted, "#A5B6D7");
        resources["OrbitMenuHover"] = Chrome(ThemeTone.Selected, "#465E86");
        resources["OrbitSubmenu"] = Chrome(ThemeTone.Control, "#3D5274");
        resources["OrbitButtonHover"] = Chrome(ThemeTone.Glow, "#26D2E0FF");
        resources["OrbitButtonPress"] = Chrome(ThemeTone.Selected, "#48323E66");
        resources["OrbitButtonFocus"] = Chrome(ThemeTone.Edge, "#688BAED6");
        resources["OrbitScrollTrack"] = Chrome(ThemeTone.Inset, "#25222D50");
        resources["OrbitScrollThumb"] = Chrome(ThemeTone.Edge, "#8290AD");
        resources["OrbitControl"] = Chrome(ThemeTone.Control, "#3D5274");
        resources["OrbitInset"] = Chrome(ThemeTone.Inset, "#243048");
    }
}
