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
    readonly Dictionary<string, Window> networkChats = new();

    internal void OpenNetworkText(string member)
    {
        if (meshClosed) return;
        var control = Coordinator;
        if (control.TextMember(member) is not { } target) return;
        if (networkChats.TryGetValue(member, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var area = SystemParameters.WorkArea;
        var dialog = new Window
        {
            Owner = coordinationDialog is { IsVisible: true } owner ? owner : this,
            Title = "Личный чат · Сеть Orbit",
            FontFamily = FontFamily, ShowInTaskbar = false, UseLayoutRounding = true,
            Background = Chrome(ThemeTone.Window, "#FF131621"), Foreground = Text,
            Width = Math.Min(590, area.Width), Height = Math.Min(720, area.Height),
            MinWidth = Math.Min(368, area.Width), MinHeight = Math.Min(425, area.Height),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.SourceInitialized += (_, _) => Native.SetDarkTitle(dialog, !OrbitPalette.IsLight);
        dialog.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        var accent = OrbitPalette.Accent;
        var shell = new DockPanel();
        dialog.Content = shell;

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(header, Dock.Top);
        shell.Children.Add(header);
        var symbol = Panel(Chrome(ThemeTone.Selected, "#FF2B3048"), 15);
        symbol.Width = symbol.Height = 45;
        symbol.Margin = new Thickness(0, 0, 12, 0);
        symbol.Child = Glyph("\uE8BD", 19, accent);
        header.Children.Add(symbol);
        var title = Label(target.Name, 20, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var route = MeshText("", 12, accent, true);
        route.Margin = new Thickness(0, 3, 0, 0);
        header.Children.Add(MeshStack(title, route));

        var entry = new StackPanel();
        DockPanel.SetDock(entry, Dock.Bottom);
        shell.Children.Add(entry);
        var consent = new CheckBox
        {
            Content = "Разрешить резервный чат через Telegram",
            Foreground = Text, FontSize = 12.5, Padding = new Thickness(5, 0, 0, 0),
            Margin = new Thickness(0, 0, 0, 5)
        };
        var metadata = MeshText("Нужно согласие на обоих ПК. Текст шифруется. Telegram видит ботов, время и размер сообщений.", 11.5);
        metadata.Margin = default;
        var options = MeshStack(consent, metadata);
        options.Margin = new Thickness(2, 10, 1, 0);
        entry.Children.Add(options);
        var hint = MeshText("", 12);
        hint.Margin = new Thickness(2, 9, 0, 0);
        entry.Children.Add(hint);
        var surface = Input(out var draft, "Напишите сообщение", accent, multiline: true);
        surface.Margin = new Thickness(0, 10, 0, 5);
        draft.MaxLength = 1000;
        draft.FontSize = 14;
        draft.IsUndoEnabled = false;
        entry.Children.Add(surface);
        var commands = new DockPanel();
        entry.Children.Add(commands);
        Button SubmitButton(string name)
        {
            var button = Visuals.Button(Label(name, 14, Dark, true), null, accent, new Thickness(15, 9, 15, 9));
            button.MinHeight = 40;
            AutomationProperties.SetName(button, name);
            return button;
        }
        var direct = SubmitButton("Отправить");
        var reserve = SubmitButton("Отправить через бота");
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
        var panel = Panel(Chrome(ThemeTone.Inset, "#77111521"), 18, new Thickness(7, 9, 5, 9),
            Chrome(ThemeTone.Edge, "#47597594"));
        stage.Children.Add(panel);
        var messages = new StackPanel { Margin = new Thickness(3, 0, 5, 0) };
        var scroll = new ScrollViewer
        {
            Content = messages, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false
        };
        AutomationProperties.SetName(scroll, "История личного чата");
        panel.Child = scroll;
        var empty = MeshText("Начните разговор\nИстория хранится в памяти до выхода из сети.", 13);
        empty.Margin = new Thickness(25, 0, 25, 0);
        empty.TextAlignment = TextAlignment.Center;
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
            if (bottom && dialog.IsActive && dialog.IsVisible && dialog.WindowState != WindowState.Minimized)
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
                    line.Mine ? "#FF293B55" : "#FF23293B"), 15, new Thickness(13, 9, 13, 8));
                bubble.HorizontalAlignment = line.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                bubble.Margin = line.Mine ? new Thickness(42, 3, 0, 3) : new Thickness(0, 3, 42, 3);
                var body = MeshText(line.Body, 14, Text);
                body.Margin = new Thickness(0, 0, 0, 4);
                string channel = line.ViaBot ? line.Mine ? "Принял Telegram" : "Через Telegram" :
                    line.Mine ? "В прямой канал" : "Напрямую";
                var stamp = Label($"{channel}  ·  {line.At:HH:mm}", 11, line.ViaBot ? accent : Muted);
                stamp.HorizontalAlignment = line.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                bubble.Child = MeshStack(body, stamp);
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
                "Нет прямой связи. Можно разрешить резервный чат.";
            hint.Text = message;
            hint.Foreground = error.Length == 0 ? Muted : Chrome(ThemeTone.Danger, "#FFFFACA8");
        }

        void Refresh()
        {
            if (closed) return;
            if (control.TextMember(member) is not { } row) { dialog.Close(); return; }
            var peer = control.Peer(member);
            title.Text = row.Name;
            bool directLink = row.Linked && row.Ticket.Length != 0;
            route.Text = directLink ? "Прямая связь" :
                control.BackupReady(member) ? "Резервный канал · Telegram" : "Нет соединения";
            route.Foreground = directLink || control.BackupReady(member) ? accent : Muted;
            options.Visibility = peer == null ? Visibility.Collapsed : Visibility.Visible;
            consent.IsChecked = peer?.Backup == true;
            consent.IsEnabled = peer is { Backup: true } ||
                (control.Connected && control.Enabled && peer is { Paused: false });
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
                    if (dialog.IsActive) draft.Focus();
                }
            }
        }

        void Resize()
        {
            bool compact = dialog.ActualHeight < 540 || dialog.ActualWidth < 440;
            shell.Margin = new Thickness(compact ? 13 : 20);
            surface.Height = compact ? 59 : 85;
            title.FontSize = compact ? 17 : 20;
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
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; dialog.Close(); } };
        dialog.Activated += (_, _) => Schedule();
        dialog.SizeChanged += (_, _) => Resize();
        scroll.ScrollChanged += (_, _) => ReadVisible();
        dialog.Closed += (_, _) =>
        {
            closed = true;
            control.TextChanged -= ChangedFor;
            control.Changed -= Schedule;
            networkChats.Remove(member);
            draft.Clear();
            messages.Children.Clear();
        };
        networkChats.Add(member, dialog);
        control.TextChanged += ChangedFor;
        control.Changed += Schedule;
        Resize();
        Refresh();
        dialog.Show();
        draft.Focus();
    }
}
