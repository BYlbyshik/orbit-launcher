using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;


namespace Orbit;

sealed record GameConsoleConversation(string Id, string Name, bool Group, string Detail, int Unread, bool CanCall)
{
    public string Mark => Name.Length == 0 ? "" : StringInfo.GetNextTextElement(Name).ToUpper(CultureInfo.CurrentCulture);
    public string UnreadMark => Unread > 99 ? "99+" : Unread > 0 ? Unread.ToString(CultureInfo.CurrentCulture) : "";
}

sealed record GameConsoleCall(Guid Session, string Name, string Detail, bool Ringing, bool HasMedia, bool Muted,
    string? Conversation, int Participants, string? Speaker, bool PlaybackPaused, Guid AudioRevision, TransportState? Direct = null)
{
    internal CallButtonState Buttons => new(Session, Ringing, HasMedia, Muted, AudioRevision, Direct?.Key);
    // Messages don't invalidate a pending controller press. Call changes do.
    internal bool MatchesDirect(TransportState state) => Direct is { } d && state.Verified && state.Key == d.Key &&
        state.Phase == d.Phase && state.Paused == d.Paused && state.CanMute == d.CanMute &&
        state.Muted == d.Muted && state.Video == d.Video;
    internal string AnswerHint => Direct is null ? "Ответить" : "Открыть, чтобы ответить";
    internal string AnswerGlyph => Direct is null ? "\uE717" : "\uE8A7";
    internal GameConsoleCallAction Route(GameConsoleCallAction action) =>
        Direct is not null && action == GameConsoleCallAction.Answer ? GameConsoleCallAction.Open : action;
}
enum GameConsoleCallAction { Answer, ToggleMic, End, Open }

sealed partial class GameConsoleWindow
{
    GameConsoleCall? consoleCall;
    readonly CallPress consolePress;
    GameConsoleConversation[] conversations = Array.Empty<GameConsoleConversation>();
    bool chatPanelOpen, chatPanelWatching, compactPanel, metersHidden, placingChatRows, beginningCall;
    int chatUnread;
    string noChatRows = "Открываем список чатов…";

    internal event Action<bool>? ForegroundChanged;
    internal event Action<bool>? ChatPanelActivityChanged;
    internal event Func<string, Task>? ConversationCallRequested;
    internal event Func<CallButtonState, GameConsoleCallAction, Task>? CallActionRequested;
    internal bool IsConsoleForeground => consoleActive && !closed;
    internal bool IsChatPanelActive => chatPanelWatching && !closed;
    internal string? SelectedChat => (ConsoleChatList.SelectedItem as GameConsoleConversation)?.Id;

    internal IEnumerable<string> VisibleChatTargets() => ConsoleChatList.Items.Cast<GameConsoleConversation>()
        .Take(6).Select(item => item.Id).Prepend(SelectedChat).OfType<string>();

    internal void SetChatBadge(GameConsoleCall? call, int unread)
    {
        if (closed || call == consoleCall && unread == chatUnread) return;
        bool changed = call?.Session != consoleCall?.Session;
        consoleCall = call;
        chatUnread = unread;
        PaintChatBadge();
        PaintIsland();
        if (!IsChatPanelActive) return;
        if (changed && call is not null) ReportConsoleChat("");
        PaintActiveCall();
    }

    void PaintChatBadge()
    {
        var call = consoleCall;
        int unread = chatUnread;
        bool ringing = call?.Ringing == true;
        string title = ringing ? "Входящий звонок" : call is null ? "Чаты" : "Звонок";
        string accessible = call is null
            ? unread > 0 ? $"Чаты, непрочитанных: {unread}" : "Чаты"
            : $"{call.Detail} · {call.Name}";
        ChatButton.Content = unread > 0 && !ringing && call is null ? $"{title} · {(unread > 99 ? "99+" : unread.ToString(CultureInfo.CurrentCulture))}" : title;
        ChatButton.SetResourceReference(BackgroundProperty, ringing ? "ConsoleAccent" : chatPanelOpen || call is not null ? "ConsoleHover" : "ConsoleControl");
        ChatButton.SetResourceReference(ForegroundProperty, ringing ? "ConsoleInk" : "ConsoleText");
        ChatButton.ToolTip = accessible + " · " + consoleChatShortcut + " / View";
        AutomationProperties.SetName(ChatButton, accessible);
        QuickChatIcon.Text = call is null ? "\uE8BD" : "\uE717";
        QuickChatText.Text = call is not null ? "Звонок" : unread > 99 ? "99+" : unread.ToString(CultureInfo.CurrentCulture);
        QuickChatText.Visibility = call is not null || unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        QuickChat.ToolTip = accessible + " · Ctrl+T / View";
        AutomationProperties.SetName(QuickChat, accessible);
        QuickHighlight(QuickChat, ringing || call != null);
    }

