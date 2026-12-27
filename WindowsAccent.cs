using System;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;
using Windows.UI.ViewManagement;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    UISettings? windowsColors;
    Brush Accent => OrbitPalette.Accent;

    void ApplyAccent()
    {
        if (!settings.UseWindowsAccent)
        {
            StopWindowsAccent();
            OrbitPalette.Apply(null, false, ManualAccent(), ReadThemeColor(settings.ThemeBackground) ?? Color.FromRgb(32, 38, 63),
                ReadThemeColor(settings.ThemeButtons) ?? Color.FromRgb(56, 72, 102), settings.InterfaceMotion);
            MenuTheme.SetWindowsControls(app, true);
            return;
        }

        Color seed = ManualAccent();
        bool light = false;
        try
        {
            if (windowsColors is null)
            {
                var source = new UISettings();
                source.ColorValuesChanged += WindowsColorsChanged;
                windowsColors = source;
            }
            var value = windowsColors.GetColorValue(UIColorType.Accent);
            seed = Color.FromRgb(value.R, value.G, value.B);
            var foreground = windowsColors.GetColorValue(UIColorType.Foreground);
            light = 5 * foreground.G + 2 * foreground.R + foreground.B <= 8 * 128;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException) { }
        ApplyWindowsPalette(seed, light);
    }

    void ApplyWindowsPalette(Color seed, bool light)
    {
        OrbitPalette.Apply(seed, light, ReadableAccent(seed, light), animate: settings.InterfaceMotion);
        MenuTheme.SetWindowsControls(app, true);
    }

    void ThemeChanged()
    {
        if (exiting) return;
        foreach (System.Windows.Window window in app.Windows)
            if (window.WindowStyle != System.Windows.WindowStyle.None && window.IsLoaded)
                Native.SetDarkTitle(window, !OrbitPalette.IsLight);
        if (PhoneFollowsTheme && mobileHost != null)
        {
            var look = PhoneLook();
            mobileHost.UpdateAppearance(look, MobileWallpaperFor(look), settings.MobileUiScale);
        }
    }

    static readonly Color FallbackAccent = Brush(Preferences.DefaultAccent).Color;

    Color ManualAccent()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(settings.Accent) &&
                ColorConverter.ConvertFromString(settings.Accent) is Color color) return color;
        }
        catch (FormatException) { }
        return FallbackAccent;
    }

    internal static Color ReadableAccent(Color seed, bool light)
    {
        var surface = OrbitPalette.Tone(ThemeTone.Selected, 255, seed, light);
        var ink = OrbitPalette.Tone(ThemeTone.AccentInk, 255, seed, light);
        int target = light ? 0 : 255;
        for (int step = 0; step <= 32; step++)
        {
            byte Shift(byte value) => (byte)(value + (target - value) * step / 32);
            var candidate = Color.FromRgb(Shift(seed.R), Shift(seed.G), Shift(seed.B));
            if (OrbitPalette.Contrast(candidate, surface) >= 4.5 && OrbitPalette.Contrast(candidate, ink) >= 4.5)
                return candidate;
        }
        return light ? Colors.Black : Colors.White;
    }

    void WindowsColorsChanged(UISettings _, object __)
    {
        if (app.Dispatcher.HasShutdownStarted) return;
        app.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!exiting && settings.UseWindowsAccent) ApplyAccent();
        }));
    }

    void StopWindowsAccent()
    {
        if (windowsColors is null) return;
        windowsColors.ColorValuesChanged -= WindowsColorsChanged;
        windowsColors = null;
    }
}
