using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// All application state is serialized by the window's dispatcher. The network
// requests themselves are asynchronous. Only a previously approved direct peer
// can participate. This controller has no command to start an OS adapter.
sealed partial class NetworkCoordination : IDisposable
{
    internal delegate Task<GroupStatus?> Command(string action, string code, string peer, string ticket, string session);
    readonly Command command;
    readonly string folder;
    readonly Func<string,NetworkBotClient> factory;
    sealed class PendingBinding(string ticket,CoordinationBinding key)
    {
        internal readonly string Ticket=ticket;
        internal readonly CoordinationBinding Key=key;
        internal readonly long Expiry=Now+180;
        internal string Acknowledged="";
        internal bool Sending, Automatic;
    }
    readonly Dictionary<string,PendingBinding> waiting = new();
    readonly Dictionary<string,long> nextTry = new();
    readonly Dictionary<string,int> attempts = new();
    // The group engine has one pending ticket. Presence probes never reserve
    // it. Keep at most one authenticated request per binding while it is busy.
    readonly Dictionary<string,(string Run,long Until)> probes = new();
    readonly Dictionary<string,(CoordinationSignal Signal,long Order)> queued = new();
    readonly Dictionary<string,long> lastReply = new();
    long order;
    readonly Queue<NetworkBotMessage> received = new();
    readonly HashSet<string> linked = new();
    GroupStatus state = new();
    CoordinationProfile profile = new();
    NetworkBotClient? bot;
    CancellationTokenSource? lifetime;
    Attempt? current;
    bool closed, running, loaded;
    long nextSend, rateUntil, recentOutage, lastConflictRetry;
    CancellationTokenSource? wakeVerify, wakeReconnect;

    sealed class Attempt(CoordinationPeer peer, string run, string ticket, long expiry)
    {
        internal readonly CoordinationPeer Peer = peer;
        internal readonly string Run = run, Ticket = ticket;
        internal readonly long Expiry = expiry;
        internal long ProgressUntil = Now+30;
        internal string? Answer, Proof;
        internal bool CardSent, Finished, ProofSent, Compared, Resend, Stale;
    }

    internal string Status { get; private set; } = "Выключено";
    internal bool Enabled => profile.Enabled;
    internal bool Startup => profile.Startup;
    internal bool AutoBind => profile.AutoBind;
    readonly Dictionary<string,string> offeredBinding = new();

    internal void SetAutoBind(bool enabled)
    {
        if (closed || !Connected || state.Revoked || !profile.Fits(state)) return;
        profile.AutoBind=enabled;
        offeredBinding.Clear();
        if (!enabled)
            foreach (var id in waiting.Where(e=>e.Value.Automatic).Select(e=>e.Key).ToArray())
                waiting.Remove(id);
        if (!Save()) return;
        Changed?.Invoke();
        OfferBindings();
    }

    void OfferBindings()
    {
        if (!Connected || !profile.AutoBind || !CanCoordinate || visit!=null) return;
        foreach (var member in state.Members)
        {
            if (!member.Linked || !member.Approved || member.Ticket.Length==0 ||
                profile.ManualOnly.Contains(member.ID) || Waiting(member.ID) || Peer(member.ID)!=null ||
                offeredBinding.GetValueOrDefault(member.ID)==member.Ticket) continue;
            offeredBinding[member.ID]=member.Ticket;
            _=Bind(member.ID,automatic:true);
        }
    }
    internal void SetStartup(bool run)
    {
        if (!profile.Enabled) return;
        profile.Startup=run;
        if (Save()) Changed?.Invoke();
    }
    internal NetworkBotProxy Proxy => profile.Proxy;

    // Change only this room's Bot API transport. Existing Orbit peers, grants
    // and pairings remain intact. Auto-retries use the same selected route.
    internal string SetProxy(NetworkBotProxy proxy)
    {
        if (closed || state.Revoked || !loaded || state.Joining || Visiting || Busy && !profile.Enabled)
            return "Завершите текущее подключение или приглашение и повторите.";
        if (!proxy.TryNormalize(out var choice,out var problem)) return problem;
        var previous=profile.Proxy;
        if (choice==previous) return "";
        profile.Proxy=choice;
        if (!Save())
        {
            profile.Proxy=previous;
            return "Не удалось сохранить настройки. Проверьте доступ к профилю Windows.";
        }
        if (profile.Enabled && profile.Fits(state))
        {
            Halt();
            _=Enable("");
        }
        else Changed?.Invoke();
        return "";
    }

    internal bool Connected => bot != null;
    internal NetworkBot? Own => profile.Own;
    internal bool SameToken(string value) => value.Trim()==profile.Token;
    internal bool Busy { get; private set; }
    internal event Action? Changed;
    internal event Action? RecoveryChanged;
    internal Func<string,bool>? PreferLocal { get; set; }
    internal Func<bool>? ManualFlow { get; set; }
    internal Func<bool>? ServerEnabled { get; set; }
    internal bool AutoBusy => startingPeer!="" || current!=null;
    string startingPeer="";
    internal enum CheckPhase { Off, Token, Telegram, Webhook, Profile, Inbox }
    static string DiagnosticPhase(CheckPhase phase) => phase switch
    {
        CheckPhase.Token => "format", CheckPhase.Telegram => "get-me", CheckPhase.Webhook => "webhook",
        CheckPhase.Profile => "profile", CheckPhase.Inbox => "inbox", _ => "off"
    };
    static void RecordBotFailure(string action,Exception error)
    {
        if (error is NetworkBotException botError)
            OrbitDiagnostics.Record("bot",action,botError.DiagnosticReason,botError.DiagnosticStatus);
        else OrbitDiagnostics.Failure("bot",action,error);
    }

