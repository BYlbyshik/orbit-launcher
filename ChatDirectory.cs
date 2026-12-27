using System;
using System.Collections.Generic;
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

    internal Func<IEnumerable<OrbitThread>>? OrbitRows;
    internal Func<FrameworkElement>? Welcome;
    readonly Border compactStart = new();
    bool compact, lan, listening;
    internal bool Compact
    {
        set
        {
            if (value==compact) return;
            compact=value;
            ShowEmpty();
        }
    }
    OrbitThread[] routes = [];
    (bool Blocked, bool Online, string Status)[] presence = [];
    string? selection;
    readonly Dictionary<string,string> extraNames = new(StringComparer.Ordinal);
    readonly Brush accent;
    readonly Action<string, Hit?> open;
    readonly CancellationToken lifetime;
    readonly Dictionary<string, Row> rows = new(StringComparer.Ordinal);
    readonly TextBlock empty;
    readonly Button clear;
    readonly TextBox search;
    readonly ScrollViewer viewport;
    readonly StackPanel list = new() { Name = "ChatDirectory" };
    readonly TextBlock recent = Heading("Недавние"), contacts = Heading("Другие чаты");
    ChatProfile? profile;
    Dictionary<string, Hit>? matches;
    string? applied;
    bool selectFirst;
    int revision;

    static TextBlock Heading(string title)
    {
        var text=Label(title,12,Muted,true);
        text.Margin=new Thickness(9,8,0,6);
        return text;
    }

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
        var keys = Panel(Chrome(ThemeTone.Control,"#65455470"),7,new Thickness(6,2,6,2));
        keys.VerticalAlignment=VerticalAlignment.Center;
        keys.Child=Label("Ctrl + F",10.5,Muted);
        var surface = Input(out search, "Поиск", accent, "", glass, new Grid { Children = { keys,clear } });
        search.Name = "ChatSearch";
        search.MaxLength = 100;
        search.FontSize = 14;
        surface.ToolTip = "Контакты, группы, сообщения и файлы · Ctrl+F";
        surface.Height = 41;
        surface.CornerRadius = new CornerRadius(14);
        surface.Padding = new Thickness(12, 0, 6, 0);
        surface.Margin = new Thickness(0, 0, 0, 5);
        void KeyHint() => keys.Visibility=surface.ActualWidth>=220 && search.Text.Length==0 &&
            !search.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        surface.SizeChanged+=(_,_)=>KeyHint();
        search.IsKeyboardFocusWithinChanged+=(_,_)=>KeyHint();
        DockPanel.SetDock(surface, Dock.Top);
        nav.Children.Add(surface);
        viewport = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        viewport.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        nav.Children.Add(viewport);
        empty = Label("", 12, Muted);
        empty.TextWrapping = TextWrapping.Wrap;
        empty.TextAlignment = TextAlignment.Center;
        empty.LineHeight = 18;
        empty.Margin = new Thickness(10, 14, 10, 4);
        search.TextChanged += (_, _) =>
        {
            selectFirst = false;
            KeyHint();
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
            bool extra = extraNames.TryGetValue(row.Id, out var title) && title.Contains(query, StringComparison.OrdinalIgnoreCase);
            row.Button.Visibility = found is null || match != null || extra ? Visibility.Visible : Visibility.Collapsed;
            row.Match = match != null && match.Id != Guid.Empty ? match : null;
            row.Detail.Text = row.Match?.Text ?? row.Summary;
            row.Detail.Foreground = row.Match != null ? accent : Muted;
        }
        recent.Visibility = contacts.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowEmpty();
        if (selectFirst && search.IsKeyboardFocusWithin) OpenFirst();
        selectFirst = false;
    }

    void ShowEmpty()
    {
        bool noRows = First() == null;
        bool start = noRows && compact && search.Text.Trim().Length == 0 && Welcome != null;
        if (start && compactStart.Child == null) compactStart.Child = Welcome!();
        compactStart.Visibility = start ? Visibility.Visible : Visibility.Collapsed;
        empty.Text = search.Text.Trim().Length == 0 ? "Здесь появятся контакты и группы." : "Ничего не найдено";
        empty.Visibility = noRows && !start ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Refresh(LocalMessenger service, ChatProfile snapshot, string? active, Func<ChatContact, ContextMenu> menu)
    {
        var peers = (OrbitRows?.Invoke() ?? Array.Empty<OrbitThread>()).ToArray();
        var states = snapshot.Contacts.Select(person =>
        {
            bool blocked = service.IsBlocked(person.Id);
            bool online = !blocked && service.Listening && service.Online(person.Id);
            string state = blocked ? "Заблокирован" : online ? service.ChatPath(person.Id) : "Не в сети";
            return (Blocked:blocked, Online:online, Status:state);
        }).ToArray();
        // A presence sweep or call update should not rebuild a directory of
        // unchanged WPF buttons, drop keyboard focus or restart a running search.
        if (ReferenceEquals(profile, snapshot) && active==selection && lan==service.LanListening && listening==service.Listening &&
            routes.SequenceEqual(peers) && presence.SequenceEqual(states)) return;
        if (lan!=service.LanListening || snapshot.Contacts.Length!=0) compactStart.Child = null;
        lan = service.LanListening;
        listening = service.Listening;
        routes = peers;
        presence = states;
        selection = active;
        var last = Lookup(snapshot, "");
        // Selection changes and presence notifications often reuse the same
        // immutable history. Keep its filtered list visible across those renders.
        bool reuse = matches != null && applied == search.Text.Trim() && profile is { } previous &&
            ReferenceEquals(previous.Messages, snapshot.Messages) && ReferenceEquals(previous.Attachments, snapshot.Attachments) &&
            ReferenceEquals(previous.Contacts, snapshot.Contacts) && ReferenceEquals(previous.Groups, snapshot.Groups);
        profile = snapshot;
        rows.Clear();
        extraNames.Clear();
        var counts = snapshot.UnreadCounts;
        Row Add(string id, string name, bool group, bool online, string fallback, bool invitation = false, int? unreadOverride = null)
        {
            bool selected = id == active;
            var latest = last.GetValueOrDefault(id);
            int unread = unreadOverride ?? counts.GetValueOrDefault(id);
            var line = new DockPanel();
            line.Children.Add(LocalChatAppearance.Avatar(name, group, online,40));
            var trailing = new StackPanel { Margin = new Thickness(5, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(trailing, Dock.Right);
            if (latest != null)
            {
                var time = latest.Stamp.ToLocalTime();
                trailing.Children.Add(Label(time.ToString(time.Date == DateTime.Today ? "HH:mm" : "dd.MM"),
                    11, unread > 0 ? accent : Muted));
            }
            if (unread > 0)
            {
                var count = Panel(accent, 10, new Thickness(6, 1, 6, 1));
                count.MinWidth=count.MinHeight=18;
                count.Margin = new Thickness(0, 3, 0, 0);
                count.HorizontalAlignment = HorizontalAlignment.Right;
                var number=Label(unread > 99 ? "99+" : unread.ToString(), 11, Dark, true);
                number.TextAlignment=TextAlignment.Center;
                count.Child = number;
                trailing.Children.Add(count);
            }
            line.Children.Add(trailing);
            string summary = invitation ? "Приглашение в группу" : latest?.Text ?? fallback;
            var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var caption = Label(name, 14, invitation ? accent : Text, true);
            var detail = Label(summary, 12.5, Muted);
            detail.Margin = new Thickness(0, 2, 0, 0);
            caption.TextTrimming = detail.TextTrimming = TextTrimming.CharacterEllipsis;
            details.Children.Add(caption);
            details.Children.Add(detail);
            line.Children.Add(details);
            var button = Button(line, () =>
            {
                if (applied == search.Text.Trim() && rows.TryGetValue(id, out var row)) open(id, row.Match);
            }, selected ? OrbitGlass.Surface(true) : Brushes.Transparent, new Thickness(9, 9, 8, 9));
            if (selected) button.BorderBrush = OrbitGlass.Rim();
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Tag = id;
            button.Margin = new Thickness(0, 0, 0, 3);
            AutomationProperties.SetName(button, name + (unread == 0 ? "" : $" · непрочитанных {unread}"));
            return rows[id] = new Row(id, button, detail, summary, latest?.Stamp ?? default);
        }
        // Only a mutually authenticated contact may be merged. Names and IPs
        // alone are never evidence that two conversations have the same peer.
        foreach (var remote in peers)
        {
            if (remote.LocalContact is string known && snapshot.Contacts.Any(p=>p.Id == known))
            {
                extraNames[known] = remote.Name + " " + remote.Route;
                continue;
            }
            extraNames[remote.Key] = remote.Name + " " + remote.Route;
            var row = Add(remote.Key, remote.Name, false, remote.Online, remote.Route, unreadOverride: remote.Unread);
            row.Button.ToolTip = remote.Route;
        }
        foreach (var (person, state) in snapshot.Contacts.Zip(states).OrderBy(pair => pair.First.DisplayName))
        {
            var row = Add(person.Id, person.DisplayName, false, state.Online, state.Status);
            row.Button.ToolTip = person.Alias is null ? state.Status : state.Status + "\nИмя в профиле · " + person.Name;
            row.Button.ContextMenu = menu(person);
        }
        foreach (var group in snapshot.Groups.Where(room => room.State != ChatGroupState.Left).OrderBy(room => room.Name))
        {
            string summary = LocalChatAppearance.MemberCount(group.Members.Length);
            var row = Add(group.Conversation, group.Name, true, false, summary, group.State == ChatGroupState.Invited);
            row.Button.ToolTip = summary;
        }
        list.Children.Clear();
        bool split=rows.Values.Any(row=>row.Stamp!=default)&&rows.Values.Any(row=>row.Stamp==default);
        if (split) list.Children.Add(recent);
        bool firstContact=split;
        foreach (var row in rows.Values.OrderByDescending(row => row.Stamp))
        {
            if (firstContact && row.Stamp==default)
            {
                list.Children.Add(contacts);
                firstContact=false;
            }
            if (!reuse && search.Text.Trim().Length != 0) row.Button.Visibility = Visibility.Collapsed;
            list.Children.Add(row.Button);
        }
        list.Children.Add(empty);
        if (rows.Count==0) list.Children.Add(compactStart);
        if (reuse) Apply(applied!, matches);
        else Filter(debounce: false);
    }
}
