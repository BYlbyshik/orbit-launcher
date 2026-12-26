using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Orbit;

static partial class CoordinationChecks
{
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
        await a.Progress("allow");await b.Progress("allow");
        await Until(()=>a.Status.Ready && b.Status.Ready &&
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
