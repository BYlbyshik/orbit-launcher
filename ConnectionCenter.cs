using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using static Orbit.Visuals;

namespace Orbit;

// Prefixes only route the user's input. The transport still validates the entire
// original invitation, network membership, peer identity and both confirmations.
internal sealed class OrbitJoinCode
{
    internal string Value { get; }
    internal bool Network { get; }
    internal bool Answer { get; }
    internal string Label => (Network ? "Сеть Orbit" : "Подключение друга") +
        (Answer ? "  ·  ответ на приглашение" : "  ·  приглашение");

    OrbitJoinCode(string value, bool network, bool answer) =>
        (Value, Network, Answer) = (value, network, answer);

    internal static OrbitJoinCode? Parse(string raw)
    {
        if (raw.Length is 0 or > 30000) return null;
        string value = string.Concat(raw.Where(c => !char.IsWhiteSpace(c) && c is not '\u200B' and not '\uFEFF'));
        int wrap = 0;
        while (value.Length - wrap * 2 >= 2 && value[wrap] is '\u0060' or '*' or '"' && value[wrap] == value[^(wrap+1)]) wrap++;
        if (wrap > 0) value = value[wrap..^wrap];
        value = value.Replace("\\_", "_", StringComparison.Ordinal).Replace("*", "__", StringComparison.Ordinal);
        int dot = value.IndexOf('.');
        if (dot is < 3 or > 4 || dot + 1 >= value.Length) return null;
        var prefix = value[..dot];
        bool network = prefix is "OG3" or "GA3";
        if (!network && prefix is not ("ORB2" or "ORB3" or "ANS2" or "ANS3")) return null;
        if (value.Length > (network ? 28000 : 15000)) return null;
        foreach (char c in value.AsSpan(dot + 1))
            if (!char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_') return null;
        return new(value, network, prefix is "GA3" or "ANS2" or "ANS3");
    }
}

sealed partial class TransportWindow
{
    readonly Grid pages = new();
    readonly Grid workspace = new();
    readonly ContentControl callPane = new() { Visibility = Visibility.Collapsed,
        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    readonly DockPanel callRow = new();
    readonly TextBlock callResult = Label("", 13, Text, true);
    readonly Border callNotice = Panel(Chrome(ThemeTone.Selected, "#AD314964"), 14, new Thickness(12,5,8,5));
    readonly System.Windows.Threading.DispatcherTimer noticeExpiry = new() { Interval = TimeSpan.FromSeconds(8) };

    internal void ShowCallResult(string message)
    {
        if (closed) return;
        noticeExpiry.Stop();
        callResult.Text = message;
        callNotice.Visibility = Visibility.Visible;
        noticeExpiry.Start();
    }

    void ClearCallResult()
    {
        noticeExpiry.Stop();
        callNotice.Visibility = Visibility.Collapsed;
    }
    Button collapseCall = null!;
    bool expandedCall;
    internal bool IsChatPage => localVisible && IsVisible && WindowState != WindowState.Minimized;

    internal void PresentLocalCall(FrameworkElement content, bool activate)
    {
        if (closed) return;
        ClearCallResult();
        if (callPane.Content == null) callPane.Content = content;
        if (callPane.Content != content) return;
        callPane.Visibility = Visibility.Visible;
        ArrangeCall();
        if (activate) BringForward();
    }

    internal void ExpandLocalCall(bool expand)
    {
        expandedCall = expand;
        ArrangeCall();
    }

    internal void ReleaseLocalCall(FrameworkElement content)
    {
        if (callPane.Content != content) return;
        callPane.Content = null;
        expandedCall = false;
        callPane.Visibility = Visibility.Collapsed;
        ArrangeCall();
    }

    void CollapseCall()
    {
        callPane.Visibility = Visibility.Collapsed;
        ArrangeCall();
    }

    void ArrangeCall()
    {
        if (closed) return;
        bool show = callPane.Visibility == Visibility.Visible;
        bool full = show && (expandedCall || workspace.ActualWidth < 990);
        collapseCall.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        workspace.ColumnDefinitions[1].Width = new GridLength(show ? full ? 1 : .83 : 0,GridUnitType.Star);
        workspace.ColumnDefinitions[0].Width = new GridLength(full ? 0 : 1,GridUnitType.Star);
        var next = full ? Visibility.Collapsed : Visibility.Visible;
        if (pages.Visibility == next) return;
        pages.Visibility = next;
        UpdateVisibility();
    }
    readonly TextBlock chatsText = Label("Чаты", 13, Text, true);
    readonly TextBlock chatsBadge = Label("", 11, OrbitPalette.Accent, true);
    readonly Border callStrip = Panel(Chrome(ThemeTone.Selected, "#AD314964"), 14, new Thickness(10,4,10,4));
    FrameworkElement? localPage;
    Button chatsTab = null!;
    internal Action? SettingsRequested { get; set; }
    bool localVisible, prepareGroup, localCallActive;
    int localUnread;
    string? prepareKind;
    internal bool HasVisitedPage { get; private set; }
    internal void ReturnToPage() => BringForward();
    internal void AttachCallControls(FrameworkElement controls) => callRow.Children.Add(controls);
    internal void RefreshCalls(int unread, bool active)
    {
        localUnread = unread;
        localCallActive = active;
        DrawTabs();
    }

    internal void PresentLocal(FrameworkElement page, bool raise = true)
    {
        if (closed) return;
        if (pages.Visibility == Visibility.Collapsed) CollapseCall();
        CancelPending();
        prepareKind = null;
        prepareGroup = false;
        if (localPage == null) { localPage = page; pages.Children.Add(page); }
        HideRemote();
        HasVisitedPage = localVisible = true;
        networkVisible = false;
        stage.Visibility = Visibility.Collapsed;
        if (network != null) network.Visibility = Visibility.Collapsed;
        localPage.Visibility = Visibility.Visible;
        DrawTabs();
        UpdateVisibility();
        if (requestedThread is { } queued)
        {
            requestedThread = null;
            SelectThread(queued);
        }
        if (raise) BringForward();
    }

    internal void ResumeLocal() { if (localPage != null) PresentLocal(localPage); }

    void PrepareInvite(string kind)
    {
        CancelPending();
        entryBar.Visibility = Visibility.Collapsed;
        prepareKind = null;
        if (kind == "group")
        {
            prepareGroup = true;
            SelectPage(true);
            NetworkLoaded(network!);
        }
        else
        {
            prepareKind = kind;
            SelectPage(false);
            SendPreparation();
        }
    }

    void SendPreparation()
    {
        if (prepareKind == null || !ready || networkVisible || localVisible) return;
        Post("prepare|" + prepareKind);
        prepareKind = null;
    }
    Button peerSetup = null!, inputCode = null!, backToChats = null!;
    readonly TextBlock groupText = Label("Сети", 13, Text, true);
    readonly TextBlock groupBadge = Label("", 11, OrbitPalette.Accent, true);
    readonly TextBlock codeHint = Label("", 12, Muted);
    Button groupTab = null!, fill = null!;
    Border entryBar = null!;
    TextBox entry = null!;
    OrbitJoinCode? pending;
    int requestId;
    internal event Action? DirectFocused;

    DockPanel BuildCenter(Action local)
    {
        UseLayoutRounding = true;
        var root = new DockPanel { Background = OrbitGlass.Sky() };
        var top = new DockPanel { Margin = new Thickness(14, 12, 14, 9) };
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);
        Button Tool(string icon, string label, Action click, out TextBlock caption)
        {
            var stack = new StackPanel { Orientation = Orientation.Horizontal };
            stack.Children.Add(Glyph(icon, 15, Text));
            caption = Label(label, 12, Text, true);
            caption.Margin = new Thickness(7, 0, 0, 0);
            stack.Children.Add(caption);
            var b = Button(stack, click, Brushes.Transparent, new Thickness(9, 8, 9, 8));
            b.ToolTip = label;
            AutomationProperties.SetName(b, label);
            b.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(b, Dock.Right);
            top.Children.Add(b);
            return b;
        }
        requestChats = local;
        var hide = Tool("\uE70D", "Свернуть в фон", Hide, out var hideText);
        hideText.Visibility = Visibility.Collapsed;
        hide.ToolTip = "Скрыть окно и оставить соединения активными";
        if (OrbitComponents.TransportOnly)
        {
            Tool("\uE713", "Настройки Transport", () => SettingsRequested?.Invoke(), out var settingsCaption);
            settingsCaption.Visibility = Visibility.Collapsed;
        }
        var help = Tool("\uE897", "Как подключиться", ToggleGuide, out var helpText);
        help.ToolTip = "Как подключиться · F1";
        help.Margin = new Thickness(5,0,3,0);
        PreviewKeyDown += (_,e) =>
        {
            if (e.Key == Key.F1) { ToggleGuide(); e.Handled = true; }
            else if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            { guide.Visibility=Visibility.Collapsed; ToggleDraft(); e.Handled=true; }
            else if (e.Key == Key.Escape && guide.IsVisible) { ToggleGuide(); e.Handled=true; }
        };
        inputCode = Tool("\uE8C8", "Ввести код", () => { guide.Visibility=Visibility.Collapsed; ToggleDraft(); }, out var codeText);
        peerSetup = Tool("\uE8FA", "Подключить друга", Present, out var peerText);
        backToChats = Tool("\uE72B", "К беседам", ReturnToChats, out var backText);
        var tabs = Panel(OrbitGlass.Surface(), 21, new Thickness(5), OrbitGlass.Rim());
        tabs.HorizontalAlignment = HorizontalAlignment.Left;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        tabs.Child = row;
        top.Children.Add(tabs);
        Button Tab(string symbol, TextBlock caption, TextBlock badge, bool group)
        {
            var icon = Glyph(symbol, 15, OrbitPalette.Accent);
            icon.Margin = new Thickness(0, 0, 8, 0);
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Children = { icon, caption, badge } };
            badge.Margin = new Thickness(6, 0, 0, 0);
            var b = Button(strip, () =>
            {
                guide.Visibility = entryBar.Visibility = Visibility.Collapsed;
                if (!group) { ReturnToChats(); return; }
                CancelPending();
                SelectPage(true);
            }, padding: new Thickness(14, 8, 14, 8));
            AutomationProperties.SetName(b, group ? "Сети" : "Чаты");
            b.ToolTip = group ? "Подключить друга, создать сеть или включить VPN" :
                "Все беседы, звонки и демонстрации экрана";
            row.Children.Add(b);
            return b;
        }
        chatsTab = Tab("\uE8BD", chatsText, chatsBadge, false);
        groupTab = Tab("\uE968", groupText, groupBadge, true);
        top.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            double width = e.NewSize.Width - (OrbitComponents.TransportOnly ? 40 : 0);
            helpText.Visibility = width < 790 ? Visibility.Collapsed : Visibility.Visible;
            peerText.Visibility = width < 640 ? Visibility.Collapsed : Visibility.Visible;
            codeText.Visibility = backText.Visibility = width < 540 ? Visibility.Collapsed : Visibility.Visible;
            foreach (var b in new[] { chatsTab, groupTab })
            {
                var cells = ((StackPanel)b.Content).Children;
                bool iconsOnly = width < 317;
                cells[1].Visibility = iconsOnly ? Visibility.Collapsed : Visibility.Visible;
                ((TextBlock)cells[0]).Margin = new Thickness(0,0,iconsOnly ? 0 : 7,0);
                b.Padding = new Thickness(width < 590 ? 7 : 12, 8, width < 590 ? 7 : 12, 8);
            }
        };
        callStrip.Margin = new Thickness(14,0,14,7);
        collapseCall = Button(Label("Свернуть",12,Text,true),CollapseCall,Chrome(ThemeTone.Control,"#484D6080"));
        collapseCall.ToolTip = "Скрыть панель звонка и продолжить разговор";
        collapseCall.Visibility = Visibility.Collapsed;
        collapseCall.Margin = new Thickness(8,0,0,0);
        DockPanel.SetDock(collapseCall,Dock.Right);
        callRow.Children.Add(collapseCall);
        callStrip.Child = callRow;
        DockPanel.SetDock(callStrip,Dock.Top);
        root.Children.Add(callStrip);
        callNotice.Margin = callStrip.Margin;
        callNotice.Visibility = Visibility.Collapsed;
        callResult.TextWrapping = TextWrapping.Wrap;
        callResult.VerticalAlignment = VerticalAlignment.Center;
        var dismiss = Button(Glyph("\uE711", 12, Text), ClearCallResult, Brushes.Transparent);
        AutomationProperties.SetName(dismiss,"Скрыть сообщение о звонке");
        DockPanel.SetDock(dismiss, Dock.Right);
        callNotice.Child = new DockPanel { Children = { dismiss, callResult } };
        DockPanel.SetDock(callNotice, Dock.Top);
        root.Children.Add(callNotice);
        noticeExpiry.Tick += (_,_) => ClearCallResult();
        Closed += (_,_) => ClearCallResult();
        BuildGuide();
        DockPanel.SetDock(guide, Dock.Top);
        root.Children.Add(guide);
        entryBar = BuildCodeEntry();
        DockPanel.SetDock(entryBar, Dock.Top);
        root.Children.Add(entryBar);
        stage.Background = Background;
        System.Windows.Controls.Panel.SetZIndex(stage, 3);
        pages.Children.Add(stage);
        workspace.ColumnDefinitions.Add(new ColumnDefinition());
        workspace.ColumnDefinitions.Add(new ColumnDefinition { Width=new GridLength(0) });
        workspace.Children.Add(pages);
        Grid.SetColumn(callPane,1);
        workspace.Children.Add(callPane);
        workspace.SizeChanged += (_,e)=> { if (e.WidthChanged && callPane.Content != null) ArrangeCall(); };
        root.Children.Add(workspace);
        DrawTabs();
        return root;
    }

    internal void DrawTabs()
    {
        if (closed) return;
        void Paint(Button b, TextBlock label, TextBlock badge, bool selected, string status)
        {
            b.Background = selected ? Chrome(ThemeTone.Selected, "#AD314964") : Brushes.Transparent;
            b.BorderBrush = selected ? Chrome(ThemeTone.Edge, "#474EA1AE") : Brushes.Transparent;
            label.Foreground = selected ? Text : Muted;
            badge.Text = status;
            badge.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetItemStatus(b, selected ? "Открыто" : status);
        }
        bool chats = localVisible || RemoteSelected;
        bool inCall = DisplayState.HasCall;
        int allUnread = localUnread + State.Unread + networkUnread;
        callStrip.Visibility = localCallActive || inCall && !ActiveMediaShowing
            ? Visibility.Visible : Visibility.Collapsed;
        peerSetup.Visibility = networkVisible && !RemoteSelected && network?.ShowsConnectButton != true ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)((StackPanel)peerSetup.Content).Children[1]).Text = State.Verified ? "Открыть беседу" : "Подключить друга";
        peerSetup.ToolTip = State.Verified ? "Уже подключённый друг" : "Пригласить друга в Orbit";
        inputCode.Visibility = chats ? Visibility.Collapsed : Visibility.Visible;
        backToChats.Visibility = RemoteSelected ? Visibility.Visible : Visibility.Collapsed;
        Paint(chatsTab, chatsText, chatsBadge, chats, localCallActive || inCall ? "●" :
            allUnread > 0 ? Math.Min(99, allUnread).ToString() : "");
        Paint(groupTab, groupText, groupBadge, !chats, invitationWaiting || networkUpdates ? "●" : "");
    }

    readonly Border guide = Panel(OrbitGlass.Surface(), 20, new Thickness(16,12,16,12), OrbitGlass.Rim());
    void ToggleGuide()
    {
        entryBar.Visibility = Visibility.Collapsed;
        guide.Visibility = guide.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    void BuildGuide()
    {
        guide.Visibility = Visibility.Collapsed;
        guide.Margin = new Thickness(14,0,14,9);
        var list = new StackPanel();
        foreach (var (symbol,title,info) in new[] {
            ("\uE8BD","Чаты","Здесь собраны собеседники из локальной сети и все подключённые друзья. Через «+» можно добавить контакт или открыть сети."),
            ("\uE717","Только Orbit","В «Сетях» подключите друга по коду. После сверки в беседе доступны сообщения, файлы, звонки и показ экрана без VPN."),
            ("\uE72E","Координация","В сети приглашает администратор. После сверки друг с другом включите автопривязку на обоих ПК. При обрыве Orbit восстановит связь через ваших ботов, даже если администратор офлайн."),
            ("\uE968","Полноценный VPN","Добавляет доступ к играм и сетевым службам по IP. Выберите участников и включите VPN на обоих устройствах.") })
        {
            var label = Label(info,13,Muted);
            label.TextWrapping = TextWrapping.Wrap;
            var icon = Glyph(symbol,19,OrbitPalette.Accent);
            icon.Margin = new Thickness(0,0,13,0);
            list.Children.Add(new DockPanel { Margin = new Thickness(2,5,0,6), Children = {
                icon,new StackPanel { Children = { Label(title,14,Text,true), label } } } });
        }
        var route = Button(Label("Распознать код подключения   Ctrl+K",12,OrbitPalette.Accent,true),
            () => { guide.Visibility = Visibility.Collapsed; ToggleDraft(); }, Brushes.Transparent);
        route.HorizontalAlignment = HorizontalAlignment.Left;
        list.Children.Add(route);
        guide.Child = new ScrollViewer { MaxHeight = 235, Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    Border BuildCodeEntry()
    {
        var shell = Panel(Chrome(ThemeTone.Surface, "#EA202B41"), 16, new Thickness(12, 10, 12, 10),
            Chrome(ThemeTone.Edge, "#4854698B"));
        shell.Margin = new Thickness(14, 0, 14, 10);
        shell.Visibility = Visibility.Collapsed;
        var stack = new StackPanel();
        shell.Child = stack;
        var input = Input(out entry, "Вставьте приглашение или ответ", OrbitPalette.Accent);
        input.Height = 40;
        entry.IsUndoEnabled = false;
        entry.SpellCheck.IsEnabled = false;
        entry.AcceptsReturn = true;
        entry.TextWrapping = TextWrapping.NoWrap;
        entry.MaxLength = 30001; // reject oversized input, never silently accept a truncated code
        entry.TextChanged += (_, _) => ReadDraft();
        entry.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { ClearDraft(); e.Handled = true; }
            if (e.Key == Key.Enter && fill.IsEnabled) { SubmitDraft(); e.Handled = true; }
        };
        stack.Children.Add(input);
        var actions = new DockPanel { Margin = new Thickness(2, 8, 0, 0) };
        fill = Button(Label("Продолжить", 12, Dark, true), SubmitDraft, OrbitPalette.Accent);
        DockPanel.SetDock(fill, Dock.Right);
        actions.Children.Add(fill);
        var file = Button(Label("Из TXT", 12, Text, true), ReadDraftFile, Brushes.Transparent);
        file.Margin = new Thickness(0, 0, 6, 0);
        DockPanel.SetDock(file, Dock.Right);
        actions.Children.Add(file);
        codeHint.TextWrapping = TextWrapping.Wrap;
        actions.Children.Add(codeHint);
        stack.Children.Add(actions);
        ReadDraft();
        return shell;
    }

    // Let the user review a network invitation pasted into the chat contact
    // form. Selecting a route or sending the code still requires confirmation.
    internal void PrefillCode(string value)
    {
        if (closed || OrbitJoinCode.Parse(value) is not { } code) return;
        guide.Visibility = Visibility.Collapsed;
        entryBar.Visibility = Visibility.Visible;
        entry.Text = code.Value;
        ReadDraft();
        entry.Focus();
    }

    void ToggleDraft()
    {
        if (entryBar.Visibility == Visibility.Visible) { ClearDraft(); return; }
        entryBar.Visibility = Visibility.Visible;
        entry.Focus();
    }

    void ReadDraftFile()
    {
        var picker = new OpenFileDialog { Filter = "Код Orbit (*.txt)|*.txt", CheckFileExists = true };
        try
        {
            if (picker.ShowDialog(this) != true) return;
            using var stream = File.OpenRead(picker.FileName);
            if (stream.Length > 30000) { codeHint.Text = "Выберите TXT с одним кодом до 30 КБ."; return; }
            using var reader = new StreamReader(stream);
            entry.Text = reader.ReadToEnd();
            ReadDraft();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { codeHint.Text = "Не удалось прочитать файл."; }
    }

    void ReadDraft()
    {
        pending = null;
        var code = OrbitJoinCode.Parse(entry.Text);
        fill.IsEnabled = code != null;
        codeHint.Text = code?.Label ?? (string.IsNullOrWhiteSpace(entry.Text) ?
            "Тип подключения определится автоматически." : "Нужен один полный код Orbit.");
    }

    void CancelPending()
    {
        if (pending != null) ReadDraft();
    }

    void ClearDraft()
    {
        pending = null;
        entry.Clear();
        entryBar.Visibility = Visibility.Collapsed;
    }

    void SubmitDraft()
    {
        if (pending != null || OrbitJoinCode.Parse(entry.Text) is not { } code) return;
        prepareKind = null;
        prepareGroup = false;
        pending = code;
        requestId++;
        fill.IsEnabled = false;
        codeHint.Text = "Открываем форму…";
        SelectPage(code.Network);
        if (code.Network) NetworkLoaded(network!);
        else FillDirectDraft();
    }

    void FinishDraft(string? error)
    {
        if (error == null) ClearDraft();
        else { ReadDraft(); codeHint.Text = error; }
    }

    internal void NetworkLoaded(GroupNetworkWindow panel)
    {
        if (prepareGroup && panel == network && networkVisible && (panel.HasProfile || panel.Failed))
        {
            prepareGroup = false;
            if (panel.HasProfile) panel.PrepareInvitation();
        }
        if (closed || network != panel || pending is not { Network: true } code || !networkVisible) return;
        if (panel.Failed) { FinishDraft("Сеть недоступна. Откройте её заново."); return; }
        if (panel.HasProfile) FinishDraft(panel.FillMeshCode(code.Value, code.Answer));
    }

    void FillDirectDraft()
    {
        if (!ready || networkVisible || pending is not { Network: false } code) return;
        if (!Post(FormattableString.Invariant($"draft|{requestId}|{code.Value}")))
            FinishDraft("Канал Orbit недоступен. Повторите попытку.");
    }

    bool ReceiveDraftStatus(string? packet)
    {
        if (packet is not { Length: <= 48 } || !packet.StartsWith("draft1|", StringComparison.Ordinal)) return false;
        string[] fields = packet.Split('|');
        if (pending is { Network: false } && fields.Length == 3 && int.TryParse(fields[1], out int id) && requestId == id)
            FinishDraft(fields[2] switch
            {
                "ok" => null,
                "occupied" => "Сначала очистите уже заполненное поле.",
                "answer" => "Ответ можно ввести только после создания личного приглашения.",
                _ => "Уже есть активное подключение. Завершите его перед новым."
            });
        return true;
    }
}
