using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using static Orbit.Visuals;

namespace Orbit;

// A query searches an immutable profile snapshot. Filtering doesn't recreate
// buttons, interrupt the active composer or trigger presence/network requests.
sealed class ChatDirectory
{
    internal sealed record Hit(Guid Id, bool File, DateTimeOffset Stamp, string Text);
    sealed record Row(string Id, Button Button, TextBlock Detail, string Summary, DateTimeOffset Stamp)
    {
        internal Hit? Match;
    }

    readonly Brush accent;
    readonly Action<string, Hit?> open;
    readonly CancellationToken lifetime;
    readonly Dictionary<string, Row> rows = new(StringComparer.Ordinal);
    readonly TextBlock empty;
    readonly Button clear;
    readonly TextBox search;
    readonly ScrollViewer viewport;
    readonly StackPanel list = new() { Name = "ChatDirectory" };
    ChatProfile? profile;
    Dictionary<string, Hit>? matches;
    string? applied;
    bool selectFirst;
    int revision;

    internal ChatDirectory(DockPanel nav, Brush accent, Action<string, Hit?> open, CancellationToken lifetime)
    {
        this.accent = accent;
        this.open = open;
        this.lifetime = lifetime;
        var glass = Glyph("\uE721", 13, Muted);
        glass.Margin = new Thickness(0, 0, 8, 0);
        clear = Button(Glyph("\uE711", 11, Muted), Clear, Brushes.Transparent, new Thickness(5));
        clear.Visibility = Visibility.Collapsed;
        clear.ToolTip = "Очистить поиск";
        AutomationProperties.SetName(clear, "Очистить поиск");
        var surface = Input(out search, "Поиск", accent, "", glass, clear);
        search.Name = "ChatSearch";
        search.MaxLength = 100;
        search.FontSize = 13;
        surface.ToolTip = "Контакты, группы, сообщения и файлы · Ctrl+F";
        surface.Height = 36;
        surface.CornerRadius = new CornerRadius(12);
        surface.Padding = new Thickness(10, 0, 6, 0);
        surface.Margin = new Thickness(0, 0, 0, 9);
        DockPanel.SetDock(surface, Dock.Top);
        nav.Children.Add(surface);
        viewport = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        nav.Children.Add(viewport);
        empty = Label("", 12, Muted);
        empty.TextWrapping = TextWrapping.Wrap;
        empty.Margin = new Thickness(6, 8, 4, 0);
        search.TextChanged += (_, _) =>
        {
            selectFirst = false;
            clear.Visibility = search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            viewport.ScrollToTop();
            Filter();
        };
        search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && search.Text.Length > 0) { e.Handled = true; Clear(); }
            else if (e.Key == Key.Enter && !e.IsRepeat)
            {
                e.Handled = true;
                if (applied == search.Text.Trim()) OpenFirst();
                else selectFirst = true;
            }
            else if (e.Key == Key.Down && applied == search.Text.Trim())
                e.Handled = First()?.Focus() == true;
        };
    }

    void Clear() { search.Clear(); search.Focus(); }
    internal void FocusSearch() { search.Focus(); search.SelectAll(); }
    internal void FocusList() { if (First()?.Focus() != true) FocusSearch(); }
    Button? First() => list.Children.OfType<Button>().FirstOrDefault(button => button.Visibility == Visibility.Visible);

    void OpenFirst()
    {
        selectFirst = false;
        if (First()?.Tag is string id && rows.TryGetValue(id, out var row)) open(id, row.Match);
    }

    static string Clip(string line, int index = 0)
    {
        int start = index > 20 ? index - 8 : 0;
        if (start > 0 && char.IsLowSurrogate(line[start])) start--;
        int length = Math.Min(96, line.Length - start);
        if (length > 0 && char.IsHighSurrogate(line[start + length - 1])) length--;
        return (start > 0 ? "…" : "") + line.Substring(start, length).Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    static Dictionary<string, Hit> Lookup(ChatProfile snapshot, string query)
    {
        var found = new Dictionary<string, Hit>(StringComparer.Ordinal);
        void Consider(string id, Guid key, bool file, DateTimeOffset stamp, string text, bool outgoing)
        {
            if (found.TryGetValue(id, out var current) && current.Stamp >= stamp) return;
            int index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index >= 0) found[id] = new Hit(key, file, stamp, (outgoing ? "Вы · " : "") + Clip(text, index));
        }
        foreach (var m in snapshot.Messages.Reverse())
            Consider(m.Conversation, m.Id, false, m.Stamp, m.Text, m.Outgoing);
        foreach (var f in snapshot.Attachments.Reverse())
        {
            string label = f.Photo ? "Фото" : f.Voice ? "Голосовое сообщение" : f.Name;
            if (f.Caption is { Length: > 0 }) label += " · " + f.Caption;
            Consider(f.Conversation, f.BatchId ?? f.Id, true, f.Stamp, label, f.Outgoing);
        }
        return found;
    }

    async void Filter(bool debounce = true)
    {
        if (profile is not { } snapshot || lifetime.IsCancellationRequested) return;
        int ticket = ++revision;
        string query = search.Text.Trim();
        applied = null;
        if (query.Length == 0) { Apply(query, null); return; }
        try
        {
            if (debounce) await Task.Delay(90, lifetime);
            if (ticket != revision) return;
            var found = await Task.Run(() => Lookup(snapshot, query), lifetime);
            if (ticket != revision || lifetime.IsCancellationRequested) return;
            foreach (var person in snapshot.Contacts)
                if (person.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    person.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    found.TryAdd(person.Id, new Hit(Guid.Empty, false, default, person.Name));
            foreach (var group in snapshot.Groups)
                if (group.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    found.TryAdd(group.Conversation, new Hit(Guid.Empty, false, default, group.Name));
            Apply(query, found);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    void Apply(string query, Dictionary<string, Hit>? found)
    {
        applied = query;
        matches = found;
        foreach (var row in rows.Values)
        {
            var match = found?.GetValueOrDefault(row.Id);
            row.Button.Visibility = found is null || match != null ? Visibility.Visible : Visibility.Collapsed;
            row.Match = match != null && match.Id != Guid.Empty ? match : null;
            row.Detail.Text = row.Match?.Text ?? row.Summary;
            row.Detail.Foreground = row.Match != null ? accent : Muted;
        }
        empty.Text = query.Length == 0 ? "Добавьте контакт или создайте группу кнопкой +." : "Ничего не найдено";
        empty.Visibility = First() == null ? Visibility.Visible : Visibility.Collapsed;
        if (selectFirst && search.IsKeyboardFocusWithin) OpenFirst();
        selectFirst = false;
    }

    internal void Refresh(LocalMessenger service, ChatProfile snapshot, string? active, Func<ChatContact, ContextMenu> menu)
    {
        var last = Lookup(snapshot, "");
        // Selection changes and presence notifications often reuse the same
        // immutable history. Keep its filtered list visible across those renders.
        bool reuse = matches != null && applied == search.Text.Trim() && profile is { } previous &&
            ReferenceEquals(previous.Messages, snapshot.Messages) && ReferenceEquals(previous.Attachments, snapshot.Attachments) &&
            ReferenceEquals(previous.Contacts, snapshot.Contacts) && ReferenceEquals(previous.Groups, snapshot.Groups);
        profile = snapshot;
        rows.Clear();
        var counts = snapshot.UnreadCounts;
        Row Add(string id, string name, bool group, bool online, string fallback, bool invitation = false)
        {
            bool selected = id == active;
            var latest = last.GetValueOrDefault(id);
            int unread = counts.GetValueOrDefault(id);
            var line = new DockPanel();
            var badge = new Grid { Width = 34, Height = 34, Margin = new Thickness(0, 0, 9, 0) };
            var avatar = Panel(Chrome(ThemeTone.Control, "#50476285"), 12);
            if (group) avatar.Child = Glyph("\uE716", 16, accent);
            else
            {
                var initial = Label(StringInfo.GetNextTextElement(name).ToUpperInvariant(), 15, accent, true);
                initial.HorizontalAlignment = HorizontalAlignment.Center;
                avatar.Child = initial;
            }
            badge.Children.Add(avatar);
            if (online)
            {
                var dot = Panel(accent, 6, default, Chrome(ThemeTone.Inset, "#7D1B2740"));
                dot.Width = dot.Height = 10;
                dot.HorizontalAlignment = HorizontalAlignment.Right;
                dot.VerticalAlignment = VerticalAlignment.Bottom;
                badge.Children.Add(dot);
            }
            line.Children.Add(badge);
            var trailing = new StackPanel { Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(trailing, Dock.Right);
            if (latest != null)
            {
                var time = latest.Stamp.ToLocalTime();
                trailing.Children.Add(Label(time.ToString(time.Date == DateTime.Today ? "HH:mm" : "dd.MM"), 10, Muted));
            }
            if (unread > 0)
            {
                var count = Panel(accent, 8, new Thickness(5, 1, 5, 1));
                count.HorizontalAlignment = HorizontalAlignment.Right;
                count.Child = Label(unread > 99 ? "99+" : unread.ToString(), 10, Dark, true);
                trailing.Children.Add(count);
            }
            line.Children.Add(trailing);
            string summary = invitation ? "Приглашение в группу" : latest?.Text ?? fallback;
            var details = new StackPanel();
            var caption = Label(name, 13, invitation ? accent : Text, unread > 0 || selected);
            var detail = Label(summary, 11.5, Muted);
            detail.Margin = new Thickness(0, 2, 0, 0);
            caption.TextTrimming = detail.TextTrimming = TextTrimming.CharacterEllipsis;
            details.Children.Add(caption);
            details.Children.Add(detail);
            line.Children.Add(details);
            var button = Button(line, () =>
            {
                if (applied == search.Text.Trim() && rows.TryGetValue(id, out var row)) open(id, row.Match);
            }, selected ? Chrome(ThemeTone.Selected, "#8059758C") : Brushes.Transparent, new Thickness(8));
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Tag = id;
            button.Margin = new Thickness(0, 0, 0, 3);
            AutomationProperties.SetName(button, name + (unread == 0 ? "" : $" · непрочитанных {unread}"));
            return rows[id] = new Row(id, button, detail, summary, latest?.Stamp ?? default);
        }
        foreach (var person in snapshot.Contacts.OrderBy(person => person.DisplayName))
        {
            bool blocked = service.IsBlocked(person.Id);
            bool online = !blocked && service.Listening && service.Online(person.Id);
            string state = blocked ? "Заблокирован" : online ? "На связи" : "Личный чат";
            var row = Add(person.Id, person.DisplayName, false, online, state);
            row.Button.ToolTip = person.Alias is null ? state : state + "\nИмя в профиле · " + person.Name;
            row.Button.ContextMenu = menu(person);
        }
        foreach (var group in snapshot.Groups.Where(room => room.State != ChatGroupState.Left).OrderBy(room => room.Name))
        {
            string summary = $"{group.Members.Length} участников";
            var row = Add(group.Conversation, group.Name, true, false, summary, group.State == ChatGroupState.Invited);
            row.Button.ToolTip = summary;
        }
        list.Children.Clear();
        foreach (var row in rows.Values.OrderByDescending(row => row.Stamp))
        {
            if (!reuse && search.Text.Trim().Length != 0) row.Button.Visibility = Visibility.Collapsed;
            list.Children.Add(row.Button);
        }
        list.Children.Add(empty);
        if (reuse) Apply(applied!, matches);
        else Filter(debounce: false);
    }
}
