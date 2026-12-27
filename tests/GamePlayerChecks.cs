using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    // The test build supplies logical focus without activating a real HWND.
    bool FixtureVolumeFocus { get; set; }
    sealed class FixtureMixer : IAppAudioSession
    {
        internal AppAudioLevel Level = new(new AppAudioKey("test-player", 1, 1), 96, false);
        internal int Reads, Writes;
        public AppAudioLevel Read()
        {
            Interlocked.Increment(ref Reads);
            return Level;
        }
        public AppAudioLevel Change(AppAudioKey key, int? percent, bool? mute)
        {
            if (key != Level.Key || percent is < 0 or > 100 || (percent is null && mute is null))
                throw new InvalidOperationException("Unexpected mixer command");
            Writes++;
            return Level = Level with { Percent = percent ?? Level.Percent, Muted = mute ?? Level.Muted };
        }
    }

    internal static async Task CheckQuickVolumePad()
    {
        var mixer = new FixtureMixer();
        var config = new Preferences { ContinuousMonitoring = false, GameQuickWidgets = true, UseWindowsAccent = false };
        var fixture = new GameConsoleWindow(0, config, (_, _) => throw new InvalidOperationException("Unexpected launch"),
            _ => { }, () => { }, () => { }, new AuraMusicBridge(Directory.CreateDirectory("fixture-mixer").FullName), mixer)
        {
            ShowInTaskbar = false, ShowActivated = false, IsHitTestVisible = false, Opacity = 0, musicReading = true
        };
        try
        {
            Native.MakeOverlayClickThrough(new WindowInteropHelper(fixture).EnsureHandle());
            fixture.Show();
            fixture.OpenQuick(null);
            fixture.musicTimer.Start();
            fixture.auraInstalled = true;
            fixture.PaintMusicBarVisibility();
            fixture.FollowPlayerVolume("session-one");
            await GameConsoleChecks.Until(() => fixture.mixerLevel != null);
            fixture.UpdateLayout();
            fixture.FixtureVolumeFocus = true;
            CheckPad(!fixture.IsActive && fixture.QuickVolumeFocused && fixture.AuraVolume.Value == 96, "quick mixer setup");
            void Pad(ushort keys) => fixture.HandleController(keys);
            Pad(0);
            Pad(8);
            CheckPad(fixture.AuraVolume.Value == 98 && fixture.QuickHints.Text.Contains("Громкость AURA"), "quick volume right");
            fixture.nextDirection = long.MaxValue;
            Pad(8);
            CheckPad(fixture.AuraVolume.Value == 98, "unthrottled repeat");
            fixture.nextDirection = 0;
            Pad(8);
            Pad(0);
            Pad(8);
            CheckPad(fixture.AuraVolume.Value == 100, "hold and clamp");
            Pad(0);
            Pad(4);
            Pad(0);
            Pad(0x1000);
            CheckPad(!fixture.quickEditing && fixture.QuickWidgetsActive && fixture.AuraVolume.Value == 98,
                "A opened keyboard or left shelf");
            await GameConsoleChecks.Until(() => !fixture.mixerDelay.IsEnabled && !fixture.mixerBusy);
            CheckPad(mixer.Writes == 1 && mixer.Level.Percent == 98 && mixer.Level.Muted, "coalesced level and mute");
            Pad(0x1000);
            CheckPad(mixer.Writes == 1 && !fixture.mixerBusy, "held A toggled mute twice");
            Pad(0);
            Pad(0x1000);
            await GameConsoleChecks.Until(() => !fixture.mixerBusy);
            CheckPad(mixer.Writes == 2 && mixer.Level.Percent == 98 && !mixer.Level.Muted, "A did not restore audio");
            Pad(0);
            Pad(4);
            fixture.FixtureVolumeFocus = false;
            Pad(0);
            Pad(0x1000);
            CheckPad(fixture.quickEditing && !fixture.musicTimer.IsEnabled && !fixture.mixerDelay.IsEnabled &&
                fixture.desiredVolume == null && mixer.Writes == 2, "hidden shelf kept mixer input alive");
            Console.WriteLine("Quick AURA: gamepad volume, hold, clamp, mute/unmute, coalesced writes, keyboard and hidden mixer passed.");
        }
        finally
        {
            fixture.SetPlayerActivity(false);
            fixture.Close();
        }
    }

    int bridgeReads, queueReads, visualReads;

    // Check-GameConsole instruments the temporary copy at the actual bridge call.
    AuraMusic? MeasurePlayerRead(bool visual, bool queue)
    {
        Interlocked.Increment(ref bridgeReads);
        if (queue) Interlocked.Increment(ref queueReads);
        if (visual) Interlocked.Increment(ref visualReads);
        return musicBridge.Read(visual, includeQueue: queue);
    }

    internal static async Task CheckPlayerStandby()
    {
        string folder = Directory.CreateDirectory("fixture-player-standby").FullName;
        void Publish() => File.WriteAllBytes(Path.Combine(folder, "state.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), session = "standby",
            track = "playing", title = "Synthetic", duration = 180, playing = true, queue = true, rate = 1
        }));
        var mixer = new FixtureMixer();
        var config = new Preferences
        {
            ContinuousMonitoring = false, UseWindowsAccent = false,
            GameConsoleAppearance = new GameConsoleAppearance(IslandSeconds: 0),
            GameConsoleTelemetry = new GameConsoleTelemetryOptions
            {
                Presets = { [GameConsolePreset.Balanced] = new(Array.Empty<GameConsoleMeter>()) }
            }
        };
        var panel = new GameConsoleWindow(0, config, (_, _) => throw new InvalidOperationException("Unexpected launch"),
            _ => { }, () => { }, () => { }, new AuraMusicBridge(folder), mixer)
        {
            ShowInTaskbar = false, ShowActivated = false, IsHitTestVisible = false, Opacity = 0, auraInstalled = true
        };
        static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("AURA standby: " + step);
        }
        try
        {
            // Neither the panel nor its phone/overlay controls take desktop focus.
            panel.FixtureForeground = new WindowInteropHelper(panel).EnsureHandle();
            panel.ConnectPhone(() => new System.Windows.Controls.Grid());
            Publish();
            panel.CheckForeground(true);
            panel.ToggleQueue();
            await GameConsoleChecks.Until(() => panel.queueReads > 0 && !panel.musicReading && panel.mixerLevel != null);
            var active = panel.musicTimer.Interval;
            await panel.CheckIslandShortcut();
            panel.AuraSeek.Value = 42;
            panel.AuraVolume.Value = 31;
            Check(panel.pendingSeek.HasValue && panel.desiredVolume == 31, "deferred edits missing");
            PressChat(panel.PhoneButton);
            Check(panel.PhoneOpen && panel.queueOpen && panel.IslandVisible, "phone did not cover queue");
            await GameConsoleChecks.Until(() => !panel.musicReading);
            int before = panel.bridgeReads, queue = panel.queueReads, visual = panel.visualReads, reads = mixer.Reads;
            var interval = panel.musicTimer.Interval;
            await Task.Delay(1500);
            int islandReads = panel.bridgeReads - before;
            Console.WriteLine($"AURA standby: queue {active.TotalMilliseconds} ms, island {interval.TotalMilliseconds} ms, " +
                $"reads over 1500 ms {islandReads}, queue {panel.queueReads - queue}, visual {panel.visualReads - visual}, " +
                $"mixer reads {mixer.Reads - reads}, mixer writes {mixer.Writes}.");
            Check(interval == TimeSpan.FromMilliseconds(1200) && islandReads is 1 or 2 &&
                panel.queueReads == queue && panel.visualReads == visual, "island retained queue polling");
            Check(mixer.Reads == reads && mixer.Writes == 0 && panel.mixerOwner == null &&
                !panel.mixerDelay.IsEnabled && !panel.seekDelay.IsEnabled && !File.Exists(Path.Combine(folder, "command.json")),
                "hidden controls executed a deferred edit");

            Publish();
            panel.ClosePhone();
            await GameConsoleChecks.Until(() => panel.queueReads > queue && panel.mixerLevel != null && !panel.musicReading);
            Check(panel.musicTimer.Interval == active && panel.IslandVisible, "queue did not recover while island stayed open");
            panel.IslandToggleForCheck();
            PressChat(panel.PhoneButton);
            Check(!panel.musicTimer.IsEnabled, "phone alone kept polling");
            await panel.CheckIslandShortcut();
            Check(panel.musicTimer.Interval == interval && panel.musicTimer.IsEnabled, "phone-first interval");
            panel.CheckForeground(false);
            await GameConsoleChecks.Until(() => !panel.musicReading && !panel.mixerBusy);
            int paused = panel.bridgeReads;
            reads = mixer.Reads;
            await Task.Delay(1350);
            Check(panel.bridgeReads == paused && mixer.Reads == reads && !panel.musicTimer.IsEnabled &&
                !panel.boardClockTimer.IsEnabled && !panel.controller.IsEnabled && !panel.sampler.IsEnabled,
                "minimized panel retained background work");
            Publish();
            panel.ClosePhone();
            panel.CheckForeground(true);
            await GameConsoleChecks.Until(() => panel.bridgeReads > paused && panel.mixerLevel != null && !panel.musicReading);
            panel.Close();
            int closedReads = panel.bridgeReads;
            await Task.Delay(950);
            Check(panel.bridgeReads == closedReads && !panel.musicTimer.IsEnabled && panel.mixerOwner == null,
                "player kept polling after exit");
            Console.WriteLine("AURA standby: both overlay orders, resume, zero reads while minimized and after exit passed.");
        }
        finally { if (!panel.closed) panel.Close(); }
    }

    internal static async Task CheckPlayerSeek()
    {
        static void Require(bool condition, string step)
        {
            if (!condition) throw new InvalidOperationException("AURA queue: " + step);
        }

        string folder = Directory.CreateDirectory("fixture-queue-seek").FullName;
        string command = Path.Combine(folder, "command.json");
        void Publish(string track) => File.WriteAllBytes(Path.Combine(folder, "state.json"),
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1, stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), session = "fixture",
                track, title = "Synthetic", duration = 180, rate = 1
            }));

        Publish("one");
        var bridge = new AuraMusicBridge(folder);
        var window = new GameConsoleWindow(0, new Preferences(), (_, _) => throw new InvalidOperationException(),
            _ => { }, () => { }, () => { }, bridge, new AppAudioSession(() => null));
        try
        {
            // Exercise the real slider, routed gamepad Back and seek timer,
            // without showing the window, polling gamepads or probing the installed app.
            window.musicReading = true;
            window.musicTimer.Start();
            window.consoleTrack = bridge.Read(false) ?? throw new InvalidOperationException("Missing test AURA session");
            void ChangeAndClose(int seconds)
            {
                window.ToggleQueue();
                window.AuraSeek.Value = seconds - 3;
                window.AuraSeek.Value = seconds;
                Require(window.pendingSeek?.Seconds == seconds, "last slider value not queued");
                window.HandleController(0x2000, 0, window.consoleTrack);
                Require(!window.queueOpen, "B did not close the queue");
            }
            async Task<string> SentPosition(int seconds)
            {
                await GameConsoleChecks.Until(() => !window.musicSending && window.pendingSeek is null);
                Require(!window.seekDelay.IsEnabled, "seek timer leaked after dispatch");
                string text = File.ReadAllText(command);
                using var data = JsonDocument.Parse(text);
                var row = data.RootElement;
                Require(row.GetProperty("position").GetDouble() == seconds &&
                    row.GetProperty("command").GetString() == "seek" && row.GetProperty("track").GetString() == "one",
                    "wrong command after leaving queue");
                return text;
            }

            ChangeAndClose(25);
            await SentPosition(25);
            window.musicSending = true;
            ChangeAndClose(86);
            Require(window.seekDelay.IsEnabled && window.pendingSeek?.Seconds == 86, "busy bridge discarded seek");
            window.musicSending = false;
            string last = await SentPosition(86);
            Publish("two"); // UI still displays the old song.
            ChangeAndClose(115);
            await GameConsoleChecks.Until(() => !window.musicSending && window.pendingSeek is null);
            Require(!window.seekDelay.IsEnabled && File.ReadAllText(command) == last, "seek reached a replacement track");
            Console.WriteLine("AURA queue: Back committed the final seek, waited for a busy bridge and protected a new track.");
        }
        finally
        {
            window.SetPlayerActivity(false);
            window.Close();
        }
    }
}
