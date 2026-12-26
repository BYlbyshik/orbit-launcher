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
            menu.Tag = localCall?.Buttons;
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
            if (TransportWindow.Available) AddMenu(menu, "Прямая связь", OpenMessenger);
            AddMenu(menu, TransportWindow.Available ? "Локальные чаты" : "Открыть чаты", ChatFromMenu);
            AddMenu(menu, "Настройки голоса", OpenVoiceSettings);
        };
        RefreshChatEntry();
    }

    void TrackCall(LocalCall call)
    {
        localCall = call;
        call.DockChanged += CallDockChanged;
        call.SpeakerChanged += RefreshConsoleSpeaker;
        CallDockChanged();
    }

    void CallDockChanged()
    {
        Volatile.Write(ref mobileCallStatus, localCall?.DockStatus ?? "Нет звонка");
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
            RefreshChatEntry();
            RefreshConsoleChatBadge();
        }, DispatcherPriority.Background);
    }

    void RefreshChatEntry()
    {
        if (chatEntry is not { } entry) return;
        var (button, icon, caption, badge) = entry;
        var call = localCall;
        if (button.ContextMenu is { IsOpen: true } menu && !Equals(menu.Tag, call?.Buttons))
            menu.IsOpen = false;
        icon.Text = call is null ? "\uE8BD" : "\uE717";
        icon.Foreground = call is not null || dockUnread > 0 ? Accent : Text;
        caption.Text = call is null ? Ui("Чаты", "Chats") : Ui("Звонок", "Call");
        badge.Text = call?.Ringing == true ? "●" : dockUnread > 99 ? "99+" : dockUnread > 0 ? dockUnread.ToString() : "";
        badge.Visibility = badge.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string destination = TransportWindow.Available && dockUnread == 0 ? "Прямая связь" : "Чаты";
        string info = call is null ? (chatHotkey ? destination + " · " + ChatHotkeyLabel() : destination) :
            call.DockStatus + " · " + call.DockTitle + (call.MicMuted ? " · микрофон выключен" : "");
        if (dockUnread > 0) info += " · непрочитанных: " + dockUnread;
        button.ToolTip = info;
        AutomationProperties.SetName(button, info);
    }

    void OpenChatsOrCall()
    {
        if (localCall is not { } call)
        {
            if (dockUnread > 0) ChatFromMenu();
            else OpenMessenger();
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
        if (localCall is { Ringing: true } call) OpenTrackedCall(call);
        else OpenMessenger();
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
        var browser = new LocalCallBrowser("", title, _ => { }, message =>
        {
            loading.Text = message;
            if (!content.Children.Contains(loading)) content.Children.Add(loading);
        }, settingsOnly: true);
        content.Children.Add(browser.View);
        content.Children.Add(loading);
        browser.Ready += () => content.Children.Remove(loading);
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
