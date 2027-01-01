using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

static partial class CoordinationChecks
{
    static async Task OfflineOwnerCheck(string image,string path)
    {
        wire.Clear();
        foreach(var queue in inbox) queue.Clear();
        using var owner=new Side(image,path,0);
        using var b=new Side(image,path,1);
        using var c=new Side(image,path,2);
        Side[] devices=[owner,b,c];
        static GroupMember? Edge(Side from,Side to) => from.Status.Members.FirstOrDefault(m=>m.ID==to.Status.Self);
        static bool Direct(Side from,Side to) => Edge(from,to) is {Approved:true,Linked:true,Allowed:false,Active:false,Ticket.Length:>0};
        static bool Paired(Side from,Side to) => from.Coordinator.Peer(to.Status.Self) is { Paused:false, Backup:false };
        async Task Until(Func<bool> done,int seconds=20)
        {
            var clock=Stopwatch.StartNew();
            while(!done())
            {
                if (clock.Elapsed.TotalSeconds>seconds)
                {
                    Console.WriteLine("Timeout: {0}, envelopes {1}",string.Join(", ",devices.Select(d=>
                        $"{d.Status.Pending?.Stage??"-"}/{d.Status.Members.Count(m=>m.Linked)} linked/{d.Coordinator.Connected}")),wire.Count);
                    throw new TimeoutException();
                }
                await Task.Delay(120);
                foreach(var d in devices) await d.Command();
            }
        }
        async Task Connect(Side from,Side to,string action,bool pair=true)
        {
            await from.Command(action);
            await Until(()=>from.Status.Pending?.Stage=="offer");
            await to.Command("answer",from.Status.Pending!.Code);
            await Until(()=>to.Status.Pending?.Stage=="answer");
            await from.Command("finish",to.Status.Pending!.Code,ticket:from.Status.Pending!.Ticket);
            await Until(()=>from.Status.Pending is {Stage:"verify",Capable:true} && to.Status.Pending is {Stage:"verify",Capable:true});
            Check(from.Status.Pending!.Verify==to.Status.Pending!.Verify);
            await from.Progress("confirm");await to.Progress("confirm");
            await Until(()=>from.Status.Pending?.Stage=="allow"&&to.Status.Pending?.Stage=="allow");
            await from.Progress("allow-chat");await to.Progress("allow-chat");
            await Until(()=>Direct(from,to)&&Direct(to,from));
            if (pair) await Until(()=>Paired(from,to)&&Paired(to,from));
        }

        Stage("Approve two members and opt all three devices into pairing on verified direct links");
        foreach(var d in devices) await d.Start();
        await owner.Command("create");
        for(int i=0;i<devices.Length;i++)
        {
            await devices[i].Coordinator.Enable(Token(i));
            Check(devices[i].Coordinator.Connected);
            devices[i].Coordinator.SetAutoBind(true);
        }
        await Connect(owner,b,"offer");
        await Connect(owner,c,"offer");
        await Connect(b,c,"offer-member");
        var admin=owner.Status.Self;
        Check(owner.Status.Admin&&owner.Status.Members.All(m=>m.CanRevoke));
        Check(wire.IsEmpty);
        foreach(var d in new[]{b,c})
        {
            Check(d.Status.OwnerID==admin&&!d.Status.Admin&&!d.Status.CanInvite&&d.Status.Managed);
            Check(d.Status.Members.Length==2&&d.Status.Members.All(m=>m.Approved&&!m.CanRevoke&&m.Linked&&!m.Allowed));
            // The unavailable peer is first in both persisted lists. A retry of that
            // peer must not monopolize the only transport invitation slot for 150 s.
            var profile=CoordinationProfile.Read(Path.Combine(path,d==b?"1":"2"));
            Check(profile.Peers.Count==2&&profile.Peers[0].Member==admin);
            d.OfflineOwner=admin;
        }
        string sb=b.Status.Self,sc=c.Status.Self,room=b.Status.Room;
        string prior=Edge(b,c)!.Ticket;
        Stage("Existing member chat survives the owner's departure without routing messages through the broker");
        devices=[b,c];
        owner.Stop();
        // A stopped process can disappear without a final UDP packet. A
        // verified edge is then paused after 6s, retained for up to 30s.
        // It must stop carrying traffic well before the ticket expires.
        await Until(()=>devices.All(d=>d.Status.Members.Any(m=>m.ID==admin &&
            (!m.Linked || (m.Recovering && !m.MediaReady && !m.Active)))), 15);
        Check(Direct(b,c)&&Direct(c,b));
        const string before="Fixture direct before restart";
        Check(await b.Coordinator.SendText(sc,before,false));
        await Until(()=>c.Coordinator.TextCount(sb)==1);
        Check(c.Coordinator.TextLines(sb).Single() is {Body:before,ViaBot:false});
        await Until(()=>devices.All(d=>d.Status.Members.Any(m=>m.ID==admin&&!m.Linked)),35);

        Stage("Both members restart without the owner and recover their chat-only edge via coordination");
        b.Stop();c.Stop();
        wire.Clear();
        foreach(var queue in inbox) queue.Clear();
        await b.Start();await c.Start();
        await Until(()=>Direct(b,c)&&Direct(c,b),42);
        Check(b.Status.Self==sb&&c.Status.Self==sc&&b.Status.Room==room&&c.Status.Room==room);
        Check(Edge(b,c)!.Ticket!=prior&&Paired(b,c)&&Paired(c,b));
        Check(devices.All(d=>!d.Status.Admin&&d.Status.OwnerID==admin&&d.Status.Members.Any(m=>m.ID==admin&&!m.Linked)));
        Check(b.Coordinator.Peer(sc)!.Received>0&&c.Coordinator.Peer(sb)!.Received>0);
        Check(!wire.IsEmpty&&wire.All(msg=>!msg.Contains(room)&&!msg.Contains(sb)&&!msg.Contains(sc)&&
            !msg.Contains("OG3.")&&!msg.Contains("GA3.")&&!msg.Contains(before)));
        const string after="Fixture direct after restart";
        Check(await c.Coordinator.SendText(sb,after,false));
        await Until(()=>b.Coordinator.TextCount(sc)==1);
        Check(b.Coordinator.TextLines(sc).Single() is {Body:after,ViaBot:false});
        Check(wire.All(msg=>!msg.Contains(after)));

        Stage("The pair's initiator restarts before its peer's next poll while the owner is still offline");
        var (returning,remaining)=c.Coordinator.Peer(sb)!.IsLeader(sc) ? (c,b) : (b,c);
        var returningId=returning.Status.Self;
        prior=Edge(b,c)!.Ticket;
        var lastDelivery=remaining.Coordinator.Peer(returningId)!.Received;
        returning.Stop();
        await returning.Start();
        await Until(()=>Direct(b,c)&&Direct(c,b),42);
        Check(Edge(b,c)!.Ticket!=prior&&remaining.Coordinator.Peer(returningId)!.Received>lastDelivery);
        Check(Edge(b,owner) is {Linked:false}&&Edge(c,owner) is {Linked:false});

        Stage("Auto-pair cannot undo a forgotten or paused binding, even on a fresh manually approved edge");
        foreach(var d in devices) d.Coordinator.Manual("disconnect",admin);
        b.Coordinator.Forget(sc);
        c.Coordinator.Manual("disconnect",sb);
        b.Stop();c.Stop();
        wire.Clear();
        foreach(var queue in inbox) queue.Clear();
        await b.Start();await c.Start();
        await Until(()=>devices.All(d=>d.Coordinator.Connected));
        Check(devices.All(d=>d.Coordinator.AutoBind&&d.Status.Pending==null&&d.Status.Members.All(m=>!m.Linked)));
        Check(b.Coordinator.Peer(sc)==null&&c.Coordinator.Peer(sb) is {Paused:true});
        await Connect(b,c,"offer-member",pair:false);
        await b.Command();await c.Command();
        Check(!b.Coordinator.Waiting(sc)&&b.Coordinator.Peer(sc)==null&&c.Coordinator.Peer(sb) is {Paused:true});
        Check(wire.IsEmpty);
    }

