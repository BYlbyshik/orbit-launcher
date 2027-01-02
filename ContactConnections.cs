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
        OrbitDiagnostics.Record("coordinator","check","start");
        // Settings checks do not need a browser, a renderer or a permanent child process.
        TransportSession? probe = null;
        string step = "address";
        try
        {
            server = ContactServer.Origin(server);
            step = "start-core";
            probe = session == null ? new TransportSession() : null;
            var endpoint = await (probe ?? session!).Ready.WaitAsync(token)
                ?? throw new InvalidOperationException("Сетевой модуль недоступен.");
            step = "health";
            await ContactControl.Request(endpoint, new { Action = "check", Server = server }, token);
            step = "identity";
            var secret = service.Profile.Coordinator?.Secret is { Length: 44 } saved ? saved :
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var result = await ContactControl.Request(endpoint, new { Action = "key", Secret = secret }, token);
            if (result.Key is not { Length: 44 } key || Convert.FromBase64String(key).Length != 32)
                throw new InvalidOperationException("Не удалось подготовить код устройства.");
            OrbitDiagnostics.Record("coordinator","check","ready");
            return new(server,secret,key);
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) OrbitDiagnostics.Record("coordinator",step,"cancelled");
            else OrbitDiagnostics.Failure("coordinator",step,ex);
            throw;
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
        OrbitDiagnostics.Record("direct","contact","closed");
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
            else if (!automatic)
            {
                OrbitDiagnostics.Record("direct","contact","busy");
                report("Завершите текущее прямое подключение и повторите.");
            }
            return;
        }
        int attempt = ++contactAttempt;
        string step = "local-probe";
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
                    try
                    {
                        if (await service.Ping(id, probe.Token))
                        {
                            OrbitDiagnostics.Record("direct","local-probe","reachable");
                            return;
                        }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    if (!token.IsCancellationRequested)
                        OrbitDiagnostics.Record("direct","local-probe",probe.IsCancellationRequested ? "timeout" : "no-response");
                }
                if (!selected()) return;
            }
            if (!Authorized() || contactTarget != null || State.Verified || pending != null) return;
            OrbitDiagnostics.Record("direct","contact",automatic ? "auto" : "manual");
            step = "start-core";
            Status("Проверяем координатор…");
            var endpoint = await ContactEndpoint(token);
            if (!Authorized() || contactTarget != null || State.Verified || pending != null) return;
            contactTarget = target;
            ContactReply state;
            step = "connect";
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
            string? last = null, previousPhase = null;
            step = "status";
            while (Authorized() && contactTarget == target && session?.Ready.IsCompletedSuccessfully == true &&
                session.Ready.Result == endpoint)
            {
                if (state.Phase == "off")
                {
                    OrbitDiagnostics.Record("direct","contact","off");
                    contactTarget = null; mobileContact = false; Status("Прямое подключение завершено."); return;
                }
                if (state.Peer != id)
                {
                    OrbitDiagnostics.Record("direct","contact","wrong-peer");
                    throw new InvalidOperationException("Ответ не соответствует выбранному контакту.");
                }
                if (previousPhase != state.Phase)
                {
                    previousPhase = state.Phase;
                    OrbitDiagnostics.Record("direct","contact",state.Phase switch
                    {
                        "waiting" => "waiting", "connecting" => "connecting", "online" => "online",
                        "error" => "error", _ => "unknown"
                    });
                }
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
        catch (Exception ex) when (OrbitSession.ChatError(ex))
        {
            if (token.IsCancellationRequested) OrbitDiagnostics.Record("direct",step,"cancelled");
            else OrbitDiagnostics.Failure("direct",step,ex);
            Status(ex.Message);
        }
        finally
        {
            if (!closed && contactAttempt == attempt && contactTarget == target) CloseContact();
        }
    }
}
