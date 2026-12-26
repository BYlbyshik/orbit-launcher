using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Orbit;

// These helpers compile in the temporary integration project only.
static class AssistantSpeakerChecks
{
    internal static void Verify()
    {
        var id = Guid.NewGuid();
        var audio = Guid.NewGuid();
        var owner = new MobileDevice(Guid.NewGuid(), "Test", DateTimeOffset.UtcNow, false,
            CanControlCalls: true, CanUseCallAudio: true);
        var request = new MobileCallCommand("call-status", id, null, false, audio);
        var status = new MobileCallInfo(id, "connected", "Room", AudioRevision: audio, Speaker: "Mira");
        var bridge = status with { PhoneAudio = true, AudioDevice = owner.Id,
            Participants = new[] { new MobileCallParticipant("peer", "Mira") } };
        if (status.ForPhone(owner, request).Speaker != "Mira" ||
            bridge.ForPhone(owner, request) is not { Speaker: "Mira", Participants.Length: 1, AudioDevice: null })
            throw new Exception("Active speaker missing on permitted assistant");
        foreach (var other in new[] { owner with { CanControlCalls = false }, owner with { CanUseCallAudio = false },
            owner with { Id = Guid.NewGuid() } })
        {
            if (bridge.ForPhone(other, request) is not { Speaker: null, Participants: null })
                throw new Exception("Unexpected speaker or volume roster on another assistant");
        }
        foreach (var stale in new[] { request with { Kind = "call-mute" }, request with { CallId = Guid.Empty },
            request with { AudioRevision = null }, request with { AudioRevision = Guid.NewGuid() } })
        {
            if (status.ForPhone(owner, stale).Speaker != null) throw new Exception("Stale assistant speaker");
        }
        if ((status with { Phase = "reconnecting" }).ForPhone(owner, request).Speaker != null)
            throw new Exception("Speaker survived disconnection");
    }
}

sealed partial class MobileHost
{
    internal async Task CheckDialCancellation(LocalMessenger service, string peer, string room,
        Func<bool> idle, CancellationToken token)
    {
        static void Check(bool success, string stage)
        {
            if (!success) throw new InvalidOperationException("Assistant outgoing search: " + stage);
        }
        var id = Guid.NewGuid();
        var device = new MobileDevice(id, "Test controller", DateTimeOffset.UtcNow, false, CanControlCalls: true);
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (gate) devices = devices.Append(new SavedDevice(device, key)).ToArray();
        Task<Reply> Send(string kind, Guid call = default, string? target = null) =>
            HandleCall(new Command(1, kind, id, null, null, null, default, Guid.NewGuid(),
                CallId: call, Conversation: target), key, token);
        var stale = Guid.NewGuid();
        try
        {
            foreach (var target in new[] { peer, room })
            {
                var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                service.HoldDialLookup = async lookup =>
                {
                    entered.TrySetResult(lookup);
                    await release.Task.WaitAsync(token);
                    // The group lookup can also complete successfully after a cancellation.
                    if (target == peer) lookup.ThrowIfCancellationRequested();
                };
                try
                {
                    var initial = await Send("call-start", target: target);
                    Check(initial is { State: "accepted", Call: { Searching: true, Phase: "dialing", Id: not null } }, "missing cancellable ID");
                    var search = initial.Call!.Id!.Value;
                    var lookup = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
                    Check(search != Guid.Empty && search != stale && lookup.CanBeCanceled, "invalid ticket or search token");
                    Check((await Send("call-status")).Call?.Id == search, "status lost the search");
                    Check((await Send("call-end", stale)).State == "changed" && !lookup.IsCancellationRequested,
                        "late cancellation interrupted the next search");
                    if (target == peer)
                    {
                        Check(await Send("call-end", search) is { State: "accepted", Call: null }, "manual cancel");
                    }
                    else
                    {
                        SetCallPermission(id, false);
                        Check((await Send("call-end", search)).State == "denied", "revoked caller");
                        SetCallPermission(id, true);
                    }
                    Check(lookup.IsCancellationRequested && (await Send("call-end", search)).State == "changed" &&
                        (await Send("call-status")).Call == null, "cancelled search appeared again");
                    stale = search;
                }
                finally
                {
                    service.HoldDialLookup = null;
                    release.TrySetResult();
                }
                for (int i = 0; i < 80 && !idle(); ++i) await Task.Delay(20, token);
                Check(idle() && (await Send("call-status")).Call == null, "lookup left a call behind");
            }
        }
        finally { Revoke(id); }
        Console.WriteLine("Assistant calls: cancel during direct lookup, stale ID and group permission revocation passed.");
    }
}

