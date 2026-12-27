using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

static partial class RunningApps
{
    const string SteamMain = "steam://open/main";
    sealed record Client(string Path, bool Steam);

    // Steam's visible UI belongs to CEF. Keep the actual owner PID on the
    // window, but point the launcher tile to the client, never to CEF itself.
    internal static string? SteamClientForHelper(string path)
    {
        if (!path.EndsWith(@"\steamwebhelper.exe", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(path)) return null;
        var folder = Path.GetDirectoryName(path);
        if (folder == null) return null;
        string version = Path.GetFileName(folder);
        if (!version.Equals("cef.win64", StringComparison.OrdinalIgnoreCase) &&
            !version.Equals("cef.win32", StringComparison.OrdinalIgnoreCase)) return null;
        var cef = Path.GetDirectoryName(folder);
        if (cef == null || !cef.EndsWith(@"\bin\cef", StringComparison.OrdinalIgnoreCase)) return null;
        string root = cef[..^8];
        return root.Length > 0 && root.Equals(Path.TrimEndingDirectorySeparator(Catalog.SteamRoot()), StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(root, "steam.exe") : null;
    }

    static Client? KnownClient(string path)
    {
        if (path.Equals(SteamMain, StringComparison.OrdinalIgnoreCase))
            path = Path.Combine(Catalog.SteamRoot(), "steam.exe");
        if (path.Equals(@"shell:AppsFolder\app.aura.music", StringComparison.OrdinalIgnoreCase))
            path = AuraAppLauncher.FindExecutable() ?? "";
        if (!Path.IsPathFullyQualified(path)) return null;
        if (SteamClientForHelper(path) is { } steam) return new(steam, true);
        if (Path.GetFileName(path).Equals("steam.exe", StringComparison.OrdinalIgnoreCase) &&
            path.Equals(Path.Combine(Catalog.SteamRoot(), "steam.exe"), StringComparison.OrdinalIgnoreCase))
            return new(path, true);
        if (Path.GetFileName(path).Equals("AURA.exe", StringComparison.OrdinalIgnoreCase) &&
            path.Equals(AuraAppLauncher.FindExecutable(), StringComparison.OrdinalIgnoreCase))
            return new(path, false);
        return null;
    }

    static async Task<(bool Handled, WindowActivation? Result)> TryClientActivation(
        Item item, Func<bool> current, Func<Task>? beforeRestore)
    {
        string path = ResolveLaunchKey(item);
        if (KnownClient(path) is not { } client) return (false, null);
        if (item.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) &&
            ResolveShortcut(item.Target).HasArguments)
        {
            // A game shortcut addresses the game, not the client. Keep its original action.
            if (client.Steam && path.Equals(client.Path, StringComparison.OrdinalIgnoreCase))
                return (true, current() ? null : WindowActivation.Unavailable);
            return (false, null);
        }
        var process = BackgroundProcess(new Item("", client.Path), out bool uncertain);
        if (process == null)
            return uncertain || SteamClientForHelper(path) != null ? (true, WindowActivation.Unavailable) : (false, null);
        if (beforeRestore != null && current()) await beforeRestore().ConfigureAwait(false);
        return (true, await RequestClientWindow(client, current, process).ConfigureAwait(false));
    }

    static readonly Dictionary<string, TrayRequest> waking = new(StringComparer.OrdinalIgnoreCase);

    static Task<WindowActivation> RequestClientWindow(Client client, Func<bool> current, RunningWindow? process = null)
    {
        if (!current()) return Task.FromResult(WindowActivation.Unavailable);
        TrayRequest request;
        lock (waking)
        {
            if (waking.TryGetValue(client.Path, out var existing))
            {
                Volatile.Write(ref existing.Current, current);
                return existing.Done.Task;
            }
            waking[client.Path] = request = new(current);
        }
        _ = Run();
        return request.Done.Task;

        async Task Run()
        {
            WindowActivation result = WindowActivation.Unavailable;
            try
            {
                process ??= BackgroundProcess(new Item("", client.Path), out _);
                if (process == null) return;
                bool Current() => Volatile.Read(ref request.Current)() && ProcessStillRunning(process);
                result = await ShowClient(client, Current).ConfigureAwait(false);
            }
            catch (Exception ex) when (MusicAppLauncher.LaunchError(ex)) { result = WindowActivation.Background; }
            finally
            {
                lock (waking) waking.Remove(client.Path);
                request.Done.TrySetResult(result);
            }
        }
    }

    static RunningWindow? ClientWindow(Client client)
    {
        RunningWindow? found = null;
        // Only inspect windows of the expected processes. Ignore popups,
        // background renderers, Steam Friends and windows on other desktops.
        var candidates = Process.GetProcessesByName(client.Steam ? "steamwebhelper" : "AURA");
        var owners = new Dictionary<uint, long>();
        try
        {
            foreach (var p in candidates)
            {
                uint pid = (uint)p.Id;
                var (path, _, started) = ProcessIdentity(pid);
                if (started > 0 && client.Path.Equals(client.Steam ? SteamClientForHelper(path) : path,
                    StringComparison.OrdinalIgnoreCase)) owners[pid] = started;
            }
        }
        finally { foreach (var p in candidates) p.Dispose(); }
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindowThreadProcessId(hwnd, out uint pid) == 0 ||
                !owners.TryGetValue(pid, out long started) || GetWindow(hwnd, 4) != 0 ||
                (GetWindowLong(hwnd, -20) & (0x80 | 0x08000000)) != 0 ||
                DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0) return true;
            var title = new System.Text.StringBuilder(512);
            if (GetWindowText(hwnd, title, title.Capacity) == 0) return true;
            string caption = title.ToString();
            if (client.Steam && !caption.Equals("Steam", StringComparison.OrdinalIgnoreCase) &&
                !caption.StartsWith("Steam - ", StringComparison.OrdinalIgnoreCase)) return true;
            found = new(hwnd, caption) { AppProcessId = pid, OwnerProcessId = pid, ProcessStarted = started };
            return false;
        }, 0);
        return found;
    }

    static bool SteamTookFocus(Client client, nint previous, nint foreground)
    {
        // A localized library title need not contain "Steam". Only acknowledge
        // focus the client took itself after the request, never focus by guess.
        if (!client.Steam || foreground == previous || foreground == 0 || !IsWindowVisible(foreground) ||
            GetWindowThreadProcessId(foreground, out uint pid) == 0 || IsIconic(foreground)) return false;
        var (path, _, started) = ProcessIdentity(pid);
        return started > 0 && (client.Path.Equals(SteamClientForHelper(path), StringComparison.OrdinalIgnoreCase) ||
            client.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
    }

    static async Task<WindowActivation> ShowClient(Client client, Func<bool> current)
    {
        if (ClientWindow(client) is { } open) return await Restore(open, current).ConfigureAwait(false);
        var previous = GetForegroundWindow();
        if (!current() || !File.Exists(client.Path)) return WindowActivation.Unavailable;
        // AURA's single-instance handler calls win.restore/show/focus. Steam
        // dispatches its fixed main-window URI to the resident client. Never
        // forward shortcut arguments or fall back to launching a game.
        var start = new ProcessStartInfo(client.Path)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(client.Path)!
        };
        if (client.Steam) start.ArgumentList.Add(SteamMain);
        if (!current()) return WindowActivation.Unavailable;
        using var request = Process.Start(start);
        foreach (int delay in new[] { 70, 120, 180, 260, 360, 490, 650, 850 })
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (!current()) return WindowActivation.Unavailable;
            var foreground = GetForegroundWindow();
            if (SteamTookFocus(client, previous, foreground)) return WindowActivation.Foreground;
            if (ClientWindow(client) is not { } window) continue;
            if (foreground != previous && foreground != 0 && foreground != window.Handle &&
                foreground != ActivePopup(window.Handle, window.AppProcessId))
                return WindowActivation.AttentionRequired;
            return await Restore(window, current).ConfigureAwait(false);
        }
        return WindowActivation.Background;
    }
}
