using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace Orbit;

sealed partial class OrbitSession
{
    // Measure real WPF surfaces without starting shell hooks, showing a window
    // or asking Explorer to change the desktop taskbar.
    internal static void CheckDockGeometry()
    {
        using var session = new OrbitSession(Application.Current, preview: true);
        var surface = new System.Windows.Controls.Border { Width = 430, Height = 68 };
        session.dock.Content = surface;
        double screen = SystemParameters.PrimaryScreenHeight;
        var work = new Rect(0, 0, 1500, screen - 48);
        void Check(string state, double expectedBottom)
        {
            if (session.DockBottom(work) != expectedBottom)
                throw new InvalidOperationException("Dock geometry: " + state);
        }
        Check("visible Windows taskbar", work.Bottom - 8);
        session.compact = true;
        Check("compact desktop", screen - 3);
        session.fullscreen = true;
        Check("second monitor or borderless work-area game", work.Bottom - 8);
        session.fullscreenCoversPrimary = true;
        session.compact = false; // background shell cleanup has already run
        Check("fullscreen primary after taskbar restore", screen - 3);
        session.fullscreenPeek = true;
        session.PlaceWindows();
        if (session.dock.Top + session.dockHeight != screen - 3 ||
            session.launcher.Top + session.launcher.Height > session.dock.Top)
            throw new InvalidOperationException("Dock geometry: menu over fullscreen");
        surface.Height = 90;
        session.MaintainWindows();
        if (session.dockHeight != 90 || session.dock.Top + session.dockHeight != screen - 3)
            throw new InvalidOperationException("Dock geometry: remeasure while game is paused");
        session.fullscreenCoversPrimary = false;
        session.MaintainWindows();
        if (session.dock.Top + session.dockHeight != SystemParameters.WorkArea.Bottom - 8)
            throw new InvalidOperationException("Dock geometry: return to work area");
        session.fullscreen = false;
        Check("desktop after game", work.Bottom - 8);
        Console.WriteLine("Dock geometry: compact, ordinary, fullscreen, secondary display, resize and desktop return passed.");
    }
}

// All three processes use a hidden fixture HWND in a unique temporary directory.
// Never resolve the desktop's taskbar, start Explorer, or change the user's focus.
static class TaskbarRecoveryChecks
{
    static nint TestBar() => (nint)long.Parse(File.ReadAllText("bar.hwnd"));
    static Taskbar.RectI Mask(int top) => new() { Left = 540, Top = top, Right = 720, Bottom = 48 };

    internal static int? FixtureProcess(string[] args)
    {
        if (args is ["--watch-taskbar", var parent, var id])
        {
            if (File.Exists("stop-guard"))
            {
                using var ready = EventWaitHandle.OpenExisting($@"Local\Orbit.Taskbar.{parent}.{id}.Ready");
                ready.Set();
                if (!Wait("clipped")) return 5;
            }
            else TaskbarRecovery.Watch(int.Parse(parent), Guid.ParseExact(id, "N"), TestBar);
            File.WriteAllText("restored", "");
            return 0;
        }
        if (args is ["--test-recover"])
        {
            TaskbarRecovery.RecoverPrevious(TestBar, Environment.CurrentDirectory);
            return 0;
        }
        if (args is not ["--test-clip", var mode]) return null;
        var guard = new TaskbarRecovery(TestBar, Environment.CurrentDirectory);
        var bar = TestBar();
        var deadline = Environment.TickCount64 + 7500;
        while (!guard.Apply(bar, Mask(0)))
        {
            if (Environment.TickCount64 > deadline) return 2;
            Thread.Sleep(20);
        }
        if (!guard.Apply(bar, Mask(24)) || mode != "relaunch-visible" && !guard.Apply(bar, Mask(48))) return 3;
        File.WriteAllText("clipped", "");
        if (!Wait("release")) return 4;
        if (mode == "clean") guard.Dispose();
        if (mode == "lost")
        {
            // The helper has exited, with the last geometry unchanged.
            while (guard.Apply(bar, Mask(48)))
            {
                if (Environment.TickCount64 > deadline) return 6;
                Thread.Sleep(20);
            }
            guard.Dispose();
        }
        // All other cases intentionally leave without disposing the guard or running any cleanup.
        return 0;
    }

    static bool Wait(string name)
    {
        long deadline = Environment.TickCount64 + 10000;
        while (!File.Exists(name))
        {
            if (Environment.TickCount64 > deadline) return false;
            Thread.Sleep(20);
        }
        return true;
    }

