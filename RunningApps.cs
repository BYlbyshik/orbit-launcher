using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;

namespace Orbit;

record RunningWindow(nint Handle, string Title)
{
    public uint OwnerProcessId { get; init; }
    public uint AppProcessId { get; init; }
    public long ProcessStarted { get; init; }
    public bool InBackground { get; init; }
}
record RunningApp(string Key, Item Item, string Executable, string ModelId, IReadOnlyList<RunningWindow> Windows);

enum WindowActivation { Unavailable, Foreground, AttentionRequired, Background, Busy, Ambiguous }

static partial class RunningApps
{
    const string AppsFolder = @"shell:AppsFolder\";
    static readonly ConcurrentDictionary<string, string> AppNames = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, ShortcutDestination> ShortcutPaths = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<RunningApp> Snapshot() => Snapshot(null);

    internal static bool CanPreview(RunningWindow window) =>
        !window.InBackground && window.OwnerProcessId != 0 && IsWindowVisible(window.Handle) &&
        GetWindowThreadProcessId(window.Handle, out uint pid) != 0 && pid == window.OwnerProcessId &&
        (DwmGetWindowAttribute(window.Handle, 14, out int cloaked, sizeof(int)) != 0 || cloaked == 0);

    internal static bool ClosePreview(RunningWindow window) => CanPreview(window) && OwnsWindow(window) && Close(window);

    internal static RunningApp? InspectGameWindow(nint window)
    {
        if (window == 0 || !IsWindowVisible(window) || IsIconic(window) ||
            GetWindowThreadProcessId(window, out uint pid) == 0 || pid == Environment.ProcessId) return null;
        var (path, modelId, started) = ProcessIdentity(pid);
        if (started <= 0 || path.Length == 0) return null;
        if (Path.GetFileName(path).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            return Snapshot().FirstOrDefault(app => app.Windows.Any(candidate => candidate.Handle == window));
        string target = modelId.Length > 0 ? AppsFolder + modelId : path;
        return new(target, new("", target), path, modelId, new[]
        {
            new RunningWindow(window, "") { OwnerProcessId = pid, AppProcessId = pid, ProcessStarted = started }
        });
    }

    internal static bool IsSameGameWindow(RunningWindow window) =>
        window.Handle != 0 && GetWindowThreadProcessId(window.Handle, out uint pid) != 0 && pid == window.OwnerProcessId;

    internal static bool GameProcessStillRunning(RunningWindow window) => ProcessStillRunning(window);



    static RunningWindow? PickWindow(RunningApp? group)
    {
        if (group is null) return null;
        var foreground = GetForegroundWindow();
        RunningWindow? firstVisible = null, firstHidden = null;
        foreach (var window in group.Windows)
        {
            if (!OwnsWindow(window)) continue;
            if (IsWindowVisible(window.Handle))
            {
                if (window.Handle == foreground) return window;
                firstVisible ??= window;
            }
            else firstHidden ??= window;
        }
        return firstVisible ?? firstHidden;
    }

    static bool OwnsWindow(RunningWindow window) =>
        window.Handle != 0 && GetWindowThreadProcessId(window.Handle, out uint owner) != 0 &&
        owner == window.OwnerProcessId && (window.ProcessStarted == 0 || ProcessStillRunning(window));

    static RunningWindow? BackgroundProcess(Item item, out bool uncertain)
    {
        uncertain = false;
        string target = ResolveLaunchKey(item);
        bool packaged = target.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase);
        if (!packaged && (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            SystemHosts.Contains(Path.GetFileName(target)))) return null;
        using var owner = Process.GetCurrentProcess();
        int session = owner.SessionId;
        RunningWindow? found = null;
        var processes = packaged ? Process.GetProcesses() : Process.GetProcessesByName(Path.GetFileNameWithoutExtension(target));
        foreach (var process in processes)
        {
            using (process)
            {
                if (found != null) continue;
                try
                {
                    if (process.Id == Environment.ProcessId || process.SessionId != session || process.HasExited) continue;
                    uint id = (uint)process.Id;
                    var (path, modelId, started) = ProcessIdentity(id);
                    if (started == 0 || path.Length == 0)
                    {
                        uncertain |= !packaged;
                        continue;
                    }
                    if (SystemHosts.Contains(Path.GetFileName(path))) continue;
                    if (packaged ? modelId.Length > 0 && target.Equals(AppsFolder + modelId, StringComparison.OrdinalIgnoreCase)
                        : Matches(item, new RunningApp(path, new Item("", path), path, modelId, Array.Empty<RunningWindow>())))
                        found = new(0, "") { InBackground = true, OwnerProcessId = id, AppProcessId = id, ProcessStarted = started };
                }
                catch (Win32Exception) { uncertain |= !packaged; }
                catch (InvalidOperationException) { } // Exited during enumeration.
            }
        }
        return found;
    }

