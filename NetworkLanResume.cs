using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Orbit;

// Give the chat presence watcher a bounded head start for each known device.
// Seeing a contact for the first time buys one handshake window. Repeated
// presence packets cannot postpone the fallback indefinitely.
internal sealed class NetworkRoutePriority
{
    readonly Dictionary<string,(long Until,bool Seen)> checks=new();
    internal bool Prefer(string member,bool online,long now)
    {
        if (!checks.TryGetValue(member,out var check)) check=(now+6500,false);
        if (online && !check.Seen) check=(now+9000,true);
        checks[member]=check;
        return now<check.Until;
    }
    internal void Reset()=>checks.Clear();
    internal void Trim(GroupStatus state)
    {
        foreach (var id in checks.Keys.ToArray())
            if (!state.Members.Any(m=>m.ID==id && m.Approved && !m.Linked)) checks.Remove(id);
    }
}

// Called on the same dispatcher as MeshCommand. The sender of a signal is
// the authenticated chat contact mapped to this room member by the host.
// Neither the JSON identifiers nor the address of a device confer access.
internal sealed class NetworkLanResume : IDisposable
{
    readonly NetworkCoordination.Command command;
    readonly Func<string,string,Task<bool>> send;
    readonly Func<string,bool> allowed;
    readonly Dictionary<string,(string Run,string Challenge,long Until)> probes = new();
    readonly Dictionary<string,long> retry = new();
    GroupStatus state = new();
    Attempt? current;
    bool closed, driving, again;
    long resumeAfter, revision;
    static long Now => Environment.TickCount64;

    sealed record Signal(string Room,string From,string To,string Kind,string Run,string Challenge,string Data)
    {
        public override string ToString() => nameof(Signal);
    }

    sealed class Attempt(Signal signal)
    {
        internal readonly string Room=signal.Room, Self=signal.To, Member=signal.From;
        internal readonly string Run=signal.Run, Challenge=signal.Challenge, Offer=signal.Data;
        internal readonly bool Leader=signal.Kind=="ready";
        internal string Ticket="", Answer="", Proof="", Verify="", Session="";
        internal bool Sent, Finished, Compared, Permitted;
        internal long Until=Now+30000;
    }

    internal NetworkLanResume(NetworkCoordination.Command command,Func<string,string,Task<bool>> send,
        Func<string,bool> allowed)
    {
        this.command=command;
        this.send=send;
        this.allowed=allowed;
    }

    static bool Id(string? id,int size=24) => id?.Length==size && id.All(char.IsAsciiHexDigit);
    bool Active => !closed && state.Established && state.Managed && !state.NeedsApproval && !state.Revoked &&
        Id(state.Room) && Id(state.Self);
    bool Eligible(string member) => Active && Id(member) && member!=state.Self &&
        state.Members.Any(m=>m.ID==member && m.Approved && !m.Linked) && allowed(member);
    bool Leader(string member) => string.CompareOrdinal(state.Self,member)<0;
    bool Idle => current==null && state.Pending==null && Now>=resumeAfter;
    internal bool Owns(string ticket) => current is {Ticket.Length:>0} a && a.Ticket==ticket;
    internal bool Connecting(string member) => current?.Member==member;

    internal void Update(GroupStatus status)
    {
        if (closed) return;
        if (state.Room!=status.Room || state.Self!=status.Self)
        {
            current=null;
            retry.Clear();
            probes.Clear();
            resumeAfter=0;
        }
        state=status;
        revision++;
        if (current is {} a)
        {
            if (!Eligible(a.Member) || Now>=a.Until || a.Ticket!="" && !MatchesTicket(a))
                End(a);
            else Wake();
            return;
        }
        if (!Active || !Idle) { probes.Clear(); return; }
        long now=Now;
        foreach (var id in probes.Keys.ToArray())
            if (probes[id].Until<=now || !Eligible(id)) probes.Remove(id);
        foreach (var id in retry.Keys.ToArray())
            if (!Eligible(id)) retry.Remove(id);

        // A probe never reserves the sole group ticket. Probe a few peers
        // independently so an offline founder cannot hold up the whole room.
        foreach (var id in state.Members.Select(m=>m.ID).Where(id=>Eligible(id) && Leader(id) &&
            retry.GetValueOrDefault(id)<=now && !probes.ContainsKey(id))
            .OrderBy(id=>retry.GetValueOrDefault(id)).Take(3).ToArray())
        {
            if (!Idle || !Eligible(id)) break;
            string run=Guid.NewGuid().ToString("N");
            retry[id]=now+5000;
            probes[id]=(run,"",now+5000);
            _=Send(id,"probe",run,"");
        }
    }

    static bool Valid(Signal s)
    {
        if (!Id(s.Run,32) || s.Data==null) return false;
        if (s.Kind=="probe") return s.Challenge=="" && s.Data=="";
        if (!Id(s.Challenge,32)) return false;
        return s.Kind switch
        {
            "ready" or "cancel" => s.Data=="",
            "offer" or "answer" => s.Data.Length is > 8 and <= 28000 &&
                s.Data.StartsWith(s.Kind=="offer"?"OG3.":"GA3.",StringComparison.Ordinal) &&
                s.Data.Skip(4).All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_'),
            "compare" => s.Data.Length is >= 8 and <= 80 && !s.Data.Any(char.IsControl),
            _ => false
        };
    }

