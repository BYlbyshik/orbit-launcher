using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Orbit;

sealed class WindowsKey : IDisposable
{
    const ushort LeftWin = 0x5B;
    const ushort RightWin = 0x5C;
    const ushort MenuMask = 0xA2; // Left Ctrl keeps the shell from interpreting the replayed key-up as a Win tap.
    static readonly nuint OwnInput = 0x4F524254;
    readonly Action tap;
    readonly ManualResetEventSlim ready = new();
    readonly Thread worker;
    readonly HookCallback callback;
    nint hook;
    uint threadId;
    uint candidate;
    bool chord;
    volatile bool disposed;

    public WindowsKey(Action tap)
    {
        this.tap = tap;
        callback = Keyboard;
        worker = new Thread(Pump) { IsBackground = true, Name = "Orbit Windows key" };
        worker.Start();
        ready.Wait(750);
    }

    public bool Active => ready.IsSet && hook != 0;

    void Pump()
    {
        threadId = GetCurrentThreadId();
        PeekMessage(out _, 0, 0, 0, 0);
        hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0);
        ready.Set();
        if (hook == 0) return;
        try
        {
            while (!disposed && GetMessage(out _, 0, 0, 0) > 0) { }
        }
        finally
        {
            UnhookWindowsHookEx(hook);
            hook = 0;
        }
    }

    nint Keyboard(int code, nint message, nint data)
    {
        if (code < 0) return CallNextHookEx(hook, code, message, data);
        var key = Marshal.PtrToStructure<KeyEvent>(data);
        if (key.Extra == OwnInput) return CallNextHookEx(hook, code, message, data);
        bool down = message is 0x0100 or 0x0104;
        bool up = message is 0x0101 or 0x0105;
        if (key.Key is LeftWin or RightWin)
        {
            if (down && candidate == 0)
            {
                candidate = key.Key;
                chord = Pressed(0x10) || Pressed(0x11) || Pressed(0x12) || Pressed(key.Key == LeftWin ? RightWin : LeftWin);
            }
            else if (down && candidate != key.Key) chord = true;
            else if (up && candidate == key.Key)
            {
                candidate = 0;
                if (!chord && MaskShellTap((ushort)key.Key))
                {
                    tap();
                    return 1;
                }
            }
        }
        else if (candidate != 0 && down) chord = true;
        return CallNextHookEx(hook, code, message, data);
    }

    static bool Pressed(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    static bool MaskShellTap(ushort winKey)
    {
        var input = new[] { MakeInput(MenuMask, 0), MakeInput(MenuMask, 2), MakeInput(winKey, 3) };
        uint delivered = SendInput((uint)input.Length, input, Marshal.SizeOf<Input>());
        if (delivered == 1) SendInput(1, new[] { input[1] }, Marshal.SizeOf<Input>());
        return delivered == input.Length;
    }

    internal static void FocusNotificationArea()
    {
        var input = new[] { MakeInput(LeftWin, 1), MakeInput(0x42, 0), MakeInput(0x42, 2), MakeInput(LeftWin, 3) };
        SendInput((uint)input.Length, input, Marshal.SizeOf<Input>());
    }

    static Input MakeInput(ushort key, uint flags) => new()
    {
        Type = 1, Data = new InputData { Key = new KeyboardInput { Key = key, Flags = flags, Extra = OwnInput } }
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (threadId != 0) PostThreadMessage(threadId, 0x0012, 0, 0);
        if (worker.Join(350)) ready.Dispose();
    }

    delegate nint HookCallback(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)] struct KeyEvent
    {
        public uint Key, Scan, Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)] struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)] struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Key;
        [FieldOffset(0)] public MouseInput Mouse;
    }
    [StructLayout(LayoutKind.Sequential)] struct KeyboardInput
    {
        public ushort Key, Scan;
        public uint Flags, Time;
        public nuint Extra;
    }
    [StructLayout(LayoutKind.Sequential)] struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint SetWindowsHookEx(int type, HookCallback procedure, nint module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern uint SendInput(uint count, Input[] input, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMessage(out NativeMessage message, nint window, uint min, uint max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PeekMessage(out NativeMessage message, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PostThreadMessage(uint thread, uint message, nuint wParam, nint lParam);
}