    static string DiagnosticSignal(string kind) => kind switch
    {
        "offer" => "offer", "answer" => "answer", "compare" => "compare", "knock" => "knock", _ => "other"
    };
    internal sealed record BotCheck(CheckPhase Phase, string Title, string Detail, string Route,
        long Started, bool Failed=false, long RetryAt=0);
    internal BotCheck Check { get; private set; }=new(CheckPhase.Off,"","","",0);
    internal string BotHealth => Check.Phase==CheckPhase.Off ? "Ваш бот выключен." :
        "Ваш бот · "+(Check.Failed?"проверка не удалась · ":"")+Check.Title+" · "+Check.Detail;
    internal string BotSummary => Check.Failed ? Check.RetryAt>0 ? "Повтор подключения в "+Clock(Check.RetryAt) :
        "Ошибка подключения бота" : Busy ? "Подключаем бота…" : "Бот отключён";
    readonly Dictionary<string,string> recoverySteps=new();
    readonly Dictionary<string,long> lastSignal=new();
    static string Clock(long seconds)=>DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("HH:mm:ss");
    // Keep connection diagnostics independent of peer, invitation and retry
    // messages. Nothing here is persisted or derived from untrusted API text.
    void Report(CheckPhase phase,string title,string detail,bool failed=false,long retryAt=0)
    {
        if (closed || (Check.Phase==phase && Check.Title==title && Check.Detail==detail &&
            Check.Failed==failed && Check.RetryAt==retryAt && Check.Route==Proxy.Title)) return;
        if (phase != Check.Phase || failed != Check.Failed)
            OrbitDiagnostics.Record("bot",DiagnosticPhase(phase),failed ? "failed" : phase == CheckPhase.Inbox ? "enabled" : "start");
        Check=new(phase,title,detail,Proxy.Title,Now,failed,retryAt);
        RecoveryChanged?.Invoke();
    }
    void Failure(CheckPhase phase,string reason,int delay=0)
    {
        string title=phase switch
        {
            CheckPhase.Token=>"Проверка токена и настроек",
            CheckPhase.Telegram=>"Запрос к Telegram · getMe",
            CheckPhase.Webhook=>"Проверка webhook · getWebhookInfo",
            CheckPhase.Profile=>"Сохранение на этом ПК",
            _=>"Приём сигналов · getUpdates"
        };
        Report(phase,title,reason,true,delay>0 ? Now+delay : 0);
        Show(phase==CheckPhase.Inbox ? "Ошибка приёма сигналов" : "Не удалось подключить бота");
    }
    // Keep only the latest local observation per binding. No codes, addresses,
    // exception strings or Telegram payloads belong in the diagnostics.
    void Step(CoordinationPeer p,string message)
    {
        if (closed || !profile.Peers.Contains(p)) return;
        recoverySteps[p.Member]=Clock(Now)+"  ·  "+message;
        RecoveryChanged?.Invoke();
    }
    internal string RecoveryStatus(string member)
    {
        if (Peer(member) is not {} p) return "Автосвязь через Telegram не настроена.";
        if (p.Paused) return "Автосвязь на паузе. Нажмите «Возобновить» для повторной попытки.";
        if (state.Members.Any(m=>m.ID==member&&m.Linked))
            return recoverySteps.GetValueOrDefault(member,"Прямая связь работает. Восстановление не требуется.");
        if (!Connected) return BotSummary+"  ·  Подробности вверху окна";
        if (!Authorized(p)) return "Для возврата нужно подтверждённое участие в сети.";
        var line=recoverySteps.GetValueOrDefault(member,"Ожидаем попытки восстановления.");
        if (lastSignal.TryGetValue(member,out var stamp))
            line+="\nПоследний проверенный сигнал друга в "+Clock(stamp)+".";
        if (state.Pending is null && nextTry.TryGetValue(member,out var retry) && retry>Now)
            line+=" Повтор не раньше "+Clock(Math.Max(retry,nextSend))+".";
        return line;
    }
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal NetworkCoordination(Command send, string folder, Func<string,NetworkBotClient>? factory = null)
    {
        command=send;
        this.folder=folder;
        this.factory=factory ?? (token=>new NetworkBotClient(token,profile.Proxy.CreateHandler()));
    }
    void Show(string status)
    {
        if (closed) return;
        Status=status;
        Changed?.Invoke();
    }
    internal CoordinationPeer? Peer(string id) => profile.Peers.FirstOrDefault(p=>p.Member==id);
    internal bool Waiting(string member) => waiting.ContainsKey(member);
    string Explain(Exception e) => e is NetworkBotException problem ? problem.Explain(Proxy.Mode) :
        "Не удалось выполнить действие. Проверьте настройки бота.";
    // Called on the dispatcher after the OS reports a stable interface.
    // Avoid waiting out an offline peer's backoff or an old long poll.
    // Paused bindings, manual invitations and a live edge are never reset.
    internal void NetworkRestored()
    {
        if (closed || lifetime is null || state.Revoked || !profile.Enabled || !profile.Fits(state)) return;
        OrbitDiagnostics.Record("bot","network","restored");
        recentOutage=Now+60;
        wakeVerify?.Cancel();
        wakePoll?.Cancel();
        if (bot is null || !CanCoordinate) return;
        RetryOfflinePeers();
        if (current is { Compared:false } active) active.Stale=true;
        wakeReconnect?.Cancel();
    }

    void RetryOfflinePeers()
    {
        nextSend=Math.Max(rateUntil,Math.Min(nextSend,Now+2));
        foreach (var p in profile.Peers)
        {
            if (linked.Contains(p.Member) || !Authorized(p)) continue;
            nextTry.Remove(p.Member);
            attempts.Remove(p.Member);
            lastReply.Remove(p.Member);
        }
    }

