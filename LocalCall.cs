using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    LocalCall? localCall;
    const int RecentDirectEndsLimit = 128;
    readonly HashSet<(string Peer, Guid Session)> endedDirectCalls = new();
    readonly Queue<(string Peer, Guid Session)> recentDirectEnds = new();
    bool findingDirectCall, findingGroupCall;

    async void CallContact(string? conversation) => await CallContactAsync(conversation);

    async Task CallContactAsync(string? conversation, Func<bool>? allowed = null, bool background = false,
        CancellationToken searchToken = default, Action? searchComplete = null, Guid? joinSession = null,
        Action<string>? joinError = null)
    {
        if (exiting || preview || conversation is null || allowed?.Invoke() == false) return;
        try
        {
            var service = await GetLocalChat();
            if (allowed?.Invoke() == false) return;
            if (!service.Listening)
            {
                OrbitDiagnostics.Record("call","dial","offline");
                joinError?.Invoke("Нет соединения. Проверьте «Сети» или включите LAN.");
                return;
            }
            var target = service.Profile.Contacts.FirstOrDefault(contact => contact.Id == conversation);
            var room = service.Profile.Groups.FirstOrDefault(group => group.Conversation == conversation &&
                group.State == ChatGroupState.Joined);
            if (joinSession.HasValue && room is null)
            { joinError?.Invoke("Вы больше не состоите в этой группе."); return; }
            if (target is null && room is null || target is not null && service.IsBlocked(target.Id))
            {
                OrbitDiagnostics.Record("call","dial","unavailable");
                return;
            }
            if (localCall is { } current)
            {
                if (joinSession.HasValue && (current.Conversation!=conversation || current.SessionId!=joinSession))
                { joinError?.Invoke("Уже идёт другой звонок. Сначала завершите его."); return; }
                if (allowed is not null && !joinSession.HasValue) return;
                if (current.Ringing && current.Conversation == conversation) await current.Answer();
                else if (!background) OpenTrackedCall(current);
                return;
            }
            if (DirectState.HasCall)
            {
                joinError?.Invoke("Сначала завершите текущий звонок.");
                if (!background && allowed is null) Report("Сначала завершите звонок в прямой связи.");
                return;
            }
            var proposed = Guid.NewGuid();
            if (room is null)
            {
                if (findingDirectCall) return;
                findingDirectCall = true;
                Guid? previous;
                try { previous = await service.FindDirectCall(target!.Id, searchToken); }
                finally { findingDirectCall = false; }

                if (exiting || allowed?.Invoke() == false || !service.Listening || service.IsBlocked(target!.Id) ||
                    service.Profile.Contacts.All(contact => contact.Id != target.Id)) return;
                if (localCall is { } recent)
                {
                    if (allowed is not null) return;
                    if (recent.Ringing && recent.Conversation == target.Id) await recent.Answer();
                    else if (!background) OpenTrackedCall(recent);
                    return;
                }
                searchComplete?.Invoke();
                await StartOutgoingCall(service, target, null, proposed, joiningGroup: false,
                    rejoiningDirect: previous, background: background);
                return;
            }
            if (findingGroupCall) { joinError?.Invoke("Ещё проверяем предыдущий групповой звонок. Повторите через несколько секунд."); return; }
            findingGroupCall = true;
            Task started;
            try
            {
                // A stale "Join" button must never place a fresh call or join
                // a different one if the displayed session ended mid-click.
                Guid? active=joinSession;
                if (joinSession is Guid expected)
                {
                    var issue=await service.CheckGroupJoin(room,expected,searchToken);
                    if (issue!=null) {joinError?.Invoke(issue);return;}
                }
                else active=await service.CoordinateGroupCall(room, proposed, searchToken);
                if (exiting || allowed?.Invoke() == false || searchToken.IsCancellationRequested) return;
                if (!service.Listening || !service.Profile.Groups.Any(group => group.Id == room.Id && group.State == ChatGroupState.Joined))
                { joinError?.Invoke("Во время входа пропала связь с группой. Проверьте «Сети»."); return; }
                if (DirectState.HasCall) { joinError?.Invoke("Уже открыт другой звонок."); return; }
                if (localCall is { } arrived)
                {
                    if (joinSession.HasValue && (arrived.SessionId!=joinSession || arrived.Conversation!=conversation))
                    { joinError?.Invoke("Во время входа поступил другой звонок. Завершите его и повторите вход."); return; }
                    if (allowed is not null && !joinSession.HasValue) return;
                    if (!arrived.Ringing || arrived.Conversation != conversation)
                    {
                        if (!background) OpenTrackedCall(arrived);
                        return;
                    }
                    if (!active.HasValue || arrived.SessionId == active) started = arrived.Answer();
                    else
                    {
                        arrived.Shutdown();
                        started = StartOutgoingCall(service, null, room, active.Value, joiningGroup: true, background: background);
                    }
                }
                else
                {
                    searchComplete?.Invoke();
                    started = StartOutgoingCall(service, null, room, active ?? proposed, joiningGroup: active.HasValue,
                        background: background);
                }
            }
            finally
            {
                service.ClearGroupCallProposal(proposed);
                findingGroupCall = false;
            }
            await started;
        }
        catch (OperationCanceledException) when (searchToken.IsCancellationRequested) { }
        catch (Exception ex) when (ChatError(ex))
        {
            if (exiting) return;
            OrbitDiagnostics.Failure("call","dial",ex);
            if (joinError!=null) joinError("Сбой при входе в звонок. Проверьте связь с группой и повторите.");
            else Report(ex.Message);
        }
    }

    async Task StartOutgoingCall(LocalMessenger service, ChatContact? target, ChatGroup? room, Guid session,
        bool joiningGroup, Guid? rejoiningDirect = null, bool background = false)
    {
        // A direct call may have arrived while finding an existing room.
        if (DirectState.HasCall) return;
        OrbitDiagnostics.Record("call","dial",joiningGroup ? "join-group" : room != null ? "group" :
            rejoiningDirect.HasValue ? "rejoin" : "direct");
        var call = new LocalCall(service, target, room, session, incoming: false, CallClosed, joiningGroup, rejoiningDirect);
        TrackCall(call);
        call.Show(showWindow: !background, keepInBackground: background);
        if (!await call.Start() && ReferenceEquals(localCall, call) && call.SessionId == session &&
            (room is not null || !call.HasMedia))
            call.Fail(room!=null ? call.GroupFailure : rejoiningDirect.HasValue ? "Не удалось восстановить звонок." : "Не удалось связаться с участниками.");
    }

    void OnCallSignal(ChatCallSignal signal)
    {
        if (launcher.Dispatcher.HasShutdownStarted) return;
        _ = launcher.Dispatcher.InvokeAsync(() =>
        {
            if (exiting || localChat is not { Listening: true } service || service.IsBlocked(signal.Peer)) return;
            var direct = (signal.Peer, signal.Session);
            if (signal.Group is null && signal.Action == ChatCallAction.End && endedDirectCalls.Add(direct))
            {
                recentDirectEnds.Enqueue(direct);
                if (recentDirectEnds.Count > RecentDirectEndsLimit) endedDirectCalls.Remove(recentDirectEnds.Dequeue());
            }
            if (signal.Action == ChatCallAction.DirectRejoin)
            {
                if (signal.Member is Guid replacement && !endedDirectCalls.Contains((signal.Peer, replacement)))
                    localCall?.HandleDirectRejoin(signal, replacement);
                return;
            }
            if (localCall is { } call && call.Matches(signal))
            {
                call.Receive(signal);
                return;
            }
            if (signal.Action != ChatCallAction.Invite || signal.Group is null && endedDirectCalls.Contains(direct) ||
                service.Profile.Contacts.FirstOrDefault(contact => contact.Id == signal.Peer) is not { } contact) return;
            if (localCall?.HandleCrossedInvite(signal) == true) return;
            var room = signal.Group is Guid id
                ? service.Profile.Groups.FirstOrDefault(group => group.Id == id && group.State == ChatGroupState.Joined)
                : null;
            if (signal.Group.HasValue && room is null) return;
            if (localCall is not null || DirectState.HasCall)
            {
                OrbitDiagnostics.Record("call","incoming","busy");
                _ = service.SendCall(contact.Id, signal.Session, ChatCallAction.End, null, CancellationToken.None, signal.Group);
                return;
            }
            OrbitDiagnostics.Record("call","incoming",room == null ? "direct" : "group");
            var invitation = new LocalCall(service, contact, room, signal.Session, incoming: true, CallClosed);
            RefreshFullscreen();
            invitation.Show(showWindow: false);
            TrackCall(invitation);
        }, DispatcherPriority.Background);
    }

    void CallClosed(LocalCall call)
    {
        if (!ReferenceEquals(localCall, call)) return;
        call.DockChanged -= CallDockChanged;
        call.SpeakerChanged -= RefreshConsoleSpeaker;
        localCall = null;
        transportWindow?.RefreshMediaAccess();
        CallDockChanged();
        if (call.FailureMessage is { } problem) gameConsole?.ReportConsoleChat(problem);
    }
}

