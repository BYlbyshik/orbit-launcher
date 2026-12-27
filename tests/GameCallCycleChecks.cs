using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Orbit;

// Only Check-GameConsole.ps1 -GameCallCycle enables the synthetic launch boundary.
// The library, call ownership, incoming invitation and desktop widget are real.
sealed partial class OrbitSession
{
    const string CycleGame = "fixture:cycle-game";
    Process? cycleChild;
    RunningWindow? cycleWindow;

    async Task<WindowActivation> StartCycleGame(Item item, Func<bool> current)
    {
        if (cycleChild is not null || item.Target != CycleGame || !current())
            throw new InvalidOperationException("Unexpected launch in game call fixture");
        var directory = Directory.CreateDirectory("cycle-game").FullName;
        cycleChild = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--test-window")
        {
            WorkingDirectory = directory, WindowStyle = ProcessWindowStyle.Hidden,
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start hidden game");
        var handleFile = Path.Combine(directory, "handle.txt");
        await GameConsoleChecks.Until(() => File.Exists(handleFile));
        nint handle = nint.Parse(File.ReadAllText(handleFile));
        var window = RunningApps.InspectGameWindow(handle)!.Windows.Single();
        AssertChat(current() && window.AppProcessId == cycleChild.Id &&
            RunningApps.IsSameGameWindow(window), "unexpected fixture process");
        cycleWindow = window;
        gameConsole!.FixtureForeground = handle;
        ApplyForegroundWindow(handle);
        return WindowActivation.Foreground;
    }

    internal async Task CheckGameCallCycle()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var friend = new OrbitSession(app, preview: false, desktopPreview: true);
        var first = await TestChatClient("Полюс");
        var second = await friend.TestChatClient("Зенит");
        first.AddContact(second.ContactCode());
        second.AddContact(first.ContactCode());
        settings.GameConsoleAppearance = new GameConsoleAppearance(IslandSeconds: 0);
        settings.ContinuousMonitoring = false;
        settings.GameQuickHome = false;
        var panel = CreateGameConsole(0);
        var widget = new DesktopMenuWidget { Widget = new MenuWidget { Kind = MenuWidgetKind.LocalCall } };
        var card = BuildWidget(new(), widget.Widget, widget);
        var host = new Window { Width = 440, Height = 190, Content = card };
        async Task Wait(Func<bool> ready, string checkpoint)
        {
            long until = Environment.TickCount64 + 22000;
            while (!ready())
            {
                if (Environment.TickCount64 >= until)
                    throw new TimeoutException($"Game call: {checkpoint} ({localCall?.CallPhase}, {friend.localCall?.CallPhase})");
                await Task.Delay(35, limit.Token);
            }
        }
        try
        {
            ShowCallFixture(host);
            panel.Present();
            panel.FixtureForeground = new WindowInteropHelper(panel).Handle;
            panel.CheckForeground(true);
            var appTile = new Item("Перигей", CycleGame) { SteamInstallDirectory = AppContext.BaseDirectory };
            var game = new GameConsoleEntry(appTile.Target, appTile.Name, "Тестовая игра", GameConsoleKind.Steam, appTile);
            panel.SetEntries(new[] { game });
            panel.UpdateLayout();
            AssertChat(!panel.IsActive && !panel.ShowActivated && panel.Opacity == 0 &&
                panel.PlayButton.IsVisible && Equals(panel.Library.SelectedItem, game), "isolated game tile");
            GameConsoleWindow.PressChat(panel.PlayButton);
            await Wait(() => gameRun is { Foreground: true, Window: not null }, "launch and foreground match");
            AssertChat(gameRun!.Entry == game && gameRun.Window == cycleWindow && panel.WindowState == WindowState.Minimized &&
                panel.IslandBound && !panel.PlayerPolling && !panel.IsChatPanelActive, "library did not yield to the game");

            await friend.CallContactAsync(first.Id, background: true);
            await Wait(() => localCall?.Ringing == true, "incoming while playing");
            var call = localCall!;
            var island = await panel.CheckIslandShortcut();
            AssertChat(island.Answer.IsVisible && !island.Mic.IsVisible && !island.IsActive &&
                !island.ShowActivated && island.Opacity == 0, "incoming island grabbed focus or lacked Answer");
            GameConsoleWindow.PressChat(island.Answer);
            await Wait(() => call.ConnectedForTest == 1 && friend.localCall?.ConnectedForTest == 1 &&
                island.Mic.IsVisible && !island.Answer.IsVisible, "answer on game island");
            AssertChat(gameRun?.Foreground == true && panel.WindowState == WindowState.Minimized &&
                localCall == call && !call.MicMuted, "answer left the game or changed call");
            GameConsoleWindow.PressChat(island.Mic);
            await Wait(() => call.MicMuted, "game island mute");
            async Task<int> AudioAfter(int previous)
            {
                for (int i = 0; i < 25; i++)
                {
                    int packets = await call.InboundAudioForTest();
                    if (packets > previous) return packets;
                    await Task.Delay(100, limit.Token);
                }
                throw new TimeoutException($"Game call: inbound audio stalled at {previous} packets");
            }
            int before = await AudioAfter(0);

            GameConsoleWindow.PressChat(island.Library);
            panel.FixtureForeground = new WindowInteropHelper(panel).Handle;
            panel.CheckForeground(true);
            panel.UpdateLayout();
            AssertChat(!island.Monitoring && island.ShortcutsReleased && !panel.IslandVisible &&
                panel.WindowState == WindowState.Normal && Equals(panel.PlayButton.Content, "Продолжить") &&
                gameRun?.Window == cycleWindow && localCall == call && call.MicMuted, "return to library");
            desktopReady = true;
            var exit = CallTree<Button>(panel).Single(b => AutomationProperties.GetName(b) == "Выйти в Windows");
            AssertChat(exit.IsVisible, "exit button is inaccessible");
            GameConsoleWindow.PressChat(exit);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            AssertChat(gameConsole is null && gameRun is null && desktopGame?.Window == cycleWindow &&
                !gameRunWatch.IsEnabled && localCall == call && call.ConnectedForTest == 1 &&
                friend.localCall?.ConnectedForTest == 1 && call.MicMuted, "desktop handoff lost the game or call");

            int returned = await call.InboundAudioForTest();
            // A late click from the previous owner must not toggle the live desktop call.
            island.Mic.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(260, limit.Token);
            AssertChat(call.MicMuted, "retired island toggled microphone");
            GameConsoleWindow.PressChat(CallButton(card, "Включить микрофон"));
            await Wait(() => !call.MicMuted, "desktop widget did not take control");
            int after = await AudioAfter(returned);
            AssertChat(localCall == call && call.ConnectedForTest == 1 && returned >= before,
                "audio session reset during return to Windows");
            GameConsoleWindow.PressChat(CallButton(card, "Завершить звонок"));
            await Wait(() => localCall is null && friend.localCall is null, "desktop hangup");
            AssertChat(desktopGame?.Window == cycleWindow && !cycleChild!.HasExited, "hangup dropped the game");
            Console.WriteLine($"Game call: launch, incoming island, answer, mute, library, Windows, stale input, desktop unmute/hangup, audio {before} -> {returned} -> {after} passed.");
        }
        finally
        {
            desktopReady = false;
            localCall?.Shutdown();
            friend.localCall?.Shutdown();
            gameConsole?.Close();
            host.Close();
            if (cycleChild is { } child)
            {
                using (child)
                {
                    if (!child.HasExited && cycleWindow is { } window && window.AppProcessId == child.Id &&
                        RunningApps.IsSameGameWindow(window)) RunningApps.ClosePreview(window);
                    if (cycleWindow is not null) await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }
    }
}