    internal void Receive(string member,string payload)
    {
        if (payload is not {Length:>0 and <=30000} || !Eligible(member)) return;
        Signal? s;
        try { s=JsonSerializer.Deserialize<Signal>(payload); }
        catch (JsonException) { return; }
        if (s==null || s.From!=member || s.To!=state.Self || s.Room!=state.Room || !Valid(s)) return;
        if (current is {} a)
        {
            if (a.Member!=member || a.Run!=s.Run || a.Challenge!=s.Challenge) return;
            if (s.Kind=="cancel" || Now>=a.Until) { End(a,false);return; }
            if (!a.Sent) return;
            if (s.Kind=="answer" && a.Leader && !a.Finished) a.Answer=s.Data;
            else if (s.Kind=="compare")
            {
                if (a.Proof!="" && a.Proof!=s.Data) { End(a);return; }
                a.Proof=s.Data;
            }
            else return;
            Wake();
            return;
        }
        if (!Idle) return;
        bool leader=Leader(member);
        if (s.Kind=="probe" && !leader)
        {
            if (probes.TryGetValue(member,out var old) && old.Until>Now && old.Run==s.Run) return;
            string challenge=Guid.NewGuid().ToString("N");
            probes[member]=(s.Run,challenge,Now+15000);
            _=Send(member,"ready",s.Run,challenge);
            return;
        }
        if (!probes.TryGetValue(member,out var probe) || probe.Until<=Now || probe.Run!=s.Run ||
            (leader ? s.Kind!="ready" : s.Kind!="offer" || probe.Challenge!=s.Challenge)) return;
        probes.Clear();
        current=new(s);
        Wake();
    }

    async Task<bool> Send(string member,string kind,string run,string challenge,string data="")
    {
        try
        {
            if (!Eligible(member)) return false;
            var signal=new Signal(state.Room,state.Self,member,kind,run,challenge,data);
            if (!Valid(signal)) return false;
            string payload=JsonSerializer.Serialize(signal);
            return payload.Length<=30000 && await send(member,payload);
        }
        catch (Exception) { return false; }
    }

    bool MatchesTicket(Attempt a) => state.Room==a.Room && state.Self==a.Self &&
        state.Pending is {} p && a.Ticket!="" && p.Ticket==a.Ticket && p.Peer==a.Member;

    async Task Cancel(Attempt a)
    {
        if (!MatchesTicket(a)) return;
        try { await command("cancel","",a.Member,a.Ticket,""); }
        catch (Exception) { }
    }

    void End(Attempt a,bool notify=true)
    {
        if (current!=a) return;
        current=null;
        retry[a.Member]=Now+5000;
        if (notify && Eligible(a.Member)) _=Send(a.Member,"cancel",a.Run,a.Challenge);
        _=Cancel(a);
    }

    internal void Interrupt()
    {
        probes.Clear();
        resumeAfter=Now+5000;
        if (current is {} a) End(a);
    }

    // MeshCommand calls Update before returning. Coalesce that notification
    // and finish recording the returned ticket before taking the next step.
    void Wake()
    {
        again=true;
        if (!driving) _=Drive();
    }

    async Task Drive()
    {
        driving=true;
        try
        {
            while (again && current is {} a)
            {
                again=false;
                try { await Step(a); }
                catch (Exception) { End(a); }
            }
        }
        finally { driving=false; }
    }

    async Task Apply(Attempt a,string action,string code="",string session="")
    {
        bool starting=a.Ticket=="";
        long before=revision;
        var result=await command(action,code,a.Member,a.Ticket,session);
        if (result==null || result.Room!=a.Room || result.Self!=a.Self || result.Error!="")
        { End(a);return; }
        if (revision==before && state.Room==a.Room && state.Self==a.Self) state=result;
        if (starting)
        {
            if (result.Pending is not {Coordinated:false,Ticket.Length:>0} p || p.Peer!=a.Member) { End(a);return; }
            a.Ticket=p.Ticket;
            // An interrupt may have happened while the initial POST was in flight.
            if (current!=a) { await Cancel(a);return; }
        }
        if (current==a) { a.Until=Now+30000;again=true; }
    }

    async Task Step(Attempt a)
    {
        if (!Eligible(a.Member) || Now>=a.Until) { End(a);return; }
        if (a.Ticket=="")
        {
            if (state.Pending!=null) { End(a);return; }
            await Apply(a,a.Leader?"offer":"answer",a.Offer);
            return;
        }
        if (!MatchesTicket(a) || state.Error!="") { End(a);return; }
        var p=state.Pending!;
        if (!a.Sent && p.Stage==(a.Leader?"offer":"answer") && p.Code!="")
        {
            a.Sent=true;
            if (!await Send(a.Member,p.Stage,a.Run,a.Challenge,p.Code)) End(a);
        }
        else if (a.Leader && !a.Finished && a.Answer!="" && p.Stage=="offer")
        {
            a.Finished=true;
            await Apply(a,"finish",a.Answer);
        }
        else if (p.Stage=="verify" && a.Sent && p.Capable && p.Session!="" && p.Verify!="")
        {
            if (a.Verify=="")
            {
                a.Verify=p.Verify;
                a.Session=p.Session;
                if (!await Send(a.Member,"compare",a.Run,a.Challenge,a.Verify)) End(a);
                else again=true;
                return;
            }
            if (a.Verify!=p.Verify || a.Session!=p.Session || a.Proof!="" && a.Proof!=p.Verify)
            { End(a);return; }
            if (a.Proof=="" || p.Local || a.Compared) return;
            a.Compared=true;
            await Apply(a,"confirm",session:p.Session);
        }
        else if (p.Stage=="allow" && !a.Permitted && !p.Local && p.Session!="")
        {
            if (!a.Compared || a.Verify=="" || a.Proof!=a.Verify) { End(a);return; }
            a.Permitted=true;
            // Plain allow preserves this pair's existing VPN permission.
            await Apply(a,"allow",session:p.Session);
        }
    }

    public void Dispose()
    {
        closed=true;
        Interrupt();
    }
}
