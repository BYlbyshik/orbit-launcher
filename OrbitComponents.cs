using System;
using System.IO;

namespace Orbit;

// Setup owns this choice. Keep user preferences intact when a component
// is disabled so that reinstalling it restores the original workspace.
internal static class OrbitComponents
{
    internal static readonly string Mode = ReadMode(AppContext.BaseDirectory);
    internal static bool Desktop => Mode != "transport";
    internal static bool Transport => Mode != "orbit";
    internal static bool TransportOnly => !Desktop;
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
