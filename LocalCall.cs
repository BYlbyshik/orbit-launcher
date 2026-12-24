using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    LocalCall? localCall;

    async void CallContact(string? peer)
    {
        if (exiting || preview || peer is null) return;
        try
        {
            var service = await GetLocalChat();
            if (!service.Listening || service.Profile.Contacts.FirstOrDefault(contact => contact.Id == peer) is not { } target)
                return;
            if (localCall is { } current)
            {
                current.Focus();
                return;
            }
            var call = new LocalCall(service, target, Guid.NewGuid(), incoming: false, CallClosed);
            localCall = call;
            call.Show();
            if (!await call.Start() && ReferenceEquals(localCall, call)) call.Fail("Не удалось связаться с контактом.");
        }
        catch (Exception ex) when (ChatError(ex)) { if (!exiting) Report(ex.Message); }
    }

    void OnCallSignal(ChatCallSignal signal)
    {
        if (launcher.Dispatcher.HasShutdownStarted) return;
        _ = launcher.Dispatcher.InvokeAsync(() =>
        {
            if (exiting || localChat is not { Listening: true } service) return;
            if (localCall is { } call && call.Matches(signal))
            {
                call.Receive(signal);
                return;
            }
            if (signal.Action != ChatCallAction.Invite ||
                service.Profile.Contacts.FirstOrDefault(contact => contact.Id == signal.Peer) is not { } contact) return;
            if (localCall is not null)
            {
                _ = service.SendCall(contact.Id, signal.Session, ChatCallAction.End, null, CancellationToken.None);
                return;
            }
            var invitation = new LocalCall(service, contact, signal.Session, incoming: true, CallClosed);
            localCall = invitation;
            invitation.Show();
        }, DispatcherPriority.Background);
    }

    void CallClosed(LocalCall call)
    {
        if (ReferenceEquals(localCall, call)) localCall = null;
    }
}

sealed class LocalCall
{
    enum Phase { Calling, Ringing, Offering, WaitingForOffer, WaitingForAnswer, Answering, Connecting, Connected, Ended }

    readonly LocalMessenger messenger;
    readonly ChatContact peer;
    readonly Guid session;
    readonly Action<LocalCall> closed;
    readonly Window window;
    readonly TextBlock status;
    readonly StackPanel prompt;
    readonly Grid content;
    readonly DispatcherTimer timer;
    readonly CancellationTokenSource lifetime = new();
    readonly CancellationToken token;
    LocalCallBrowser? browser;
    LocalCallOverlay? overlay;
    Phase phase;
    DateTime deadline;
    bool sendEnd = true;
    bool wasConnected;

    internal LocalCall(LocalMessenger messenger, ChatContact peer, Guid session, bool incoming, Action<LocalCall> closed)
    {
        this.messenger = messenger;
        this.peer = peer;
        this.session = session;
        this.closed = closed;
        token = lifetime.Token;
        phase = incoming ? Phase.Ringing : Phase.Calling;
        deadline = DateTime.UtcNow.AddSeconds(42);
        window = new Window
        {
            Title = "Звонок Orbit · " + peer.Name, Width = 480, Height = 248, MinWidth = 390, MinHeight = 210,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowActivated = !incoming,
            Background = Chrome(ThemeTone.Window, "#182137"), Foreground = Text, FontFamily = new("Segoe UI")
        };
        window.SourceInitialized += (_, _) => Native.SetDarkTitle(window, !OrbitPalette.IsLight);
        window.Closed += (_, _) => Close();
        content = new Grid { Margin = new Thickness(12) };
        window.Content = content;
        var card = Panel(Chrome(ThemeTone.Surface, "#A72C3B55"), 16, new Thickness(16),
            Chrome(ThemeTone.Edge, "#334F6483"));
        content.Children.Add(card);
        prompt = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        card.Child = prompt;
        prompt.Children.Add(Label(peer.Name, 23, Text, true));
        status = Label(incoming ? "Входящий звонок" : "Вызываем контакт…", 13, Muted);
        status.Margin = new Thickness(0, 5, 0, 14);
        prompt.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        prompt.Children.Add(actions);
        if (incoming)
        {
            var answer = Button(Label("Ответить", 12, Dark, true), async () => await Answer(), OrbitPalette.Accent);
            answer.Margin = new Thickness(0, 0, 6, 0);
            actions.Children.Add(answer);
        }
        actions.Children.Add(Button(Label(incoming ? "Отклонить" : "Отменить", 12, Text), window.Close,
            Chrome(ThemeTone.Control, "#50476285")));
        timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => Tick();
    }

    internal void Show() { window.Show(); timer.Start(); }
    internal void Focus()
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    internal bool Matches(ChatCallSignal signal) => signal.Session == session && signal.Peer == peer.Id;
    internal Task<bool> Start() => Send(ChatCallAction.Invite);

