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
        if (!OrbitComponents.Transport)
            throw new InvalidOperationException("Для чатов и звонков выберите Messenger или Complete в установщике Orbit.");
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
                service.NetworkSignal += ReceiveLanSignal;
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
        if (!OrbitComponents.Transport) return;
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
        if (!OrbitComponents.Transport || preview || exiting) return;
        OrbitDiagnostics.Record("ui","chat-open");
        if (chatOpening)
        {
            openingConversation = peer;
            return;
        }
        HideLauncherImmediately();
        if (chatWindow is { } existing)
        {
            if (existing is TransportWindow center) center.ResumeLocal();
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
            if (exiting) return;
            var workArea = SystemParameters.WorkArea;
            Window window = TransportWindow.Available && !networkPreview ? ConnectionCenter() : new Window
            {
                Icon = OrbitComponents.MessengerIcon,
                Title = TransportWindow.Available ? "Orbit Messenger" : desktopPreview ? "Чаты Orbit 3.0" : mobilePreviewActive ? "Чаты Orbit · профиль Mobile" :
                    networkPreview ? "Чаты Orbit · тест 2.1" : "Чаты Orbit",
                Width = Math.Clamp(settings.ChatWindowWidth, 380, Math.Max(380, workArea.Width)),
                Height = Math.Clamp(settings.ChatWindowHeight, 390, Math.Max(390, workArea.Height)),
                MinWidth = 380, MinHeight = 390,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, FontFamily = launcher.FontFamily,
                Background = Chrome(ThemeTone.Window, "#182137"), Foreground = Text
            };
            if (window is not TransportWindow)
                window.SourceInitialized += (_, _) => Native.SetDarkTitle(window, !OrbitPalette.IsLight);
            var content = LocalChatContent(messenger, window, openingConversation);
            chatWindow = window;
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
            if (window is TransportWindow hub)
            {
                if (!hub.IsLoaded)
                {
                    hub.Width = Math.Clamp(settings.ChatWindowWidth, 380, Math.Max(380,workArea.Width));
                    hub.Height = Math.Clamp(settings.ChatWindowHeight, 394, Math.Max(394,workArea.Height));
                }
                hub.PresentLocal(content);
            }
            else { window.Content = content; window.Show(); }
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
                else if (OrbitComponents.TransportOnly)
                    MessageBox.Show(message, "Orbit Messenger", MessageBoxButton.OK, MessageBoxImage.Error);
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
        var status = Label("", 12, Muted);
        var statusStyle = new Style(typeof(TextBlock));
        var emptyStatus = new Trigger { Property = TextBlock.TextProperty, Value = "" };
        emptyStatus.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed));
        statusStyle.Triggers.Add(emptyStatus);
        status.Style = statusStyle;
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        string? active = initialPeer ?? service.Profile.Messages.LastOrDefault(message => message.Unread)?.Conversation
            ?? service.Profile.Contacts.FirstOrDefault()?.Id
            ?? service.Profile.Groups.FirstOrDefault(group => group.State != ChatGroupState.Left)?.Conversation;
        var lastContacts = service.Profile.Contacts;
        bool changingNetwork = false;
        string? composerConversation = null, preparingFor = null;
        var textDrafts = new Dictionary<string, string>(StringComparer.Ordinal);
        var reading = new Dictionary<string,(int Limit,double Offset)>(StringComparer.Ordinal);
        var fileDrafts = new Dictionary<string, ChatAttachmentDraft>(StringComparer.Ordinal);
        var sendingTexts = new HashSet<string>(StringComparer.Ordinal);
        // File hashing can take seconds. Keep that submission separate from the next message.
        var outgoing = new Dictionary<string, (ChatAttachmentDraft Draft, string Caption, string? Error)>(StringComparer.Ordinal);
        var playback = new ChatVoicePlayback();
        ChatAttachment? requestedVoice = null;
        long voiceUntil = 0;
        int listenRevision = 0;
        var recordingClock = new Stopwatch();
        var recordingTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        VoiceRecorder? recorder = null;
        string? recordingFor = null;
        bool recordingBusy = false;
        int refreshQueued = 0, progressQueued = 0;
        bool showTransferProgress = false;
        var grid = new Grid { UseLayoutRounding = true };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(202) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var sidebar = Panel(MessengerDesign.Side, 0, new Thickness(10,12,10,10), MessengerDesign.Rule);
        sidebar.BorderThickness = new Thickness(0,0,1,0);
        grid.Children.Add(sidebar);
        var nav = new DockPanel();
        sidebar.Child = nav;

        var heading = new StackPanel { Margin = new Thickness(6,0,5,5) };
        var headingRow = new DockPanel();
        var newChatMenu = new ContextMenu();
        var newChat = Button(Glyph("\uE710", 16, Dark), null, Accent, new Thickness(0));
        newChat.Width = newChat.Height = 34;
        newChat.ToolTip = "Добавить контакт или группу";
        System.Windows.Automation.AutomationProperties.SetName(newChat, "Добавить контакт или группу");
        void OpenAddMenu(Button source)
        {
            newChatMenu.PlacementTarget = source;
            newChatMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            newChatMenu.IsOpen = true;
        }
        newChat.Click+=(_,_)=>OpenAddMenu(newChat);
        newChatMenu.Closed+=(_,_)=>newChatMenu.PlacementTarget=null;
        var add = new MenuItem { Header = "Ввести код друга…" };
        var groupButton = new MenuItem { Header = "Создать группу…" };
        newChatMenu.Items.Add(add);
        newChatMenu.Items.Add(groupButton);
        DockPanel.SetDock(newChat, Dock.Right);
        headingRow.Children.Add(newChat);
        headingRow.Children.Add(Label("Беседы", 22, Text, true));
        heading.Children.Add(headingRow);
        var station = Label("", 12, Muted);
        station.TextTrimming = TextTrimming.CharacterEllipsis;
        station.Margin = new Thickness(7, 0, 0, 0);
        var stationLight = Panel(Muted,4);
        stationLight.Width=stationLight.Height=7;
        stationLight.VerticalAlignment=VerticalAlignment.Center;
        if (TransportWindow.Available && !preview && window is not TransportWindow)
        {
            var directLine = new DockPanel();
            var linkIcon = Glyph("\uE71B", 15, Accent);
            linkIcon.Margin = new Thickness(0, 0, 8, 0);
            directLine.Children.Add(linkIcon);
            directLine.Children.Add(Label("Сети", 12.5, Accent, true));
            var direct = Button(directLine, OpenGroupNetwork, Chrome(ThemeTone.Selected, "#784B6084"));
            direct.Height = 34;
            System.Windows.Automation.AutomationProperties.SetName(direct, "Сети");
            direct.ToolTip = "Подключить друга через Orbit";
            direct.Margin = new Thickness(0, 9, 0, 0);
            heading.Children.Add(direct);
        }
        DockPanel.SetDock(heading, Dock.Top);
        nav.Children.Add(heading);

        var actions = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        nav.Children.Add(actions);
        actions.Children.Add(new Border { Height=1, Background=MessengerDesign.Rule, Margin=new Thickness(3,0,3,10) });
        var controls = new DockPanel { Margin=new Thickness(3,0,0,0) };
        actions.Children.Add(controls);
        var shortcuts = new ContextMenu();
        var optionsButton = MessengerDesign.ActionButton("\uE712", "Параметры чатов", () => shortcuts.IsOpen = true);
        shortcuts.PlacementTarget = optionsButton;
        DockPanel.SetDock(optionsButton, Dock.Right);
        controls.Children.Add(optionsButton);
        var toggle = MessengerDesign.ActionButton("\uE839","Включить LAN",null,34);
        DockPanel.SetDock(toggle, Dock.Right);
        controls.Children.Add(toggle);
        var selfAvatar = new Border();
        var camera = Panel(Chrome(ThemeTone.Control, "#25364B"), 9, stroke: MessengerDesign.Rule);
        camera.Width = camera.Height = 18;
        camera.HorizontalAlignment = HorizontalAlignment.Right;
        camera.VerticalAlignment = VerticalAlignment.Bottom;
        camera.Child = Glyph("\uE722", 10, Text);
        var photoButton = Button(new Grid { Width = 41, Height = 40, Children = { selfAvatar, camera } },
            () => EditChatAvatar(window), Brushes.Transparent, new Thickness(0));
        Describe(photoButton, "Фото профиля");
        photoButton.Margin = new Thickness(0,0,6,0);
        controls.Children.Add(photoButton);
        var myName = Label("",14,Text,true);
        myName.TextTrimming = TextTrimming.CharacterEllipsis;
        controls.Children.Add(new StackPanel { VerticalAlignment=VerticalAlignment.Center, Children={
            myName, new DockPanel { Margin=new Thickness(0,1,0,0), Children={stationLight,station} }
        } });
        var inboxHost = window as TransportWindow;
        void Coordinator()
        {
            if (inboxHost == null) return;
            var was = service.ActiveCoordinator;
            ContactSettings.Configure(inboxHost,service);
            if (was != service.ActiveCoordinator)
                status.Text = service.ActiveCoordinator==null ? "Сервер координации отключён." :
                    "Сервер проверен. Для личного чата обменяйтесь кодами в меню +.";
        }
        var copy = new MenuItem { Header = "Копировать мой код" };
        copy.Click += async (_, _) =>
        {
            try
            {
                if (inboxHost != null && service.SetupCoordinator is { } setup)
                {
                    status.Text = "Проверяем координатор из установщика…";
                    var setting = await inboxHost.CheckContactServer(service,setup,token);
                    if (service.SetupCoordinator == setup && !token.IsCancellationRequested)
                        service.SaveCoordinator(setting);
                }
                if (!service.LanListening && service.ActiveCoordinator == null && inboxHost != null &&
                    !ContactSettings.Configure(inboxHost,service)) return;
                string code = await service.UnifiedCode(token);
                if (!token.IsCancellationRequested) { Clipboard.SetText(code); status.Text = service.ActiveCoordinator == null ? "Код для локальной сети скопирован." : "Код скопирован. Передайте его другу и введите его код в меню +."; }
            }
            catch (Exception ex) when (ChatError(ex) || ex is System.Runtime.InteropServices.ExternalException)
            { status.Text = ex.Message; }
        };
        newChatMenu.Items.Insert(0,copy);
        var findNearby = new MenuItem { Header = "Контакты рядом" };
        findNearby.Click += (_, _) => OpenNearby(service, window);
        newChatMenu.Items.Insert(2,findNearby);
        newChatMenu.Items.Insert(3,new Separator());
        if (inboxHost != null)
        {
            AddMenu(shortcuts, "Координация…", Coordinator);
            AddMenu(newChatMenu, "Координация…", Coordinator);
            var lanCode = new MenuItem { Header = "Копировать только код LAN" };
            newChatMenu.Opened += (_,_) => lanCode.Visibility = service.LanListening &&
                (service.ActiveCoordinator != null || service.SetupCoordinator != null) ? Visibility.Visible : Visibility.Collapsed;
            lanCode.Click += async (_,_) =>
            {
                try
                {
                    var value = await service.ContactCodeWithVpn(token);
                    if (!token.IsCancellationRequested) { Clipboard.SetText(value); status.Text = "Код локальной сети скопирован."; }
                }
                catch (Exception ex) when (ChatError(ex) || ex is System.Runtime.InteropServices.ExternalException)
                { status.Text = ex.Message; }
            };
            newChatMenu.Items.Insert(1,lanCode);
            var networks = new MenuItem { Header = "Подключить друга через Orbit…" };
            networks.Click += (_,_) => inboxHost.PresentNetwork();
            newChatMenu.Items.Add(networks);
        }
        newChat.ToolTip = "Добавить друга по коду, найти рядом или создать группу";
        var voiceOverlay = new MenuItem();
        shortcuts.Opened += (_, _) => voiceOverlay.Header = OverlayActionTitle;
        voiceOverlay.Click += (_, _) => LocalCallBrowser.ToggleOverlay();
        shortcuts.Items.Add(voiceOverlay);
        AddMenu(shortcuts, "Настройки голоса", OpenVoiceSettings);
        if (inboxHost != null) AddMenu(shortcuts, "Аккаунт MCP…", inboxHost.OpenMcpAccount);
        AddMenu(shortcuts, "Фото профиля…", () => EditChatAvatar(window));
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


        var conversation = Panel(Chrome(ThemeTone.Window,"#161421"), 0);
        Grid.SetColumn(conversation, 1);
        grid.Children.Add(conversation);
        var body = new DockPanel();
        conversation.Child = body;
        var top = new DockPanel { Margin = new Thickness(17,12,13,12) };
        DockPanel.SetDock(top, Dock.Top);
        body.Children.Add(top);
        var divider = new Border { Background = MessengerDesign.Rule, Height = 1 };
        DockPanel.SetDock(divider, Dock.Top);
        body.Children.Add(divider);
        bool compact = forceSinglePane.IsChecked;
        bool showConversation = initialPeer is not null;
        var back = Button(Glyph("\uE72B", 15, Accent), null, Chrome(ThemeTone.Control, "#50476285"));
        back.ToolTip = "К списку чатов";
        System.Windows.Automation.AutomationProperties.SetName(back, "К списку чатов");
        back.Padding = new Thickness(0);
        back.Width = back.Height = 34;
        back.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(back, Dock.Left);
        top.Children.Add(back);
        var headerAvatar = new Border();
        DockPanel.SetDock(headerAvatar, Dock.Left);
        top.Children.Add(headerAvatar);
        var title = Label("Беседы", 18, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;


        var footer = new StackPanel { Margin = new Thickness(14,0,14,13) };
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(footer);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(2, 0, 0, 5);
        footer.Children.Add(status);
        var groupActions = new ContextMenu();
        var groupOptions = MessengerDesign.ActionButton("\uE712","Действия с группой",null);
        groupOptions.Click += (_,_) =>
        {
            var friend = service.Profile.Contacts.FirstOrDefault(c => c.Id == active);
            var menu = friend == null ? groupActions : ContactActions(friend);
            if (menu.Items.Count == 0) return;
            menu.PlacementTarget = groupOptions;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        };
        groupOptions.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(groupOptions, Dock.Right);
        top.Children.Add(groupOptions);
        var searchThread = MessengerDesign.ActionButton("\uE721","Поиск в беседе",null);
        searchThread.ToolTip = "Поиск в беседе  ·  Ctrl+Shift+F";
        DockPanel.SetDock(searchThread, Dock.Right);
        top.Children.Add(searchThread);
        var callCaption = Label("Позвонить", 12.5, Accent, true);
        callCaption.Margin = new Thickness(7, 0, 0, 0);
        var call = Button(new StackPanel { Orientation=Orientation.Horizontal,
            Children={Glyph("\uE717",16,Accent),callCaption} }, null,
            Chrome(ThemeTone.Selected,"#554E557F"), new Thickness(10,0,10,0));
        call.Name = "ChatCall";
        call.Height = 36;
        call.Margin = new Thickness(5,0,3,0);
        ToolTipService.SetShowOnDisabled(call,true);
        top.SizeChanged += (_, e) =>
        {
            callCaption.Visibility = e.NewSize.Width >= 500 ? Visibility.Visible : Visibility.Collapsed;
            headerAvatar.Visibility = e.NewSize.Width >= 350 ? Visibility.Visible : Visibility.Collapsed;
        };

        DockPanel.SetDock(call, Dock.Right);
        top.Children.Add(call);
        string? joiningConversation=null;
        var callWatch = new ChatGroupCallWatch(service, window.Dispatcher);
        // Search sits above the call strip and stays reachable while scrolling.
        var searchHost = new Border();
        DockPanel.SetDock(searchHost, Dock.Top);
        body.Children.Add(searchHost);
        var callStrip = Panel(Chrome(ThemeTone.Selected,"#484B6084"), 16, new Thickness(12,9,10,9));
        callStrip.Name = "GroupCallStatus";
        callStrip.Margin = new Thickness(14,10,14,0);
        callStrip.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(callStrip, Dock.Top);
        body.Children.Add(callStrip);
        var callLine = new DockPanel();
        callStrip.Child = callLine;
        var joinLabel = Label("", 12, Dark, true);
        var joinIcon = Glyph("\uE717", 14, Dark);
        joinIcon.Margin = new Thickness(0,0,7,0);
        var joinCall = Button(new StackPanel {Orientation=Orientation.Horizontal, Children={joinIcon,joinLabel}},
            null, Accent, new Thickness(13, 9, 13, 9));
        joinCall.Name = "GroupCallJoin";
        joinCall.VerticalAlignment = VerticalAlignment.Center;
        joinCall.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(joinCall, Dock.Right);
        callLine.Children.Add(joinCall);
        var attendees = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0) };
        callLine.Children.Add(attendees);
        var callHeading = Label("", 13, Accent, true);
        var attendeeNames = Label("", 12, Text);
        callHeading.TextTrimming = attendeeNames.TextTrimming = TextTrimming.CharacterEllipsis;
        attendeeNames.Margin = new Thickness(0, 2, 0, 0);
        var liveDot = Panel(Chrome(ThemeTone.Data, "#61D8AF"),4);
        liveDot.Width = liveDot.Height = 7;
        liveDot.Margin = new Thickness(0,1,7,0);
        var callTitle = new DockPanel { Children={liveDot,callHeading} };
        callLine.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { callTitle, attendeeNames } });
        callStrip.SizeChanged += (_, e) =>
        {
            attendees.Visibility = e.NewSize.Width >= 445 ? Visibility.Visible : Visibility.Collapsed;
            joinIcon.Visibility = e.NewSize.Width >= 350 ? Visibility.Visible : Visibility.Collapsed;
        };
        var members = Panel(MessengerDesign.Side, 0, new Thickness(12,17,12,10), MessengerDesign.Rule);
        members.Visibility = Visibility.Collapsed;
        members.BorderThickness = new Thickness(1,0,0,0);
        var roster = new StackPanel();
        members.Child = ChatScroll(roster);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        Grid.SetColumn(members, 2);
        grid.Children.Add(members);
        bool showMembers = false;
        var membersButton = MessengerDesign.ActionButton("\uE716","Участники группы",null);
        Describe(membersButton,"Участники группы");
        membersButton.Width = membersButton.Height = 36;
        DockPanel.SetDock(membersButton, Dock.Right);
        top.Children.Add(membersButton);
        var chatIdentity = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        chatIdentity.Children.Add(title);
        var chatDetail = Label("", 12.5, Muted);
        chatDetail.TextTrimming = TextTrimming.CharacterEllipsis;
        chatDetail.Margin = new Thickness(0, 1, 0, 0);
        chatIdentity.Children.Add(chatDetail);
        var networkLabel = Panel(Chrome(ThemeTone.Selected,"#554E557F"),9,new Thickness(7,2,8,2));
        networkLabel.Name = "ChatOrbitNetwork";
        networkLabel.HorizontalAlignment = HorizontalAlignment.Left;
        networkLabel.Margin = new Thickness(0,2,0,0);
        networkLabel.Visibility = Visibility.Collapsed;
        var pathIcon = Glyph("\uE968",12,Accent);
        pathIcon.Margin = new Thickness(0,0,5,0);
        var pathName = Label("Orbit Network",11.5,Accent,true);
        pathName.TextTrimming = TextTrimming.CharacterEllipsis;
        networkLabel.Child = new DockPanel { Children={pathIcon,pathName} };
        networkLabel.ToolTip = "Orbit Network · Сообщения, звонки и файлы через Orbit без VPN.";
        chatIdentity.Children.Add(networkLabel);
        top.Children.Add(chatIdentity);
        var invitation = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        footer.Children.Add(invitation);
        var blockedNotice = Label("Контакт заблокирован", 12, Muted);
        blockedNotice.Margin = new Thickness(2, 0, 0, 6);
        footer.Children.Add(blockedNotice);
        var draftCard = Panel(Chrome(ThemeTone.Inset, "#9A172339"), 15,
            new Thickness(9, 6, 7, 6), Chrome(ThemeTone.Edge, "#424F6483"));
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
        var attach = Button(Glyph("\uE723", 17, Accent), null, Brushes.Transparent, new Thickness(0));
        attach.Width = attach.Height = 36;
        attach.Margin = new Thickness(0, 0, 6, 0);
        attach.ToolTip = "Прикрепить файл";
        System.Windows.Automation.AutomationProperties.SetName(attach, "Прикрепить файл");
        var microphone = Glyph("\uE720", 17, Accent);
        var record = Button(microphone, null, Brushes.Transparent, new Thickness(0));
        record.Width = record.Height = 36;
        var send = Button(Glyph("\uE724", 16, Dark), null, Accent, new Thickness(0));
        send.Width = send.Height = 38;
        send.Margin = new Thickness(4, 0, 0, 0);
        send.ToolTip = "Отправить  ·  Enter";
        System.Windows.Automation.AutomationProperties.SetName(send, "Отправить сообщение");
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(5, 0, 0, 0) };
        var face = MessengerDesign.ActionButton("\uE899","Эмодзи",null);
        trailing.Children.Add(face);
        trailing.Children.Add(record);
        trailing.Children.Add(send);
        var inputSurface = Input(out var input, "Сообщение", Accent, "", attach, trailing);
        inputSurface.Height = double.NaN;
        inputSurface.MinHeight = 54;
        inputSurface.CornerRadius = new CornerRadius(22);
        inputSurface.Padding = new Thickness(6);
        inputSurface.Margin = new Thickness(0,6,0,0);
        input.AcceptsReturn = true;
        input.TextWrapping = TextWrapping.Wrap;
        input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        input.MinLines = 1;
        input.MaxLines = 5;
        input.MaxHeight = 110;
        input.ToolTip = "Enter — отправить, Shift+Enter — новая строка";
        MessengerDesign.Emojis(face,input);
        input.Name = "ChatMessageInput";
        send.Name = "ChatSend";
        input.MaxLength = LocalMessenger.MessageLimit;
        footer.Children.Add(inputSurface);

        var messages = new StackPanel { Margin = new Thickness(16,7,15,3) };
        var transcript = ChatScroll(messages);
        bool ShowingChats() => grid.IsVisible && window.WindowState != WindowState.Minimized;
        var photoPreviews = new ChatPhotoPreviews(transcript, token, ShowingChats);
        var scene = new Grid { ClipToBounds=true };
        var paper = new Border { Background=MessengerDesign.Wallpaper(), IsHitTestVisible=false };
        scene.Children.Add(paper);
        scene.Children.Add(transcript);
        var jump = MessengerDesign.ActionButton("\uE74B","К последнему сообщению",transcript.ScrollToBottom,40);
        jump.Background = Chrome(ThemeTone.Popup,"#FF2A304A");
        jump.HorizontalAlignment = HorizontalAlignment.Right;
        jump.VerticalAlignment = VerticalAlignment.Bottom;
        jump.Margin = new Thickness(0,0,18,8);
        jump.Visibility = Visibility.Collapsed;
        scene.Children.Add(jump);
        body.Children.Add(scene);
        ChatMessage[]? drawn = null;
        ChatAttachment[] drawnFiles = Array.Empty<ChatAttachment>();
        var transferMeters = new System.Collections.Generic.Dictionary<Guid, (ChatAttachment File, ProgressBar Bar, TextBlock Caption)>();
        ChatMessage[] drawnUnread = Array.Empty<ChatMessage>();
        bool readQueued = false, markingRead = false;
        string? drawnPeer = null;
        ChatDirectory.Hit? highlighted = null;
        int historyLimit = 100;
        ChatDirectory? directory = null;
        ChatThreadSearch? lookup = null;
        lookup = new ChatThreadSearch(() => service.Profile, () => active, SelectResult, token);
        searchHost.Child = lookup.View;
        void OpenSearch()
        {
            if (active == null || !conversation.IsVisible) return;
            if (showMembers && Grid.GetColumn(members) == Grid.GetColumn(conversation))
            {
                showMembers = false;
                LayoutChat();
            }
            lookup.Open();
        }
        searchThread.Click += (_,_) => { if (lookup.Visible) lookup.Close(); else OpenSearch(); };
        directory = new ChatDirectory(nav, Accent, SelectResult, token);
        directory.Drafts = textDrafts;
        StackPanel StartHere(bool narrow) => LocalChatAppearance.Start(
            inboxHost != null ? inboxHost.PresentNetwork : null, AddContact, Nearby,service.LanListening,narrow);
        async void Nearby()
        {
            if (changingNetwork || token.IsCancellationRequested) return;
            if (!service.LanListening) await SetLan(true);
            if (!token.IsCancellationRequested && service.LanListening && grid.IsVisible && active==null)
                OpenNearby(service,window);
        }
        directory.Welcome = () => StartHere(true);
        if (inboxHost != null)
        {
            directory.OrbitRows = inboxHost.ThreadRows;
            inboxHost.OpenContact = Select;
            inboxHost.ChatListChanged += RefreshInbox;
            inboxHost.LayoutInbox = showList =>
            {
                if (showList) showConversation = false;
                if (inboxHost.RemoteSelected)
                {
                    lookup.Close(false);
                    playback.Stop();
                    if (recorder != null) _ = FinishRecording(keep:true);
                }
                LayoutChat();
            };
            window.Closed += (_,_) => { inboxHost.ChatListChanged -= RefreshInbox; inboxHost.LayoutInbox = null; inboxHost.OpenContact = null; };
        }
        void RefreshInbox()
        {
            if (!token.IsCancellationRequested) Render(fromEvent: true);
        }

        void WatchAvatar()
        {
            string lan = "", room = "";
            if (!token.IsCancellationRequested && grid.IsVisible && window.WindowState != WindowState.Minimized)
            {
                if (inboxHost?.SelectedThread is { } thread)
                    room = ChatAvatars.RoomKey(thread) ?? "";
                else if (conversation.IsVisible && active is { Length: 64 } peer && !service.IsBlocked(peer))
                {
                    if (service.ChatRouteKind(peer) == LocalMessenger.PathKind.Network)
                        room = ChatAvatars.RoomKey(inboxHost?.ThreadRows().FirstOrDefault(t =>
                            t.Online && t.LocalContact == peer && t.Key.StartsWith("orbit/room/",StringComparison.Ordinal))?.Key) ?? "";
                    if (room.Length == 0) lan = "lan:" + peer;
                }
            }
            RequestChatAvatar(lan);
            inboxHost?.RequestRoomAvatar(room);
        }

        void LayoutChat()
        {
            bool listOnly = compact && (!showConversation || active is null);
            bool remote = inboxHost?.RemoteSelected == true;
            bool panelVisible = !remote && showMembers && membersButton.Visibility == Visibility.Visible && !listOnly;
            bool overlay = panelVisible && grid.ActualWidth < (compact ? 640 : 910);
            members.Visibility = panelVisible ? Visibility.Visible : Visibility.Collapsed;
            grid.ColumnDefinitions[2].Width = new GridLength(panelVisible && !overlay ? 226 : 0);
            Grid.SetColumn(members, overlay ? compact ? 0 : 1 : 2);
            members.Background = overlay ? Chrome(ThemeTone.Popup, "#FF172339") : MessengerDesign.Side;
            members.Margin = new Thickness(0,overlay ? 64 : 0,0,0);
            membersButton.Background = panelVisible ? Chrome(ThemeTone.Selected,"#554E557F") : Brushes.Transparent;
            sidebar.Visibility = compact && (remote || !listOnly) ? Visibility.Collapsed : Visibility.Visible;
            directory!.Compact = compact;
            directory.ListOnly = listOnly;
            conversation.Visibility = remote || listOnly ? Visibility.Collapsed : Visibility.Visible;
            back.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            grid.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) :
                new GridLength(Math.Clamp(grid.ActualWidth * .285, 250, 342));
            grid.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(conversation, compact ? 0 : 1);
            var statusHost = listOnly ? actions : footer;
            if (status.Parent is Panel current && current != statusHost)
            {
                current.Children.Remove(status);
                statusHost.Children.Insert(0, status);
            }
            if (remote) inboxHost!.LayoutThread(compact ? 0 : grid.ColumnDefinitions[0].Width.Value + grid.Margin.Left);
            else if (!listOnly) QueueMarkRead();
            WatchAvatar();
        }

        void ShowChats()
        {
            lookup.Close(false);
            playback.Stop();
            _ = FinishRecording(keep: true);
            showConversation = false;
            LayoutChat();
            directory!.FocusList();
        }

        void UpdateLayoutMode()
        {
            bool next = forceSinglePane.IsChecked || grid.ActualWidth is > 0 and < 650;
            if (next && !compact && conversation.IsKeyboardFocusWithin) showConversation = true;
            compact = next;
            LayoutChat();
        }

        back.Click += (_, _) => ShowChats();
        membersButton.Click += (_, _) => { showMembers = !showMembers; LayoutChat(); };
        grid.SizeChanged += (_, e) => { if (e.WidthChanged) UpdateLayoutMode(); };
        forceSinglePane.Click += (_, _) =>
        {
            settings.ChatSinglePane = forceSinglePane.IsChecked;
            Save();
            UpdateLayoutMode();
        };
        window.KeyDown += (_, e) =>
        {
            if (!grid.IsVisible) return;
            if (e.Key == Key.F && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) &&
                active != null && conversation.IsVisible)
            {
                e.Handled = true;
                OpenSearch();
                return;
            }
            if (e.Key == Key.Escape && lookup.Visible) { lookup.Close(); e.Handled = true; return; }
            if (e.Key == Key.Escape && members.IsVisible) { showMembers = false; LayoutChat(); e.Handled = true; return; }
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
                CancelListen();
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
            face.IsEnabled = input.IsEnabled = CanCompose(active);
            attach.IsEnabled = CanAttach(active);
            record.IsEnabled = !recordingBusy && (recording ? recorder is not null : CanAttach(active) && recordingFor is null);
            microphone.Text = recording ? "\uE71A" : "\uE720";
            microphone.Foreground = recording ? Chrome(ThemeTone.Danger, "#FFC1C7") : Accent;
            Describe(record, recording ? "Остановить запись" : "Записать голосовое сообщение");
            send.ToolTip = draft is null || submitted.Draft is not null ? "Отправить  ·  Enter" : "Отправить вложение";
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
            CancelListen();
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

        // A click is a short-lived request to hear one specific authenticated
        // attachment. Do not retain it across navigation, focus loss or calls.
        void CancelListen()
        {
            requestedVoice = null;
            ++listenRevision;
        }

        bool MayListen(ChatAttachment item) => !token.IsCancellationRequested && window.IsActive &&
            window.WindowState != WindowState.Minimized && conversation.IsVisible &&
            active == item.Conversation && recordingFor is null && DisplayedCall.Session == Guid.Empty;

        void OnCallChange()
        {
            if (DisplayedCall.Session != Guid.Empty) CancelListen();
        }

        void PlayWhenReady(ChatAttachment[] rows)
        {
            if (requestedVoice is not { } offer) return;
            var row = rows.FirstOrDefault(x => x.Id == offer.Id && x.Peer == offer.Peer && x.Voice &&
                !x.Outgoing && x.Digest == offer.Digest && x.Conversation == offer.Conversation);
            if (row is null || !MayListen(row) || Environment.TickCount64 > voiceUntil) { CancelListen(); return; }
            if (row.Pending) return;
            requestedVoice = null;
            if (row is not { State: ChatFileState.Complete, Path: { } path }) return;
            int request = listenRevision;
            _ = ToggleVoice(row.BatchId ?? row.Id, () => VoiceClip.ReadFile(path),
                () => request == listenRevision && MayListen(row));
        }

        async Task ToggleVoice(object key, Func<VoiceClip> load, Func<bool>? stillWanted = null)
        {
            if (stillWanted is null) CancelListen();
            string? id = active;
            if (recordingFor is not null) return;
            try { await playback.Toggle(key, load, token, stillWanted); }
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
                else
                {
                    CancelListen();
                    playback.ToggleAudio(key, file.Path!, () => status.Text = "Не удалось воспроизвести аудиофайл.");
                }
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
            if (service.UseRoomMedia(id) && inboxHost?.OpenContactMedia(id)==true) return;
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
            var card = LocalChatAppearance.Bubble(first.Outgoing, attachment: true);
            card.MinWidth = 190;
            var contents = new StackPanel();
            var summary = new DockPanel();
            var emblem = Panel(Chrome(ThemeTone.Control, "#80476285"), 11, new Thickness(9));
            bool audio = first.IsAudio;
            emblem.Child = Glyph(first.Photo ? "\uEB9F" : first.Voice || audio ? "\uE720" : "\uE8A5", 15, Accent);
            emblem.Margin = new Thickness(0, 0, 9, 0);
            emblem.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(emblem, Dock.Left);
            summary.Children.Add(emblem);
            var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            summary.Children.Add(details);
            contents.Children.Add(summary);
            var name = Label(first.Photo ? "Фото" : first.Voice ? VoiceClip.Title : first.Name, 13.5, Text, true);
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
            var actions = first.Caption is { Length: > 0 } caption
                ? LocalChatAppearance.MessageMenu(caption, reason => status.Text = reason) : new ContextMenu();
            if (actions.Items.Count != 0) actions.Items.Add(new Separator());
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
                    controls.Children.Add(Button(Label(file.Voice ? "Загрузить и слушать" :
                        file.CachedMedia ? "Загрузить" : canListen ? "Сохранить…" : "Принять…",
                        11, canListen ? Text : Dark, true), async () =>
                    {
                        try
                        {
                            if (file.CachedMedia)
                            {
                                if (file.Voice)
                                {
                                    CancelListen();
                                    if (MayListen(file))
                                    {
                                        playback.Stop();
                                        requestedVoice = file;
                                        voiceUntil = Environment.TickCount64 + 15000;
                                    }
                                }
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
                        catch (Exception ex) when (ChatError(ex))
                        {
                            if (requestedVoice == file) CancelListen();
                            if (!token.IsCancellationRequested) status.Text = ex.Message;
                        }
                    }, canListen ? Chrome(ThemeTone.Control, "#50476285") : Accent));
                }
                controls.Children.Add(Button(Label(!file.Outgoing && file.State == ChatFileState.Offered ? "Отклонить" : "Отменить",
                    11, Text), async () =>
                {
                    if (requestedVoice?.Id == file.Id) CancelListen();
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
            if (retry==null && service.UseRoomMedia(id) && !NetworkCoordination.ValidText(draft.Trim()))
            {
                status.Text = "Для отправки на телефон через Orbit введите текст до 1000 знаков.";
                return;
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
                    directory!.RefreshDraft(id);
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
                members.IsVisible && Grid.GetColumn(members) == Grid.GetColumn(conversation) ||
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

        call.Click += async (_,_) => await OpenCall(false);
        joinCall.Click += async (_,_) => await OpenCall(true);
        async Task OpenCall(bool join)
        {
            if (active is not { } conversationId || joiningConversation!=null) return;
            if (!join && service.UseRoomMedia(conversationId) && inboxHost?.OpenContactMedia(conversationId)==true) return;
            bool Current()=>!token.IsCancellationRequested && active==conversationId && conversation.IsVisible;
            void Problem(string reason)
            {
                if (!Current()) return;
                status.Text=reason;
                if (join) callWatch.RefreshSoon();
            }
            // Never turn a delayed join gesture into a fresh call, or a dial
            // gesture into accepting an incoming invitation.
            if (join && (joinCall.Tag is not Guid session || session!=callWatch.Roster?.Session))
            { Problem("Обновляем список участников звонка. Повторите вход.");return; }
            Guid? displayed = join ? (Guid?)joinCall.Tag : null;
            if (!CanCallFromWidget(conversationId))
            {
                Problem(!service.Listening ? "Нет соединения. Проверьте «Сети» или включите LAN." : "Сначала завершите другой звонок.");
                return;
            }
            if (call.Tag is not CallButtonState state || state!=(ChatWidgetCall(conversationId)?.Buttons ?? default))
            { Problem("Состояние звонка изменилось. Нажмите ещё раз."); Render(); return; }
            joiningConversation=conversationId;
            string waiting=join ? "Проверяем, кто сейчас в этом звонке…" : "Проверяем связь…";
            status.Text=waiting;
            Render();
            try
            {
                if (ChatWidgetCall(conversationId) is { } current)
                {
                    if (!join || current.SessionId == displayed) await CallFromWidget(conversationId, state);
                    else Problem("Звонок изменился. Обновляем состав группы.");
                }
                else await CallContactAsync(conversationId, Current, searchToken:token,
                    joinSession:displayed,joinError:Problem);
            }
            finally
            {
                joiningConversation=null;
                if (!token.IsCancellationRequested)
                {
                    if (status.Text==waiting) status.Text="";
                    Render();
                }
            }
        }
        ContextMenu ContactActions(ChatContact friend)
        {
            bool friendBlocked = service.IsBlocked(friend.Id);
            var options = new ContextMenu();
            if (!friendBlocked && inboxHost != null && service.Profile.DirectPins.Any(pin => pin.Id == friend.Id))
            {
                if (inboxHost.UsingContact(friend.Id))
                    AddMenu(options, "Завершить прямое подключение", () => { inboxHost.CloseContact(); status.Text = "Отключено."; });
                else if (service.DirectPin(friend.Id) != null)
                    AddMenu(options, "Подключить напрямую", () =>
                    {
                        _ = inboxHost.ConnectContact(service,friend.Id,false,() => active == friend.Id,t => status.Text=t,token);
                    });
                AddMenu(options, "Забыть привязку к координатору", () =>
                {
                    if (inboxHost.UsingContact(friend.Id)) inboxHost.CloseContact();
                    try { service.ForgetDirect(friend.Id); status.Text = "Привязка удалена. Переписка сохранена."; }
                    catch (Exception ex) when (ChatError(ex)) { status.Text = ex.Message; }
                });
            }
            if (!friendBlocked && inboxHost != null && service.UseRoomMedia(friend.Id))
                AddMenu(options, "Звонки и файлы через Orbit", () => inboxHost.OpenContactMedia(friend.Id));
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
        }

        void Render(bool fromEvent = false)
        {
            inboxHost?.CheckContactAccess(service);
            if (recordingFor is { } recording && !CanCompose(recording)) _ = FinishRecording(keep: false);
            // WatchChatPresence requests a fresh render on return. Keep access
            // checks live while hidden, but skip rebuilding the entire transcript.
            if (fromEvent && !ShowingChats()) return;
            var profile = service.Profile;
            bool namesChanged = false;
            if (!ReferenceEquals(profile.Contacts, lastContacts))
            {
                var previous = lastContacts.ToDictionary(item => item.Id, StringComparer.Ordinal);
                namesChanged = lastContacts.Length != profile.Contacts.Length || profile.Contacts.Any(item =>
                    !previous.TryGetValue(item.Id, out var old) || old.DisplayName != item.DisplayName);
                var renamed = profile.Contacts.Where(item => previous.TryGetValue(item.Id, out var old) &&
                    old.Name != item.Name).ToArray();
                if (renamed.Length == 1)
                    status.Text = $"Новое имя профиля · {previous[renamed[0].Id].Name} → {renamed[0].Name}";
                else if (renamed.Length > 1)
                    status.Text = "Обновлены имена профилей · " + renamed.Length;
                lastContacts = profile.Contacts;
            }
            var contact = profile.Contacts.FirstOrDefault(item => item.Id == active);
            var group = profile.Groups.FirstOrDefault(item => item.Conversation == active && item.State != ChatGroupState.Left);
            active = contact?.Id ?? group?.Conversation;
            if (active == null) lookup!.Close(false);
            string networkStatus = service.LanListening ? "в локальной сети" : service.Listening ? "Orbit Network" :
                profile.Enabled ? "ожидание сети" : "нет соединения";
            station.Text = networkStatus;
            if (selfAvatar.Child == null || myName.Text != profile.Name)
            {
                myName.Text = profile.Name;
                myName.ToolTip = profile.Name;
                var self = LocalChatAppearance.Avatar(profile.Name,false,false,37,ChatAvatars.Self);
                self.Margin = new Thickness(0,0,3,3);
                selfAvatar.Child = self;
            }
            stationLight.Background=service.Listening ? Chrome(ThemeTone.Data,"#61D8AF") : Muted;
            station.ToolTip=station.Text;
            var toggleCaption = profile.Enabled ? "Отключить LAN" : "Включить LAN";
            System.Windows.Automation.AutomationProperties.SetName(toggle,toggleCaption);
            toggle.Background = profile.Enabled ? Chrome(ThemeTone.Selected,"#554E557F") : Brushes.Transparent;
            toggle.ToolTip = toggleCaption + ". Локальные сообщения и звонки. VPN управляется в «Сетях».";
            toggle.IsEnabled = !changingNetwork;
            copy.IsEnabled = service.LanListening || inboxHost != null;
            copy.Header = service.ActiveCoordinator == null && service.SetupCoordinator == null && service.LanListening ? "Копировать мой код · LAN" : "Копировать мой код";
            findNearby.IsEnabled = service.LanListening;
            blockedMenu.IsEnabled = profile.BlockedContacts.Length != 0;
            bool blocked = contact is not null && service.IsBlocked(contact.Id);
            blockedNotice.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
            call.Visibility = contact is not null || group is { State: ChatGroupState.Joined }
                ? Visibility.Visible : Visibility.Collapsed;
            call.IsEnabled = service.Listening && !blocked && joiningConversation==null;
            string callLabel = group is null ? "Начать голосовой звонок" : "Начать групповой звонок или присоединиться";
            var displayedCall = active==null ? null : ChatWidgetCall(active);
            call.Tag = displayedCall?.Buttons ?? default(CallButtonState);
            callCaption.Text = joiningConversation!=null && joiningConversation==active ? "Вызов…" : ChatWidgetCallLabel(displayedCall);
            call.ToolTip = !service.Listening ? "Проверьте соединение в «Сетях» или включите LAN." :
                blocked ? "Контакт заблокирован" : displayedCall==null ? callLabel : callCaption.Text;
            System.Windows.Automation.AutomationProperties.SetName(call, displayedCall==null ? callLabel : callCaption.Text);
            title.Text = contact?.DisplayName ?? group?.Name ?? "Беседы";
            bool connected = contact != null && !blocked && service.Listening && service.Online(contact.Id);
            inputSurface.Visibility = active == null ? Visibility.Collapsed : Visibility.Visible;
            var identity = (title.Text, Group: group != null, Online: connected, Id: contact?.Id,
                Linked: ChatAvatars.LinkedKey(profile, contact?.Id, inboxHost?.ThreadRows()));
            if (!Equals(headerAvatar.Tag, identity))
            {
                headerAvatar.Tag = identity;
                headerAvatar.Child = active == null ? null :
                    LocalChatAppearance.Avatar(title.Text, identity.Group, identity.Online, 40,
                        "lan:" + identity.Id, identity.Linked);
            }
            top.Visibility = divider.Visibility = active == null ? Visibility.Collapsed : Visibility.Visible;
            var path = connected ? service.ChatRouteKind(contact!.Id) : LocalMessenger.PathKind.Unknown;
            networkLabel.Visibility = path == LocalMessenger.PathKind.Network ? Visibility.Visible : Visibility.Collapsed;
            chatDetail.Text = group != null ? "Группа · " + LocalChatAppearance.MemberCount(group.Members.Length) :
                contact == null || path == LocalMessenger.PathKind.Network ? "" : blocked ? "Заблокирован" : connected ? LocalMessenger.PathLabel(path) :
                "Не в сети";
            if (!blocked && contact != null && !connected && inboxHost?.UsingContact(contact.Id) == true)
                chatDetail.Text = inboxHost.DirectMobile == contact.Id ? "На связи · через интернет" : "Прямая связь · подключение…";
            chatDetail.Foreground = connected ? Accent : Muted;
            title.ToolTip = title.Text;
            chatDetail.ToolTip = chatDetail.Text;
            chatDetail.Visibility = chatDetail.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            membersButton.Visibility = group is { State: ChatGroupState.Joined } ? Visibility.Visible : Visibility.Collapsed;
            groupOptions.Visibility = contact != null ? Visibility.Visible : membersButton.Visibility;
            Describe(groupOptions, contact != null ? "Действия с контактом" : "Действия с группой");
            callWatch.Watch(!preview && conversation.IsVisible && window.WindowState != WindowState.Minimized ? group : null);
            var live = callWatch.Roster;
            joinCall.Tag = live?.Session;
            callStrip.Visibility = live != null ? Visibility.Visible : Visibility.Collapsed;
            if (group is { State: ChatGroupState.Joined })
            {
                bool InCall(string id) => live?.Members.Contains(id) == true;
                var ids = group.Members.Select(id => (Id:id, Name:id == service.Id ? profile.Name :
                    profile.Contacts.FirstOrDefault(c=>c.Id == id)?.DisplayName ?? id[..Math.Min(id.Length,8)],
                    Online:service.Listening && (id == service.Id || service.Online(id)), Owner:id == group.Owner,
                    State:InCall(id) ? id == service.Id ? "Вы в звонке" : "В звонке" :
                    id == service.Id ? "Вы" : service.Online(id) ? service.ChatPath(id) :
                    profile.Contacts.Any(c=>c.Id==id) ? "Не в сети" : "Нет контакта")).ToArray();
                if (live != null)
                {
                    call.Visibility = Visibility.Collapsed;
                    var inRoom = ids.Where(person => InCall(person.Id)).ToArray();
                    var talk = ChatWidgetCall(group.Conversation);
                    var label = talk?.CallPhase switch
                    {
                        "ringing" => "Входящий звонок",
                        "connecting" when inRoom.Length == 1 => "Ждём участников",
                        "connecting" => "Подключаемся",
                        "reconnecting" => "Восстанавливаем связь",
                        "connected" => "Вы в звонке",
                        _ => "Идёт звонок"
                    };
                    callHeading.Text = label + " · " + LocalChatAppearance.MemberCount(inRoom.Length);
                    attendeeNames.Text = string.Join(", ", inRoom.Select(person => person.Id == service.Id ? "Вы" : person.Name));
                    callLine.ToolTip = callHeading.Text + Environment.NewLine + attendeeNames.Text;
                    System.Windows.Automation.AutomationProperties.SetName(callStrip, callLine.ToolTip.ToString());
                    joinLabel.Text = joiningConversation==group.Conversation ? "Входим…" :
                        talk == null ? "Войти" : ChatWidgetCallLabel(talk);
                    joinCall.IsEnabled = joiningConversation==null;
                    Describe(joinCall,joinLabel.Text + " · " + group.Name);
                    if (attendees.Tag is not (string, string)[] last || !last.SequenceEqual(inRoom.Select(person => (person.Id,person.Name))))
                    {
                        attendees.Tag = inRoom.Select(person => (person.Id,person.Name)).ToArray();
                        attendees.Children.Clear();
                        foreach (var person in inRoom.Take(3))
                        {
                            var avatar = LocalChatAppearance.Avatar(person.Name, false, false, 30,
                                person.Id == service.Id ? ChatAvatars.Self : "lan:" + person.Id,
                                ChatAvatars.LinkedKey(profile, person.Id, null));
                            avatar.Margin = new Thickness(attendees.Children.Count == 0 ? 0 : -7, 0, 0, 0);
                            attendees.Children.Add(avatar);
                        }
                    }
                }
                if (roster.Tag is not (string Id,string Name,bool Online,bool Owner,string State)[] old || !old.SequenceEqual(ids))
                {
                    roster.Tag = ids;
                    roster.Children.Clear();
                    var head = new DockPanel { Margin = new Thickness(3,1,2,12) };
                    var closeMembers = Button(Glyph("\uE711",12,Muted),()=>{showMembers=false;LayoutChat();},
                        Brushes.Transparent, new Thickness(7));
                    closeMembers.Margin = new Thickness(3,0,0,0);
                    Describe(closeMembers, "Закрыть список участников");
                    DockPanel.SetDock(closeMembers,Dock.Right);
                    head.Children.Add(closeMembers);
                    var countPlate = Panel(OrbitGlass.Surface(true),10,new Thickness(8,2,8,2));
                    countPlate.Child=Label(ids.Length.ToString(),12,Accent,true);
                    DockPanel.SetDock(countPlate,Dock.Right);
                    head.Children.Add(countPlate);
                    head.Children.Add(Label("Участники",16, Text, true));
                    roster.Children.Add(head);
                    if (ids.Any(member=>member.State == "Нет контакта"))
                    {
                        var hint = Label("Для звонка подтвердите связь с участниками через «Сети» или добавьте их по коду.",12,Muted);
                        hint.TextWrapping=TextWrapping.Wrap;
                        hint.Margin=new Thickness(4,0,4,8);
                        roster.Children.Add(hint);
                    }
                    bool hadOnline=ids.Any(member=>member.Online);
                    bool divided=false;
                    foreach (var member in ids.OrderByDescending(row=>InCall(row.Id)).ThenByDescending(row=>row.Online).ThenBy(row=>row.Name))
                    {
                        if (!member.Online && hadOnline && !divided)
                        {
                            roster.Children.Add(new Border { Background=Line, Height=1, Opacity=.65, Margin=new Thickness(4,6,4,7) });
                            divided=true;
                        }
                        var line = new DockPanel { Margin = new Thickness(6,6,5,6), ToolTip=member.Name };
                        line.Children.Add(LocalChatAppearance.Avatar(member.Name,false,member.Online,36,
                            member.Id == service.Id ? ChatAvatars.Self : "lan:" + member.Id,
                            ChatAvatars.LinkedKey(profile, member.Id, null)));
                        var nameLabel = Label(member.Name,14,Text,true);
                        nameLabel.TextTrimming = TextTrimming.CharacterEllipsis;
                        var role = member.State;
                        var roleLabel=Label(member.Owner ? role+" · Создатель" : role,11.5,member.Owner || InCall(member.Id) ? Accent : Muted);
                        roleLabel.TextTrimming=TextTrimming.CharacterEllipsis;
                        line.Children.Add(new StackPanel { VerticalAlignment=VerticalAlignment.Center, Children={nameLabel,roleLabel} });
                        Brush fill = InCall(member.Id) ? Chrome(ThemeTone.Selected,"#554E557F") : Brushes.Transparent;
                        if (member.Id != service.Id && profile.Contacts.Any(c => c.Id == member.Id))
                        {
                            var chat = Button(line, () => Select(member.Id), fill, new Thickness(0));
                            chat.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                            Describe(chat, "Написать · " + member.Name);
                            chat.Margin = new Thickness(0,0,0,3);
                            roster.Children.Add(chat);
                        }
                        else
                        {
                            var memberCard = Panel(fill,14);
                            memberCard.Child = line;
                            memberCard.Margin = new Thickness(0,0,0,3);
                            roster.Children.Add(memberCard);
                        }
                    }
                }
            }
            groupActions.Items.Clear();
            invitation.Children.Clear();
            if (TransportWindow.Available && contact!=null && !blocked && !connected)
            {
                var bridge=Button(Label("Друг в другой сети? Подключить через Orbit",12,Accent,true),OpenGroupNetwork);
                bridge.ToolTip="Для общения через интернет обменяйтесь приглашением и ответом. VPN для этого не нужен.";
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
            directory!.Refresh(service, profile, inboxHost?.SelectedThread ?? active, ContactActions);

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
            if (fileChanged) PlayWhenReady(files);
            bool peerChanged = drawnPeer != active;
            if (peerChanged && OrbitPalette.MotionEnabled && scene.IsVisible)
                scene.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(
                    .55,1,TimeSpan.FromMilliseconds(135)) { FillBehavior=System.Windows.Media.Animation.FillBehavior.Stop });
            drawn = conversationRows;
            drawnPeer = active;
            if (peerChanged || fileChanged || earlier is null || group != null && namesChanged ||
                active == null && !Equals(messages.Tag,service.LanListening) || earlier.Length != conversationRows.Length ||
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
                messages.Tag = service.LanListening;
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
                DateTime? lastDay = null;
                void AddDay(DateTimeOffset stamp)
                {
                    var day = stamp.ToLocalTime().Date;
                    if (lastDay == day) return;
                    messages.Children.Add(LocalChatAppearance.Day(day));
                    lastDay = day;
                }
                int nextFile = 0;
                void AddFiles(DateTimeOffset through)
                {
                    while (nextFile < fileCards.Length && fileCards[nextFile][0].Stamp <= through)
                    {
                        var batch = fileCards[nextFile++];
                        AddDay(batch[0].Stamp);
                        var card = FileCard(batch);
                        card.Tag = (true, batch[0].BatchId ?? batch[0].Id);
                        messages.Children.Add(card);
                    }
                }
                bool empty = conversationRows.Length == 0 && fileCards.Length == 0;
                paper.Visibility = active == null ? Visibility.Collapsed : Visibility.Visible;
                messages.VerticalAlignment = empty ? VerticalAlignment.Center : VerticalAlignment.Stretch;
                if (empty)
                {
                    if (active == null)
                        messages.Children.Add(StartHere(false));
                    else
                        messages.Children.Add(LocalChatAppearance.Empty(group == null ? "\uE8BD" : "\uE716", "Здесь пока тихо",
                            "Здесь появятся ваши сообщения, фотографии и файлы."));
                }
                static bool SameAuthor(ChatMessage previous, ChatMessage current) =>
                    previous.Outgoing == current.Outgoing && (current.Outgoing || previous.Peer == current.Peer) &&
                    previous.Stamp.LocalDateTime.Date == current.Stamp.LocalDateTime.Date &&
                    (current.Stamp - previous.Stamp).TotalMinutes is >= 0 and <= 4;
                for (int i=0; i<conversationRows.Length; ++i)
                {
                    var message = conversationRows[i];
                    int fileBefore = nextFile;
                    AddFiles(message.Stamp);
                    AddDay(message.Stamp);
                    bool chained = i>0 && fileBefore == nextFile && SameAuthor(conversationRows[i-1],message);
                    bool continues = i+1<conversationRows.Length && SameAuthor(message,conversationRows[i+1]) &&
                        (nextFile >= fileCards.Length || fileCards[nextFile][0].Stamp > conversationRows[i+1].Stamp);
                    var bubble = LocalChatAppearance.Bubble(message.Outgoing);
                    double spacing = continues ? 3 : 9;
                    bubble.Margin = message.Outgoing ? new Thickness(24,0,0,spacing)
                        : new Thickness(continues && message.GroupId.HasValue ? 39 : 0,0,24,spacing);
                    bubble.CornerRadius = message.Outgoing ? new CornerRadius(17,chained ? 6 : 17,6,17)
                        : new CornerRadius(chained ? 6 : 17,17,17,6);
                    var lines = new StackPanel();
                    string? senderName=null;
                    if (message.GroupId.HasValue && !message.Outgoing)
                    {
                        senderName=profile.Contacts.FirstOrDefault(peer => peer.Id == message.Peer)?.DisplayName
                            ?? message.Peer[..Math.Min(8, message.Peer.Length)];
                        if (!chained)
                        {
                            var sender=Label(senderName,12.5,LocalChatAppearance.SenderInk(senderName),true);
                            sender.TextTrimming=TextTrimming.CharacterEllipsis;
                            sender.Margin=new Thickness(0,0,0,2);
                            lines.Children.Add(sender);
                        }
                    }
                    string? query = highlighted is { File: false } hitText && hitText.Id == message.Id
                        ? hitText.Query : null;
                    var paragraph = MessengerDesign.Paragraph(message.Text, query, lines);
                    var deliveryRow = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
                    var time = Label(message.Stamp.ToLocalTime().ToString("HH:mm"), 11, Muted);
                    deliveryRow.Children.Add(time);
                    lines.Children.Add(new ChatTextLine(paragraph,deliveryRow));
                    var actions = LocalChatAppearance.MessageMenu(message.Text, reason => status.Text = reason);
                    var quote = new MenuItem { Header="Цитировать" };
                    quote.Click += (_,_) =>
                    {
                        if (message.Conversation != active || !input.IsEnabled) return;
                        var prefix = MessengerDesign.Quote(message.Text);
                        if (prefix.Length + input.Text.Length > input.MaxLength)
                        {
                            status.Text = "Цитата не помещается. Сократите текст сообщения.";
                            return;
                        }
                        input.Select(0,0);
                        input.SelectedText = prefix;
                        input.CaretIndex = input.Text.Length;
                        input.Focus();
                    };
                    actions.Opened += (_,_) => quote.IsEnabled = message.Conversation == active && input.IsEnabled;
                    actions.Items.Add(quote);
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
                        if (message.Delivered && !message.Waiting && !message.Cancelled)
                            deliveryRow.Children.Add(LocalChatAppearance.Receipt());
                        else
                        {
                            var state = Label(delivery, 11, message.Waiting ? Accent : Muted);
                            state.Margin = new Thickness(7, 0, 0, 0);
                            deliveryRow.Children.Add(state);
                        }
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
                    actions.Items.Add(new Separator());
                    actions.Items.Add(DeleteHistoryItem(() => service.DeleteMessage(message), message.Waiting));
                    bubble.ContextMenu = actions;
                    bubble.Tag = (false, message.Id);
                    bubble.Child = lines;
                    messages.Children.Add(senderName==null || continues ? bubble : LocalChatAppearance.WithSender(bubble,senderName));
                }
                AddFiles(DateTimeOffset.MaxValue);
                if (highlighted is { } match && messages.Children.OfType<Border>().FirstOrDefault(element =>
                    element.Tag is ValueTuple<bool, Guid> target && target == (match.File, match.Id)) is { } matchCard)
                {
                    matchCard.Name = "ChatSearchMatch";
                    matchCard.BorderBrush = Accent;
                    matchCard.BorderThickness = new Thickness(1);
                }
                if (peerChanged && active != null && highlighted == null && reading.TryGetValue(active, out var saved))
                    transcript.ScrollToVerticalOffset(saved.Offset);
                else if (followLatest) transcript.ScrollToBottom();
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
            if (!service.Listening) { status.Text = "Для приглашения подключитесь к другу в Orbit или включите LAN."; return; }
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
            if (inboxHost != null)
            {
                if (id.StartsWith("orbit/", StringComparison.Ordinal)) { inboxHost.SelectThread(id); return; }
                if (result == null && inboxHost.ShowDirectMobile(id)) return;
                if (inboxHost.RemoteSelected) inboxHost.PresentLocal(grid,false);
            }
            if (id != active)
            {
                lookup!.Close(false);
                if (active != null && !AtLatest()) reading[active] = (historyLimit,transcript.VerticalOffset);
                else if (active != null) reading.Remove(active);
                historyLimit = reading.TryGetValue(id,out var prior) ? prior.Limit : 100;
                showMembers = false;
            }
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
            if (result == null && inboxHost != null && service.DirectPin(id) != null)
                _ = inboxHost.ConnectContact(service,id,true,() => active == id,t => status.Text = t,token);
            if (input.IsEnabled && !lookup!.Visible) input.Focus();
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
            if (lookup?.Visible != true) Probe();
        }

        selectChat = Select;
        void Event()
        {
            if (Interlocked.Exchange(ref refreshQueued, 1) != 0 || window.Dispatcher.HasShutdownStarted) return;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Interlocked.Exchange(ref refreshQueued, 0);
                RefreshInbox();
            });
        }
        void Progress()
        {
            if (!Volatile.Read(ref showTransferProgress) || window.Dispatcher.HasShutdownStarted ||
                Interlocked.Exchange(ref progressQueued, 1) != 0) return;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                Interlocked.Exchange(ref progressQueued, 0);
                if (!token.IsCancellationRequested && ShowingChats()) UpdateTransfers();
            });
        }
        service.Changed += Event;
        callWatch.Updated += Event;
        conversation.IsVisibleChanged += (_, _) =>
        {
            if (!conversation.IsVisible) { CancelListen(); callWatch.Watch(null); }
            else Event();
        };
        service.TransferProgressChanged += Progress;
        var presence = new ChatPresenceView(current => ChatPresenceTargets(current, active), Event);
        void WatchPresence()
        {
            bool visible = !token.IsCancellationRequested && ShowingChats();
            Volatile.Write(ref showTransferProgress, visible);
            WatchChatPresence(presence, visible);
            if (visible) photoPreviews.Refresh();
            WatchAvatar();
        }
        grid.IsVisibleChanged += (_, _) =>
        {
            if (token.IsCancellationRequested) return;
            WatchPresence();
            if (grid.IsVisible) QueueMarkRead();
            else { playback.Stop(); _ = FinishRecording(keep: true); }
        };
        window.Activated += (_, _) => QueueMarkRead();
        window.Deactivated += (_, _) => CancelListen();
        CallControlsChanged += OnCallChange;
        transcript.ScrollChanged += (_, e) =>
        {
            if (e.ViewportHeightChange < 0 && e.ExtentHeightChange == 0 &&
                transcript.ScrollableHeight - transcript.VerticalOffset + e.ViewportHeightChange < 2)
                transcript.ScrollToBottom();
            jump.Visibility = transcript.ScrollableHeight - transcript.VerticalOffset > 80
                ? Visibility.Visible : Visibility.Collapsed;
            QueueMarkRead();
            photoPreviews.Refresh();
        };
        window.IsVisibleChanged += (_, _) => WatchPresence();
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized)
            {
                callWatch.Watch(null);
                playback.Stop();
                _ = FinishRecording(keep: true);
            }
            WatchPresence();
            QueueMarkRead();
        };
        window.Closed += (_, _) =>
        {
            CallControlsChanged -= OnCallChange;
            callWatch.Dispose();
            lifetime.Cancel();
            Volatile.Write(ref showTransferProgress, false);
            RequestChatAvatar("");
            inboxHost?.RequestRoomAvatar("");
            recordingTimer.Stop();
            _ = FinishRecording(keep: false);
            playback.Dispose();
            WatchChatPresence(presence, false);
            service.Changed -= Event;
            service.TransferProgressChanged -= Progress;
            lifetime.Dispose();
        };

        toggle.Click += async (_, _) => await SetLan(!service.Profile.Enabled);
        async Task SetLan(bool enable)
        {
            if (changingNetwork || token.IsCancellationRequested) return;
            changingNetwork = true;
            Render();
            try
            {
                await Task.Run(() => service.Enable(enable));
                if (token.IsCancellationRequested) return;
                status.Text = "";
                if (enable) Probe();
            }
            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
            finally { changingNetwork = false; if (!token.IsCancellationRequested) Render(); }
        }
        groupButton.Click += async (_, _) =>
        {
            try
            {
                if (ChooseNewChatGroup(service,service.Profile.Contacts.Where(item => !service.IsBlocked(item.Id)).ToArray()) is not { } chosen) return;
                var group = await Task.Run(() => service.CreateGroup(chosen.Name, chosen.Members));
                if (token.IsCancellationRequested) return;
                Select(group.Conversation);
                await Invite(group);
            }
            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
        };
        add.Click += (_, _) => AddContact();
        async void AddContact()
        {
            if (EditText("Добавить друга", "Код контакта или приглашение Orbit", "", 30001, multiline:true) is not { } code ||
                token.IsCancellationRequested) return;
            if (OrbitJoinCode.Parse(code) is { } other)
            {
                if (inboxHost != null) inboxHost.PrefillCode(other.Value);
                else status.Text = "Откройте «Сети» в Orbit и выберите «Ввести код».";
                return;
            }
            try
            {
                var contact = code.Trim().StartsWith(ContactCard.Prefix,StringComparison.Ordinal) && inboxHost != null
                    ? ContactSettings.Confirm(inboxHost,service,ContactCard.Parse(code))
                    : await Task.Run(() => service.AddContact(code));
                if (contact == null || token.IsCancellationRequested) return;
                Select(contact.Id);
                status.Text = "Обменяйтесь кодами и откройте беседу на обоих устройствах.";
            }
            catch (Exception ex) when (ChatError(ex)) { if (!token.IsCancellationRequested) status.Text = ex.Message; }
        }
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
            if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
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
