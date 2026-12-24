using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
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
    long nextWatchdogAttempt;
    RectI lastRegion;

    RectI trayBounds;

    public bool TryCompact(double reveal)
    {
        nint bar = FindWindow("Shell_TrayWnd", null);
        nint tray = bar == 0 ? 0 : FindWindowEx(bar, 0, "TrayNotifyWnd", null);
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
        long now = Environment.TickCount64;
        if (now < nextWatchdogAttempt) return false;
        nextWatchdogAttempt = now + 5000;
        watchdog?.Dispose();
        watchdog = null;
        string? executable = Environment.ProcessPath;
        if (executable is null || System.IO.Path.GetFileNameWithoutExtension(executable)
            .Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            armed ??= new EventWaitHandle(false, EventResetMode.ManualReset, stateName);
            ready ??= new EventWaitHandle(false, EventResetMode.ManualReset, stateName + ".Ready");
            ready.Reset();
            watchdog = Process.Start(new ProcessStartInfo(executable, $"--watch-taskbar {Environment.ProcessId}")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
            return watchdog is not null && ready.WaitOne(0);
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
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint handle, out Taskbar.RectI rect);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint handle, int attribute, out int value, int size);

    [DllImport("user32.dll")] static extern int SetWindowLong(nint handle, int index, int value);

    internal static void MakeOverlayNoActivate(nint handle) => SetOverlayStyle(handle, 0);

    internal static void MakeOverlayClickThrough(nint handle) => SetOverlayStyle(handle, 0x20);

    static void SetOverlayStyle(nint handle, int flags)
    {
        const int extendedStyle = -20;
        const int noActivate = 0x08000000;
        SetWindowLong(handle, extendedStyle, GetWindowLong(handle, extendedStyle) | noActivate | flags);
    }

    internal static void PlaceOverlayAtWorkArea(nint handle, nint anchor, int padding, bool right = true, bool bottom = false)
    {
        const uint nearestMonitor = 2;
        const uint keepSizeOrderAndFocus = 0x15;
        nint monitor = MonitorFromWindow(anchor == 0 ? handle : anchor, nearestMonitor);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(handle, out var bounds)) return;

        var work = info.WorkArea;
        int maxLeft = Math.Max(work.Left, work.Right - (bounds.Right - bounds.Left));
        int maxTop = Math.Max(work.Top, work.Bottom - (bounds.Bottom - bounds.Top));
        int left = right ? Math.Max(work.Left, maxLeft - padding) : Math.Min(maxLeft, work.Left + padding);
        int top = bottom ? Math.Max(work.Top, maxTop - padding) : Math.Min(maxTop, work.Top + padding);
        if (bounds.Left != left || bounds.Top != top)
            SetWindowPos(handle, 0, left, top, 0, 0, keepSizeOrderAndFocus);
    }

    internal static Taskbar.RectI? MonitorBounds(nint handle)
    {
        nint monitor = MonitorFromWindow(handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return monitor != 0 && GetMonitorInfo(monitor, ref info) ? info.Bounds : null;
    }

    internal static void FillMonitor(nint handle, Taskbar.RectI monitor)
    {
        const uint keepOrderAndFocus = 0x14;
        SetWindowPos(handle, 0, monitor.Left, monitor.Top, monitor.Right - monitor.Left,
            monitor.Bottom - monitor.Top, keepOrderAndFocus);
    }

    internal static void PlaceOverlay(nint handle, Point center, Size pixels)
    {
        int left = (int)Math.Round(center.X - pixels.Width / 2);
        int top = (int)Math.Round(center.Y - pixels.Height / 2);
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

    internal static bool IsOwnWindow(nint window) =>
        GetWindowThreadProcessId(window, out uint pid) != 0 && pid == Environment.ProcessId;

    internal static bool IsFullscreenWindow(nint window)
    {
        const int extendedFrameBounds = 9;
        const int cloakedAttribute = 14;
        const int caption = 0x00C00000;
        if (window == 0 || window == GetShellWindow() || !IsWindowVisible(window) || IsIconic(window)) return false;
        bool decorated = (GetWindowLong(window, -16) & caption) == caption;
        if (decorated && IsZoomed(window)) return false;

        nint monitor = MonitorFromWindow(window, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info)) return false;
        if (DwmGetWindowAttribute(window, extendedFrameBounds, out Taskbar.RectI bounds, Marshal.SizeOf<Taskbar.RectI>()) != 0 &&
            !GetWindowRect(window, out bounds)) return false;
        bool covers = CoversMonitor(bounds, info.Bounds) || !decorated && CoversMonitor(bounds, info.WorkArea);
        if (!covers ||
            DwmGetWindowAttribute(window, cloakedAttribute, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;

        var name = new StringBuilder(96);
        return GetClassName(window, name, name.Capacity) == 0 ||
            name.ToString() is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }

    internal static bool CoversMonitor(Taskbar.RectI bounds, Taskbar.RectI monitor)
    {
        const int tolerance = 2;
        return bounds.Left <= monitor.Left + tolerance && bounds.Top <= monitor.Top + tolerance &&
            bounds.Right >= monitor.Right - tolerance && bounds.Bottom >= monitor.Bottom - tolerance;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size;
        public Taskbar.RectI Bounds, WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] static extern bool IsZoomed(nint window);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint window, int attribute, out Taskbar.RectI value, int size);
}
