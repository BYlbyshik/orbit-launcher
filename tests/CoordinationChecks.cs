using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Orbit;

// Real local peer processes, isolated profiles, no external Bot API traffic,
// no physical adapter. The test broker transports opaque messages only.
static partial class CoordinationChecks
{
    static string step = "";
    static void Check(bool ok,[System.Runtime.CompilerServices.CallerLineNumber] int line=0)
    {
        if (ok) return;
        Console.WriteLine("line {0}",line);
        throw new InvalidOperationException();
    }
    static void Stage(string name) {step=name;Console.WriteLine(name);}
    static readonly ConcurrentQueue<object>[] inbox = [new(),new(),new()];
    static readonly ConcurrentQueue<string> wire=new();
    static int sequence, requests, outage, verifyAttempts, verifyOutage;
    static readonly int[] disconnected=new int[3], failedPoll=new int[3], failedSend=new int[3];
    static string Name(int i) => "SyntheticOrbit"+i+"Bot";
    static long Bot(int i) => 410000000L+i;
    static string Token(int i) => Bot(i)+":"+new string('x',31);
    sealed class Broker(int i) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel)
        {
            Interlocked.Increment(ref requests);
            object result;
            var sender=new { id=Bot(i),is_bot=true,username=Name(i) };
            switch(req.RequestUri!.Segments.Last())
            {
                case "getMe":
                    if (i==2)
                    {
                        int verifyNumber=Interlocked.Increment(ref verifyAttempts);
                        int mode=Volatile.Read(ref verifyOutage);
                        if (mode==1 && verifyNumber%2==0)
                            return new HttpResponseMessage(HttpStatusCode.OK) { Content=new StringContent("<html>Portal</html>") };
                        if (mode==1) throw new HttpRequestException("Temporary fixture outage");
                        if (mode==2) return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                            {Content=JsonContent.Create(new {ok=false,error_code=429,parameters=new {retry_after=1}})};
                    }
                    if (Interlocked.Exchange(ref outage,0)==1) throw new HttpRequestException("Temporary fixture outage");
                    result=sender;break;
                case "getWebhookInfo":result=new {url=""};break;
                case "getUpdates":
                    if (Volatile.Read(ref disconnected[i])!=0)
                    {
                        Interlocked.Increment(ref failedPoll[i]);
                        throw new HttpRequestException("Temporary fixture outage");
                    }
                    await Task.Delay(20,cancel);
                    var updates=new List<object>();
                    while(inbox[i].TryDequeue(out var m))updates.Add(m);
                    result=updates;
                    break;
                case "sendMessage":
                    if (Volatile.Read(ref disconnected[i])!=0)
                    {
                        Interlocked.Increment(ref failedSend[i]);
                        throw new HttpRequestException("Temporary fixture outage");
                    }
                    var body=await req.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken:cancel);
                    var destination=body.GetProperty("chat_id").ToString();
                    int other=Enumerable.Range(0,inbox.Length).Single(j=>
                        destination=="@"+Name(j)||destination==Bot(j).ToString());
                    Check(other!=i);
                    var text=body.GetProperty("text").GetString()!;
                    // Includes both complete ORBIT1. envelopes and ORBIT1.F. fragments.
                    Check(text.Length<=4096&&text.StartsWith("ORBIT1.",StringComparison.Ordinal)&&!text.Contains(Token(i)));
                    wire.Enqueue(text);
                    int n=Interlocked.Increment(ref sequence);
                    inbox[other].Enqueue(new {update_id=n,message=new {
                        message_id=n,date=DateTimeOffset.UtcNow.ToUnixTimeSeconds(),text,
                        from=sender,chat=new {id=sender.id,type="private"} }});
                    result=new {message_id=n,chat=new {id=Bot(other),type="private"}};
                    break;
                default:throw new InvalidOperationException();
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content=JsonContent.Create(new {ok=true,result}) };
        }
    }

    sealed class Side(string image,string root,int index) : IDisposable
    {
        readonly string folder=Path.Combine(root,index.ToString());
        readonly HttpClient http=new(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(4)};
        readonly SemaphoreSlim mutex=new(1,1);
        internal GroupStatus Status=new();
        internal bool HoldRecovery,ExpectDisconnect;
        internal int Index=>index;
        internal GroupStatus? StaleSnapshot;
        internal string? OfflineOwner;
        internal NetworkCoordination Coordinator=null!;
        Process? child;
        string endpoint="";
        internal async Task Start(Func<string,bool>? preferLocal=null)
        {
            Directory.CreateDirectory(folder);
            child=Process.Start(new ProcessStartInfo(image,"--group"){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardOutput=true,WorkingDirectory=folder
            })!;
            var url=await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(Regex.IsMatch(url??"",@"^http://127\.0\.0\.1:\d+/[0-9a-f]{48}/$"));
            endpoint=url+"group";
            Status=new();
            Coordinator=new NetworkCoordination((action,code,peer,ticket,session)=>
                Command(action,code,peer,ticket,session),folder,token=>new NetworkBotClient(token,new Broker(index)));
            Coordinator.PreferLocal=preferLocal;
            await Command();
        }
        internal async Task<GroupStatus?> Command(string action="",string code="",string peer="",string ticket="",string session="")
        {
            await mutex.WaitAsync();
            try
            {
                using var req=new HttpRequestMessage(action==""?HttpMethod.Get:HttpMethod.Post,endpoint);
                if (action!="")
                {
                    if (action=="start") throw new InvalidOperationException();
                    req.Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
                        new {Action=action,Room=Status.Room,Name="Fixture",Alias="Member"+index,Code=code,Peer=peer,Ticket=ticket,Session=session}));
                    req.Content.Headers.ContentType=new("application/json");
                }
                using var response=await http.SendAsync(req);
                response.EnsureSuccessStatusCode();
                var v=(await response.Content.ReadFromJsonAsync<GroupStatus>())!;
                Status=v with {Members=v.Members??[],Hints=v.Hints??[],Messages=v.Messages??[]};
                Check(!Status.Active&&!Status.Starting);
                // The remote service reports the deliberate edge loss on GET until the next command.
                bool dropped=action==""&&!Status.Ready&&
                    (ExpectDisconnect || HoldRecovery&&index==1&&Status.Members is [{Linked:false}]&&Status.Pending==null ||
                     OfflineOwner!=null&&Status.Members.Any(m=>m.ID==OfflineOwner&&!m.Linked))&&
                    Status.Error is "Прямая связь прервана. Обменяйтесь новыми кодами с этим участником." or
                        "Связь прервалась. Orbit проверит доступные способы восстановления. При необходимости нажмите «Связаться».";
                Check(Status.Error==""||dropped);
                // An unrelated invitation blocks automatic reconnect attempts. Keep the
                // actual edge and all inbound messages intact without pausing either peer.
                var held=HoldRecovery&&Status.Pending==null&&Status.Members.All(m=>!m.Linked);
                Coordinator.Update(StaleSnapshot ?? (held ? Status with {Pending=new GroupPending{Stage="offer"}} : Status));
                return Status;
            }
            finally {mutex.Release();}
        }
        internal async Task Progress(string action)
        {
            var p=Status.Pending!;
            await Command(action,ticket:p.Ticket,session:p.Session);
        }
        internal void CheckDisk()
        {
            var profile=CoordinationProfile.Read(folder);
            Check(profile.Peers.Count==1 && profile.Enabled);
            var pair=profile.Peers.Single();
            foreach (var file in Directory.GetFiles(folder))
            {
                string raw=Encoding.UTF8.GetString(File.ReadAllBytes(file));
                Check(!raw.Contains(pair.Local.Key)&&!raw.Contains(pair.Remote.Key)&&!raw.Contains(Token(index)));
            }
        }
        internal void Stop()
        {
            Coordinator?.Dispose();
            if (child!=null)
            {
                child.StandardInput.Close();
                if (!child.WaitForExit(5000)) {child.Kill();throw new TimeoutException();}
                child.Dispose();child=null;
            }
        }
        public void Dispose() {Stop(); http.Dispose();}
    }

    static void CheckLastText(string path)
    {
        Stage("Retain the last verified text when a direct edge drops between polls");
        using var control = new NetworkCoordination((_,_,_,_,_)=>throw new InvalidOperationException(),
            Path.Combine(path,"last-text"), _=>throw new InvalidOperationException());
        var member = new GroupMember { ID = new string('b',24), Name = "Fixture", Linked = true, Ticket = new string('c',24) };
        var online = new GroupStatus { Room = new string('d',24), Self = new string('a',24), Members = [member] };
        var last = new GroupText { Peer = member.ID, ID = new string('e',32), Ticket = member.Ticket, Text = "Last verified text" };
        var stale = last with { ID = new string('f',32), Ticket = new string('1',24) };
        var offline = online with { Members = [member with { Linked = false, Ticket = "" }], Messages = [stale,last] };
        control.Update(online);
        control.Update(offline);
        Check(control.TextLines(member.ID).Single().Id == last.ID && control.UnreadText(member.ID) == 1);
        control.MarkTextRead(member.ID);
        control.Update(offline);
        control.Update(offline with { Messages = [last with { ID = new string('2',32) }] });
        Check(control.TextCount(member.ID) == 1 && control.UnreadText(member.ID) == 0);

        // A forgotten member, another room or a newly established ticket must
        // never revive a previous edge, even if a stale batch remains in memory.
        control.Update(online);
        control.Manual("forget",member.ID);
        control.Update(offline);
        Check(control.TextCount(member.ID) == 0);
        control.Update(online);
        control.Update(offline with { Room = new string('3',24) });
        Check(control.TextCount(member.ID) == 0);
        control.Update(online);
        control.Update(offline with { Self = new string('4',24) });
        Check(control.TextCount(member.ID) == 0);
        control.Update(online);
        control.Update(online with { Members = [member with { Ticket = new string('5',24) }], Messages = [last] });
        Check(control.TextCount(member.ID) == 0);
        control.Update(online);
        control.Update(offline with { Members = [] });
        Check(control.TextCount(member.ID) == 0);
    }

    sealed class VerifyFixture(Func<string> fault) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel)
        {
            string method=req.RequestUri!.Segments.Last();
            if (method==fault()) await Task.Delay(-1,cancel);
            if (method=="getMe" && fault()=="unauthorized")
                return new(HttpStatusCode.Unauthorized){Content=JsonContent.Create(new {ok=false,description=Token(0)})};
            object result=method switch
            {
                "getMe"=>new {id=Bot(0),username=Name(0),is_bot=true},
                "getWebhookInfo"=>new {url=fault()=="webhook"?"https://hidden.invalid/"+Token(0):""},
                _=>throw new InvalidOperationException()
            };
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new {ok=true,result})};
        }
    }

    static async Task CheckBotSteps(string folder)
    {
        Stage("Connection diagnostics survive refresh and distinguish input, getMe, webhook and local storage");
        string fault="";
        var state=new GroupStatus();
        using var c=new NetworkCoordination((_,_,_,_,_)=>throw new InvalidOperationException(),folder,
            token=>new NetworkBotClient(token,new VerifyFixture(()=>fault)));
        c.Update(state);
        await c.Enable("malformed");
        Check(c.Check is {Phase:NetworkCoordination.CheckPhase.Token,Failed:true});
        fault="unauthorized";
        await c.Enable(Token(0));
        Check(c.Check is {Phase:NetworkCoordination.CheckPhase.Telegram,Failed:true} &&
            c.BotHealth.Contains("401") && !c.BotHealth.Contains(Token(0)));
        fault="getWebhookInfo";
        var task=c.Enable(Token(0));
        Check(c.Busy && !c.Connected && c.Check.Phase==NetworkCoordination.CheckPhase.Webhook);
        c.Disable(false);
        await task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!c.Check.Failed && !c.Busy && !c.Connected);
        fault="webhook";
        await c.Enable(Token(0));
        c.Update(state);
        Check(c.Check is {Phase:NetworkCoordination.CheckPhase.Webhook,Failed:true} &&
            c.BotHealth.Contains("getWebhookInfo") && !c.BotHealth.Contains("hidden.invalid") && !c.BotHealth.Contains(Token(0)));
        fault="";
        await c.Enable(Token(0));
        Check(c.Connected && c.Check is {Phase:NetworkCoordination.CheckPhase.Inbox,Failed:false});
        var badPath=Path.Combine(folder,"not-a-folder");
        File.WriteAllText(badPath,"test");
        using var bad=new NetworkCoordination((_,_,_,_,_)=>throw new InvalidOperationException(),badPath,
            token=>new NetworkBotClient(token,new VerifyFixture(()=>fault)));
        bad.Update(state);
        await bad.Enable(Token(0));
        Check(!bad.Connected && bad.Check is {Phase:NetworkCoordination.CheckPhase.Profile,Failed:true});
    }

    static async Task CheckFirstBotInRoom(string folder)
    {
        Stage("First bot in an existing network: status updates while Telegram verification is pending");
        var state=new GroupStatus {Room=new string('a',24),Self=new string('b',24),Managed=true};
        string fault="getMe";
        using var c=new NetworkCoordination((_,_,_,_,_)=>throw new InvalidOperationException(),folder,
            token=>new NetworkBotClient(token,new VerifyFixture(()=>fault)));
        c.Update(state);
        Check(c.SetProxy(new NetworkBotProxy {Mode="socks5",Address="127.0.0.1:1080"})=="");
        var checking=c.Enable(Token(0));
        Check(c.Busy && c.Check.Phase==NetworkCoordination.CheckPhase.Telegram);
        var initial=c.Check;
        for(int i=0;i<5;i++) c.Update(state with {Name="Fixture"+i,Active=i%2==0});
        Check(c.Busy && !checking.IsCompleted && c.Check==initial);
        Check(CoordinationProfile.Read(folder) is {Token:"",Own:null});
        c.Update(state with {Room=new string('c',24)});
        await checking.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!c.Busy && !c.Connected && c.Check.Failed && !c.BotHealth.Contains(Token(0)));
        Check(CoordinationProfile.Read(folder) is {Token:"",Own:null});
        c.Update(state);
        fault="getWebhookInfo";
        checking=c.Enable(Token(0));
        c.Update(state);
        Check(c.Busy && c.Check.Phase==NetworkCoordination.CheckPhase.Webhook);
        c.Update(state with {Self=new string('d',24)});
        await checking.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!c.Busy && c.Check.Failed && !c.Connected);
        c.Update(state);
        checking=c.Enable(Token(0));
        c.Update(state with {Revoked=true});
        await checking.WaitAsync(TimeSpan.FromSeconds(2));
        Check(!c.Busy && !c.Connected && c.Check.Failed && !c.Enabled);
        c.Update(state);
        fault="";
        await c.Enable(Token(0));
        c.Update(state);
        Check(c.Connected && c.Enabled && CoordinationProfile.Read(folder).Fits(state));
    }

    static async Task VerifyOfflineStartup(string folder)
    {
        Stage("Retain the protected bot through repeated failed startup verification and honour Telegram retry_after");
        const int index=2;
        var state=new GroupStatus { Room=new string('d',24), Self=new string('f',24), Managed=true };
        var settings=new CoordinationProfile { Enabled=true,Room=state.Room,Self=state.Self,
            Token=Token(index),Own=new(Bot(index),Name(index)) };
        settings.Save(folder);
        using var recovery=new NetworkCoordination((_,_,_,_,_)=>throw new InvalidOperationException(),
            folder,token=>new NetworkBotClient(token,new Broker(index)));
        async Task Until(Func<bool> done,int seconds=4)
        {
            var clock=Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed.TotalSeconds>seconds) throw new TimeoutException();
                await Task.Delay(25);
            }
        }
        try
        {
            // The profile is already verified. Interrupt each retry as an
            // interface notification would, while the next requests still fail.
            Volatile.Write(ref verifyOutage,1);
            recovery.Update(state);
            for (int n=1;n<=5;n++)
            {
                await Until(()=>Volatile.Read(ref verifyAttempts)>=n);
                Check(recovery.Busy&&recovery.Enabled&&!recovery.Connected&&CoordinationProfile.Read(folder).Enabled);
                if (n==5) Volatile.Write(ref verifyOutage,2);
                recovery.NetworkRestored();
            }
            await Until(()=>Volatile.Read(ref verifyAttempts)==6);
            Volatile.Write(ref verifyOutage,0);
            recovery.NetworkRestored();
            await Task.Delay(200);
            Check(Volatile.Read(ref verifyAttempts)==6 && recovery.Busy && recovery.Enabled);
            Check(recovery.BotHealth.Contains("проверка не удалась") && !recovery.BotHealth.Contains(Token(index)));
            await Until(()=>recovery.Connected&&!recovery.Busy,9);
            Check(Volatile.Read(ref verifyAttempts)==7 && CoordinationProfile.Read(folder).Enabled);
        }
        finally { Volatile.Write(ref verifyOutage,0); }
    }

    static async Task CheckDualRoutes(string folder)
    {
        Stage("An unanswered Telegram bot leaves the room ticket free for HTTPS, even with one peer");
        var friend=new GroupMember { ID=new string('b',24), Approved=true, Name="Friend" };
        var state=new GroupStatus { Room=new string('d',24), Self=new string('a',24), Managed=true, Members=[friend] };
        var own=new NetworkBot(Bot(0),Name(0));
        var peer=new CoordinationPeer { Member=friend.ID, Local=CoordinationBinding.Create(own),
            Remote=CoordinationBinding.Create(new(Bot(1),Name(1))) };
        new CoordinationProfile { Enabled=true,Room=state.Room,Self=state.Self, Token=Token(0),Own=own,Peers=[peer] }.Save(folder);
        int commands=0;
        using var c=new NetworkCoordination((_,_,_,_,_)=>{ commands++; return Task.FromResult<GroupStatus?>(null); },
            folder,token=>new NetworkBotClient(token,new Broker(0))) { ServerEnabled=()=>true };
        wire.Clear();
        c.Update(state);
        var start=Stopwatch.StartNew();
        while (wire.IsEmpty && commands==0 && start.Elapsed.TotalSeconds<4)
        {
            await Task.Delay(25);
            c.Update(state);
        }
        Check(c.Connected && commands==0 && !wire.IsEmpty && !c.AutoBusy);
        c.Update(state with { Pending=new GroupPending { Coordinated=true,Peer=friend.ID,Ticket=new string('c',24) } });
        c.Disable(false);
        Check(commands==0 && !c.Enabled && c.Peer(friend.ID)!=null);
        wire.Clear();
        foreach (var queue in inbox) queue.Clear();
    }

    static async Task Run(string image,string path)
    {
        CheckLastText(path);
        await CheckFirstBotInRoom(Path.Combine(path,"first-room-bot"));
        await CheckBotSteps(Path.Combine(path,"connection-steps"));
        await LanResumeCheck(image,Path.Combine(path,"lan-resume"));
        await VerifyOfflineStartup(Path.Combine(path,"startup"));
        await CheckDualRoutes(Path.Combine(path,"dual"));
        await VisitCheck(image,Path.Combine(path,"visit"));
        await OfflineOwnerCheck(image,Path.Combine(path,"offline-owner"));
        wire.Clear();
        foreach(var queue in inbox) queue.Clear();
        sequence=requests=outage=0;
        using var a=new Side(image,path,0);
        using var b=new Side(image,path,1);
        async Task Until(Func<bool> done,int seconds=15)
        {
            var watch=Stopwatch.StartNew();
            while(!done())
            {
                if (watch.Elapsed.TotalSeconds>seconds)
                {
                    Console.WriteLine("Timeout: {0}/{1}, envelopes {2}, requests {3}",
                        a.Status.Pending?.Stage??"-",b.Status.Pending?.Stage??"-",wire.Count,requests);
                    throw new TimeoutException();
                }
                await Task.Delay(120);
                await a.Command();await b.Command();
            }
        }
        Stage("A truncated optional bot profile cannot block manual use");
        Directory.CreateDirectory(Path.Combine(path,"0"));
        File.WriteAllBytes(Path.Combine(path,"0","coordination.dat"),[]);
        Stage("Create a network, direct invitation, independent confirmations");
        await a.Start();await b.Start();
        await a.Command("create");
        await a.Command("offer");
        await Until(()=>a.Status.Pending?.Stage=="offer");
        await b.Command("answer",a.Status.Pending!.Code);
        await Until(()=>b.Status.Pending?.Stage=="answer");
        await a.Command("finish",b.Status.Pending!.Code,ticket:a.Status.Pending!.Ticket);
        await Until(()=>a.Status.Pending is {Stage:"verify",Capable:true}&&b.Status.Pending is {Stage:"verify",Capable:true});
        Check(a.Status.Pending!.Verify==b.Status.Pending!.Verify);
        await a.Progress("confirm");await b.Progress("confirm");
        await Until(()=>a.Status.Pending?.Stage=="allow"&&b.Status.Pending?.Stage=="allow");
        // This two-peer fixture intentionally checks that a manually approved
        // VPN permission survives recovery, without starting either adapter.
        await a.Progress("allow-vpn");await b.Progress("allow-vpn");
        await Until(()=>a.Status.Ready&&b.Status.Ready);
        string sa=a.Status.Self,sb=b.Status.Self,room=a.Status.Room;
        string left=a.Status.Address,right=b.Status.Address;
        Check(left!=right && requests==0);
        Stage("No traffic by default, fake bot opt-in, exchange keys on verified direct edge");
        await a.Coordinator.Enable(Token(0));await b.Coordinator.Enable(Token(1));
        Check(a.Coordinator.Connected&&b.Coordinator.Connected);
        await a.Coordinator.Bind(sb);
        await Until(()=>b.Status.Members.Single().Binding.Length>0);
        Check(b.Coordinator.Peer(sa)==null && wire.IsEmpty);
        await b.Coordinator.Bind(sa);
        await Until(()=>a.Coordinator.Peer(sb)!=null&&b.Coordinator.Peer(sa)!=null);
        Stage("Switch Telegram transport while connected, keep pairing, direct ticket and VPN preferences");
        var prior=a.Coordinator.Peer(sb)!;
        a.Coordinator.Manual("cancel",sb);
        Check(!prior.Paused && a.Coordinator.Peer(sb)==prior);
        a.Coordinator.Manual("cancel",sb,cancelReturn:true);
        Check(prior.Paused);
        a.Coordinator.Resume(sb);
        Check(!prior.Paused);
        string sameTicket=a.Status.Members.Single().Ticket;
        var viaSocks=new NetworkBotProxy {Mode="socks5",Address="socks5://127.0.0.1:1080",User="demo",Password="fixture-pass-socks5"};
        Check(a.Coordinator.SetProxy(viaSocks)=="");
        await Until(()=>a.Coordinator.Connected && !a.Coordinator.Busy);
        string location=Path.Combine(path,"0");
        var saved=CoordinationProfile.Read(location);
        Check(saved.Proxy==viaSocks && saved.Own!.Id==Bot(0) && prior==a.Coordinator.Peer(sb));
        Check(saved.Peers.Single().Remote==prior.Remote && a.Status.Members.Single().Ticket==sameTicket);
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(location,"coordination.dat"))).Contains(viaSocks.Password));
        Check(a.Coordinator.SetProxy(new(){Mode="socks5",Address="https://invalid.example/"})!="");
        Check(a.Coordinator.Proxy==viaSocks && a.Coordinator.Connected);
        Check(a.Coordinator.SetProxy(new(){Mode="direct"})=="");
        await Until(()=>a.Coordinator.Connected && !a.Coordinator.Busy);
        Check(a.Coordinator.Proxy is {Mode:"direct",User:"",Password:""} && prior==a.Coordinator.Peer(sb));
        Check(a.Coordinator.SetProxy(new())=="");
        await Until(()=>a.Coordinator.Connected && !a.Coordinator.Busy);
        Check(CoordinationProfile.Read(location).Proxy==new NetworkBotProxy() && prior==a.Coordinator.Peer(sb));
        Check(a.Status.Members.Single() is {Allowed:true,Linked:true} && a.Status.Members.Single().Ticket==sameTicket);
        Stage("Pairing again on the same direct link needs a fresh matching response");
        var oldBinding=a.Coordinator.Peer(sb)!.Local;
        a.Coordinator.Forget(sb);
        await a.Coordinator.Bind(sb);
        await Until(()=>CoordinationBinding.Parse(b.Status.Members.Single().Binding)?.Nonce!=oldBinding.Nonce);
        Check(a.Coordinator.Peer(sb)==null&&a.Coordinator.Waiting(sb));
        b.Coordinator.Forget(sa);
        await b.Coordinator.Bind(sa);
        await Until(()=>a.Coordinator.Peer(sb)!=null&&b.Coordinator.Peer(sa)!=null);
        Check(a.Coordinator.Peer(sb)!.Local.Key!=oldBinding.Key);
        a.CheckDisk();b.CheckDisk();
        Stage("Protected profile, verify peer, rejection of duplicate and expired updates");
        var x=a.Coordinator.Peer(sb)!;
        var y=b.Coordinator.Peer(sa)!;
        Check(x.Remote==y.Local&&x.Local==y.Remote&&x.Local.Key!=x.Remote.Key);
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var dummy=new CoordinationSignal("compare",Guid.NewGuid().ToString("N"),"fixture-only-secret",now,1);
        var standalone=new CoordinationPeer{Local=x.Local,Remote=x.Remote,Member=x.Member,Sent=1};
        var rx=new CoordinationPeer{Local=y.Local,Remote=y.Remote,Member=y.Member};
        var packet=new NetworkBotMessage(new(Bot(0),Name(0)),standalone.Seal(room,sa,dummy));
        Check(!packet.Text.Contains(dummy.Data)&&rx.Open(room,sb,packet,now)==dummy);
        Check(rx.Open(room,sb,packet,now+181)==null);
        Check(rx.Open(room,sa,packet,now)==null);
        Check(rx.Open(room,sb,packet with {Sender=new(Bot(1),Name(1))},now)==null);
        rx.Received=1;
        Check(rx.Open(room,sb,packet,now)==null);
        Stage("Disabling during an automated invitation cancels only its own pending ticket");
        var priority=new NetworkRoutePriority();
        Check(priority.Prefer(sa,false,0) && priority.Prefer(sa,false,5000) && !priority.Prefer(sa,false,6500));
        Check(priority.Prefer(sa,true,7000) && !priority.Prefer(sa,true,16000));
        Check(priority.Prefer(sb,true,17000) && !priority.Prefer(sa,true,17000));
        priority.Reset();
        Check(priority.Prefer(sa,true,18000));
        a.Stop();b.Stop();
        var leader=x.IsLeader(sa)?a:b;
        var waitingInbox=inbox[leader==a?1:0];
        int priorOffers=waitingInbox.Count;
        await leader.Start(_=>true);
        for (int n=0;n<6;n++) { await Task.Delay(100); await leader.Command(); }
        Check(leader.Status.Pending==null && waitingInbox.Count==priorOffers &&
            leader.Coordinator.RecoveryStatus(leader.Status.Members.Single().ID).Contains("локальной сети"));
        leader.Coordinator.PreferLocal=_=>false;
        // Keep the first offer in the mock broker while its addressee is
        // offline. The restarted host must supersede that obsolete attempt.
        for(int i=0;i<100&&(leader.Status.Pending==null || waitingInbox.Count==priorOffers);i++)
        {
            await Task.Delay(100);
            await leader.Command();
        }
        Check(leader.Status.Pending is { Stage:"offer" } && waitingInbox.Count>priorOffers);
        var diagnostics=leader.Coordinator.RecoveryStatus(leader.Status.Members.Single().ID);
        Check(diagnostics.Contains("Telegram принял") && diagnostics.Contains("доставка пока не подтверждена"));
        Check(!diagnostics.Contains(leader.Status.Pending!.Code) && leader.Coordinator.BotHealth.StartsWith("Ваш бот"));
        leader.Coordinator.Disable(false);
        for(int i=0;i<60&&leader.Status.Pending!=null;i++)
        {
            await Task.Delay(100);
            await leader.Command();
        }
        Check(leader.Status.Pending==null&&!leader.Coordinator.Connected);
        Check(leader.Coordinator.BotHealth.Contains("выключен"));
        await leader.Coordinator.Enable("");
        Check(leader.Coordinator.Connected);
        Stage("Restart both hosts, supersede the queued stale offer and recover after the temporary outage");
        outage=1;
        a.Stop();b.Stop();
        await a.Start();await b.Start();
        await Until(()=>a.Status.Ready&&b.Status.Ready,42);
        Check(a.Status.Address==left&&b.Status.Address==right&&a.Status.Self==sa&&b.Status.Self==sb);
        Check(wire.Count>=4&&wire.All(m=>!m.Contains(room)&&!m.Contains(sa)&&!m.Contains(sb)&&
            !m.Contains(x.Local.Key)&&!m.Contains(y.Local.Key)&&!m.Contains("ORB3.")&&!m.Contains("ANS3.")));
        Stage("Direct text stays on the verified edge even with both bots online");
        Check(a.Coordinator.Connected&&b.Coordinator.Connected);
        Check(a.Status.Members.Single().Linked&&b.Status.Members.Single().Linked);
        Check(a.Coordinator.RecoveryStatus(sb).Contains("восстановлена") && b.Coordinator.RecoveryStatus(sa).Contains("восстановлена"));
        Check(b.Coordinator.TextCount(sa)==0);
        const string direct="Fixture direct · проверка доставки";
        int before=wire.Count;
        Check(await a.Coordinator.SendText(sb,direct,false));
        await Until(()=>b.Coordinator.TextCount(sa)==1);
        Check(b.Status.Messages.Count(m=>m.Peer==sa&&m.Ticket==b.Status.Members.Single().Ticket&&m.Text==direct)==1);
        var receivedDirect=b.Coordinator.TextLines(sa).Single();
        Check(receivedDirect.Body==direct&&!receivedDirect.Mine&&!receivedDirect.ViaBot);
        Check(receivedDirect.Id==a.Coordinator.TextLines(sb).Single().Id);
        Check(b.Coordinator.UnreadText(sa)==1);
        b.Coordinator.MarkTextRead(sa);
        await b.Command();
        Check(b.Coordinator.TextCount(sa)==1&&b.Coordinator.UnreadText(sa)==0&&wire.Count==before);

        Stage("Losing the direct connection does not authorize bot delivery");
        a.HoldRecovery=b.HoldRecovery=true;
        await a.Command("disconnect",peer:sb,ticket:a.Status.Members.Single().Ticket);
        await Until(()=>!a.Status.Members.Single().Linked&&!b.Status.Members.Single().Linked);
        Check(a.Coordinator.Peer(sb) is {Paused:false,Backup:false}&&b.Coordinator.Peer(sa) is {Paused:false,Backup:false});
        Check(!await a.Coordinator.SendText(sb,"Fixture no route",false));
        Check(!await a.Coordinator.SendText(sb,"Fixture no permission",true));
        Check(wire.Count==before&&b.Coordinator.TextCount(sa)==1);

        Stage("Explicit backup delivery is opaque to the synthetic broker");
        const string backup="FixtureBackup-opaque-message-only";
        a.Coordinator.SetBackup(sb,true);
        b.Coordinator.SetBackup(sa,true);
        Check(a.Coordinator.Peer(sb)!.Backup&&b.Coordinator.Peer(sa)!.Backup);
        Check(await a.Coordinator.SendText(sb,backup,true));
        await Until(()=>b.Coordinator.TextCount(sa)==2);
        var packets=wire.Skip(before).ToArray();
        Check(packets.Length>0&&packets.All(m=>!m.Contains(backup)&&!m.Contains("Fixture direct")&&
            !m.Contains(room)&&!m.Contains(sa)&&!m.Contains(sb)));
        Check(!a.Status.Members.Single().Linked&&!b.Status.Members.Single().Linked);
        Check(!b.Status.Messages.Any(m=>m.Text==backup));
        var receivedBackup=b.Coordinator.TextLines(sa).Last();
        Check(receivedBackup.Body==backup&&!receivedBackup.Mine&&receivedBackup.ViaBot);
        Check(receivedBackup.Id==a.Coordinator.TextLines(sb).Last().Id&&b.Coordinator.UnreadText(sa)==1);

        Stage("Receiver revocation rejects even a fresh authenticated envelope");
        b.Coordinator.SetBackup(sa,false);
        var processed=b.Coordinator.Peer(sa)!.Received;
        before=wire.Count;
        const string withdrawn="FixtureReceiverOptedOut-opaque-message";
        Check(await a.Coordinator.SendText(sb,withdrawn,true));
        // Wait until the receiver consumes this exact sequence, not a timer.
        var sent=a.Coordinator.Peer(sb)!.Sent;
        Check(sent>processed);
        await Until(()=>b.Coordinator.Peer(sa)!.Received==sent);
        Check(wire.Count>before&&wire.Skip(before).All(m=>!m.Contains(withdrawn)));
        Check(b.Coordinator.TextCount(sa)==2&&b.Coordinator.UnreadText(sa)==1);

        Stage("Revoking sender consent stops further dispatch");
        a.Coordinator.SetBackup(sb,false);
        before=wire.Count;
        Check(!a.Coordinator.Peer(sb)!.Backup&&!b.Coordinator.Peer(sa)!.Backup);
        Check(!await a.Coordinator.SendText(sb,"Fixture revoked",true));
        await b.Command();
        Check(wire.Count==before&&b.Coordinator.TextCount(sa)==2);

        Stage("Re-establish direct connectivity after the isolated fallback scenario");
        a.Stop();b.Stop();
        a.HoldRecovery=b.HoldRecovery=false;
        await a.Start();await b.Start();
        await Until(()=>a.Status.Ready&&b.Status.Ready,42);
        Check(a.Status.Address==left&&b.Status.Address==right&&a.Status.Self==sa&&b.Status.Self==sb);
        Check(!a.Coordinator.Peer(sb)!.Backup&&!b.Coordinator.Peer(sa)!.Backup);
        Check(a.Coordinator.TextCount(sb)==0&&b.Coordinator.TextCount(sa)==0);
        await HandoverCheck(leader,leader==a?b:a);
        Stage("Manual disconnect pauses coordination, deletion and disabling persist");
        a.Coordinator.Manual("disconnect",sb);
        await a.Command("disconnect",peer:sb,ticket:a.Status.Members.Single().Ticket);
        Check(a.Coordinator.Peer(sb)!.Paused);
        a.Coordinator.Disable(true);b.Coordinator.Disable(false);
        a.Stop();b.Stop();
        int old=requests;
        await a.Start();await b.Start();
        await Task.Delay(500);
        Check(requests==old&&!a.Coordinator.Enabled&&!b.Coordinator.Enabled&&a.Coordinator.Own==null);
        Console.WriteLine("PASS direct bootstrap, Wi-Fi recovery, pause/resume, offline restart, direct text, backup consent and revocation");
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length!=1||!Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-coordination-")) return 2;
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        int code=1;
        app.Startup+=async (_,_)=>{
            try {await Run(args[0],Environment.CurrentDirectory);code=0;}
            catch(Exception e){Console.WriteLine("FAIL {0} ({1})",step,e.GetType().Name);}
            finally {app.Shutdown();}
        };
        app.Run();
        return code;
    }
}
