using System;
using System.Windows;
using System.Windows.Automation;

namespace Orbit;

sealed partial class OrbitSession
{
    // Called by the transport status event on the dispatcher. No controller poll,
    // media query or WebView request is needed for either gaming surface.
    void GameDirectChanged() => RefreshConsoleChatBadge();

    internal static GameConsoleCall? SelectGameCall(GameConsoleCall? local, TransportState direct, GameConsoleCall? shown)
    {
        if (local is not null || !direct.Verified || !direct.HasCall || direct.Key.Length == 0) return local;
        if (shown?.MatchesDirect(direct) == true) return shown;
        Guid session = shown?.Direct?.Key == direct.Key ? shown.Session : Guid.NewGuid();
        bool hasMic = direct.CanMute && !direct.Ringing && !(direct.Paused && direct.Muted);
        return new GameConsoleCall(session, DirectTitle(direct), DirectDescription(direct), direct.Ringing, hasMic, direct.Muted,
            null, 2, null, false, Guid.NewGuid(), direct);
    }
}

sealed partial class GameConsoleWindow
{
    Action? openDirect;
    int directUnread;

    internal void EnableDirectLink(Action open)
    {
        openDirect = open;
        FitDirectLink();
    }

    void DirectHeaderChanged(object sender, SizeChangedEventArgs e) => FitDirectLink();

    void FitDirectLink()
    {
        if (openDirect is null) return;
        GameDirectButton.Visibility = threadId is null ? Visibility.Visible : Visibility.Collapsed;
        if (threadId is not null) return;
        double width = GameChatsHeader.ActualWidth;
        ChatsHeading.Text = width < 435 ? "Чаты" : "Чаты и звонки";
        GameDirectLabel.Visibility = width < 340 ? Visibility.Collapsed : Visibility.Visible;
    }

    void OpenGameDirect(object sender, RoutedEventArgs e)
    {
        if (!IsChatPanelActive || threadId is not null || openDirect is not { } open) return;
        MinimizeConsole();
        open();
    }

    internal void UpdateGameChat(GameConsoleCall? local, int unread, TransportState direct)
    {
        if (closed) return;
        if (openDirect is null) direct = TransportState.Empty;
        int count = direct.Verified ? Math.Max(0, direct.Unread) : 0;
        if (count != directUnread)
        {
            directUnread = count;
            GameDirectCount.Text = count > 99 ? "99+" : count.ToString();
            GameDirectCount.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            string label = count > 0 ? $"Прямая связь · непрочитанных {count}" : "Прямая связь";
            GameDirectButton.ToolTip = label;
            AutomationProperties.SetName(GameDirectButton, label);
        }
        SetChatBadge(OrbitSession.SelectGameCall(local, direct, consoleCall),
            (int)Math.Min(int.MaxValue, (long)unread + count));
    }

    internal void RunGameDirect(TransportState current, CallButtonState displayed,
        GameConsoleCallAction action, Action<string, string> submit)
    {
        if (closed || consoleCall is not { } call || call.Buttons != displayed || !call.MatchesDirect(current)) return;
        string? command = action switch
        {
            GameConsoleCallAction.Answer when current.Ringing => "open",
            GameConsoleCallAction.Open => "open",
            GameConsoleCallAction.End => current.Ringing ? "decline" : "end",
            GameConsoleCallAction.ToggleMic when call.HasMedia => current.Muted ? "unmute" : "mute",
            _ => null
        };
        if (command is not null) submit(current.Key, command);
    }
}
