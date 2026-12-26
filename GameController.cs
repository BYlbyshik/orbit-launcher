using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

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
    bool separateDiscovery;
    Task<int>? discovery;

    // A stalled XInput call may have missed releases. Disarm edges and holds,
    // but keep track of which slots are usable instead of probing all four again.
    internal void DiscardDelayedSample(long now)
    {
        owner = -1;
        nextScan = now + 1000;
        separateDiscovery = true;
        for (int i = 0; i < slots.Length; ++i)
        {
            slots[i].Ready = false;
            slots[i].HeldSince = null;
        }
    }

    ushort? ReadSlot(int i, Slot pad) =>
        input is null ? ReadXInput((uint)i, pad.Previous) : input((uint)i);

    void DiscoverVacantSlots(bool scan)
    {
        if (discovery is { IsCompleted: true } finished)
        {
            discovery = null;
            int found = finished.GetAwaiter().GetResult();
            for (int i = 0; i < slots.Length; i++)
                if ((found & (1 << i)) != 0) slots[i].Connected = true;
        }
        if (!scan || discovery != null) return;
        int vacant = 0;
        for (int i = 0; i < slots.Length; i++)
            if (!slots[i].Connected) vacant |= 1 << i;
        if (vacant == 0) return;
        // Never block a known controller behind a slow disconnected driver.
        // The worker returns presence only. Read fresh buttons after discovery.
        discovery = Task.Run(() =>
        {
            int found = 0;
            for (int i = 0; i < slots.Length; i++)
                if ((vacant & (1 << i)) != 0 && ReadSlot(i, default).HasValue) found |= 1 << i;
            return found;
        });
    }

    internal Sample Poll() => Read(Environment.TickCount64);

    internal Sample Read(long now)
    {
        bool stale = previousPoll is long then && now - then > 300;
        previousPoll = now;
        bool scan = now >= nextScan;
        if (scan) nextScan = now + 1000;
        if (separateDiscovery) DiscoverVacantSlots(scan);
        bool connected = false, open = false;
        int pressed = 0;
        for (int i = 0; i < slots.Length; ++i)
        {
            ref Slot pad = ref slots[i];
            if ((!scan || separateDiscovery) && !pad.Connected) continue;
            ushort? sample = ReadSlot(i, pad);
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

// Snapshot the action, not the changing speaker, cover art or playback position.
readonly record struct ControllerTarget(IInputElement? Control, CallButtonState? Call = null, long Confirmation = 0,
    string? Session = null, string? Track = null, bool? Playing = null, bool? Favorite = null,
    string? LaunchKey = null, bool Resume = false)
{
    internal static ControllerTarget Player(IInputElement? control, AuraMusic? music, bool like = false) =>
        new(control, Session: music?.Session, Track: music?.TrackKey, Playing: music?.Track.Playing,
            Favorite: like ? music?.Favorite : null);

    internal int Filter(int pressed, ControllerTarget current) =>
        current == this ? pressed : pressed & ~0x1000;
}

sealed partial class GameConsoleWindow
{
    GameController? pad;
    RunningWindow? controllerTarget;
    bool readingController;
    ControllerTarget pendingTarget;

    ControllerTarget CaptureTarget(IInputElement? focus)
    {
        if (gameIsland is { } island) return island.PadTarget;
        // The same focused control can change from Resume to Launch during a slow
        // poll, or the cursor can select a different Quick Action before A arrives.
        var entry = focus == ResumeGameButton ? trackedEntry :
            focus == PlayButton || focus == HeroPin || focus == RunProfileButton || focus == Library ||
            focus is System.Windows.Controls.ListBoxItem && Library.IsKeyboardFocusWithin
                ? Library.SelectedItem as GameConsoleEntry :
            focus == QuickAction || focus == PresetButton && QuickWidgetsActive ? lensEntry :
            (focus as System.Windows.Controls.Button)?.Tag as GameConsoleEntry;
        if (entry is not null) return new(focus, LaunchKey: entry.Key, Resume: trackedEntry?.Key == entry.Key);
        if (focus == PreviousButton || focus == MusicPlayButton || focus == NextButton || focus == LikeButton)
            return ControllerTarget.Player(focus, consoleTrack, focus == LikeButton);
        return focus == AnswerConsoleCallButton || focus == MuteConsoleCallButton ||
            focus == EndConsoleCallButton || focus == OpenConsoleCallButton
            ? new(focus, consoleCall?.Buttons) : new(focus);
    }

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
        var observedPlayer = consoleTrack;
        long started = Environment.TickCount64;
        try
        {
            // A linked phone can accept the call or move the microphone while XInput is busy.
            if (current.Game is null) pendingTarget = CaptureTarget(Keyboard.FocusedElement);
            // Probing an unplugged XInput slot can stall in a device driver.
            sample = await Task.Run(current.Poll);
            if ((sample.Pressed & 0x1000) != 0)
                sample = sample with { Pressed = pendingTarget.Filter(sample.Pressed, CaptureTarget(Keyboard.FocusedElement)) };
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            if (current == pad) controller.Stop();
            return;
        }
        finally { pendingTarget = default; readingController = false; }

        if (closed || current != pad || !controller.IsEnabled) return;
        var interval = TimeSpan.FromMilliseconds(!sample.Connected ? 1000 : current.Game is null ? 32 : 80);
        if (controller.Interval != interval) controller.Interval = interval;
        long finished = Environment.TickCount64;
        if (finished - started > 300)
        {
            current.DiscardDelayedSample(finished);
            return;
        }
        if (current.Game is { } target)
        {
            if (sample.OpenMenu && !IsConsoleForeground && RunningApps.IsSameGameWindow(target) &&
                RunningApps.GameProcessStillRunning(target) && target.Handle == IslandForeground())
                Present();
            return;
        }
        if (IsConsoleForeground) HandleController(sample.Pressed, sample.Buttons, observedPlayer);
    }
}
