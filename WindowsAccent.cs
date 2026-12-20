using System;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;
using Windows.UI.ViewManagement;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    readonly SolidColorBrush accentBrush = Brush(Preferences.DefaultAccent);
    UISettings? windowsColors;
    Brush Accent => accentBrush;

    void ApplyAccent()
    {
        Color? systemAccent = null;
        if (settings.UseWindowsAccent)
        {
            try
            {
                if (windowsColors is null)
                {
                    var source = new UISettings();
                    source.ColorValuesChanged += WindowsColorsChanged;
                    windowsColors = source;
                }
                systemAccent = ReadWindowsAccent(windowsColors);
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        else StopWindowsAccent();

        Color next = systemAccent ?? ManualAccent();
        if (accentBrush.Color != next) accentBrush.Color = next;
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

    static Color? ReadWindowsAccent(UISettings source)
    {
        // Use the nearest system shade that remains readable on Orbit's dark surfaces.
        var controlSurface = Color.FromRgb(52, 65, 91);
        double minimumLuminance = 4.5 * (Luminance(controlSurface) + .05) - .05;
        var original = source.GetColorValue(UIColorType.Accent);
        foreach (var shade in new[] { UIColorType.Accent, UIColorType.AccentLight1, UIColorType.AccentLight2, UIColorType.AccentLight3 })
        {
            var value = source.GetColorValue(shade);
            var color = Color.FromRgb(value.R, value.G, value.B);
            if (Math.Max(color.R, Math.Max(color.G, color.B)) > 150 && Luminance(color) >= minimumLuminance) return color;
        }
        // Some Windows themes expose the same dark shade for the entire palette.
        int red = original.R, green = original.G, blue = original.B;
        for (int step = 1; step <= 16; step++)
        {
            var lighter = Color.FromRgb((byte)(red + (255 - red) * step / 16),
                (byte)(green + (255 - green) * step / 16), (byte)(blue + (255 - blue) * step / 16));
            if (Math.Max(lighter.R, Math.Max(lighter.G, lighter.B)) > 150 && Luminance(lighter) >= minimumLuminance)
                return lighter;
        }
        return null;
    }

    static double Luminance(Color color) => .2126 * color.ScR + .7152 * color.ScG + .0722 * color.ScB;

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
