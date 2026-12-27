using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    const int ThreadLimit = 64;
    readonly Dictionary<string, string> replyDrafts = new(StringComparer.Ordinal);
    readonly HashSet<string> sendingReplies = new(StringComparer.Ordinal);
    readonly DispatcherTimer readDelay = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(220) };
    LocalMessenger? threadService;
    ChatProfile? threadSnapshot;
    string? threadId;
    int threadPage, threadVersion;
    bool readingThread, threadDirty, settingDraft, jumpToEnd, fetchingOlder;
    MobileChatMessage[] shownReplies = Array.Empty<MobileChatMessage>();

    void ConfigureThread()
    {
        ThreadInput.MaxLength = LocalMessenger.MessageLimit;
        ConfigureThreadAttachments();
        ThreadInput.GotKeyboardFocus += (_, _) => ThreadField.SetResourceReference(Border.BorderBrushProperty, "ConsoleAccent");
        ThreadInput.LostKeyboardFocus += (_, _) => ThreadField.SetResourceReference(Border.BorderBrushProperty, "ConsoleEdge");
        readDelay.Tick += (_, _) => MarkShownRead();
        ThreadScroll.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged && ThreadScroll.ActualWidth > 0)
                foreach (FrameworkElement row in ThreadItems.Children) row.MaxWidth = BubbleWidth();
        };
    }

    void EnterThread(string id)
    {
        if (!IsChatPanelActive || threadService is not { } service || threadId is not null) return;
        if (ReplyKeyboardOpen) ShowReplyKeyboard(false, focus: false);
        threadId = id;
        StartThreadMedia();
        threadPage = MobileChats.PageSize;
        jumpToEnd = true;
        ThreadItems.Children.Clear();
        ThreadEarlier.Visibility = ThreadLatest.Visibility = Visibility.Collapsed;
        ThreadEmpty.Text = "Открываем переписку…";
        ThreadEmpty.Visibility = Visibility.Visible;
        ShowThreadStatus("");
        BackFromChat.Content = "К чатам";
        ChatsHeading.FontSize = 19;
        ConsoleChatList.Visibility = EmptyConsoleChats.Visibility = FindChatFrame.Visibility = ChatsFooter.Visibility = Visibility.Collapsed;
        ThreadPanel.Visibility = CallFromThread.Visibility = ExpandThread.Visibility = Visibility.Visible;
        settingDraft = true;
        ThreadInput.Text = replyDrafts.GetValueOrDefault(id, "");
        ThreadInput.CaretIndex = ThreadInput.Text.Length;
        ThreadInput.IsUndoEnabled = false;
        ThreadInput.IsUndoEnabled = true;
        settingDraft = false;
        FitLayout();
        PaintActiveCall();
        RefreshThread(service);
        if (!ThreadInput.Focus()) BackFromChat.Focus();
    }

    void BackFromConversation()
    {
        if (ReplyKeyboardOpen) ShowReplyKeyboard(false);
        else if (threadId == null && ConsoleChatSearch.Text.Length > 0) ClearChatFilter(this, new RoutedEventArgs());
        else if (threadId is null) CloseChatPanel();
        else LeaveThread(true);
    }

    void PauseThread()
    {
        readDelay.Stop();
        threadPlayback?.Stop();
        threadSnapshot = null;
        threadDirty = false;
        ++threadVersion;
    }

    void LeaveThread(bool focus)
    {
        if (threadId is null) return;
        PauseThread();
        ReleaseThreadMedia();
        if (ReplyKeyboardOpen) ShowReplyKeyboard(false, focus: false);
        threadId = null;
        PaintThreadAttachment(null, false);
        settingDraft = true;
        ThreadInput.Clear();
        settingDraft = false;
        ThreadItems.Children.Clear();
        shownReplies = Array.Empty<MobileChatMessage>();
        fetchingOlder = jumpToEnd = false;
        ThreadPanel.Visibility = CallFromThread.Visibility = ExpandThread.Visibility = Visibility.Collapsed;
        ConsoleChatList.Visibility = FindChatFrame.Visibility = ChatsFooter.Visibility = Visibility.Visible;
        ChatsHeading.Text = "Чаты и звонки";
        ChatsHeading.FontSize = 23;
        BackFromChat.Content = "Назад";
        PaintChatRows();
        PaintActiveCall();
        if (focus)
        {
            FitLayout();
            FocusChatList();
        }
    }

    void ExpandConversation(object sender, RoutedEventArgs e)
    {
        if (threadId is not { } id) return;
        MinimizeConsole();
        chat(id);
    }

    void UpdateThreadActions()
    {
        if (threadId is not { } id || threadService is not { } service) return;
        var person = conversations.FirstOrDefault(row => row.Id == id);
        if (person is null) return;
        ChatsHeading.Text = person.Name;
        ChatsHeading.ToolTip = person.Detail;
        CallFromThread.IsEnabled = person.CanCall && consoleCall is null && !beginningCall;
        CallFromThread.Visibility = consoleCall is null ? Visibility.Visible : Visibility.Collapsed;
        var profile = service.Profile;
        bool canSend = person.Group
            ? profile.Groups.Any(room => room.Conversation == id && room.State == ChatGroupState.Joined &&
                room.Members.Any(member => member != service.Id && !service.IsBlocked(member)))
            : !service.IsBlocked(id);
        bool hasText = !string.IsNullOrWhiteSpace(ThreadInput.Text);
        ThreadInput.IsReadOnly = !canSend;
        ReplyType.IsEnabled = canSend;
        if (!canSend && ReplyKeyboardOpen) ShowReplyKeyboard(false, focus: false);
        var attachment = threadAttachments.GetValueOrDefault(id);
        bool caption = attachment?.Ready == true;
        ThreadHint.Text = !canSend ? "Отправка недоступна" :
            caption ? (attachment?.Draft?.SendAsPhoto == true ? "Подпись к фото" : "Подпись к файлу") :
            service.Listening ? "Сообщение" : "Сообщение в очередь";
        ThreadHint.Visibility = ThreadInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ThreadReplies.Visibility = !ReplyKeyboardOpen && !hasText && canSend && attachment is null
            ? Visibility.Visible : Visibility.Collapsed;
        bool free = canSend && !sendingReplies.Contains(id);
        ThreadAttach.IsEnabled = free && attachment is null;
        SendThreadReply.IsEnabled = free && attachment is not { Draft: null } && (caption || hasText);
        PaintThreadAttachment(attachment, canSend);
    }

    void ReplyChanged(object sender, TextChangedEventArgs e)
    {
        if (settingDraft || threadId is not { } id) return;
        if (ThreadInput.Text.Length == 0) replyDrafts.Remove(id);
        else replyDrafts[id] = ThreadInput.Text;
        UpdateThreadActions();
    }

    void InsertQuickReply(object sender, RoutedEventArgs e)
    {
        if (threadId is null || ThreadInput.IsReadOnly || sender is not Button { Content: string text }) return;
        ThreadInput.Text = text;
        ThreadInput.CaretIndex = text.Length;
        SendThreadReply.Focus();
    }

    void ReplyKeyDown(object sender, KeyEventArgs e)
    {
        // WPF can disable the text paste command for an image-only clipboard.
        if ((e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control ||
             e.Key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift) && PasteThreadAttachment())
        {
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        if (!e.IsRepeat) SubmitThreadReply(sender, e);
    }

    async void SubmitThreadReply(object sender, RoutedEventArgs e)
    {
        if (!IsChatPanelActive || threadId is not { } id || threadService is not { } service ||
            !SendThreadReply.IsEnabled) return;
        if (threadAttachments.GetValueOrDefault(id) is { Ready: true } item)
        {
            await SendThreadAttachment(service, id, item);
            return;
        }
        if (!sendingReplies.Add(id)) return;
        string draft = ThreadInput.Text;
        ShowThreadStatus("");
        UpdateThreadActions();
        ThreadInput.Focus();
        try
        {
            // Queue exactly once even if the user switches back to the game during the disk write.
            await Task.Run(() => service.QueueMessage(id, draft));
            if (closed) return;
            if (replyDrafts.GetValueOrDefault(id) == draft)
            {
                replyDrafts.Remove(id);
                if (threadId == id) ThreadInput.Clear();
            }
            if (threadId != id) return;
            if (!service.Listening) ShowThreadStatus("Отправим, когда включится сеть.");
            JumpToLatest(this, e);
            RefreshThread(service);
        }
        catch (Exception ex) when (OrbitSession.ChatError(ex))
        {
            if (!closed && threadId == id) ShowThreadStatus(ex.Message);
        }
        finally
        {
            sendingReplies.Remove(id);
            if (!closed && threadId == id) UpdateThreadActions();
        }
    }

    void ShowThreadStatus(string text)
    {
        ThreadStatus.Text = text;
        ThreadStatus.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // The existing presence subscription wakes the visible conversation. No polling in a game.
    internal async void RefreshThread(LocalMessenger service)
    {
        if (!IsChatPanelActive) return;
        threadService = service;
        if (threadId is not { } current) return;
        if (!conversations.Any(row => row.Id == current))
        {
            LeaveThread(true);
            ReportConsoleChat("Этот чат больше недоступен.");
            return;
        }
        UpdateThreadActions();
        if (readingThread) { threadDirty = true; return; }
        readingThread = true;
        try
        {
            do
            {
                threadDirty = false;
                var profile = service.Profile;
                if (threadSnapshot is { } last && last.Messages == profile.Messages &&
                    last.Attachments == profile.Attachments && last.Contacts == profile.Contacts &&
                    last.Groups == profile.Groups) break;
                if (threadId is not { } id) break;
                int version = threadVersion, limit = threadPage;
                var history = await Task.Run(() => MobileChats.ReadHistory(profile, id, null, limit));
                if (!IsChatPanelActive || version != threadVersion || threadId != id) continue;
                if (history is not { } page)
                {
                    LeaveThread(true);
                    ReportConsoleChat("Этот чат больше недоступен.");
                    break;
                }
                threadSnapshot = profile;
                PaintThread(page.Messages, page.More);
            }
            while (threadDirty && IsChatPanelActive);
        }
        finally { readingThread = false; }
    }

    void ReadEarlier(object sender, RoutedEventArgs e)
    {
        if (threadService is not { } service || threadId is null) return;
        if (threadPage >= ThreadLimit) { ExpandConversation(sender, e); return; }
        threadPage += MobileChats.PageSize;
        fetchingOlder = true;
        threadSnapshot = null;
        ++threadVersion;
        RefreshThread(service);
    }

    void PaintThread(MobileChatMessage[] rows, bool more)
    {
        bool follow = jumpToEnd || !fetchingOlder && ThreadScroll.ScrollableHeight - ThreadScroll.VerticalOffset < 14;
        jumpToEnd = false;
        double offset = ThreadScroll.VerticalOffset;
        double oldExtent = ThreadScroll.ExtentHeight;
        var anchor = follow ? null : ThreadItems.Children.Cast<Border>().FirstOrDefault(b =>
            b.TranslatePoint(new Point(), ThreadScroll).Y + b.ActualHeight > 0 &&
            rows.Any(row => row.Key == ((MobileChatMessage)b.Tag).Key));
        var oldTop = anchor?.TranslatePoint(new Point(), ThreadScroll).Y ?? 0;
        bool prepend = fetchingOlder;
        fetchingOlder = false;
        ThreadEarlier.Visibility = more ? Visibility.Visible : Visibility.Collapsed;
        ThreadEarlier.Content = threadPage >= ThreadLimit ? "Вся история в отдельном окне" : "Предыдущие сообщения";
        ThreadEmpty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ThreadEmpty.Text = "Здесь пока нет сообщений";
        var keep = new Dictionary<string, Border>();
        foreach (Border existing in ThreadItems.Children) keep.TryAdd(((MobileChatMessage)existing.Tag).Key, existing);
        for (int i = 0; i < rows.Length; i++)
        {
            var next = rows[i];
            if (keep.Remove(next.Key, out var item) && item.Tag is MobileChatMessage old &&
                (old with { Unread = next.Unread }) == next)
            {
                item.Tag = next;
                if (i < ThreadItems.Children.Count && ThreadItems.Children[i] == item) continue;
                ThreadItems.Children.Remove(item);
            }
            else item = MessageBubble(next);
            ThreadItems.Children.Insert(i, item);
        }
        if (ThreadItems.Children.Count > rows.Length)
            ThreadItems.Children.RemoveRange(rows.Length, ThreadItems.Children.Count - rows.Length);
        bool incoming = rows.Any(row => row.Unread && !shownReplies.Any(old => old.Key == row.Key));
        RefreshThreadMedia(rows);
        shownReplies = rows;
        ThreadScroll.UpdateLayout();
        if (follow) ThreadScroll.ScrollToEnd();
        else
        {
            // Preserve the reader's position when rows are prepended or the oldest item rolls off.
            double shift = prepend ? ThreadScroll.ExtentHeight - oldExtent : 0;
            if (anchor?.Parent == ThreadItems)
                shift = anchor.TranslatePoint(new Point(), ThreadScroll).Y - oldTop;
            ThreadScroll.ScrollToVerticalOffset(Math.Max(0, offset + shift));
            if (incoming) ThreadLatest.Content = "Новые сообщения  ↓";
        }
        QueueThreadRead();
    }

    void ThreadScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (threadId is null || e.OriginalSource != ThreadScroll) return;
        threadPhotos?.Refresh();
        bool near = ThreadScroll.ScrollableHeight - ThreadScroll.VerticalOffset < 14;
        ThreadLatest.Visibility = near ? Visibility.Collapsed : Visibility.Visible;
        if (near) ThreadLatest.Content = "К последним  ↓";
        QueueThreadRead();
    }

    void JumpToLatest(object sender, RoutedEventArgs e)
    {
        ThreadScroll.ScrollToEnd();
        ThreadLatest.Content = "К последним  ↓";
    }

    void QueueThreadRead()
    {
        if (!IsChatPanelActive || threadId is null || !shownReplies.Any(row => row.Unread)) return;
        readDelay.Stop();
        readDelay.Start();
    }

    async void MarkShownRead()
    {
        readDelay.Stop();
        if (!IsChatPanelActive || threadId is not { } id || threadService is not { } service ||
            !ThreadScroll.IsVisible || ThreadScroll.ViewportHeight < 1) return;
        var seen = new List<string>();
        foreach (Border bubble in ThreadItems.Children)
        {
            if (bubble.Tag is not MobileChatMessage { Unread: true } row || bubble.ActualHeight <= 0) continue;
            double top = bubble.TranslatePoint(new Point(), ThreadScroll).Y;
            double bottom = top + bubble.ActualHeight;
            if (bottom > 0 && bottom <= ThreadScroll.ViewportHeight + 1 &&
                (top >= -1 || bubble.ActualHeight > ThreadScroll.ViewportHeight)) seen.Add(row.Key);
        }
        if (seen.Count == 0) return;
        try { await Task.Run(() => MobileChats.MarkRead(service, id, seen.ToArray())); }
        catch (Exception ex) when (OrbitSession.ChatError(ex))
        {
            if (IsChatPanelActive && threadId == id) ShowThreadStatus(ex.Message);
        }
    }

    double BubbleWidth() => Math.Max(142, Math.Min(630, ThreadScroll.ActualWidth * .85));

    Border MessageBubble(MobileChatMessage row)
    {
        bool mine = row.Outgoing;
        var bubble = new Border
        {
            Tag = row, Padding = new Thickness(12, 8, 12, 7), Margin = new Thickness(0, 3, 0, 4),
            MaxWidth = BubbleWidth(), HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            CornerRadius = mine ? new(15, 15, 5, 15) : new(15, 15, 15, 5)
        };
        bubble.SetResourceReference(Border.BackgroundProperty, mine ? "ConsoleHover" : "ConsoleControl");
        var stack = new StackPanel();
        bubble.Child = stack;
        TextBlock Line(string value, double size, string color)
        {
            var line = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap };
            line.SetResourceReference(TextBlock.ForegroundProperty, color);
            stack.Children.Add(line);
            return line;
        }
        if (row.Author is { Length: > 0 } who)
        {
            var author = Line(who, 12, "ConsoleAccent");
            author.FontWeight = FontWeights.SemiBold;
            author.Margin = new Thickness(0, 0, 0, 2);
        }
        var media = row.Photo ?? row.Voice ?? row.Audio ?? row.File;
        if (media is not null) AddThreadMedia(stack, row, media);
        if (row.Text.Length > 0)
        {
            Line(row.Text, 15, "ConsoleText");
            bubble.ContextMenu = LocalChatAppearance.MessageMenu(row.Text, ShowThreadStatus);
        }
        var stamp = DateTimeOffset.FromUnixTimeMilliseconds(row.Time).LocalDateTime;
        string time = stamp.ToString(stamp.Date == DateTime.Today ? "HH:mm" : "dd.MM  HH:mm", CultureInfo.InvariantCulture);
        string state = row.Delivery switch
        {
            "delivered" => "  ✓", "queued" => "  ·  в очереди", "cancelled" => "  ·  отменено",
            "partial" => "  ·  не всем", _ => media?.State switch
            {
                "offered" => "  ·  ждёт согласия", "accepted" => "  ·  передача",
                "declined" => "  ·  отклонено", "cancelled" => "  ·  отменено",
                "failed" => "  ·  ошибка передачи", _ => ""
            }
        };
        var detail = Line(time + state, 11, "ConsoleMuted");
        detail.Margin = new Thickness(0, 3, 0, 0);
        detail.HorizontalAlignment = HorizontalAlignment.Right;
        detail.ToolTip = row.Delivery == "delivered" ? "Доставлено" : null;
        return bubble;
    }
}
