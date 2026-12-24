using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace Orbit;

enum AuraLaunchResult { Started, Running, Missing, Failed }

static class AuraAppLauncher
{
    internal static AuraLaunchResult Start(bool openWindow)
    {
        try
        {
            if (!openWindow && IsRunning()) return AuraLaunchResult.Running;
            if (FindExecutable() is not { } executable) return AuraLaunchResult.Missing;
            using var process = Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                WindowStyle = openWindow ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
            });
            return process is null ? AuraLaunchResult.Failed : AuraLaunchResult.Started;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or
            IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return AuraLaunchResult.Failed;
        }
    }

    static bool IsRunning()
    {
        var processes = Process.GetProcessesByName("AURA");
        foreach (var process in processes) process.Dispose();
        return processes.Length > 0;
    }

    static string? FindExecutable()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string standard = Path.Combine(local, "Programs", "AURA", "AURA.exe");
        if (File.Exists(standard)) return standard;

        const string uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var apps = hive.OpenSubKey(uninstall);
            if (apps is null) continue;
            foreach (string key in apps.GetSubKeyNames())
            {
                using var app = apps.OpenSubKey(key);
                if (app?.GetValue("DisplayName") is not string title ||
                    !title.Equals("AURA", StringComparison.OrdinalIgnoreCase) ||
                    app.GetValue("InstallLocation") is not string folder || !Path.IsPathFullyQualified(folder)) continue;
                string custom = Path.Combine(folder, "AURA.exe");
                if (File.Exists(custom)) return custom;
            }
        }
        return null;
    }
}
