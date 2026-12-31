using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class TransportWindow
{
    // One direct panel. Rooms, LAN chats and VPN connections have independent lifetimes.
    ContactPin? contactTarget;
    bool mobileContact;
    int contactAttempt;
    internal bool UsingContact(string id) => contactTarget?.Id == id;
    internal string? DirectMobile => mobileContact && State.Verified && !State.Paused ? contactTarget?.Id : null;

    async Task<TransportAddress> ContactEndpoint(CancellationToken token)
    {
        if (closed) throw new OperationCanceledException();
        if (session == null) Open();
        var active = session ?? throw new InvalidOperationException("Не удалось запустить сетевой модуль.");
        var address = await active.Ready.WaitAsync(token);
        if (address == null || active != session) throw new InvalidOperationException("Сетевой модуль недоступен.");
        return address;
    }

    internal async Task<ContactServer> CheckContactServer(LocalMessenger service, string server, CancellationToken token)
    {
        server = ContactServer.Origin(server);
        // Settings checks do not need a browser, a renderer or a permanent child process.
        var probe = session == null ? new TransportSession() : null;
        try
        {
            var endpoint = await (probe ?? session!).Ready.WaitAsync(token)
                ?? throw new InvalidOperationException("Сетевой модуль недоступен.");
            await ContactControl.Request(endpoint, new { Action = "check", Server = server }, token);
            var secret = service.Profile.Coordinator?.Secret is { Length: 44 } saved ? saved :
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var result = await ContactControl.Request(endpoint, new { Action = "key", Secret = secret }, token);
            if (result.Key is not { Length: 44 } key || Convert.FromBase64String(key).Length != 32)
                throw new InvalidOperationException("Не удалось подготовить код устройства.");
            return new(server,secret,key);
        }
        finally { probe?.Stop(); }
    }

    internal void CheckContactAccess(LocalMessenger service)
    {
        if (contactTarget is { } target && service.DirectPin(target.Id) != target) CloseContact();
    }

    internal void CloseContact()
    {
        ++contactAttempt;
        if (contactTarget == null) return;
        contactTarget = null;
        mobileContact = false;
        Stop(); // Cancels long polls and tears down the old peer before changing trust or origin.
    }

    internal bool ShowDirectMobile(string id)
    {
        if (id != DirectMobile || NativePeer(DirectThread) != null) return false;
        SelectThread(DirectThread, media:true);
        return true;
    }

    internal async Task ConnectContact(LocalMessenger service, string id, bool automatic,
        Func<bool> selected, Action<string> report, CancellationToken token)
    {
        if (closed || service.DirectPin(id) is not { } target || service.ActiveCoordinator is not { } config) return;
        if (contactTarget != null || State.Verified || State.HasCall || pending != null)
        {
            if (UsingContact(id))
            {
                if (!ShowDirectMobile(id) && selected() && !State.Verified)
                    report("Подключаемся. Откройте беседу на обоих устройствах.");
            }
            else if (!automatic) report("Завершите текущее прямое подключение и повторите.");
            return;
        }
        int attempt = ++contactAttempt;
        bool Authorized() => !closed && !token.IsCancellationRequested && contactAttempt == attempt &&
            service.DirectPin(id) == target && service.ActiveCoordinator == config;
        void Status(string text) { if (selected() && Authorized()) report(text); }
        try
        {
            if (automatic)
            {
                if (service.Online(id)) return;
                if (service.Listening)
                {
                    using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
                    probe.CancelAfter(2200);
                    try { if (await service.Ping(id, probe.Token)) return; }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                }
                if (!selected()) return;
            }
            if (!Authorized() || contactTarget != null || State.Verified || pending != null) return;
            Status("Проверяем координатор…");
            var endpoint = await ContactEndpoint(token);
            if (!Authorized() || contactTarget != null || State.Verified || pending != null) return;
            contactTarget = target;
            ContactReply state;
            try
            {
                state = await ContactControl.Request(endpoint, new
                {
                    Action = "connect", config.Secret, config.Server, Self = service.Id, Peer = id, target.Key,
                    Stun = "stun:stun.l.google.com:19302"
                }, token);
            }
            catch
            {
                if (attempt == contactAttempt && !closed)
                {
                    if (State.Verified) contactTarget = null;
                    else CloseContact();
                }
                throw;
            }
            string? last = null;
            while (Authorized() && contactTarget == target && session?.Ready.IsCompletedSuccessfully == true &&
                session.Ready.Result == endpoint)
            {
                if (state.Phase == "off") { contactTarget = null; mobileContact = false; Status("Прямое подключение завершено."); return; }
                if (state.Peer != id) throw new InvalidOperationException("Ответ не соответствует выбранному контакту.");
                if (state.Detail != last)
                {
                    last = state.Detail;
                    Status(last ?? "Ожидаем друга. Откройте беседу на обоих устройствах.");
                }
                if (state.Phase == "online" && State.Verified && !State.Paused && state.Platform == "android" && !mobileContact)
                {
                    mobileContact = true;
                    TrimChats(false);
                    InboxChanged();
                    if (selected() && IsVisible && localVisible) ShowDirectMobile(id);
                }
                await Task.Delay(state.Phase == "online" ? 3500 : 1100, token);
                if (!Authorized() || session == null) break;
                state = await ContactControl.Request(endpoint, new { Action = "status" }, token);
            }
        }
        catch (Exception ex) when (OrbitSession.ChatError(ex)) { Status(ex.Message); }
        finally
        {
            if (!closed && contactAttempt == attempt && contactTarget == target) CloseContact();
        }
    }
}
