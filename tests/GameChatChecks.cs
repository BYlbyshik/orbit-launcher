using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Orbit;

// These helpers compile in the temporary integration project only.
sealed partial class LocalCall
{
    internal int ConnectedForTest => links.Values.Count(link => link.Phase == Phase.Connected);
    internal async Task CheckAudioState()
    {
        var core = browser!.View.CoreWebView2;
        Console.WriteLine(await core.ExecuteScriptAsync("({state:context?.state,local:localTrack()?.readyState,mic:!!microphone,peers:peers.size,muted,packets:window.orbitDetail})"));
    }
    internal async Task<int> InboundAudioForTest()
    {
        var core = browser!.View.CoreWebView2;
        await core.ExecuteScriptAsync("window.checkOrbitPackets()");
        for (int i = 0; i < 50; i++)
        {
            await Task.Delay(20);
            if (int.TryParse(await core.ExecuteScriptAsync("window.orbitPackets"), out int count)) return count;
        }
        throw new TimeoutException("No inbound audio statistics");
    }
}

sealed partial class OrbitSession
{
    async Task<LocalMessenger> TestChatClient(string name)
    {
        using var created = ChatIdentity.Create();
        byte[] bytes = created.Export(X509ContentType.Pfx);
        X509Certificate2 certificate;
        try { certificate = new(bytes, (string?)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        var service = new LocalMessenger(Path.GetFullPath(name), certificate, () => new[] { IPAddress.Loopback }, 0);
        service.Rename(name);
        chatLoading = Task.FromResult(service);
        await GetLocalChat();
        otherDock = true;
        service.Enable(true);
        return service;
    }

    internal async Task CheckGameChat(bool testViewer)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(testViewer ? 360 : 90));
        using var second = new OrbitSession(app, preview: false, desktopPreview: true);
        using var third = new OrbitSession(app, preview: false, desktopPreview: true);
        var a = await TestChatClient("Саша");
        var b = await second.TestChatClient("Мира");
        var c = await third.TestChatClient("Никита");
        foreach (var service in new[] { a, b, c })
            foreach (var peer in new[] { a, b, c }.Where(item => item != service)) service.AddContact(peer.ContactCode());
        var room = a.CreateGroup("Полярная станция", new[] { b.Id, c.Id });
        AssertChat(await a.InviteGroup(room.Id, limit.Token) == 2, "group pairing");
        b.DecideGroup(room.Id, true);
        c.DecideGroup(room.Id, true);
        using var phone = mobileHost = new MobileHost(MobileFolder, IPAddress.Loopback,
            DispatchMobileLaunch, port: 0, dispatchCall: DispatchMobileCall, dispatchVoice: DispatchMobileVoice);
        string? cover = File.Exists("fixture-cover.png") ? Path.GetFullPath("fixture-cover.png") : null;
        GameConsoleWindow StartPanel()
        {
            var console = CreateGameConsole(0);
            console.Present();
            console.SetEntries(new[] { new GameConsoleEntry("fixture", "Перигей", "Подготовка к экспедиции",
                GameConsoleKind.Steam, new Item("Перигей", "steam://rungameid/9999917", cover)) });
            console.CheckForeground(true);
            console.OpenChatForCheck();
            console.UpdateLayout();
            return console;
        }
        async Task Wait(Func<bool> ready, string checkpoint, int seconds = 12)
        {
            long until = Environment.TickCount64 + seconds * 1000;
            while (!ready())
            {
                if (Environment.TickCount64 > until)
                    throw new TimeoutException(checkpoint + " / " + string.Join(" / ", new[] { this, second, third }
                        .Select(session => session.localCall?.CallPhase + ":" + session.localCall?.ConnectedForTest)));
                await Task.Delay(35, limit.Token);
            }
        }
        async Task<bool> Send(LocalMessenger from, string text) => await from.SendGroup(room.Id, text, limit.Token);
        AssertChat(await b.Send(a.Id, "Возьмёшь карту?", limit.Token), "personal message");
        for (int n = 0; n < 16; n++)
            AssertChat(await Send(n % 2 == 0 ? b : c, "Отметка маршрута " + (n + 1)), "route");
        AssertChat(await Send(b, "Собираемся у обсерватории. Кто уже в игре?"), "group message");
        AssertChat(await Send(c, "Я на северном склоне, до станции минуты две."), "group response");
        var panel = StartPanel();
        await Wait(() => panel.ConsoleChatList.Items.Count == 3, "participants");
        await panel.OpenThreadForTest(b.Id);
        panel.ThreadInput.Text = "Черновик для Миры";
        GameConsoleWindow.PressChat(panel.BackFromChat);
        await panel.OpenThreadForTest(room.Conversation);
        AssertChat(panel.ThreadInput.Text == "" && panel.ThreadEarlier.IsVisible, "leaked draft or paging");
        await Wait(() => a.Profile.Messages.Any(m => m.GroupId == room.Id && !m.Unread), "painted rows acknowledged");
        AssertChat(a.Profile.Messages.Any(m => m.GroupId == room.Id && m.Unread), "acknowledged invisible rows");
        GameConsoleWindow.PressChat(panel.ThreadEarlier);
        await Wait(() => panel.ThreadItems.Children.Count == 18, "older messages");
        GameConsoleWindow.PressChat(panel.BackFromChat);
        await panel.OpenThreadForTest(b.Id);
        AssertChat(panel.ThreadInput.Text == "Черновик для Миры", "lost stored draft");
        panel.ThreadInput.Text = "Карта со мной.";
        GameConsoleWindow.PressChat(panel.SendThreadReply);
        GameConsoleWindow.PressChat(panel.BackFromChat);
        await panel.OpenThreadForTest(room.Conversation);
        await Wait(() => b.Profile.Messages.Any(row => row.Text == "Карта со мной." && row.Conversation == a.Id), "personal reply");
        AssertChat(!c.Profile.Messages.Any(row => row.Text == "Карта со мной."), "private message in group");
        panel.ThreadInput.Text = "Уже в игре. Поднимусь на крышу.";
        GameConsoleWindow.PressChat(panel.SendThreadReply);
        await Wait(() => c.Profile.Messages.Any(row => row.Text.StartsWith("Уже в игре")) && panel.ThreadInput.Text == "", "group reply");
        GameConsoleWindow.PressChat((Button)panel.ThreadReplies.Children[2]);
        AssertChat(panel.ThreadInput.Text == "В голос?" && a.Profile.Messages.All(m => m.Text != "В голос?"), "automatic reply sent");
        GameConsoleWindow.PressChat(panel.SendThreadReply);
        await Wait(() => b.Profile.Messages.Count(m => m.Text == "В голос?") == 1 && panel.ThreadInput.Text == "", "suggested reply");
        panel.CheckForeground(false);
        AssertChat(await Send(b, "Да, давайте!"), "hidden message");
        await Task.Delay(480);
        AssertChat(a.Profile.Messages.Single(m => m.Text == "Да, давайте!").Unread && !panel.ThreadActiveForTest, "background read");
        panel.CheckForeground(true);
        await Wait(() => a.Profile.Messages.Any(m => m.Text == "Да, давайте!" && !m.Unread), "foreground read");
        Console.WriteLine("Thread: real loopback personal/group replies, read viewport, history, drafts, controller preset and game pause passed.");
        var shared = Path.GetFullPath("route.txt");
        File.WriteAllText(shared, "Synthetic waypoint");
        await c.OfferFile(a.Id, shared, limit.Token);
        await Wait(() => a.Profile.Attachments.Any(x => !x.Outgoing && x.State == ChatFileState.Offered), "file offer");
        Console.WriteLine("Voice: starting a three-person group from the game panel.");
        GameConsoleWindow.PressChat(panel.CallFromThread);
        await Wait(() => second.localCall?.Ringing == true && third.localCall?.Ringing == true, "incoming calls");
        await Task.WhenAll(second.localCall!.Answer(), third.localCall!.Answer());
        await Wait(() => new[] { this, second, third }.All(p => p.localCall?.ConnectedForTest == 2), "group media", 30);
        var active = localCall!;
        await Task.Delay(650);
        var packets = await active.InboundAudioForTest();
        for (int i = 0; i < 15 && packets == 0; i++)
        {
            await Task.Delay(250);
            packets = await active.InboundAudioForTest();
        }
        Console.WriteLine($"Audio {packets}, panel {panel.IsChatPanelActive}, call {panel.ConsoleCallFrame.IsVisible}, chat {panel.ThreadPanel.IsVisible}, peers {active.ConnectedForTest}.");
        if (packets == 0) await active.CheckAudioState();
        AssertChat(packets > 0 && panel.ConsoleCallFrame.IsVisible && panel.ThreadPanel.IsVisible, "audio or active controller");
        if (testViewer)
        {
            try { await active.CheckViewer(phone, second.localCall!, third.localCall!, limit.Token); }
            finally
            {
                active.Shutdown();
                second.localCall?.Shutdown();
                third.localCall?.Shutdown();
                panel.Close();
            }
            return;
        }
        GameConsoleWindow.PressChat(panel.MuteConsoleCallButton);
        await Wait(() => active.MicMuted && MobileCallSnapshot()?.Muted == true, "mute in console");
        await panel.CaptureThreadForTest();
        await panel.TestControllerReply();
        await CheckIslandOnGame(panel, () => active.MicMuted);
        AssertChat(await Send(c, "У входа. Можете спускаться."), "new message during call");
        await Wait(() => panel.ThreadShows("У входа. Можете спускаться."), "update during call");
        panel.ThreadInput.Text = "Спускаемся!";
        GameConsoleWindow.PressChat(panel.SendThreadReply);
        await Wait(() => new[] { b,c }.All(p => p.Profile.Messages.Count(m => m.Text == "Спускаемся!") == 1),
            "message during running group call");
        AssertChat(localCall == active && active.ConnectedForTest == 2 && active.MicMuted, "reply broke call");
        panel.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        AssertChat(gameConsole is null && localCall == active && active.ConnectedForTest == 2, "closing console disconnected group");
        var command = new MobileCallCommand("call-mute", active.SessionId, null, false);
        var blocked = await DispatchMobileCall(phone, command, () => false, limit.Token);
        AssertChat(blocked.State == "denied" && active.MicMuted, "unpermitted mobile action");
        var accepted = await DispatchMobileCall(phone, command, () => true, limit.Token);
        AssertChat(accepted.State == "accepted", "phone command rejected");
        await Wait(() => !active.MicMuted, "unmute after return to desktop");
        panel = StartPanel();
        await panel.OpenThreadForTest(room.Conversation);
        await Task.Delay(480);
        int after = await active.InboundAudioForTest();
        AssertChat(localCall == active && panel.ConsoleCallFrame.IsVisible && after > packets &&
            second.localCall?.ConnectedForTest == 2 && third.localCall?.ConnectedForTest == 2, "group media continuity");
        Console.WriteLine($"Voice: three WebView2 peers, group mute, desktop return, mobile permission, restore, minimum received packets {packets} -> {after} passed.");
        GameConsoleWindow.PressChat(panel.EndConsoleCallButton);
        await Wait(() => localCall is null && second.localCall?.ConnectedForTest == 1 && third.localCall?.ConnectedForTest == 1,
            "leave without ending other peers");
        second.localCall!.Shutdown();
        third.localCall!.Shutdown();
        GameConsoleWindow.PressChat(panel.BackFromChat);
        await panel.OpenThreadForTest(c.Id);
        AssertChat(a.Profile.Attachments.All(x => x.State == ChatFileState.Offered), "file accepted merely by reading");
        await third.CallContactAsync(a.Id, background: true);
        await Wait(() => localCall?.Ringing == true && panel.AnswerConsoleCallButton.IsVisible, "incoming while reading");
        panel.FixtureForeground = new System.Windows.Interop.WindowInteropHelper(panel).Handle;
        var ringing = await panel.CheckIslandShortcut();
        AssertChat(ringing.Answer.IsVisible && !ringing.Mic.IsVisible && !ringing.Switch.IsVisible, "ringing actions");
        await ringing.CaptureForCheck("island-incoming");
        GameConsoleWindow.PressChat(ringing.Answer);
        await Wait(() => localCall?.ConnectedForTest == 1 && third.localCall?.ConnectedForTest == 1, "personal call", 20);
        AssertChat(panel.ThreadPanel.IsVisible && panel.WindowState == WindowState.Normal, "left game panel on answer");
        AssertChat((await DispatchMobileCall(phone, command with { Kind = "call-end" }, () => true, limit.Token)).State == "changed",
            "late group control ended personal call");
        GameConsoleWindow.PressChat(ringing.End);
        AssertChat(localCall is not null, "single press ended call");
        GameConsoleWindow.PressChat(ringing.End);
        await Wait(() => localCall is null && third.localCall is null, "end personal call");
        AssertChat(!ringing.CallActions.IsVisible, "stale call actions");
        GameConsoleWindow.PressChat(ringing.Dismiss);
        // Exercise the same photo packet used by a paired phone, without reading any personal files.
        var photo = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 85 };
        var pixels = cover is null
            ? System.Windows.Media.Imaging.BitmapSource.Create(80, 60, 96, 96, System.Windows.Media.PixelFormats.Bgr24,
                null, new byte[80 * 60 * 3], 80 * 3)
            : new System.Windows.Media.Imaging.BitmapImage(new Uri(cover));
        if (pixels.PixelWidth > 1000)
            pixels = new System.Windows.Media.Imaging.TransformedBitmap(pixels, new System.Windows.Media.ScaleTransform(
                1000d / pixels.PixelWidth, 1000d / pixels.PixelWidth));
        photo.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(pixels));
        using var buffer = new MemoryStream();
        photo.Save(buffer);
        byte[] image = buffer.ToArray();
        string stage = await c.StageChatMedia(image, ChatPhoto.Name, ChatCacheKind.Photo, limit.Token);
        c.QueueChatMedia(a.Id, stage, ChatPhoto.Name, image.Length, Convert.ToHexString(SHA256.HashData(image)),
            "Вид с перевала", ChatCacheKind.Photo, Guid.NewGuid());
        var pcm = System.Runtime.InteropServices.GCHandle.Alloc(new byte[VoiceClip.BytesPerSecond],
            System.Runtime.InteropServices.GCHandleType.Pinned);
        VoiceClip voice;
        try { voice = VoiceClip.FromRecording(pcm.AddrOfPinnedObject(), VoiceClip.BytesPerSecond); }
        finally { pcm.Free(); }
        await c.OfferVoiceClip(a.Id, voice, limit.Token, "План маршрута");
        await Wait(() => panel.MediaControl("Вид с перевала", "AcceptMedia") != null &&
            panel.MediaControl("План маршрута", "AcceptMedia") != null, "consent for image and voice");
        AssertChat(a.Profile.Attachments.All(x => x.State == ChatFileState.Offered && x.Path == null),
            "downloaded without consent");
        GameConsoleWindow.PressChat(panel.MediaControl("Вид с перевала", "AcceptMedia")!);
        await Wait(() => a.Profile.Attachments.Any(x => x.Photo && x.State == ChatFileState.Complete), "photo transfer", 16);
        await Wait(() => panel.MediaControl("Вид с перевала", "ThreadPhoto") != null, "photo row", 6);
        await Task.Delay(350);
        if (panel.MediaControl("Вид с перевала", "ThreadPhoto")?.Content is Image { Source: null } view)
            Console.WriteLine($"Photo: active {panel.IsChatPanelActive}, visible {view.IsVisible} loaded {view.IsLoaded} size {view.ActualWidth}x{view.ActualHeight} Y {view.TranslatePoint(new Point(), panel.ThreadScroll).Y} in {panel.ThreadScroll.ViewportHeight} / {panel.ThreadScroll.VerticalOffset}.");
        await Wait(() => panel.MediaControl("Вид с перевала", "ThreadPhoto")?.Content is Image { Source: not null },
            "accepted inline photo", 4);
        AssertChat(a.Profile.Attachments.Single(x => x.Voice).State == ChatFileState.Offered, "consent spread to voice");
        GameConsoleWindow.PressChat(panel.MediaControl("План маршрута", "AcceptMedia")!);
        await Wait(() => panel.MediaControl("План маршрута", "PlayMedia") != null, "explicit playback", 18);
        var recording = a.Profile.Attachments.Single(x => x.Voice);
        AssertChat(panel.PlaybackIdle(recording.Id) && File.ReadAllBytes(recording.Path!).SequenceEqual(voice.Wav) &&
            File.ReadAllBytes(a.Profile.Attachments.Single(x => x.Photo).Path!).SequenceEqual(image),
            "autoplay or media mismatch");
        await c.OfferVoiceClip(a.Id, voice, limit.Token, "Дубликат");
        await Wait(() => panel.MediaControl("Дубликат", "DeclineMedia") != null, "decline button");
        GameConsoleWindow.PressChat(panel.MediaControl("Дубликат", "DeclineMedia")!);
        await Wait(() => a.Profile.Attachments.Any(x => x.Caption == "Дубликат" && x.State == ChatFileState.Declined &&
            x.Path == null), "refused voice");
        Console.WriteLine("Media: separate consent, photo render, exact bytes, explicit playback and refusal passed.");
        a.Enable(false);
        panel.ThreadInput.Text = "Сообщение без сети";
        GameConsoleWindow.PressChat(panel.SendThreadReply);
        await Wait(() => panel.ThreadInput.Text.Length == 0 && a.Profile.Messages.Any(m => m.Waiting &&
            m.Text == "Сообщение без сети"), "offline queue");
        AssertChat(c.Profile.Messages.All(m => m.Text != "Сообщение без сети"), "sent while offline");
        a.Enable(true);
        await Wait(() => c.Profile.Messages.Count(m => m.Text == "Сообщение без сети") == 1 &&
            a.Profile.Messages.Any(m => m.Text == "Сообщение без сети" && m.Delivered), "resume queued delivery");
        a.SetContactBlocked(c.Id, true);
        await Wait(() => panel.ThreadInput.IsReadOnly && !panel.SendThreadReply.IsEnabled &&
            !panel.ReplyType.IsEnabled && !panel.CallFromThread.IsEnabled, "blocked contact actions");
        await panel.CheckIslandChoices();
        panel.Close();
        Console.WriteLine("In-call group messaging, offline queue, single delivery after reconnection and block passed.");
        Console.WriteLine("Personal incoming, explicit answer, consent for file, stale call controls and hangup passed.");
    }

    static void AssertChat(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Game chat: " + detail);
    }
}