sealed partial class LocalMessenger
{
    internal Func<CancellationToken, Task>? HoldDialLookup;
    // Null leaves ReceiveCall without a handler, so both call-v2 and its legacy
    // fallback fail delivery. A filter instead consumes a frame *after* receipt.
    internal Action InterceptCallsForTest(Func<ChatCallSignal, bool>? filter)
    {
        var original = CallSignalReceived ?? throw new InvalidOperationException("No call receiver");
        CallSignalReceived = filter is null ? null : signal => { if (filter(signal)) original(signal); };
        return () => CallSignalReceived = original;
    }
}

sealed partial class LocalCall
{
    internal void CloseWidgetFixture()
    {
        sendEnd = false;
        Shutdown();
    }

    internal void CheckPendingJoin(LocalCall previous, string peer)
    {
        if (previous.session != session || previous.memberInstance == memberInstance || pendingJoins?.Count != 2)
            throw new InvalidOperationException("Group call did not retain both undelivered joins");
        Receive(new ChatCallSignal(peer, session, ChatCallAction.End, null, room!.Id,
            Member: Guid.NewGuid(), Target: previous.memberInstance));
        if (pendingJoins?.Count != 2) throw new InvalidOperationException("Late END cancelled a new group entry");
    }

    internal void CheckSpeakerEvents()
    {
        var peer = links.Values.First(link => link.Phase == Phase.Connected).Peer;
        var talking = new CallPeerStatus(peer.Id, false, true);
        var report = new CallBrowserEvent("overlay", null, null, true, false, false, new[] { talking }, 0);
        BrowserEvent(report);
        if (PhoneSpeaker != peer.DisplayName) throw new Exception("Remote speaker missing");
        BrowserEvent(report with { Peers = new[] { talking with { Muted = true } } });
        if (PhoneSpeaker != null) throw new Exception("Muted speaker retained");
        BrowserEvent(report);
        BrowserEvent(report with { Show = false });
        if (PhoneSpeaker != null) throw new Exception("Hidden speaker retained");
    }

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
        async Task<MobileCallResult> TestControl(MobileHost host, MobileCallCommand request, Func<bool> allowed, CancellationToken token)
        {
            if (testViewer && request.Kind == "call-status" && File.Exists("lose-status") && !File.Exists("resume-status"))
                return new("unavailable");
            var result = await DispatchMobileCall(host, request, allowed, token);
            if (testViewer && request.Kind == "call-mute" && request.AudioRevision != null &&
                request.AudioRevision == result.Call?.AudioRevision && result.State == "accepted")
                File.WriteAllText(request.Muted ? "muted-phone" : "unmuted-phone", "ok");
            return result;
        }
        using var phone = mobileHost = new MobileHost(MobileFolder, IPAddress.Loopback,
            DispatchMobileLaunch, port: 0, dispatchCall: TestControl, dispatchVoice: DispatchMobileVoice);
        if (!testViewer)
        {
            int invites = 0;
            bool CountInvite(ChatCallSignal signal)
            {
                if (signal.Action is ChatCallAction.Invite or ChatCallAction.Join) Interlocked.Increment(ref invites);
                return false;
            }
            var restoreB = b.InterceptCallsForTest(CountInvite);
            var restoreC = c.InterceptCallsForTest(CountInvite);
            try
            {
                await phone.CheckDialCancellation(a, b.Id, room.Conversation,
                    () => mobileDialing == null && !findingDirectCall && !findingGroupCall && localCall == null, limit.Token);
                AssertChat(invites == 0, "cancelled assistant search sent a call invitation");
                await CheckChatWidgetCalls(a, b.Id, null);
                await CheckChatWidgetCalls(a, b.Id, room);
                AssertChat(invites == 0, "late widget action started another call");
                Console.WriteLine("Chat widgets: personal and group dial, late menu answer, mouse and pinned island Space passed.");
            }
            finally { restoreB(); restoreC(); }
        }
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
        await panel.TestControllerChatSearch(b.Id);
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
        int attempts = 0;
        var restoreReceiver = testViewer ? null : a.InterceptCallsForTest(signal =>
            signal.Group != room.Id || signal.Peer != b.Id || signal.Action != ChatCallAction.Join ||
            Interlocked.Increment(ref attempts) > 1);
        try
        {
            await Task.WhenAll(second.localCall!.Answer(), third.localCall!.Answer());
            await Wait(() => new[] { this, second, third }.All(p => p.localCall?.ConnectedForTest == 2), "group media", 30);
            AssertChat(testViewer || attempts >= 2, "lost acknowledged JOIN was not retried");
        }
        finally { restoreReceiver?.Invoke(); }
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
        AssistantSpeakerChecks.Verify();
        active.CheckSpeakerEvents();
        if (testViewer)
        {
            try
            {
                var previous = new MobileCallCommand("call-mute", active.SessionId, null, false, active.AudioRevision);
                await active.CheckViewer(phone, second.localCall!, third.localCall!, limit.Token);
                var late = await DispatchMobileCall(phone, previous, () => true, limit.Token);
                AssertChat(late.State == "changed" && !active.PhoneAudio && active.MicMuted,
                    "PC → phone → PC accepted the first PC unmute");
                File.WriteAllText("passed", "ok");
            }
            finally
            {
                active.Shutdown();
                second.localCall?.Shutdown();
                third.localCall?.Shutdown();
                panel.Close();
            }
            return;
        }
        await active.CheckHiddenVideo(second.localCall!, third.localCall!, limit.Token);
        async Task TransferDuringCall()
        {
            const string transfer = "call-transfer.bin";
            const string received = "call-received.bin";
            var data = new byte[8 * 1024 * 1024];
            new Random(73).NextBytes(data);
            await File.WriteAllBytesAsync(transfer, data, limit.Token);
            await b.OfferFile(c.Id, Path.GetFullPath(transfer), limit.Token);
            await Wait(() => c.Profile.Attachments.Any(f => !f.Outgoing && f.Name == transfer), "in-call file offer");
            var offer = c.Profile.Attachments.Single(f => !f.Outgoing && f.Name == transfer);
            AssertChat(offer.State == ChatFileState.Offered && offer.Path is null && c.FileProgress(offer.Id) == 0,
                "in-call transfer started before acceptance");
            c.AcceptFile(offer.Id, Path.GetFullPath(received));
            await Wait(() => c.FileProgress(offer.Id) > 0, "in-call transfer start");
            int during = await third.localCall!.InboundAudioForTest();
            const string transferMessage = "Отправляю карту. Видишь маршрут?";
            var watch = System.Diagnostics.Stopwatch.StartNew();
            AssertChat(await b.Send(c.Id, transferMessage, limit.Token), "text alongside file");
            await Wait(() => c.Profile.Messages.Any(m => m.Text == transferMessage), "in-call text delivery");
            watch.Stop();
            await Task.Delay(250, limit.Token);
            int later = await third.localCall!.InboundAudioForTest();
            long position = c.FileProgress(offer.Id);
            AssertChat(position > 0 && position < data.Length && later > during && active.ConnectedForTest == 2,
                $"file starved voice or text at {position} bytes, audio {during} -> {later}, text {watch.ElapsedMilliseconds}ms");
            await Wait(() => c.Profile.Attachments.Any(f => f.Id == offer.Id && f.State == ChatFileState.Complete),
                "in-call file completion", 20);
            AssertChat((await File.ReadAllBytesAsync(received, limit.Token)).SequenceEqual(data) &&
                c.Profile.Messages.Count(m => m.Text == transferMessage) == 1, "in-call file bytes or duplicate message");
            Console.WriteLine($"Transfer: 8 MiB paced loopback, text {watch.ElapsedMilliseconds}ms at {position} bytes, audio {during} -> {later}, exact bytes passed.");
        }
        await TransferDuringCall();
        GameConsoleWindow.PressChat(panel.MuteConsoleCallButton);
        await Wait(() => active.MicMuted && MobileCallSnapshot()?.Muted == true, "mute in console");
        await panel.CaptureThreadForTest();
        await panel.TestControllerReply();
        await panel.CheckDelayedCallPress();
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
        // Exercise the real footer, cards and compact island with synthetic player metadata.
        var widgets = new List<MenuWidget> { new() { Kind = MenuWidgetKind.LocalCall } };
        var tile = BuildWidget(widgets, widgets[0]);
        var entry = new DesktopMenuWidget { Widget = widgets[0].Copy() };
        var desktopCard = BuildWidget(new(), entry.Widget, entry);
        var islandPage = IslandChatPage(() => { });
        var footer = new Button { Content = new StackPanel() };
        ConfigureChatEntry(footer, new TextBlock(), new TextBlock());
        var bar = chatEntry!.Value;
        var surfaces = new StackPanel { Children = { tile, desktopCard, islandPage, footer } };
        int subscriptions = CallControlsChanged?.GetInvocationList().Length ?? 0;
        var host = new Window { Width = 480, Height = 760, Content = surfaces };
        ShowCallFixture(host);
        settings.IslandPlayer.Source = "fixture-player";
        settings.IslandPrioritizeCalls = true;
        systemTracks = new[] { new MusicTrack("fixture-player", "Fixture", "На орбите", "Студия", null,
            true, true, true, true, true, true, 12, 180, 0, DateTimeOffset.UtcNow) };
        var previousWindows = app.Windows.Cast<Window>().ToHashSet();
        using var compact = island = new IslandSurface(this);
        var pillWindow = app.Windows.Cast<Window>().Single(w => !previousWindows.Contains(w));
        ShowCallFixture(pillWindow);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        bool PillShows(string text) => CallTree<TextBlock>(pillWindow).Any(t => t.IsVisible && t.Text == text);
        bool AllShow(string action) => new FrameworkElement[] { tile, desktopCard, islandPage }
            .All(view => CallTree<Button>(view).Any(b => b.IsVisible && Equals(b.ToolTip, action)));
        AssertChat(AllShow("Включить микрофон") && PillShows(active.DockTitle) &&
            bar.Caption.Text == Ui("Звонок", "Call"), "desktop group controls");
        settings.IslandPrioritizeCalls = false;
        compact.RefreshCall();
        AssertChat(PillShows("На орбите"), "disabled priority hid player");
        settings.IslandPrioritizeCalls = true;
        compact.RefreshCall();
        MenuItem FooterAction(string label)
        {
            var menu = footer.ContextMenu!;
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            return menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, label));
        }
        var oldUnmute = FooterAction("Включить микрофон");
        var heldMic = CallButton(desktopCard, "Включить микрофон");
        var callRow = (FrameworkElement)((FrameworkElement)heldMic.Parent).Parent;
        CallMouse(callRow, UIElement.PreviewMouseLeftButtonDownEvent);
        var command = new MobileCallCommand("call-mute", active.SessionId, null, false);
        var blocked = await DispatchMobileCall(phone, command, () => false, limit.Token);
        AssertChat(blocked.State == "denied" && active.MicMuted, "unpermitted mobile action");
        var staleInput = await DispatchMobileCall(phone, command with { AudioRevision = Guid.NewGuid() }, () => true, limit.Token);
        AssertChat(staleInput.State == "changed" && staleInput.Call?.AudioRevision == active.AudioRevision &&
            active.MicMuted, "unmute reached a different microphone");
        var accepted = await DispatchMobileCall(phone, command with { AudioRevision = active.AudioRevision }, () => true, limit.Token);
        AssertChat(accepted.State == "accepted", "phone command rejected");
        await Wait(() => !active.MicMuted, "unmute after return to desktop");
        oldUnmute.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        GameConsoleWindow.PressChat(heldMic);
        CallMouse(callRow, UIElement.MouseLeftButtonUpEvent);
        await Task.Delay(350);
        AssertChat(!active.MicMuted && AllShow("Выключить микрофон"), "old unmute reversed mobile command");
        var oldMute = FooterAction("Выключить микрофон");
        var spaceMic = CallButton(islandPage, "Выключить микрофон");
        var islandRow = (FrameworkElement)((FrameworkElement)spaceMic.Parent).Parent;
        CallSpace(islandRow, UIElement.PreviewKeyDownEvent);
        GameConsoleWindow.PressChat(CallButton(desktopCard, "Выключить микрофон"));
        await Wait(() => active.MicMuted && AllShow("Включить микрофон"), "mute from desktop widget");
        oldMute.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        GameConsoleWindow.PressChat(spaceMic);
        CallSpace(islandRow, UIElement.KeyUpEvent);
        await Task.Delay(350);
        AssertChat(active.MicMuted && AllShow("Включить микрофон"), "old mute opened microphone");
        GameConsoleWindow.PressChat(CallButton(islandPage, "Включить микрофон"));
        await Wait(() => !active.MicMuted && AllShow("Выключить микрофон"), "unmute from island");
        var oldEnd = CallButton(tile, "Завершить звонок");
        surfaces.Children.Remove(tile);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        AssertChat(!oldEnd.IsVisible, "detached card still visible");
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
        if (!testViewer)
        {
            // The room is still advertised but nobody accepts the first JOIN.
            // Entering it again must retain the session and never ring either peer.
            var left = second.localCall!;
            var right = third.localCall!;
            var restoreLeft = b.InterceptCallsForTest(null);
            var restoreRight = c.InterceptCallsForTest(null);
            try { await CallContactAsync(room.Conversation, background: true); }
            finally { restoreLeft(); restoreRight(); }
            var rejoined = localCall ?? throw new InvalidOperationException("First failed JOIN ended the call");
            rejoined.CheckPendingJoin(active, b.Id);
            await Wait(() => rejoined.ConnectedForTest == 2 && left.ConnectedForTest == 2 &&
                right.ConnectedForTest == 2, "group re-entry after missing transport receipts", 30);
            AssertChat(second.localCall == left && third.localCall == right && !left.Ringing && !right.Ringing,
                "retry replaced another participant's call");
            rejoined.Shutdown();
            await Wait(() => localCall is null && left.ConnectedForTest == 1 && right.ConnectedForTest == 1,
                "second exit must leave the other participants connected");
            Console.WriteLine("Group JOIN: lost after ACK, missed receipts on re-entry, stale END and surviving pair passed.");
        }
        second.localCall!.Shutdown();
        third.localCall!.Shutdown();
        GameConsoleWindow.PressChat(panel.BackFromChat);
        await panel.OpenThreadForTest(c.Id);
        AssertChat(a.Profile.Attachments.All(x => x.State == ChatFileState.Offered), "file accepted merely by reading");
        await third.CallContactAsync(a.Id, background: true);
        await Wait(() => localCall?.Ringing == true && panel.AnswerConsoleCallButton.IsVisible, "incoming while reading");
        AssertChat(bar.Badge.Text == "●" && CallButton(desktopCard, "Ответить").IsVisible, "incoming on desktop");
        var oldDecline = FooterAction("Отклонить звонок");
        var heldDecline = CallButton(desktopCard, "Отклонить звонок");
        CallMouse(callRow, UIElement.PreviewMouseLeftButtonDownEvent);
        CallMouse(panel.ConsoleCallFrame, UIElement.PreviewMouseLeftButtonDownEvent);
        panel.FixtureForeground = new System.Windows.Interop.WindowInteropHelper(panel).Handle;
        var ringing = await panel.CheckIslandShortcut();
        AssertChat(ringing.Answer.IsVisible && !ringing.Mic.IsVisible && !ringing.Switch.IsVisible, "ringing actions");
        await ringing.CaptureForCheck("island-incoming");
        GameConsoleWindow.PressChat(ringing.Answer);
        await Wait(() => localCall?.ConnectedForTest == 1 && third.localCall?.ConnectedForTest == 1, "personal call", 20);
        AssertChat(panel.ThreadPanel.IsVisible && panel.WindowState == WindowState.Normal, "left game panel on answer");
        oldDecline.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        AssertChat(localCall?.ConnectedForTest == 1, "old decline ended answered call");
        var lateDecline = new MobileCallCommand("call-decline", localCall!.SessionId, null, false);
        AssertChat((await DispatchMobileCall(phone, lateDecline, () => true, limit.Token)).State == "changed" &&
            localCall?.ConnectedForTest == 1, "phone decline ended answered call");
        GameConsoleWindow.PressChat(heldDecline);
        CallMouse(callRow, UIElement.MouseLeftButtonUpEvent);
        AssertChat(localCall?.ConnectedForTest == 1, "held widget decline ended answered call");
        GameConsoleWindow.PressChat(panel.EndConsoleCallButton);
        CallMouse(panel.ConsoleCallFrame, UIElement.MouseLeftButtonUpEvent);
        AssertChat(localCall?.ConnectedForTest == 1, "held console decline ended answered call");
        GameConsoleWindow.PressChat(oldEnd);
        AssertChat(localCall?.ConnectedForTest == 1, "removed card ended next call");
        surfaces.Children.Insert(0, tile);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        AssertChat(AllShow("Завершить звонок") && bar.Badge.Text != "●", "restored card retained previous call");
        AssertChat((await DispatchMobileCall(phone, command with { Kind = "call-end" }, () => true, limit.Token)).State == "changed",
            "late group control ended personal call");
        GameConsoleWindow.PressChat(ringing.End);
        AssertChat(localCall is not null, "single press ended call");
        GameConsoleWindow.PressChat(ringing.End);
        await Wait(() => localCall is null && third.localCall is null, "end personal call");
        AssertChat(!ringing.CallActions.IsVisible, "stale call actions");
        if (!pillWindow.IsVisible) compact.Layout(SystemParameters.WorkArea, true);
        AssertChat(PillShows("На орбите") && AllShow("Открыть чаты") && !AllShow("Завершить звонок") &&
            bar.Caption.Text == Ui("Чаты", "Chats"), "return to music and idle after hangup");
        host.Close();
        island = null;
        pillWindow.Hide();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        AssertChat((CallControlsChanged?.GetInvocationList().Length ?? 0) == subscriptions, "leaked call controls");
        Console.WriteLine("Desktop + menu widgets, island priority, player return, footer and stale call commands passed.");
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
        await CheckGameAttachments(panel, a, b, c, room.Conversation, limit.Token);
        await second.CheckDesktopAttachments(b, c, a.Id, voice.Wav, image, limit.Token);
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

    async Task CheckChatWidgetCalls(LocalMessenger service, string peer, ChatGroup? room)
    {
        var caller = service.Profile.Contacts.Single(contact => contact.Id == peer);
        string source = room?.Conversation ?? peer;
        string title = room?.Name ?? caller.DisplayName;
        var oldPins = settings.IslandChatPins;
        settings.IslandChatPins = new() { source };
        var options = new MenuWidget { Kind = MenuWidgetKind.LocalChat, Source = source, ChatQuickCall = true };
        var widget = ChatWidget(options, () => { });
        int dismissals = 0, lookups = 0;
        var pins = IslandChatPage(() => dismissals++);
        var host = new Window { Width = 450, Height = 400, Content = new StackPanel { Children = { widget, pins } } };
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.HoldDialLookup = _ => { ++lookups; return pending.Task; };
        MenuItem AnswerMenu()
        {
            var menu = new ContextMenu();
            AddChatWidgetActions(menu, new MenuWidget { Kind = MenuWidgetKind.LocalChat, Source = source });
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            var item = menu.Items.OfType<MenuItem>().Single();
            AssertChat(item.IsEnabled && Equals(item.Header, "Ответить"), "widget answer not offered");
            return item;
        }
        LocalCall Invite(Guid session)
        {
            // Only the call state and real WPF controls participate, with no unsolicited
            // notification, media capture, real input or message to another client.
            localCall = new LocalCall(service, caller, room, session, incoming: true, _ => localCall = null);
            RenderChatPresence();
            return localCall;
        }
        try
        {
            ShowCallFixture(host);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var quick = CallButton(widget, "Позвонить");
            var pin = CallButton(pins, "Позвонить · " + title);
            GameConsoleWindow.PressChat(quick);
            AssertChat(lookups == 1, "fresh quick call did not start a search");

            var first = Invite(Guid.NewGuid());
            pending.TrySetResult();
            await GameConsoleChecks.Until(() => !findingDirectCall && !findingGroupCall);
            AssertChat(first.Ringing && Equals(quick.ToolTip, "Ответить") && Equals(pin.ToolTip, "Ответить · " + title),
                "late dial search answered the incoming call");
            var ended = AnswerMenu();
            var replaced = AnswerMenu();
            CallMouse(widget, UIElement.PreviewMouseLeftButtonDownEvent);
            var pinRow = (FrameworkElement)pin.Parent;
            CallSpace(pinRow, UIElement.PreviewKeyDownEvent);
            first.CloseWidgetFixture();
            RenderChatPresence();
            AssertChat(localCall == null && Equals(quick.ToolTip, "Позвонить"), "missed widget hangup");
            ended.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            AssertChat(lookups == 1 && localCall == null, "stale answer started an outgoing call");

            // The same group session may invite us again after leaving.
            var second = Invite(room == null ? Guid.NewGuid() : first.SessionId);
            replaced.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            GameConsoleWindow.PressChat(quick);
            CallMouse(widget, UIElement.MouseLeftButtonUpEvent);
            GameConsoleWindow.PressChat(pin);
            CallSpace(pinRow, UIElement.KeyUpEvent);
            AssertChat(second.Ringing && localCall == second && dismissals == 0 && lookups == 1,
                "held quick action accepted a new personal or group invitation");
        }
        finally
        {
            pending.TrySetResult();
            service.HoldDialLookup = null;
            localCall?.CloseWidgetFixture();
            host.Close();
            settings.IslandChatPins = oldPins;
        }
    }

    // Routed events only. No input is sent to the desktop.
    static void CallMouse(FrameworkElement panel, RoutedEvent evt) =>
        panel.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = evt });

    static void CallSpace(FrameworkElement panel, RoutedEvent evt) =>
        panel.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel),
            Environment.TickCount, Key.Space) { RoutedEvent = evt });

    static void ShowCallFixture(Window window)
    {
        window.Opacity = 0;
        window.IsHitTestVisible = window.ShowActivated = window.ShowInTaskbar = window.Topmost = false;
        Native.MakeOverlayClickThrough(new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle());
        window.Show();
    }

    static IEnumerable<T> CallTree<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in CallTree<T>(child)) yield return descendant;
    }

    static Button CallButton(DependencyObject root, string action) =>
        CallTree<Button>(root).Single(b => b.IsVisible && Equals(b.ToolTip, action));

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

    internal async Task TestControllerChatSearch(string target)
    {
        controller.Stop();
        void Press(ushort key)
        {
            HandleController(key);
            HandleController(0);
        }
        HandleController(0);
        Press(0x8000);
        CheckPad(ReplyKeyboardOpen && threadId == null && !ChatsFooter.IsVisible, "chat filter keyboard");
        Press(2); Press(2); Press(8); Press(8); Press(8); Press(0x1000);
        Press(8); Press(0x1000);
        CheckPad(ConsoleChatSearch.Text == "ми" && ConsoleChatList.Items.Count == 1 &&
            SelectedChat == target && ThreadInput.Text == "", "filter with D-pad");
        Width = 960;
        Height = 600;
        UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        CheckPad(ThreadKeyboard.IsVisible && ConsoleChatList.ActualHeight > 45 &&
            ConsoleChatList.TranslatePoint(new Point(0, ConsoleChatList.ActualHeight), ThreadKeyboard).Y <= 1,
            $"keyboard obscures results: {ThreadKeyboard.IsVisible} / {ConsoleChatList.ActualHeight}");
        await CaptureQuick("chat-filter", 960, 600);
        UpdateLayout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Press(0x100); Press(0x1000);
        CheckPad(ConsoleChatList.Items.Count == 0 && EmptyConsoleChats.IsVisible, "empty query result");
        Press(0x4000);
        CheckPad(SelectedChat == target, "filter backspace");
        Press(0x2000);
        CheckPad(!ReplyKeyboardOpen && ChatsFooter.IsVisible && SelectedChat == target && replyIndex == 11 &&
            !replyLatin && threadId == null, "search leaked reply settings");
        Press(0x2000);
        CheckPad(ConsoleChatSearch.Text == "" && IsChatPanelActive && ConsoleChatList.Items.Count == 3,
            "B should clear filter first");
        ConsoleChatSearch.Text = "пустой результат";
        PressChat(ChatSearchClear);
        CheckPad(ConsoleChatList.Items.Count == 3, "clear filter button");
        ConsoleChatSearch.Text = "не найдено";
        Press(0x8000); Press(0x20); Press(0x20);
        CheckPad(!ReplyKeyboardOpen && ConsoleChatSearch.Text == "" && IsChatPanelActive &&
            ConsoleChatList.Items.Count == 3, "reopen should show all contacts");
        Console.WriteLine("Chat search: D-pad, Y, X, B, clear, empty query, reopening and separate reply state passed.");
    }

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
