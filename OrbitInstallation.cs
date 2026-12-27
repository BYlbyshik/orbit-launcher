using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Orbit;

internal static class OrbitInstallation
{
    const string Registration = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OrbitLauncher";

    internal static bool IsCurrent() => Matches(AppContext.BaseDirectory, Environment.ProcessPath, Registration);

    // Registry values are comparisons only. Derive every local filename from
    // the running application, never from InstallLocation or UninstallString.
    internal static bool Matches(string directory, string? process, string registration)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(directory);
            if (root.Length <= 3 || root[1] != ':' || !Path.IsPathFullyQualified(root) ||
                !root.Equals(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) ||
                !root.Equals(Environment.ExpandEnvironmentVariables(root), StringComparison.OrdinalIgnoreCase)) return false;
            var app = Path.Combine(root, "Orbit.exe");
            if (!app.Equals(process, StringComparison.OrdinalIgnoreCase)) return false;
            var remover = Path.Combine(root, "OrbitUninstall.exe");
            using var key = Registry.CurrentUser.OpenSubKey(registration);
            if (key is null) return false;
            bool Registered(string name, string expected) =>
                key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value &&
                value.Equals(expected, StringComparison.OrdinalIgnoreCase);
            if (!Registered("InstallLocation", root) || !Registered("UninstallString", "\"" + remover + "\"")) return false;
            var marker = Path.Combine(root, "orbit-install.txt");
            static bool Regular(string path) =>
                (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
            return (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0 &&
                Regular(app) && Regular(remover) && Regular(marker) && new FileInfo(marker).Length <= 256 &&
                File.ReadAllText(marker) == "Orbit Launcher for Windows";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
            ArgumentException or NotSupportedException) { return false; }
    }
}
