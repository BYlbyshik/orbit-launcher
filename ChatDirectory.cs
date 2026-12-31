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
using System.Windows.Media.Animation;
using static Orbit.Visuals;

namespace Orbit;

// A query searches an immutable profile snapshot. Filtering doesn't recreate
// buttons, interrupt the active composer or trigger presence/network requests.
sealed class ChatDirectory
{
    internal sealed record Hit(Guid Id, bool File, DateTimeOffset Stamp, string Text, string? Author = null,
        string? Query = null);
    sealed record Row(string Id, Button Button, Border Mark, TextBlock Detail, string Summary, DateTimeOffset Stamp, bool Group, int Unread)
    {
        internal Hit? Match;
    }

    internal Func<IEnumerable<OrbitThread>>? OrbitRows;
    internal Func<FrameworkElement>? Welcome;
    readonly Border compactStart = new();
    internal IReadOnlyDictionary<string,string>? Drafts { get; set; }
    bool compact, lan, listening, listOnly;
    internal bool ListOnly
    {
        set
        {
            if (listOnly == value) return;
            listOnly = value;
            // Going back on a small screen keeps the selected conversation ID.
            if (selection != null) RefreshDraft(selection);
        }
    }
    internal void RefreshDraft(string id)
    {
        if (rows.TryGetValue(id, out var row))
            PaintPreview(row, search.Text.Trim().Length == 0);
    }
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
    enum FilterKind { All, Unread, Groups }
    FilterKind filter;
    readonly Grid filters = new() { Height = 38, Margin = new Thickness(0, 0, 0, 7) };
    readonly List<(FilterKind Kind, Button Button, TextBlock Title, Border Mark)> tabs = [];
    readonly TextBlock countLabel = Label("", 11, Dark, true);
    readonly Border countBadge;
    readonly Button reset;
    readonly StackPanel noResults;
    int totalUnread;
    ChatProfile? profile;
    Dictionary<string, Hit>? latestByConversation;
    Dictionary<string, Hit>? matches;
    string? applied;
    bool selectFirst;
    int revision;

