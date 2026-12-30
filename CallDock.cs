using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    (Button Button, TextBlock Icon, TextBlock Caption, TextBlock Badge)? chatEntry;
    Window? voiceSettingsWindow;
    ChatProfile? unreadDockProfile;
    int unreadDockRefreshQueued;
    int dockUnread;

    static string OverlayActionTitle => LocalCallBrowser.OverlayEnabled
        ? "Скрыть оверлей звонка" : "Показать оверлей звонка";

    void ConfigureChatEntry(Button button, TextBlock icon, TextBlock caption)
    {
        var badge = Label("", 9, Accent, true);
        badge.Margin = new Thickness(5, 0, 0, 0);
        badge.VerticalAlignment = VerticalAlignment.Center;
        badge.IsHitTestVisible = false;
        ((StackPanel)button.Content).Children.Add(badge);
        chatEntry = (button, icon, caption, badge);
        var menu = new ContextMenu();
        button.ContextMenu = menu;
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            menu.Tag = DisplayedCall;
            if (localCall is { } call)
            {
                var displayed = call.Buttons;
                LocalCall? Current() => localCall is { } current && current.Buttons == displayed ? current : null;
                if (displayed.Ringing) AddMenu(menu, "Ответить", async () =>
                {
                    if (Current() is { Ringing: true } incoming) await incoming.Answer();
                });
                AddMenu(menu, "Открыть звонок", () =>
                {
                    if (Current() is { } active) OpenTrackedCall(active);
                });
                if (call.HasMedia)
                {
                    bool mute = !displayed.Muted;
                    AddMenu(menu, mute ? "Выключить микрофон" : "Включить микрофон", () =>
                        Current()?.SetCallMicMuted(mute));
                }
                AddMenu(menu, displayed.Ringing ? "Отклонить звонок" : "Завершить звонок", () => Current()?.Shutdown());
                menu.Items.Add(new Separator());
            }
            else if (DirectState is { HasCall: true } link)
            {
                var snapshot = DisplayedCall;
                void Run(string action)
                {
                    if (snapshot == DisplayedCall) DirectControl(link.Key, action);
                }
                AddMenu(menu, link.Ringing ? "Открыть для ответа" : "Открыть звонок", () => Run("open"));
                if (link.CanMute && !(link.Paused && link.Muted))
                    AddMenu(menu, link.Muted ? "Включить микрофон" : "Выключить микрофон",
                        () => Run(link.Muted ? "unmute" : "mute"));
                AddMenu(menu, link.Ringing ? "Отклонить звонок" : "Завершить звонок",
                    () => Run(link.Ringing ? "decline" : "end"));
                menu.Items.Add(new Separator());
            }
            if (TransportWindow.Available) AddMenu(menu, "Сети", OpenGroupNetwork);
            AddMenu(menu, TransportWindow.Available ? "Локальные чаты" : "Открыть чаты", ChatFromMenu);
            AddMenu(menu, OverlayActionTitle, LocalCallBrowser.ToggleOverlay);
            AddMenu(menu, "Настройки голоса", OpenVoiceSettings);
        };
        RefreshChatEntry();
    }

    void TrackCall(LocalCall call)
    {
        localCall = call;
        if (transportWindow is { IsChatPage:true } center) call.PreferCenter(center);
        transportWindow?.RefreshMediaAccess();
        call.DockChanged += CallDockChanged;
        call.SpeakerChanged += RefreshConsoleSpeaker;
        CallDockChanged();
    }

    void CallDockChanged()
    {
        RefreshCenter();
        Volatile.Write(ref mobileCallStatus, localCall?.DockStatus ??
            (DirectState.HasCall ? DirectStatus(DirectState) : "Нет звонка"));
        PublishMobileIncomingCall();
        if (localCall?.HasMedia == true) voiceSettingsWindow?.Close();
        RefreshChatEntry();
        RefreshConsoleChatBadge();
        RefreshIncomingCallNotice();
        QueueChatPresenceRender();
        island?.RefreshCall();
        CallControlsChanged?.Invoke();
    }

    void QueueUnreadDockRefresh()
    {
        if (exiting || app.Dispatcher.HasShutdownStarted ||
            ReferenceEquals(Volatile.Read(ref unreadDockProfile), localChat?.Profile) ||
            Interlocked.Exchange(ref unreadDockRefreshQueued, 1) != 0) return;

        _ = app.Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref unreadDockRefreshQueued, 0);
            if (exiting) return;
            var profile = localChat?.Profile;
            Volatile.Write(ref unreadDockProfile, profile);
            int unread = profile?.UnreadCounts.Values.Sum() ?? 0;
            if (unread == dockUnread) return;
            dockUnread = unread;
            RefreshCenter();
            RefreshChatEntry();
            RefreshConsoleChatBadge();
        }, DispatcherPriority.Background);
    }

    void RefreshChatEntry()
    {
        if (chatEntry is not { } entry) return;
        var (button, icon, caption, badge) = entry;
        var call = localCall;
        var direct = DirectState;
        var displayed = DisplayedCall;
        if (button.ContextMenu is { IsOpen: true } menu && !Equals(menu.Tag, displayed))
            menu.IsOpen = false;
        int unread = dockUnread + direct.Unread;
        bool live = call is not null || direct.HasCall;
        icon.Text = live ? "\uE717" : "\uE8BD";
        icon.Foreground = live || unread > 0 ? Accent : Text;
        caption.Text = live ? Ui("Звонок", "Call") : Ui("Чаты", "Chats");
        badge.Text = displayed.Ringing ? "●" : unread > 99 ? "99+" : unread > 0 ? unread.ToString() : "";
        badge.Visibility = badge.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string destination = TransportWindow.Available ? "Общение" : "Чаты";
        string info = call is not null ? call.DockStatus + " · " + call.DockTitle +
            (call.MicMuted ? " · микрофон выключен" : "") : direct.HasCall ?
            DirectTitle(direct) + " · " + DirectDescription(direct) :
            chatHotkey ? destination + " · " + ChatHotkeyLabel() : destination;
        if (direct.Unread > 0) info += " · прямая связь +" + direct.Unread;
        if (dockUnread > 0) info += " · локальные чаты +" + dockUnread;
        button.ToolTip = info;
        AutomationProperties.SetName(button, info);
    }

    void OpenChatsOrCall()
    {
        if (localCall is not { } call)
        {
            if (DirectState is { HasCall: true } link) DirectControl(link.Key, "open");
            else if (dockUnread > 0 && DirectState.Unread == 0) ChatFromMenu();
            else OpenCommunicationCenter();
            return;
        }
        HideLauncher();
        OpenTrackedCall(call);
    }

    void OpenTrackedCall(LocalCall call)
    {
        if (call.Ringing) DismissIncomingCallNotice(call);
        call.Focus();
    }

    void ChatHotkeyPressed()
    {
        if (localCall is { } call) OpenTrackedCall(call);
        else if (DirectState is { HasCall: true } link) DirectControl(link.Key, "open");
        else OpenCommunicationCenter();
    }

    void OpenVoiceSettings()
    {
        if (exiting || preview) return;
        if (localCall is { HasMedia: true } call)
        {
            call.OpenVoiceSettings();
            return;
        }
        if (voiceSettingsWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        const string title = "Настройки голоса";
        var window = new Window
        {
            Title = title + " · Orbit", Width = 548, Height = 610, MinWidth = 390, MinHeight = 335,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, FontFamily = launcher.FontFamily,
            Background = Chrome(ThemeTone.Window, "#182137"), Foreground = Text
        };
        window.SourceInitialized += (_, _) => Native.SetDarkTitle(window, !OrbitPalette.IsLight);
        voiceSettingsWindow = window;
        var content = new Grid { Margin = new Thickness(12) };
        window.Content = content;
        var loading = Label("Открываем настройки…", 13, Muted);
        loading.HorizontalAlignment = HorizontalAlignment.Center;
        loading.VerticalAlignment = VerticalAlignment.Center;
        loading.TextWrapping = TextWrapping.Wrap;
        loading.TextAlignment = TextAlignment.Center;
        var status = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18) };
        status.Children.Add(loading);
        var browser = new LocalCallBrowser("", title, _ => { }, (message, runtimeFailure) =>
        {
            loading.Text = message;
            if (runtimeFailure)
            {
                var help = WebView2Recovery.HelpButton();
                help.HorizontalAlignment = HorizontalAlignment.Center;
                help.Margin = new Thickness(0, 16, 0, 0);
                status.Children.Add(help);
            }
            if (!content.Children.Contains(status)) content.Children.Add(status);
        }, settingsOnly: true);
        content.Children.Add(browser.View);
        content.Children.Add(status);
        browser.Ready += () => content.Children.Remove(status);
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized) browser.StopVoiceTest();
        };
        window.Closed += (_, _) =>
        {
            voiceSettingsWindow = null;
            browser.Dispose();
        };
        window.Show();
        _ = browser.Initialize();
    }
}