sealed partial class LocalCall
{
    enum Phase { WaitingOffer, Offering, WaitingAnswer, Answering, Connecting, Connected, Reconnecting }

    sealed class Link(ChatContact contact, Phase phase)
    {
        internal ChatContact Peer { get; } = contact;
        internal Phase Phase { get; set; } = phase;
        internal DateTime Deadline { get; set; } = DateTime.UtcNow.AddSeconds(35);
        internal DateTime RetryAt { get; set; }
        internal DateTime LastRepairAttempt { get; set; }
        internal bool WaitingForNetwork { get; set; }
        internal bool Established { get; set; }
        internal int Revision { get; set; }
        internal Guid? Member { get; init; }
        internal int Generation { get; init; }
        internal bool ScreenAudio { get; set; }
        internal bool WaitingForRepairAnswer { get; set; }
        internal CallMediaPath? LastMediaPath { get; set; }
        internal bool CanResetMedia { get; set; }
        internal bool ResetMedia { get; set; }
    }

    readonly LocalMessenger messenger;
    readonly ChatContact? caller;
    readonly ChatGroup? room;
    Guid session;
    readonly Action<LocalCall> closed;
    readonly Window window;
    TransportWindow? embedded;
    WeakReference<TransportWindow>? preferred;
    internal void PreferCenter(TransportWindow center) => preferred = new(center);
    internal bool InCenter => embedded != null;

