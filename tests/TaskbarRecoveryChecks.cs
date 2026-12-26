using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace Orbit;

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
        if (args is not ["--test-clip", var mode]) return null;
        var guard = new TaskbarRecovery(TestBar);
        var bar = TestBar();
        var deadline = Environment.TickCount64 + 7500;
        while (!guard.Apply(bar, Mask(0)))
        {
            if (Environment.TickCount64 > deadline) return 2;
            Thread.Sleep(20);
        }
        if (!guard.Apply(bar, Mask(24)) || !guard.Apply(bar, Mask(48))) return 3;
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
        foreach (string mode in new[] { "clean", "abrupt", "plain", "changed", "replacement", "lost" })
        {
            string dir = Directory.CreateDirectory("recovery-" + mode).FullName;
            string FileAt(string file) => Path.Combine(dir, file);
            var first = new Window { ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None };
            var second = new Window { ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None };
            nint bar = new WindowInteropHelper(first).EnsureHandle();
            nint other = new WindowInteropHelper(second).EnsureHandle();
            try
            {
                SetShape(bar, mode == "plain" ? 0 : 1);
                SetShape(other, 2);
                File.WriteAllText(FileAt("bar.hwnd"), bar.ToString());
                if (mode == "lost") File.WriteAllText(FileAt("stop-guard"), "");
                using var owner = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--test-clip " + mode)
                {
                    WorkingDirectory = dir, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true
                })!;
                await GameConsoleChecks.Until(() => File.Exists(FileAt("clipped")) || owner.HasExited);
                if (owner.HasExited || !ShapeEquals(bar, 3))
                    throw new InvalidOperationException($"Failed to clip fixture in {mode} (exit {(owner.HasExited ? owner.ExitCode : -1)}).");
                if (mode == "changed") SetShape(bar, 4);
                if (mode == "replacement") File.WriteAllText(FileAt("bar.hwnd"), other.ToString());
                if (mode == "lost") await GameConsoleChecks.Until(() => File.Exists(FileAt("restored")));
                File.WriteAllText(FileAt("release"), "");
                await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
                await GameConsoleChecks.Until(() => File.Exists(FileAt("restored")));
                int expected = mode switch { "plain" => 0, "changed" => 4, "replacement" => 3, _ => 1 };
                if (owner.ExitCode != 0 || !ShapeEquals(bar, expected) || !ShapeEquals(other, 2))
                    throw new InvalidOperationException($"Taskbar recovery failed in {mode}, owner exit {owner.ExitCode}.");
            }
            finally { first.Close(); second.Close(); }
        }
        Console.WriteLine("Taskbar fixture: clean exit, unclean exit, plain and shaped windows, external change, replacement and helper loss passed.");
    }

    static nint Shape(int kind) => kind switch
    {
        0 => 0,
        3 => CreateRectRgn(0, 0, 0, 0),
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

    [DllImport("user32.dll")] static extern int SetWindowRgn(nint handle, nint region, bool redraw);
    [DllImport("user32.dll")] static extern int GetWindowRgn(nint bar, nint region);
    [DllImport("gdi32.dll")] static extern bool EqualRgn(nint left, nint right);
    [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
}