    internal void SetConversations(GameConsoleConversation[] next, string empty)
    {
        if (closed || !chatPanelOpen || empty == noChatRows && conversations.SequenceEqual(next)) return;
        conversations = next;
        noChatRows = empty;
        PaintChatRows();
    }

    internal void ReportConsoleChat(string message, bool onlyIfClear = false)
    {
        if (closed || ConsoleChatStatus.Text == message || onlyIfClear && ConsoleChatStatus.Text.Length != 0) return;
        if (threadId is not null && (message.Length != 0 || !onlyIfClear)) ShowThreadStatus(message);
        ConsoleChatStatus.Text = message;
        ConsoleChatStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void ShowChatPanel(object sender, RoutedEventArgs e) => ToggleChatPanel();
    void HideChatPanel(object sender, RoutedEventArgs e) => BackFromConversation();

    void ToggleChatPanel()
    {
        if (!OrbitComponents.Transport || meterEditorOpen || appearanceOpen || runEditorOpen) return;
        if (chatPanelOpen) { CloseChatPanel(); return; }
        CloseQueue(returnFocus: false);
        chatPanelOpen = true;
        LibraryCard.Visibility = Visibility.Collapsed;
        ChatCard.Visibility = Visibility.Visible;
        PaintChatBadge();
        FitLayout();
        PaintActiveCall();
        PaintChatRows();
        UpdateChatPanelActivity();
        if (ConsoleMotion)
            transitions.Fade(ChatCard, .65, 165);
        if (consoleCall?.Ringing != true || !AnswerConsoleCallButton.Focus()) FocusChatList();
    }

    void CloseChatPanel(bool returnFocus = true)
    {
        if (!chatPanelOpen) return;
        if (ReplyKeyboardOpen) ShowReplyKeyboard(false, focus: false);
        LeaveThread(false);
        chatPanelOpen = false;
        ConsoleChatSearch.Clear();
        UpdateChatPanelActivity();
        transitions.Finish(ChatCard);
        ChatCard.Visibility = Visibility.Collapsed;
        LibraryCard.Visibility = Visibility.Visible;
        PaintChatBadge();
        FitLayout();
        if (!ReturnToQuick(QuickDestination.Chat, returnFocus) && returnFocus) ChatButton.Focus();
    }

    void UpdateChatPanelActivity()
    {
        bool watch = IsConsoleForeground && chatPanelOpen && !PhoneOpen && !QuickOpen && !WindowsOpen;
        if (chatPanelWatching == watch) return;
        chatPanelWatching = watch;
        if (watch) PaintActiveCall();
        else PauseThread();
        ChatPanelActivityChanged?.Invoke(watch);
    }

    void FitCompactPanels(double height)
    {
        bool compact = PhoneOpen || QuickOpen && !QuickWidgetsActive || WindowsOpen || threadId is not null && height < 815 || (chatPanelOpen || appearanceOpen || runEditorOpen) && height < 690;
        bool hideMeters = compact || queueOpen && height < 720;
        if (compactPanel == compact && metersHidden == hideMeters) return;
        compactPanel = compact;
        metersHidden = hideMeters;
        MetricsStrip.Visibility = metersHidden ? Visibility.Collapsed : Visibility.Visible;
        RefreshBoardClock();
        UpdateConsolePlayerActivity();
        PaintMusicBarVisibility();
        UpdateMeterActivity();
        if (!metersHidden && IsConsoleForeground) RefreshMeters();
    }

    void PaintChatRows()
    {
        string filter = ConsoleChatSearch.Text.Trim();
        var visible = filter.Length == 0 ? conversations : conversations.Where(row =>
            row.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        if (ConsoleChatList.ItemsSource is not GameConsoleConversation[] old || !old.SequenceEqual(visible))
        {
            string? before = SelectedChat;
            bool restoreFocus = ConsoleChatList.IsKeyboardFocusWithin;
            placingChatRows = true;
            ConsoleChatList.ItemsSource = visible;
            ConsoleChatList.SelectedItem = visible.FirstOrDefault(row => row.Id == before) ?? visible.FirstOrDefault();
            placingChatRows = false;
            if (restoreFocus) FocusChatList();
        }
        EmptyConsoleChats.Text = filter.Length == 0 ? noChatRows : "Совпадений нет.";
        EmptyConsoleChats.Visibility = threadId is null && visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PaintChatActions();
    }

    void PaintChatActions()
    {
        var selected = ConsoleChatList.SelectedItem as GameConsoleConversation;
        OpenConsoleChatButton.IsEnabled = selected is not null;
        CallConsoleContactButton.IsEnabled = selected?.CanCall == true && consoleCall is null && !beginningCall;
        CallConsoleContactButton.Content = beginningCall ? "Вызываем…" : "Позвонить";
        UpdateThreadActions();
    }

    void PaintActiveCall()
    {
        FitDirectLink();
        var call = consoleCall;
        consolePress.Displayed = call?.Buttons ?? default;
        bool wasInCall = ConsoleCallFrame.IsKeyboardFocusWithin;
        ConsoleCallFrame.Visibility = call is null ? Visibility.Collapsed : Visibility.Visible;
        if (call is not null)
        {
            bool here = call.Conversation is not null && call.Conversation == threadId && !call.Ringing && call.Participants >= 2;
            ConsoleCallName.Text = here ? $"В звонке · {call.Participants}" : call.Name;
            ConsoleCallDetail.Text = call.Direct is not null || call.PlaybackPaused || call.Ringing || call.Participants < 2 ? call.Detail :
                call.Speaker is { } name ? "Говорит " + name :
                here ? call.Muted ? "Микрофон выключен" : "Микрофон включён" : call.Detail + " · " + call.Participants;
            ConsoleCallFrame.ToolTip = call.Name + " · " + ConsoleCallDetail.Text;
            TalkLeft.Height = call.Speaker is null ? 6 : 13;
            TalkMiddle.Height = call.Speaker is null ? 11 : 20;
            TalkRight.Height = call.Speaker is null ? 7 : 10;
            AnswerConsoleCallButton.Visibility = call.Ringing ? Visibility.Visible : Visibility.Collapsed;
            ConsoleAnswerGlyph.Text = call.AnswerGlyph;
            AnswerConsoleCallButton.ToolTip = call.AnswerHint;
            AutomationProperties.SetName(AnswerConsoleCallButton, call.AnswerHint);
            MuteConsoleCallButton.Visibility = call.HasMedia ? Visibility.Visible : Visibility.Collapsed;
            ConsoleMicGlyph.Text = call.Muted ? "\uEC54" : "\uE720";
            MuteConsoleCallButton.SetResourceReference(BackgroundProperty, call.Muted ? "ConsoleAccent" : "ConsoleHover");
            MuteConsoleCallButton.SetResourceReference(ForegroundProperty, call.Muted ? "ConsoleInk" : "ConsoleText");
            MuteConsoleCallButton.ToolTip = call.Muted ? "Включить микрофон" : "Выключить микрофон";
            AutomationProperties.SetName(MuteConsoleCallButton, (string)MuteConsoleCallButton.ToolTip);
            EndConsoleCallButton.ToolTip = call.Ringing ? "Отклонить" : "Завершить звонок";
            AutomationProperties.SetName(EndConsoleCallButton, (string)EndConsoleCallButton.ToolTip);
            ConsoleOpenGlyph.Text = call.PlaybackPaused ? "\uE767" : "\uE8A7";
            OpenConsoleCallButton.ToolTip = call.PlaybackPaused ? "Открыть звонок и включить звук" : "Открыть окно звонка";
            AutomationProperties.SetName(OpenConsoleCallButton, (string)OpenConsoleCallButton.ToolTip);
            OpenConsoleCallButton.Visibility = call.Ringing ? Visibility.Collapsed : Visibility.Visible;
        }
        if (wasInCall && !ConsoleCallFrame.IsKeyboardFocusWithin && IsConsoleForeground)
        {
            if (call is null) FocusChatList();
            else if (call.HasMedia) MuteConsoleCallButton.Focus();
            else EndConsoleCallButton.Focus();
        }
        PaintChatActions();
    }

    void ConsoleChatSearchChanged(object sender, TextChangedEventArgs e)
    {
        ConsoleChatSearchHint.Visibility = ConsoleChatSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ChatSearchClear.Visibility = ConsoleChatSearch.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (chatPanelOpen) PaintChatRows();
    }

    void ClearChatFilter(object sender, RoutedEventArgs e)
    {
        ConsoleChatSearch.Clear();
        if (ReplyKeyboardOpen) replyKeys[replyIndex].Focus();
        else FocusChatList();
    }

    void ChatFilterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Down or Key.Enter) || SelectedChat == null) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        if (ReplyKeyboardOpen) ShowReplyKeyboard(false, focus: false);
        if (e.Key == Key.Enter) OpenSelectedConsoleChat();
        else FocusChatList();
    }

    void ConsoleChatSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (chatPanelOpen && !placingChatRows) PaintChatActions();
    }

    void FocusChatList()
    {
        if (threadId is not null) { ThreadInput.Focus(); return; }
        if (ConsoleChatList.SelectedItem is not { } item) { AllConsoleChatsButton.Focus(); return; }
        ConsoleChatList.ScrollIntoView(item);
        ConsoleChatList.UpdateLayout();
        if (ConsoleChatList.ItemContainerGenerator.ContainerFromItem(item) is ListBoxItem row) row.Focus();
    }

    void ConsoleChatKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.IsRepeat || SelectedChat is null) return;
        e.Handled = true;
        OpenSelectedConsoleChat();
    }

    void ConsoleChatDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(ConsoleChatList, origin) is ListBoxItem)
            OpenSelectedConsoleChat();
    }

    void OpenSelectedConsoleChat(object sender, RoutedEventArgs e) => OpenSelectedConsoleChat();
    void OpenSelectedConsoleChat()
    {
        if (SelectedChat is { } id) EnterThread(id);
    }

    void OpenAllConsoleChats(object sender, RoutedEventArgs e)
    {
        MinimizeConsole();
        chat(null);
    }

    async void CallConsoleContact(object sender, RoutedEventArgs e)
    {
        if ((threadId is null ? !CallConsoleContactButton.IsEnabled : !CallFromThread.IsEnabled) ||
            (threadId ?? SelectedChat) is not { } id || ConversationCallRequested is not { } call) return;
        beginningCall = true;
        PaintChatActions();
        ReportConsoleChat("");
        try { await call(id); }
        finally
        {
            beginningCall = false;
            if (!closed) PaintChatActions();
        }
    }

    void AnswerConsoleCall(object sender, RoutedEventArgs e) => RunConsoleCallAction(GameConsoleCallAction.Answer);
    void ToggleConsoleMic(object sender, RoutedEventArgs e) => RunConsoleCallAction(GameConsoleCallAction.ToggleMic);
    void EndConsoleCall(object sender, RoutedEventArgs e) => RunConsoleCallAction(GameConsoleCallAction.End);
    void OpenConsoleCall(object sender, RoutedEventArgs e) => RunConsoleCallAction(GameConsoleCallAction.Open);

    async void RunConsoleCallAction(GameConsoleCallAction action)
    {
        if (consoleCall is not { } call || !consolePress.Matches(call.Buttons) || CallActionRequested is not { } control) return;
        action = call.Route(action);
        if (action == GameConsoleCallAction.Open) MinimizeConsole();
        await control(call.Buttons, action);
    }
}