    internal ChatDirectory(DockPanel nav, Brush accent, Action<string, Hit?> open, CancellationToken lifetime)
    {
        this.accent = accent;
        this.open = open;
        this.lifetime = lifetime;
        var glass = Glyph("\uE721", 15, Muted);
        glass.Margin = new Thickness(0, 0, 9, 0);
        clear = Button(Glyph("\uE711", 11, Muted), Clear, Brushes.Transparent, new Thickness(5));
        clear.Visibility = Visibility.Collapsed;
        clear.ToolTip = "Очистить поиск";
        AutomationProperties.SetName(clear, "Очистить поиск");
        var keys = Panel(Chrome(ThemeTone.Control,"#65455470"),7,new Thickness(6,2,6,2));
        keys.VerticalAlignment=VerticalAlignment.Center;
        keys.Child=Label("Ctrl+F",11,Muted);
        var surface = Input(out search, "Поиск", accent, "", glass, new Grid { Children = { keys,clear } });
        search.Name = "ChatSearch";
        search.MaxLength = 100;
        search.FontSize = 14;
        surface.ToolTip = "Контакты, группы, сообщения и файлы · Ctrl+F";
        surface.Height = 40;
        surface.CornerRadius = new CornerRadius(13);
        surface.Padding = new Thickness(12, 0, 6, 0);
        surface.Margin = new Thickness(2, 0, 2, 5);
        void KeyHint() => keys.Visibility=surface.ActualWidth>=220 && search.Text.Length==0 &&
            !search.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        surface.SizeChanged+=(_,_)=>KeyHint();
        search.IsKeyboardFocusWithinChanged+=(_,_)=>KeyHint();
        DockPanel.SetDock(surface, Dock.Top);
        nav.Children.Add(surface);
        countBadge = Panel(accent, 10, new Thickness(5, 0, 5, 0));
        countBadge.MinWidth = countBadge.Height = 18;
        countBadge.Margin = new Thickness(5, 0, 0, 0);
        countBadge.VerticalAlignment = VerticalAlignment.Center;
        countLabel.TextAlignment = TextAlignment.Center;
        countBadge.Child = countLabel;
        BuildTabs();
        DockPanel.SetDock(filters, Dock.Top);
        nav.Children.Add(filters);
        viewport = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        viewport.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        nav.Children.Add(viewport);
        empty = Label("", 13, Muted);
        empty.TextWrapping = TextWrapping.Wrap;
        empty.TextAlignment = TextAlignment.Center;
        empty.LineHeight = 18;
        empty.Margin = new Thickness(10, 18, 10, 7);
        reset = Button(Label("Показать все чаты", 12.5, accent, true), ResetFilters,
            Brushes.Transparent, new Thickness(12, 7, 12, 7));
        reset.Name = "ChatFilterReset";
        reset.HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(reset, "Показать все чаты");
        noResults = new StackPanel { Children = { empty, reset } };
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
            else if (e.Key == Key.Escape && filter != FilterKind.All) { e.Handled = true; SetFilter(FilterKind.All); }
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

    static string CountText(int count) => count > 99 ? "99+" : count.ToString();

    void BuildTabs()
    {
        filters.Visibility = Visibility.Collapsed;
        var rule = new Border { Background = Chrome(ThemeTone.Edge, "#294F6483"),
            Height = 1, VerticalAlignment = VerticalAlignment.Bottom };
        Grid.SetColumnSpan(rule, 3);
        filters.Children.Add(rule);
        void Tab(FilterKind kind, string title, int width)
        {
            int column = filters.ColumnDefinitions.Count;
            filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
            var caption = Label(title, 12.5, Muted, true);
            var line = new StackPanel { Orientation = Orientation.Horizontal, Children = { caption } };
            if (kind == FilterKind.Unread) line.Children.Add(countBadge);
            var tab = Button(line, () => SetFilter(kind), Brushes.Transparent, new Thickness(0, 5, 0, 6));
            tab.Name = "ChatFilter" + kind;
            tab.ToolTip = title;
            tab.Margin = new Thickness(0, 0, 0, 3);
            AutomationProperties.SetName(tab, title);
            var mark = Panel(accent, 2);
            mark.Height = 3;
            mark.VerticalAlignment = VerticalAlignment.Bottom;
            mark.Margin = new Thickness(5, 0, 5, 0);
            mark.RenderTransformOrigin = new Point(.5, .5);
            mark.IsHitTestVisible = false;
            mark.RenderTransform = new ScaleTransform();
            Grid.SetColumn(tab, column);
            Grid.SetColumn(mark, column);
            filters.Children.Add(tab);
            filters.Children.Add(mark);
            tabs.Add((kind, tab, caption, mark));
        }
        Tab(FilterKind.All, "Все", 19);
        Tab(FilterKind.Unread, "Непрочитанные", 53);
        Tab(FilterKind.Groups, "Группы", 28);
        filters.SizeChanged += (_, e) => { if (e.WidthChanged) FitTabs(); };
        PaintTabs();
    }

    void FitTabs()
    {
        var width = filters.ActualWidth;
        countBadge.Visibility = totalUnread > 0 && width >= (totalUnread > 99 ? 262 : 247)
            ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tab in tabs) tab.Title.FontSize = width < 220 ? 11.5 : 12.5;
    }

