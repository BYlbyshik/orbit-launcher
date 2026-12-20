using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace Orbit;

sealed class Taskbar : IDisposable
{
    readonly string stateName = $@"Local\Orbit.Taskbar.{Environment.ProcessId}";
    EventWaitHandle? armed;
    EventWaitHandle? ready;
    Process? watchdog;
    nint clipped;
    RectI lastRegion;

    RectI trayBounds;

    public bool TryCompact(double reveal)
    {
        nint bar = FindWindow("Shell_TrayWnd", null);
        nint tray = FindWindowEx(bar, 0, "TrayNotifyWnd", null);
        var screen = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        if (bar == 0 || tray == 0 || !GetWindowRect(bar, out var bounds) ||
            !GetWindowRect(tray, out var notify) || bounds.Bottom != screen.Bottom ||
            bounds.Right - bounds.Left < 600 || bounds.Bottom - bounds.Top is < 25 or > 120 ||
            notify.Left <= bounds.Left + (bounds.Right - bounds.Left) / 2 || notify.Right > bounds.Right ||
            notify.Bottom <= bounds.Top || notify.Top >= bounds.Bottom)
        {
            Restore();
            return false;
        }

        trayBounds = notify;
        int height = bounds.Bottom - bounds.Top;
        var region = new RectI
        {
            Left = Math.Max(0, notify.Left - bounds.Left - 10),
            Right = bounds.Right - bounds.Left,
            Top = height - (int)Math.Round(height * Math.Clamp(reveal, 0, 1)),
            Bottom = height
        };
        if (clipped == bar && region.Equals(lastRegion)) return true;
        if (clipped != bar) Restore();
        if (!StartWatchdog()) return false;
        nint mask = region.Top == region.Bottom
            ? CreateRectRgn(0, 0, 0, 0)
            : CreateRoundRectRgn(region.Left, region.Top, region.Right + 1, region.Bottom + 1, 21, 21);
        if (mask == 0) return false;
        armed!.Set();
        if (SetWindowRgn(bar, mask, true) == 0)
        {
            if (clipped != bar) armed.Reset();
            DeleteObject(mask);
            return clipped == bar;
        }

        clipped = bar;
        lastRegion = region;
        return true;
    }

    public bool IsNear(System.Drawing.Point cursor, bool expanded)
    {
        if (trayBounds.Right <= trayBounds.Left) return false;
        int margin = expanded ? 36 : 20;
        return cursor.X >= trayBounds.Left - margin && cursor.X < trayBounds.Right + margin &&
               cursor.Y >= trayBounds.Top - (expanded ? 54 : 26) && cursor.Y < trayBounds.Bottom;
    }

    bool StartWatchdog()
    {
        if (watchdog is { HasExited: false }) return ready?.WaitOne(0) == true;
        watchdog?.Dispose();
        string? executable = Environment.ProcessPath;
        if (executable is null || System.IO.Path.GetFileNameWithoutExtension(executable)
            .Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            armed ??= new EventWaitHandle(false, EventResetMode.ManualReset, stateName);
            ready ??= new EventWaitHandle(false, EventResetMode.ManualReset, stateName + ".Ready");
            ready.Reset();
            watchdog = Process.Start(new ProcessStartInfo(executable, $"--watch-taskbar {Environment.ProcessId}")
            { UseShellExecute = false, CreateNoWindow = true });
            return watchdog is not null && ready.WaitOne(100);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or UnauthorizedAccessException) { return false; }
    }

    public static void Watch(int pid)
    {
        try
        {
            using var armed = EventWaitHandle.OpenExisting($@"Local\Orbit.Taskbar.{pid}");
            using var ready = EventWaitHandle.OpenExisting($@"Local\Orbit.Taskbar.{pid}.Ready");
            ready.Set();
            try
            {
                using var owner = Process.GetProcessById(pid);
                owner.WaitForExit();
            }
            catch (ArgumentException) { }
            if (armed.WaitOne(0)) Clear(FindWindow("Shell_TrayWnd", null));
        }
        catch (WaitHandleCannotBeOpenedException) { }
    }

    public void Disable() => Restore();

    void Restore()
    {
        if (clipped == 0 || !Clear(clipped)) return;
        clipped = 0;
        armed?.Reset();
    }

    static bool Clear(nint handle) => handle == 0 || !IsWindow(handle) ||
        (handle == FindWindow("Shell_TrayWnd", null) && SetWindowRgn(handle, 0, true) != 0);

    public void Dispose()
    {
        Restore();
        watchdog?.Dispose();
        armed?.Dispose();
        ready?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RectI { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern nint FindWindow(string cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string cls, string? name);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint handle, out RectI rect);
    [DllImport("user32.dll")] static extern bool IsWindow(nint handle);
    [DllImport("user32.dll")] static extern int SetWindowRgn(nint handle, nint region, bool redraw);
    [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
}

static class Native
{
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(nint handle, int id, uint mods, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(nint handle, int id);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint handle, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool SystemParametersInfo(uint action, uint param, string value, uint flags);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint handle, out Taskbar.RectI rect);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint handle, int attribute, out int value, int size);

    [DllImport("user32.dll")] static extern int SetWindowLong(nint handle, int index, int value);

    internal static void MakeOverlayClickThrough(nint handle)
    {
        const int extendedStyle = -20;
        const int noActivate = 0x08000000;
        const int transparent = 0x20;
        SetWindowLong(handle, extendedStyle, GetWindowLong(handle, extendedStyle) | noActivate | transparent);
    }

    internal static void PlaceOverlay(nint handle, Point center)
    {
        if (!GetWindowRect(handle, out var current)) return;
        int left = (int)Math.Round(center.X - (current.Right - current.Left) / 2d);
        int top = (int)Math.Round(center.Y - (current.Bottom - current.Top) / 2d);
        SetWindowPos(handle, 0, left, top, 0, 0, 0x15);
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    internal static void SetDarkTitle(Window window, bool dark)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        int enabled = dark ? 1 : 0;
        if (handle != 0) DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
    }

    public static void Back(Window window)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        nint desktop = GetShellWindow();
        if (handle == 0 || desktop == 0) return;
        nint aboveDesktop = GetWindow(desktop, 3);
        if (aboveDesktop == handle) return;
        if (aboveDesktop != 0 && (GetWindowLong(aboveDesktop, -20) & 8) != 0) aboveDesktop = 0;
        SetWindowPos(handle, aboveDesktop, 0, 0, 0, 0, 0x13);
    }

    public static bool HasFullscreenWindow(nint dock, nint launcher)
    {
        nint active = GetForegroundWindow();
        if (active == 0 || active == dock || active == launcher ||
            active == Taskbar.FindWindow("Progman", null) || active == Taskbar.FindWindow("WorkerW", null) ||
            active == Taskbar.FindWindow("Shell_TrayWnd", null) ||
            !GetWindowRect(active, out var rect) || DwmGetWindowAttribute(active, 14, out var cloaked, 4) == 0 && cloaked != 0)
            return false;
        var screen = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        return rect.Left <= screen.Left && rect.Top <= screen.Top && rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
    }
}