    bool TryEmbed(bool activate)
    {
        if (embedded == null)
        {
            if (window.IsLoaded || browser != null || preferred == null ||
                !preferred.TryGetTarget(out var center) || !center.IsChatPage) return false;
            window.Content = null;
            embedded = center;
            center.Closed += CenterClosed;
            center.StateChanged += CenterState;
        }
        embedded.PresentLocalCall(content,activate);
        return true;
    }

    void CenterClosed(object? sender,EventArgs args) => Shutdown();
    void CenterState(object? sender,EventArgs args) => PublishVisibility();
    void PublishVisibility()
    {
        if (!ended && browser is { IsReady:true } view)
            view.Post(new { type = "call-visibility", visible = content.IsVisible &&
                (embedded ?? window).WindowState != WindowState.Minimized });
    }
    readonly Grid content;
    readonly DispatcherTimer timer;
    readonly CancellationTokenSource lifetime = new();
    readonly CancellationToken token;
    readonly Dictionary<string, Link> links = new(StringComparer.Ordinal);
    Link? speakingPeer;
    readonly Dictionary<string, int> linkGenerations = new(StringComparer.Ordinal);
    readonly HashSet<(string Peer, Guid Member)> retiredMembers = new();
    readonly Guid memberInstance = Guid.NewGuid();
    Dictionary<string, PendingJoin>? pendingJoins;
    string? groupIssue;
    bool joinDelivered;
    internal string GroupFailure => groupIssue ?? (joinDelivered ?
        "Запрос входа доставлен, но никто не подтвердил подключение. Проверьте, что участники ещё в звонке." :
        "Запрос не доставлен участникам группы. Проверьте связь с ними в «Сетях» и подтвердите контакты.");
    long joinDeadline;
    readonly bool incoming;
    readonly bool joiningGroup;
    readonly Guid? rejoiningDirect;
    (Guid Previous, Guid Replacement)? lastDirectRejoin;
    LocalCallBrowser? browser;
    LocalCallOverlay? overlay;
    DateTime idleDeadline;
    Rect? windowedBounds;
    WindowState windowedState;
    bool sendEnd = true;
    bool ringing, joined, ended, wasConnected, lanEnabled;

    string Title => room?.Name ?? caller!.DisplayName;

