using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;


namespace Orbit;

// Each foreground session gets a new reader. Never combine buttons from different pads,
// or interpret the buttons already held at connection as a new press.
sealed class GameController(RunningWindow? game, Func<uint, ushort?>? input = null)
{
    internal RunningWindow? Game { get; } = game;
    internal readonly record struct Sample(bool Connected, ushort Buttons, int Pressed, bool OpenMenu);
    const int Shortcut = 0x0030; // View + Menu
    struct Slot
    {
        public bool Connected, Ready;
        public ushort Previous;
        public long? HeldSince;
    }

    readonly Slot[] slots = new Slot[4];
    // Bits reserved by XInput carry the two analog triggers inside Orbit only.
    internal const int LT = 0x0400, RT = 0x0800;
    long nextScan;
    long? previousPoll;
    int owner = -1;

    internal Sample Poll() => Read(Environment.TickCount64);

    internal Sample Read(long now)
    {
        bool stale = previousPoll is long then && now - then > 300;
        previousPoll = now;
        bool scan = now >= nextScan;
        if (scan) nextScan = now + 1000;
        bool connected = false, open = false;
        int pressed = 0;
        for (int i = 0; i < slots.Length; ++i)
        {
            ref Slot pad = ref slots[i];
            if (!scan && !pad.Connected) continue;
            ushort? sample = input is null ? ReadXInput((uint)i, pad.Previous) : input((uint)i);
            if (sample is not ushort buttons)
            {
                pad = default;
                if (owner == i) owner = -1;
                continue;
            }
            connected = pad.Connected = true;
            if (Game is not null)
            {
                int keys = buttons & Shortcut;
                if (stale) pad.Ready = false;
                if (keys == 0) pad.Ready = true;
                if (!pad.Ready || keys != Shortcut) pad.HeldSince = null;
                else
                {
                    pad.HeldSince ??= now;
                    if (now - pad.HeldSince >= 1000)
                    {
                        pad.Ready = false;
                        pad.HeldSince = null;
                        open = true;
                    }
                }
                continue;
            }
            if (buttons == 0) pad.Ready = true;
            int edge = buttons & ~pad.Previous;
            pad.Previous = buttons;
            if (!pad.Ready || edge == 0 || pressed != 0) continue;
            owner = i;
            pressed = edge;
        }
        // Repeat directions only on the last pad used to navigate.
        return new(connected, owner < 0 ? (ushort)0 : slots[owner].Previous, pressed, open);
    }

    static ushort? ReadXInput(uint slot, ushort previous) =>
        XInputGetState(slot, out var state) == 0
            ? MapButtons(state.Buttons, state.LeftX, state.LeftY, state.LeftTrigger, state.RightTrigger, previous) : null;

    internal static ushort MapButtons(ushort buttons, int x, int y, byte lt = 0, byte rt = 0, ushort previous = 0)
    {
        // A light tremor near the press threshold must not skip several tabs.
        buttons = (ushort)(buttons & ~(LT | RT));
        if (lt >= ((previous & LT) != 0 ? 60 : 160)) buttons |= LT;
        if (rt >= ((previous & RT) != 0 ? 60 : 160)) buttons |= RT;
        if ((buttons & 0xf) != 0) return buttons;
        if (Math.Abs(x) >= Math.Abs(y) && Math.Abs(x) > 17600) buttons |= (ushort)(x < 0 ? 4 : 8);
        else if (Math.Abs(y) > 17600) buttons |= (ushort)(y < 0 ? 2 : 1);
        return buttons;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ControllerState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LeftX, LeftY, RightX, RightY;
    }

    [DllImport("xinput1_4.dll")]
    static extern uint XInputGetState(uint index, out ControllerState state);
}

sealed partial class GameConsoleWindow
{
    GameController? pad;
    RunningWindow? controllerTarget;
    bool readingController;

    bool DirectionReady(int pressed)
    {
        long now = Environment.TickCount64;
        bool first = (pressed & 15) != 0;
        if (!first && now < nextDirection) return false;
        nextDirection = now + (first ? 350 : 125);
        return true;
    }

    internal void WatchGameController(RunningWindow? game)
    {
        if (controllerTarget == game) return;
        controllerTarget = game;
        SyncController();
    }

    void SyncController()
    {
        var target = IsConsoleForeground ? null : controllerTarget;
        bool active = !closed && (IsConsoleForeground || target is not null);
        if (active && pad is not null && pad.Game == target) return;
        controller.Stop();
        pad = active ? new GameController(target) : null;
        if (pad is null) return;
        controller.Interval = TimeSpan.FromMilliseconds(32);
        controller.Start();
    }

    async void PollController()
    {
        if (readingController || pad is not { } current || closed) return;
        if (current.Game is { } before && before.Handle != IslandForeground())
        {
            WatchGameController(null);
            return;
        }
        readingController = true;
        GameController.Sample sample;
        long started = Environment.TickCount64;
        try
        {
            // Probing an unplugged XInput slot can stall in a device driver.
            sample = await Task.Run(current.Poll);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            if (current == pad) controller.Stop();
            return;
        }
        finally { readingController = false; }

        if (closed || current != pad || !controller.IsEnabled) return;
        if (Environment.TickCount64 - started > 300)
        {
            pad = new GameController(current.Game);
            return;
        }
        var interval = TimeSpan.FromMilliseconds(!sample.Connected ? 1000 : current.Game is null ? 32 : 80);
        if (controller.Interval != interval) controller.Interval = interval;
        if (current.Game is { } target)
        {
            if (sample.OpenMenu && !IsConsoleForeground && RunningApps.IsSameGameWindow(target) &&
                RunningApps.GameProcessStillRunning(target) && target.Handle == IslandForeground())
                Present();
            return;
        }
        if (IsConsoleForeground) HandleController(sample.Pressed, sample.Buttons);
    }
}
