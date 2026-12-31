using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class NetworkCoordination
{
    // A one-use, short-lived rendezvous, exchanged out of band. The two
    // bootstrap keys are never persisted or reused for a member binding.
    sealed record VisitCard(long Inviter,CoordinationBinding Recipient,string ReturnKey,long Until)
    {
        public override string ToString() => "Private rendezvous card";
    }
    sealed class Visit(CoordinationPeer channel,bool inviting,VisitCard card)
    {
        internal readonly CoordinationPeer Channel=channel;
        internal readonly bool Inviting=inviting;
        internal readonly VisitCard Card=card;
        internal readonly string Run=card.Recipient.Nonce;
        internal readonly string Me=inviting ? "inviter":"guest";
        internal string? Ticket,Offer,Name;
        internal bool Sent,Selected,Stun,Starting;
    }
    Visit? visit;
    CancellationTokenSource? wakePoll;
    internal Func<string,string,string,Task<GroupStatus?>>? JoinVisit { get; set; }
    internal event Action? IncomingVisit;
    internal string? Invitation => visit is {Selected:false,Name:not null} v ? v.Name : null;
    internal bool InvitationStun => visit?.Stun==true;
    internal bool Visiting => visit!=null;
    internal bool VisitTicket(string ticket) => ticket.Length>0 && visit?.Ticket==ticket;
    internal bool AutoTicket(string ticket) => ticket.Length>0 && current?.Ticket==ticket;

    static bool BotNumber(long n) => n is >0 and <(1L<<52);
    bool CanVisit(long target) => !closed && bot!=null && Own!=null && BotNumber(target) &&
        target!=Own.Id && visit==null && state.Pending==null && current==null && profile.Fits(state) &&
        !profile.Peers.Any(p=>p.Remote.Bot==target);

    internal string IssueContact(long inviter)
    {
        if (Own is not { } own || !CanVisit(inviter))
        {
            Show("Укажите числовой ID другого бота, с которым ещё нет привязки. Завершите текущее приглашение.");
            return "";
        }
        var card=new VisitCard(inviter,CoordinationBinding.Create(own),
            CoordinationBinding.Create(own).Key,Now+600);
        var channel=new CoordinationPeer{Member="inviter",Local=card.Recipient,
            Remote=new(inviter,"awaiting",card.ReturnKey,card.Recipient.Nonce)};
        visit=new(channel,false,card);
        wakePoll?.Cancel();
        Show("Контакт действует 10 минут. Передайте его лично владельцу указанного бота.");
        return "OC1."+Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(card));
    }

    static VisitCard? ReadContact(string raw)
    {
        if (raw.Length>1024 || !raw.StartsWith("OC1.",StringComparison.Ordinal)) return null;
        try
        {
            var c=JsonSerializer.Deserialize<VisitCard>(Convert.FromBase64String(raw[4..]));
            if (c is not { Recipient.Ack:"",ReturnKey.Length:44 } || c.Until<=Now || c.Until>Now+630 ||
                !BotNumber(c.Inviter) || !BotNumber(c.Recipient.Bot) ||
                c.ReturnKey==c.Recipient.Key || Convert.FromBase64String(c.ReturnKey).Length!=32 ||
                CoordinationBinding.Parse(c.Recipient.Encode())==null) return null;
            return c;
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { return null; }
    }

    internal async Task InviteContact(string raw)
    {
        if (!state.Admin||ReadContact(raw.Trim()) is not { } card ||
            card.Inviter!=Own?.Id || !CanVisit(card.Recipient.Bot))
        {
            Show("Проверьте код контакта, срок и ID приглашающего бота. Приглашать может администратор сети.");
            return;
        }
        var channel=new CoordinationPeer{Member="guest",Remote=card.Recipient,
            Local=new(card.Inviter,Own.Username,card.ReturnKey,card.Recipient.Nonce)};
        var v=visit=new Visit(channel,true,card){Starting=true,Selected=true};
        wakePoll?.Cancel();
        Show("Готовим приглашение для @"+card.Recipient.Username);
        await StartVisit(v,"","");
    }

    internal async Task AcceptVisit(string alias,string stun)
    {
        if (visit is not {Selected:false,Offer:not null,Name:not null} v || bot==null || state.Pending!=null) return;
        if (!state.Established && (alias.Trim().Length is 0 or >32 || v.Stun && string.IsNullOrWhiteSpace(stun)))
        {
            Show("Введите имя в сети и заполните указанные поля.");return;
        }
        v.Starting=v.Selected=true;
        await StartVisit(v,alias.Trim(),v.Stun ? stun.Trim() : "");
    }

    async Task StartVisit(Visit v,string alias,string stun)
    {
        GroupStatus? result=null;
        try
        {
            if (v.Inviting) result=state.Admin ? await command("offer","","","","") : null;
            else if (JoinVisit!=null) result=await JoinVisit(v.Offer!,alias,stun);
            else result=await command("answer",v.Offer!,"","","");
        }
        catch (Exception) { }
        v.Starting=false;
        if (result?.Pending is not {Coordinated:false,Ticket.Length:>0} p || result.Error.Length!=0)
        {
            if (visit==v)
            {
                StopVisit(false);
                Show("Проверьте режим STUN, адрес и срок приглашения.");
            }
            return;
        }
        if (visit!=v) {await DropTicket(p.Peer,p.Ticket);return;}
        v.Ticket=p.Ticket;
        Show("Подключаемся. Перед выдачей доступа сверьте код напрямую.");
    }

    internal void StopVisit(bool cancel)
    {
        var old=visit;
        visit=null;
        if (old==null) return;
        wakePoll?.Cancel();
        if (cancel && old.Ticket!=null && state.Pending?.Ticket==old.Ticket)
            _=DropTicket(state.Pending.Peer,old.Ticket);
    }
    internal async Task DeclineVisit()
    {
        if (visit is not { } v) return;
        StopVisit(true);
        Show("Приглашение отменено.");
        if (v.Offer!=null && !v.Selected) await SendVisit(v,"decline","");
    }
    async Task SendVisit(Visit v,string kind,string data)
    {
        if (bot is not { } client||lifetime==null||v.Card.Until<=Now) return;
        var p=v.Channel;
        var signal=new CoordinationSignal(kind,v.Run,data,Now,++p.Sent);
        try
        {
            var payload=p.Seal(v.Run,v.Me,signal);
            await client.SendAsync(new NetworkBot(p.Remote.Bot,p.Remote.Username),payload,lifetime.Token);
        }
        catch (Exception ex)
        {
            if (visit!=v) return;
            StopVisit(true);
            Show(Explain(ex));
        }
    }

    static (string Name,bool Stun)? VisitName(string raw)
    {
        if (!raw.StartsWith("OG3.",StringComparison.Ordinal)||raw.Length>28000) return null;
        try
        {
            string body=raw[4..].Replace('-','+').Replace('_','/');
            using var json=JsonDocument.Parse(Convert.FromBase64String(body.PadRight((body.Length+3)/4*4,'=')));
            var r=json.RootElement;
            if (r.ValueKind!=JsonValueKind.Object || !r.TryGetProperty("Name",out var name) ||
                name.ValueKind!=JsonValueKind.String || name.GetString() is not {Length:>0 and <=96} label ||
                label.Any(c=>char.IsControl(c)||char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format))
                return null;
            return (label,r.TryGetProperty("Extended",out var ext)&&ext.ValueKind==JsonValueKind.True);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidOperationException) {return null;}
    }
    async Task VisitMessage(Visit v,NetworkBotMessage msg)
    {
        if (v.Card.Until<=Now || v.Channel.Open(v.Run,v.Me,msg,Now) is not { } x || x.Attempt!=v.Run) return;
        v.Channel.Received=x.Sequence;
        if (!v.Inviting && x.Kind=="offer" && v.Offer==null && !v.Selected &&
            msg.Sender.Username.Length>=5 && VisitName(x.Data) is { } info)
        {
            v.Channel.Remote=v.Channel.Remote with {Username=msg.Sender.Username};
            v.Offer=x.Data;
            v.Stun=info.Stun;
            v.Name=$"@{msg.Sender.Username} приглашает вас в сеть «{info.Name}»";
            Show("Получено приглашение. Доступ пока не выдан.");
            IncomingVisit?.Invoke();
        }
        else if (v.Inviting && v.Sent && v.Ticket!=null && state.Pending?.Ticket==v.Ticket)
        {
            if (x.Kind=="decline")
            {
                StopVisit(true);
                Show("Участник отклонил приглашение.");
            }
            else if (x.Kind=="answer" && state.Pending.Stage=="offer")
            {
                var response=await command("finish",x.Data,"",v.Ticket,"");
                if (visit==v && (response==null||response.Error.Length!=0))
                {
                    StopVisit(true);
                    Show("Ответ не подходит к приглашению.");
                }
            }
        }
    }

    async Task VisitStep(Visit v)
    {
        if (v.Card.Until<=Now)
        {
            StopVisit(true);
            Show("Время приглашения истекло.");
            return;
        }
        if (v.Starting || v.Ticket==null) return;
        var member=state.Members.FirstOrDefault(m=>m.Linked && m.Ticket==v.Ticket);
        if (member!=null)
        {
            StopVisit(false);
            if (Peer(member.ID)==null) await Bind(member.ID);
            return;
        }
        if (state.Pending is not { } p || p.Ticket!=v.Ticket)
        {
            StopVisit(false);
            Show("Приглашение завершено.");
            return;
        }
        if (v.Sent || p.Code.Length==0 || p.Stage!=(v.Inviting?"offer":"answer")) return;
        v.Sent=true;
        await SendVisit(v,p.Stage,p.Code);
        if (visit==v) Show(v.Inviting?"Приглашение отправлено. Ждём решения.":"Ответ отправлен. Сверьте коды на двух ПК.");
    }
}
