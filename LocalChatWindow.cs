using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
            var service = await (chatLoading ??= Task.Run(() => LocalMessenger.Open(LocalChatFolder)));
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
                Title = networkPreview ? "Чаты Orbit · тест 2.1" : "Чаты Orbit",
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
        bool sending = false, changingNetwork = false;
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

        var contactRows = new StackPanel();
        nav.Children.Add(ChatScroll(contactRows));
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
        top.Children.Add(title);
        var invitation = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        footer.Children.Add(invitation);
        var blockedNotice = Label("Контакт заблокирован", 12, Muted);
        blockedNotice.Margin = new Thickness(2, 0, 0, 6);
        footer.Children.Add(blockedNotice);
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
        var inputSurface = Input(out var input, "Сообщение", Accent, "");
        input.MaxLength = LocalMessenger.MessageLimit;
        composer.Children.Add(inputSurface);

        var messages = new StackPanel { Margin = new Thickness(0, 3, 8, 8) };
        var transcript = ChatScroll(messages);
        body.Children.Add(transcript);
        ChatMessage[]? drawn = null;
        ChatAttachment[] drawnFiles = Array.Empty<ChatAttachment>();
        var transferMeters = new System.Collections.Generic.Dictionary<Guid, (ChatAttachment File, ProgressBar Bar, TextBlock Caption)>();
        bool attaching = false;
        ChatMessage[] drawnUnread = Array.Empty<ChatMessage>();
        bool readQueued = false, markingRead = false;
        string? drawnPeer = null;

        void LayoutChat()
        {
            bool listOnly = compact && (!showConversation || active is null);
            sidebar.Visibility = compact && !listOnly ? Visibility.Collapsed : Visibility.Visible;
            conversation.Visibility = listOnly ? Visibility.Collapsed : Visibility.Visible;
            sidebar.Margin = compact ? new Thickness(0) : new Thickness(0, 0, 10, 0);
            back.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            grid.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(202);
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
            showConversation = false;
            LayoutChat();
            var landing = contactRows.Children.OfType<Button>().FirstOrDefault() ?? newChat;
            landing.Focus();
        }

        void UpdateLayoutMode()
        {
            bool next = forceSinglePane.IsChecked || grid.ActualWidth is > 0 and < 620;
            if (compact == next) return;
            if (next && conversation.IsKeyboardFocusWithin) showConversation = true;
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
            if (e.Key != Key.Escape || !compact || !conversation.IsVisible) return;
            e.Handled = true;
            ShowChats();
        };

        ChatGroup? SelectedGroup() => service.Profile.Groups.FirstOrDefault(group => group.Conversation == active);
        bool CanCompose() => active is not null && (SelectedGroup() is { State: ChatGroupState.Joined } ||
            !service.IsBlocked(active) && service.Profile.Contacts.Any(contact => contact.Id == active));

        bool CanAttach() => !attaching && CanCompose();

        async Task AttachFile(string path)
        {
            if (active is not { } conversationId || !CanAttach()) return;
            attaching = true;
            attach.IsEnabled = false;
            status.Text = "Готовим файл…";
            try
            {
                await service.OfferFile(conversationId, path, token);
                if (!token.IsCancellationRequested) status.Text = service.Listening
                    ? "Предложение готово. Ждём согласия."
                    : "Предложение отправится, когда будет связь.";
            }
            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
            finally
            {
                attaching = false;
                if (!token.IsCancellationRequested) attach.IsEnabled = CanAttach();
            }
        }

        attach.Click += async (_, _) =>
        {
            if (!CanAttach()) return;
            var picker = new OpenFileDialog { Title = "Прикрепить файл", CheckFileExists = true };
            if (picker.ShowDialog(window) == true) await AttachFile(picker.FileName);
        };

        grid.AllowDrop = true;
        grid.PreviewDragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = CanAttach() && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 }
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        DataObject.AddPastingHandler(input, async (_, e) =>
        {
            if (!CanAttach() || e.DataObject.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } files) return;
            e.CancelCommand();
            await AttachFile(files[0]);
        });
        grid.PreviewDrop += async (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files && CanAttach())
                await AttachFile(files[0]);
        };

        static string FileSize(long size) => size switch
        {
            >= 1024 * 1024 => (size / (1024d * 1024)).ToString("0.#") + " МБ",
            >= 1024 => (size / 1024d).ToString("0.#") + " КБ",
            _ => size + " Б"
        };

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
            emblem.Child = Glyph("\uE8A5", 15, Accent);
            emblem.Margin = new Thickness(0, 0, 9, 0);
            emblem.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(emblem, Dock.Left);
            summary.Children.Add(emblem);
            var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            summary.Children.Add(details);
            contents.Children.Add(summary);
            var name = Label(first.Name, 13, Text, true);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.ToolTip = first.Name;
            details.Children.Add(name);
            if (first.GroupId.HasValue)
                foreach (var transfer in transfers) AddTransferStatus(contents, transfer);
            else AddTransferStatus(details, first);
            card.Child = contents;
            return card;
        }

        void AddTransferStatus(StackPanel contents, ChatAttachment file)
        {
            if (file.GroupId.HasValue)
            {
                string peer = service.Profile.Contacts.FirstOrDefault(contact => contact.Id == file.Peer)?.Name
                    ?? file.Peer[..Math.Min(8, file.Peer.Length)];
                var person = Label((file.Outgoing ? "Кому · " : "От · ") + peer, 11, Accent, true);
                person.Margin = new Thickness(0, 7, 0, 0);
                person.TextTrimming = TextTrimming.CharacterEllipsis;
                contents.Children.Add(person);
            }
            var caption = Label("", 11, Muted);
            caption.TextWrapping = TextWrapping.Wrap;
            caption.Text = FileSize(file.Length) + " · " + (file.State switch
            {
                ChatFileState.Offered => file.Outgoing ? "Ждём согласия" : "Хочет отправить файл",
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
                    controls.Children.Add(Button(Label("Принять…", 11, Dark, true), async () =>
                    {
                        try
                        {
                            var picker = new SaveFileDialog { Title = "Куда сохранить файл", FileName = file.Name,
                                AddExtension = false, OverwritePrompt = false };
                            if (picker.ShowDialog(window) == true) await Task.Run(() => service.AcceptFile(file.Id, picker.FileName), token);
                        }
                        catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
                    }, Accent));
                }
                controls.Children.Add(Button(Label(!file.Outgoing && file.State == ChatFileState.Offered ? "Отклонить" : "Отменить",
                    11, Text), async () =>
                {
                    try { await Task.Run(() => service.CancelFile(file.Id), token); }
                    catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
                }));
                contents.Children.Add(controls);
            }
            else if (!file.Outgoing && file.State == ChatFileState.Complete && file.Path is { } savedPath)
            {
                var saved = Label(savedPath, 10.5, Muted);
                saved.ToolTip = savedPath;
                saved.TextTrimming = TextTrimming.CharacterEllipsis;
                contents.Children.Add(saved);
            }
        }

        void UpdateSend() => send.IsEnabled = CanCompose() &&
            !sending && !string.IsNullOrWhiteSpace(input.Text);

        async Task Deliver(Guid? retry = null)
        {
            if (active is not { } id || sending || !CanCompose()) return;
            string draft = input.Text;
            if (retry is null && string.IsNullOrWhiteSpace(draft)) return;
            sending = true;
            UpdateSend();
            try
            {
                if (retry is Guid prior)
                {
                    bool delivered = await Task.Run(() => service.Retry(prior, token));
                    status.Text = delivered ? "" : "Доставка обновится автоматически, когда будет связь.";
                }
                else
                {
                    await Task.Run(() => service.QueueMessage(id, draft));
                    if (active == id && input.Text == draft) input.Clear();
                    status.Text = service.Listening ? "" : "Сообщение сохранено. Отправим, когда включится сеть.";
                }
            }
            catch (Exception ex) when (ChatError(ex)) { status.Text = ex.Message; }
            finally { sending = false; UpdateSend(); }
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

        void ReadBadge(DockPanel row, int count)
        {
            if (count == 0) return;
            var badge = Panel(Accent, 8, new Thickness(5, 1, 5, 1));
            badge.Child = Label(count > 99 ? "99+" : count.ToString(), 10, Dark, true);
            badge.Margin = new Thickness(5, 0, 0, 0);
            badge.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(badge, Dock.Right);
            row.Children.Add(badge);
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

        void Render()
        {
            var profile = service.Profile;
            var counts = profile.UnreadCounts;
            var contact = profile.Contacts.FirstOrDefault(item => item.Id == active);
            var group = profile.Groups.FirstOrDefault(item => item.Conversation == active && item.State != ChatGroupState.Left);
            active = contact?.Id ?? group?.Conversation;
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
            title.Text = contact?.Name ?? group?.Name ?? "Локальная переписка";
            groupOptions.Visibility = group is { State: ChatGroupState.Joined } ? Visibility.Visible : Visibility.Collapsed;
            groupActions.Items.Clear();
            invitation.Children.Clear();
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
            contactRows.Children.Clear();
            foreach (var friend in profile.Contacts.OrderBy(friend => friend.Name))
            {
                var line = new DockPanel();
                var online = Panel(service.Online(friend.Id) ? Accent : Muted, 3);
                online.Width = online.Height = 6;
                online.Margin = new Thickness(0, 0, 8, 0);
                line.Children.Add(online);
                counts.TryGetValue(friend.Id, out int unread);
                ReadBadge(line, unread);
                var caption = Label(friend.Name, 12, Text, friend.Id == active || unread > 0);
                caption.TextTrimming = TextTrimming.CharacterEllipsis;
                line.Children.Add(caption);
                var contactButton = Button(line, () => Select(friend.Id),
                    friend.Id == active ? Chrome(ThemeTone.Selected, "#8059758C") : Brushes.Transparent,
                    new Thickness(8, 7, 8, 7));
                contactButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                bool friendBlocked = service.IsBlocked(friend.Id);
                string presence = friendBlocked ? "Заблокирован" : service.Online(friend.Id) ? "На связи" : "Связь не подтверждена";
                contactButton.ToolTip = presence;
                System.Windows.Automation.AutomationProperties.SetName(contactButton,
                    friendBlocked ? friend.Name + " · заблокирован" :
                        unread == 0 ? friend.Name : friend.Name + " · непрочитанных: " + unread);
                var options = new ContextMenu();
                AddMenu(options, friendBlocked ? "Разблокировать контакт" : "Заблокировать контакт",
                    async () => await ChangeBlock(friend.Id, friend.Name, !friendBlocked));
                AddMenu(options, "Убрать контакт", async () =>
                {
                    try { await Task.Run(() => service.RemoveContact(friend.Id)); }
                    catch (Exception ex) when (ChatError(ex)) { status.Text = ex.Message; }
                });
                contactButton.ContextMenu = options;
                contactRows.Children.Add(contactButton);
            }

            foreach (var room in profile.Groups.Where(room => room.State != ChatGroupState.Left).OrderBy(room => room.Name))
            {
                counts.TryGetValue(room.Conversation, out int unread);
                var line = new DockPanel();
                ReadBadge(line, unread);
                var groupCaption = Label(room.State == ChatGroupState.Invited ? "Приглашение · " + room.Name : "Группа · " + room.Name,
                    12, room.State == ChatGroupState.Invited ? Accent : Text, room.Conversation == active || unread > 0);
                groupCaption.TextTrimming = TextTrimming.CharacterEllipsis;
                line.Children.Add(groupCaption);
                var groupRow = Button(line, () => Select(room.Conversation),
                    room.Conversation == active ? Chrome(ThemeTone.Selected, "#8059758C") : Brushes.Transparent,
                    new Thickness(8, 7, 8, 7));
                groupRow.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                groupRow.ToolTip = $"{room.Members.Length} участников";
                System.Windows.Automation.AutomationProperties.SetName(groupRow,
                    unread == 0 ? groupCaption.Text : groupCaption.Text + " · непрочитанных: " + unread);
                contactRows.Children.Add(groupRow);
            }

            if (contactRows.Children.Count == 0)
            {
                var hint = Label("Добавьте контакт или создайте группу кнопкой +.", 12, Muted);
                hint.TextWrapping = TextWrapping.Wrap;
                hint.Margin = new Thickness(3, 4, 0, 0);
                contactRows.Children.Add(hint);
            }

            var history = profile.Messages.Where(message => message.Conversation == active).ToArray();
            drawnUnread = history.Where(message => message.Unread).ToArray();
            var conversationRows = history.TakeLast(100).ToArray();
            var files = profile.Attachments.Where(file => file.Conversation == active).ToArray();
            var earlier = drawn;
            bool fileChanged = !files.SequenceEqual(drawnFiles);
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
                messages.Children.Clear();
                transferMeters.Clear();
                var fileCards = files.GroupBy(file => file.BatchId ?? file.Id).Select(batch => batch.ToArray()).ToArray();
                int nextFile = 0;
                void AddFiles(DateTimeOffset through)
                {
                    while (nextFile < fileCards.Length && fileCards[nextFile][0].Stamp <= through)
                        messages.Children.Add(FileCard(fileCards[nextFile++]));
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
                        lines.Children.Add(Label(profile.Contacts.FirstOrDefault(peer => peer.Id == message.Peer)?.Name
                            ?? message.Peer[..Math.Min(8, message.Peer.Length)], 10.5, Accent, true));
                    var paragraph = Label(message.Text, 13, Text);
                    paragraph.TextWrapping = TextWrapping.Wrap;
                    lines.Children.Add(paragraph);
                    var time = Label(message.Stamp.ToLocalTime().ToString("HH:mm"), 10, Muted);
                    time.HorizontalAlignment = HorizontalAlignment.Right;
                    lines.Children.Add(time);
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
                        state.HorizontalAlignment = HorizontalAlignment.Right;
                        lines.Children.Add(state);
                        if (message.Waiting)
                        {
                            var actions = new ContextMenu();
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
                            bubble.ContextMenu = actions;
                        }
                    }
                    bubble.Child = lines;
                    messages.Children.Add(bubble);
                }
                AddFiles(DateTimeOffset.MaxValue);
                if (followLatest) transcript.ScrollToBottom();
                else transcript.ScrollToVerticalOffset(offset);
            }
            UpdateTransfers();
            LayoutChat();
            input.IsEnabled = CanCompose();
            attach.IsEnabled = CanAttach();
            UpdateSend();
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
            if (id is null) return;
            active = id;
            showConversation = true;
            Render();
            if (compact && input.IsEnabled) input.Focus();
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
        transcript.ScrollChanged += (_, _) => QueueMarkRead();
        window.IsVisibleChanged += (_, _) => WatchPresence();
        window.StateChanged += (_, _) =>
        {
            WatchPresence();
            QueueMarkRead();
        };
        window.Closed += (_, _) =>
        {
            WatchChatPresence(presence, false);
            service.Changed -= Event;
            service.TransferProgressChanged -= Progress;
            lifetime.Cancel();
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
        input.TextChanged += (_, _) => UpdateSend();
        input.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await Deliver();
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

    static bool ChatError(Exception ex) => ex is IOException or InvalidOperationException or CryptographicException or
        FormatException or UnauthorizedAccessException or OperationCanceledException or System.Text.Json.JsonException;
}
