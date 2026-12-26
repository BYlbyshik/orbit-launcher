using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    static string LocalChatFolder => Path.Combine(Catalog.Data, "LocalChat");
    const string LocalChatPage = "orbit:local-chat";
    Window? chatWindow;
    Task<LocalMessenger>? chatLoading;
    LocalMessenger? localChat;
    bool chatOpening;
    string? openingConversation;
    Action<string?>? selectChat;
    bool chatHotkey;

    async Task<LocalMessenger> GetLocalChat()
    {
        if (localChat is { } ready) return ready;
        try
        {
            int port = mobilePreviewActive || gamePreviewActive || desktopPreview ? 0 : LocalMessenger.Port;
            var service = await (chatLoading ??= Task.Run(() => LocalMessenger.Open(LocalChatFolder, port)));
            if (exiting)
            {
                service.Dispose();
                throw new OperationCanceledException();
            }
            if (localChat is null)
            {
                localChat = service;
                service.CallSignalReceived += OnCallSignal;
                service.Changed += QueueChatPresenceRender;
                service.Changed += QueueUnreadDockRefresh;
                QueueUnreadDockRefresh();
                QueueChatPresenceProbe();
            }
            return service;
        }
        catch
        {
            chatLoading = null;
            throw;
        }
    }

    async void ResumeLocalChat()
    {
        if (!File.Exists(Path.Combine(LocalChatFolder, "profile.json"))) return;
        try
        {
            var service = await GetLocalChat();
            await Task.Run(service.Resume);
            QueueChatPresenceProbe();
        }
        catch (Exception ex) when (ChatError(ex)) { if (!exiting) Report(ex.Message); }
    }

    void ChatFromMenu() => OpenLocalChat();

    internal void StartNetworkPreview()
    {
        ResumeLocalChat();
        OpenLocalChat();
    }

    async void OpenLocalChat(string? peer = null)
    {
        if (preview || exiting) return;
        if (chatOpening)
        {
            openingConversation = peer;
            return;
        }
        HideLauncherImmediately();
        if (chatWindow is { } existing)
        {
            selectChat?.Invoke(peer);
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        openingConversation = peer;
        chatOpening = true;
        try
        {
            var messenger = await GetLocalChat();
            var workArea = SystemParameters.WorkArea;
            var window = new Window
            {
                Title = TransportWindow.Available ? "Локальные чаты · Orbit" : desktopPreview ? "Чаты Orbit 3.0" : mobilePreviewActive ? "Чаты Orbit · профиль Mobile" :
                    networkPreview ? "Чаты Orbit · тест 2.1" : "Чаты Orbit",
                Width = Math.Clamp(settings.ChatWindowWidth, 380, Math.Max(380, workArea.Width)),
                Height = Math.Clamp(settings.ChatWindowHeight, 390, Math.Max(390, workArea.Height)),
                MinWidth = 380, MinHeight = 390,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, FontFamily = launcher.FontFamily,
                Background = Chrome(ThemeTone.Window, "#182137"), Foreground = Text
            };
            window.SourceInitialized += (_, _) => Native.SetDarkTitle(window, !OrbitPalette.IsLight);
            chatWindow = window;
            window.Content = LocalChatContent(messenger, window, openingConversation);
            window.Closing += (_, _) =>
            {
                var bounds = window.RestoreBounds;
                if (bounds.IsEmpty || (bounds.Width == settings.ChatWindowWidth && bounds.Height == settings.ChatWindowHeight)) return;
                settings.ChatWindowWidth = bounds.Width;
                settings.ChatWindowHeight = bounds.Height;
                Save();
            };
            window.Closed += (_, _) =>
            {
                chatWindow = null;
                selectChat = null;
                if (networkPreview) RequestExit();
            };
            window.Show();
        }
        catch (Exception ex) when (ChatError(ex))
        {
            if (!exiting)
            {
                string message = "Не удалось открыть чаты. " + ex.Message;
                if (networkPreview)
                {
                    MessageBox.Show(message, "Чаты Orbit · тест 2.1", MessageBoxButton.OK, MessageBoxImage.Error);
                    RequestExit();
                }
                else if (mobilePreviewActive)
                {
                    mobileStatus = message;
                    MobileOptionsChanged?.Invoke();
                }
                else if (gamePreviewActive) gameConsole?.ShowFailure(message);
                else
                {
                    Open();
                    Report(message);
                }
            }
        }
        finally
        {
            chatOpening = false;
            openingConversation = null;
        }
    }

    void PreviewLocalChat(string output)
    {
        string folder = Path.Combine(Path.GetTempPath(), "Orbit-chat-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "profile.json");
        try
        {
            var friend = new ChatContact(new string('A', 64), "Мира", Array.Empty<ChatRoute>());
            var other = new ChatContact(new string('B', 64), "Ник", Array.Empty<ChatRoute>());
            var now = new DateTimeOffset(2026, 12, 24, 19, 20, 0, TimeSpan.Zero);
            var profile = new ChatProfile("Лёша", false, new[] { friend, other }, new[]
            {
                new ChatMessage(Guid.NewGuid(), friend.Id, "Заглянешь сегодня в наш мир?", now, false, true),
                new ChatMessage(Guid.NewGuid(), friend.Id, "Да, освобожусь через десять минут.", now.AddMinutes(2), true, true),
                new ChatMessage(Guid.NewGuid(), friend.Id, "Тогда встречаемся у маяка.", now.AddMinutes(3), false, true),
                new ChatMessage(Guid.NewGuid(), other.Id, "Отправлю эскиз чуть позже.", now.AddMinutes(4), false, true) { Unread = true }
            })
            {
                Attachments = new[] { new ChatAttachment(Guid.NewGuid(), friend.Id, "Эскиз маяка.png", 847208,
                    new string('A', 64), now.AddMinutes(5), false) }
            };
            ChatIdentity.ReplaceFile(file, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(profile));
            using var service = new LocalMessenger(folder, ChatIdentity.Create());
            var window = new Window();
            var plate = Panel(Chrome(ThemeTone.Window, "#182137"), 14);
            plate.Child = LocalChatContent(service, window, friend.Id);
            var size = new Size(800, 490);
            plate.Measure(size);
            plate.Arrange(new Rect(size));
            plate.UpdateLayout();
            SavePreview(plate, output, (int)size.Width, (int)size.Height);
            window.Close();
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(folder);
        }
    }

    FrameworkElement LocalChatContent(LocalMessenger service, Window window, string? initialPeer)
    {
        var status = Label("", 11, Muted);
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        string? active = initialPeer ?? service.Profile.Messages.LastOrDefault(message => message.Unread)?.Conversation
            ?? service.Profile.Contacts.FirstOrDefault()?.Id
            ?? service.Profile.Groups.FirstOrDefault(group => group.State != ChatGroupState.Left)?.Conversation;
        var lastContacts = service.Profile.Contacts;
        bool changingNetwork = false;
        string? composerConversation = null, preparingFor = null;
        var textDrafts = new Dictionary<string, string>(StringComparer.Ordinal);
        var fileDrafts = new Dictionary<string, ChatAttachmentDraft>(StringComparer.Ordinal);
        var sendingTexts = new HashSet<string>(StringComparer.Ordinal);
        // File hashing can take seconds. Keep that submission separate from the next message.
        var outgoing = new Dictionary<string, (ChatAttachmentDraft Draft, string Caption, string? Error)>(StringComparer.Ordinal);
        var playback = new ChatVoicePlayback();
        var recordingClock = new Stopwatch();
        var recordingTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        VoiceRecorder? recorder = null;
        string? recordingFor = null;
        bool recordingBusy = false;
        int refreshQueued = 0, progressQueued = 0;
        var grid = new Grid { Margin = new Thickness(14) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(202) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var sidebar = Panel(Chrome(ThemeTone.Inset, "#7D1B2740"), 16,
            new Thickness(11), Chrome(ThemeTone.Edge, "#334F6483"));
        sidebar.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(sidebar);
        var nav = new DockPanel();
        sidebar.Child = nav;

        var heading = new StackPanel { Margin = new Thickness(3, 0, 3, 9) };
        var headingRow = new DockPanel();
        var newChatMenu = new ContextMenu();
        var newChat = Button(Glyph("\uE710", 15, Accent), () => newChatMenu.IsOpen = true,
            Chrome(ThemeTone.Control, "#50476285"));
        newChat.ToolTip = "Добавить контакт или группу";
        System.Windows.Automation.AutomationProperties.SetName(newChat, "Добавить контакт или группу");
        newChatMenu.PlacementTarget = newChat;
        var add = new MenuItem { Header = "Добавить контакт…" };
        var groupButton = new MenuItem { Header = "Создать группу…" };
        newChatMenu.Items.Add(add);
        newChatMenu.Items.Add(groupButton);
        DockPanel.SetDock(newChat, Dock.Right);
        headingRow.Children.Add(newChat);
        headingRow.Children.Add(Label("Чаты", 22, Text, true));
        heading.Children.Add(headingRow);
        var station = Label("", 11, Muted);
        station.TextTrimming = TextTrimming.CharacterEllipsis;
        station.Margin = new Thickness(0, 4, 0, 0);
        heading.Children.Add(station);
        if (TransportWindow.Available && !preview)
        {
            var direct = Button(Label("Прямая связь", 12, Accent, true), OpenMessenger, Chrome(ThemeTone.Selected, "#634B6084"));
            direct.ToolTip = "Открыть прямую связь Orbit";
            direct.Margin = new Thickness(0, 9, 0, 0);
            heading.Children.Add(direct);
        }
        DockPanel.SetDock(heading, Dock.Top);
        nav.Children.Add(heading);

        var actions = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        nav.Children.Add(actions);
        var controls = new DockPanel();
        actions.Children.Add(controls);
        var shortcuts = new ContextMenu();
        var optionsButton = Button(Glyph("\uE712", 14, Accent), () => shortcuts.IsOpen = true,
            Chrome(ThemeTone.Control, "#50476285"));
        optionsButton.ToolTip = "Параметры чатов";
        System.Windows.Automation.AutomationProperties.SetName(optionsButton, "Параметры чатов");
        optionsButton.Margin = new Thickness(5, 0, 0, 0);
        shortcuts.PlacementTarget = optionsButton;
        DockPanel.SetDock(optionsButton, Dock.Right);
        controls.Children.Add(optionsButton);
        var toggle = Button(null, null, Chrome(ThemeTone.Control, "#50476285"));
        toggle.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        controls.Children.Add(toggle);
        var copy = new MenuItem { Header = "Копировать мой код" };
        copy.Click += async (_, _) =>
        {
            try
            {
                string code = await service.ContactCodeWithVpn(token);
                if (!token.IsCancellationRequested) { Clipboard.SetText(code); status.Text = "Код скопирован."; }
            }
            catch (Exception ex) when (ChatError(ex) || ex is System.Runtime.InteropServices.ExternalException)
            { status.Text = ex.Message; }
        };
        shortcuts.Items.Add(copy);
        var findNearby = new MenuItem { Header = "Контакты рядом" };
        findNearby.Click += (_, _) => OpenNearby(service, window);
        shortcuts.Items.Add(findNearby);
        AddMenu(shortcuts, "Настройки голоса", OpenVoiceSettings);
        var name = new MenuItem { Header = "Имя профиля…" };
        name.Click += async (_, _) =>
        {
            if (EditText("Имя профиля чата", "Имя", service.Profile.Name, 48) is not { } value) return;
            try { await Task.Run(() => service.Rename(value)); }
            catch (Exception ex) when (ChatError(ex)) { status.Text = ex.Message; }
        };
        shortcuts.Items.Add(name);
        var blockedMenu = new MenuItem { Header = "Заблокированные контакты" };
        blockedMenu.SubmenuOpened += (_, _) =>
        {
            blockedMenu.Items.Clear();
            foreach (var blocked in service.Profile.BlockedContacts.OrderBy(contact => contact.Name))
            {
                var item = new MenuItem { Header = "Разблокировать " + blocked.Name };
                item.Click += async (_, _) => await ChangeBlock(blocked.Id, blocked.Name, false);
                blockedMenu.Items.Add(item);
            }
        };
        shortcuts.Items.Add(blockedMenu);
        if (networkPreview)
        {
            var samples = new MenuItem { Header = "Проверка демонстрации" };
            foreach (char label in new[] { 'A', 'B' })
            {
                var sample = new MenuItem { Header = "Тестовый экран " + label };
                sample.Click += (_, _) => OpenCaptureSample(label);
                samples.Items.Add(sample);
            }
            shortcuts.Items.Add(samples);
        }
        shortcuts.Items.Add(new Separator());
        var forceSinglePane = new MenuItem { Header = "Всегда показывать одну панель", IsCheckable = true, IsChecked = settings.ChatSinglePane };
        shortcuts.Items.Add(forceSinglePane);


        var conversation = Panel(Chrome(ThemeTone.Surface, "#A72C3B55"), 16,
            new Thickness(14, 11, 14, 10), Chrome(ThemeTone.Edge, "#334F6483"));
        Grid.SetColumn(conversation, 1);
        grid.Children.Add(conversation);
        var body = new DockPanel();
        conversation.Child = body;
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(top, Dock.Top);
        body.Children.Add(top);
        bool compact = forceSinglePane.IsChecked;
        bool showConversation = initialPeer is not null;
        var back = Button(Glyph("\uE72B", 15, Accent), null, Chrome(ThemeTone.Control, "#50476285"));
        back.ToolTip = "К списку чатов";
        System.Windows.Automation.AutomationProperties.SetName(back, "К списку чатов");
        back.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(back, Dock.Left);
        top.Children.Add(back);
        var title = Label("Локальная переписка", 18, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;


        var footer = new StackPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(2, 0, 0, 5);
        footer.Children.Add(status);
        var groupActions = new ContextMenu();
        var groupOptions = Button(Glyph("\uE712", 13, Accent), () => groupActions.IsOpen = true);
        groupActions.PlacementTarget = groupOptions;
        groupOptions.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(groupOptions, Dock.Right);
        top.Children.Add(groupOptions);
        var call = Button(Glyph("\uE717", 14, Accent), () => CallContact(active),
            Chrome(ThemeTone.Control, "#50476285"));
        call.Margin = new Thickness(0, 0, 4, 0);

        DockPanel.SetDock(call, Dock.Right);
        top.Children.Add(call);
        var chatIdentity = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        chatIdentity.Children.Add(title);
        var chatDetail = Label("", 11.5, Muted);
        chatDetail.TextTrimming = TextTrimming.CharacterEllipsis;
        chatDetail.Margin = new Thickness(0, 1, 0, 0);
        chatIdentity.Children.Add(chatDetail);
        top.Children.Add(chatIdentity);
        var invitation = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        footer.Children.Add(invitation);
        var blockedNotice = Label("Контакт заблокирован", 12, Muted);
        blockedNotice.Margin = new Thickness(2, 0, 0, 6);
        footer.Children.Add(blockedNotice);
        var draftCard = Panel(Chrome(ThemeTone.Inset, "#7D1B2740"), 10,
            new Thickness(8, 5, 6, 5), Chrome(ThemeTone.Edge, "#334F6483"));
        draftCard.Visibility = Visibility.Collapsed;
        footer.Children.Add(draftCard);
        var draftRow = new DockPanel();
        draftCard.Child = draftRow;
        var draftRemove = Button(Glyph("\uE711", 12, Muted), null, Chrome(ThemeTone.Control, "#50476285"));
        draftRemove.VerticalAlignment = VerticalAlignment.Center;
        draftRemove.ToolTip = "Убрать вложение";
        System.Windows.Automation.AutomationProperties.SetName(draftRemove, "Убрать вложение");
        DockPanel.SetDock(draftRemove, Dock.Right);
        draftRow.Children.Add(draftRemove);
        var draftMode = Button(Label("Фото", 11, Accent, true), null,
            Chrome(ThemeTone.Control, "#50476285"), new Thickness(10, 6, 10, 6));
        draftMode.Name = "ChatAttachmentMode";
        draftMode.Margin = new Thickness(0, 0, 6, 0);
        draftMode.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(draftMode, Dock.Right);
        draftRow.Children.Add(draftMode);
        var draftRetry = Button(Glyph("\uE72C", 14, Accent), null, Chrome(ThemeTone.Control, "#50476285"));
        draftRetry.Margin = new Thickness(0, 0, 6, 0);
        draftRetry.VerticalAlignment = VerticalAlignment.Center;
        Describe(draftRetry, "Повторить отправку вложения");
        DockPanel.SetDock(draftRetry, Dock.Right);
        draftRow.Children.Add(draftRetry);
        draftCard.Name = "ChatAttachmentTray";
        draftRemove.Name = "ChatRemoveAttachment";
        draftRetry.Name = "ChatRetryAttachment";
        var draftImage = new Image { Width = 48, Height = 38, Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 8, 0) };
        DockPanel.SetDock(draftImage, Dock.Left);
        draftRow.Children.Add(draftImage);
        var draftPlayIcon = Glyph("\uE768", 14, Accent);
        var draftPlay = Button(draftPlayIcon, null, Chrome(ThemeTone.Control, "#50476285"));
        draftPlay.Width = draftPlay.Height = 36;
        draftPlay.Margin = new Thickness(0, 0, 6, 0);
        draftPlay.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(draftPlay, Dock.Left);
        draftRow.Children.Add(draftPlay);
        var draftInfo = new StackPanel { Margin = new Thickness(3, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center };
        var draftName = Label("", 12, Text, true);
        draftName.TextTrimming = TextTrimming.CharacterEllipsis;
        var draftSize = Label("", 11, Muted);
        draftInfo.Children.Add(draftName);
        draftSize.TextTrimming = TextTrimming.CharacterEllipsis;
        draftInfo.Children.Add(draftSize);
        draftRow.Children.Add(draftInfo);
        var composer = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        footer.Children.Add(composer);
        var send = Button(Glyph("\uE724", 15, Dark), null, Accent, new Thickness(11, 7, 11, 7));
        send.ToolTip = "Отправить";
        System.Windows.Automation.AutomationProperties.SetName(send, "Отправить сообщение");
        send.Margin = new Thickness(7, 0, 0, 0);
        DockPanel.SetDock(send, Dock.Right);
        composer.Children.Add(send);
        var attach = Button(Glyph("\uE723", 15, Accent), null, Chrome(ThemeTone.Control, "#50476285"));
        attach.ToolTip = "Прикрепить файл";
        System.Windows.Automation.AutomationProperties.SetName(attach, "Прикрепить файл");
        attach.Margin = new Thickness(7, 0, 0, 0);
        DockPanel.SetDock(attach, Dock.Right);
        composer.Children.Add(attach);
        var microphone = Glyph("\uE720", 15, Accent);
        var record = Button(microphone, null, Chrome(ThemeTone.Control, "#50476285"));
        record.Margin = new Thickness(7, 0, 0, 0);
        DockPanel.SetDock(record, Dock.Right);
        composer.Children.Add(record);
        var inputSurface = Input(out var input, "Сообщение", Accent, "");
        input.Name = "ChatMessageInput";
        send.Name = "ChatSend";
        input.MaxLength = LocalMessenger.MessageLimit;
        composer.Children.Add(inputSurface);

        var messages = new StackPanel { Margin = new Thickness(0, 3, 8, 8) };
        var transcript = ChatScroll(messages);
        var photoPreviews = new ChatPhotoPreviews(transcript, token);
        body.Children.Add(transcript);
        ChatMessage[]? drawn = null;
        ChatAttachment[] drawnFiles = Array.Empty<ChatAttachment>();
        var transferMeters = new System.Collections.Generic.Dictionary<Guid, (ChatAttachment File, ProgressBar Bar, TextBlock Caption)>();
        ChatMessage[] drawnUnread = Array.Empty<ChatMessage>();
        bool readQueued = false, markingRead = false;
        string? drawnPeer = null;
        ChatDirectory.Hit? highlighted = null;
        int historyLimit = 100;
        ChatDirectory? directory = null;
        directory = new ChatDirectory(nav, Accent, SelectResult, token);

        void LayoutChat()
        {
            bool listOnly = compact && (!showConversation || active is null);
            sidebar.Visibility = compact && !listOnly ? Visibility.Collapsed : Visibility.Visible;
            conversation.Visibility = listOnly ? Visibility.Collapsed : Visibility.Visible;
            sidebar.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 10, 0);
            back.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            grid.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) :
                new GridLength(Math.Clamp(grid.ActualWidth * .30, 226, 326));
            grid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(conversation, compact ? 0 : 1);
            var statusHost = listOnly ? actions : footer;
            if (status.Parent is Panel current && current != statusHost)
            {
                current.Children.Remove(status);
                statusHost.Children.Insert(0, status);
            }
            if (!listOnly) QueueMarkRead();
        }

        void ShowChats()
        {
            playback.Stop();
            _ = FinishRecording(keep: true);
            showConversation = false;
            LayoutChat();
            directory!.FocusList();
        }

        void UpdateLayoutMode()
        {
            bool next = forceSinglePane.IsChecked || grid.ActualWidth is > 0 and < 620;
            if (next && !compact && conversation.IsKeyboardFocusWithin) showConversation = true;
            compact = next;
            LayoutChat();
        }

        back.Click += (_, _) => ShowChats();
        grid.SizeChanged += (_, e) => { if (e.WidthChanged) UpdateLayoutMode(); };
        forceSinglePane.Click += (_, _) =>
        {
            settings.ChatSinglePane = forceSinglePane.IsChecked;
            Save();
            UpdateLayoutMode();
        };
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                if (compact && conversation.IsVisible) ShowChats();
                directory.FocusSearch();
                return;
            }
            if (e.Key != Key.Escape || !compact || !conversation.IsVisible) return;
            e.Handled = true;
            ShowChats();
        };

        bool CanCompose(string? id) => id is not null && (service.Profile.Groups.Any(group =>
            group.Conversation == id && group.State == ChatGroupState.Joined) ||
            !service.IsBlocked(id) && service.Profile.Contacts.Any(contact => contact.Id == id));

        bool CanAttach(string? id) => id is not null && preparingFor is null && recordingFor != id &&
            !outgoing.ContainsKey(id) && !fileDrafts.ContainsKey(id) && CanCompose(id);

        void RefreshComposer()
        {
            if (composerConversation != active)
            {
                composerConversation = active;
                playback.Stop();
                input.Text = active is { } id ? textDrafts.GetValueOrDefault(id, "") : "";
            }

            var submitted = outgoing.GetValueOrDefault(active ?? "");
            var draft = submitted.Draft ?? fileDrafts.GetValueOrDefault(active ?? "");
            bool failed = submitted.Error is not null;
            bool sending = submitted.Draft != null && !failed;
            bool recording = active is not null && recordingFor == active;
            draftCard.Visibility = draft is not null || recording ? Visibility.Visible : Visibility.Collapsed;
            draftImage.Source = draft?.Preview;
            draftImage.Visibility = draft?.Preview is null ? Visibility.Collapsed : Visibility.Visible;
            draftPlay.Visibility = draft?.Voice is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateDraftPlayback();
            draftName.Text = recording ? "Голосовое сообщение" : draft?.Name ?? "";
            draftName.ToolTip = draftName.Text;
            draftSize.Text = recording ? RecordingStatus() : failed ? submitted.Error :
                sending ? "Готовим к отправке…" : draft?.Voice is { } voice
                    ? VoiceClip.Duration(voice.Wav.Length) + " · Черновик"
                    : draft is null ? "" : draft.SendAsPhoto ? "В чате · до 1600 пикс." :
                        FileSize(draft.Length) + " · Файл";
            draftSize.Foreground = failed ? Chrome(ThemeTone.Danger, "#FFC1C7") : Muted;
            draftSize.ToolTip = submitted.Caption is { Length: > 0 } caption
                ? draftSize.Text + "\n" + caption : draftSize.Text;
            draftMode.Visibility = !sending && draft?.CanSendAsPhoto == true ? Visibility.Visible : Visibility.Collapsed;
            if (draftMode.Visibility == Visibility.Visible)
            {
                bool photo = draft!.SendAsPhoto;
                ((TextBlock)draftMode.Content).Text = photo ? "Фото" : "Файл";
                Describe(draftMode, photo ? "Отправить файлом в исходном качестве" : "Показать как фото в чате");
            }
            draftRetry.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
            draftRetry.IsEnabled = CanCompose(active);
            draftRemove.Visibility = sending ? Visibility.Collapsed : Visibility.Visible;
            Describe(draftRemove, recording ? "Отменить запись" : "Убрать вложение");
            input.IsEnabled = CanCompose(active);
            attach.IsEnabled = CanAttach(active);
            record.IsEnabled = !recordingBusy && (recording ? recorder is not null : CanAttach(active) && recordingFor is null);
            microphone.Text = recording ? "\uE71A" : "\uE720";
            microphone.Foreground = recording ? Chrome(ThemeTone.Danger, "#FFC1C7") : Accent;
            Describe(record, recording ? "Остановить запись" : "Записать голосовое сообщение");
            send.ToolTip = draft is null || submitted.Draft is not null ? "Отправить сообщение" : "Отправить вложение";
            UpdateSend();
        }

        string RecordingStatus() => recorder is null
            ? recordingClock.IsRunning ? "Сохраняем запись…" : "Подключаем микрофон…"
            : "Запись · " + recordingClock.Elapsed.ToString(@"m\:ss") + " / 1:00";

        async Task BeginRecording()
        {
            if (active is not { } id || recordingBusy || recordingFor is not null || !CanAttach(id)) return;
            if (fileDrafts.Values.Count(draft => draft.Voice is not null) +
                outgoing.Values.Count(item => item.Draft.Voice is not null) >= 8)
            {
                status.Text = "Отправьте или удалите одну из восьми голосовых записей в черновиках.";
                return;
            }
            playback.Stop();
            recordingFor = id;
            recordingBusy = true;
            status.Text = "";
            RefreshComposer();
            try
            {
                var opened = await Task.Run(VoiceRecorder.Start, token);
                if (token.IsCancellationRequested || recordingFor != id || active != id || !CanCompose(id))
                {
                    await Task.Run(opened.Dispose);
                    return;
                }
                recorder = opened;
                recordingClock.Restart();
                recordingTimer.Start();
            }
            catch (Exception ex) when (ChatError(ex))
            {
                if (active == id && !token.IsCancellationRequested) status.Text = ex.Message;
            }
            finally
            {
                if (recorder is null) recordingFor = null;
                recordingBusy = false;
                if (!token.IsCancellationRequested) RefreshComposer();
            }
        }

        async Task FinishRecording(bool keep)
        {
            if (recordingFor is not { } id) return;
            if (recorder is not { } current)
            {
                if (!keep || !recordingClock.IsRunning) recordingFor = null;
                return;
            }
            recorder = null;
            recordingBusy = true;
            recordingTimer.Stop();
            if (!token.IsCancellationRequested) RefreshComposer();
            try
            {
                var voice = await Task.Run(() =>
                {
                    using (current) return keep ? current.Finish() : null;
                });
                if (!keep || recordingFor != id || voice is null || token.IsCancellationRequested || !CanCompose(id))
                {
                    if (keep && voice is null && active == id && !token.IsCancellationRequested)
                        status.Text = "Запись слишком короткая.";
                    return;
                }
                fileDrafts.TryAdd(id, ChatAttachmentDraft.FromVoice(voice));
            }
            catch (Exception ex) when (ChatError(ex))
            {
                if (active == id && !token.IsCancellationRequested) status.Text = ex.Message;
            }
            finally
            {
                recordingClock.Reset();
                recordingFor = null;
                recordingBusy = false;
                if (!token.IsCancellationRequested) RefreshComposer();
            }
        }

        void UpdateDraftPlayback()
        {
            var voice = active is { } id ? (fileDrafts.GetValueOrDefault(id) ?? outgoing.GetValueOrDefault(id).Draft)?.Voice : null;
            bool playing = playback.Selected(voice);
            draftPlayIcon.Text = playing ? "\uE71A" : "\uE768";
            Describe(draftPlay, playing ? "Остановить прослушивание" : "Прослушать черновик");
        }

        async Task ToggleVoice(object key, Func<VoiceClip> load)
        {
            string? id = active;
            if (recordingFor is not null) return;
            try { await playback.Toggle(key, load, token); }
            catch (Exception ex) when (ChatError(ex) || ex is TimeoutException)
            {
                if (active == id && !token.IsCancellationRequested) status.Text = ex.Message;
            }
        }

        FrameworkElement AttachmentPlayButton(ChatAttachment file)
        {
            var glyph = Glyph("\uE768", 12, Accent);
            var label = Label("", 11, Accent, true);
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            glyph.Margin = new Thickness(0, 0, 6, 0);
            content.Children.Add(glyph);
            content.Children.Add(label);
            object key = (object?)file.BatchId ?? file.Id;
            var button = Button(content, async () =>
            {
                if (recordingFor is not null) return;
                if (file.Voice) await ToggleVoice(key, () => VoiceClip.ReadFile(file.Path!));
                else playback.ToggleAudio(key, file.Path!, () => status.Text = "Не удалось воспроизвести аудиофайл.");
            },
                Chrome(ThemeTone.Control, "#50476285"), new Thickness(8, 5, 8, 5));
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 5, 0, 2);
            void Update()
            {
                bool playing = playback.Selected(key);
                glyph.Text = playing ? "\uE71A" : "\uE768";
                label.Text = playing ? "Остановить" : "Прослушать";
                Describe(button, label.Text + (file.Voice ? " голосовое сообщение" : " аудиофайл"));
            }
            button.Loaded += (_, _) => { playback.Changed += Update; Update(); };
            button.Unloaded += (_, _) => playback.Changed -= Update;
            Update();
            return button;
        }

        async Task PrepareAttachment(string id, Func<ChatAttachmentDraft> prepare)
        {
            if (!CanAttach(id)) return;
            preparingFor = id;
            status.Text = "Готовим вложение…";
            RefreshComposer();
            try
            {
                var draft = await Task.Run(prepare, token);
                if (token.IsCancellationRequested || !CanCompose(id)) return;
                if (draft.Png is { } png && fileDrafts.Values.Sum(item => (long)(item.Png?.Length ?? 0)) +
                    outgoing.Values.Sum(item => (long)(item.Draft.Png?.Length ?? 0)) + png.Length > 24 * 1024 * 1024)
                    throw new InvalidDataException("Слишком много изображений в черновиках. Отправьте или уберите одно из них.");
                fileDrafts.Add(id, draft);
                if (active == id)
                {
                    status.Text = "";
                    RefreshComposer();
                    input.Focus();
                }
            }
            catch (Exception ex) when (ChatError(ex) || ex is NotSupportedException or ArgumentException or
                System.Runtime.InteropServices.ExternalException)
            {
                if (!token.IsCancellationRequested && active == id) status.Text = ex.Message;
            }
            finally
            {
                preparingFor = null;
                if (!token.IsCancellationRequested) RefreshComposer();
            }
        }

        recordingTimer.Tick += async (_, _) =>
        {
            if (recordingClock.Elapsed.TotalSeconds >= VoiceClip.MaxSeconds)
                await FinishRecording(keep: true);
            else if (recordingFor == active) draftSize.Text = RecordingStatus();
        };
        record.Click += async (_, _) =>
        {
            if (recorder is not null) await FinishRecording(keep: true);
            else await BeginRecording();
        };
        playback.Changed += UpdateDraftPlayback;
        draftPlay.Click += async (_, _) =>
        {
            if (active is { } id && (fileDrafts.GetValueOrDefault(id) ?? outgoing.GetValueOrDefault(id).Draft)?.Voice is { } voice)
                await ToggleVoice(voice, () => voice);
        };

        draftMode.Click += (_, _) =>
        {
            if (active is not { } id) return;
            if (fileDrafts.GetValueOrDefault(id) is { CanSendAsPhoto: true } file)
                fileDrafts[id] = file with { SendAsPhoto = !file.SendAsPhoto };
            else if (outgoing.TryGetValue(id, out var failed) && failed.Error != null && failed.Draft.CanSendAsPhoto)
                outgoing[id] = (failed.Draft with { SendAsPhoto = !failed.Draft.SendAsPhoto }, failed.Caption, failed.Error);
            RefreshComposer();
            input.Focus();
        };
        draftRetry.Click += async (_, _) =>
        {
            if (active is { } id && CanCompose(id) && outgoing.TryGetValue(id, out var failed) && failed.Error != null)
                await SendAttachment(id, failed.Draft, failed.Caption);
        };
        draftRemove.Click += async (_, _) =>
        {
            if (active is not { } id || outgoing.TryGetValue(id, out var pending) && pending.Error is null) return;
            if (recordingFor == id)
            {
                await FinishRecording(keep: false);
                if (!token.IsCancellationRequested) RefreshComposer();
                return;
            }
            if ((fileDrafts.GetValueOrDefault(id) ?? outgoing.GetValueOrDefault(id).Draft)?.Voice is { } voice &&
                playback.Selected(voice)) playback.Stop();
            fileDrafts.Remove(id);
            outgoing.Remove(id);
            RefreshComposer();
            input.Focus();
        };
        attach.Click += async (_, _) =>
        {
            if (active is not { } id || !CanAttach(id)) return;
            var picker = new OpenFileDialog { Title = "Прикрепить файл", CheckFileExists = true };
            if (picker.ShowDialog(window) == true)
                await PrepareAttachment(id, () => ChatAttachmentDraft.FromFile(picker.FileName));
        };

        grid.AllowDrop = true;
        grid.PreviewDragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = CanAttach(active) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 }
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        bool PasteAttachment(Func<IDataObject?> read)
        {
            if (active is not { } id || !CanCompose(id)) return false;
            try
            {
                if (read() is not { } data || ChatAttachmentDraft.Capture(data) is not { } prepare) return false;
                if (CanAttach(id)) _ = PrepareAttachment(id, prepare);
                else status.Text = "Дождитесь отправки или уберите текущее вложение.";
            }
            catch (Exception ex) when (ChatError(ex) || ex is System.Runtime.InteropServices.ExternalException or
                NotSupportedException or ArgumentException)
            {
                if (active == id && !token.IsCancellationRequested) status.Text = ex.Message;
            }
            return true;
        }

        DataObject.AddPastingHandler(input, (_, e) =>
        {
            if (PasteAttachment(() => e.DataObject)) e.CancelCommand();
        });
        grid.PreviewDrop += async (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            if (active is { } id && CanAttach(id) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files)
                await PrepareAttachment(id, () => ChatAttachmentDraft.FromFile(files[0]));
        };

        static string FileSize(long size) => size switch
        {
            >= 1024 * 1024 => (size / (1024d * 1024)).ToString("0.#") + " МБ",
            >= 1024 => (size / 1024d).ToString("0.#") + " КБ",
            _ => size + " Б"
        };

        MenuItem DeleteHistoryItem(Action remove, bool pending)
        {
            var item = new MenuItem { Header = "Удалить у себя…" };
            item.Click += async (_, _) =>
            {
                string prompt = pending ? "Удалить из истории и отменить дальнейшую отправку?" : "Удалить из своей истории?";
                if (MessageBox.Show(window, prompt, "Удалить у себя", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                try { await Task.Run(remove, token); }
                catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
            };
            return item;
        }

        FrameworkElement FileCard(ChatAttachment[] transfers)
        {
            var first = transfers[0];
            var card = Panel(Chrome(first.Outgoing ? ThemeTone.Selected : ThemeTone.Inset,
                first.Outgoing ? "#85495D84" : "#6F273650"), 13, new Thickness(12, 9, 12, 8));
            card.HorizontalAlignment = first.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            card.MaxWidth = 390;
            card.MinWidth = 190;
            card.Margin = new Thickness(0, 0, 0, 6);
            var contents = new StackPanel();
            var summary = new DockPanel();
            var emblem = Panel(Chrome(ThemeTone.Control, "#50476285"), 9, new Thickness(7));
            bool audio = first.IsAudio;
            emblem.Child = Glyph(first.Photo ? "\uEB9F" : first.Voice || audio ? "\uE720" : "\uE8A5", 15, Accent);
            emblem.Margin = new Thickness(0, 0, 9, 0);
            emblem.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(emblem, Dock.Left);
            summary.Children.Add(emblem);
            var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            summary.Children.Add(details);
            contents.Children.Add(summary);
            var name = Label(first.Photo ? "Фото" : first.Voice ? VoiceClip.Title : first.Name, 13, Text, true);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.ToolTip = name.Text;
            details.Children.Add(name);
            if ((first.Voice || audio) && first.Path is not null && (first.Outgoing || first.State == ChatFileState.Complete))
                details.Children.Add(AttachmentPlayButton(first));
            if (first.Photo && MobileChats.CanView(first))
            {
                var preview = photoPreviews.Add(first);
                var reveal = Button(preview, async () =>
                {
                    try
                    {
                        var bitmap = await Task.Run(() => ChatPhoto.Load(first.Path!), token);
                        if (token.IsCancellationRequested) return;
                        var (dialog, pane) = CreateEditor("Фото", Math.Min(650, SystemParameters.WorkArea.Width - 36));
                        pane.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform,
                            MaxHeight = SystemParameters.WorkArea.Height * .65 });
                        var close = Button(Label("Закрыть", 12), () => dialog.DialogResult = false);
                        close.IsCancel = true;
                        close.HorizontalAlignment = HorizontalAlignment.Right;
                        pane.Children.Add(close);
                        ShowEditor(dialog, close);
                    }
                    catch (Exception ex) when (ChatError(ex) || ex is NotSupportedException or ArgumentException or
                        System.Runtime.InteropServices.ExternalException)
                    {
                        if (!token.IsCancellationRequested) status.Text = "Не удалось открыть фото.";
                    }
                }, Chrome(ThemeTone.Control, "#50476285"), new Thickness(0));
                Describe(reveal, "Открыть фото");
                reveal.HorizontalAlignment = HorizontalAlignment.Left;
                reveal.Margin = new Thickness(0, 4, 0, 2);
                details.Children.Add(reveal);
            }
            if (first.Caption is { Length: > 0 } fileCaption)
            {
                var note = Label(fileCaption, 12, Text);
                note.TextWrapping = TextWrapping.Wrap;
                note.Margin = new Thickness(0, 3, 0, 3);
                details.Children.Add(note);
            }
            if (first.GroupId.HasValue)
                foreach (var transfer in transfers) AddTransferStatus(contents, transfer);
            else AddTransferStatus(details, first);
            card.Child = contents;
            var actions = new ContextMenu();
            actions.Items.Add(DeleteHistoryItem(() => service.DeleteAttachment(first),
                first.Outgoing && transfers.Any(file => file.Pending)));
            card.ContextMenu = actions;
            return card;
        }

        void AddTransferStatus(StackPanel contents, ChatAttachment file)
        {
            if (file.GroupId.HasValue)
            {
                string peer = service.Profile.Contacts.FirstOrDefault(contact => contact.Id == file.Peer)?.DisplayName
                    ?? file.Peer[..Math.Min(8, file.Peer.Length)];
                var person = Label((file.Outgoing ? "Кому · " : "От · ") + peer, 11, Accent, true);
                person.Margin = new Thickness(0, 7, 0, 0);
                person.TextTrimming = TextTrimming.CharacterEllipsis;
                contents.Children.Add(person);
            }
            var caption = Label("", 11, Muted);
            caption.TextWrapping = TextWrapping.Wrap;
            caption.Text = (file.Voice ? VoiceClip.Duration(file.Length) : FileSize(file.Length)) + " · " + (file.State switch
            {
                ChatFileState.Offered => file.Outgoing ? "Ждём согласия" : file.CachedMedia ? "Готово к загрузке" : "Хочет отправить файл",
                ChatFileState.Accepted => "Передача",
                ChatFileState.Complete => file.Outgoing ? "Передан" : "Сохранён",
                ChatFileState.Declined => "Получатель отказался",
                ChatFileState.Cancelled => "Передача отменена",
                _ => "Передача не завершена"
            });
            contents.Children.Add(caption);
            if (file.State == ChatFileState.Accepted)
            {
                var bar = new ProgressBar { Height = 4, Margin = new Thickness(0, 6, 0, 0),
                    Maximum = Math.Max(1, file.Length), Foreground = Accent };
                contents.Children.Add(bar);
                transferMeters.Add(file.Id, (file, bar, caption));
            }
            if (file.Pending)
            {
                var controls = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
                if (!file.Outgoing && file.State == ChatFileState.Offered)
                {
                    bool canListen = !file.CachedMedia && file.IsAudio && ChatAudio.ValidSize(file.Length);
                    if (canListen)
                    {
                        var inline = Button(Label("В чат", 11, Dark, true), async () =>
                        {
                            try { await Task.Run(() => service.AcceptChatAudio(file), token); }
                            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
                        }, Accent);
                        inline.Name = "ChatAcceptAudio";
                        Describe(inline, "Загрузить аудио в чат без воспроизведения");
                        controls.Children.Add(inline);
                    }
                    controls.Children.Add(Button(Label(file.CachedMedia ? "Загрузить" : canListen ? "Сохранить…" : "Принять…",
                        11, canListen ? Text : Dark, true), async () =>
                    {
                        try
                        {
                            if (file.CachedMedia)
                            {
                                await Task.Run(() =>
                                {
                                    if (file.Voice) service.AcceptVoiceClip(file.Id);
                                    else service.AcceptChatPhoto(file.Id);
                                }, token);
                                return;
                            }
                            var picker = new SaveFileDialog { Title = "Куда сохранить файл", FileName = file.Name,
                                AddExtension = false, OverwritePrompt = false };
                            if (picker.ShowDialog(window) == true) await Task.Run(() => service.AcceptFile(file.Id, picker.FileName), token);
                        }
                        catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
                    }, canListen ? Chrome(ThemeTone.Control, "#50476285") : Accent));
                }
                controls.Children.Add(Button(Label(!file.Outgoing && file.State == ChatFileState.Offered ? "Отклонить" : "Отменить",
                    11, Text), async () =>
                {
                    try { await Task.Run(() => service.CancelFile(file.Id), token); }
                    catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
                }));
                contents.Children.Add(controls);
            }
            else if (file.InlineFile && file.Path is { } cached && MobileChats.CanView(file))
            {
                contents.Children.Add(Button(Label("Сохранить…", 11, Text), async () =>
                {
                    if (token.IsCancellationRequested) return;
                    var picker = new SaveFileDialog { Title = "Куда сохранить файл", FileName = file.Name,
                        AddExtension = false, OverwritePrompt = false };
                    if (picker.ShowDialog(window) != true) return;
                    try { await Task.Run(() => File.Copy(cached, picker.FileName, overwrite: false), token); }
                    catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
                }));
            }
            else if (!file.CachedMedia && !file.Outgoing && file.State == ChatFileState.Complete && file.Path is { } savedPath)
            {
                var saved = Label(savedPath, 10.5, Muted);
                saved.ToolTip = savedPath;
                saved.TextTrimming = TextTrimming.CharacterEllipsis;
                contents.Children.Add(saved);
            }
        }

        void UpdateSend() => send.IsEnabled = active is { } id && CanCompose(id) &&
            !sendingTexts.Contains(id) && preparingFor != id && recordingFor != id &&
            (!string.IsNullOrWhiteSpace(input.Text) || fileDrafts.ContainsKey(id));

        async Task SendAttachment(string id, ChatAttachmentDraft file, string caption)
        {
            if (file.Voice is { } draftVoice && playback.Selected(draftVoice)) playback.Stop();
            outgoing[id] = (file, caption, null);
            RefreshComposer();
            try
            {
                await Task.Run(() => file.SendAsync(service, id, caption, token), token);
                outgoing.Remove(id);
                if (active == id && !token.IsCancellationRequested && !service.Listening)
                    status.Text = "Отправим, когда включится сеть.";
            }
            catch (Exception ex) when (ChatError(ex) || ex is NotSupportedException or ArgumentException)
            {
                // Keep the original caption with the failed file. The composer may
                // already contain a second draft, even one whose text is identical.
                outgoing[id] = (file, caption, ex.Message);
            }
            finally
            {
                if (!token.IsCancellationRequested && active == id) RefreshComposer();
            }
        }

        async Task Deliver(Guid? retry = null)
        {
            if (active is not { } id || !CanCompose(id) || sendingTexts.Contains(id)) return;
            string draft = input.Text;
            if (retry is null)
            {
                if (preparingFor == id || recordingFor == id) return;
                if (fileDrafts.Remove(id, out var file))
                {
                    input.Clear();
                    await SendAttachment(id, file, draft);
                    return;
                }
                if (string.IsNullOrWhiteSpace(draft)) return;
            }
            sendingTexts.Add(id);
            UpdateSend();
            try
            {
                if (retry is Guid prior)
                {
                    bool delivered = await Task.Run(() => service.Retry(prior, token), token);
                    if (active == id && !token.IsCancellationRequested)
                        status.Text = delivered ? "" : "Доставка обновится автоматически, когда будет связь.";
                    return;
                }

                await Task.Run(() => service.QueueMessage(id, draft), token);
                if (token.IsCancellationRequested) return;
                if (textDrafts.GetValueOrDefault(id, "") == draft)
                {
                    textDrafts.Remove(id);
                    if (active == id) input.Clear();
                }
                if (active == id)
                    status.Text = service.Listening ? "" : "Отправим, когда включится сеть.";
            }
            catch (Exception ex) when (ChatError(ex))
            {
                if (active == id && !token.IsCancellationRequested) status.Text = ex.Message;
            }
            finally
            {
                sendingTexts.Remove(id);
                if (!token.IsCancellationRequested) UpdateSend();
            }
        }

        bool AtLatest() => transcript.ScrollableHeight - transcript.VerticalOffset <= 2;

        void QueueMarkRead()
        {
            if (readQueued || markingRead || drawnUnread.Length == 0 || preview || token.IsCancellationRequested) return;
            readQueued = true;
            _ = window.Dispatcher.InvokeAsync(MarkRead, DispatcherPriority.Background);
        }

        async void MarkRead()
        {
            readQueued = false;
            if (token.IsCancellationRequested || !window.IsActive || !conversation.IsVisible ||
                window.WindowState == WindowState.Minimized || !AtLatest() ||
                active is not { } readPeer || drawnPeer != readPeer || drawnUnread.Length == 0) return;

            var displayed = drawnUnread.Select(message => (message.Id, message.Peer)).ToHashSet();
            markingRead = true;
            bool saved = false;
            try
            {
                await Task.Run(() => service.MarkRead(readPeer, displayed), token);
                saved = true;
            }
            catch (Exception ex) when (ChatError(ex))
            {
                if (!token.IsCancellationRequested) status.Text = "Не удалось сохранить статус прочтения.";
            }
            finally { markingRead = false; }
            if (saved && !token.IsCancellationRequested) Render();
        }



        async Task ChangeBlock(string peer, string name, bool blocked)
        {
            try
            {
                await Task.Run(() => service.SetContactBlocked(peer, blocked), token);
                if (!token.IsCancellationRequested)
                    status.Text = blocked ? name + " заблокирован." : name + " разблокирован.";
            }
            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
        }

        async Task ChangeAlias(string peer, string alias)
        {
            try { await Task.Run(() => service.SetContactAlias(peer, alias), token); }
            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
        }

        void Render()
        {
            var profile = service.Profile;
            if (!ReferenceEquals(profile.Contacts, lastContacts))
            {
                var oldNames = lastContacts.ToDictionary(item => item.Id, item => item.Name, StringComparer.Ordinal);
                var renamed = profile.Contacts.Where(item => oldNames.TryGetValue(item.Id, out string? previous) &&
                    previous != item.Name).ToArray();
                if (renamed.Length == 1)
                    status.Text = $"Новое имя профиля · {oldNames[renamed[0].Id]} → {renamed[0].Name}";
                else if (renamed.Length > 1)
                    status.Text = "Обновлены имена профилей · " + renamed.Length;
                lastContacts = profile.Contacts;
            }
            var contact = profile.Contacts.FirstOrDefault(item => item.Id == active);
            var group = profile.Groups.FirstOrDefault(item => item.Conversation == active && item.State != ChatGroupState.Left);
            active = contact?.Id ?? group?.Conversation;
            if (recordingFor is { } recording && !CanCompose(recording)) _ = FinishRecording(keep: false);
            string networkStatus = service.Listening ? "LAN / VPN" : profile.Enabled ? "ожидаем LAN / VPN" : "сеть выключена";
            station.Text = $"{profile.Name} · {networkStatus}";
            toggle.Content = Label(profile.Enabled ? "Отключить сеть" : "Включить сеть", 12, Accent, true);
            toggle.IsEnabled = !changingNetwork;
            copy.IsEnabled = service.Listening;
            findNearby.IsEnabled = service.Listening;
            blockedMenu.IsEnabled = profile.BlockedContacts.Length != 0;
            bool blocked = contact is not null && service.IsBlocked(contact.Id);
            blockedNotice.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
            call.Visibility = contact is not null || group is { State: ChatGroupState.Joined }
                ? Visibility.Visible : Visibility.Collapsed;
            call.IsEnabled = service.Listening && !blocked;
            string callLabel = group is null ? "Начать голосовой звонок" : "Начать групповой звонок или присоединиться";
            call.ToolTip = callLabel;
            System.Windows.Automation.AutomationProperties.SetName(call, callLabel);
            title.Text = contact?.DisplayName ?? group?.Name ?? "Локальная переписка";
            bool connected = contact != null && !blocked && service.Listening && service.Online(contact.Id);
            chatDetail.Text = group != null ? $"Группа · {group.Members.Length} участников" :
                contact == null ? "" : blocked ? "Заблокирован" : connected ? "На связи" :
                service.Listening ? "Личный чат" : "Сеть выключена";
            chatDetail.Foreground = connected ? Accent : Muted;
            chatDetail.Visibility = chatDetail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            groupOptions.Visibility = group is { State: ChatGroupState.Joined } ? Visibility.Visible : Visibility.Collapsed;
            groupActions.Items.Clear();
            invitation.Children.Clear();
            if (TransportWindow.Available && contact!=null && !blocked && service.Listening && !connected)
            {
                var bridge=Button(Label("Нет связи? Пригласить в сеть Orbit…",12,Accent,true),OpenGroupNetwork);
                bridge.ToolTip="Прямой чат по LAN и VPN останется доступен. Для удалённого подключения откройте «Координация».";
                invitation.Children.Add(bridge);
            }
            if (group is { State: ChatGroupState.Joined })
            {
                if (group.Owner == service.Id)
                    AddMenu(groupActions, "Повторить приглашения", async () => await Invite(group));
                AddMenu(groupActions, "Покинуть группу", () => Decide(group, false));
            }
            if (group is { State: ChatGroupState.Invited })
            {
                invitation.Children.Add(Button(Label("Принять приглашение", 12, Dark, true),
                    () => Decide(group, true), Accent));
                invitation.Children.Add(Button(Label("Отклонить", 12, Muted), () => Decide(group, false)));
            }
            directory!.Refresh(service, profile, active, friend =>
            {
                bool friendBlocked = service.IsBlocked(friend.Id);
                var options = new ContextMenu();
                AddMenu(options, "Имя у меня…", async () =>
                {
                    if (EditText("Имя контакта у меня", "Локальный псевдоним", friend.DisplayName, 48) is { } alias)
                        await ChangeAlias(friend.Id, alias);
                });
                if (friend.Alias is not null)
                    AddMenu(options, "Вернуть имя из профиля", async () => await ChangeAlias(friend.Id, ""));
                if (!friendBlocked && service.Listening)
                    AddMenu(options, "Проверить имя из профиля", async () =>
                    {
                        bool reachable = await service.Ping(friend.Id, token);
                        if (!token.IsCancellationRequested)
                        {
                            var latest = service.Profile.Contacts.FirstOrDefault(item => item.Id == friend.Id);
                            status.Text = reachable && latest is not null
                                ? "Имя в профиле · " + latest.Name : "Контакт сейчас недоступен.";
                        }
                    });
                AddMenu(options, friendBlocked ? "Разблокировать контакт" : "Заблокировать контакт",
                    async () => await ChangeBlock(friend.Id, friend.DisplayName, !friendBlocked));
                AddMenu(options, "Убрать контакт", async () =>
                {
                    try { await Task.Run(() => service.RemoveContact(friend.Id)); }
                    catch (Exception ex) when (ChatError(ex)) { status.Text = ex.Message; }
                });
                return options;
            });

            var history = profile.Messages.Where(message => message.Conversation == active).ToArray();
            // Keep normal views light. A hit outside the most recent page can
            // temporarily extend this conversation back to the matching item.
            int first = Math.Max(0, history.Length - historyLimit);
            if (highlighted is { } hit && first > 0)
            {
                int index = hit.File ? Array.FindIndex(history, item => item.Stamp >= hit.Stamp) :
                    Array.FindIndex(history, item => item.Id == hit.Id);
                if (index >= 0) first = Math.Min(first, Math.Max(0, index - 3));
            }
            var conversationRows = history.Skip(first).ToArray();
            drawnUnread = conversationRows.Where(message => message.Unread).ToArray();
            var files = profile.Attachments.Where(file => file.Conversation == active).ToArray();
            var earlier = drawn;
            bool fileChanged = !files.SequenceEqual(drawnFiles);
            if (fileChanged && drawnFiles.Any(file => playback.Selected(file.BatchId ?? file.Id) &&
                !files.Any(row => (row.BatchId ?? row.Id) == (file.BatchId ?? file.Id))))
                playback.Stop();
            bool newOutgoingFile = files.LastOrDefault() is { Outgoing: true } lastFile &&
                drawnFiles.All(file => file.Id != lastFile.Id);
            drawnFiles = files;
            bool peerChanged = drawnPeer != active;
            drawn = conversationRows;
            drawnPeer = active;
            if (peerChanged || fileChanged || earlier is null || earlier.Length != conversationRows.Length ||
                !earlier.Zip(conversationRows).All(pair => pair.First == pair.Second ||
                    pair.First.Unread != pair.Second.Unread && pair.First == (pair.Second with { Unread = pair.First.Unread })))
            {
                bool newOutgoing = conversationRows.LastOrDefault()?.Outgoing == true &&
                    earlier?.LastOrDefault()?.Id != conversationRows.LastOrDefault()?.Id;
                bool followLatest = peerChanged || earlier is null || AtLatest() || newOutgoing || newOutgoingFile;
                double offset = transcript.VerticalOffset;
                photoPreviews.Reset();
                photoPreviews.Retain(files);
                messages.Children.Clear();
                transferMeters.Clear();
                if (first > 0)
                {
                    var older = Button(Label("Загрузить предыдущие", 11.5, Accent, true), () =>
                    {
                        if (token.IsCancellationRequested || active != drawnPeer) return;
                        double oldHeight = transcript.ExtentHeight;
                        double oldOffset = transcript.VerticalOffset;
                        historyLimit = conversationRows.Length + 60;
                        Render();
                        transcript.UpdateLayout();
                        transcript.ScrollToVerticalOffset(oldOffset + Math.Max(0, transcript.ExtentHeight - oldHeight));
                    }, Chrome(ThemeTone.Control, "#50476285"), new Thickness(12, 6, 12, 6));
                    older.HorizontalAlignment = HorizontalAlignment.Center;
                    older.Margin = new Thickness(0, 0, 0, 8);
                    older.Name = "ChatEarlier";
                    messages.Children.Add(older);
                }
                var fileCards = files.GroupBy(file => file.BatchId ?? file.Id).Select(batch => batch.ToArray()).ToArray();
                int nextFile = 0;
                void AddFiles(DateTimeOffset through)
                {
                    while (nextFile < fileCards.Length && fileCards[nextFile][0].Stamp <= through)
                    {
                        var batch = fileCards[nextFile++];
                        var card = FileCard(batch);
                        card.Tag = (true, batch[0].BatchId ?? batch[0].Id);
                        messages.Children.Add(card);
                    }
                }
                if (contact is null && group is null)
                {
                    messages.Children.Add(Label("Добавьте код друга, чтобы начать переписку.", 13, Muted));
                }
                foreach (var message in conversationRows)
                {
                    AddFiles(message.Stamp);
                    var bubble = Panel(Chrome(message.Outgoing ? ThemeTone.Selected : ThemeTone.Inset,
                        message.Outgoing ? "#85495D84" : "#6F273650"), 12, new Thickness(11, 7, 11, 6));
                    bubble.HorizontalAlignment = message.Outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                    bubble.MaxWidth = 385;
                    bubble.Margin = new Thickness(0, 0, 0, 5);
                    var lines = new StackPanel();
                    if (message.GroupId.HasValue && !message.Outgoing)
                        lines.Children.Add(Label(profile.Contacts.FirstOrDefault(peer => peer.Id == message.Peer)?.DisplayName
                            ?? message.Peer[..Math.Min(8, message.Peer.Length)], 10.5, Accent, true));
                    var paragraph = Label(message.Text, 13, Text);
                    paragraph.TextWrapping = TextWrapping.Wrap;
                    lines.Children.Add(paragraph);
                    var deliveryRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 3, 0, 0) };
                    var time = Label(message.Stamp.ToLocalTime().ToString("HH:mm"), 10, Muted);
                    deliveryRow.Children.Add(time);
                    lines.Children.Add(deliveryRow);
                    var actions = new ContextMenu();
                    if (message.Outgoing)
                    {
                        string delivery = message switch
                        {
                            { Cancelled: true } => "Отправка отменена",
                            { Waiting: true, GroupId: not null } => $"В очереди · {message.PendingRecipients.Length}",
                            { Waiting: true } => "В очереди",
                            { Delivered: true } => "Доставлено",
                            _ => $"Не доставлено · {message.SkippedRecipients}"
                        };
                        var state = Label(delivery, 10.5, message.Waiting ? Accent : Muted);
                        state.Margin = new Thickness(7, 0, 0, 0);
                        deliveryRow.Children.Add(state);
                        if (message.Waiting)
                        {
                            var retryItem = new MenuItem { Header = "Повторить отправку", IsEnabled = service.Listening };
                            actions.Opened += (_, _) => retryItem.IsEnabled = service.Listening;
                            retryItem.Click += async (_, _) => await Deliver(message.Id);
                            var cancelItem = new MenuItem { Header = "Отменить отправку" };
                            cancelItem.Click += async (_, _) =>
                            {
                                try { await Task.Run(() => service.CancelSend(message.Id)); }
                                catch (Exception ex) when (ChatError(ex)) { status.Text = ex.Message; }
                            };
                            actions.Items.Add(retryItem);
                            actions.Items.Add(cancelItem);
                        }
                    }
                    if (actions.Items.Count != 0) actions.Items.Add(new Separator());
                    actions.Items.Add(DeleteHistoryItem(() => service.DeleteMessage(message), message.Waiting));
                    bubble.ContextMenu = actions;
                    bubble.Tag = (false, message.Id);
                    bubble.Child = lines;
                    messages.Children.Add(bubble);
                }
                AddFiles(DateTimeOffset.MaxValue);
                if (highlighted is { } match && messages.Children.OfType<Border>().FirstOrDefault(element =>
                    element.Tag is ValueTuple<bool, Guid> target && target == (match.File, match.Id)) is { } matchCard)
                {
                    matchCard.Name = "ChatSearchMatch";
                    matchCard.BorderBrush = Accent;
                    matchCard.BorderThickness = new Thickness(1);
                }
                if (followLatest) transcript.ScrollToBottom();
                else transcript.ScrollToVerticalOffset(offset);
            }
            UpdateTransfers();
            LayoutChat();
            RefreshComposer();
        }

        void UpdateTransfers()
        {
            foreach (var (id, meter) in transferMeters)
            {
                long bytes = service.FileProgress(id);
                meter.Bar.Value = bytes;
                meter.Caption.Text = FileSize(bytes) + " из " + FileSize(meter.File.Length) +
                    (service.Listening ? "" : " · ждём сеть");
            }
        }

        async Task Invite(ChatGroup group)
        {
            if (!service.Listening) { status.Text = "Включите локальную сеть, чтобы отправить приглашения."; return; }
            int count = await service.InviteGroup(group.Id, token);
            if (!token.IsCancellationRequested)
                status.Text = $"Приглашения получены на {count} из {group.Members.Length - 1} устройств.";
        }

        async void Decide(ChatGroup group, bool join)
        {
            try
            {
                await Task.Run(() => service.DecideGroup(group.Id, join));
                if (!join && active == group.Conversation) active = null;
                if (!token.IsCancellationRequested) Render();
            }
            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
        }

        void Probe() => QueueChatPresenceProbe();

        void Select(string? id)
        {
            if (id != null) SelectResult(id, null);
        }

        void SelectResult(string id, ChatDirectory.Hit? result)
        {
            if (id != active) historyLimit = 100;
            if (highlighted != result) drawn = null;
            highlighted = result;
            if (id != active)
            {
                _ = FinishRecording(keep: true);
                status.Text = preparingFor == id ? "Готовим вложение…" : "";
            }
            active = id;
            showConversation = true;
            Render();
            if (input.IsEnabled) input.Focus();
            if (result != null)
                window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (token.IsCancellationRequested || active != id || result != highlighted) return;
                    if (messages.Children.OfType<Border>().FirstOrDefault(row => row.Name == "ChatSearchMatch") is { } card)
                    {
                        transcript.UpdateLayout();
                        double top = card.TranslatePoint(new Point(), messages).Y;
                        transcript.ScrollToVerticalOffset(Math.Max(0, top - Math.Max(0, transcript.ViewportHeight - card.ActualHeight) / 2));
                    }
                });
            Probe();
        }

        selectChat = Select;
        void Event()
        {
            if (Interlocked.Exchange(ref refreshQueued, 1) != 0 || window.Dispatcher.HasShutdownStarted) return;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Interlocked.Exchange(ref refreshQueued, 0);
                if (!token.IsCancellationRequested) Render();
            });
        }
        void Progress()
        {
            if (window.Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref progressQueued, 1) != 0) return;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Interlocked.Exchange(ref progressQueued, 0);
                if (!token.IsCancellationRequested) UpdateTransfers();
            });
        }
        service.Changed += Event;
        service.TransferProgressChanged += Progress;
        var presence = new ChatPresenceView(current => ChatPresenceTargets(current, active), Event);
        void WatchPresence() => WatchChatPresence(presence, window.IsVisible && window.WindowState != WindowState.Minimized);
        window.Activated += (_, _) => QueueMarkRead();
        transcript.ScrollChanged += (_, _) =>
        {
            QueueMarkRead();
            photoPreviews.Refresh();
        };
        window.IsVisibleChanged += (_, _) => WatchPresence();
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized)
            {
                playback.Stop();
                _ = FinishRecording(keep: true);
            }
            WatchPresence();
            QueueMarkRead();
        };
        window.Closed += (_, _) =>
        {
            lifetime.Cancel();
            recordingTimer.Stop();
            _ = FinishRecording(keep: false);
            playback.Dispose();
            WatchChatPresence(presence, false);
            service.Changed -= Event;
            service.TransferProgressChanged -= Progress;
            lifetime.Dispose();
        };

        toggle.Click += async (_, _) =>
        {
            changingNetwork = true;
            Render();
            try
            {
                bool enable = !service.Profile.Enabled;
                await Task.Run(() => service.Enable(enable));
                status.Text = "";
                if (enable) Probe();
            }
            catch (Exception ex) when (ChatError(ex)) { status.Text = ex.Message; }
            finally { changingNetwork = false; Render(); }
        };
        groupButton.Click += async (_, _) =>
        {
            try
            {
                if (ChooseNewChatGroup(service.Profile.Contacts.Where(item => !service.IsBlocked(item.Id)).ToArray()) is not { } chosen) return;
                var group = await Task.Run(() => service.CreateGroup(chosen.Name, chosen.Members));
                if (token.IsCancellationRequested) return;
                Select(group.Conversation);
                await Invite(group);
            }
            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
        };
        add.Click += async (_, _) =>
        {
            if (EditText("Добавить контакт", "Код друга", "", 4096) is not { } code) return;
            try
            {
                var contact = await Task.Run(() => service.AddContact(code));
                Select(contact.Id);
                status.Text = "Обменяйтесь кодами на обоих ПК.";
            }
            catch (Exception ex) when (ChatError(ex)) { status.Text = ex.Message; }
        };
        send.Click += async (_, _) => await Deliver();
        input.TextChanged += (_, _) =>
        {
            if (composerConversation is { } id)
            {
                if (input.Text.Length == 0) textDrafts.Remove(id);
                else textDrafts[id] = input.Text;
            }
            UpdateSend();
        };
        input.PreviewKeyDown += async (_, e) =>
        {
            // Plain TextBox can disable the WPF Paste command entirely for a bitmap-only clipboard.
            if ((e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control ||
                 e.Key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift) &&
                PasteAttachment(Clipboard.GetDataObject))
            {
                e.Handled = true;
                return;
            }
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (!e.IsRepeat) await Deliver();
        };
        Render();
        Probe();
        return grid;
    }

    static ScrollViewer ChatScroll(FrameworkElement child)
    {
        var scroll = new ScrollViewer
        {
            Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        scroll.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
        return scroll;
    }

    internal static bool ChatError(Exception ex) => ex is IOException or InvalidDataException or InvalidOperationException or
        CryptographicException or FormatException or UnauthorizedAccessException or OperationCanceledException or
        System.Text.Json.JsonException;
}
