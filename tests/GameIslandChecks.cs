using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Orbit;

// Built only in the isolated integration project.
sealed partial class GameConsoleWindow
{
    internal nint? FixtureForeground { get; set; }
    internal GameIsland? CurrentIsland => gameIsland;
    internal bool PlayerPolling => musicTimer.IsEnabled;
    internal bool IslandBound => islandShortcut is not null;
    internal void IslandToggleForCheck() => ToggleIsland();

    internal async Task<GameIsland> CheckIslandShortcut()
    {
        if (islandShortcut is null) throw new InvalidOperationException("No island hotkey registered in fixture");
        bool handled = false;
        WindowMessage(source!.Handle, 0x0312, IslandHotkey, 0, ref handled);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!handled || gameIsland == null) throw new InvalidOperationException("Game island did not open");
        return gameIsland;
    }

    internal async Task CheckIslandChoices()
    {
        if (new GameConsoleAppearance(IslandEdge: (GameIslandEdge)45, IslandSeconds: -50).Normalize()
            is not { IslandEdge: GameIslandEdge.Top, IslandSeconds: 10 }) throw new InvalidOperationException("Island bounds");
        var click = new RoutedEventArgs();
        void Press(Panel p, string tag) =>
            PressChat(p.Children.OfType<Button>().Single(item => Equals(item.Tag, tag)));
        ToggleAppearance(this, click);
        Press(AppearanceTabs, "Island");
        Press(IslandEdges, "Off");
        if (IslandTry.IsEnabled || IslandDurations.IsEnabled) throw new InvalidOperationException("Island still enabled");
        SaveAppearance(this, click);
        if (islandShortcut != null || Catalog.Load().GameConsoleAppearance?.IslandEdge != GameIslandEdge.Off)
            throw new InvalidOperationException("Shortcut still active");
        ToggleAppearance(this, click);
        Press(AppearanceTabs, "Island");
        Press(IslandEdges, "Bottom");
        Press(IslandDurations, "20");
        SaveAppearance(this, click);
        if (Catalog.Load().GameConsoleAppearance is not { IslandEdge: GameIslandEdge.Bottom, IslandSeconds: 20 })
            throw new InvalidOperationException("Island settings lost on save");
        ToggleAppearance(this, click);
        Press(AppearanceTabs, "Island");
        await CaptureQuick("island-settings", 1280, 800);
        Press(IslandEdges, "Top");
        Press(IslandDurations, "5");
        CancelAppearance(this, click);
        if (appearance is not { IslandEdge: GameIslandEdge.Bottom, IslandSeconds: 20 })
            throw new InvalidOperationException("Island cancel failed");
        FixtureForeground = source!.Handle;
        var active = await CheckIslandShortcut();
        controller.Stop();
        HandleController(0);
        HandleController(8);
        HandleController(0);
        HandleController(0x2000);
        if (gameIsland != null || active.Monitoring) throw new InvalidOperationException("Island gamepad Back left a timer");
        Console.WriteLine("Island: hotkey, preferences, off, restore, cancel, B and cleanup passed.");
    }
}

sealed partial class GameIsland
{
    [DllImport("user32.dll")] static extern int GetWindowLong(nint handle, int index);

    internal async Task CaptureForCheck(string file)
    {
        await Task.Delay(180);
        UpdateLayout();
        var handle = new WindowInteropHelper(this).Handle;
        if (IsActive || ShowActivated || ShowInTaskbar || (GetWindowLong(handle, -20) & 0x08000000) == 0)
            throw new InvalidOperationException("Island can steal focus");
        if (Headline.ActualWidth < 100 || !Plate.IsVisible) throw new InvalidOperationException("Island overflow");
        var image = new RenderTargetBitmap(1120, 136, 192, 192, PixelFormats.Pbgra32);
        image.Render(Plate);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var target = File.Create(file + ".png");
        png.Save(target);
    }

    internal bool ShortcutsReleased => activeKeys == 0 && input is null;
    internal void CheckKey(Key key, bool expected)
    {
        bool handled = false;
        var id = key == Key.F7 ? MicKey : key == Key.F6 ? PlaybackKey : ChangePageKey;
        IslandMessage(new WindowInteropHelper(this).Handle, 0x0312, id, 0, ref handled);
        if (expected != handled) throw new InvalidOperationException("Unexpected island binding " + key);
    }

    internal void CheckHeldMusicPress()
    {
        var track = player ?? throw new InvalidOperationException("Need an active player");
        var savedSelection = selected;
        try
        {
            Choose(Play);
            const int accept = 0x1000;
            var held = PadTarget;
            player = track with { TrackKey = "another" };
            if (held.Filter(accept, PadTarget) != 0) throw new InvalidOperationException("Stale track command.");
            player = track with { Session = "replacement" };
            if (held.Filter(accept, PadTarget) != 0) throw new InvalidOperationException("Stale player session.");
            player = track with { Track = track.Track with { Playing = !track.Track.Playing } };
            if (held.Filter(accept, PadTarget) != 0) throw new InvalidOperationException("Pause turned into play.");
            player = track with { Track = track.Track with { Position = track.Track.Position + 1 } };
            if (held.Filter(accept, PadTarget) != accept) throw new InvalidOperationException("Position blocked pause.");
            var liked = ControllerTarget.Player(null, track with { Favorite = true }, true);
            if (liked.Filter(accept, ControllerTarget.Player(null, track with { Favorite = false }, true)) != 0)
                throw new InvalidOperationException("Favorite changed during button press.");
            Console.WriteLine("Gamepad: AURA session, song, pause and like protected, playback progress accepted.");
        }
        finally { player = track; Choose(savedSelection); }
    }

