using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Orbit;

// Setup owns this choice. Keep user preferences intact when a component
// is disabled so that reinstalling it restores the original workspace.
internal static class OrbitComponents
{
    internal static readonly string Mode = ReadMode(AppContext.BaseDirectory);
    internal static bool Desktop => Mode != "transport";
    internal static bool Transport => Mode != "orbit";
    internal static bool TransportOnly => !Desktop;
    internal static string Edition => TransportOnly ? "Orbit Messenger" : Transport ? "Orbit Complete" : "Orbit Launcher";
    internal static bool CanLaunch(string argument) => argument switch
    {
        "--messenger" => Transport,
        "--launcher" => Desktop,
        _ => false
    };

    static System.Drawing.Icon ReadIcon(string edition)
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, edition + ".exe");
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                System.Drawing.Icon.ExtractAssociatedIcon(path) is { } icon) return icon;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException) { }
        return System.Drawing.SystemIcons.Application;
    }

    static readonly Lazy<System.Drawing.Icon> launcher = new(() => ReadIcon("Orbit Launcher"));
    static readonly Lazy<System.Drawing.Icon> messenger = new(() => ReadIcon("Orbit Messenger"));
    internal static System.Drawing.Icon TrayIcon => TransportOnly ? messenger.Value : launcher.Value;
    internal static ImageSource MessengerIcon => System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
        messenger.Value.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
    internal static bool Includes(MenuWidgetKind kind) =>
        Transport || kind is not (MenuWidgetKind.LocalChat or MenuWidgetKind.LocalCall);
    internal static bool Includes(MenuWidget widget) => Includes(widget.Kind);

    internal static string ReadMode(string folder)
    {
        try
        {
            string path = Path.Combine(folder, "Orbit.components");
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return "orbit";
            using var stream = File.OpenRead(path);
            if (stream.Length > 64) return "orbit";
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim() switch
            {
                "all" => "all",
                "transport" => "transport",
                _ => "orbit"
            };
        }
        catch (FileNotFoundException) { return "all"; } // Previous releases and portable builds
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "orbit"; }
    }
}