    async Task Answer()
    {
        if (phase != Phase.Ringing) return;
        phase = Phase.WaitingForOffer;
        deadline = DateTime.UtcNow.AddSeconds(38);
        StartMedia();
        if (!await Send(ChatCallAction.Accept)) Fail("Не удалось ответить на звонок.");
    }

    internal void Receive(ChatCallSignal signal)
    {
        if (phase == Phase.Ended) return;
        switch (signal.Action)
        {
            case ChatCallAction.Accept when phase == Phase.Calling:
                phase = Phase.Offering;
                deadline = DateTime.UtcNow.AddSeconds(38);
                StartMedia();
                browser!.Post(new { type = "offer" });
                break;
            case ChatCallAction.Offer when phase == Phase.WaitingForOffer:
                phase = Phase.Answering;
                browser!.Post(new { type = "answer", sdp = signal.Description });
                break;
            case ChatCallAction.Answer when phase == Phase.WaitingForAnswer:
                phase = Phase.Connecting;
                browser!.Post(new { type = "connect", sdp = signal.Description });
                break;
            case ChatCallAction.End:
                sendEnd = false;
                Fail(wasConnected ? "Звонок завершён." : "Контакт завершил вызов.");
                break;
        }
    }

    void StartMedia()
    {
        content.Children.Clear();
        var loading = Label("Подключаем звонок…", 13, Muted);
        loading.HorizontalAlignment = HorizontalAlignment.Center;
        loading.VerticalAlignment = VerticalAlignment.Center;
        browser = new LocalCallBrowser(messenger.Profile.Name, peer.Name, BrowserEvent, Fail);
        content.Children.Add(browser.View);
        content.Children.Add(loading);
        browser.Ready += () => content.Children.Remove(loading);
        window.Height = 470;
        window.MinHeight = 270;
        window.Width = 560;
        _ = browser.Initialize();
    }

    async void BrowserEvent(CallBrowserEvent message)
    {
        if (phase == Phase.Ended) return;
        switch (message.Type)
        {
            case "offer" when phase == Phase.Offering:
                phase = Phase.WaitingForAnswer;
                if (!await Send(ChatCallAction.Offer, message.Sdp)) Fail("Не удалось установить прямую связь.");
                break;
            case "answer" when phase == Phase.Answering:
                phase = Phase.Connecting;
                if (!await Send(ChatCallAction.Answer, message.Sdp) && phase != Phase.Connected)
                    Fail("Контакт не получил ответ.");
                break;
            case "connected" when phase is Phase.Connecting or Phase.Connected:
                phase = Phase.Connected;
                wasConnected = true;
                deadline = DateTime.MaxValue;
                break;
            case "disconnected" when phase == Phase.Connected:
                deadline = DateTime.UtcNow.AddSeconds(20);
                break;
            case "failed":
                Fail("Не удалось передать голос или видео по прямому маршруту.");
                break;
            case "end":
                window.Close();
                break;
            case "overlay" when phase == Phase.Connected:
                if (!message.Show) { overlay?.Hide(); break; }
                overlay ??= new LocalCallOverlay(messenger.Profile.Name, peer.Name);
                overlay.Update(message);
                break;
        }
    }

    Task<bool> Send(ChatCallAction action, string? sdp = null) =>
        messenger.SendCall(peer.Id, session, action, sdp, token);

    void Tick()
    {
        if (phase == Phase.Ended) return;
        if (!messenger.Listening || messenger.Profile.Contacts.All(contact => contact.Id != peer.Id))
        {
            Fail("Звонок отключён.");
            return;
        }
        if (DateTime.UtcNow >= deadline)
            Fail(wasConnected ? "Связь прервалась." : "Контакт не ответил или прямой маршрут недоступен.");
    }

    internal void Fail(string message)
    {
        if (phase == Phase.Ended) return;
        Stop();
        content.Children.Clear();
        var box = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(13) };
        box.Children.Add(Label(peer.Name, 20, Text, true));
        var information = Label(message, 13, Muted);
        information.TextWrapping = TextWrapping.Wrap;
        information.Margin = new Thickness(0, 8, 0, 13);
        box.Children.Add(information);
        var dismiss = Button(Label("Закрыть", 12, Dark, true), window.Close, OrbitPalette.Accent);
        dismiss.HorizontalAlignment = HorizontalAlignment.Left;
        box.Children.Add(dismiss);
        content.Children.Add(box);
        window.Height = 244;
        var dismissTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromSeconds(10) };
        dismissTimer.Tick += (_, _) => { dismissTimer.Stop(); window.Close(); };
        window.Closed += (_, _) => dismissTimer.Stop();
        dismissTimer.Start();
    }

    internal void Shutdown() => window.Close();

    void Close() => Stop();

    void Stop()
    {
        if (phase == Phase.Ended) return;
        phase = Phase.Ended;
        timer.Stop();
        overlay?.Close();
        browser?.Dispose();
        lifetime.Cancel();
        lifetime.Dispose();
        if (sendEnd) _ = messenger.SendCall(peer.Id, session, ChatCallAction.End, null, CancellationToken.None);
        closed(this);
    }
}
