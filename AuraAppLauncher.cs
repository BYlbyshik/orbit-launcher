using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Orbit;

enum MusicLaunchResult { Started, Running, Missing, Failed, Ambiguous }

readonly record struct MusicOpenResult(MusicLaunchResult Result, WindowActivation? Activation = null)
{
    internal string? Error(string name) => Activation switch
    {
        WindowActivation.Background => $"«{name}» работает, но окно пока не появилось. Повторите через несколько секунд.",
        WindowActivation.Busy => $"«{name}» пока не отвечает.",
        WindowActivation.AttentionRequired => $"Выберите окно «{name}» на панели задач.",
        WindowActivation.Unavailable => $"Окно «{name}» изменилось. Нажмите ещё раз.",
        _ when Result == MusicLaunchResult.Missing => $"«{name}» не найдена в Windows.",
        _ when Result == MusicLaunchResult.Failed => $"Не удалось открыть «{name}».",
        _ when Result == MusicLaunchResult.Ambiguous => $"Найдено несколько версий «{name}». Выберите плеер в Windows.",
        _ => null
    };
}

static class MusicAppLauncher
{
    // Called on a worker. Only an installed path provided by Orbit may start a new process.
    internal static async Task<MusicOpenResult> Open(Item app, Func<bool> current, bool allowStart,
        IReadOnlyList<RunningApp>? groups, Func<Task>? beforeTray)
    {
        if (!current()) return new(MusicLaunchResult.Failed);
        var activation = await RunningApps.ActivateExisting(app, current, groups, beforeTray: beforeTray).ConfigureAwait(false);
        if (activation is not null) return new(MusicLaunchResult.Running, activation);
        if (!current()) return new(MusicLaunchResult.Failed);
        if (!allowStart || !Path.IsPathFullyQualified(app.Target) || !File.Exists(app.Target)) return new(MusicLaunchResult.Missing);
        var reservation = RunningApps.ReserveLaunch(app);
        if (reservation is null) return new(MusicLaunchResult.Running);
        bool started = false;
        try
        {
            if (!current()) return new(MusicLaunchResult.Failed);
            using var process = Process.Start(new ProcessStartInfo(app.Target)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(app.Target)!
            });
            started = process is not null;
            return new(started ? MusicLaunchResult.Started : MusicLaunchResult.Failed);
        }
        finally { RunningApps.FinishLaunch(reservation, started); }
    }

    internal static bool LaunchError(Exception ex) => ex is Win32Exception or InvalidOperationException or
        IOException or UnauthorizedAccessException or System.Security.SecurityException or COMException or ArgumentException;
}

static class AuraAppLauncher
{
    internal static bool IsInstalled()
    {
        try { return FindExecutable() is not null; }
        catch (Exception ex) when (MusicAppLauncher.LaunchError(ex)) { return false; }
    }

    internal static async Task<MusicOpenResult> Open(Func<bool> current, IReadOnlyList<RunningApp>? groups = null,
        Func<Task>? beforeTray = null)
    {
        try
        {
            string? executable = FindExecutable();
            var item = new Item("AURA", executable ?? @"shell:AppsFolder\app.aura.music");
            return await MusicAppLauncher.Open(item, current, allowStart: executable is not null, groups, beforeTray).ConfigureAwait(false);
        }
        catch (Exception ex) when (MusicAppLauncher.LaunchError(ex))
        {
            return new(MusicLaunchResult.Failed);
        }
    }

    internal static MusicLaunchResult StartBackground()
    {
        try
        {
            if (IsRunning()) return MusicLaunchResult.Running;
            if (FindExecutable() is not { } executable) return MusicLaunchResult.Missing;
            using var process = Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            return process is null ? MusicLaunchResult.Failed : MusicLaunchResult.Started;
        }
        catch (Exception ex) when (MusicAppLauncher.LaunchError(ex)) { return MusicLaunchResult.Failed; }
    }

    static bool IsRunning()
    {
        var processes = Process.GetProcessesByName("AURA");
        foreach (var process in processes) process.Dispose();
        return processes.Length > 0;
    }

    internal static string? FindExecutable()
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
