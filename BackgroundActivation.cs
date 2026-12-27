using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

static partial class RunningApps
{
    // Null while ShellExecute is in progress. Start the duplicate-click grace
    // period only after Windows has accepted the request.
    static readonly Dictionary<string, long?> launches = new(StringComparer.OrdinalIgnoreCase);
    static string ResolveLaunchKey(Item item)
    {
        string target = item.Target;
        if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            string path = ResolveShortcut(target).Executable;
            if (path.Length > 0) target = path;
        }
        return target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? Environment.ExpandEnvironmentVariables(target) : target;
    }

    internal static string? ReserveLaunch(Item item)
    {
        string key = ResolveLaunchKey(item);
        lock (launches)
        {
            long now = Environment.TickCount64;
            foreach (var old in launches.Where(pair => pair.Value is long done && now - done >= 1800).Select(pair => pair.Key).ToArray())
                launches.Remove(old);
            return launches.TryAdd(key, null) ? key : null;
        }
    }

    internal static void FinishLaunch(string key, bool started)
    {
        lock (launches)
        {
            if (started) launches[key] = Environment.TickCount64;
            else launches.Remove(key);
        }
    }

    // Only null authorizes a cold start. A disappearing explicit selection is never
    // permission to pick another window or start a second copy.
    internal static async Task<WindowActivation?> ActivateExisting(Item item, Func<bool> current,
        IReadOnlyList<RunningApp>? groups = null, RunningApp? group = null, RunningWindow? selected = null,
        Func<Task>? beforeRestore = null, Func<Task>? beforeTray = null)
    {
        if (!current()) return WindowActivation.Unavailable;
        if (item.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) ShortcutPaths.TryRemove(item.Target, out _);
        if (selected is not null && !OwnsWindow(selected)) return WindowActivation.Unavailable;
        if (selected == null && (IsAppTarget(item.Target) || item.Target.Equals(SteamMain, StringComparison.OrdinalIgnoreCase)))
        {
            var client = await TryClientActivation(item, current, beforeRestore).ConfigureAwait(false);
            if (client.Handled) return client.Result;
        }
        if (selected is null && group is null && item.Target.StartsWith("steam:", StringComparison.OrdinalIgnoreCase) &&
            Catalog.SteamFolder(item, resolvePin: true) is { Length: > 0 })
        {
            // A game's caption can change with locale, map or renderer. A dock
            // snapshot may predate the game or include a launcher from the same
            // folder. Inspect only on a user action, never on a background tick.
            if (!current()) return WindowActivation.Unavailable;
            var fresh = Snapshot(item);
            var windows = fresh.SelectMany(candidate => candidate.Windows)
                .Where(row => row.ProcessStarted > 0 && OwnsWindow(row)).ToArray();
            if (windows.Any(row => !row.InBackground))
                windows = windows.Where(row => !row.InBackground).ToArray();
            if (windows.Select(row => row.AppProcessId).Distinct().Skip(1).Any())
                return WindowActivation.Ambiguous;
            if (windows.Length > 0)
            {
                var foreground = GetForegroundWindow();
                selected = windows.FirstOrDefault(row => row.Handle == foreground) ?? windows[0];
            }
        }
        group ??= groups?.FirstOrDefault(candidate => Matches(item, candidate));
        var target = selected ?? PickWindow(group);
        var known = target;
        if (target == null || !IsWindowVisible(target.Handle))
        {
            bool app = IsAppTarget(item.Target);
            if (selected is null && app)
            {
                var fresh = Snapshot(item).Select(PickWindow).OfType<RunningWindow>().ToArray();
                target = fresh.FirstOrDefault(row => !row.InBackground) ?? target ?? fresh.FirstOrDefault();
            }
            target ??= group?.Windows.FirstOrDefault(ProcessStillRunning);
            if (target is null && app)
            {
                target = BackgroundProcess(item, out bool uncertain);
                if (target is null && uncertain) return WindowActivation.Unavailable;
            }
            if (target is null) return current() ? null : WindowActivation.Unavailable;
        }
        if (!current()) return WindowActivation.Unavailable;
        if (beforeRestore is not null) await beforeRestore().ConfigureAwait(false);
        var state = target.Handle == 0 ? WindowActivation.Background : await Restore(target, current).ConfigureAwait(false);
        if (state is not (WindowActivation.Background or WindowActivation.Unavailable) ||
            !current() || !IsAppTarget(item.Target) || !ProcessStillRunning(target)) return state;

        bool seen = known != null && known.Handle != 0 && known.Handle == target.Handle &&
            known.AppProcessId == target.AppProcessId && known.ProcessStarted == target.ProcessStarted;
        return await RecoverMatchedApp(target, item, seen, current, beforeTray).ConfigureAwait(false);
    }

    // Resume is tied to the exact process that was in front. Never resolve a
    // different process from the shortcut here, and never permit a cold launch.
    internal static async Task<(WindowActivation State, RunningWindow? Window)> ResumeConfirmed(
        GameConsoleEntry entry, RunningWindow previous, Func<bool> current, Func<Task> beforeTray)
    {
        if (!current() || !ProcessStillRunning(previous)) return (WindowActivation.Unavailable, null);
        var found = GameConsoleRun.FindResumeWindow(previous);
        if (found != null)
        {
            var result = await Restore(found, current).ConfigureAwait(false);
            if (result != WindowActivation.Background) return (result, found);
        }
        // Never invoke an icon for a shared application host, Steam itself
        // or a Java host on behalf of a game launched through another tool.
        if (!current() || previous.OwnerProcessId != previous.AppProcessId ||
            entry is not { Kind: GameConsoleKind.Apps, App: { } item } || !IsAppTarget(item.Target))
            return (WindowActivation.Unavailable, null);
        if (item.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) ShortcutPaths.TryRemove(item.Target, out _);
        var target = found ?? previous;
        var state = await RecoverMatchedApp(target, item, OwnsWindow(target), current, beforeTray).ConfigureAwait(false);
        if (!current() || !ProcessStillRunning(target)) return (WindowActivation.Unavailable, null);
        var window = VisibleForProcess(target);
        return (state == WindowActivation.Foreground && window == null ? WindowActivation.Unavailable : state, window);
    }

    static async Task<WindowActivation> RecoverMatchedApp(RunningWindow target, Item item, bool seen,
        Func<bool> current, Func<Task>? beforeTray)
    {
        if (!current()) return WindowActivation.Unavailable;
        var (path, model, started) = ProcessIdentity(target.AppProcessId);
        if (path.Length == 0 || SystemHosts.Contains(Path.GetFileName(path)) || started != target.ProcessStarted ||
            !Matches(item, new RunningApp(path, new Item("", model.Length > 0 ? AppsFolder + model : path),
                path, model, Array.Empty<RunningWindow>()))) return WindowActivation.Background;
        if (KnownClient(path) is { } client && !(item.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) &&
            ResolveShortcut(item.Target).HasArguments))
            return await RequestClientWindow(client, current).ConfigureAwait(false);
        // Never derive a tray command from a window caption, a user-assigned
        // shortcut name or a song title. Only the matched executable's identity.
        string[] names = new[] { Path.GetFileNameWithoutExtension(path), AppName(path, "") }
            .Where(s => s.Length >= 2).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return WindowActivation.Background;
        if (HasConflictingProcess(path)) return WindowActivation.Background;
        if (beforeTray != null)
        {
            nint foreground = GetForegroundWindow();
            await beforeTray().ConfigureAwait(false);
            if (!current()) return WindowActivation.Unavailable;
            var now = GetForegroundWindow();
            if (foreground != now)
            {
                // It may already have activated itself. Never move focus again.
                return now != 0 && ProcessStillRunning(target) && ReturnedWindow(target)?.Handle == now &&
                    !IsIconic(now) && current() ? WindowActivation.Foreground : WindowActivation.Unavailable;
            }
        }
        return await RecoverFromTray(target, names, seen, current).ConfigureAwait(false);
    }

    // Explorer owns the automation elements. If two installations could own
    // the same tooltip, a name alone is insufficient to disambiguate them.
    static bool HasConflictingProcess(string path)
    {
        using var owner = System.Diagnostics.Process.GetCurrentProcess();
        int session = owner.SessionId;
        var candidates = System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
        try
        {
            foreach (var process in candidates)
            {
                try
                {
                    if (process.SessionId != session || process.HasExited) continue;
                    var (otherPath, _, _) = ProcessIdentity((uint)process.Id);
                    if (!path.Equals(otherPath, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (System.ComponentModel.Win32Exception) { return true; }
                catch (InvalidOperationException) { }
            }
            return false;
        }
        finally { foreach (var process in candidates) process.Dispose(); }
    }

    sealed class TrayRequest(Func<bool> current)
    {
        internal Func<bool> Current = current;
        internal readonly TaskCompletionSource<WindowActivation> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Coalesce rapid presses (including a pin and a shortcut to the same process).
    // Only one user-requested UI Automation call runs at a time, never on a timer.
    static readonly Dictionary<(uint Pid, long Started), TrayRequest> restoring = new();
    static int shellBusy;

    static Task<WindowActivation> RecoverFromTray(RunningWindow window, string[] names, bool seen, Func<bool> current)
    {
        var key = (window.AppProcessId, window.ProcessStarted);
        TrayRequest request;
        lock (restoring)
        {
            if (!current()) return Task.FromResult(WindowActivation.Unavailable);
            if (restoring.TryGetValue(key, out var duplicate))
            {
                Volatile.Write(ref duplicate.Current, current);
                return duplicate.Done.Task;
            }
            restoring[key] = request = new(current);
        }
        _ = Run();
        return request.Done.Task;

        async Task Run()
        {
            WindowActivation result = WindowActivation.Background;
            try
            {
                bool Valid() => Volatile.Read(ref request.Current)() && ProcessStillRunning(window);
                result = await RecoverWindow(window, names, seen, Valid).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or
                UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException) { }
            finally
            {
                lock (restoring) restoring.Remove(key);
                request.Done.TrySetResult(result);
            }
        }
    }

    static async Task<WindowActivation> RecoverWindow(RunningWindow window, string[] names, bool seen, Func<bool> current)
    {
        if (!current()) return WindowActivation.Unavailable;
        var foreground = GetForegroundWindow();
        bool StillRequested()
        {
            if (!current()) return false;
            var now = GetForegroundWindow();
            return now == foreground || now != 0 && GetWindowThreadProcessId(now, out uint pid) != 0 &&
                pid == window.AppProcessId;
        }
        // Opening the compact tray can take several frames. If the application
        // restored itself meanwhile, invoking a toggle icon would hide it again.
        if (ReturnedWindow(window) is { } ready)
            return await Restore(ready, StillRequested).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref shellBusy, 1, 0) != 0) return WindowActivation.Busy;
        long expires = Environment.TickCount64 + TrayActivation.ShellBudgetMs;
        var invoke = Task.Run(() =>
        {
            try
            {
                return GetForegroundWindow() == foreground && TrayActivation.Invoke(names,
                    () => Environment.TickCount64 < expires && current(), () => ReturnedWindow(window) is null);
            }
            finally { Volatile.Write(ref shellBusy, 0); }
        });
        // A provider can expose the requested window before its call returns.
        // Observe only this process, without blocking the dispatcher or issuing
        // a second invoke. The busy flag stays held until the provider returns.
        while (!invoke.IsCompleted)
        {
            if (!current()) return WindowActivation.Unavailable;
            if (Environment.TickCount64 >= expires) return WindowActivation.Busy;
            await Task.WhenAny(invoke, Task.Delay(95)).ConfigureAwait(false);
            // The overflow flyout can briefly own focus while the window
            // appears. Wait for focus to return before trying to restore it.
            if (!invoke.IsCompleted && StillRequested() && VisibleForProcess(window) is { } appeared)
                return await Restore(appeared, StillRequested).ConfigureAwait(false);
        }
        bool invoked = await invoke.ConfigureAwait(false);
        if (!current()) return WindowActivation.Unavailable;

        // Some apps destroy their main HWND on close. A tray callback can recreate
        // it, but only accept the original process instance, never a look-alike.
        if (invoked || ReturnedWindow(window) is not null)
        {
            foreach (int delay in new[] { 0, 40, 90, 150, 210, 280, 360 })
            {
                if (delay != 0) await Task.Delay(delay).ConfigureAwait(false);
                if (!current()) return WindowActivation.Unavailable;
                if (!StillRequested()) continue;
                var visible = VisibleForProcess(window);
                if (visible is not null) return await Restore(visible, StillRequested).ConfigureAwait(false);
            }
            return WindowActivation.Background;
        }
        if (!seen || !OwnsWindow(window) || !StillRequested()) return WindowActivation.Background;
        if (IsWindowVisible(window.Handle)) return await Restore(window, StillRequested).ConfigureAwait(false);
        // Fallback only for a formerly visible, unowned top-level window retained
        // in our own dock history. Never expose a hidden helper found on a cold scan.
        nint handle = window.Handle;
        int extended = GetWindowLong(handle, -20);
        if (window.OwnerProcessId != window.AppProcessId || GetWindow(handle, 4) != 0 ||
            (extended & (0x80 | 0x08000000)) != 0 || (GetWindowLong(handle, -16) & 0x40000000) != 0 ||
            DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0)
            return WindowActivation.Background;
        if (!WindowResponds(handle)) return WindowActivation.Busy;
        if (!StillRequested() || !OwnsWindow(window)) return WindowActivation.Unavailable;
        if (!IsWindowVisible(handle) && !ShowWindowAsync(handle, 4)) return WindowActivation.Background;
        for (int i = 0; i < 15 && !IsWindowVisible(handle); ++i) await Task.Delay(20).ConfigureAwait(false);
        return await Restore(window, StillRequested).ConfigureAwait(false);
    }

    // A selected, retained HWND must not be replaced by a visible sibling.
    // Search for a new main window only when the old HWND has disappeared.
    static RunningWindow? ReturnedWindow(RunningWindow window)
    {
        if (OwnsWindow(window)) return IsWindowVisible(window.Handle) ? window with { InBackground = false } : null;
        return window.OwnerProcessId == window.AppProcessId ? VisibleForProcess(window) : null;
    }

    static RunningWindow? VisibleForProcess(RunningWindow window)
    {
        if (OwnsWindow(window) && IsWindowVisible(window.Handle)) return window with { InBackground = false };
        RunningWindow? found = null;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || GetWindowThreadProcessId(handle, out uint pid) == 0 ||
                pid != window.AppProcessId || (GetWindowLong(handle, -20) & (0x80 | 0x08000000)) != 0 ||
                GetWindow(handle, 4) != 0 || (GetWindowLong(handle, -16) & 0x40000000) != 0 ||
                DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0) return true;
            var caption = new System.Text.StringBuilder(256);
            if (GetWindowText(handle, caption, caption.Capacity) == 0) return true;
            found = window with { Handle = handle, OwnerProcessId = pid, InBackground = false, Title = caption.ToString() };
            return false;
        }, 0);
        return found;
    }
}