    void Halt()
    {
        StopVisit(true);
        var old=lifetime;
        lifetime=null;
        old?.Cancel();
        old?.Dispose();
        bot?.Dispose();
        bot=null;
        waiting.Clear();
        offeredBinding.Clear();
        received.Clear();
        nextTry.Clear();
        attempts.Clear();
        probes.Clear();
        queued.Clear();
        lastReply.Clear();
        linked.Clear();
        recoverySteps.Clear();
        lastSignal.Clear();
        Report(CheckPhase.Off,"","");
        DropAttempt();
        Busy=false;
    }
    bool Save()
    {
        try { profile.Save(folder);return true; }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
        {
            OrbitDiagnostics.Failure("bot","save",ex);
            Halt();
            profile.Enabled=false;
            Failure(CheckPhase.Profile,"Не удалось сохранить защищённые настройки. Проверьте доступ к профилю Windows и свободное место.");
            return false;
        }
    }

    // Connecting a different bot invalidates all prior device bindings.
    internal async Task Enable(string token)
    {
        if (closed||Busy||state.Joining||state.Revoked) return;
        token=token.Trim();
        bool restoring=(token.Length==0 || token==profile.Token) && profile.Enabled && profile.Fits(state);
        if (token.Length==0) token=profile.Token;
        if (token.Length==0) {Show("Укажите токен отдельного бота из BotFather.");return;}
        Halt();
        lifetime=new CancellationTokenSource();
        var cancel=lifetime.Token;
        string room=state.Room,self=state.Self;
        Busy=true;
        OrbitDiagnostics.Record("bot","route",Proxy.Mode switch
        {
            "socks5" => "socks", "system" => "system", _ => "direct"
        });
        Report(CheckPhase.Token,"Проверяем формат токена","Проверяем настройки на этом ПК. Запрос ещё не отправлен.");
        Show("Подключаем бота…");
        NetworkBotClient? next=null;
        try
        {
            next=factory(token);
            NetworkBot who;
            int retry=5;
            while (true)
            {
                using var wake=CancellationTokenSource.CreateLinkedTokenSource(cancel);
                wakeVerify=wake;
                try
                {
                    try
                    {
                        Report(CheckPhase.Telegram,"Запрос к Telegram · getMe","Формат токена верный. Ждём данные бота.");
                        Show("Подключаем бота…");
                        who=await next.VerifyAsync(wake.Token,()=>
                        {
                            if (!wake.IsCancellationRequested)
                                Report(CheckPhase.Webhook,"Проверяем webhook · getWebhookInfo",
                                    "Telegram принял токен. Проверяем, свободен ли бот для приёма сообщений.");
                        });
                        break;
                    }
                    catch (NetworkBotException ex) when (restoring && ex.Code is "network" or "protocol" or "rate")
                    {
                        if (cancel.IsCancellationRequested) return;
                        RecordBotFailure(DiagnosticPhase(Check.Phase),ex);
                        var seconds=Math.Max(retry,Math.Clamp(ex.RetryAfter,0,86400));
                        Failure(Check.Phase,Explain(ex),seconds);
                        await Task.Delay(TimeSpan.FromSeconds(seconds),ex.Code=="rate" ? cancel : wake.Token);
                        retry=Math.Min(300,retry*2);
                    }
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested && wake.IsCancellationRequested)
                {
                    retry=5;
                }
                finally {if (wakeVerify==wake) wakeVerify=null;}
            }
            if (cancel.IsCancellationRequested) return;
            if (state.Room!=room||state.Self!=self)
            {
                Failure(CheckPhase.Profile,"Во время проверки сменилась сеть Orbit. Повторите подключение в нужной сети.");
                return;
            }
            Report(CheckPhase.Profile,"Сохраняем настройки","Telegram принял токен. Webhook свободен.");
            if (profile.Own?.Id!=who.Id || !profile.Fits(state))
            {
                profile.Peers.Clear();
                profile.ManualOnly.Clear();
                profile.AutoBind=false;
            }
            profile.Own=who; profile.Token=token;
            profile.Room=room; profile.Self=self; profile.Enabled=true;
            if (!Save()) return;
            bot=next;
            next=null;
            Report(CheckPhase.Inbox,"Бот подключён","Токен и webhook проверены. Для проверки приёма нужна активная привязка или приглашение.");
            Show("Подключён @"+who.Username);
            _=Poll(bot,cancel);
        }
        catch (Exception e)
        {
            if (!cancel.IsCancellationRequested)
            {
                RecordBotFailure(DiagnosticPhase(Check.Phase),e);
                profile.Enabled=false;
                if (Save()) Failure(Check.Phase,Explain(e));
            }
        }
        finally
        {
            next?.Dispose();
            if (!cancel.IsCancellationRequested) {Busy=false;Changed?.Invoke();}
        }
    }
    internal void Disable(bool erase)
    {
        OrbitDiagnostics.Record("bot","disable",erase ? "forgotten" : "off");
        Halt();
        profile.Enabled=false;
        if (erase)
        {
            profile=new();
            try {CoordinationProfile.Erase(folder);}
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Show("Windows не удалось удалить сохранённые настройки.");return;
            }
        }
        else if (!Save()) return;
        Show("Выключено");
    }
    void DropAttempt()
    {
        var a=current;
        current=null;
        if (!closed && a!=null) _=DropTicket(a.Peer.Member,a.Ticket);
    }
    async Task DropTicket(string member,string ticket)
    {
        if (closed || state.Pending?.Ticket!=ticket || state.Pending.Peer!=member) return;
        try { await command("cancel","",member,ticket,""); }
        catch (Exception) { Show("Прервите незавершённое подключение в окне сети."); }
    }
    internal void Forget(string member)
    {
        if (CoordinationPeer.ValidId(member,24) && member!=profile.Self) profile.ManualOnly.Add(member);
        if (current?.Peer.Member==member) DropAttempt();
        waiting.Remove(member);
        profile.Peers.RemoveAll(p=>p.Member==member);
        ResetPeer(member);
        wakePoll?.Cancel();
        if (Save()) Show("Автосвязь с участником отключена.");
    }
    internal void Manual(string action, string member, bool cancelReturn=false)
    {
        if (action=="leave") { ClearText(""); Disable(true);return; }
        if (action is "forget" or "revoke-member") ClearText(member);
        if (action=="cancel")
        {
            if (visit!=null && visit.Ticket==state.Pending?.Ticket) StopVisit(false);
            // Cancelling a manual invitation must not pause future reconnects.
            if (!cancelReturn) return;
        }
        if (visit!=null && action is "offer" or "offer-member" or "answer" or "recover" or "finish" or "create") StopVisit(false);
        if ((action is "forget" or "revoke-member") && Peer(member)!=null) { Forget(member);return; }
        if (action is "cancel" or "disconnect")
        {
            if (member.Length==0 && current!=null) member=current.Peer.Member;
            if (Peer(member) is { } p)
            {
                p.Paused=true;
                waiting.Remove(member);
                ResetPeer(member);
                wakePoll?.Cancel();
                if (current?.Peer==p)
                {
                    if (action=="disconnect") DropAttempt();
                    else current=null;
                }
                if (Save()) Show("Автосвязь приостановлена для этого участника.");
            }
        }
        if (action is "offer" or "offer-member" or "answer" or "recover") DropAttempt();
        else if (action is "confirm" or "allow" or "allow-chat" or "allow-vpn") current=null;
    }
    internal void Resume(string member)
    {
        if (Peer(member) is not { } p) return;
        p.Paused=false;
        ResetPeer(member);
        nextSend=Math.Max(rateUntil,Math.Min(nextSend,Now+2));
        wakePoll?.Cancel();
        if (Save()) Show("Автосвязь разрешена.");
    }
    internal async Task Bind(string member,bool automatic=false)
    {
        var peer=state.Members.FirstOrDefault(p=>p.ID==member&&p.Linked);
        if (bot is null||peer is null||!peer.Approved||!CanCoordinate||Own is not { } own||
            !CoordinationPeer.ValidId(member,24)||peer.Ticket.Length==0||Peer(member)!=null||Waiting(member)) return;
        var entry=new PendingBinding(peer.Ticket,CoordinationBinding.Create(own)){Automatic=automatic};
        OrbitDiagnostics.Record("bot","binding",automatic ? "auto" : "manual");
        waiting.Add(member,entry);
        await ExchangeBinding(member,entry,CoordinationBinding.Parse(peer.Binding)?.Nonce??"");
    }
    async Task ExchangeBinding(string member,PendingBinding entry,string ack)
    {
        entry.Sending=true;
        var key=entry.Key with {Ack=ack};
        GroupStatus? pending=null;
        try {pending=await command("bind",key.Encode(),member,entry.Ticket,"");}
        catch (Exception ex) { OrbitDiagnostics.Failure("bot","binding",ex); }
        if (closed||!waiting.TryGetValue(member,out var saved)||saved!=entry) return;
        if (pending==null||pending.Error.Length>0||!profile.Fits(state)||
            !state.Members.Any(p=>p.ID==member&&p.Linked&&p.Ticket==entry.Ticket))
        {
            waiting.Remove(member);
            OrbitDiagnostics.Record("bot","binding","link-lost");
            Show("Не удалось привязать устройство. Проверьте прямую связь.");return;
        }
        entry.Acknowledged=ack;
        entry.Sending=false;
        Show("Запрос передан напрямую. Нужна привязка на втором ПК.");
        CompleteBindings();
    }
    void CompleteBindings()
    {
        if (!CanCoordinate) return;
        foreach (var (member,entry) in waiting.ToArray())
        {
            var match=state.Members.FirstOrDefault(m=>m.ID==member&&m.Approved&&m.Linked&&m.Ticket==entry.Ticket);
            if (match is null||entry.Expiry<Now)
            {
                OrbitDiagnostics.Record("bot","binding",match is null ? "link-lost" : "timeout");
                waiting.Remove(member);continue;
            }
            if (entry.Sending||CoordinationBinding.Parse(match.Binding) is not { } other) continue;
            if (other.Bot==Own?.Id||profile.Peers.Any(p=>p.Remote.Bot==other.Bot)||other.Key==entry.Key.Key)
            {
                waiting.Remove(member);
                OrbitDiagnostics.Record("bot","binding","duplicate");
                Show("Для каждого ПК нужен отдельный бот.");continue;
            }
            // The direct host exposes only its latest binding notice. Both devices
            // must acknowledge fresh nonces, even when re-pairing on the same link.
            if (entry.Acknowledged!=other.Nonce)
            {
                _=ExchangeBinding(member,entry,other.Nonce);
                continue;
            }
            if (other.Ack!=entry.Key.Nonce) continue;
            waiting.Remove(member);
            profile.ManualOnly.Remove(member);
            profile.Peers.Add(new CoordinationPeer{Member=member,Local=entry.Key,Remote=other with {Ack=""}});
            wakePoll?.Cancel();
            if (!Save()) return;
            OrbitDiagnostics.Record("bot","binding","confirmed");
            Show("Привязка готова · @"+other.Username);
        }
    }
    internal void Update(GroupStatus group)
    {
        if (closed) return;
        var previous=state;
        state=group;
        UpdateText(group);
        // A first verification has no saved room or member ID until Telegram
        // replies. Compare the live identities before consulting the profile.
        if (Busy && bot is null && (group.Revoked || group.Joining ||
            group.Room!=previous.Room || group.Self!=previous.Self))
        {
            var phase=Check.Phase;
            Halt();
            Failure(phase,group.Revoked ? "Доступ к сети отозван. Проверка бота остановлена." :
                "Сеть или профиль Orbit изменились. Повторите подключение бота в нужной сети.");
        }
        if (group.Joining && visit==null && !group.Revoked) return;
        if (!loaded)
        {
            loaded=true;
            try {profile=CoordinationProfile.Read(folder);}
            catch (Exception e) when (e is InvalidDataException or IOException or CryptographicException or JsonException or UnauthorizedAccessException)
            {
                Show("Не удалось прочитать профиль Windows. Переподключите бота."); return;
            }
            if (!group.Revoked && profile.Enabled && profile.Fits(group)) _=Enable("");
        }
        if (group.Revoked)
        {
            if (bot!=null || Busy) Halt();
            if (profile.Enabled || profile.Peers.Count>0)
            {
                profile.Enabled=false;
                profile.Peers.Clear();
                Save();
            }
            return;
        }
        if (bot!=null && group.Established && profile.Room=="" && profile.Self=="" && profile.Peers.Count==0)
        {
            profile.Room=group.Room;
            profile.Self=group.Self;
            if (!Save()) return;
        }
        if (!profile.Fits(group) && !(group.Joining && visit!=null))
        {
            if (bot!=null) Halt();
            return;
        }
        if (group.Established && profile.Peers.RemoveAll(p=>
            {
                if (group.Members.Any(m=>m.ID==p.Member)) return false;
                ResetPeer(p.Member);
                linked.Remove(p.Member);
                return true;
            })>0)
        {
            if (current!=null && !profile.Peers.Contains(current.Peer)) DropAttempt();
            wakePoll?.Cancel();
            if (!Save()) return;
        }
        if (bot is null||lifetime is null) return;
        CompleteBindings();
        OfferBindings();
        if (bot is null||lifetime is null) return;
        foreach (var p in group.Members)
        {
            if (p.Linked)
            {
                bool restored=current?.Peer.Member==p.ID;
                if (restored)
                {
                    OrbitDiagnostics.Record("bot","recovery","linked");
                    current=null;Show("Прямая связь восстановлена.");
                }
                if (linked.Add(p.ID))
                {
                    bool exchanged=lastSignal.ContainsKey(p.ID);
                    ResetPeer(p.ID);
                    if (restored && exchanged && Peer(p.ID) is {} binding)
                        Step(binding,"Связь восстановлена через Telegram. Обмен между ботами прошёл успешно.");
                }
            }
            else if (linked.Remove(p.ID)) {ResetPeer(p.ID); nextTry[p.ID]=Now+1;}
        }
        if (!running && (profile.Peers.Count>0||visit!=null||received.Count>0)) _=Drive(bot,lifetime.Token);
    }
    async Task Poll(NetworkBotClient client,CancellationToken cancel)
    {
        bool interrupted=false,checkingInbox=false;
        while (!cancel.IsCancellationRequested)
        {
            using var wake=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            wakePoll=wake;
            try
            {
                var ids=profile.Peers.Where(Authorized).Select(p=>p.Remote.Bot).ToList();
                if (visit is { } v) ids.Add(v.Channel.Remote.Bot);
                if (ids.Count==0)
                {
                    if (checkingInbox && !Check.Failed)
                        Report(CheckPhase.Inbox,"Бот подключён","Нет активных привязок или приглашений. Приём сигналов приостановлен.");
                    checkingInbox=false;
                    await Task.Delay(600,cancel); continue;
                }
                if (received.Count!=0) {await Task.Delay(250,cancel); continue;}
                if (!checkingInbox && !Check.Failed)
                {
                    OrbitDiagnostics.Record("bot","poll","start");
                    Report(CheckPhase.Inbox,"Приём сигналов · getUpdates","Токен и webhook проверены. Ждём первый ответ Telegram.");
                }
                bool firstPoll = !checkingInbox;
                checkingInbox=true;
                var messages=await client.PollAsync(ids,wake.Token);
                if (cancel.IsCancellationRequested) return;
                bool recovered=Check.Failed;
                if (firstPoll || recovered) OrbitDiagnostics.Record("bot","poll",recovered ? "restored" : "active");
                Report(CheckPhase.Inbox,"Приём сигналов работает","Telegram отвечает на запросы входящих сигналов.");
                if (interrupted)
                {
                    interrupted=false;
                    RetryOfflinePeers();
                    Show("Связь с Telegram восстановлена.");
                }
                else if (recovered) Show("Приём сигналов восстановлен.");
                foreach(var msg in messages) received.Enqueue(msg);
                await Task.Delay(250,cancel);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested && wake.IsCancellationRequested) { }
            catch (Exception e)
            {
                if (cancel.IsCancellationRequested) return;
                RecordBotFailure("poll",e);
                if (e is NetworkBotException {Code:"conflict"} && recentOutage>=Now && lastConflictRetry+120<=Now)
                {
                    // After a Wi-Fi handover the old getUpdates request can still
                    // exist server-side for 25 s. Allow one clean restart, never
                    // fight a second application repeatedly polling this bot.
                    lastConflictRetry=Now;
                    Failure(CheckPhase.Inbox,"Конфликт запросов после смены сети. Ждём завершения прежнего подключения к Telegram.",27);
                    try {await Task.Delay(TimeSpan.FromSeconds(27),cancel);}
                    catch(OperationCanceledException) {return;}
                    if (!cancel.IsCancellationRequested && client==bot && profile.Enabled) _=Enable("");
                    return;
                }
                if (e is NetworkBotException {Code:"token" or "webhook" or "conflict"})
                {
                    Halt();profile.Enabled=false;
                    if (Save()) Failure(CheckPhase.Inbox,Explain(e));
                    return;
                }
                bool limited=e is NetworkBotException {Code:"rate"};
                if (!limited) {interrupted=true; recentOutage=Now+60;}
                var wait=e is NetworkBotException x ? Math.Clamp(x.RetryAfter,8,86400) : 15;
                Failure(CheckPhase.Inbox,Explain(e),wait);
                try {await Task.Delay(TimeSpan.FromSeconds(wait),limited ? cancel : wake.Token);}
                catch(OperationCanceledException) {if (cancel.IsCancellationRequested) return;}
            }
            finally {if (wakePoll==wake) wakePoll=null;}
        }
    }
    void ResetPeer(string member)
    {
        recoverySteps.Remove(member);
        lastSignal.Remove(member);
        probes.Remove(member);
        queued.Remove(member);
        lastReply.Remove(member);
        nextTry.Remove(member);
        attempts.Remove(member);
    }

    // Allowed describes the local VPN grant. It is not a requirement for an
    // Orbit-only conversation. Membership and per-device approval are separate.
    bool CanCoordinate => profile.Enabled && profile.Fits(state) && state.Established &&
        state.Managed && !state.Revoked && !state.NeedsApproval;
    bool Authorized(CoordinationPeer peer) => !peer.Paused && CanCoordinate &&
        state.Members.Any(m=>m.ID==peer.Member && m.Approved);

    void RetryLater(string member)
    {
        int n=attempts.GetValueOrDefault(member);
        nextTry[member]=Now+(n switch {0=>20,1=>90,2=>240,3=>600,_=>1800});
        attempts[member]=Math.Min(4,n+1);
    }
    async Task Send(NetworkBotClient client,CoordinationPeer p,string kind,string run,string payload,CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested || !profile.Peers.Contains(p) || !Authorized(p)) return;
        var signal=new CoordinationSignal(kind,run,payload,Now,checked(++p.Sent));
        if (!Save()) return;
        var text=p.Seal(profile.Room,profile.Self,signal);
        nextSend=Now+2;
        var target=new NetworkBot(p.Remote.Bot,p.Remote.Username);
        if (kind=="text") {await client.SendAsync(target,text,cancel);return;}
        using var wake=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        wakeReconnect=wake;
        try
        {
            await client.SendAsync(target,text,wake.Token);
            OrbitDiagnostics.Record("bot","sent",DiagnosticSignal(kind));
            if (!wake.IsCancellationRequested && Authorized(p) && !linked.Contains(p.Member))
                Step(p,kind switch
                {
                    "offer"=>"Telegram принял приглашение. Ждём ответ друга, доставка пока не подтверждена.",
                    "answer"=>"Telegram принял ваш ответ. Ждём прямого соединения.",
                    "compare"=>"Прямой путь найден. Ждём сверки с другом через Telegram.",
                    _=>"Telegram принял запрос. Ждём сигнал друга, доставка пока не подтверждена."
                });
        }
        catch(Exception ex) when (ex is not OperationCanceledException)
        {
            if (!cancel.IsCancellationRequested && !linked.Contains(p.Member))
                Step(p,"Ваш бот не смог отправить сигнал. "+Explain(ex));
            throw;
        }
        finally {if (wakeReconnect==wake) wakeReconnect=null;}
    }
    async Task Begin(CoordinationPeer p,string run,string? offer,CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested || state.Pending!=null || current!=null || linked.Contains(p.Member) ||
            visit!=null || !profile.Peers.Contains(p) || !Authorized(p)) return;
        RetryLater(p.Member);
        startingPeer=p.Member;
        GroupStatus? result;
        try {result=await command(offer==null?"offer":"answer",offer??"",p.Member,"","");}
        finally {startingPeer="";}
        if (result?.Pending is not { Coordinated:false } pending || result.Error.Length!=0 || pending.Peer!=p.Member || pending.Ticket.Length==0)
        {
            if (!cancel.IsCancellationRequested && !linked.Contains(p.Member))
                Step(p,"Orbit не смог начать соединение. Проверьте режим сети у обоих участников.");
            return;
        }
        if (cancel.IsCancellationRequested || !Authorized(p) || !profile.Peers.Contains(p))
        {
            await DropTicket(p.Member,pending.Ticket);
            return;
        }
        current=new(p,run,pending.Ticket,Now+150);
        OrbitDiagnostics.Record("bot","recovery",offer==null ? "offer" : "answer");
        Step(p,offer==null?"Готовим приглашение для передачи через Telegram.":"Получили приглашение друга. Готовим ответ.");
        Show("Ищем прямой путь · @"+p.Remote.Username);
    }
    async Task Receive(NetworkBotMessage msg,CancellationToken cancel)
    {
        if (visit is { } v && v.Channel.Remote.Bot==msg.Sender.Id)
        {
            await VisitMessage(v,msg);
            return;
        }
        var p=profile.Peers.FirstOrDefault(b=>b.Remote.Bot==msg.Sender.Id);
        if (p==null || !Authorized(p)) return;
        var signal=p.Open(profile.Room,profile.Self,msg,Now);
        if (signal is null) return;
        p.Received=signal.Sequence;
        if (!Save()) return;
        if (signal.Kind=="text") {ReceiveText(p,signal);return;}
        if (linked.Contains(p.Member)||visit!=null) return;
        OrbitDiagnostics.Record("bot","received",DiagnosticSignal(signal.Kind));
        lastSignal[p.Member]=Now;
        RecoveryChanged?.Invoke();
        bool lead=p.IsLeader(profile.Self);
        if (signal.Kind=="knock")
        {
            if (current is { } active && active.Peer==p)
            {
                if (active.Compared || active.Finished || active.Answer!=null) return;
                if (lead)
                {
                    // The follower may have observed our first offer before it
                    // noticed the old link was gone. Resend this exact ticket.
                    if (active.CardSent) active.Resend=true;
                    return;
                }
                if (active.Run==signal.Attempt) return;
                await CancelAttempt(active);
                if (cancel.IsCancellationRequested || !Authorized(p)) return;
            }
            var probe=probes.GetValueOrDefault(p.Member);
            bool waiting=queued.TryGetValue(p.Member,out var older);
            // Keep a valid response or offer ahead of a crossed notification.
            // Otherwise a restarted peer needs the newest challenge echoed.
            if (waiting && (older.Signal.Kind=="offer" ||
                lead && older.Signal.Attempt==probe.Run && probe.Until>=Now)) return;
            queued[p.Member]=(signal,waiting ? older.Order : ++order);
            return;
        }
        if (signal.Kind=="offer" && !lead)
        {
            // The broker can deliver the previous host's invitation after a
            // restart. Open has authenticated a strictly newer sequence. Only
            // supersede our own unanswered attempt with this same bound peer.
            if (current is { Compared:false } prior && prior.Peer==p && prior.Run!=signal.Attempt &&
                state.Pending is { Stage:"preparing" or "answer" } pending &&
                pending.Ticket==prior.Ticket && pending.Peer==p.Member)
            {
                await CancelAttempt(prior);
                if (cancel.IsCancellationRequested || !profile.Peers.Contains(p) || !profile.Fits(state)) return;
            }
            if (current?.Peer!=p) queued[p.Member]=(signal,++order);
            else if (current.Run==signal.Attempt && !current.Compared && current.CardSent) current.Resend=true;
            return;
        }
        if (current is not { } a || a.Peer!=p || a.Run!=signal.Attempt) return;
        if (signal.Kind=="answer" && lead && a.CardSent && !a.Finished)
        {
            a.Answer??=signal.Data;
            Step(p,"Ответ друга получен. Проверяем прямое соединение.");
        }
        if (signal.Kind=="compare" && a.CardSent) a.Proof??=signal.Data;
    }
    async Task CancelAttempt(Attempt a)
    {
        if (current!=a) return;
        current=null;
        if (state.Pending?.Ticket==a.Ticket)
            await command("cancel","",a.Peer.Member,a.Ticket,"");
    }
    async Task Knock(NetworkBotClient client,CoordinationPeer p,string? echo,CancellationToken cancel)
    {
        string run=echo??Guid.NewGuid().ToString("N");
        RetryLater(p.Member);
        if (p.IsLeader(profile.Self)) probes[p.Member]=(run,Now+30);
        // A follower's initial notification need not delay its first echo.
        if (echo!=null || p.IsLeader(profile.Self)) lastReply[p.Member]=Now+8;
        await Send(client,p,"knock",run,"",cancel);
    }

    async Task Reconnect(NetworkBotClient client,CancellationToken cancel)
    {
        if (state.Pending!=null || Now<nextSend || !CanCoordinate || ManualFlow?.Invoke()==true) return;
        // A single paired bot might be disabled on the other end. When
        // HTTPS is available use the multi-peer challenge first, otherwise
        // an unanswered Telegram offer could hold the only room ticket.
        bool immediate=profile.Peers.Count==1 && state.Coordination.Length==0 && ServerEnabled?.Invoke()!=true;
        bool Local(CoordinationPeer p)
        {
            if (PreferLocal?.Invoke(p.Member)!=true) return false;
            const string line="Ищем друга в локальной сети. Если он не ответит, попробуем Telegram.";
            if (!recoverySteps.GetValueOrDefault(p.Member,"").EndsWith(line,StringComparison.Ordinal)) Step(p,line);
            return true;
        }
        // A live request takes precedence over probing the next offline peer.
        // Keep requests from other members while a different pair confirms.
        foreach (var (member,entry) in queued.OrderBy(pair=>pair.Value.Order).ToArray())
        {
            var p=Peer(member);
            var signal=entry.Signal;
            if (p==null || !Authorized(p) || linked.Contains(member) || signal.Time<Now-180)
            {
                queued.Remove(member);
                continue;
            }
            // A notification may be stale. With multiple bindings the leader
            // allocates the only ticket after a fresh echo. If both sides
            // knocked at once, retry without waiting for the offline backoff.
            if (Local(p)) continue;
            bool lead=p.IsLeader(profile.Self);
            var probe=probes.GetValueOrDefault(member);
            bool echo=lead && probe.Run==signal.Attempt && probe.Until>=Now;
            if (signal.Kind=="knock" && !echo && lastReply.GetValueOrDefault(member)>Now) continue;
            queued.Remove(member);
            if (signal.Kind=="offer" || lead && (echo || immediate))
            {
                probes.Remove(member);
                attempts.Remove(member);
                lastReply[member]=Now+8;
                await Begin(p,signal.Attempt,signal.Kind=="offer" ? signal.Data : null,cancel);
            }
            else await Knock(client,p,lead ? null : signal.Attempt,cancel);
            return;
        }

        var peer=profile.Peers.Where(p=>!linked.Contains(p.Member) && nextTry.GetValueOrDefault(p.Member)<=Now &&
            Authorized(p) && !Local(p)).OrderBy(p=>nextTry.GetValueOrDefault(p.Member)).FirstOrDefault();
        if (peer==null) return;
        // Keep the immediate one-to-one flow. With multiple bindings an absent
        // member (including the founder) cannot occupy the group's only ticket.
        if (immediate && peer.IsLeader(profile.Self))
            await Begin(peer,Guid.NewGuid().ToString("N"),null,cancel);
        else await Knock(client,peer,null,cancel);
    }

    async Task Drive(NetworkBotClient client,CancellationToken cancel)
    {
        running=true;
        try
        {
            if (current is { } expiring && (expiring.Stale || expiring.Expiry<Now ||
                expiring.ProgressUntil<Now ||
                !Authorized(expiring.Peer) || !profile.Peers.Contains(expiring.Peer)))
            {
                OrbitDiagnostics.Record("bot","recovery",expiring.Stale ? "network-changed" :
                    !Authorized(expiring.Peer) || !profile.Peers.Contains(expiring.Peer) ? "denied" :
                    !expiring.CardSent ? "prepare-timeout" : expiring.ProofSent ? "verify-timeout" :
                    expiring.Finished || !expiring.Peer.IsLeader(profile.Self) ? "direct-timeout" : "answer-timeout");
                string reason=expiring.Stale ? "Сеть изменилась. Проверим доступные пути заново." :
                    !expiring.CardSent ? "Не удалось подготовить данные соединения на этом ПК." :
                    expiring.ProofSent ? "Не завершена сверка. Проверьте приём сигналов у обоих ботов." :
                    expiring.Finished || !expiring.Peer.IsLeader(profile.Self) ?
                        "Прямой путь не подтверждён. Сверьте режим сети и получение ответа у друга." :
                        "Нет ответа друга. Проверьте, запущен ли у него Orbit и работает ли приём у обоих ботов.";
                await CancelAttempt(expiring);
                if (!cancel.IsCancellationRequested && !linked.Contains(expiring.Peer.Member))
                { Step(expiring.Peer,reason); Show(reason); }
                return;
            }
            // Drain one bounded Bot API batch, giving each sender a fair share.
            // A burst cannot keep an active handshake from making progress.
            if (received.Count>0)
            {
                var seen=new Dictionary<long,int>();
                int count=received.Count;
                while (count-->0 && received.TryDequeue(out var msg))
                {
                    var n=seen.GetValueOrDefault(msg.Sender.Id);
                    // Keep the remaining part of this bounded batch for the next
                    // tick. In particular, do not discard consented backup texts.
                    if (n>=6) { received.Enqueue(msg); continue; }
                    seen[msg.Sender.Id]=n+1;
                    await Receive(msg,cancel);
                    if (cancel.IsCancellationRequested) return;
                }
            }
            if (visit is { } next) {await VisitStep(next);return;}
            if (current is null)
            {
                await Reconnect(client,cancel);
                return;
            }
            var a=current;
            string id=a.Peer.Member;
            var stage=state.Pending;
            if (stage==null||stage.Peer!=id||stage.Ticket!=a.Ticket)
            {
                current=null;
                if (!linked.Contains(id)) Step(a.Peer,"Orbit прервал попытку соединения. Проверьте режим сети у обоих участников.");
                return;
            }
            bool lead=a.Peer.IsLeader(profile.Self);
            bool resend=a.Resend && a.Answer==null && !a.Finished && lastReply.GetValueOrDefault(id)<=Now;
            if ((!a.CardSent || resend) && stage.Code.Length>0 && stage.Stage==(lead?"offer":"answer") && nextSend<=Now)
            {
                a.CardSent=true;
                a.Resend=false;
                lastReply[id]=Now+4;
                await Send(client,a.Peer,stage.Stage,a.Run,stage.Code,cancel);
                a.ProgressUntil=Now+30;
                return;
            }
            if (lead && a.Answer!=null && !a.Finished && stage.Stage=="offer")
            {
                a.Finished=true;
                await command("finish",a.Answer,id,a.Ticket,"");
                a.ProgressUntil=Now+30;
                return;
            }
            if (stage.Stage=="verify"&&stage.Capable&&stage.Verify.Length>0&&stage.Session.Length>0&&a.CardSent)
            {
                if (!a.ProofSent&&nextSend<=Now)
                {
                    a.ProofSent=true;
                    await Send(client,a.Peer,"compare",a.Run,stage.Verify,cancel);
                    a.ProgressUntil=Now+30;
                    return;
                }
                if (!a.ProofSent || a.Proof==null) return;
                if (a.Proof!=stage.Verify)
                {
                    OrbitDiagnostics.Record("bot","recovery","proof-mismatch");
                    a.Peer.Paused=true;
                    Save();
                    await CancelAttempt(a);
                    Show("Коды различаются. Сверьте устройство вручную.");
                    return;
                }
                if (!stage.Local&&!a.Compared)
                {
                    a.Compared=true;
                    await command("confirm","",id,a.Ticket,stage.Session);
                    a.ProgressUntil=Now+30;
                }
            }
            else if (stage.Stage=="allow" && a.Compared && !stage.Local && stage.Session.Length>0)
            {
                // The engine retains the existing per-pair VPN grant on "allow".
                // Never promote a chat-only contact or start the adapter here.
                await command("allow","",id,a.Ticket,stage.Session);
            }
        }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) return;
            if (ex is not OperationCanceledException) RecordBotFailure("recovery",ex);
            if (ex is NetworkBotException issue && issue.Code is not ("blocked" or "recipient"))
            {
                nextSend=Math.Max(nextSend,Now+Math.Clamp(issue.RetryAfter,8,86400));
                if (issue.Code=="rate") rateUntil=nextSend;
                else recentOutage=Now+60;
            }
            if (current!=null)
            {
                try {await CancelAttempt(current);} catch { current=null; }
            }
            if (ex is not OperationCanceledException) Show(Explain(ex));
        }
        finally {running=false;}
    }
    public void Dispose()
    {
        closed=true;
        Halt();
        ClearText("");
        Changed=null;
    }
}
