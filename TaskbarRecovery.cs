using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using RectI = Orbit.Taskbar.RectI;

namespace Orbit;

// The parent and its sleeping helper share a snapshot specific to this run.
// A zero HWND means no restoration is due.
sealed class TaskbarRecovery : IDisposable
{
    const int Window = 0, Owner = 8, Size = 12, Current = 16, Pending = 32, Data = 48;
    const int Capacity = 65536;
    readonly Guid token = Guid.NewGuid();
    readonly Func<nint> findBar;
    MemoryMappedFile? memory;
    MemoryMappedViewAccessor? state;
    EventWaitHandle? ready;
    Process? helper;
    long nextAttempt;
    nint clipped;
    RectI lastRegion;

    internal TaskbarRecovery(Func<nint>? findBar = null) => this.findBar = findBar ?? Shell;
    static nint Shell() => Taskbar.FindWindow("Shell_TrayWnd", null);
    static string Name(int pid, Guid id) => $@"Local\Orbit.Taskbar.{pid}.{id:N}";

    internal bool Apply(nint bar, RectI region)
    {
        if (bar == 0 || bar != findBar()) { Restore(); return false; }
        if (clipped != 0 && (clipped != bar || helper is not { HasExited: false }))
        {
            Restore();
            if (clipped != 0) return false;
        }
        // Verify the guard even when the tray is stationary and the mask hasn't changed.
        if (!EnsureHelper() || state is null) return false;
        if (clipped != 0)
        {
            if (!Matches(bar, lastRegion))
            {
                // Explorer (or a different desktop tool) has taken over this window.
                Disarm();
                return false;
            }
            if (lastRegion.Equals(region)) return true;
        }
        if (clipped == 0 && !CaptureOriginal(state, bar)) return false;
        nint mask = Mask(region);
        if (mask == 0) return false;
        // A crash inside SetWindowRgn can leave either mask on the window.
        var prior = clipped == 0 ? region : lastRegion;
        state.Write(Current, ref prior);
        state.Write(Pending, ref region);
        state.Write(Window, (long)bar);
        if (SetWindowRgn(bar, mask, true) == 0)
        {
            DeleteObject(mask);
            if (clipped == 0) Disarm();
            else state.Write(Pending, ref lastRegion);
            return clipped != 0;
        }
        state.Write(Current, ref region);
        clipped = bar;
        lastRegion = region;
        return true;
    }