    static bool IsAppTarget(string target) => target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
        target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase);

    internal static bool IsLaunchedBy(RunningWindow window, string executable)
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return false;
        var parents = new Dictionary<uint, uint>();
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(snapshot, ref entry)) return false;
        do { parents[entry.Process] = entry.Parent; } while (Process32Next(snapshot, ref entry));
        uint current = window.AppProcessId;
        long childStarted = window.ProcessStarted;
        for (int depth = 0; depth < 6 && parents.TryGetValue(current, out uint parent) && parent > 0 && parent != current; depth++)
        {
            var (path, _, started) = ProcessIdentity(parent);
            if (started <= 0 || started > childStarted) return false;
            if (string.Equals(path, executable, StringComparison.OrdinalIgnoreCase)) return true;
            current = parent;
            childStarted = started;
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry
    {
        internal uint Size, Usage, Process;
        internal nuint Heap;
        internal uint Module, Threads, Parent;
        internal int BasePriority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Executable;
    }

    [DllImport("kernel32.dll")] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW")] static extern bool Process32First(Microsoft.Win32.SafeHandles.SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW")] static extern bool Process32Next(Microsoft.Win32.SafeHandles.SafeFileHandle snapshot, ref ProcessEntry entry);

    static IReadOnlyList<RunningApp> Snapshot(Item? includeHiddenFor)
    {
        var entries = new Dictionary<string, RunningApp>(StringComparer.OrdinalIgnoreCase);
        var processes = new Dictionary<uint, (string Path, string ModelId, long Started)>();
        EnumWindows((window, _) =>
        {
            bool visible = IsWindowVisible(window);
            if (!visible && includeHiddenFor is null) return true;
            int style = GetWindowLong(window, -16);
            int extended = GetWindowLong(window, -20);
            bool task = (extended & 0x40000) != 0;
            if ((style & 0x40000000) != 0 || (extended & (0x80 | 0x08000000)) != 0 ||
                !task && (GetWindow(window, 4) != 0 || !visible && (style & 0x00CD0000) == 0)) return true;

            var title = new StringBuilder(512);
            if (GetWindowText(window, title, title.Capacity) == 0) return true;
            var kind = new StringBuilder(128);
            GetClassName(window, kind, kind.Capacity);
            string windowClass = kind.ToString();
            if (windowClass is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow" or "Ghost")
                return true;

            GetWindowThreadProcessId(window, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId) return true;
            uint ownerProcess = pid;
            if (windowClass == "ApplicationFrameWindow")
            {
                uint parent = pid;
                EnumChildWindows(window, (child, _) =>
                {
                    GetWindowThreadProcessId(child, out uint childPid);
                    if (childPid == 0 || childPid == parent) return true;
                    pid = childPid;
                    return false;
                }, 0);
            }

            if (!processes.TryGetValue(pid, out var identity))
                identity = processes[pid] = ProcessIdentity(pid);
            var (path, modelId, started) = identity;
            string? steam = SteamClientForHelper(path);
            string target = steam ?? (modelId.Length > 0 ? AppsFolder + modelId : path);
            if (!visible && (started <= 0 || SystemHosts.Contains(Path.GetFileName(path)))) return true;
            if (includeHiddenFor is not null &&
                !Matches(includeHiddenFor, new RunningApp(target, new Item("", target), path, modelId, Array.Empty<RunningWindow>())))
                return true;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            string key = target.Length == 0 ? $"window:{window}" : target;
            if (!entries.TryGetValue(key, out var group))
            {
                string name = steam != null ? "Steam" : AppName(path, title.ToString());
                group = new RunningApp(key, new Item(name, target), path, modelId, new List<RunningWindow>());
                entries.Add(key, group);
            }
            ((List<RunningWindow>)group.Windows).Add(new(window, title.ToString())
            {
                OwnerProcessId = ownerProcess, AppProcessId = pid, ProcessStarted = started, InBackground = !visible
            });
            return true;
        }, 0);
        return entries.Values.OrderBy(entry => entry.Item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static IReadOnlyList<RunningApp> IncludeBackground(IReadOnlyList<RunningApp> visible, IReadOnlyList<RunningApp> previous)
    {
        var result = visible.ToDictionary(group => group.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var old in previous)
        {
            result.TryGetValue(old.Key, out var current);
            var windows = current?.Windows.ToList() ?? new List<RunningWindow>();
            foreach (var before in old.Windows)
            {
                if (windows.Any(window => window.AppProcessId == before.AppProcessId && window.Handle == before.Handle)) continue;
                if (!ProcessStillRunning(before)) continue;
                if (before.Handle != 0 && GetWindowThreadProcessId(before.Handle, out uint owner) != 0 &&
                    owner == before.OwnerProcessId && !IsWindowVisible(before.Handle) &&
                    (DwmGetWindowAttribute(before.Handle, 14, out int cloaked, sizeof(int)) != 0 || cloaked == 0))
                {
                    windows.Add(before with { InBackground = true });
                }
                else if (current is null && !SystemHosts.Contains(Path.GetFileName(old.Executable)) &&
                    (before.Handle == 0 || !IsWindow(before.Handle)) &&
                    windows.All(window => window.AppProcessId != before.AppProcessId))
                    windows.Add(before with { InBackground = true, Handle = 0 });
            }
            if (windows.Count > 0) result[old.Key] = (current ?? old) with { Windows = windows };
        }
        return result.Values.OrderBy(entry => entry.Item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    static bool ProcessStillRunning(RunningWindow window)
    {
        if (!IsAppProcess(window)) return false;
        nint process = OpenProcess(0x1000, false, window.AppProcessId);
        if (process == 0) return false;
        try
        {
            return GetProcessTimes(process, out long started, out _, out _, out _) && started == window.ProcessStarted &&
                GetExitCodeProcess(process, out uint code) && code == 259;
        }
        finally { CloseHandle(process); }
    }

    internal static Point? WindowCenter(RunningWindow window)
    {
        var handle = window.Handle;
        if (handle == 0 || GetWindowThreadProcessId(handle, out uint pid) == 0 || pid != window.OwnerProcessId)
            return null;

        var screen = System.Windows.Forms.Screen.FromHandle(handle);
        Taskbar.RectI rect;
        if (IsIconic(handle))
        {
            var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
            if (!GetWindowPlacement(handle, ref placement)) return null;
            if ((placement.Flags & 2) != 0)
                return new Point(screen.WorkingArea.Left + screen.WorkingArea.Width / 2d,
                    screen.WorkingArea.Top + screen.WorkingArea.Height / 2d);
            rect = placement.Normal;
            if ((GetWindowLong(handle, -20) & 0x80) == 0)
            {
                int dx = screen.WorkingArea.Left - screen.Bounds.Left;
                int dy = screen.WorkingArea.Top - screen.Bounds.Top;
                rect.Left += dx; rect.Right += dx;
                rect.Top += dy; rect.Bottom += dy;
            }
        }
        else if (!Native.GetWindowRect(handle, out rect)) return null;

        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return null;
        var center = new Point(rect.Left + (rect.Right - rect.Left) / 2d, rect.Top + (rect.Bottom - rect.Top) / 2d);
        var pixel = new System.Drawing.Point((int)center.X, (int)center.Y);
        if (System.Windows.Forms.Screen.AllScreens.Any(display => display.Bounds.Contains(pixel))) return center;
        return new Point(Math.Clamp(center.X, screen.Bounds.Left, screen.Bounds.Right - 1),
            Math.Clamp(center.Y, screen.Bounds.Top, screen.Bounds.Bottom - 1));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowPlacement
    {
        internal int Length, Flags, ShowCommand;
        internal int MinX, MinY, MaxX, MaxY;
        internal Taskbar.RectI Normal;
    }

    [DllImport("user32.dll")]
    static extern bool GetWindowPlacement(nint window, ref WindowPlacement placement);

    internal static async Task<WindowActivation> Restore(RunningWindow window, Func<bool> current)
    {
        const int restore = 9;
        var handle = window.Handle;
        if (!current() || !OwnsWindow(window)) return WindowActivation.Unavailable;
        // A tray app owns the lifetime of its hidden surface.
        if (!IsWindowVisible(handle)) return WindowActivation.Background;

        nint target = ActivePopup(handle, window.OwnerProcessId);
        if (!WindowResponds(target))
            return OwnsWindow(window) ? WindowActivation.Busy : WindowActivation.Unavailable;
        if (!current() || !OwnsWindow(window)) return WindowActivation.Unavailable;
        if (!IsWindowVisible(handle)) return WindowActivation.Background;
        if (IsIconic(handle))
        {
            if (ShowWindowAsync(handle, restore))
            {
                long deadline = Environment.TickCount64 + 240;
                while (IsIconic(handle) && Environment.TickCount64 < deadline)
                {
                    await Task.Delay(20).ConfigureAwait(false);
                    if (!current() || !OwnsWindow(window)) return WindowActivation.Unavailable;
                }
            }
            if (IsIconic(handle))
                return RequestAttention(handle);
        }

        if (!current() || !OwnsWindow(window)) return WindowActivation.Unavailable;
        if (!IsWindowVisible(handle)) return WindowActivation.Background;
        target = ActivePopup(handle, window.OwnerProcessId);
        if (GetForegroundWindow() == target || SetForegroundWindow(target))
        {
            if (!current() || !OwnsWindow(window)) return WindowActivation.Unavailable;
            if (!IsWindowVisible(handle)) return WindowActivation.Background;
            if (!IsIconic(handle)) return WindowActivation.Foreground;
        }
        return RequestAttention(target);
    }

    static nint ActivePopup(nint handle, uint owner)
    {
        nint popup = GetLastActivePopup(handle);
        return popup != 0 && IsWindowVisible(popup) && GetWindowThreadProcessId(popup, out uint pid) != 0 &&
            pid == owner ? popup : handle;
    }

    static bool WindowResponds(nint handle)
    {
        const uint msgNull = 0;
        const uint blockAbortIfHungErrorOnExit = 0x23;
        return SendMessageTimeout(handle, msgNull, 0, 0, blockAbortIfHungErrorOnExit, 90, out _) != 0;
    }

    static WindowActivation RequestAttention(nint handle)
    {
        var info = new FlashInfo { Size = Marshal.SizeOf<FlashInfo>(), Window = handle, Flags = 2, Count = 2 };
        FlashWindowEx(ref info);
        return WindowActivation.AttentionRequired;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FlashInfo
    {
        internal int Size;
        internal nint Window;
        internal uint Flags, Count, Timeout;
    }

    static (string Path, string ModelId, long Started) ProcessIdentity(uint id)
    {
        nint process = OpenProcess(0x1000, false, id);
        if (process == 0) return ("", "", 0);
        try
        {
            var name = new StringBuilder(512);
            int length = name.Capacity;
            bool found = QueryFullProcessImageName(process, 0, name, ref length);
            if (!found && Marshal.GetLastWin32Error() == 122) // ERROR_INSUFFICIENT_BUFFER
            {
                name = new StringBuilder(32768);
                length = name.Capacity;
                found = QueryFullProcessImageName(process, 0, name, ref length);
            }
            string path = found ? name.ToString() : "";
            var model = new StringBuilder(512);
            uint modelLength = (uint)model.Capacity;
            GetProcessTimes(process, out long started, out _, out _, out _);
            return (path, GetApplicationUserModelId(process, ref modelLength, model) == 0 ? model.ToString() : "", started);
        }
        finally { CloseHandle(process); }
    }

    // Audio scans need only an exact path match and the lifetime of the process that owns it.
    // A longer executable name cannot be a match, so this also bounds the per-session allocation.
    internal static long MatchingProcessStart(uint id, string path)
    {
        nint process = OpenProcess(0x1000, false, id);
        if (process == 0) return 0;
        try
        {
            var name = new StringBuilder(path.Length + 1);
            int length = name.Capacity;
            if (!QueryFullProcessImageName(process, 0, name, ref length) || length != path.Length ||
                !path.Equals(name.ToString(), StringComparison.OrdinalIgnoreCase)) return 0;
            return GetProcessTimes(process, out long started, out _, out _, out _) ? started : 0;
        }
        finally { CloseHandle(process); }
    }

    static string AppName(string path, string fallback)
    {
        if (path.Length == 0) return fallback;
        if (AppNames.TryGetValue(path, out string? saved)) return saved;
        string? description = null;
        try { description = FileVersionInfo.GetVersionInfo(path).FileDescription; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { }
        return AppNames[path] = string.IsNullOrWhiteSpace(description) ? Path.GetFileNameWithoutExtension(path) : description;
    }

    // Never attach close/terminate actions to an arbitrary helper in a game's folder.
    // Separate process tiles remain visible when the pin cannot identify a single group.
    internal static RunningApp? DockGroup(Item pin, IReadOnlyList<RunningApp> groups)
    {
        if (!pin.Target.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            return groups.FirstOrDefault(group => Matches(pin, group));
        RunningApp? match = null;
        foreach (var group in groups)
        {
            if (!Matches(pin, group)) continue;
            if (match != null || group.Windows.Select(w => w.AppProcessId).Distinct().Skip(1).Any()) return null;
            match = group;
        }
        return match;
    }

    public static bool Matches(Item pin, RunningApp app)
    {
        string target = pin.Target;
        if (string.Equals(target, app.Item.Target, StringComparison.OrdinalIgnoreCase)) return target.Length > 0;
        if (target.Equals(SteamMain, StringComparison.OrdinalIgnoreCase))
            return SteamClientForHelper(app.Executable) != null ||
                app.Executable.Equals(Path.Combine(Catalog.SteamRoot(),"steam.exe"),StringComparison.OrdinalIgnoreCase);
        if (target.StartsWith("steam:", StringComparison.OrdinalIgnoreCase))
            return Catalog.SteamFolder(pin) is { Length: > 0 } directory && GameConsoleRun.IsBelow(app.Executable, directory);
        if (target.Equals("calculator:", StringComparison.OrdinalIgnoreCase))
            return app.ModelId.StartsWith("Microsoft.WindowsCalculator_", StringComparison.OrdinalIgnoreCase);
        if (target.Equals("ms-settings:", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileName(app.Executable).Equals("SystemSettings.exe", StringComparison.OrdinalIgnoreCase);

        if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var link = ResolveShortcut(target);
            if (link.Versioned) return link.MatchesVersion(app.Executable);
            if (link.HasArguments && Path.GetFileName(link.Executable).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
                return false;
            target = link.Executable;
        }
        if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || app.Executable.Length == 0) return false;
        target = Environment.ExpandEnvironmentVariables(target);
        if (Path.IsPathRooted(target))
            return string.Equals(target, app.Executable, StringComparison.OrdinalIgnoreCase) ||
                (Path.GetFileName(target).Equals("steam.exe", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(target, SteamClientForHelper(app.Executable), StringComparison.OrdinalIgnoreCase));
        return string.Equals(Path.GetFileName(target), Path.GetFileName(app.Executable), StringComparison.OrdinalIgnoreCase);
    }

    // Squirrel shortcuts point to Update.exe --processStart "Name.exe".
    // Derive an identity for matching only. Launch still uses the original
    // shortcut, and arbitrary arguments never become executable paths.
    internal readonly record struct ShortcutDestination(string Executable, bool Versioned = false, bool HasArguments = false)
    {
        internal bool MatchesVersion(string file)
        {
            if (!Versioned || !Path.IsPathFullyQualified(file) ||
                !Path.GetFileName(Executable).Equals(Path.GetFileName(file), StringComparison.OrdinalIgnoreCase))
                return false;
            string? parent = Path.GetDirectoryName(file);
            var folder = Path.GetFileName(parent);
            return folder is { Length: > 4 } && folder.StartsWith("app-", StringComparison.OrdinalIgnoreCase) &&
                Version.TryParse(folder[4..].Split('-', 2)[0], out _) &&
                string.Equals(Path.GetDirectoryName(parent), Path.GetDirectoryName(Executable), StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static ShortcutDestination UpdaterDestination(string updater, string arguments)
    {
        const string option = "--processStart";
        var plain = new ShortcutDestination(updater);
        if (!Path.IsPathFullyQualified(updater) || !Path.GetFileName(updater).Equals("Update.exe", StringComparison.OrdinalIgnoreCase))
            return plain;
        string args = arguments.TrimStart();
        if (args.Length <= option.Length || !args.StartsWith(option, StringComparison.OrdinalIgnoreCase) ||
            args[option.Length] is not (' ' or '=' or '\t')) return plain;
        args = args[(option.Length + 1)..].TrimStart();
        int end = args.StartsWith('"') ? args.IndexOf('"', 1) : args.IndexOfAny(new[] { ' ', '\t' });
        if (args.StartsWith('"') && (end < 2 || end + 1 < args.Length && !char.IsWhiteSpace(args[end + 1]))) return plain;
        string name = args.StartsWith('"') ? args[1..end] : end < 0 ? args : args[..end];
        if (name.Length <= 4 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Equals("Update.exe", StringComparison.OrdinalIgnoreCase)) return plain;
        return new(Path.Combine(Path.GetDirectoryName(updater)!, name), true);
    }

    internal static bool CanShowLocation(Item item) =>
        Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(item.Target)) ||
        Catalog.SteamFolder(item) is { Length: > 0 };

    // Resolve links and check the filesystem on a worker, never when the
    // menu opens. A broken shortcut can still be selected for inspection.
    internal static ProcessStartInfo? ExplorerLocation(Item item)
    {
        string? steam = Catalog.SteamFolder(item);
        string path = steam ?? Environment.ExpandEnvironmentVariables(item.Target);
        if (!Path.IsPathFullyQualified(path) || path.Contains('"')) return null;
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            string destination = Environment.ExpandEnvironmentVariables(ResolveShortcut(path).Executable);
            if (Path.IsPathFullyQualified(destination) && !destination.Contains('"') &&
                (File.Exists(destination) || Directory.Exists(destination))) path = destination;
        }
        bool folder = Directory.Exists(path);
        if (!folder && !File.Exists(path)) return null;
        var explorer = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { UseShellExecute = false };
        // Quote the entire path, including commas and spaces. Opening the
        // location must never execute the shortcut or its arguments.
        if (folder && (steam != null || Path.GetPathRoot(path) == path)) explorer.ArgumentList.Add(path);
        else explorer.Arguments = "/select,\"" + Path.TrimEndingDirectorySeparator(path) + "\"";
        return explorer;
    }

    internal static bool ShowLocation(Item item)
    {
        try
        {
            if (ExplorerLocation(item) is not { } info) return false;
            using var explorer = Process.Start(info);
            return explorer != null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or NotSupportedException or COMException) { return false; }
    }

    static ShortcutDestination ResolveShortcut(string path)
    {
        if (ShortcutPaths.TryGetValue(path, out var saved)) return saved;
        var resolved = new ShortcutDestination("");
        object? shell = null;
        object? link = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
            link = ((dynamic)shell!).CreateShortcut(path);
            string target = (string)((dynamic)link!).TargetPath ?? "";
            resolved = Path.GetFileName(target).Equals("Update.exe", StringComparison.OrdinalIgnoreCase)
                ? UpdaterDestination(target, (string)((dynamic)link!).Arguments ?? "") :
                new ShortcutDestination(target, HasArguments: !string.IsNullOrWhiteSpace((string?)((dynamic)link!).Arguments));
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or ArgumentNullException) { }
        finally
        {
            if (link is not null && Marshal.IsComObject(link)) Marshal.ReleaseComObject(link);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
        if (resolved.Executable.Length != 0) ShortcutPaths[path] = resolved;
        return resolved;
    }

    public static bool Close(RunningWindow window) =>
        window.OwnerProcessId != 0 && GetWindowThreadProcessId(window.Handle, out uint pid) != 0 &&
        pid == window.OwnerProcessId && PostMessage(window.Handle, 0x0010, 0, 0);

    static readonly HashSet<string> SystemHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "ApplicationFrameHost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
        "SearchHost.exe", "SearchApp.exe", "RuntimeBroker.exe", "sihost.exe", "dwm.exe",
        "winlogon.exe", "wininit.exe", "csrss.exe", "lsass.exe", "services.exe", "svchost.exe", "taskhostw.exe"
    };

    public static bool CanTerminate(RunningApp app) =>
        app.Executable.Length > 0 && SteamClientForHelper(app.Executable) == null && !SystemHosts.Contains(Path.GetFileName(app.Executable))
        && app.Windows.Any(IsAppProcess);

    static bool IsAppProcess(RunningWindow window) => window.AppProcessId > 4 &&
        window.AppProcessId != Environment.ProcessId && window.ProcessStarted > 0;

    public static (int Requested, int Failed) Terminate(RunningApp app)
    {
        if (!CanTerminate(app)) return (0, 0);
        int requested = 0, failed = 0;
        foreach (var window in app.Windows.Where(IsAppProcess).DistinctBy(window => window.AppProcessId))
        {
            nint process = OpenProcess(0x1001, false, window.AppProcessId);
            if (process == 0) { failed++; continue; }
            try
            {
                if (GetProcessTimes(process, out long started, out _, out _, out _)
                    && started == window.ProcessStarted && TerminateProcess(process, 1)) requested++;
                else failed++;
            }
            finally { CloseHandle(process); }
        }
        return (requested, failed);
    }

     [return: MarshalAs(UnmanagedType.Bool)]
    delegate bool WindowVisitor(nint window, nint state);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor visitor, nint state);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint window, WindowVisitor visitor, nint state);
    [DllImport("user32.dll")] static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern nint GetLastActivePopup(nint window);
    [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FlashInfo info);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true)]
    static extern nint SendMessageTimeout(nint window, uint message, nuint wParam, nint lParam,
        uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder text, int length);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(nint process, out long started, out long exit,
        out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(nint process, uint exitCode);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint process, out uint exitCode);
    [DllImport("user32.dll")] static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(nint process, int flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int GetApplicationUserModelId(nint process, ref uint length, StringBuilder modelId);
}
