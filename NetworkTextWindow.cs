using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    sealed record ThreadPanel(DockPanel View, Action Open, Action Dispose);
    readonly Dictionary<string, ThreadPanel> networkChats = new();
    readonly Grid networkSurface = new();
    readonly DockPanel networkMain = new() { Margin = new Thickness(18,8,12,8), MaxWidth = 1120 };

    internal void ShowNetworkMain()
    {
        foreach (var panel in networkChats.Values) panel.View.Visibility = Visibility.Collapsed;
        Host.HideRoomViews();
        networkMain.Visibility = Visibility.Visible;
    }

    internal void OpenNetworkText(string member)
    {
        if (meshClosed) return;
        var control = Coordinator;
        if (control.TextMember(member) is not { } target) return;
        if (coordinationDialog is { IsVisible:true } modal)
        {
            modal.Close();
            Dispatcher.InvokeAsync(()=>OpenNetworkText(member),DispatcherPriority.Background);
            return;
        }
        Host.SelectThread(ThreadKey(member));
    }

    internal void PresentText(string member)
    {
        if (meshClosed || Coordinator.TextMember(member) is not { } target) return;
        var control = Coordinator;
        if (networkChats.TryGetValue(member,out var existing)) { existing.Open(); return; }
        var dialog = Host;
        var accent = OrbitPalette.Accent;
        var shell = new DockPanel { MaxWidth = 1000, Visibility = Visibility.Collapsed };
        networkSurface.Children.Add(shell);

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top);
        shell.Children.Add(header);
        var back = MeshButton("‹  Беседы",Host.ReturnToChats);
        DockPanel.SetDock(back,Dock.Right);
        header.Children.Add(back);
        var symbol = LocalChatAppearance.Avatar(target.Name, false, false, 40, "net:" + member, AvatarAlias(target));
        header.Children.Add(symbol);
        var title = Label(target.Name, 20, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var route = MeshText("", 13, Muted);
        route.Margin = default;
        var light = Panel(Muted, 4);
        light.Width = light.Height = 7;
        light.Margin = new Thickness(0, 0, 7, 0);
        var connection = new DockPanel { Margin = new Thickness(1, 2, 0, 0), Children = { light, route } };
        header.Children.Add(MeshStack(title, connection));

        var entry = new StackPanel();
        DockPanel.SetDock(entry, Dock.Bottom);
        shell.Children.Add(entry);
        var consentTitle = MeshText("Разрешить резервный чат через Telegram", 13, Text, true);
        consentTitle.Margin = default;
        var consent = new CheckBox
        {
            Content = consentTitle,
            Foreground = Text,
            Margin = new Thickness(0, 0, 0, 5)
        };
        AutomationProperties.SetName(consent, consentTitle.Text);
        var metadata = MeshText("Нужно согласие на обоих ПК. Текст шифруется. Telegram видит ботов, время и размер сообщений.", 12, Muted);
        metadata.Margin = new Thickness(23, 0, 0, 0);
        var options = MeshStack(consent, metadata);
        options.Margin = new Thickness(2, 10, 1, 0);
        entry.Children.Add(options);
        var hint = MeshText("", 12.5, Muted);
        hint.Margin = new Thickness(2, 9, 0, 0);
        entry.Children.Add(hint);
        var surface = Input(out var draft, "Напишите сообщение", accent, multiline: true);
        surface.Margin = new Thickness(0, 10, 0, 5);
        draft.MaxLength = 1000;
        draft.FontSize = 15;
        draft.IsUndoEnabled = false;
        entry.Children.Add(surface);
        var commands = new DockPanel();
        entry.Children.Add(commands);
        var direct = MeshButton("Отправить", null, true);
        var reserve = MeshButton("Отправить через бота", null, true);
        foreach (var button in new[] { direct, reserve })
        {
            button.Margin = new Thickness(6, 2, 0, 0);
            DockPanel.SetDock(button, Dock.Right);
            commands.Children.Add(button);
        }
        var length = Label("", 12, Muted);
        length.Margin = new Thickness(3, 0, 0, 0);
        commands.Children.Add(length);

        var stage = new Grid();
        shell.Children.Add(stage);
        var panel = Panel(Chrome(ThemeTone.Inset, "#8A101627"), 19, new Thickness(8, 10, 6, 10), MeshRule);
        stage.Children.Add(panel);
        var messages = new StackPanel { Margin = new Thickness(3, 0, 5, 0) };
        var scroll = new ScrollViewer
        {
            Content = messages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false
        };
        AutomationProperties.SetName(scroll, "История личного чата");
        panel.Child = scroll;
        var emptyTitle = MeshText("Начните разговор", 17, Text, true);
        var emptyNote = MeshText("История хранится в памяти до выхода из сети.", 13, Muted);
        emptyTitle.TextAlignment = emptyNote.TextAlignment = TextAlignment.Center;
        emptyNote.Margin = default;
        var empty = MeshStack(emptyTitle, emptyNote);
        empty.Margin = new Thickness(18, 0, 18, 0);
        empty.MaxWidth = 285;
        empty.VerticalAlignment = VerticalAlignment.Center;
        empty.IsHitTestVisible = false;
        stage.Children.Add(empty);
        var jump = MeshButton("↓  К новым", scroll.ScrollToEnd, true);
        jump.VerticalAlignment = VerticalAlignment.Bottom;
        jump.HorizontalAlignment = HorizontalAlignment.Center;
        jump.Margin = new Thickness(0, 0, 0, 10);
        jump.Visibility = Visibility.Collapsed;
        stage.Children.Add(jump);

        bool closed = false, queued = false, sending = false;
        string? last = null, first = null;
        string error = "";
        bool AtEnd() => scroll.ScrollableHeight - scroll.VerticalOffset < 26;

        void ReadVisible()
        {
            if (closed) return;
            bool bottom = AtEnd();
            if (bottom && dialog.IsActive && shell.IsVisible && dialog.WindowState != WindowState.Minimized)
                control.MarkTextRead(member);
            jump.Visibility = !bottom && control.UnreadText(member) > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void Messages()
        {
            var lines = control.TextLines(member);
            string? earliest = lines.Count == 0 ? null : lines[0].Id;
            string? latest = lines.Count == 0 ? null : lines[^1].Id;
            if (first == earliest && last == latest) return;
            bool follow = last == null || AtEnd() || (lines.Count > 0 && lines[^1].Mine);
            first = earliest;
            last = latest;
            empty.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            messages.Children.Clear();
            foreach (var line in lines)
            {
                var bubble = Panel(Chrome(line.Mine ? ThemeTone.Selected : ThemeTone.Surface,
                    line.Mine ? "#F42A3C59" : "#FF232A3B"), 16, new Thickness(13, 9, 13, 8), MeshRule);
                bubble.CornerRadius = line.Mine ? new CornerRadius(16, 16, 5, 16) : new CornerRadius(16, 16, 16, 5);
                bubble.MaxWidth = 530;
                bubble.HorizontalAlignment = line.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                bubble.Margin = line.Mine ? new Thickness(42, 3, 0, 3) : new Thickness(0, 3, 42, 3);
                var body = MeshText(line.Body, 14.5, Text);
                body.Margin = new Thickness(0, 0, 0, 4);
                string channel = line.ViaBot ? line.Mine ? "Принял Telegram" : "Через Telegram" :
                    line.Mine ? "В прямой канал" : "Напрямую";
                var stamp = Label($"{channel}  ·  {line.At:HH:mm}", 11.5, Muted, line.ViaBot);
                stamp.HorizontalAlignment = line.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                bubble.Child = MeshStack(body, stamp);
                bubble.ContextMenu = LocalChatAppearance.MessageMenu(line.Body, reason => { error = reason; Buttons(); });
                messages.Children.Add(bubble);
            }
            if (follow) scroll.ScrollToEnd();
            dialog.Dispatcher.InvokeAsync(ReadVisible, DispatcherPriority.Loaded);
        }

        void Buttons()
        {
            var row = control.TextMember(member);
            bool linked = row is { Linked: true } && row.Ticket.Length != 0;
            bool backup = !linked && control.BackupReady(member);
            bool working = sending || control.TextSending(member);
            bool valid = !working && NetworkCoordination.ValidText(draft.Text);
            length.Text = $"{draft.Text.Length} / 1000";
            direct.Visibility = backup ? Visibility.Collapsed : Visibility.Visible;
            reserve.Visibility = backup ? Visibility.Visible : Visibility.Collapsed;
            direct.IsEnabled = linked && valid;
            reserve.IsEnabled = backup && valid;
            draft.IsReadOnly = working;
            string message = error.Length > 0 ? error :
                working ? "Отправляем…" :
                linked ? "Enter — отправить. Shift + Enter — новая строка." :
                backup ? "Отправка только по кнопке. Доставка собеседнику не подтверждается." :
                control.Peer(member) is null ? "Нет прямой связи. Для резерва привяжите участника в настройках координации." :
                !control.Connected ? "Нет прямой связи. Координация через Telegram отключена." :
                control.Peer(member)?.Paused == true ? "Координация с участником на паузе." :
                !control.CanBackup(member) ? "Подтвердите участие в сети и сверьте код с собеседником." :
                "Нет прямой связи. Можно разрешить резервный чат.";
            hint.Text = message;
            hint.Foreground = error.Length == 0 ? Muted : Chrome(ThemeTone.Danger, "#FFFFACA8");
        }

        void Refresh()
        {
            if (closed) return;
            if (control.TextMember(member) is not { } row) { Release(); return; }
            if (shell.Visibility != Visibility.Visible) return;
            var peer = control.Peer(member);
            title.Text = row.Name;
            bool directLink = row.Linked && row.Ticket.Length != 0;
            route.Text = directLink ? "Orbit" :
                control.BackupReady(member) ? "Резервный канал · Telegram" : "Нет соединения";
            light.Background = directLink || control.BackupReady(member) ? accent : Muted;
            options.Visibility = peer == null ? Visibility.Collapsed : Visibility.Visible;
            consent.IsChecked = peer?.Backup == true;
            consent.IsEnabled = peer is { Backup: true } ||
                control.CanBackup(member);
            Buttons();
            Messages();
            ReadVisible();
        }

        void Schedule()
        {
            if (closed || queued) return;
            queued = true;
            dialog.Dispatcher.InvokeAsync(() => { queued = false; Refresh(); }, DispatcherPriority.Background);
        }
        void ChangedFor(string id) { if (id.Length == 0 || id == member) Schedule(); }

        async void Send(bool viaBot)
        {
            if (sending || closed || (viaBot ? !reserve.IsEnabled : !direct.IsEnabled)) return;
            sending = true;
            error = "";
            Buttons();
            try
            {
                bool accepted = await control.SendText(member, draft.Text, viaBot);
                if (closed) return;
                if (accepted) draft.Clear();
                else error = "Отправка не подтверждена. Текст остался в поле ввода.";
            }
            finally
            {
                sending = false;
                if (!closed)
                {
                    Refresh();
                    if (dialog.IsActive && shell.IsVisible) draft.Focus();
                }
            }
        }

        void Resize()
        {
            bool compact = dialog.ActualHeight < 540 || dialog.ActualWidth < 440;
            shell.Margin = new Thickness(compact ? 13 : 20);
            surface.Height = compact ? 59 : 85;
            title.FontSize = compact ? 17 : 21;
            header.Margin = new Thickness(0, 0, 0, compact ? 8 : 14);
            symbol.Width = symbol.Height = compact ? 39 : 46;
            metadata.Margin = new Thickness(compact ? 0 : 23, 0, 0, 0);
            emptyTitle.FontSize = compact ? 15 : 17;
        }

        direct.Click += (_, _) => Send(false);
        reserve.Click += (_, _) => Send(true);
        consent.Click += (_, _) =>
        {
            error = "";
            control.SetBackup(member, consent.IsChecked == true);
            Refresh();
        };
        draft.TextChanged += (_, _) => { error = ""; Buttons(); };
        draft.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None ||
                direct.Visibility != Visibility.Visible) return;
            e.Handled = true;
            if (!e.IsRepeat && direct.IsEnabled) Send(false);
        };
        shell.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Host.ReturnToChats(); } };
        void Activated(object? sender,EventArgs args) { if (shell.IsVisible) Schedule(); }
        dialog.Activated += Activated;
        shell.SizeChanged += (_, _) => Resize();
        shell.IsVisibleChanged += (_,_) => { if (shell.IsVisible) Schedule(); };
        scroll.ScrollChanged += (_, _) => ReadVisible();
        void Release()
        {
            if (closed) return;
            closed = true;
            dialog.Activated -= Activated;
            control.TextChanged -= ChangedFor;
            control.Changed -= Schedule;
            if (shell.Visibility == Visibility.Visible) ShowNetworkMain();
            networkSurface.Children.Remove(shell);
            networkChats.Remove(member);
            draft.Clear();
            messages.Children.Clear();
        }
        void Open()
        {
            ShowNetworkMain();
            networkMain.Visibility = Visibility.Collapsed;
            shell.Visibility = Visibility.Visible;
            Resize();
            Refresh();
            if (IsVisible && dialog.IsActive) draft.Focus();
        }
        networkChats.Add(member, new(shell,Open,Release));
        control.TextChanged += ChangedFor;
        control.Changed += Schedule;
        Open();
    }
}