    void PaintTabs()
    {
        foreach (var tab in tabs)
        {
            bool selected = filter == tab.Kind;
            tab.Title.Foreground = selected ? accent : Muted;
            tab.Mark.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetItemStatus(tab.Button, selected ? "Выбрано" : "");
            if (selected && filters.IsVisible && OrbitPalette.MotionEnabled)
                tab.Mark.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(.55, 1, TimeSpan.FromMilliseconds(135)) { FillBehavior = FillBehavior.Stop });
        }
    }

    void SetFilter(FilterKind kind)
    {
        if (kind == filter) return;
        filter = kind;
        PaintTabs();
        viewport.ScrollToTop();
        selectFirst = false;
        // A pending search will apply the selected category to its own result.
        if (applied != null) Apply(applied, matches);
    }

    void ResetFilters()
    {
        SetFilter(FilterKind.All);
        Clear();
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
        void Consider(string id, Guid key, bool file, DateTimeOffset stamp, string text, bool outgoing, string? author)
        {
            if (found.TryGetValue(id, out var current) && current.Stamp >= stamp) return;
            int index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index >= 0) found[id] = new Hit(key, file, stamp, (outgoing ? "Вы · " : "") + Clip(text, index),
                outgoing ? null : author);
        }
        // Walk immutable arrays in place, without duplicating long histories.
        for (int i = snapshot.Messages.Length - 1; i >= 0; i--)
        {
            var m = snapshot.Messages[i];
            Consider(m.Conversation, m.Id, false, m.Stamp, m.Text, m.Outgoing, m.GroupId != null ? m.Peer : null);
        }
        for (int i = snapshot.Attachments.Length - 1; i >= 0; i--)
        {
            var f = snapshot.Attachments[i];
            string label = f.Photo ? "Фото" : f.Voice ? "Голосовое сообщение" : f.Name;
            if (f.Caption is { Length: > 0 }) label += " · " + f.Caption;
            Consider(f.Conversation, f.BatchId ?? f.Id, true, f.Stamp, label, f.Outgoing, f.GroupId != null ? f.Peer : null);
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
        PaintRows(query, found);
        if (selectFirst && search.IsKeyboardFocusWithin) OpenFirst();
        selectFirst = false;
    }

    void PaintRows(string query, Dictionary<string, Hit>? found)
    {
        foreach (var row in rows.Values)
        {
            var match = found?.GetValueOrDefault(row.Id);
            bool extra = extraNames.TryGetValue(row.Id, out var title) && title.Contains(query, StringComparison.OrdinalIgnoreCase);
            bool included = filter switch
            {
                FilterKind.Groups => row.Group,
                FilterKind.Unread => row.Unread > 0,
                _ => true
            };
            row.Button.Visibility = included && (found is null || match != null || extra)
                ? Visibility.Visible : Visibility.Collapsed;
            row.Match = match != null && match.Id != Guid.Empty ? match with { Query = query } : null;
            PaintPreview(row, query.Length == 0);
        }
        ShowEmpty();
    }

    void PaintPreview(Row row, bool allowDraft)
    {
        // Draft text is deliberately excluded from searchable, delivered history.
        if (allowDraft && (listOnly || row.Id != selection) &&
            Drafts != null && Drafts.TryGetValue(row.Id, out var draft) && !string.IsNullOrWhiteSpace(draft))
        {
            row.Detail.Text = "Черновик · " + Clip(draft);
            row.Detail.Foreground = Chrome(ThemeTone.Data, "#FFB28F");
            return;
        }
        row.Detail.Text = row.Match?.Text ?? row.Summary;
        row.Detail.Foreground = row.Match != null ? accent : Muted;
    }

    static void PaintSelection(Row row, bool selected)
    {
        row.Mark.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        row.Button.Background = selected ? ButtonSurface(Chrome(ThemeTone.Selected, "#CC475A81")) : Brushes.Transparent;
        AutomationProperties.SetItemStatus(row.Button, selected ? "Текущая беседа" : "");
    }

    void SelectRow(string? id)
    {
        if (selection == id) return;
        var old = selection;
        selection = id;
        bool showDraft = search.Text.Trim().Length == 0;
        if (old != null && rows.TryGetValue(old, out var previous))
        {
            PaintSelection(previous, false);
            PaintPreview(previous, showDraft);
        }
        if (id != null && rows.TryGetValue(id, out var next))
        {
            PaintSelection(next, true);
            PaintPreview(next, showDraft);
        }
    }

    void ShowEmpty()
    {
        bool noRows = First() == null;
        bool searching = search.Text.Trim().Length != 0;
        bool start = rows.Count == 0 && compact && !searching && Welcome != null;
        if (start && compactStart.Child == null) compactStart.Child = Welcome!();
        compactStart.Visibility = start ? Visibility.Visible : Visibility.Collapsed;
        noResults.Visibility = noRows && !start ? Visibility.Visible : Visibility.Collapsed;
        if (!noRows || start) return;
        empty.Text = searching ? "Ничего не найдено" : filter switch
        {
            FilterKind.Groups => "Здесь появятся ваши группы",
            FilterKind.Unread => "Все сообщения прочитаны",
            _ => "Здесь появятся контакты и группы"
        };
        reset.Visibility = searching || filter != FilterKind.All ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void Refresh(LocalMessenger service, ChatProfile snapshot, string? active, Func<ChatContact, ContextMenu> menu)
    {
        var peers = (OrbitRows?.Invoke() ?? Array.Empty<OrbitThread>()).ToArray();
        var states = snapshot.Contacts.Select(person =>
        {
            bool blocked = service.IsBlocked(person.Id);
            var direct = peers.FirstOrDefault(t => t.LocalContact == person.Id && t.Online);
            bool online = !blocked && (direct != null || service.Listening && service.Online(person.Id));
            string state = blocked ? "Заблокирован" : online ? direct?.Route ?? service.ChatPath(person.Id) : "Не в сети";
            return (Blocked:blocked, Online:online, Status:state);
        }).ToArray();
        // A presence sweep or call update should not rebuild a directory of
        // unchanged WPF buttons, drop keyboard focus or restart a running search.
        if (ReferenceEquals(profile, snapshot) && lan==service.LanListening && listening==service.Listening &&
            routes.SequenceEqual(peers) && presence.SequenceEqual(states))
        {
            SelectRow(active);
            return;
        }
        if (lan!=service.LanListening || snapshot.Contacts.Length!=0) compactStart.Child = null;
        lan = service.LanListening;
        listening = service.Listening;
        routes = peers;
        presence = states;
        selection = active;
        bool sameHistory = profile is { } history &&
            ReferenceEquals(history.Messages, snapshot.Messages) && ReferenceEquals(history.Attachments, snapshot.Attachments);
        if (!sameHistory || latestByConversation == null) latestByConversation = Lookup(snapshot, "");
        // Selection changes and presence notifications often reuse the same
        // immutable history. Keep its filtered list visible across those renders.
        bool reuse = sameHistory && matches != null && applied == search.Text.Trim() && profile is { } previous &&
            ReferenceEquals(previous.Contacts, snapshot.Contacts) && ReferenceEquals(previous.Groups, snapshot.Groups);
        profile = snapshot;
        rows.Clear();
        extraNames.Clear();
        var counts = snapshot.UnreadCounts;
        var names = new Dictionary<string, string>(snapshot.Contacts.Length, StringComparer.Ordinal);
        foreach (var contact in snapshot.Contacts) names[contact.Id] = contact.DisplayName;
        Row Add(string id, string name, bool group, bool online, string fallback, bool invitation = false, int? unreadOverride = null)
        {
            var latest = latestByConversation.GetValueOrDefault(id);
            int unread = unreadOverride ?? counts.GetValueOrDefault(id);
            var line = new DockPanel();
            var mark = Panel(accent, 2);
            mark.Width = 3;
            mark.Height = 26;
            mark.Margin = new Thickness(-9, 0, 6, 0);
            mark.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(mark);
            bool remote = id.StartsWith("orbit/", StringComparison.Ordinal);
            line.Children.Add(LocalChatAppearance.Avatar(name, group, online, 44,
                remote ? ChatAvatars.RoomKey(id) : "lan:" + id,
                remote || group ? null : ChatAvatars.LinkedKey(snapshot, id, peers)));
            var header = new DockPanel();
            var preview = new DockPanel { Margin = new Thickness(0, 3, 0, 0), Height = 20 };
            if (latest != null)
            {
                var time = latest.Stamp.ToLocalTime();
                var stamp = Label(time.ToString(time.Date == DateTime.Today ? "HH:mm" : "dd.MM"),
                    11.5, unread > 0 ? accent : Muted);
                stamp.Margin = new Thickness(5, 0, 0, 0);
                DockPanel.SetDock(stamp, Dock.Right);
                header.Children.Add(stamp);
            }
            if (unread > 0)
            {
                var count = Panel(accent, 10, new Thickness(6, 0, 6, 0));
                count.MinWidth = 20;
                count.Margin = new Thickness(6, 0, 0, 0);
                var number = Label(CountText(unread), 11.5, Dark, true);
                number.TextAlignment = TextAlignment.Center;
                count.Child = number;
                DockPanel.SetDock(count, Dock.Right);
                preview.Children.Add(count);
            }
            string summary = invitation ? "Приглашение в группу" : latest?.Text ?? fallback;
            if (!invitation && latest?.Author is { } author && names.TryGetValue(author, out var display))
                summary = display + " · " + summary;
            var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var caption = Label(name, 14.5, invitation ? accent : Text, true);
            var detail = Label(summary, 13, Muted);
            caption.TextTrimming = detail.TextTrimming = TextTrimming.CharacterEllipsis;
            header.Children.Add(caption);
            preview.Children.Add(detail);
            details.Children.Add(header);
            details.Children.Add(preview);
            line.Children.Add(details);
            var button = Button(line, () =>
            {
                if (applied == search.Text.Trim() && rows.TryGetValue(id, out var row)) open(id, row.Match);
            }, Brushes.Transparent, new Thickness(10));
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Tag = id;
            button.Margin = new Thickness(0, 0, 0, 1);
            AutomationProperties.SetName(button, name + (unread == 0 ? "" : $" · непрочитанных {unread}"));
            var row = new Row(id, button, mark, detail, summary, latest?.Stamp ?? default, group, unread);
            PaintSelection(row, id == active);
            return rows[id] = row;
        }
        // Only a mutually authenticated contact may be merged. Names and IPs
        // alone are never evidence that two conversations have the same peer.
        foreach (var remote in peers)
        {
            if (remote.LocalContact is string known && names.ContainsKey(known))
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
            int remoteUnread = peers.Where(t => t.LocalContact == person.Id).Sum(t => t.Unread);
            var row = Add(person.Id, person.DisplayName, false, state.Online, state.Status,
                unreadOverride: remoteUnread + counts.GetValueOrDefault(person.Id));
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
        filters.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (rows.Count == 0 && filter != FilterKind.All)
        {
            filter = FilterKind.All;
            PaintTabs();
        }
        totalUnread = rows.Values.Sum(row => row.Unread);
        countLabel.Text = CountText(totalUnread);
        countBadge.ToolTip = $"Непрочитанных сообщений · {totalUnread}";
        FitTabs();
        foreach (var row in rows.Values.OrderByDescending(row => row.Stamp))
        {
            list.Children.Add(row.Button);
        }
        list.Children.Add(noResults);
        if (rows.Count==0) list.Children.Add(compactStart);
        if (reuse) Apply(applied!, matches);
        else
        {
            // A new message may arrive mid-query. Preserve the previous result
            // until the updated history is searched instead of flashing all rows.
            if (search.Text.Trim().Length != 0)
            {
                if (matches != null) PaintRows(search.Text.Trim(), matches);
                else foreach (var row in rows.Values) row.Button.Visibility = Visibility.Collapsed;
            }
            Filter(debounce: false);
        }
    }
}