    internal void CheckHeldPress()
    {
        if (call is not { } current) throw new InvalidOperationException("Need an active call");
        pressed = Snapshot();
        call = current with { Session = Guid.NewGuid() };
        if (Current()) throw new InvalidOperationException("A held button affected a different call");
        call = current;
        pressed = null;
    }
}

sealed partial class OrbitSession
{
    async Task CheckIslandOnGame(GameConsoleWindow panel, Func<bool> muted)
    {
        string work = Directory.CreateDirectory("island-game").FullName;
        using var game = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--test-window")
        {
            WorkingDirectory = work, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true
        })!;
        await GameConsoleChecks.Until(() => File.Exists(Path.Combine(work, "handle.txt")));
        nint handle = (nint)long.Parse(File.ReadAllText(Path.Combine(work, "handle.txt")));
        var real = RunningApps.InspectGameWindow(handle)!.Windows.Single();
        AssertChat(real.AppProcessId == game.Id, "wrong fixture process");
        try
        {
            string folder = Path.GetFullPath("fixture-player");
            File.WriteAllBytes(Path.Combine(folder, "state.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1, stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), session = "game-island",
                track = "polar", title = "В свете полярной ночи", artist = "Северный берег", playing = true,
                queue = true, duration = 240, rate = 1
            }));
            panel.CheckForeground(false);
            panel.FixtureForeground = handle;
            panel.IslandToggleForCheck();
            AssertChat(!panel.IslandVisible && !panel.IslandBound, "unrelated foreground allowed");
            var entry = new GameConsoleEntry("island-check", "Перигей", "Test fixture",
                GameConsoleKind.Apps, new Item("Перигей", Environment.ProcessPath!));
            BeginConsoleRun(entry);
            gameRunWatch.Stop();
            ObserveConsoleGame(handle);
            await GameConsoleChecks.Until(() => gameRun?.Foreground == true);
            var island = await panel.CheckIslandShortcut();
            AssertChat(!panel.IsChatPanelActive && !panel.PlayerPolling && island.Mic.IsVisible && muted(),
                "hidden library kept player active");
            await island.CaptureForCheck("island-call");
            island.CheckHeldPress();
            island.CheckKey(Key.F6, false);
            island.CheckKey(Key.F7, true);
            await GameConsoleChecks.Until(() => !muted());
            island.CheckKey(Key.F5, true);
            await GameConsoleChecks.Until(() => island.Play.IsVisible && island.Play.IsEnabled &&
                island.Headline.Text == "В свете полярной ночи");
            await island.CaptureForCheck("island-track");
            island.CheckHeldMusicPress();
            island.CheckKey(Key.F7, false);
            island.CheckKey(Key.F6, true);
            var command = Path.Combine(folder, "command.json");
            await GameConsoleChecks.Until(() => File.Exists(command));
            using var json = JsonDocument.Parse(File.ReadAllBytes(command));
            AssertChat(json.RootElement.GetProperty("track").GetString() == "polar" &&
                json.RootElement.GetProperty("command").GetString() == "pause", "wrong playback target");
            GameConsoleWindow.PressChat(island.Switch);
            AssertChat(!panel.PlayerPolling && island.Mic.IsVisible, "island player still running behind call");
            GameConsoleWindow.PressChat(island.Mic);
            await GameConsoleChecks.Until(muted);
            GameConsoleWindow.PressChat(island.End);
            AssertChat(island.Subtitle.Text.Contains("ещё раз") && localCall is not null, "hangup needed confirmation");
            panel.FixtureForeground = 0;
            ObserveConsoleGame(0);
            ApplyDesktopFocus();
            AssertChat(!panel.IslandVisible && !panel.IslandBound && island.ShortcutsReleased && !island.Monitoring && !panel.PlayerPolling, "Alt+Tab left island");
            panel.FixtureForeground = handle;
            ObserveConsoleGame(handle);
            ApplyDesktopFocus();
            var again = await panel.CheckIslandShortcut();
            again.Tick(Environment.TickCount64 + 25000);
            AssertChat(!panel.IslandVisible && !again.Monitoring, "timeout did not close island");
            Console.WriteLine("Island: real HWND, foreground guard, WS_EX_NOACTIVATE, F5/F6/F7 routing, stale press, mic, AURA pause, Alt+Tab, idle and timeout passed.");
        }
        finally
        {
            EndConsoleRun();
            panel.FixtureForeground = null;
            panel.CheckForeground(true);
            if (!game.HasExited) RunningApps.ClosePreview(real);
        }
    }
}