sealed partial class GameConsoleWindow
{
    internal bool PlaybackIdle(Guid id) => threadPlayback is not null && !threadPlayback.Selected(id);
    internal Button? MediaControl(string text, string name)
    {
        var bubble = ThreadItems.Children.OfType<Border>().SingleOrDefault(item =>
            item.Tag is MobileChatMessage message && message.Text == text);
        if (bubble?.Child is not StackPanel stack) return null;
        return stack.Children.OfType<Button>().Concat(stack.Children.OfType<WrapPanel>()
            .SelectMany(actions => actions.Children.OfType<Button>())).FirstOrDefault(button => button.Name == name);
    }

    internal bool ThreadActiveForTest => IsChatPanelActive || readDelay.IsEnabled;
    internal static void PressChat(Button button)
    {
        if (!button.IsEnabled) throw new InvalidOperationException("disabled chat button: " + button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    internal async Task OpenThreadForTest(string id)
    {
        ConsoleChatList.SelectedItem = ConsoleChatList.Items.Cast<GameConsoleConversation>().Single(item => item.Id == id);
        PressChat(OpenConsoleChatButton);
        await GameConsoleChecks.Until(() => threadId == id && threadSnapshot != null && !readingThread);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    internal bool ThreadShows(string text) => shownReplies.Any(row => row.Text == text);

    internal async Task TestControllerReply()
    {
        controller.Stop();
        void Press(ushort key)
        {
            HandleController(key);
            HandleController(0);
        }
        HandleController(0);
        Press(0x8000);
        if (!ReplyKeyboardOpen) throw new InvalidOperationException("Y did not open reply keys.");
        Press(0x1000);
        Press(8);
        Press(0x1000);
        Press(0x0100);
        Press(0x1000);
        if (ThreadInput.Text != "йцw") throw new InvalidOperationException("Wrong keyboard text " + ThreadInput.Text);
        ThreadInput.Text += "🪐";
        ThreadInput.CaretIndex = ThreadInput.Text.Length;
        Press(0x4000);
        if (ThreadInput.Text != "йцw") throw new InvalidOperationException("Gamepad removed only half a character.");
        Press(0x0200);
        ThreadInput.Text = "Буду через минуту";
        ThreadInput.CaretIndex = ThreadInput.Text.Length;
        await CaptureQuick("chat-keys", 1280, 720);
        await CaptureQuick("chat-keys-small", 960, 600);
        Press(0x2000);
        if (ReplyKeyboardOpen || threadId is null || ThreadInput.Text != "Буду через минуту" ||
            sendingReplies.Count != 0) throw new InvalidOperationException("Keyboard back sent or lost draft.");
        ThreadInput.Clear();
        Console.WriteLine("Keyboard: D-pad, A/B/X/Y, Russian/English, emoji deletion and no implicit send passed.");
    }

    internal async Task CaptureThreadForTest()
    {
        await CaptureQuick("chat-1280", 1280, 720);
        await CaptureQuick("chat-compact", 960, 600);
        await CaptureQuick("chat-wide", 1600, 900);
        UpdateLayout();
    }
}
