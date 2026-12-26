using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    GameController? testController;
    ushort testButtons;

    // Existing input scenarios use the same edge detector as the physical controller.
    void HandleController(ushort buttons)
    {
        testButtons = buttons;
        testController ??= new GameController(null, slot => slot == 0 ? testButtons : null);
        var report = testController.Poll();
        HandleController(report.Pressed, report.Buttons, consoleTrack);
    }

    static void CheckPad(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Controller: " + detail);
    }

    internal static void CheckControllerReader()
    {
        CheckPad(JsonSerializer.Deserialize<GameLaunchProfile>(
            "{\"QuietDesktop\":true,\"PauseCharts\":true,\"ReturnToConsole\":true}") == new GameLaunchProfile(true, true, true),
            "old profile did not preserve opt-in");
        CheckPad(GameController.MapButtons(0, short.MinValue, 0) == 4 &&
            GameController.MapButtons(0, 0, short.MaxValue) == 1 &&
            GameController.MapButtons(0, 17600, -17600) == 0 &&
            GameController.MapButtons(0x1000, 0, -18000) == 0x1002 &&
            GameController.MapButtons(4, short.MaxValue, 0) == 4, "axis mapping");
        ushort?[] keys = { 0, 0x2000, null, null };
        CheckPad(GameController.MapButtons(0x0C00, 0, 0, 145, 145) == 0 &&
            GameController.MapButtons(0, 0, 0, 164, 0) == GameController.LT &&
            GameController.MapButtons(0, 0, 0, 122, 240, GameController.LT) == (GameController.LT | GameController.RT) &&
            GameController.MapButtons(0, 0, 0, 50, 0, GameController.LT) == 0, "trigger hysteresis");
        int reads = 0;
        ushort? Read(uint slot) { ++reads; return keys[slot]; }
        var normal = new GameController(null, Read);
        CheckPad(normal.Read(0) is { Connected: true, Pressed: 0, Buttons: 0 }, "held B on connect");
        keys[1] = 0;
        normal.Read(32);
        keys[1] = 8;
        CheckPad(normal.Read(64) is { Pressed: 8, Buttons: 8 } && normal.Read(96) is { Pressed: 0, Buttons: 8 },
            "second pad or held direction");
        keys[0] = 0x1000;
        CheckPad(normal.Read(128) is { Pressed: 0x1000, Buttons: 0x1000 } && reads == 12, "first pad or vacant probes");
        keys[0] = null;
        CheckPad(normal.Read(160).Buttons == 0, "inactive stick inherited after disconnect");
        keys[1] = null;
        CheckPad(!normal.Read(192).Connected, "disconnect");
        keys[3] = 0x1000;
        CheckPad(normal.Read(1200) is { Connected: true, Pressed: 0, Buttons: 0 }, "reconnected holding A");
        keys[3] = 0;
        normal.Read(1232);
        keys[3] = 0x1000;
        CheckPad(normal.Read(1264).Pressed == 0x1000, "fourth slot after release");

        keys[0] = 0;
        keys[3] = 0x30;
        var game = new GameController(new RunningWindow(1, "Orbit"), Read);
        long now = 0;
        int Tick(int count)
        {
            int opens = 0;
            while (count-- > 0)
            {
                var report = game.Read(now);
                CheckPad(report.Buttons == 0 && report.Pressed == 0, "game input leaked into console");
                if (report.OpenMenu) ++opens;
                now += 100;
            }
            return opens;
        }
        CheckPad(Tick(15) == 0, "held during launch");
        keys[3] = 0; Tick(1);
        keys[0] = 0x10; keys[3] = 0x20;
        CheckPad(Tick(15) == 0, "buttons on different controllers");
        keys[3] = 0x30;
        CheckPad(Tick(10) == 0, "short hold");
        keys[3] = 0x20; Tick(1);
        keys[3] = 0x30;
        CheckPad(Tick(10) == 0 && Tick(1) == 1 && Tick(20) == 0, "single action after one second");
        keys[3] = 0x20; Tick(1);
        keys[3] = 0x30;
        CheckPad(Tick(15) == 0, "partial release");
        keys[3] = 0; Tick(1);
        keys[3] = 0x30; Tick(8);
        now += 900;
        CheckPad(Tick(13) == 0, "stall counted toward hold");
        keys[3] = 0; Tick(1);
        keys[3] = 0x30; Tick(6);
        keys[3] = null; Tick(1);
        keys[3] = 0x30;
        CheckPad(Tick(21) == 0, "disconnect counted toward hold");
        keys[3] = 0; Tick(1);
        keys[3] = 0x30;
        CheckPad(Tick(11) == 1, "re-armed shortcut");
        Console.WriteLine("Gamepad: hot-plug, four slots, independent edges, analog directions, release, stall and hold passed.");
    }

    internal static async Task CheckSlowControllerProbe()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ushort keys = 0;
        int scans = 0;
        var reader = new GameController(null, slot =>
        {
            if (slot == 0) return keys;
            if (slot != 3 || Interlocked.Increment(ref scans) == 1) return null;
            entered.TrySetResult();
            release.Wait(3000);
            finished.TrySetResult();
            return null;
        });
        reader.Read(0);
        keys = 0x1000;
        reader.Read(32);
        try
        {
            // Simulate the dispatcher discarding a >300 ms sample. Do not
            // sleep on a driver or send any input to the user's desktop.
            reader.DiscardDelayedSample(1400);
            CheckPad(reader.Read(1432).Pressed == 0 && scans == 1, "held input replayed or instant re-scan");
            keys = 0;
            reader.Read(1464);
            reader.Read(2400);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            keys = 8;
            CheckPad(reader.Read(2432).Pressed == 8 && !finished.Task.IsCompleted, "vacant slot blocked the active pad");
            keys = 0;
            reader.Read(3460);
            keys = 0x1000;
            CheckPad(reader.Read(3492).Pressed == 0x1000 && scans == 2, "overlapping discovery or lost A press");
        }
        finally { release.Set(); }
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Console.WriteLine("Gamepad: slow vacant slot isolated, held input ignored, active navigation uninterrupted.");
    }

    void CheckPadCategories()
    {
        void Press(ushort key) { HandleController(key); HandleController(0); }
        HandleController(0);
        Press(GameController.RT);
        CheckPad(category == GameConsoleKind.Apps && LibraryTriggerHint.IsVisible, "right trigger");
        Library.SelectedIndex = 42;
        var saved = Library.SelectedItem;
        Press(GameController.RT);
        CheckPad(category == GameConsoleKind.Packs, "second trigger");
        Press(GameController.LT | GameController.RT);
        CheckPad(category == GameConsoleKind.Packs, "ambiguous triggers");
        Press(GameController.LT);
        CheckPad(ReferenceEquals(Library.SelectedItem, saved), "selection was not restored");
        Press(GameController.LT);
        Press(GameController.LT);
        CheckPad(category == GameConsoleKind.Packs, "backward wrap");
        Press(GameController.RT);
        QuickInputChanged(false);
        CheckPad(category == GameConsoleKind.Steam && !LibraryTriggerHint.IsVisible, "forward wrap, hints");
    }

    async Task CheckRunEditor()
    {
        var e = new RoutedEventArgs();
        OpenRunEditor(this, e);
        CheckPad(ControllerOption.IsEnabled && !runDraft.ControllerShortcut, "opt-in default");
        if (HeroArtwork.Background is null && GlassEnabled)
            CheckPad(HeroCard.Background is DrawingBrush { IsFrozen:true }, "no fallback cover");
        ToggleRunOption(ControllerOption, e);
        CheckPad(NextRunButton(QuietOption, 2) == ChartsOption && NextRunButton(ChartsOption, 2) == ReturnOption &&
            NextRunButton(ReturnOption, 2) == ControllerOption && NextRunButton(ControllerOption, 2) == RunSaveButton &&
            NextRunButton(RunSaveButton, 4) == RunCancelButton && NextRunButton(RunCancelButton, 1) == ControllerOption,
            "profile navigation");
        await Task.Delay(180);
        foreach (var (w,h) in new[] { (1600, 900), (1280, 720), (800, 540) })
        {
            Width = w; Height = h; UpdateLayout();
            CheckPad(RunScroll.ScrollableHeight <= 1, $"unnecessary profile scrolling {w}: {RunScroll.ScrollableHeight}");
            ControllerOption.BringIntoView();
            await CaptureQuick("run-" + w, w, h);
            CheckPad(ControllerOption.ActualHeight > 30 && RunSaveButton.ActualWidth > 75 &&
                RunProfileCard.ActualHeight > 190, "profile layout " + w);
        }
        CloseRunEditor(false);
        Library.SelectedIndex = 1;
        OpenRunEditor(this, e);
        CheckPad(!ControllerOption.IsEnabled && NextRunButton(ReturnOption, 2) == RunSaveButton,
            "untracked game must skip shortcut");
        CloseRunEditor(false);
        Library.SelectedIndex = 0;
        Console.WriteLine("Gamepad: profile navigation, unknown Steam path, three profile sizes passed.");
    }

    internal async Task CheckDelayedCallPress()
    {
        const int accept = 0x1000;
        var call = consoleCall ?? throw new InvalidOperationException("Need a connected call");
        var earlier = call with { AudioRevision = Guid.NewGuid() };
        var talking = call with { Speaker = "Полюс" };
        // The fixture is hidden, so supply the focused control instead of taking focus from the desktop.
        SetChatBadge(earlier, chatUnread);
        var mute = CaptureTarget(MuteConsoleCallButton);
        SetChatBadge(call with { Ringing = true, HasMedia = false }, chatUnread);
        var decline = CaptureTarget(EndConsoleCallButton);
        SetChatBadge(call, chatUnread);
        CheckPad(mute.Filter(accept, CaptureTarget(MuteConsoleCallButton)) == 0, "mic moved to phone");
        CheckPad(decline.Filter(accept, CaptureTarget(EndConsoleCallButton)) == 0, "call already answered");
        mute = CaptureTarget(MuteConsoleCallButton);
        SetChatBadge(talking, chatUnread);
        CheckPad(mute.Filter(accept, CaptureTarget(MuteConsoleCallButton)) == accept, "speaker blocked mic");
        CheckPad(mute.Filter(accept | 8, CaptureTarget(EndConsoleCallButton)) == 8, "focus moved from mic to end");

        controller.Stop();
        await GameConsoleChecks.Until(() => !readingController);
        var savedPad = pad;
        var previous = CallActionRequested;
        int toggles = 0;
        CallActionRequested = (_, action) =>
        {
            CheckPad(action == GameConsoleCallAction.ToggleMic, "unexpected call control");
            toggles++;
            return Task.CompletedTask;
        };
        async Task DelayedPress(GameConsoleCall before, GameConsoleCall after)
        {
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            bool neutral = true;
            pad = new GameController(null, index =>
            {
                if (index != 0) return null;
                if (neutral) return 0;
                read.TrySetResult();
                return release.Wait(2000) ? (ushort)accept : (ushort)0;
            });
            pad.Poll();
            neutral = false;
            SetChatBadge(before, chatUnread);
            controller.Interval = TimeSpan.FromSeconds(10);
            controller.Start();
            PollController();
            try
            {
                await read.Task.WaitAsync(TimeSpan.FromSeconds(2));
                SetChatBadge(after, chatUnread);
            }
            finally { release.Set(); }
            await GameConsoleChecks.Until(() => !readingController);
            controller.Stop();
        }
        try
        {
            FixtureForeground = source!.Handle;
            var island = await CheckIslandShortcut();
            for (int step = 0; step < 6 && island.PadTarget.Control != island.Mic; step++) island.HandlePad(8);
            CheckPad(island.PadTarget.Control == island.Mic, "island mic selection");
            await DelayedPress(earlier, call);
            CheckPad(toggles == 0, "delayed island input toggled replacement microphone");
            await DelayedPress(call, talking);
            CheckPad(toggles == 1, "speaker discarded valid island input");
            Console.WriteLine("Gamepad: delayed A guarded across phone handoff, answer and focus changes; speaker update accepted.");
        }
        finally
        {
            controller.Stop();
            pad = savedPad;
            CallActionRequested = previous;
            gameIsland?.Close();
            FixtureForeground = null;
            SetChatBadge(call, chatUnread);
        }
    }

    internal async Task CheckControllerReturn(RunningWindow game, Action<bool> enable)
    {
        CheckPad(!controller.IsEnabled && pad is null && WindowState == WindowState.Minimized, "background polling by default");
        enable(true);
        CheckPad(controller.IsEnabled && pad?.Game == game, "profile did not bind");
        int worker = 0, samples = 0, down = 0, ui = Environment.CurrentManagedThreadId;
        ushort? Input(uint index)
        {
            if (index != 2) return null;
            Interlocked.Exchange(ref worker, Environment.CurrentManagedThreadId);
            Interlocked.Increment(ref samples);
            return (ushort)Volatile.Read(ref down);
        }
        pad = new GameController(game, Input);
        await GameConsoleChecks.Until(() => samples >= 3);
        CheckPad(worker != ui, "driver running on WPF thread");
        Volatile.Write(ref down, 0x30);
        await GameConsoleChecks.Until(() => samples >= 8);
        enable(false);
        CheckPad(!controller.IsEnabled && pad is null, "profile disabled but polling");
        enable(true);
        pad = new GameController(game, Input);
        FixtureForeground = 0;
        await GameConsoleChecks.Until(() => !controller.IsEnabled);
        CheckPad(pad is null && WindowState == WindowState.Minimized, "background focus switch");
        FixtureForeground = game.Handle;
        enable(false);
        enable(true);
        await GameConsoleChecks.Until(() => controller.IsEnabled);
        pad = new GameController(game, Input);
        int start = samples;
        await GameConsoleChecks.Until(() => samples >= start + 16);
        CheckPad(WindowState == WindowState.Minimized, "held at profile change");
        Volatile.Write(ref down, 0);
        start = samples;
        await GameConsoleChecks.Until(() => samples >= start + 2);
        Volatile.Write(ref down, 0x30);
        await GameConsoleChecks.Until(() => WindowState == WindowState.Normal);
        enable(false);
        CheckPad(!controller.IsEnabled && pad is null, "monitor survived return");
        Console.WriteLine("Gamepad: per-game opt-in, background worker, disable during hold and one-second return from D3D11 passed.");
    }
}