    internal LocalCall(LocalMessenger messenger, ChatContact? caller, ChatGroup? room, Guid session, bool incoming,
        Action<LocalCall> closed, bool joiningGroup = false, Guid? rejoiningDirect = null)
    {
        this.messenger = messenger;
        this.caller = caller;
        this.room = room;
        this.session = session;
        this.incoming = incoming;
        this.joiningGroup = joiningGroup;
        this.rejoiningDirect = rejoiningDirect;
        this.closed = closed;
        token = lifetime.Token;
        lanEnabled = messenger.Profile.Enabled;
        ringing = incoming;
        joined = !incoming && room is not null;
        idleDeadline = DateTime.UtcNow.AddSeconds(43);
        window = new Window
        {
            Title = "Звонок Orbit · " + Title, Width = 474, Height = 248, MinWidth = 390, MinHeight = 218,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowActivated = !incoming,
            Background = Chrome(ThemeTone.Window, "#182137"), Foreground = Text, FontFamily = new("Segoe UI")
        };
        window.SourceInitialized += (_, _) => Native.SetDarkTitle(window, !OrbitPalette.IsLight);
        window.Closed += (_, _) => Stop();
        content = new Grid { Margin = new Thickness(12) };
        window.Content = content;
        var card = Panel(Chrome(ThemeTone.Surface, "#A72C3B55"), 20, new Thickness(18),
            Chrome(ThemeTone.Edge, "#334F6483"));
        content.Children.Add(card);
        var prompt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        card.Child = prompt;
        var line = new DockPanel { LastChildFill = true };
        prompt.Children.Add(line);

        var icon = Panel(Chrome(ThemeTone.Selected, "#735275A7"), 15, stroke: Chrome(ThemeTone.Edge, "#526287A5"));
        icon.Width = icon.Height = 52;
        icon.Margin = new Thickness(0, 0, 12, 0);
        var phone = Glyph("\uE717", 22, OrbitPalette.Accent);
        phone.HorizontalAlignment = HorizontalAlignment.Center;
        phone.VerticalAlignment = VerticalAlignment.Center;
        icon.Child = phone;
        DockPanel.SetDock(icon, Dock.Left);
        line.Children.Add(icon);

        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        line.Children.Add(identity);
        var title = Label(Title, 22, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        identity.Children.Add(title);
        string caption = rejoiningDirect.HasValue ? "Восстанавливаем звонок…" :
            joiningGroup ? "Присоединяемся к звонку…" : !incoming ? "Приглашаем участников…" :
            room is null ? "Входящий звонок" : "Приглашает " + caller!.DisplayName;
        var status = Label(caption, 12, Muted);
        status.Margin = new Thickness(0, 3, 0, 0);
        status.TextWrapping = TextWrapping.Wrap;
        identity.Children.Add(status);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        prompt.Children.Add(actions);
        if (incoming)
        {
            var answer = Button(Label("Ответить", 12, Dark, true), async () => await Answer(), OrbitPalette.Accent);
            answer.Margin = new Thickness(0, 0, 7, 0);
            answer.MinWidth = 104;
            answer.MinHeight = 36;
            actions.Children.Add(answer);
        }
        var cancel = Button(Label(incoming ? "Отклонить" : "Отменить", 12, Text), window.Close,
            Chrome(ThemeTone.Control, "#50476285"));
        cancel.MinWidth = 94;
        cancel.MinHeight = 36;
        actions.Children.Add(cancel);
        // Keep the compact prompt for standalone windows. Give a call opened
        // beside the conversation a central, scalable group or contact mark.
        var emblem = new Grid { Height = 142, Width = 142, Margin = new Thickness(0,0,0,16),
            IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        foreach (int d in new[] { 140, 112, 84 })
        {
            var ring = new System.Windows.Shapes.Ellipse { Width = d, Height = d,
                Stroke = OrbitPalette.Accent, StrokeThickness = 1, Fill = OrbitPalette.Accent,
                Opacity = d == 140 ? .055 : d == 112 ? .10 : .19 };
            emblem.Children.Add(ring);
        }
        var mark = Glyph(room == null ? "\uE717" : "\uE716", 35, OrbitPalette.Accent);
        mark.HorizontalAlignment = HorizontalAlignment.Center;
        mark.VerticalAlignment = VerticalAlignment.Center;
        emblem.Children.Add(mark);
        prompt.Children.Insert(0, emblem);
        card.SizeChanged += (_, e) =>
        {
            bool large = e.NewSize.Height >= 380;
            emblem.Visibility = large ? Visibility.Visible : Visibility.Collapsed;
            icon.Visibility = large ? Visibility.Collapsed : Visibility.Visible;
            title.TextAlignment = status.TextAlignment = large ? TextAlignment.Center : TextAlignment.Left;
            actions.HorizontalAlignment = large ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            actions.Margin = new Thickness(0,large ? 24 : 16,0,0);
        };
        timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Tick();
    }

    internal void Show(bool showWindow = true, bool keepInBackground = false)
    {
        if (keepInBackground) window.ShowActivated = false;
        if (showWindow && !TryEmbed(false)) window.Show();
        timer.Start();
    }

    internal void Focus()
    {
        if (ended) return;
        if (TryEmbed(true)) return;
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    internal Guid SessionId => session;
    internal string? FailureMessage { get; private set; }

    internal bool Matches(ChatCallSignal signal) => signal.Session == session && signal.Group == room?.Id &&
        (room?.Members.Contains(signal.Peer) ?? signal.Peer == caller!.Id);

    internal Task<bool> Start()
    {
        if (rejoiningDirect is Guid previous) return StartDirectRejoin(previous);
        if (room is not null) messenger.AdvertiseGroupCall(room.Id, session);
        if (!joiningGroup) return Broadcast(ChatCallAction.Invite);
        StartMedia();
        return JoinGroup();
    }

    internal bool HandleCrossedInvite(ChatCallSignal signal)
    {
        if (ended || incoming || joined || room is not null || signal.Group is not null || signal.Peer != caller?.Id)
            return false;
        // Both callers initiated the same conversation, so keep the same session on each end.
        if (signal.Session.CompareTo(session) < 0)
        {
            session = signal.Session;
            _ = AcceptInvitation();
        }
        return true;
    }

    internal Task Answer() => ended || !ringing ? Task.CompletedTask : AcceptInvitation();

    async Task AcceptInvitation()
    {
        OrbitDiagnostics.Record("call","accept",room == null ? "direct" : "group");
        ringing = false;
        joined = true;
        idleDeadline = DateTime.UtcNow.AddSeconds(43);
        StartMedia();
        if (room is not null)
        {
            messenger.AdvertiseGroupCall(room.Id, session);
            if (!await JoinGroup() && !ended) Fail(GroupFailure);
            return;
        }
        links.Add(caller!.Id, new Link(caller, Phase.WaitingOffer));
        if (!await Send(caller.Id, ChatCallAction.Accept)) Fail("Не удалось ответить на звонок.");
    }

    internal void Receive(ChatCallSignal signal)
    {
        if (ended || signal.Target is Guid associated && associated != memberInstance) return;
        if (signal.Action == ChatCallAction.End)
        {
            OrbitDiagnostics.Record("call","remote-end",ringing ? "ringing" : wasConnected ? "connected" : "before-media");
            if (room is null || ringing && signal.Peer == caller?.Id)
            {
                sendEnd = false;
                Fail(wasConnected ? "Звонок завершён." : "Контакт завершил вызов.");
            }
            else
            {
                if (signal.Member is Guid departed) retiredMembers.Add((signal.Peer, departed));
                if (links.TryGetValue(signal.Peer, out var link) && link.Member != signal.Member) return;
                pendingJoins?.Remove(signal.Peer);
                if (link is not null) Drop(signal.Peer);
            }
            return;
        }

        if (ringing) return;
        if (signal.Action == ChatCallAction.Accept && room is null && !incoming && !joined)
        {
            joined = true;
            StartMedia();
            var link = new Link(caller!, Phase.Offering) { ScreenAudio = signal.ScreenAudio };
            links.Add(link.Peer.Id, link);
            Offer(link);
        }
        else if (room is not null && joined && (signal.Action is ChatCallAction.Join or ChatCallAction.Ready))
            RegisterGroupLink(signal);
        else if (links.TryGetValue(signal.Peer, out var link) && link.Member == signal.Member)
        {
            if (signal.Action is ChatCallAction.RepairRequest or ChatCallAction.RepairOffer or ChatCallAction.RepairAnswer)
                ReceiveRepair(link, signal);
            else if (signal.Action == ChatCallAction.Offer && link.Phase == Phase.WaitingOffer)
            {
                link.Phase = Phase.Answering;
                link.ScreenAudio = signal.ScreenAudio;
                link.CanResetMedia = signal.MediaReset;
                _ = ApplyDescription(link, "answer", signal.Description, link.Revision);
            }
            else if (signal.Action == ChatCallAction.Answer && link.Phase == Phase.WaitingAnswer)
            {
                link.Phase = Phase.Connecting;
                link.CanResetMedia = signal.MediaReset;
                _ = ApplyDescription(link, "connect", signal.Description, link.Revision);
            }
        }
    }

    async Task ApplyDescription(Link link, string command, string? sdp, int revision)
    {
        bool Current() => !ended && links.TryGetValue(link.Peer.Id, out var current) &&
            current == link && link.Revision == revision && messenger.KnowsOrbitContact(link.Peer.Id);
        // The offer selects the path for this pair only. A host offer stays on LAN/VPN even
        // when this side also has an Orbit route. An ICE restart negotiates a fresh route.
        bool offering = command is "offer" or "repair-offer";
        bool answering = command is "answer" or "repair-answer";
        bool relay = sdp?.Contains(" typ relay", StringComparison.OrdinalIgnoreCase) == true;
        try
        {
            var ice = offering || answering && relay
                ? await messenger.OrbitIce(link.Peer.Id, token, answering,
                    command == "repair-offer" && link.CanResetMedia ? link.LastMediaPath : null)
                : null;
            if (!Current()) return;
            if (answering && relay && ice == null)
            {
                OrbitDiagnostics.Record("call","orbit-media","unavailable");
                if (!link.Established) LinkFailed(link,"Не открылся голосовой канал Orbit. Проверьте соединение с участником в «Сетях».");
                return;
            }
            // A remote restart cannot move an Orbit-only call to host candidates
            // without a live, mutually authenticated path to this same contact.
            if (answering && !relay && link.LastMediaPath == CallMediaPath.Orbit &&
                !await messenger.VerifyCallLan(link.Peer.Id, token)) return;
            var addresses = offering || relay ? Array.Empty<string>() : await messenger.CallAddresses(link.Peer.Id, token);
            if (!Current()) return;
            if (offering || answering)
            {
                if (ice == null && !messenger.LanListening)
                {
                    OrbitDiagnostics.Record("call","local-media","offline");
                    if (!link.Established) LinkFailed(link,"Локальная связь отключена. Проверьте соединение с участником.");
                    return;
                }
                var next = ice == null ? CallMediaPath.Local : CallMediaPath.Orbit;
                OrbitDiagnostics.Record("call",link.LastMediaPath != null && link.LastMediaPath != next
                    ? "change-path" : "negotiate",next == CallMediaPath.Orbit ? "orbit" : "local");
                if (command == "repair-offer" && link.CanResetMedia && link.LastMediaPath != next)
                    link.ResetMedia = true; // Keep retrying a fresh association if its offer or answer was lost.
                link.LastMediaPath = next;
            }
            browser!.Post(new { type = command, peer = link.Peer.Id, name = link.Peer.DisplayName, sdp, addresses, revision,
                generation = link.Generation, screenAudio = link.ScreenAudio, resetMedia = link.ResetMedia, ice });
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.Http.HttpRequestException or
            System.IO.IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // Established calls have a bounded retry timer. Do not log gateway credentials.
            if (Current()) OrbitDiagnostics.Failure("call","negotiate",ex);
            if (Current() && !link.Established) LinkFailed(link);
        }
    }

    void RetireLink(Link link)
    {
        if (link.Member is Guid member) retiredMembers.Add((link.Peer.Id, member));
        Drop(link.Peer.Id);
    }

    async void RegisterGroupLink(ChatCallSignal signal)
    {
        if (messenger.Profile.Contacts.FirstOrDefault(contact => contact.Id == signal.Peer) is not { } contact ||
            signal.Member is Guid member && retiredMembers.Contains((contact.Id, member))) return;
        if (links.TryGetValue(contact.Id, out var link) && link.Member != signal.Member)
        {
            // A new call instance for this contact replaces its old link. ICE repair keeps the same instance.
            if (signal.Action != ChatCallAction.Join || signal.Member is null) return;
            RetireLink(link);
            link = null;
        }
        pendingJoins?.Remove(contact.Id);
        StartMedia();
        bool offerer = string.CompareOrdinal(messenger.Id, contact.Id) < 0;
        if (link is null)
        {
            link = new Link(contact, offerer ? Phase.Offering : Phase.WaitingOffer)
            {
                Member = signal.Member, Generation = linkGenerations.GetValueOrDefault(contact.Id), ScreenAudio = signal.ScreenAudio
            };
            links.Add(contact.Id, link);
        }
        if (signal.Action == ChatCallAction.Join && !await Send(contact.Id, ChatCallAction.Ready))
        {
            if (links.TryGetValue(contact.Id, out var current) && current == link && !link.Established)
                LinkFailed(link,"Не удалось передать подтверждение входа в группу.");
            return;
        }
        if (!ended && offerer && links.TryGetValue(contact.Id, out var live) && live == link && link.Phase == Phase.Offering)
            Offer(link);
    }

    void Offer(Link link)
    {
        link.Phase = Phase.WaitingAnswer;
        _ = ApplyDescription(link, "offer", null, link.Revision);
    }

    void StartMedia()
    {
        if (browser is not null) return;
        if (embedded == null && !window.IsLoaded) TryEmbed(false);
        content.Children.Clear();
        var loading = Label("Подключаем звонок…", 13, Muted);
        loading.HorizontalAlignment = HorizontalAlignment.Center;
        loading.VerticalAlignment = VerticalAlignment.Center;
        browser = new LocalCallBrowser(messenger.Profile.Name, Title, BrowserEvent, Fail);
        DockChanged?.Invoke();
        content.Children.Add(browser.View);
        content.Children.Add(loading);
        // A composition WebView can stay visible to the DOM while WPF is minimized.
        // Publish the current state before pending offers are delivered to the page.
        window.StateChanged += (_, _) => PublishVisibility();
        content.IsVisibleChanged += (_, _) => PublishVisibility();
        browser.Ready += () =>
        {
            OrbitDiagnostics.Record("call","webview","ready");
            content.Children.Remove(loading);
            PublishVisibility();
        };
        window.Height = Math.Max(window.Height, 470);
        window.MinHeight = 270;
        window.Width = Math.Max(window.Width, room is null ? 560 : 640);
        if (embedded == null && !window.IsVisible) window.Show();
        _ = browser.Initialize();
    }

    void SetVideoExpanded(bool expanded)
    {
        if (embedded != null) { embedded.ExpandLocalCall(expanded); return; }
        if (expanded)
        {
            if (ended || windowedBounds.HasValue || window.WindowState == WindowState.Minimized ||
                window.RestoreBounds.IsEmpty) return;
            windowedBounds = window.RestoreBounds;
            windowedState = window.WindowState;
            window.WindowState = WindowState.Normal;
            if (!Native.CenterInWorkArea(new WindowInteropHelper(window).Handle, .85)) SetVideoExpanded(false);
            return;
        }

        if (windowedBounds is not { } bounds) return;
        windowedBounds = null;
        if (window.WindowState != WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Left = bounds.Left;
        window.Top = bounds.Top;
        window.Width = bounds.Width;
        window.Height = bounds.Height;
        if (window.WindowState != WindowState.Minimized) window.WindowState = windowedState;
    }

    void SetSpeaker(Link? peer = null, bool local = false)
    {
        speakingPeer = peer;
        var name = peer?.Peer.DisplayName ?? (local ? messenger.Profile.Name : null);
        if (CurrentSpeaker == name) return;
        CurrentSpeaker = name;
        SpeakerChanged?.Invoke();
    }

    async void BrowserEvent(CallBrowserEvent message)
    {
        if (ended) return;
        if (HandleMobileVoiceEvent(message)) return;
        if (message.Type == "end") { window.Close(); return; }
        if (message.Type == "screen-view")
        {
            SetVideoExpanded(message.Show);
            return;
        }
        if (message.Type == "audio-paused")
        {
            if (PlaybackPaused != message.Show)
            {
                PlaybackPaused = message.Show;
                DockChanged?.Invoke();
            }
            return;
        }
        if (message.Type == "mute-state")
        {
            if (MicMuted != message.LocalMuted)
            {
                MicMuted = message.LocalMuted;
                if (MicMuted) phoneSpeaking = false;
                if (MicMuted && speakingPeer is null) SetSpeaker();
                DockChanged?.Invoke();
            }
            return;
        }
        if (message.Type == "voice-activity")
        {
            ReceivePhoneSpeaker(message);
            return;
        }
        if (message.Type == "overlay")
        {
            string? speaker = message.Show ? message.Peers.FirstOrDefault(peer => peer.Speaking && !peer.Muted &&
                links.TryGetValue(peer.Id, out var link) && link.Phase == Phase.Connected)?.Id : null;
            SetSpeaker(speaker is null ? null : links[speaker], message.Show && message.LocalSpeaking && !message.LocalMuted);
            if (!message.Show || !LocalCallBrowser.OverlayEnabled || !links.Values.Any(link => link.Phase == Phase.Connected)) { overlay?.Hide(); return; }
            overlay ??= new LocalCallOverlay(embedded ?? window, messenger.Profile.Name);
            var active = message.Peers.Where(peer => links.TryGetValue(peer.Id, out var link) && link.Phase == Phase.Connected)
                .Select(peer => new CallOverlayRow(links[peer.Id].Peer.DisplayName, peer.Muted, peer.Speaking));
            overlay.Update(message.LocalMuted, message.LocalSpeaking, active, message.Overlay ?? CallOverlayOptions.Default);
            return;
        }
        if (message.Peer is not { } peerId || !links.TryGetValue(peerId, out var current) ||
            message.Revision != current.Revision || message.Generation != current.Generation) return;
        switch (message.Type)
        {
            case "offer" when current.Phase == Phase.WaitingAnswer:
                if (!await Send(peerId, ChatCallAction.Offer, message.Sdp)) LinkFailed(current);
                break;
            case "answer" when current.Phase == Phase.Answering:
                current.Phase = Phase.Connecting;
                if (!await Send(peerId, ChatCallAction.Answer, message.Sdp) && current.Phase != Phase.Connected)
                    LinkFailed(current);
                break;
            case "repair-offer" when current.Phase == Phase.Reconnecting && current.WaitingForRepairAnswer:
                _ = Send(peerId, ChatCallAction.RepairOffer, message.Sdp, message.Revision, current.ResetMedia);
                break;
            case "repair-answer" when current.Phase == Phase.Reconnecting && !OffersRepair(current):
                _ = Send(peerId, ChatCallAction.RepairAnswer, message.Sdp, message.Revision);
                break;
            case "connected" when current.Phase is Phase.Connecting or Phase.Connected ||
                current.Phase == Phase.Reconnecting && !current.WaitingForRepairAnswer:
                LinkConnected(current);
                break;
            case "disconnected" or "failed" when current.Established:
                BeginRecovery(current);
                break;
            case "failed":
                LinkFailed(current);
                break;
        }
    }

    void LinkFailed(Link link,string? reason=null)
    {
        if (ended || !links.TryGetValue(link.Peer.Id, out var current) || current != link) return;
        OrbitDiagnostics.Record("call",link.Deadline <= DateTime.UtcNow ? "link-timeout" : "link-failed",
            link.Phase switch
            {
                Phase.WaitingOffer => "waiting-offer", Phase.WaitingAnswer => "waiting-answer",
                Phase.Offering => "offering", Phase.Answering => "answering", Phase.Connecting => "connecting",
                Phase.Reconnecting => "recovering", _ => "connected"
            });
        if (room is null) Fail(wasConnected || rejoiningDirect.HasValue
            ? "Не удалось восстановить связь." : "Не удалось установить прямую связь.");
        else
        {
            if (!link.Established) groupIssue=link.Peer.DisplayName+" · "+(reason??(link.Phase switch
            {
                Phase.WaitingOffer or Phase.WaitingAnswer => "Не завершён обмен параметрами звонка. Проверьте прямую связь с участником.",
                _ => "Участник ответил, но звук не подключился. Проверьте соединение в «Сетях» и войдите повторно."
            }));
            Drop(link.Peer.Id);
            if (!wasConnected && links.Count==0 && groupIssue!=null)
            {
                // Other contacts may still join. Bound the empty room wait
                // after a failed handshake and preserve the original cause.
                idleDeadline=DateTime.UtcNow.AddSeconds(8);
                embedded?.ShowCallResult(groupIssue);
            }
        }
    }

    void Drop(string peer)
    {
        if (!links.Remove(peer, out var link)) return;
        if (speakingPeer == link || links.Values.All(other => other.Phase != Phase.Connected)) SetSpeaker();
        linkGenerations[peer] = link.Generation + 1;
        browser?.Post(new { type = "drop", peer, generation = link.Generation });
        if (links.Values.All(link => link.Phase != Phase.Connected)) overlay?.Hide();
        if (links.Count == 0) idleDeadline = DateTime.UtcNow.AddSeconds(40);
        DockChanged?.Invoke();
    }

    Task<bool> Send(string peer, ChatCallAction action, string? sdp = null, int revision = 0, bool resetMedia = false) =>
        messenger.SendCall(peer, session, action, sdp, token, room?.Id, revision,
            member: room is null ? null : memberInstance, target: links.GetValueOrDefault(peer)?.Member,
            resetMedia: resetMedia);

    IEnumerable<string> Targets() => room?.Members.Where(id => id != messenger.Id) ?? new[] { caller!.Id };

    sealed class PendingJoin
    {
        internal int Attempts;
        internal long RetryAt;
    }

    // Only an explicit answer or entry to an existing room can start this retry window.
    // The transport ACK does not prove that the remote call processed JOIN. A matching
    // READY, crossed JOIN or END retires that peer even while its send is still pending.
    async Task<bool> JoinGroup()
    {
        var profile = messenger.Profile;
        var pending = Targets().Where(peer => profile.Contacts.Any(c => c.Id == peer) && !messenger.IsBlocked(peer))
            .ToDictionary(peer => peer, _ => new PendingJoin(), StringComparer.Ordinal);
        if (pending.Count == 0)
        {
            OrbitDiagnostics.Record("group","join-call","no-contacts");
            groupIssue="Нет подтверждённых контактов. Добавьте участника звонка через «Сети» и повторите.";
            return false;
        }
        pendingJoins = pending;
        OrbitDiagnostics.Record("group","join-call","start",pending.Count);
        joinDeadline = Environment.TickCount64 + 35000;
        await Task.WhenAll(pending.Select(row => SendJoin(row.Key, row.Value)));
        return !ended && (links.Count > 0 || pending.Count > 0);
    }

    async Task SendJoin(string peer, PendingJoin pending)
    {
        pending.RetryAt = long.MaxValue;
        pending.Attempts++;
        bool delivered = await Send(peer, ChatCallAction.Join);
        OrbitDiagnostics.Record("group","join-request",delivered ? "ack" : "no-receipt",pending.Attempts);
        joinDelivered |= delivered;
        // Never add a removed entry back after an asynchronous send.
        pending.RetryAt = Environment.TickCount64 + ((delivered ? 3000L : 1500L) << (pending.Attempts - 1));
    }

    void RetryGroupJoin(ChatProfile profile)
    {
        if (pendingJoins is not { } pending) return;
        long now = Environment.TickCount64;
        if (now >= joinDeadline) { pendingJoins = null; return; }
        foreach (var (peer, attempt) in pending)
        {
            if (links.ContainsKey(peer) || messenger.IsBlocked(peer) || !profile.Contacts.Any(c => c.Id == peer) ||
                attempt.Attempts >= 4)
                pending.Remove(peer);
            else if (messenger.Listening && now >= attempt.RetryAt)
                _ = SendJoin(peer, attempt);
        }
        if (pending.Count == 0) pendingJoins = null;
    }

    async Task<bool> Broadcast(ChatCallAction action)
    {
        var results = await Task.WhenAll(Targets().Select(peer => Send(peer, action)));
        return results.Any(value => value);
    }

    void Tick()
    {
        if (ended) return;
        CheckMobileVoice();
        var profile = messenger.Profile;
        // Enabled controls LAN listeners only. An Orbit call can start with LAN
        // off and must keep its normal reconnect deadline across route changes.
        // Preserve the explicit LAN switch-off action for LAN-only calls.
        bool disabledLan = lanEnabled && !profile.Enabled;
        lanEnabled = profile.Enabled;
        if ((disabledLan && !Targets().Any(messenger.HasOrbitRoute)) ||
            (room is null && (messenger.IsBlocked(caller!.Id) ||
            profile.Contacts.All(contact => contact.Id != caller!.Id))) ||
            (room is not null && !profile.Groups.Any(group => group.Id == room.Id && group.State == ChatGroupState.Joined)))
        {
            Fail("Звонок отключён.");
            return;
        }
        var now = DateTime.UtcNow;
        foreach (var link in links.Values.ToArray())
        {
            if (ended) return;
            if (link.Deadline <= now || messenger.IsBlocked(link.Peer.Id) ||
                profile.Contacts.All(contact => contact.Id != link.Peer.Id)) LinkFailed(link);
            else TickRecovery(link, now);
        }
        if (!ended && now < idleDeadline) RetryGroupJoin(profile);
        if (!ended && links.Count == 0 && now >= idleDeadline)
        {
            OrbitDiagnostics.Record("call","idle-timeout",wasConnected ? "empty" :
                joinDelivered ? "join-not-confirmed" : "no-response");
            Fail(wasConnected ? "В звонке больше нет участников." :
                room!=null && (joiningGroup || incoming && joined || groupIssue!=null) ? GroupFailure :
                "Никто не ответил или прямой маршрут недоступен.");
        }
    }

    internal void Fail(string message, bool runtimeFailure = false)
    {
        if (ended) return;
        FailureMessage = message;
        OrbitDiagnostics.Record("call","failed",runtimeFailure ? "webview" : wasConnected ? "interrupted" : "setup");
        if (!window.IsVisible)
        {
            embedded?.ShowCallResult(message, runtimeFailure);
            window.Close();
            return;
        }
        SetVideoExpanded(false);
        Stop();
        content.Children.Clear();
        var box = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(13) };
        box.Children.Add(Label(Title, 20, Text, true));
        var information = Label(message, 13, Muted);
        information.TextWrapping = TextWrapping.Wrap;
        information.Margin = new Thickness(0, 8, 0, 13);
        box.Children.Add(information);
        var actions = new WrapPanel();
        if (runtimeFailure)
        {
            var help = WebView2Recovery.HelpButton();
            help.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(help);
        }
        var dismiss = Button(Label("Закрыть", 12, runtimeFailure ? Text : Dark, true), window.Close,
            runtimeFailure ? Chrome(ThemeTone.Control, "#484D6080") : OrbitPalette.Accent);
        dismiss.HorizontalAlignment = HorizontalAlignment.Left;
        actions.Children.Add(dismiss);
        box.Children.Add(actions);
        content.Children.Add(box);
        window.Height = 244;
        if (runtimeFailure) return;
        var dismissTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromSeconds(10) };
        dismissTimer.Tick += (_, _) => { dismissTimer.Stop(); window.Close(); };
        window.Closed += (_, _) => dismissTimer.Stop();
        dismissTimer.Start();
    }

    internal void Shutdown()
    {
        if (!ended) window.Close();
    }

    void Stop()
    {
        if (ended) return;
        OrbitDiagnostics.Record("call","end",FailureMessage != null ? "failed" :
            ringing ? "unanswered" : wasConnected ? "connected" : "before-media");
        ended = true;
        if (embedded != null)
        {
            embedded.Closed -= CenterClosed;
            embedded.StateChanged -= CenterState;
            embedded.ReleaseLocalCall(content);
            embedded = null;
        }
        pendingJoins = null;
        if (room is not null) messenger.RetireGroupCall(session);
        else messenger.RetireDirectCall(session);
        timer.Stop();
        StopPhoneSpeaker();
        overlay?.Close();
        CloseMobileVoice();
        browser?.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
        if (sendEnd)
        {
            var recipients = ringing && caller is not null ? new[] { caller.Id } : Targets();
            foreach (string peer in recipients)
                _ = messenger.SendCall(peer, session, ChatCallAction.End, null, CancellationToken.None, room?.Id,
                    member: room is null ? null : memberInstance, target: links.GetValueOrDefault(peer)?.Member);
        }
        closed(this);
    }
}
