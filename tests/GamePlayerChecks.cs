using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class GameConsoleWindow
{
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
