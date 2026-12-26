using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    sealed record ChatTarget(string Name, string[] Peers, bool Group);

    static ChatTarget? FindChatTarget(LocalMessenger? service, string? id)
    {
        if (service is null || string.IsNullOrEmpty(id)) return null;
        var profile = service.Profile;
        if (profile.Contacts.FirstOrDefault(contact => contact.Id == id) is { } person)
            return new ChatTarget(person.DisplayName, new[] { person.Id }, false);
        if (profile.Groups.FirstOrDefault(group => group.Conversation == id && group.State == ChatGroupState.Joined) is { } room)
            return new ChatTarget(room.Name, room.Members.Where(peer => peer != service.Id).ToArray(), true);
        return null;
    }

    static string[] ChatPresenceTargets(LocalMessenger service, string? id) =>
        FindChatTarget(service, id)?.Peers ?? Array.Empty<string>();

    LocalCall? ChatWidgetCall(string source) => localCall is { } call && call.Conversation == source ? call : null;

    static string ChatWidgetCallLabel(LocalCall? call) =>
        call?.Ringing == true ? "Ответить" : call is null ? "Позвонить" : "К звонку";

    bool CanCallFromWidget(string source) =>
        localChat is { } service && !service.IsBlocked(source) && FindChatTarget(service, source) is not null &&
        (ChatWidgetCall(source) is not null || localCall is null && !DirectState.HasCall && service.Listening);

    async Task CallFromWidget(string source, CallButtonState displayed, Action? dismiss = null)
    {
        // A phone icon can mean dial, answer or open. Never reinterpret the
        // original gesture if an invitation changes while it is in flight.
        bool Current() => !exiting && (ChatWidgetCall(source)?.Buttons ?? default) == displayed &&
            CanCallFromWidget(source);
        if (!Current()) return;
        dismiss?.Invoke();
        if (displayed == default)
        {
            await CallContactAsync(source, Current);
            return;
        }
        if (!Current() || ChatWidgetCall(source) is not { } call) return;
        OpenTrackedCall(call);
        if (displayed.Ringing && Current()) await call.Answer();
    }

    void AddChatWidgetActions(ContextMenu menu, MenuWidget widget)
    {
        if (widget.Source.Length == 0) return;
        var other = new MenuItem();
        string source = widget.Source;
        bool openChat = widget.ChatQuickCall;
        CallButtonState? displayed = null;
        other.Click += async (_, _) =>
        {
            if (exiting || displayed is not { } state || widget.Source != source || widget.ChatQuickCall != openChat) return;
            displayed = null;
            if (openChat) OpenLocalChat(source);
            else await CallFromWidget(source, state);
        };
        menu.Items.Add(other);
        menu.Opened += (_, _) =>
        {
            source = widget.Source;
            openChat = widget.ChatQuickCall;
            var call = ChatWidgetCall(source);
            other.Visibility = FindChatTarget(localChat, source) is null ? Visibility.Collapsed : Visibility.Visible;
            other.Header = openChat ? "Открыть чат" : ChatWidgetCallLabel(call);
            other.IsEnabled = openChat || CanCallFromWidget(source);
            displayed = other.IsEnabled && other.Visibility == Visibility.Visible ? call?.Buttons ?? default(CallButtonState) : null;
        };
    }

    FrameworkElement ChatWidget(MenuWidget widget, Action refreshed)
    {
        var row = new DockPanel { MinHeight = 32 };
        string source = widget.Source;
        bool configured = source.Length > 0;
        bool quickCall = configured && widget.ChatQuickCall;
        var press = quickCall ? new CallPress(row) : null;
        bool CurrentWidget() => !exiting && row.IsLoaded && row.IsVisible &&
            widget.Source == source && quickCall == (configured && widget.ChatQuickCall);
        var caption = Label("", 12, Text, true);
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        var glyph = Glyph("\uE8BD", 14, Accent);
        var actionContent = new DockPanel();
        actionContent.Children.Add(glyph);
        actionContent.Children.Add(caption);
        var action = Button(actionContent, async () =>
        {
            if (!CurrentWidget()) return;
            if (!configured)
            {
                OpenLocalChat();
                return;
            }

            if (press is not null && CanCallFromWidget(source))
            {
                if (press.Matches(ChatWidgetCall(source)?.Buttons ?? default))
                    await CallFromWidget(source, press.Displayed);
                return;
            }
            try
            {
                var service = await GetLocalChat();
                if (!CurrentWidget()) return;
                if (FindChatTarget(service, source) is null) ChooseChatContact(widget, refreshed);
                else if (!quickCall) OpenLocalChat(source);
            }
            catch (Exception ex) when (ChatError(ex)) { if (!exiting) Report(ex.Message); }
        }, Chrome(ThemeTone.Control, "#50476285"), new Thickness(8, 7, 8, 7));
        action.MinWidth = 32;
        action.VerticalAlignment = VerticalAlignment.Center;
        if (configured)
        {
            action.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(action, Dock.Right);
        }
        else action.HorizontalAlignment = HorizontalAlignment.Left;
        row.Children.Add(action);

        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = Label("", 12, Text, true);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var title = new DockPanel();
        var badge = Panel(Accent, 8, new Thickness(5, 1, 5, 1));
        var badgeCount = Label("", 10, Dark, true);
        badge.Child = badgeCount;
        badge.Margin = new Thickness(5, 0, 0, 0);
        badge.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(badge, Dock.Right);
        title.Children.Add(badge);
        title.Children.Add(name);
        identity.Children.Add(title);
        var presence = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        var dot = Panel(Muted, 3);
        dot.Width = dot.Height = 6;
        dot.VerticalAlignment = VerticalAlignment.Center;
        dot.Margin = new Thickness(0, 0, 5, 0);
        presence.Children.Add(dot);
        var status = Label("", 11, Muted);
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        presence.Children.Add(status);
        identity.Children.Add(presence);
        if (configured) row.Children.Add(identity);

        void Adapt()
        {
            bool label = !configured || row.ActualWidth >= 220;
            caption.Visibility = label ? Visibility.Visible : Visibility.Collapsed;
            glyph.Margin = label ? new Thickness(0, 0, 6, 0) : default;
        }

        void Render()
        {
            var service = localChat;
            var target = FindChatTarget(service, widget.Source);
            var active = ChatWidgetCall(widget.Source);
            bool missing = configured && service is not null && target is null;
            if (press is not null) press.Displayed = active?.Buttons ?? default;
            caption.Text = missing ? "Выбрать чат" : quickCall ? ChatWidgetCallLabel(active)
                : configured ? "Открыть чат" : "Открыть чаты";
            glyph.Text = missing ? "\uE713" : quickCall ? "\uE717" : "\uE8BD";
            action.IsEnabled = !quickCall || missing || CanCallFromWidget(widget.Source);
            action.ToolTip = caption.Text;
            AutomationProperties.SetName(action, target is null ? caption.Text : caption.Text + " · " + target.Name);

            name.Text = target?.Name ?? (missing ? "Чат недоступен" : "Локальный чат");
            int unread = target is null ? 0 : service!.Profile.UnreadCounts.GetValueOrDefault(widget.Source);
            badgeCount.Text = unread > 99 ? "99+" : unread.ToString();
            badge.Visibility = unread == 0 ? Visibility.Collapsed : Visibility.Visible;
            string activity = "Новые сообщения и файлы: " + unread;
            badge.ToolTip = activity;
            int online = service is null || target is null ? 0 : target.Peers.Count(service.Online);
            status.Text = service?.IsBlocked(widget.Source) == true ? "Контакт заблокирован" :
                active?.DockStatus ?? (missing ? "Выберите контакт или группу"
                : service is null ? "Загрузка контактов"
                : !service.Listening ? (service.Profile.Enabled ? "Ожидаем LAN / VPN" : "Сеть выключена")
                : target?.Group == true ? online + " из " + target.Peers.Length + " на связи"
                : online > 0 ? "На связи" : "Связь не подтверждена");
            dot.Background = online > 0 || active is not null ? Accent : Muted;
            string information = name.Text + " · " + status.Text + (unread == 0 ? "" : " · " + activity);
            identity.ToolTip = information;
            AutomationProperties.SetName(identity, information);
            AutomationProperties.SetHelpText(action, status.Text + (unread == 0 ? "" : " · " + activity));
        }

        var watch = new ChatPresenceView(service => ChatPresenceTargets(service, widget.Source), Render);
        void VisibilityChanged() => WatchChatPresence(watch, configured && row.IsLoaded && row.IsVisible);
        row.Loaded += (_, _) => VisibilityChanged();
        row.Unloaded += (_, _) => WatchChatPresence(watch, false);
        row.IsVisibleChanged += (_, _) => VisibilityChanged();
        row.SizeChanged += (_, _) => Adapt();
        Render();
        Adapt();
        return row;
    }

    async void ChooseChatContact(MenuWidget widget, Action refreshed)
    {
        try
        {
            var service = await GetLocalChat();
            var profile = service.Profile;
            var conversations = profile.Contacts.Select(contact => (Id: contact.Id, Name: contact.DisplayName))
                .Concat(profile.Groups.Where(group => group.State == ChatGroupState.Joined)
                    .Select(group => (Id: group.Conversation, Name: "Группа · " + group.Name)))
                .OrderBy(item => item.Name).ToArray();
            if (conversations.Length == 0) { ChatFromMenu(); return; }
            var (dialog, body) = CreateEditor("Виджет чата", 380);
            var choices = conversations.Prepend(("", "Все чаты"));
            var picker = new MonitorPicker<string>(choices, widget.Source);
            body.Children.Add(picker.Control);
            var quickCall = new CheckBox
            {
                Content = "Звонок по нажатию", IsChecked = widget.ChatQuickCall,
                Foreground = Text, Margin = new Thickness(0, 10, 0, 0)
            };
            body.Children.Add(quickCall);
            var done = Button(Label("Сохранить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
            done.Margin = new Thickness(0, 9, 0, 0);
            done.HorizontalAlignment = HorizontalAlignment.Right;
            body.Children.Add(done);
            if (!ShowEditor(dialog, picker.Control)) return;
            widget.Source = picker.Value;
            widget.ChatQuickCall = widget.Source.Length != 0 && quickCall.IsChecked == true;
            refreshed();
        }
        catch (Exception ex) when (ChatError(ex)) { if (!exiting) Report(ex.Message); }
    }

    void PreviewVoiceOverlay(string path)
    {
        var plate = LocalCallOverlay.Preview(new CallOverlayRow("Мира", false, true), new CallOverlayRow("Ник", true, false));
        var size = new Size(224, 112);
        plate.Measure(size);
        plate.Arrange(new Rect(size));
        plate.UpdateLayout();
        SavePreview(plate, path, (int)size.Width, (int)size.Height);
    }
}
