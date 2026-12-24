using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    Button? chatDockButton;
    Window? voiceSettingsWindow;

    void ConfigureChatDock(Button button)
    {
        chatDockButton = button;
        var menu = new ContextMenu();
        button.ContextMenu = menu;
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            if (localCall is { } call)
            {
                if (call.Ringing) AddMenu(menu, "Ответить", async () => await call.Answer());
                AddMenu(menu, "Открыть звонок", () => OpenTrackedCall(call));
                if (call.HasMedia)
                    AddMenu(menu, call.MicMuted ? "Включить микрофон" : "Выключить микрофон", call.ToggleMic);
                AddMenu(menu, call.Ringing ? "Отклонить звонок" : "Завершить звонок", call.Shutdown);
                menu.Items.Add(new Separator());
            }
            AddMenu(menu, "Открыть чаты", ChatFromMenu);
            AddMenu(menu, "Настройки голоса", OpenVoiceSettings);
        };
        RefreshChatDock();
    }

    void TrackCall(LocalCall call)
    {
        localCall = call;
        call.DockChanged += CallDockChanged;
        CallDockChanged();
    }

    void CallDockChanged()
    {
        if (localCall?.HasMedia == true) voiceSettingsWindow?.Close();
        RefreshChatDock();
        RefreshIncomingCallNotice();
        QueueChatPresenceRender();
    }

    void RefreshChatDock()
    {
        if (chatDockButton is not { } button) return;
        var call = localCall;
        var icon = Glyph(call is null ? "\uE8BD" : "\uE717", 15, OrbitPalette.Accent);
        if (call?.Ringing == true)
        {
            var incoming = new Grid { Width = 22, Height = 22 };
            incoming.Children.Add(icon);
            incoming.Children.Add(new Ellipse
            {
                Width = 8, Height = 8, Fill = OrbitPalette.Accent, Stroke = Chrome(ThemeTone.Window, "#182137"),
                StrokeThickness = 1.5, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false
            });
            button.Content = incoming;
        }
        else button.Content = icon;
        string info = call is null ? (chatHotkey ? "Чаты · " + ChatHotkeyLabel() : "Чаты") :
            call.DockStatus + " · " + call.DockTitle + (call.MicMuted ? " · микрофон выключен" : "");
        button.ToolTip = info;
        AutomationProperties.SetName(button, info);
    }

    void ChatOrCallFromDock()
    {
        if (localCall is { } call) OpenTrackedCall(call);
        else ChatFromMenu();
    }

    void OpenTrackedCall(LocalCall call)
    {
        if (call.Ringing) DismissIncomingCallNotice(call);
        call.Focus();
    }

    void ChatHotkeyPressed()
    {
        if (localCall is { Ringing: true } call) OpenTrackedCall(call);
        else ChatFromMenu();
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
        var browser = new LocalCallBrowser("", title, false, _ => { }, message =>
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
    internal bool Ringing => ringing;
    internal string DockTitle => Title;
    internal string Conversation => room?.Conversation ?? caller!.Id;
    internal string IncomingCaption => room is null ? "Входящий звонок" : "Приглашает " + caller!.Name;
    internal string DockStatus => ringing ? "Входящий звонок" :
        links.Any(link => link.Value.Phase == Phase.Connected) ? "В звонке" :
        links.Any(link => link.Value.Phase == Phase.Reconnecting) ? "Восстанавливаем связь" : "Подключаем звонок";

    internal void ToggleMic() => browser?.Post(new { type = "toggle-mute" });

    internal void OpenVoiceSettings()
    {
        Focus();
        browser?.Post(new { type = "open-settings" });
    }
}
