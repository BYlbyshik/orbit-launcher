using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

// Speaker, elapsed time and connection quality can change without changing button meanings.
readonly record struct CallButtonState(Guid Session, bool Ringing, bool HasMedia, bool Muted, Guid AudioRevision, string? DirectKey = null);

sealed class CallPress
{
    readonly FrameworkElement surface;
    CallButtonState? mouse, keyboard;
    internal CallButtonState Displayed { get; set; }

    internal CallPress(FrameworkElement surface)
    {
        this.surface = surface;
        surface.PreviewMouseLeftButtonDown += (_, _) => mouse = Displayed;
        surface.PreviewKeyDown += (_, e) =>
        {
            if (!e.IsRepeat && e.Key is Key.Space or Key.Enter) keyboard = Displayed;
        };
        // ButtonBase handles release and raises Click before it bubbles back to the panel.
        surface.AddHandler(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => mouse = null), true);
        surface.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key is Key.Space or Key.Enter) keyboard = null;
        }), true);
        surface.LostKeyboardFocus += (_, _) => keyboard = null;
    }

    internal bool Matches(CallButtonState current) => surface.IsLoaded && surface.IsVisible &&
        Displayed == current && (mouse is null || mouse == current) && (keyboard is null || keyboard == current);
}

sealed partial class OrbitSession
{
    event Action? CallControlsChanged;

    FrameworkElement CallControls(Action? dismiss = null)
    {
        var row = new DockPanel { MinHeight = 38 };
        var press = new CallPress(row);
        LocalCall? Current() => localCall is { } call && press.Matches(call.Buttons) ? call : null;
        bool DirectClick(string action)
        {
            if (press.Displayed.DirectKey is not { } key) return false;
            if (press.Matches(DisplayedCall))
            {
                if (action == "open") dismiss?.Invoke();
                DirectControl(key, action);
            }
            return true;
        }
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        var answer = CallAction("\uE717", "Ответить", async () =>
        {
            if (DirectClick("open") || Current() is not { Ringing: true } call) return;
            dismiss?.Invoke();
            await call.Answer();
        }, Chrome(ThemeTone.Selected, "#8C405C7A"));
        var mic = CallAction("\uE720", "Выключить микрофон", () =>
        {
            if (DirectClick(press.Displayed.Muted ? "unmute" : "mute")) return;
            if (Current() is { HasMedia: true } call) call.SetCallMicMuted(!press.Displayed.Muted);
        });
        var end = CallAction("\uE137", "Завершить звонок", () =>
        {
            if (!DirectClick(press.Displayed.Ringing ? "decline" : "end")) Current()?.Shutdown();
        },
            Chrome(ThemeTone.Inset, "#703A2942"), Chrome(ThemeTone.Danger, "#FFC1C7"));
        actions.Children.Add(answer);
        actions.Children.Add(mic);
        actions.Children.Add(end);

        var name = Label("", 12, Text, true);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var status = Label("", 10.5, Muted);
        status.TextTrimming = TextTrimming.CharacterEllipsis;
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(name);
        labels.Children.Add(status);
        var details = Button(labels, () =>
        {
            if (!press.Matches(DisplayedCall)) return;
            dismiss?.Invoke();
            if (localCall is null && DirectState is { Verified: true, HasCall: false }) OpenMessenger();
            else OpenChatsOrCall();
        }, Brushes.Transparent, new Thickness(5, 2, 4, 2));
        details.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        row.Children.Add(details);

        void Refresh()
        {
            var call = localCall;
            var direct = DirectState;
            var buttons = press.Displayed = DisplayedCall;
            bool live = call is not null || direct.HasCall;
            bool linked = buttons.DirectKey is not null;
            name.Text = call?.DockTitle ?? (linked ? DirectTitle(direct) :
                direct.Verified ? "Прямая связь" : "Звонков нет");
            status.Text = call?.Ringing == true ? call.IncomingCaption : call?.DockStatus ??
                (linked ? DirectDescription(direct) : direct.Unread > 0 ? $"Новых сообщений · {direct.Unread}" :
                direct.Verified ? "Открыть переписку" : "Открыть чаты");
            if (call?.MicMuted == true) status.Text += " · микрофон выключен";
            Describe(details, live ? "Открыть звонок · " + name.Text : status.Text);
            answer.Visibility = buttons.Ringing ? Visibility.Visible : Visibility.Collapsed;
            Describe(answer, linked ? "Открыть звонок для ответа" : "Ответить");
            mic.Visibility = buttons.HasMedia ? Visibility.Visible : Visibility.Collapsed;
            mic.IsEnabled = !(linked && direct.Paused && buttons.Muted);
            end.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
            string microphone = buttons.Muted ? "Включить микрофон" : "Выключить микрофон";
            var icon = (TextBlock)mic.Content;
            icon.Text = buttons.Muted ? "\uEC54" : "\uE720";
            icon.Foreground = buttons.Muted ? Muted : Accent;
            Describe(mic, microphone);
            Describe(end, buttons.Ringing ? "Отклонить звонок" : "Завершить звонок");
        }

        void Watch()
        {
            CallControlsChanged -= Refresh;
            if (!row.IsLoaded || !row.IsVisible) return;
            CallControlsChanged += Refresh;
            Refresh();
        }

        row.Loaded += (_, _) => Watch();
        row.IsVisibleChanged += (_, _) => Watch();
        row.Unloaded += (_, _) => CallControlsChanged -= Refresh;
        Refresh();
        return row;
    }