    bool EnsureHelper()
    {
        if (helper is { HasExited: false }) return ready?.WaitOne(0) == true;
        long now = Environment.TickCount64;
        if (now < nextAttempt) return false;
        nextAttempt = now + 5000;
        helper?.Dispose();
        helper = null;
        string? executable = Environment.ProcessPath;
        if (executable is null || Path.GetFileNameWithoutExtension(executable)
            .Equals("dotnet", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            string name = Name(Environment.ProcessId, token);
            memory ??= MemoryMappedFile.CreateNew(name, Capacity);
            state ??= memory.CreateViewAccessor(0, Capacity);
            ready ??= new EventWaitHandle(false, EventResetMode.ManualReset, name + ".Ready");
            ready.Reset();
            helper = Process.Start(new ProcessStartInfo(executable)
            {
                ArgumentList = { "--watch-taskbar", Environment.ProcessId.ToString(), token.ToString("N") },
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
            });
            return helper is not null && ready.WaitOne(0);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { return false; }
    }

    internal static void Watch(int pid, Guid token, Func<nint>? findBar = null)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return;
        try
        {
            string name = Name(pid, token);
            using var memory = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            using var data = memory.CreateViewAccessor(0, Capacity, MemoryMappedFileAccess.Read);
            using var ready = EventWaitHandle.OpenExisting(name + ".Ready");
            using var owner = Process.GetProcessById(pid);
            _ = owner.Handle; // Hold the original process object before the first mask is allowed.
            if (Environment.ProcessPath is not { } path || RunningApps.MatchingProcessStart((uint)pid, path) <= 0) return;
            ready.Set();
            owner.WaitForExit();
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (TryRestore(data, findBar ?? Shell)) return;
                Thread.Sleep(125);
            }
        }
        catch (Exception ex) when (ex is WaitHandleCannotBeOpenedException or Win32Exception or IOException or
            UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
    }

    internal void Restore()
    {
        if (clipped != 0 && state is not null && TryRestore(state, findBar)) Disarm();
    }

    void Disarm()
    {
        state!.Write(Window, 0L);
        clipped = 0;
    }

    static bool CaptureOriginal(MemoryMappedViewAccessor data, nint bar)
    {
        if (GetWindowThreadProcessId(bar, out uint pid) == 0) return false;
        nint copy = CreateRectRgn(0, 0, 0, 0);
        if (copy == 0) return false;
        try
        {
            data.Write(Owner, pid);
            data.Write(Size, 0);
            if (GetWindowRgn(bar, copy) == 0) return true; // An ordinary unshaped window.
            uint size = GetRegionData(copy, 0, null);
            if (size is < 32 or > Capacity - Data) return false;
            var bytes = new byte[size];
            if (GetRegionData(copy, size, bytes) != size) return false;
            data.WriteArray(Data, bytes, 0, bytes.Length);
            data.Write(Size, bytes.Length);
            return true;
        }
        finally { DeleteObject(copy); }
    }

    static bool TryRestore(MemoryMappedViewAccessor data, Func<nint> findBar)
    {
        nint bar = (nint)data.ReadInt64(Window);
        if (bar == 0 || GetWindowThreadProcessId(bar, out uint pid) == 0 || pid != data.ReadUInt32(Owner)) return true;
        nint shell = findBar();
        if (shell == 0) return false;
        if (shell != bar) return true;
        data.Read(Current, out RectI before);
        data.Read(Pending, out RectI after);
        if (!Matches(bar, before) && !Matches(bar, after)) return true;
        int size = data.ReadInt32(Size);
        nint original = 0;
        if (size != 0)
        {
            if (size is < 32 or > Capacity - Data) return false;
            byte[] bytes = new byte[size];
            if (data.ReadArray(Data, bytes, 0, size) != size || BitConverter.ToUInt32(bytes) != 32 ||
                BitConverter.ToUInt32(bytes, 4) != 1 || BitConverter.ToUInt32(bytes, 8) > (size - 32) / 16) return false;
            original = ExtCreateRegion(0, (uint)size, bytes);
            if (original == 0) return false;
        }
        if (SetWindowRgn(bar, original, true) != 0) return true;
        if (original != 0) DeleteObject(original);
        return false;
    }

    static nint Mask(RectI r) => r.Top == r.Bottom ? CreateRectRgn(0, 0, 0, 0) :
        CreateRoundRectRgn(r.Left, r.Top, r.Right + 1, r.Bottom + 1, 21, 21);

    static bool Matches(nint bar, RectI region)
    {
        nint copy = CreateRectRgn(0, 0, 0, 0), expected = Mask(region);
        try { return copy != 0 && expected != 0 && GetWindowRgn(bar, copy) != 0 && EqualRgn(copy, expected); }
        finally
        {
            if (copy != 0) DeleteObject(copy);
            if (expected != 0) DeleteObject(expected);
        }
    }

    public void Dispose()
    {
        Restore();
        helper?.Dispose();
        ready?.Dispose();
        state?.Dispose();
        memory?.Dispose();
    }

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint bar, out uint pid);
    [DllImport("user32.dll")] static extern int SetWindowRgn(nint handle, nint region, bool redraw);
    [DllImport("user32.dll")] static extern int GetWindowRgn(nint bar, nint region);
    [DllImport("gdi32.dll")] static extern uint GetRegionData(nint region, uint count, [Out] byte[]? data);
    [DllImport("gdi32.dll")] static extern nint ExtCreateRegion(nint transform, uint count, byte[] data);
    [DllImport("gdi32.dll")] static extern bool EqualRgn(nint left, nint right);
    [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
}
