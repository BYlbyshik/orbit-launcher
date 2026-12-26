using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Orbit;

// A hidden host, local status snapshots and command collectors only. No
// messenger, media source, user input, WebView or transport process.
sealed partial class GameConsoleWindow
{
    internal static async Task CheckDirectGameCalls()
    {
        var config = new Preferences { ContinuousMonitoring = false, CallNotifications = false, UseWindowsAccent = false };
        var fixture = new GameConsoleWindow(0, config, (_, _) => throw new InvalidOperationException("Unexpected launch"),
            _ => throw new InvalidOperationException("Unexpected LAN window"), () => { }, () => { },
            new AuraMusicBridge(Directory.CreateDirectory("fixture-player").FullName), new AppAudioSession(() => null))
        {
            ShowInTaskbar = false, ShowActivated = false, IsHitTestVisible = false, Opacity = 0
        };
        try
        {
            var handle = new WindowInteropHelper(fixture).EnsureHandle();
            Native.MakeOverlayClickThrough(handle);
            fixture.FixtureForeground = handle;
            fixture.Show();
            fixture.chatPanelOpen = true;
            fixture.ChatCard.Visibility = Visibility.Visible;
            fixture.LibraryCard.Visibility = Visibility.Collapsed;
            fixture.FitLayout();
            fixture.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            fixture.ExerciseDirectGameCalls();
        }
        finally { fixture.Close(); }
    }

    void ExerciseDirectGameCalls()
    {
        static void Check(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("Direct game call: " + detail);
        }
        var events = new List<string>();
        TransportState direct = new("fixture", true, "idle", false, false, false, false, 3);
        chatPanelWatching = true;
        GameConsoleCall Current() => consoleCall ?? throw new InvalidOperationException("Missing call");
        void Paint(TransportState next, GameConsoleCall? local = null)
        {
            direct = next;
            UpdateGameChat(local, 2, next);
            UpdateLayout();
        }
        void Send(string key, string command)
        {
            Check(key == direct.Key, "stale receiver");
            events.Add(command);
        }
        CallActionRequested += (displayed, action) =>
        {
            RunGameDirect(direct, displayed, action, Send);
            return Task.CompletedTask;
        };
        Paint(direct);
        Check(!GameDirectButton.IsVisible && chatUnread == 2, "absent module");
        EnableDirectLink(() => events.Add("messenger"));
        Paint(direct);
        Check(GameDirectButton.IsVisible && GameDirectCount.Text == "3" && chatUnread == 5 &&
            consoleCall is null && ConsoleChatList.Items.Count == 0, "separate unread count");
        var incoming = direct with { Phase = "ringing", Video = true, Unread = 108 };
        foreach (var size in new[] { (960, 540), (960, 720), (1280, 600), (1280, 800) })
        {
            Width = size.Item1;
            Height = size.Item2;
            Paint(incoming);
            Rect Bounds(FrameworkElement e) => e.TransformToAncestor(GameChatsHeader)
                .TransformBounds(new Rect(e.RenderSize));
            var title = Bounds(ChatsHeading);
            var entry = Bounds(GameDirectButton);
            var back = Bounds(BackFromChat);
            Check(GameDirectCount.Text == "99+" && entry.Width > 40 && title.Width > 40 &&
                title.Right <= entry.Left + 1 && entry.Right <= back.Left + 1 &&
                back.Right <= GameChatsHeader.ActualWidth + 1 && ConsoleCallFrame.ActualHeight > 30 &&
                ConsoleChatList.ActualHeight > 20, "header or call overflow " + size);
        }
        Check(AnswerConsoleCallButton.IsVisible && !MuteConsoleCallButton.IsVisible &&
            AnswerConsoleCallButton.ToolTip.ToString()!.Contains("Открыть") && ConsoleCallName.Text.Contains("Видео"),
            "incoming controls");
        PressChat(EndConsoleCallButton);
        Check(events.SequenceEqual(new[] { "decline" }), "decline");
        var connecting = incoming with { Phase = "connecting" };
        Paint(connecting);
        Check(OpenConsoleCallButton.IsVisible && !MuteConsoleCallButton.IsVisible, "connecting");
        var live = connecting with { Phase = "connected", CanMute = true };
        Paint(live);
        var held = Current().Buttons;
        Paint(live with { Unread = 0 });
        Check(Current().Buttons == held && !GameDirectCount.IsVisible, "unread invalidated a valid press");
        PressChat(MuteConsoleCallButton);
        Paint(live with { Muted = true });
        RunGameDirect(direct, held, GameConsoleCallAction.ToggleMic, Send);
        Check(events.SequenceEqual(new[] { "decline", "mute" }), "stale mute press");
        PressChat(MuteConsoleCallButton);
        Paint(direct with { Paused = true });
        Check(!MuteConsoleCallButton.IsVisible && ConsoleCallDetail.Text.Contains("Восстанавливаем"),
            "unmute during pause");
        var local = new GameConsoleCall(Guid.NewGuid(), "LAN", "Разговор", false, true, false,
            "fixture-lan", 2, null, false, Guid.NewGuid());
        Paint(live, local);
        Check(ReferenceEquals(Current(), local), "local precedence");
        Paint(live);
        Check(Current().Buttons != held && ConsoleCallName.Text.Contains("Видео"), "stale press survived local call");
        RunGameDirect(live, held, GameConsoleCallAction.End, Send);
        Check(events.Count == 3 && events[^1] == "unmute", "unexpected hangup");

        // A non-presented island runs the same handlers with a synthetic foreground.
        islandGame = new RunningWindow(FixtureForeground!.Value, "Test");
        var island = new GameIsland(this, islandGame.Handle, "Test", appearance, null, false);
        try
        {
            island.UpdateState(Current(), chatUnread, null);
            PressChat(island.Mic);
            Check(events.Count == 4 && events[^1] == "mute", "island mute");
            PressChat(island.End);
            Check(events.Count == 4, "island end without confirmation");
            var replacement = live with { Key = "next" };
            var previous = Current().Buttons;
            Paint(replacement);
            island.UpdateState(Current(), chatUnread, null);
            Check(new ControllerTarget(island.Mic, previous).Filter(0x1000, new(island.Mic, Current().Buttons)) == 0,
                "previous pad report routed to new call");
            PressChat(island.End);
            Check(events.Count == 4, "old island confirmation");
            PressChat(island.End);
            Check(events.Count == 5 && events[^1] == "end", "confirmed end");
            Paint(incoming);
            island.UpdateState(Current(), chatUnread, null);
            PressChat(island.Answer);
            Check(events.Count == 6 && events[^1] == "open", "island bypassed consent");
        }
        finally { island.Close(); islandGame = null; }
        Paint(TransportState.Empty);
        Check(!ConsoleCallFrame.IsVisible && chatUnread == 2, "stale call after close");
        PressChat(GameDirectButton);
        Check(events.Count == 7 && events[^1] == "messenger", "direct entry");
        Console.WriteLine("Game direct: separate unread, responsive header, controls, stale actions, local precedence and island passed.");
    }
}