    // Real Transport processes never restart here. A missing edge is induced by
    // releasing a single peer, while one dispatcher temporarily sees its prior
    // snapshot. The broker can independently fail polling and sending.
    static async Task HandoverCheck(Side leader, Side follower)
    {
        string a=leader.Status.Self,b=follower.Status.Self;
        bool Linked() => leader.Status.Members is [{Linked:true,Allowed:true,Active:false}] &&
            follower.Status.Members is [{Linked:true,Allowed:true,Active:false}];
        async Task Until(Func<bool> done,int seconds=22)
        {
            var clock=Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed.TotalSeconds>seconds)
                {
                    Console.WriteLine("Timeout: {0}/{1}, envelopes {2}, requests {3}",
                        leader.Status.Pending?.Stage??"-",follower.Status.Pending?.Stage??"-",wire.Count,requests);
                    throw new TimeoutException();
                }
                await Task.Delay(130);
                await leader.Command();
                await follower.Command();
            }
        }
        void DisconnectCheck()
        {
            Check(leader.Coordinator.Enabled && follower.Coordinator.Enabled && leader.Coordinator.Connected &&
                follower.Coordinator.Connected && !leader.Status.Active && !follower.Status.Active);
        }
        string Prior(Side d)=>d.Status.Members.Single().Ticket;
        leader.ExpectDisconnect=follower.ExpectDisconnect=true;
        Stage("Follower notices the old route loss only after receiving the replacement offer");
        string ticket=Prior(follower);
        long received=follower.Coordinator.Peer(a)!.Received;
        follower.StaleSnapshot=follower.Status;
        await leader.Command("disconnect",peer:b,ticket:Prior(leader));
        await Until(()=>leader.Status.Pending?.Stage=="offer" && follower.Coordinator.Peer(a)!.Received>received);
        Check(follower.Status.Pending is null && !follower.Status.Members.Single().Linked);
        follower.StaleSnapshot=null;
        await Until(Linked);
        Check(ticket!=Prior(follower));
        DisconnectCheck();

        Stage("Wi-Fi outage, failed bot poll and send, immediate recovery on interface restoration");
        ticket=Prior(leader);
        int offline=leader.Index;
        int previousPoll=Volatile.Read(ref failedPoll[offline]), previousSend=Volatile.Read(ref failedSend[offline]);
        Volatile.Write(ref disconnected[offline],1);
        await leader.Command("disconnect",peer:b,ticket:ticket);
        await Until(()=>Volatile.Read(ref failedPoll[offline])>previousPoll &&
            Volatile.Read(ref failedSend[offline])>previousSend && leader.Status.Pending==null);
        DisconnectCheck();
        Volatile.Write(ref disconnected[offline],0);
        leader.Coordinator.NetworkRestored();
        await Until(Linked,18);
        Check(ticket!=Prior(leader));
        DisconnectCheck();

        Stage("Manual pause persists through interface changes; Resume reaches a waiting leader");
        ticket=Prior(follower);
        follower.Coordinator.Manual("disconnect",a);
        await follower.Command("disconnect",peer:a,ticket:ticket);
        var before=leader.Coordinator.Peer(b)!.Sent;
        await Until(()=>leader.Status.Pending is {Stage:"offer"} && leader.Coordinator.Peer(b)!.Sent>before &&
            !inbox[follower.Index].IsEmpty);
        inbox[follower.Index].Clear();
        follower.Coordinator.NetworkRestored();
        await follower.Command();
        Check(follower.Coordinator.Peer(a) is {Paused:true} && follower.Status.Pending==null);
        follower.Coordinator.Resume(a);
        await Until(Linked,20);
        DisconnectCheck();
        Check(ticket!=Prior(follower));

        Stage("A manual invitation to the same 3.0.7 profile survives network notifications");
        ticket=Prior(leader);
        leader.Coordinator.Manual("disconnect",b);
        follower.Coordinator.Manual("disconnect",a);
        await leader.Command("disconnect",peer:b,ticket:ticket);
        await Until(()=>!follower.Status.Members.Single().Linked);
        leader.Coordinator.Manual("offer",b);
        await leader.Command("offer",peer:b);
        await Until(()=>leader.Status.Pending?.Stage=="offer");
        var manual=leader.Status.Pending!;
        leader.Coordinator.NetworkRestored();
        follower.Coordinator.NetworkRestored();
        follower.Coordinator.Manual("answer",a);
        await follower.Command("answer",manual.Code,peer:a);
        await Until(()=>follower.Status.Pending?.Stage=="answer");
        Check(leader.Status.Pending!.Ticket==manual.Ticket);
        await leader.Command("finish",follower.Status.Pending!.Code,peer:b,ticket:manual.Ticket);
        await Until(()=>leader.Status.Pending is {Stage:"verify",Capable:true} &&
            follower.Status.Pending is {Stage:"verify",Capable:true});
        Check(leader.Status.Pending!.Verify==follower.Status.Pending!.Verify);
        await leader.Progress("confirm");await follower.Progress("confirm");
        await Until(()=>leader.Status.Pending?.Stage=="allow"&&follower.Status.Pending?.Stage=="allow");
        await leader.Progress("allow");await follower.Progress("allow");
        await Until(Linked);
        Check(leader.Status.Self==a&&follower.Status.Self==b&&ticket!=Prior(leader));
        Check(leader.Coordinator.Peer(b) is {Paused:true}&&follower.Coordinator.Peer(a) is {Paused:true});
        leader.Coordinator.Resume(b);
        follower.Coordinator.Resume(a);
        DisconnectCheck();
    }

    static async Task VisitCheck(string image,string path)
    {
        using var a=new Side(image,path,0);
        using var b=new Side(image,path,1);
        async Task Until(Func<bool> done)
        {
            var clock=Stopwatch.StartNew();
            while(!done())
            {
                if (clock.Elapsed.TotalSeconds>25)
                {
                    Console.WriteLine("Timeout: {0}/{1}, envelopes {2}, requests {3}",
                        a.Status.Pending?.Stage??"-",b.Status.Pending?.Stage??"-",wire.Count,requests);
                    throw new TimeoutException();
                }
                await Task.Delay(120);
                await a.Command();await b.Command();
            }
        }
        Stage("Opt-in before joining, contact addressed to one bot, decline without joining");
        await a.Start();await b.Start();
        await a.Command("create");
        await a.Coordinator.Enable(Token(0));
        await b.Coordinator.Enable(Token(1));
        Check(a.Coordinator.Connected && b.Coordinator.Connected);
        Check(b.Coordinator.IssueContact(Bot(1))=="");
        var wrong=b.Coordinator.IssueContact(Bot(2));
        await a.Coordinator.InviteContact(wrong);
        Check(!a.Coordinator.Visiting&&a.Status.Pending==null);
        await b.Coordinator.DeclineVisit();
        var contact=b.Coordinator.IssueContact(Bot(0));
        Check(contact.StartsWith("OC1.")&&!contact.Contains(Token(1)));
        int requestsShown=0;
        b.Coordinator.IncomingVisit+=()=>requestsShown++;
        await a.Coordinator.InviteContact(contact);
        await Until(()=>b.Coordinator.Invitation!=null);
        Check(requestsShown==1&&b.Status.Pending==null&&!b.Status.Established&&b.Coordinator.Invitation!.Contains("Fixture"));
        await b.Coordinator.DeclineVisit();
        await Until(()=>!a.Coordinator.Visiting&&a.Status.Pending==null);
        Check(b.Status.Room==""&&b.Status.Pending==null);
        Stage("Accept a fresh private invitation, verify directly and exchange durable keys");
        var fresh=b.Coordinator.IssueContact(Bot(0));
        Check(contact!=fresh);
        await a.Coordinator.InviteContact(fresh);
        await Until(()=>b.Coordinator.Invitation!=null);
        Check(requestsShown==2);
        await b.Coordinator.AcceptVisit("Member1","");
        await Until(()=>a.Status.Pending is {Stage:"verify",Capable:true} && b.Status.Pending is {Stage:"verify",Capable:true});
        Check(!a.Status.Ready && !b.Status.Ready && a.Status.Pending!.Verify==b.Status.Pending!.Verify);
        await a.Progress("confirm");await b.Progress("confirm");
        await Until(()=>a.Status.Pending?.Stage=="allow"&&b.Status.Pending?.Stage=="allow");
        await a.Progress("allow-chat");await b.Progress("allow-chat");
        await Until(()=>a.Status.Members is [{Linked:true,Allowed:false}]&&b.Status.Members is [{Linked:true,Allowed:false}]&&
            a.Coordinator.Peer(b.Status.Self)!=null && b.Coordinator.Peer(a.Status.Self)!=null);
        a.CheckDisk();b.CheckDisk();
        var pair=a.Coordinator.Peer(b.Status.Self)!;
        Check(pair.Remote==b.Coordinator.Peer(a.Status.Self)!.Local);
        Check(wire.All(msg=>!msg.Contains(pair.Local.Key)&&!msg.Contains(pair.Remote.Key)&&
            !msg.Contains("OG3.")&&!msg.Contains("GA3.")&&!msg.Contains("Fixture")&&!msg.Contains(a.Status.Room)));
        Stage("Leaving removes the network and stops background coordination");
        b.Coordinator.Manual("leave","");
        await b.Command("leave");
        Check(!b.Coordinator.Connected&&b.Coordinator.Own==null&&b.Status.Room=="");
    }
}