sealed partial class LocalCall
{
    internal event System.Action? DockChanged;
    internal bool HasMedia => browser is not null && !ended;
    internal bool MicMuted { get; private set; }
    internal bool PlaybackPaused { get; private set; }
    internal int ParticipantCount => links.Values.Count(link => link.Phase == Phase.Connected) + 1;
    internal event System.Action? SpeakerChanged;
    internal string? CurrentSpeaker { get; private set; }
    internal bool Ringing => ringing;
    internal string DockTitle => Title;
    internal string Conversation => room?.Conversation ?? caller!.Id;
    internal string IncomingCaption => room is null ? "Входящий звонок" : "Приглашает " + caller!.DisplayName;
    internal string CallPhase => ringing ? "ringing" :
        links.Values.Any(link => link.Phase == Phase.Connected) ? "connected" :
        rejoiningDirect.HasValue || lastDirectRejoin.HasValue || links.Values.Any(link => link.Phase == Phase.Reconnecting)
            ? "reconnecting" : "connecting";
    internal string DockStatus => CallPhase switch
    {
        "ringing" => "Входящий звонок",
        "connected" when PlaybackPaused => "Включи звук в окне звонка",
        "connected" => "В звонке",
        "reconnecting" => "Восстанавливаем связь",
        _ => "Подключаем звонок"
    };

    internal CallButtonState Buttons => new(SessionId, Ringing, HasMedia, MicMuted, AudioRevision);
    internal void SetCallMicMuted(bool muted) => browser?.Post(new
    {
        type = "set-mute", muted, input = phoneVoice is { Connected: true } bridge ? bridge.Id.ToString() : "pc"
    });

    internal void OpenVoiceSettings()
    {
        Focus();
        browser?.Post(new { type = "open-settings" });
    }
}