    internal static async Task Run()
    {
        OrbitSession.CheckDockGeometry();
        foreach (string mode in new[] { "clean", "abrupt", "plain", "changed", "replacement", "lost",
            "relaunch", "relaunch-plain", "relaunch-visible", "relaunch-changed", "relaunch-replacement",
            "relaunch-unmarked", "relaunch-truncated", "relaunch-invalid", "relaunch-reused" })
        {
            bool restart = mode.StartsWith("relaunch", StringComparison.Ordinal);
            string scenario = mode.Replace("relaunch-", "");
            int clipped = scenario == "visible" ? 5 : 3;
            string dir = Directory.CreateDirectory("recovery-" + mode).FullName;
            string FileAt(string file) => Path.Combine(dir, file);
            var first = new Window { ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None };
            var second = new Window { ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None };
            nint bar = new WindowInteropHelper(first).EnsureHandle();
            nint other = new WindowInteropHelper(second).EnsureHandle();
            try
            {
                SetShape(bar, scenario == "plain" ? 0 : 1);
                SetShape(other, 2);
                File.WriteAllText(FileAt("bar.hwnd"), bar.ToString());
                if (restart || mode == "lost") File.WriteAllText(FileAt("stop-guard"), "");
                using var owner = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--test-clip " + mode)
                {
                    WorkingDirectory = dir, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true
                })!;
                await GameConsoleChecks.Until(() => File.Exists(FileAt("clipped")) || owner.HasExited);
                if (owner.HasExited || !ShapeEquals(bar, clipped))
                    throw new InvalidOperationException($"Failed to clip fixture in {mode} (exit {(owner.HasExited ? owner.ExitCode : -1)}).");
                if (scenario == "changed") SetShape(bar, 4);
                if (scenario == "replacement") File.WriteAllText(FileAt("bar.hwnd"), other.ToString());
                if (scenario == "unmarked" && RemoveProp(bar, TaskbarRecovery.Marker) == 0)
                    throw new InvalidOperationException("Missing fixture recovery marker.");
                if (restart || mode == "lost") await GameConsoleChecks.Until(() => File.Exists(FileAt("restored")));
                if (mode == "relaunch")
                {
                    await Relaunch(dir);
                    if (!ShapeEquals(bar, clipped)) throw new InvalidOperationException("Recovered over a live Orbit owner.");
                }
                File.WriteAllText(FileAt("release"), "");
                await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
                await GameConsoleChecks.Until(() => File.Exists(FileAt("restored")));
                if (restart)
                {
                    if (!ShapeEquals(bar, scenario == "changed" ? 4 : clipped))
                        throw new InvalidOperationException("Expected a stranded fixture mask before relaunch.");
                    if (scenario is "truncated" or "invalid" or "reused")
                    {
                        string snapshot = Directory.GetFiles(dir, "taskbar-v1-*.bin") is [var path] ? path :
                            throw new InvalidOperationException("Expected one recovery file per session.");
                        var original = File.ReadAllBytes(snapshot);
                        var damaged = (byte[])original.Clone();
                        if (scenario == "truncated") Array.Resize(ref damaged, 17);
                        if (scenario == "invalid") damaged[64] ^= 0xff; // RGNDATAHEADER.dwSize
                        if (scenario == "reused") damaged[48] ^= 1; // Different process creation time.
                        File.WriteAllBytes(snapshot, damaged);
                        await Relaunch(dir);
                        if (!ShapeEquals(bar, clipped) || GetProp(bar, TaskbarRecovery.Marker) == 0)
                            throw new InvalidOperationException("Accepted a damaged or stale snapshot: " + scenario);
                        File.WriteAllBytes(snapshot, original);
                    }
                    await Relaunch(dir);
                }
                int expected = scenario switch { "plain" => 0, "changed" => 4, "replacement" or "unmarked" => 3, _ => 1 };
                if (owner.ExitCode != 0 || !ShapeEquals(bar, expected) || !ShapeEquals(other, 2))
                    throw new InvalidOperationException($"Taskbar recovery failed in {mode}, owner exit {owner.ExitCode}.");
                if (scenario != "replacement" && GetProp(bar, TaskbarRecovery.Marker) != 0)
                    throw new InvalidOperationException($"Stranded recovery marker in {mode}.");
                if (mode == "relaunch")
                {
                    SetShape(bar, 3);
                    await Relaunch(dir);
                    if (!ShapeEquals(bar, 3)) throw new InvalidOperationException("Replayed an already restored mask.");
                }
            }
            finally { first.Close(); second.Close(); }
        }
        Console.WriteLine("Taskbar fixture: 15 cases passed, including live owner, helper loss, dual exit, new launch, damaged data and external changes.");
    }

    static async Task Relaunch(string dir)
    {
        using var recovery = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--test-recover")
        {
            WorkingDirectory = dir, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true
        })!;
        await recovery.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
        if (recovery.ExitCode != 0) throw new InvalidOperationException("Recovery process failed.");
    }

    static nint Shape(int kind) => kind switch
    {
        0 => 0,
        3 => CreateRectRgn(0, 0, 0, 0),
        5 => CreateRoundRectRgn(540, 24, 721, 49, 21, 21),
        _ => CreateRoundRectRgn(10 * kind, 2, 720, 48, 9 + kind, 13)
    };

    static void SetShape(nint bar, int kind)
    {
        nint region = Shape(kind);
        if (SetWindowRgn(bar, region, false) != 0) return;
        if (region != 0) DeleteObject(region);
        throw new InvalidOperationException("Failed to prepare fixture region.");
    }

    static bool ShapeEquals(nint bar, int kind)
    {
        nint copy = Shape(3), expected = Shape(kind);
        try
        {
            int type = GetWindowRgn(bar, copy);
            return kind == 0 ? type == 0 : type != 0 && EqualRgn(copy, expected);
        }
        finally { DeleteObject(copy); if (expected != 0) DeleteObject(expected); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint GetProp(nint handle, string key);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint RemoveProp(nint handle, string key);
    [DllImport("user32.dll")] static extern int SetWindowRgn(nint handle, nint region, bool redraw);
    [DllImport("user32.dll")] static extern int GetWindowRgn(nint bar, nint region);
    [DllImport("gdi32.dll")] static extern bool EqualRgn(nint left, nint right);
    [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
}
