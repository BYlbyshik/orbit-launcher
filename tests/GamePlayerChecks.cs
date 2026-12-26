using System;
using System.IO;
using System.Text.Json;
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
        internal int Writes;
        public AppAudioLevel Read() => Level;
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
