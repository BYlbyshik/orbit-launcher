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
        internal bool Sending;
    }
    readonly Dictionary<string,PendingBinding> waiting = new();
    readonly Dictionary<string,long> nextTry = new();
    readonly Dictionary<string,int> attempts = new();
    readonly Queue<NetworkBotMessage> received = new();
    readonly HashSet<string> linked = new();
    GroupStatus state = new();
    CoordinationProfile profile = new();
    NetworkBotClient? bot;
    CancellationTokenSource? lifetime;
    Attempt? current;
    bool closed, running, loaded;
    long nextSend;

    sealed class Attempt(CoordinationPeer peer, string run, string ticket, long expiry)
    {
        internal readonly CoordinationPeer Peer = peer;
        internal readonly string Run = run, Ticket = ticket;
        internal readonly long Expiry = expiry;
        internal string? Answer, Proof;
        internal bool CardSent, Finished, ProofSent, Compared;
    }

    internal string Status { get; private set; } = "Выключено";
    internal bool Enabled => profile.Enabled;
    internal bool Startup => profile.Startup;
    internal void SetStartup(bool run)
    {
        if (!Connected) return;
        profile.Startup=run;
        if (Save()) Changed?.Invoke();
    }
    internal bool Connected => bot != null;
    internal NetworkBot? Own => profile.Own;
    internal bool Busy { get; private set; }
    internal event Action? Changed;
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal NetworkCoordination(Command send, string folder, Func<string,NetworkBotClient>? factory = null)
    {
        command=send;
        this.folder=folder;
        this.factory=factory ?? (token=>new NetworkBotClient(token));
    }
    void Show(string status)
    {
        if (closed) return;
        Status=status;
        Changed?.Invoke();
    }
    internal CoordinationPeer? Peer(string id) => profile.Peers.FirstOrDefault(p=>p.Member==id);
    internal bool Waiting(string member) => waiting.ContainsKey(member);
    static string Explain(Exception e) => e is NetworkBotException problem ? problem.Code switch
    {
        "token" or "unverified" => "Токен не принят. Проверьте его в BotFather.",
        "conflict" or "webhook" => "Бот уже используется. Подключите отдельного бота.",
        "rate" => "Telegram просит подождать. Повторим позже.",
        "blocked" or "recipient" => "Проверьте режим Bot-to-Bot у обоих участников.",
        _ => "Нет ответа от Telegram. Ручные приглашения доступны."
    } : "Не удалось выполнить действие. Проверьте настройки бота.";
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
        received.Clear();
        nextTry.Clear();
        attempts.Clear();
        linked.Clear();
        DropAttempt();
        Busy=false;
    }
    bool Save()
    {
        try { profile.Save(folder);return true; }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
        {
            Halt();
            profile.Enabled=false;
            Show("Не удалось защитить настройки в Windows. Координация остановлена.");
            return false;
        }
    }

    // Connecting a different bot invalidates all prior device bindings.
    internal async Task Enable(string token)
    {
        if (closed||Busy||state.Joining) return;
        token=token.Trim();
        bool restoring=token.Length==0 && profile.Enabled && profile.Fits(state);
        if (token.Length==0) token=profile.Token;
        if (token.Length==0) {Show("Укажите токен отдельного бота из BotFather.");return;}
        Halt();
        lifetime=new CancellationTokenSource();
        var cancel=lifetime.Token;
        string room=state.Room,self=state.Self;
        Busy=true;
        Show("Проверяем бота…");
        NetworkBotClient? next=null;
        try
        {
            next=factory(token);
            NetworkBot who;
            int retry=5;
            while (true)
            {
                try {who=await next.VerifyAsync(cancel);break;}
                catch (NetworkBotException ex) when (restoring && ex.Code is "network" or "rate")
                {
                    if (cancel.IsCancellationRequested) return;
                    var seconds=Math.Max(retry,Math.Clamp(ex.RetryAfter,0,86400));
                    Show($"Связь с Telegram недоступна. Повторим через {seconds} с. Ручные приглашения доступны.");
                    await Task.Delay(TimeSpan.FromSeconds(seconds),cancel);
                    retry=Math.Min(300,retry*2);
                }
            }
            if (cancel.IsCancellationRequested||state.Room!=room||state.Self!=self) return;
            if (profile.Own?.Id!=who.Id || !profile.Fits(state)) profile.Peers.Clear();
            profile.Own=who; profile.Token=token;
            profile.Room=room; profile.Self=self; profile.Enabled=true;
            if (!Save()) return;
            bot=next;
            next=null;
            Show("Подключён @"+who.Username);
            _=Poll(bot,cancel);
        }
        catch (Exception e)
        {
            if (!cancel.IsCancellationRequested)
            {
                profile.Enabled=false;
                if (Save()) Show(Explain(e));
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
        if (current?.Peer.Member==member) DropAttempt();
        waiting.Remove(member);
        profile.Peers.RemoveAll(p=>p.Member==member);
        if (Save()) Show("Автосвязь с участником отключена.");
    }
    internal void Manual(string action, string member)
    {
        if (action=="leave") { ClearText(""); Disable(true);return; }
        if (action=="forget") ClearText(member);
        if (action=="cancel" && visit?.Ticket==state.Pending?.Ticket) StopVisit(false);
        if (visit!=null && action is "offer" or "answer" or "finish" or "create") StopVisit(false);
        if (action=="forget" && Peer(member)!=null) { Forget(member);return; }
        if (action is "cancel" or "disconnect")
        {
            if (member.Length==0 && current!=null) member=current.Peer.Member;
            if (Peer(member) is { } p)
            {
                p.Paused=true;
                waiting.Remove(member);
                if (current?.Peer==p)
                {
                    if (action=="disconnect") DropAttempt();
                    else current=null;
                }
                if (Save()) Show("Автосвязь приостановлена для этого участника.");
            }
        }
        if (action is "offer" or "answer" or "confirm" or "allow" or "allow-chat" or "allow-vpn") current=null;
    }
    internal void Resume(string member)
    {
        if (Peer(member) is not { } p) return;
        p.Paused=false;
        nextTry.Remove(member);
        attempts.Remove(member);
        if (Save()) Show("Автосвязь разрешена.");
    }
    internal async Task Bind(string member)
    {
        var peer=state.Members.FirstOrDefault(p=>p.ID==member&&p.Linked);
        if (bot is null||peer is null||Own is not { } own||!profile.Fits(state)||
            !CoordinationPeer.ValidId(member,24)||peer.Ticket.Length==0||Peer(member)!=null||Waiting(member)) return;
        var entry=new PendingBinding(peer.Ticket,CoordinationBinding.Create(own));
        waiting.Add(member,entry);
        await ExchangeBinding(member,entry,CoordinationBinding.Parse(peer.Binding)?.Nonce??"");
    }
    async Task ExchangeBinding(string member,PendingBinding entry,string ack)
    {
        entry.Sending=true;
        var key=entry.Key with {Ack=ack};
        GroupStatus? pending=null;
        try {pending=await command("bind",key.Encode(),member,entry.Ticket,"");}
        catch (Exception) { }
        if (closed||!waiting.TryGetValue(member,out var saved)||saved!=entry) return;
        if (pending==null||pending.Error.Length>0||!profile.Fits(state)||
            !state.Members.Any(p=>p.ID==member&&p.Linked&&p.Ticket==entry.Ticket))
        {
            waiting.Remove(member);
            Show("Не удалось привязать устройство. Проверьте прямую связь.");return;
        }
        entry.Acknowledged=ack;
        entry.Sending=false;
        Show("Запрос передан напрямую. Нужна привязка на втором ПК.");
        CompleteBindings();
    }
    void CompleteBindings()
    {
        foreach (var (member,entry) in waiting.ToArray())
        {
            var match=state.Members.FirstOrDefault(m=>m.ID==member&&m.Linked&&m.Ticket==entry.Ticket);
            if (match is null||entry.Expiry<Now) {waiting.Remove(member);continue;}
            if (entry.Sending||CoordinationBinding.Parse(match.Binding) is not { } other) continue;
            if (other.Bot==Own?.Id||profile.Peers.Any(p=>p.Remote.Bot==other.Bot)||other.Key==entry.Key.Key)
            {
                waiting.Remove(member);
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
            profile.Peers.Add(new CoordinationPeer{Member=member,Local=entry.Key,Remote=other with {Ack=""}});
            if (!Save()) return;
            Show("Привязка готова · @"+other.Username);
        }
    }
    internal void Update(GroupStatus group)
    {
        if (closed) return;
        state=group;
        UpdateText(group);
        if (group.Joining && visit==null) return;
        if (!loaded)
        {
            loaded=true;
            try {profile=CoordinationProfile.Read(folder);}
            catch (Exception e) when (e is InvalidDataException or IOException or CryptographicException or JsonException or UnauthorizedAccessException)
            {
                Show("Не удалось прочитать профиль Windows. Переподключите бота."); return;
            }
            if (profile.Enabled&&profile.Fits(group)) _=Enable("");
        }
        if (bot!=null && group.Established && profile.Room=="" && profile.Self=="" && profile.Peers.Count==0)
        {
            profile.Room=group.Room;
            profile.Self=group.Self;
            if (!Save()) return;
        }
        if (!profile.Fits(group) && !(group.Joining && visit!=null))
        {
            if (bot!=null||Busy) Halt();
            return;
        }
        if (bot is null||lifetime is null) return;
        if (profile.Peers.RemoveAll(p=>!group.Members.Any(m=>m.ID==p.Member))>0&&!Save()) return;
        CompleteBindings();
        if (bot is null||lifetime is null) return;
        foreach (var p in group.Members)
        {
            if (p.Linked)
            {
                if (current?.Peer.Member==p.ID) {current=null;Show("Прямая связь восстановлена.");}
                linked.Add(p.ID);nextTry.Remove(p.ID);attempts.Remove(p.ID);
            }
            else if (linked.Remove(p.ID)) nextTry[p.ID]=Now+3;
        }
        if (!running && (profile.Peers.Count>0||visit!=null||received.Count>0)) _=Drive(bot,lifetime.Token);
    }
    async Task Poll(NetworkBotClient client,CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                var ids=profile.Peers.Where(p=>!p.Paused).Select(p=>p.Remote.Bot).ToList();
                if (visit is { } v) ids.Add(v.Channel.Remote.Bot);
                if (ids.Count==0) {await Task.Delay(600,cancel); continue;}
                if (received.Count!=0) {await Task.Delay(250,cancel); continue;}
                using var wake=CancellationTokenSource.CreateLinkedTokenSource(cancel);
                wakePoll=wake;
                IReadOnlyList<NetworkBotMessage> messages;
                try {messages=await client.PollAsync(ids,wake.Token);}
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) {continue;}
                finally {if (wakePoll==wake) wakePoll=null;}
                if (cancel.IsCancellationRequested) return;
                foreach(var msg in messages) received.Enqueue(msg);
                await Task.Delay(250,cancel);
            }
            catch (Exception e)
            {
                if (cancel.IsCancellationRequested) return;
                Show(Explain(e));
                if (e is NetworkBotException {Code:"token" or "webhook" or "conflict"})
                {
                    Halt();profile.Enabled=false;Save();return;
                }
                var wait=e is NetworkBotException x ? Math.Clamp(x.RetryAfter,8,900) : 15;
                try {await Task.Delay(TimeSpan.FromSeconds(wait),cancel);}
                catch(OperationCanceledException) {return;}
            }
        }
    }
    void RetryLater(string member)
    {
        int n=attempts.GetValueOrDefault(member);
        nextTry[member]=Now+(n switch {0=>90,1=>240,2=>600,_=>1800});
        attempts[member]=Math.Min(3,n+1);
    }
    async Task Send(NetworkBotClient client,CoordinationPeer p,string kind,string run,string payload,CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested||p.Paused||!profile.Peers.Contains(p)||!profile.Fits(state)) return;
        var signal=new CoordinationSignal(kind,run,payload,Now,checked(++p.Sent));
        if (!Save()) return;
        var text=p.Seal(profile.Room,profile.Self,signal);
        nextSend=Now+2;
        await client.SendAsync(new NetworkBot(p.Remote.Bot,p.Remote.Username),text,cancel);
    }
    async Task Begin(CoordinationPeer p,string run,string? offer,CancellationToken cancel)
    {
        if (state.Pending!=null || current!=null || linked.Contains(p.Member) || p.Paused) return;
        RetryLater(p.Member);
        var result=await command(offer==null?"offer":"answer",offer??"",p.Member,"","");
        if (result?.Pending is not { } pending || pending.Peer!=p.Member || pending.Ticket.Length==0) return;
        if (cancel.IsCancellationRequested||p.Paused||!profile.Peers.Contains(p))
        {
            await DropTicket(p.Member,pending.Ticket);
            return;
        }
        current=new(p,run,pending.Ticket,Now+150);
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
        if (p==null||p.Paused) return;
        var signal=p.Open(profile.Room,profile.Self,msg,Now);
        if (signal is null) return;
        p.Received=signal.Sequence;
        if (!Save()) return;
        if (signal.Kind=="text") {ReceiveText(p,signal);return;}
        if (linked.Contains(p.Member)||visit!=null) return;
        bool lead=p.IsLeader(profile.Self);
        if (signal.Kind=="knock" && lead && current==null && state.Pending==null &&
            nextTry.GetValueOrDefault(p.Member)-Now<1700)
        {
            nextTry[p.Member]=Now;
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
            await Begin(p,signal.Attempt,signal.Data,cancel);
            return;
        }
        if (current is not { } a || a.Peer!=p || a.Run!=signal.Attempt) return;
        if (signal.Kind=="answer" && lead && a.CardSent && !a.Finished) a.Answer??=signal.Data;
        if (signal.Kind=="compare" && a.CardSent) a.Proof??=signal.Data;
    }
    async Task CancelAttempt(Attempt a)
    {
        if (current!=a) return;
        current=null;
        if (state.Pending?.Ticket==a.Ticket)
            await command("cancel","",a.Peer.Member,a.Ticket,"");
    }
    async Task Drive(NetworkBotClient client,CancellationToken cancel)
    {
        running=true;
        try
        {
            if (current is { } expiring && (expiring.Expiry<Now || expiring.Peer.Paused ||
                !profile.Peers.Contains(expiring.Peer)))
            {
                await CancelAttempt(expiring);
                Show("Прямой путь не найден. Доступно ручное приглашение.");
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
                    if (n>=6) continue;
                    seen[msg.Sender.Id]=n+1;
                    await Receive(msg,cancel);
                    if (cancel.IsCancellationRequested) return;
                }
            }
            if (visit is { } next) {await VisitStep(next);return;}
            if (current is null)
            {
                if (state.Pending!=null || Now<nextSend) return;
                var peer=profile.Peers.Where(p=>!p.Paused && !linked.Contains(p.Member) &&
                    nextTry.GetValueOrDefault(p.Member)<=Now).OrderBy(p=>nextTry.GetValueOrDefault(p.Member)).FirstOrDefault();
                if (peer==null) return;
                string run=Guid.NewGuid().ToString("N");
                if (peer.IsLeader(profile.Self)) await Begin(peer,run,null,cancel);
                else
                {
                    RetryLater(peer.Member);
                    await Send(client,peer,"knock",run,"",cancel);
                }
                return;
            }
            var a=current;
            string id=a.Peer.Member;
            var stage=state.Pending;
            if (stage==null||stage.Peer!=id||stage.Ticket!=a.Ticket)
            {
                current=null;
                return;
            }
            bool lead=a.Peer.IsLeader(profile.Self);
            if (!a.CardSent && stage.Code.Length>0 && stage.Stage==(lead?"offer":"answer") && nextSend<=Now)
            {
                a.CardSent=true;
                await Send(client,a.Peer,stage.Stage,a.Run,stage.Code,cancel);
                return;
            }
            if (lead && a.Answer!=null && !a.Finished && stage.Stage=="offer")
            {
                a.Finished=true;
                await command("finish",a.Answer,id,a.Ticket,"");
                return;
            }
            if (stage.Stage=="verify"&&stage.Capable&&stage.Verify.Length>0&&stage.Session.Length>0&&a.CardSent)
            {
                if (!a.ProofSent&&nextSend<=Now)
                {
                    a.ProofSent=true;
                    await Send(client,a.Peer,"compare",a.Run,stage.Verify,cancel);
                    return;
                }
                if (!a.ProofSent || a.Proof==null) return;
                if (a.Proof!=stage.Verify)
                {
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
                }
            }
            else if (stage.Stage=="allow" && a.Compared && !stage.Local && stage.Session.Length>0)
            {
                await command("allow","",id,a.Ticket,stage.Session);
            }
        }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) return;
            if (ex is NetworkBotException issue) nextSend=Now+Math.Clamp(issue.RetryAfter,8,900);
            if (current!=null)
            {
                try {await CancelAttempt(current);} catch { current=null; }
            }
            Show(Explain(ex));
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