    Button CallAction(string symbol, string label, Action click, Brush? fill = null, Brush? ink = null)
    {
        var button = Button(Glyph(symbol, 13, ink ?? Accent), click,
            fill ?? Chrome(ThemeTone.Control, "#50476285"), new Thickness(6, 4, 6, 4));
        button.Width = 28;
        button.Height = 28;
        button.Margin = new Thickness(3, 0, 0, 0);
        Describe(button, label);
        return button;
    }

    static void Describe(Button button, string name)
    {
        if (Equals(button.ToolTip, name)) return;
        button.ToolTip = name;
        AutomationProperties.SetName(button, name);
    }

    FrameworkElement IslandChatPage(Action dismiss)
    {
        var page = new DockPanel();
        var controls = Panel(Chrome(ThemeTone.Inset, "#713E5272"), 11, new Thickness(4),
            Chrome(ThemeTone.Edge, "#43547090"));
        controls.Child = CallControls(dismiss);
        DockPanel.SetDock(controls, Dock.Top);
        page.Children.Add(controls);
        var toolbar = new DockPanel { Margin = new Thickness(2, 4, 1, 3) };
        DockPanel.SetDock(toolbar, Dock.Top);
        page.Children.Add(toolbar);

        var rows = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroll.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        page.Children.Add(scroll);
        var rendered = new Dictionary<string, (TextBlock Name, TextBlock Presence, Button Open, Button Call, CallPress Press)>();
        string[] previous = Array.Empty<string>();

        void Render()
        {
            var service = localChat;
            var favorites = settings.IslandChatPins
                .Distinct(StringComparer.Ordinal)
                .Select(id => (Id: id, Target: FindChatTarget(service, id)))
                .Where(entry => entry.Target is not null).ToArray();
            var ids = favorites.Select(entry => entry.Id).ToArray();
            if (rows.Children.Count == 0 || !previous.SequenceEqual(ids, StringComparer.Ordinal))
            {
                rows.Children.Clear();
                rendered.Clear();
                previous = ids;
                if (favorites.Length == 0)
                {
                    var empty = Label("Выберите контакт или группу", 11, Muted);
                    empty.TextWrapping = TextWrapping.Wrap;
                    rows.Children.Add(empty);
                }
                foreach (var (id, _) in favorites)
                {
                    var row = new DockPanel { Margin = new Thickness(0, 0, 3, 3) };
                    var press = new CallPress(row);
                    var call = CallAction("\uE717", "Позвонить", async () =>
                    {
                        if (settings.IslandChatPins.Contains(id) && press.Matches(ChatWidgetCall(id)?.Buttons ?? default))
                            await CallFromWidget(id, press.Displayed, dismiss);
                    });
                    call.VerticalAlignment = VerticalAlignment.Center;
                    DockPanel.SetDock(call, Dock.Right);
                    row.Children.Add(call);
                    var name = Label("", 11.5, Text, true);
                    name.TextTrimming = TextTrimming.CharacterEllipsis;
                    var status = Label("", 10, Muted);
                    status.TextTrimming = TextTrimming.CharacterEllipsis;
                    var identity = new StackPanel();
                    identity.Children.Add(name);
                    identity.Children.Add(status);
                    var open = Button(identity, () => { dismiss(); OpenLocalChat(id); },
                        Chrome(ThemeTone.Control, "#50476285"), new Thickness(6, 2, 6, 2));
                    open.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    row.Children.Add(open);
                    rows.Children.Add(row);
                    rendered.Add(id, (name, status, open, call, press));
                }
            }

            foreach (var (id, candidate) in favorites)
            {
                var target = candidate!;
                var row = rendered[id];
                int unread = service!.Profile.UnreadCounts.GetValueOrDefault(id);
                int online = target.Peers.Count(service.Online);
                var call = ChatWidgetCall(id);
                row.Press.Displayed = call?.Buttons ?? default;
                row.Name.Text = target.Name + (unread == 0 ? "" : unread > 99 ? " · 99+" : " · " + unread);
                row.Presence.Text = service.IsBlocked(id) ? "Контакт заблокирован" :
                    call?.DockStatus ?? (!service.Listening ? "Сеть недоступна" :
                        target.Group ? online + " на связи" : online > 0 ? "На связи" : "Связь не подтверждена");
                row.Call.IsEnabled = CanCallFromWidget(id);
                Describe(row.Call, ChatWidgetCallLabel(call) + " · " + target.Name);
                Describe(row.Open, "Открыть чат · " + target.Name);
            }
        }

        var watch = new ChatPresenceView(service => settings.IslandChatPins
            .SelectMany(id => ChatPresenceTargets(service, id)), Render);
        void Watch() => WatchChatPresence(watch, page.IsLoaded && page.IsVisible && settings.IslandChatPins.Count > 0);
        page.Loaded += (_, _) => { Watch(); Render(); };
        page.IsVisibleChanged += (_, _) => Watch();
        page.Unloaded += (_, _) => WatchChatPresence(watch, false);
        var chatActions = new ContextMenu { Placement = PlacementMode.Bottom };
        if (TransportWindow.Available) AddMenu(chatActions, "Прямая связь", () => { dismiss(); OpenMessenger(); });
        if (TransportWindow.Available) AddMenu(chatActions, "Сеть Orbit", () => { dismiss(); OpenGroupNetwork(); });
        AddMenu(chatActions, TransportWindow.Available ? "Локальные чаты" : "Открыть чаты",
            () => { dismiss(); ChatFromMenu(); });
        AddMenu(chatActions, "Выбрать избранные чаты…", EditIslandChats);
        var configure = CallAction("\uE712", "Действия с чатами облачка", () => chatActions.IsOpen = true);
        chatActions.PlacementTarget = configure;
        configure.ContextMenu = chatActions;
        configure.Width = configure.Height = 23;
        DockPanel.SetDock(configure, Dock.Right);
        toolbar.Children.Add(configure);
        var title = Label("Избранные чаты", 11.5, Text, true);
        title.VerticalAlignment = VerticalAlignment.Center;
        toolbar.Children.Add(title);
        Render();
        return page;

        async void EditIslandChats()
        {
            try
            {
                var service = await GetLocalChat();
                if (exiting) return;
                var profile = service.Profile;
                var choices = profile.Contacts.Select(contact => (Id: contact.Id, Name: contact.DisplayName))
                    .Concat(profile.Groups.Where(group => group.State == ChatGroupState.Joined)
                        .Select(group => (Id: group.Conversation, Name: "Группа · " + group.Name)))
                    .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
                if (choices.Length == 0)
                {
                    dismiss();
                    ChatFromMenu();
                    return;
                }

                var (dialog, body) = CreateEditor("Избранные чаты облачка", 380);
                var list = new StackPanel();
                var boxes = new Dictionary<string, CheckBox>();
                foreach (var (id, name) in choices)
                {
                    var box = new CheckBox { Content = name, Foreground = Text, Margin = new Thickness(4, 5, 4, 5),
                        IsChecked = settings.IslandChatPins.Contains(id) };
                    boxes.Add(id, box);
                    list.Children.Add(box);
                }
                var viewport = new ScrollViewer { Content = list, MaxHeight = Math.Min(340, SystemParameters.WorkArea.Height * .52),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                viewport.Resources[typeof(ScrollBar)] = ScrollbarStyle;
                body.Children.Add(viewport);
                var done = Button(Label("Сохранить", 12, Dark, true), () => dialog.DialogResult = true, Accent);
                done.IsDefault = true;
                done.HorizontalAlignment = HorizontalAlignment.Right;
                done.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(done);
                if (!ShowEditor(dialog, boxes.Values.First())) return;
                settings.IslandChatPins = boxes.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToList();
                Save();
                Watch();
                Render();
                if (page.IsVisible) QueueChatPresenceProbe();
            }
            catch (Exception ex) when (ChatError(ex)) { if (!exiting) Report(ex.Message); }
        }
    }
}
