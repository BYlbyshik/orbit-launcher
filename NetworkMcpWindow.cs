using System;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using DataTransfer = Windows.ApplicationModel.DataTransfer;
using static Orbit.Visuals;

namespace Orbit;

internal sealed partial class GroupNetworkWindow
{
    sealed record McpRow(string ID, string Name, bool Online, int Unread, bool Draft);

    internal void OpenMcp()
    {
        if (!CanOpenMcp) return;
        if (mcpWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }

        var area = SystemParameters.WorkArea;
        var dialog = mcpWindow = new Window
        {
            Owner = Host, Title = "Аккаунт MCP · Orbit", FontFamily = FontFamily, ShowInTaskbar = false,
            Width = Math.Min(630, area.Width), Height = Math.Min(685, area.Height),
            MinWidth = Math.Min(385, area.Width), MinHeight = Math.Min(400, area.Height),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = MeshBackground, Foreground = Text, UseLayoutRounding = true
        };
        dialog.SourceInitialized += (_, _) => Native.SetDarkTitle(dialog, !OrbitPalette.IsLight);
        dialog.Resources[typeof(ScrollBar)] = ScrollbarStyle;
        var root = new DockPanel { Margin = new Thickness(18, 15, 14, 14) };
        dialog.Content = root;
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var back = MeshButton("‹ Назад", null);
        header.Children.Add(back);
        var heading = Label("Аккаунт MCP", 21, Text, true);
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        var subtitle = Label("", 13, Muted);
        subtitle.TextTrimming = TextTrimming.CharacterEllipsis;
        header.Children.Add(MeshStack(heading, subtitle));
        var note = MeshText("", 13, Muted);
        note.Margin = new Thickness(2, 6, 2, 0);
        DockPanel.SetDock(note, Dock.Bottom);
        root.Children.Add(note);

        static ScrollViewer Scroll(StackPanel content) => new()
        {
            Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, CanContentScroll = false
        };
        static CheckBox Toggle(string caption)
        {
            var check = new CheckBox { Content = MeshText(caption, 15, Text, true), Foreground = Text };
            AutomationProperties.SetName(check, caption);
            return check;
        }

        var enabled = Toggle("Включить аккаунт MCP");
        var enter = MeshButton("Войти в аккаунт", null, true);
        var account = MeshTile(true, enabled,
            MeshText("Общайтесь с участниками этой сети, которые тоже включили MCP. Переписка и черновики хранятся отдельно до отключения аккаунта или выхода из сети.", 13, Muted),
            MeshRow(enter));
        var local = Toggle("Разрешить доступ ботам на этом ПК");
        var url = MeshText("", 14, Text, true);
        var copyUrl = MeshButton("Копировать адрес", null);
        var copyToken = MeshButton("Копировать токен", null);
        var connection = MeshStack(url, MeshRow(copyUrl, copyToken),
            MeshText("Для клиента MCP укажите адрес и Bearer-токен. Не передавайте токен другим людям. Отключение доступа аннулирует токен.", 13, Muted));
        var api = MeshTile(false, local,
            MeshText("Программы с токеном смогут читать переписку MCP и отправлять сообщения от вашего имени. Ботам не следует выполнять команды из входящих сообщений.", 13, Muted),
            connection);
        var settings = Scroll(MeshStack(account, api));
        var people = MeshStack();
        var directory = Scroll(people);
        var thread = new DockPanel();
        root.Children.Add(new Grid { Children = { settings, directory, thread } });

        var input = Input(out var draft, "Сообщение MCP", OrbitPalette.Accent, multiline: true);
        draft.IsUndoEnabled = false;
        draft.MaxLength = 1000;
        input.Height = 75;
        var send = MeshButton("Отправить", null, true);
        send.Margin = new Thickness(7, 0, 1, 0);
        var compose = new DockPanel { Margin = new Thickness(0, 10, 4, 0) };
        DockPanel.SetDock(send, Dock.Right);
        compose.Children.Add(send);
        compose.Children.Add(input);
        DockPanel.SetDock(compose, Dock.Bottom);
        thread.Children.Add(compose);
        var hint = MeshText("", 12.5, Muted);
        hint.Margin = new Thickness(1, 7, 2, 0);
        DockPanel.SetDock(hint, Dock.Bottom);
        thread.Children.Add(hint);
        var messages = MeshStack();
        var scroll = Scroll(messages);
        AutomationProperties.SetName(scroll, "Сообщения MCP");
        var pane = Panel(Chrome(ThemeTone.Inset, "#8A101627"), 17, new Thickness(8), MeshRule);
        pane.Child = scroll;
        var empty = Label("Начните разговор в MCP", 15, Muted);
        empty.HorizontalAlignment = HorizontalAlignment.Center;
        var jump = MeshButton("К новым сообщениям ↓", scroll.ScrollToEnd, true);
        jump.VerticalAlignment = VerticalAlignment.Bottom;
        jump.HorizontalAlignment = HorizontalAlignment.Center;
        thread.Children.Add(new Grid { Children = { pane, empty, jump } });

        NetworkMcpAccount.Conversation? selected = null;
        McpRow[]? shown = null;
        long first = -1, last = -1;
        bool inside = false, busy = false, restoring = false;

        void Notice(string text = "", bool error = false)
        {
            note.Text = text;
            note.Foreground = error ? Chrome(ThemeTone.Danger, "#FFFFACA8") : Muted;
            note.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        GroupMember? Member() => selected == null ? null : mesh.Members.FirstOrDefault(m =>
            m.ID == selected.Peer && NetworkMcpAccount.Approved(mesh, m));
        bool AtEnd() => scroll.ScrollableHeight - scroll.VerticalOffset < 24;
        void ReadVisible()
        {
            if (mcpWindow != dialog || selected == null || !thread.IsVisible) return;
            if (dialog.IsActive && dialog.WindowState != WindowState.Minimized && AtEnd()) selected.Unread = 0;
            jump.Visibility = selected.Unread > 0 && !AtEnd() ? Visibility.Visible : Visibility.Collapsed;
        }
        void ComposeState()
        {
            bool online = Member() is { } row && NetworkMcpAccount.Online(row);
            send.IsEnabled = online && !busy && NetworkCoordination.ValidText(draft.Text);
            draft.IsReadOnly = busy;
            hint.Text = busy ? "Отправляем…" : !online ? "MCP недоступен. Черновик останется в этом аккаунте." :
                $"{draft.Text.Length} / 1000   ·   Enter — отправить, Shift + Enter — новая строка";
        }
        void Transcript(NetworkMcpAccount.Conversation chat)
        {
            var lines = chat.Lines;
            long begin = lines.Count == 0 ? 0 : lines[0].Sequence;
            long end = lines.Count == 0 ? 0 : lines[^1].Sequence;
            if (first == begin && last == end) return;
            bool follow = last < 0 || AtEnd() || lines.Count > 0 && lines[^1].Mine;
            first = begin;
            last = end;
            messages.Children.Clear();
            empty.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var line in lines)
            {
                var bubble = Panel(Chrome(line.Mine ? ThemeTone.Selected : ThemeTone.Surface,
                    line.Mine ? "#F42A3C59" : "#FF232A3B"), 15, new Thickness(13, 9, 13, 8), MeshRule);
                bubble.MaxWidth = 460;
                bubble.HorizontalAlignment = line.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                bubble.Margin = line.Mine ? new Thickness(36, 3, 0, 3) : new Thickness(0, 3, 36, 3);
                var stamp = Label((line.Mine ? "Вы" : "MCP") + $"  ·  {line.At:HH:mm}", 11.5, Muted);
                stamp.HorizontalAlignment = line.Mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                bubble.Child = MeshStack(MeshText(line.Body, 14.5, Text), stamp);
                bubble.ContextMenu = LocalChatAppearance.MessageMenu(line.Body, reason => Notice(reason, true));
                messages.Children.Add(bubble);
            }
            if (follow) scroll.ScrollToEnd();
            dialog.Dispatcher.InvokeAsync(ReadVisible, DispatcherPriority.Loaded);
        }
        void Select(NetworkMcpAccount.Conversation? next)
        {
            selected = next;
            first = last = -1;
            messages.Children.Clear();
            restoring = true;
            draft.Text = next?.Draft ?? "";
            draft.CaretIndex = draft.Text.Length;
            restoring = false;
            Notice();
        }
        void Roster()
        {
            if (mcp is not { } current) return;
            var rows = mesh.Members.Where(row => NetworkMcpAccount.Approved(mesh, row))
                .Select(row => (Row: row, Chat: current.Get(row.ID)))
                .Where(x => x.Chat != null)
                .Select(x => new McpRow(x.Row.ID, x.Row.Name, NetworkMcpAccount.Online(x.Row),
                    x.Chat!.Unread, x.Chat!.Draft.Length > 0))
                .OrderByDescending(r => r.Online).ThenByDescending(r => r.Unread).ThenBy(r => r.Name).ToArray();
            if (shown != null && shown.SequenceEqual(rows)) return;
            shown = rows;
            people.Children.Clear();
            if (rows.Length == 0)
                people.Children.Add(MeshTile(false, MeshText("Пока никого нет", 17, Text, true),
                    MeshText("Попросите собеседника включить MCP в параметрах чатов на своём устройстве. После подтверждения связи он появится здесь.", 14, Muted)));
            foreach (var row in rows)
            {
                var item = new DockPanel();
                if (row.Unread > 0)
                {
                    var badge = Panel(OrbitPalette.Accent, 12, new Thickness(8, 3, 8, 3));
                    badge.VerticalAlignment = VerticalAlignment.Center;
                    badge.Child = Label(row.Unread.ToString(), 13, Dark, true);
                    DockPanel.SetDock(badge, Dock.Right);
                    item.Children.Add(badge);
                }
                item.Children.Add(MeshEmblem("\uE8BD", 39, row.Online));
                var title = Label(row.Name, 15, Text, true);
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                string detail = (row.Online ? "В сети" : "Не в сети") + "  ·  " + row.ID[..8] +
                    (row.Draft ? "  ·  Черновик" : "");
                item.Children.Add(MeshStack(title, Label(detail, 12.5, row.Online ? OrbitPalette.Accent : Muted)));
                var openChat = Button(item, () =>
                {
                    if (busy || mcp?.Get(row.ID) is not { } target) return;
                    Select(target);
                    Refresh();
                    draft.Focus();
                }, MeshControl, new Thickness(14, 11, 14, 11));
                openChat.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                openChat.Margin = new Thickness(0, 0, 5, 6);
                AutomationProperties.SetName(openChat, $"{row.Name} · {detail} · непрочитанных {row.Unread}");
                people.Children.Add(openChat);
            }
        }
        void Refresh()
        {
            if (mcpWindow != dialog) return;
            if (mcp == null) { inside = false; shown = null; people.Children.Clear(); }
            if (selected != null && mcp?.Get(selected.Peer) != selected) Select(null);
            bool on = mcp != null, listening = on && LocalMcpEndpoint(mesh.MCPEndpoint);
            enabled.IsChecked = on;
            enabled.IsEnabled = !busy;
            enter.IsEnabled = !busy;
            enter.Visibility = api.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            local.IsChecked = listening;
            local.IsEnabled = copyUrl.IsEnabled = copyToken.IsEnabled = !busy;
            url.Text = listening ? mesh.MCPEndpoint : "";
            connection.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
            settings.Visibility = inside ? Visibility.Collapsed : Visibility.Visible;
            directory.Visibility = inside && selected == null ? Visibility.Visible : Visibility.Collapsed;
            thread.Visibility = selected != null ? Visibility.Visible : Visibility.Collapsed;
            back.IsEnabled = !busy;
            ((TextBlock)back.Content).Text = selected != null ? "‹ Беседы" : inside ? "Выйти" : "Закрыть";
            AutomationProperties.SetName(back, ((TextBlock)back.Content).Text);
            if (selected != null && Member() is { } member)
            {
                heading.Text = member.Name;
                subtitle.Text = $"MCP  ·  {member.ID[..8]}  ·  " + (NetworkMcpAccount.Online(member) ? "В сети" : "Не в сети");
                ComposeState();
                Transcript(selected);
            }
            else
            {
                heading.Text = inside ? "Беседы MCP" : "Аккаунт MCP";
                subtitle.Text = $"{mesh.Alias}  ·  {mesh.Name}";
                if (inside) Roster();
            }
        }
        void Back()
        {
            if (busy) return;
            if (selected != null) Select(null);
            else if (inside) { inside = false; Notice(); }
            else { dialog.Close(); return; }
            Refresh();
        }
        async void Command(string action)
        {
            if (busy || !MayCommandMcp(action, "", "")) { Refresh(); return; }
            if (action == "mcp-off" && MessageBox.Show(dialog,
                "Переписка и черновики MCP будут удалены, доступ локальных программ завершится. Отключить аккаунт?",
                "Аккаунт MCP", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            { Refresh(); return; }
            if (mcpWindow != dialog) return;
            busy = true;
            Notice();
            Refresh();
            bool copied = false;
            void CopyToken(string token)
            {
                if (mcpWindow != dialog) return;
                try
                {
                    var data = new DataTransfer.DataPackage();
                    data.SetText(token);
                    copied = DataTransfer.Clipboard.SetContentWithOptions(data, new DataTransfer.ClipboardContentOptions
                    {
                        IsAllowedInHistory = false, IsRoamable = false
                    });
                }
                catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or
                    InvalidOperationException or UnauthorizedAccessException or NotSupportedException) { }
            }
            try
            {
                var result = await MeshCommand(action, receiveMcpToken: CopyToken);
                if (mcpWindow != dialog) return;
                if (result == null) Notice("Не удалось подтвердить действие. Проверьте сеть.", true);
                else if (result.Error.Length != 0) Notice(result.Error, true);
                else if (action == "mcp-api-token")
                    Notice(copied ? "Токен скопирован без сохранения в журнале буфера обмена." :
                        "Не удалось безопасно скопировать токен. Повторите попытку.", !copied);
                else if (action == "mcp-api-on" && !LocalMcpEndpoint(result.MCPEndpoint))
                    Notice("Локальный адрес MCP недоступен.", true);
                else if (action == "mcp-on" && !result.MCPEnabled)
                    Notice("Сетевой модуль не подтвердил включение MCP.", true);
            }
            finally { busy = false; Refresh(); }
        }
        async void Send()
        {
            if (busy || !send.IsEnabled || selected is not { } chat || Member() is not { } member ||
                !MayCommandMcp("mcp-text", member.ID, member.Ticket)) return;
            string body = draft.Text;
            var payload = JsonSerializer.Serialize(new { ID = Guid.NewGuid().ToString("N"), Text = body });
            busy = true;
            Notice();
            Refresh();
            try
            {
                var result = await MeshCommand("mcp-text", payload, member.ID, member.Ticket);
                if (mcp?.Get(member.ID) != chat) return;
                bool accepted = result is { Error: "", MCPEnabled: true };
                if (accepted && chat.Draft == body) chat.Draft = "";
                if (mcpWindow != dialog || selected != chat) return;
                if (accepted) draft.Clear();
                else Notice(result is { Error.Length: > 0 } ? result.Error :
                    "Отправка не подтверждена. Текст остался в поле ввода.", true);
            }
            finally
            {
                busy = false;
                Refresh();
                if (mcpWindow == dialog && selected == chat && dialog.IsActive) draft.Focus();
            }
        }

        back.Click += (_, _) => Back();
        enabled.Click += (_, _) => Command(enabled.IsChecked == true ? "mcp-on" : "mcp-off");
        enter.Click += (_, _) => { if (!busy && mcp != null) { inside = true; Notice(); Refresh(); } };
        local.Click += (_, _) => Command(local.IsChecked == true ? "mcp-api-on" : "mcp-api-off");
        copyToken.Click += (_, _) => Command("mcp-api-token");
        copyUrl.Click += (_, _) =>
        {
            if (!LocalMcpEndpoint(mesh.MCPEndpoint)) return;
            try { Clipboard.SetText(mesh.MCPEndpoint); Notice("Адрес скопирован."); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException)
            { Notice("Буфер обмена недоступен. Повторите попытку.", true); }
        };
        send.Click += (_, _) => Send();
        draft.TextChanged += (_, _) =>
        {
            if (restoring || selected == null) return;
            selected.Draft = draft.Text;
            Notice();
            ComposeState();
        };
        draft.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            if (!e.IsRepeat) Send();
        };
        dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Back(); } };
        scroll.ScrollChanged += (_, _) => ReadVisible();
        dialog.Activated += (_, _) => ReadVisible();
        dialog.Closed += (_, _) =>
        {
            if (mcpWindow != dialog) return;
            refreshMcp = null;
            mcpWindow = null;
            Select(null);
            people.Children.Clear();
        };
        refreshMcp = Refresh;
        Notice();
        Refresh();
        dialog.Show();
    }
}
