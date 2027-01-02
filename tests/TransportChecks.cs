using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using static Orbit.TransportChecks;

namespace Orbit;

// Entry point for the isolated build in Check-Transport.ps1 only.
static class TransportChecks
{
    internal static string? Copied { get; set; }
    internal static bool Guest;
    static string step = "initialization";
    static int children;
    static Process? child;

    internal static void Record(Process process)
    {
        child = Process.GetProcessById(process.Id);
        _ = child.Handle;
        Interlocked.Increment(ref children);
    }

    internal static bool PhoneRoom => Environment.GetCommandLineArgs().Contains("--mobile-room-check");
    internal static bool CallRecovery => Environment.GetCommandLineArgs().Contains("--call-recovery");
    internal static void Verify(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new InvalidOperationException { Data = { ["assertLine"] = line } };
    }

    internal static void SingleChild(bool exited)
        => Verify(children == 1 && child != null && child.HasExited == exited);

    internal static void Step(string name)
    {
        step = name;
        File.AppendAllText("report.txt", name + Environment.NewLine);
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args is not (["--transport-check"] or ["--transport-check","--mobile-room-check"] or
            ["--transport-check","--call-recovery"]) ||
            !Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-link-check-", StringComparison.Ordinal)) return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            int result = 1;
            try
            {
                typeof(Catalog).GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!
                    .SetValue(null, Path.Combine(Environment.CurrentDirectory, "synthetic-profile"));
                OrbitDiagnostics.Start(Path.Combine(Catalog.Data,"diagnostics"),"messenger");
                MenuTheme.Install(app);
                if (File.Exists("Coordinator.exe"))
                {
                    await TransportWindow.CheckContacts();
                    Step("PASS");
                    result = 0;
                    return;
                }
                if (!PhoneRoom && !CallRecovery)
                {
                    await NetworkSignalChecks.Run();
                    await NetworkBotChecks.Run();
                    await TransportWindow.RunChecks();
                    await TransportWindow.CheckCenter();
                }
                await TransportWindow.CheckSharedRoom();
                Step("Diagnostics: local Transport handshake and linkage in a redacted ZIP");
                Verify(OrbitDiagnostics.Current!.Export("test-diagnostics.zip") > 0);
                using (var zip = System.IO.Compression.ZipFile.OpenRead("test-diagnostics.zip"))
                using (var log = new StreamReader(zip.GetEntry("events.jsonl")!.Open()))
                {
                    var records = log.ReadToEnd();
                    Verify(records.Contains("peer-linked") && records.Contains("ice-connected"));
                    Verify(!records.Contains("OG3.") && !records.Contains("GA3.") && !records.Contains("127.0.0.1"));
                }
                Step("PASS");
                result = 0;
            }
            catch (Exception ex)
            {
                // Never log a capability URL or a JS exception containing one.
                var location = ex.Data["assertLine"] is int line ? " line " + line :
                    " in " + new StackTrace(ex, false).GetFrame(0)?.GetMethod()?.Name;
                File.AppendAllText("report.txt", "FAIL " + step + " (" + ex.GetType().Name + location + ")\n");
            }
            finally
            {
                OrbitDiagnostics.Stop();
                child?.Dispose();
                app.Shutdown(result);
            }
        };
        return app.Run();
    }
}

sealed partial class TransportWindow
{
    internal static async Task CheckSharedRoom()
    {
        Step("Two isolated LAN clients discover a private room and apply through Orbit, VPN remains off");
        using var left=NetworkSignalChecks.Client("Алекс");
        using var right=NetworkSignalChecks.Client("Мира");
        left.AddContact(right.ContactCode());
        right.AddContact(left.ContactCode());
        Verify(await left.Ping(right.Id,CancellationToken.None));
        TransportWindow Start(LocalMessenger service,bool guest)
        {
            var center=new TransportWindow(new FontFamily("Segoe UI"),()=>{}) {
                ShowInTaskbar=false,ShowActivated=false,IsHitTestVisible=false,Opacity=0,WindowStyle=WindowStyle.None,
                WindowStartupLocation=WindowStartupLocation.Manual,Left=0,Top=0,Width=1140,Height=775,
                LocalService=()=>service };
            Native.MakeOverlayClickThrough(new WindowInteropHelper(center).EnsureHandle());
            service.NetworkSignal+=(peer,msg)=>center.Dispatcher.InvokeAsync(()=>center.ReceiveSignal(peer,msg));
            Guest=guest;
            try { center.SelectPage(true);center.Show(); }
            finally { Guest=false; }
            return center;
        }
        var host=Start(left,false);
        var client=Start(right,true);
        try
        {
            await Until(()=>Task.FromResult(host.network!.HasProfile && client.network!.HasProfile));
            Verify(!host.IsActive && !client.IsActive);
            await host.network!.CreateSample();
            host.network.RouteSample();
            await Until(()=>Task.FromResult(FindCenter<TextBlock>(host,b=>b.Text=="Wi-Fi")!=null));
            host.CaptureCenter("network-settings");
            host.network.RouteSample(false);
            Verify(!client.VisibleNetworks().Any());
            host.network.PublishSample();
            await Until(()=>Task.FromResult(client.VisibleNetworks().Count()==1));
            var (peer,ad)=client.VisibleNetworks().Single();
            Verify(peer==left.Id && !ad.Internet && ad.Code=="" && ad.Name=="Вечерняя команда");
            Verify(RoomSignal.Read((ad with {Code="OG3.demo"}).Encode())==null);
            Verify(RoomSignal.Read((ad with {Name="Bad\nroom"}).Encode())==null);
            client.CaptureCenter("networks");
            var action=FindCenter<Button>(client.network!,b=>AutomationProperties.GetName(b)=="Запросить вход");
            Verify(action is {IsVisible:true});
            action!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            client.CaptureCenter("join-request");
            await client.network!.RequestSample(peer,ad);
            await Until(()=>Task.FromResult(host.network.HasRequests));
            host.CaptureCenter("network-approval");
            Verify(host.network.SampleIdle && client.network.SampleIdle);
            host.network.AcceptSample();
            Step("Exchange real OG3 and GA3 over the authenticated chat, stop at bilateral verification");
            await Until(()=>Task.FromResult(host.network.CheckWord!=null && client.network.CheckWord!=null));
            Verify(host.network.CheckWord==client.network.CheckWord && host.network.CheckWord!.Split(' ').Length==3);
            Verify(left.Profile.Messages.Length==0 && right.Profile.Messages.Length==0);
            Step("Confirm both test users, allow chat, revoke VPN for one peer and verify that the chat stays linked");
            await host.network.SampleAction("confirm");
            await client.network.SampleAction("confirm");
            await Until(()=>Task.FromResult(host.network.CanAllow && client.network.CanAllow));
            host.CaptureCenter("choose-access");
            await host.network.SampleAction("allow-vpn");
            await client.network.SampleAction("allow-chat");
            await Until(()=>Task.FromResult(host.network.LinkedSample && client.network.LinkedSample));
            Verify(host.CurrentSlot!.ReturnPeers.GetValueOrDefault(host.network.RemoteMembers.Single(m=>m.Linked).ID)==right.Id);
            Verify(client.CurrentSlot!.ReturnPeers.GetValueOrDefault(client.network.RemoteMembers.Single(m=>m.Linked).ID)==left.Id);
            await host.network.RevokeSample();
            Verify(client.network.ChatOnlySample);
            if (CallRecovery)
            {
                await CheckRoomHold(host, client);
                using var firstCaller=new OrbitSession(Application.Current,preview:false,networkPreview:true);
                using var secondCaller=new OrbitSession(Application.Current,preview:false,networkPreview:true);
                host.PresentLocal(firstCaller.CenterChat(left,host,right.Id),false);
                client.PresentLocal(secondCaller.CenterChat(right,client,left.Id),false);
                await Until(()=>Task.FromResult(left.HasOrbitRoute(right.Id) && right.HasOrbitRoute(left.Id)));
                left.Enable(false);
                right.Enable(false);
                firstCaller.BindCallFixture(host,left);
                secondCaller.BindCallFixture(client,right);
                try
                {
                    await CheckCallPathChange(firstCaller,secondCaller,left,right);
                    Verify(!host.network.SampleVpnOn && !client.network.SampleVpnOn);
                }
                finally { firstCaller.EndCallFixture(); secondCaller.EndCallFixture(); }
                return;
            }
            host.CaptureCenter("network-permissions");
            Step("Owner-only membership, personal VPN consent and separate member reconnection");
            await host.network.CheckMembership(true);
            await client.network.CheckMembership(false);
            foreach (var panel in new[]{host.network,client.network})
            {
                bool owner = panel == host.network;
                bool Has(string name) => FindCenter<Button>(panel,b=>AutomationProperties.GetName(b)==name) is {IsVisible:true};
                Verify(Has("Добавить участника")==owner && Has("Код для участника")!=owner);
                Verify(Has("Разрешить VPN"));
                var more=FindCenter<Button>(panel,b=>b.ContextMenu?.Items.OfType<MenuItem>().Any(i=>i.Header as string=="Забыть на этом ПК…")==true);
                Verify(more!=null && more.ContextMenu.Items.OfType<MenuItem>().Any(i=>i.Header as string=="Исключить из сети…")==owner);
            }
            host.CaptureCenter("network-admin");
            client.CaptureCenter("network-member");
            Step("MCP: bidirectional program and native messages on the same pair with VPN off, separate history and revocation");
            await host.network.CheckMcpPair(client.network);
            await CheckCoordination(host.network,client.network);
            Step("Network members in Chats: open the shared channel, exchange text, retain a draft and keep VPN off");
            using var primary=new OrbitSession(Application.Current,preview:false,networkPreview:true);
            using var secondary=new OrbitSession(Application.Current,preview:false,networkPreview:true);
            var first=primary.CenterChat(left,host,right.Id);
            var other=secondary.CenterChat(right,client,left.Id);
            host.PresentLocal(first,false);
            client.PresentLocal(other,false);
            var leftMember=host.network.RemoteMembers.Single(m=>m.Linked);
            var rightMember=client.network.RemoteMembers.Single(m=>m.Linked);
            Verify(leftMember.MediaReady && rightMember.MediaReady);
            var leftKey=host.network.ThreadKey(leftMember.ID);
            var rightKey=client.network.ThreadKey(rightMember.ID);
            host.UpdateLayout();
            client.UpdateLayout();
            if (TransportChecks.PhoneRoom)
            {
                Step("One conversation across LAN and a signed mobile OG3 peer without a Windows chat pipe");
                await Until(()=>Task.FromResult(host.network.ActiveRoomContact(leftMember.ID)==right.Id &&
                    client.network.ActiveRoomContact(rightMember.ID)==left.Id));
                var live=host.network.RemoteMembers.Single(m=>m.ID==leftMember.ID);
                var room=host.network.RoomId;
                var self=rightMember.ID;
                Verify(live.ChatBinding.Length==64 && live.ChatProof.Length>0);
                Verify(left.CheckRoomProof(live.ChatProof,live.ChatBinding,room,self,live.ID)?.Contact==right.Id);
                Verify(left.CheckRoomProof(live.ChatProof,new string('0',64),room,self,live.ID)==null);
                Verify(left.CheckRoomProof(live.ChatProof,live.ChatBinding,room,live.ID,self)==null);
                Verify(left.CheckRoomProof(live.ChatProof,live.ChatBinding,new string('0',24),self,live.ID)==null);
                Verify(left.CheckRoomProof(live.ChatProof.Replace("android","windows"),live.ChatBinding,room,self,live.ID)==null);
                Verify(!left.HasOrbitRoute(right.Id) && !right.HasOrbitRoute(left.Id));
                Verify(left.SavedOrbitContact(host.network.RoomId,leftMember.ID)==right.Id);
                Verify(host.network.RoomThreads().Single().LocalContact==right.Id);
                host.SelectThread(leftKey);
                Verify(host.SelectedThread==null && host.localVisible);
                await Until(()=>Task.FromResult(FindCenter<Button>(host,b=>b.Tag as string==right.Id)!=null &&
                    FindCenter<Button>(host,b=>b.Tag as string==leftKey)==null));
                var before=left.QueueMessage(right.Id,"Привет! Ты ещё дома?");
                await Until(()=>Task.FromResult(left.Profile.Messages.Any(m=>m.Id==before.Id && m.Delivered)));
                Verify(left.ChatRouteKind(right.Id)==LocalMessenger.PathKind.Lan);
                left.Enable(false);
                right.Enable(false);
                Verify(!left.LanListening && !right.LanListening && !host.network.SampleVpnOn && !client.network.SampleVpnOn);
                Verify(left.ChatRouteKind(right.Id)==LocalMessenger.PathKind.Network && left.UseRoomMedia(right.Id));
                var reply=right.QueueMessage(left.Id,"Уже в пути. Пишу через Orbit ✨");
                await Until(()=>Task.FromResult(right.Profile.Messages.Any(m=>m.Id==reply.Id && m.Delivered) &&
                    left.Profile.Messages.Any(m=>m.Id==reply.Id && !m.Outgoing)));
                var after=left.QueueMessage(right.Id,"Вижу оба сообщения в одном чате.");
                await Until(()=>Task.FromResult(left.Profile.Messages.Any(m=>m.Id==after.Id && m.Delivered) &&
                    right.Profile.Messages.Any(m=>m.Id==after.Id && !m.Outgoing)));
                await Until(()=>Task.FromResult(FindCenter<Border>(host,b=>b.Name=="ChatOrbitNetwork" && b.IsVisible)!=null &&
                    FindCenter<Border>(host,b=>b.Tag is ValueTuple<bool,Guid> mark && mark.Item2==reply.Id)!=null));
                Verify(left.Profile.Messages.Count(m=>m.Peer==right.Id)==3 && right.Profile.Messages.Count(m=>m.Peer==left.Id)==3);
                host.CaptureCenter("mobile-unified");
                Step("Switch back to LAN without duplicating mobile OG3 history");
                left.Enable(true);
                right.Enable(true);
                left.AddContact(right.ContactCode());
                right.AddContact(left.ContactCode());
                Verify(await left.Ping(right.Id,CancellationToken.None));
                var restored=right.QueueMessage(left.Id,"Я снова в Wi-Fi.");
                await Until(()=>Task.FromResult(right.Profile.Messages.Any(m=>m.Id==restored.Id && m.Delivered) &&
                    left.Profile.Messages.Any(m=>m.Id==restored.Id && !m.Outgoing)));
                Verify(left.ChatRouteKind(right.Id)==LocalMessenger.PathKind.Lan && left.Profile.Messages.Count(m=>m.Peer==right.Id)==4);
                host.CaptureCenter("mobile-back-on-lan");
                return;
            }
            Step("One permanent contact after Orbit authentication, shared transcript and calls with both adapters off");
            await Until(()=>Task.FromResult(left.HasOrbitRoute(right.Id) && right.HasOrbitRoute(left.Id)));
            Verify(host.NativePeer(leftKey)==right.Id && client.NativePeer(rightKey)==left.Id);
            Verify(left.Profile.Contacts.Length==1 && right.Profile.Contacts.Length==1);
            await Until(()=>Task.FromResult(FindCenter<Button>(host,b=>b.Tag as string==right.Id)!=null &&
                FindCenter<Button>(host,b=>b.Tag as string==leftKey)==null));
            host.SelectThread(leftKey);
            Verify(host.SelectedThread==null && host.localVisible);
            var lanText = left.QueueMessage(right.Id,"Собираемся сегодня?\nВ 20:00 · 👋");
            await Until(()=>Task.FromResult(left.Profile.Messages.Any(m=>m.Id==lanText.Id && m.Delivered)));
            left.Enable(false);
            right.Enable(false);
            Verify(!left.LanListening && !right.LanListening && !host.network.SampleVpnOn && !client.network.SampleVpnOn);
            var orbitText = right.QueueMessage(left.Id,"Да, буду в восемь.");
            await Until(()=>Task.FromResult(right.Profile.Messages.Any(m=>m.Id==orbitText.Id && m.Delivered)));
            Verify(left.Profile.Messages.Count(m=>m.Peer==right.Id)==2 && right.Profile.Messages.Count(m=>m.Peer==left.Id)==2);
            Verify(left.ChatRouteKind(right.Id)==LocalMessenger.PathKind.Network);
            await Until(()=>Task.FromResult(FindCenter<Border>(host,b=>b.Name=="ChatOrbitNetwork" && b.IsVisible)!=null));
            Step("Copy incoming, outgoing and group message text without timestamps or sender");
            foreach (var line in left.Profile.Messages.Where(m=>m.Peer==right.Id))
            {
                Border? Bubble() => FindCenter<Border>(host,b=>b.Tag is ValueTuple<bool,Guid> tag &&
                    !tag.Item1 && tag.Item2==line.Id && b.ContextMenu!=null);
                await Until(()=>Task.FromResult(Bubble()!=null));
                var menu=Bubble()!.ContextMenu!;
                var copy=menu.Items.OfType<MenuItem>().Single(i=>i.Header as string=="Копировать текст");
                Verify(menu.Items.OfType<MenuItem>().Count()>=2);
                Copied=null;
                copy.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Verify(Copied==line.Text);
            }
            var sample=new Border {ContextMenu=LocalChatAppearance.MessageMenu(lanText.Text,_=>Verify(false))};
            var groupRow=LocalChatAppearance.WithSender(sample,"Group sender");
            ((MenuItem)groupRow.ContextMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Verify(Copied==lanText.Text);
            Step("Real native voice signaling and private media routes, no VPN or LAN");
            var call = Guid.NewGuid();
            var invitation=new TaskCompletionSource<ChatCallSignal>();
            right.CallSignalReceived+=signal=>invitation.TrySetResult(signal);
            using var timeout=new CancellationTokenSource(10000);
            Verify(await left.SendCall(right.Id,call,ChatCallAction.Invite,null,timeout.Token));
            Verify((await invitation.Task.WaitAsync(timeout.Token)).Session==call);
            var local=await left.OrbitIce(right.Id,timeout.Token);
            var remote=await right.OrbitIce(left.Id,timeout.Token,true);
            Verify(local!=null && remote!=null && local.LocalIP==remote.PeerIP && local.PeerIP==remote.LocalIP);
            await Task.Delay(350);
            host.CaptureCenter("one-person");
            host.SelectPage(true);
            host.ReturnToChats();
            host.SelectThread(leftKey);
            Verify(host.SelectedThread==null && host.localVisible);
            host.Width=410;
            await Task.Delay(300);
            host.CaptureCenter("one-person-compact");
            host.Width=1140;
            primary.BindCallFixture(host,left);
            secondary.BindCallFixture(client,right);
            try
            {
                Step("Orbit only: leave a personal call ringing across two timer ticks, answer and verify voice");
                await CheckDelayedAnswer(primary,secondary,right.Id);
                Step("Orbit only: leave group invitation ringing, answer, verify voice with third member offline");
                using var absent=NetworkSignalChecks.Client("Absent");
                left.AddContact(absent.ContactCode());
                right.AddContact(absent.ContactCode());
                absent.Enable(false);
                var room=left.CreateGroup("Вечерний чат",[right.Id,absent.Id]);
                using var inviteTime=new CancellationTokenSource(10000);
                Verify(await left.InviteGroup(room.Id,inviteTime.Token)==1);
                right.DecideGroup(room.Id,true);
                await CheckDelayedAnswer(primary,secondary,room.Conversation);
                await CheckLateGroupJoin(primary,secondary,left,right,room);
                Verify(!left.LanListening && !right.LanListening && !host.network.SampleVpnOn && !client.network.SampleVpnOn);
            }
            finally { primary.EndCallFixture(); secondary.EndCallFixture(); }
            Step("Read archived history after changing networks");
            Verify(left.SavedOrbitContact(host.network.RoomId,leftMember.ID)==right.Id);
            host.SelectPage(true);
            client.SelectPage(true);
            Verify(!host.network.SampleVpnOn && !client.network.SampleVpnOn);
            Step("Switch profiles and return with the same address and chat-only permission");
            var original=host.network.SlotIdentity;
            host.SwitchNetwork(Guid.NewGuid());
            await Until(()=>Task.FromResult(host.network!.HasProfile));
            Verify(host.network!.FreshSlot);
            await host.CheckSavedNetwork(original);
            await host.network.CreateSample("Другой клуб");
            Verify(host.network.SlotIdentity!=original && host.NetworkPreferences.Networks.Count==2);
            host.SwitchNetwork(Guid.Empty);
            await Until(()=>Task.FromResult(host.network!.HasProfile));
            Verify(host.network!.SlotIdentity==original && host.network.StoredRestriction);
            Step("Restore a previous room over authenticated LAN contacts without entering another code");
            client.network.Close();
            Guest=true;
            try {client.SelectPage(true);}
            finally {Guest=false;}
            await Until(()=>Task.FromResult(client.network!.HasProfile));
            Verify(client.network!.RoomId==host.network.RoomId && client.network.StoredRestriction);
            // Fixture ports are ephemeral, so emulate address discovery on the test LAN.
            left.Enable(true);
            right.Enable(true);
            left.AddContact(right.ContactCode());
            right.AddContact(left.ContactCode());
            Verify(await left.Ping(right.Id,CancellationToken.None));
            await Until(()=>Task.FromResult(host.network.LinkedSample && client.network.LinkedSample));
            Verify(host.network.ChatOnlySample && client.network.ChatOnlySample);
            Step("Recover an active pair in the same room and preserve the original chat-only access");
            var clientSlot=client.network.SlotIdentity;
            var oldTicket=host.network.RecoveryTicket;
            await host.network.SampleRecover();
            await Until(()=>Task.FromResult(host.network.RecoveryCode("offer")!=null));
            await client.network.SampleRecover(host.network.RecoveryCode("offer")!);
            await Until(()=>Task.FromResult(client.network.RecoveryCode("answer")!=null));
            Verify(host.network.RecoveryTicket==oldTicket);
            await host.network.SampleFinish(client.network.RecoveryCode("answer")!);
            await Until(()=>Task.FromResult(host.network.CheckWord!=null && client.network.CheckWord!=null));
            Verify(host.network.CheckWord==client.network.CheckWord && host.network.RecoveryTicket==oldTicket);
            await host.network.SampleAction("confirm");
            await client.network.SampleAction("confirm");
            await Until(()=>Task.FromResult(host.network.CanAllow && client.network.CanAllow));
            await host.network.SampleAction("allow");
            await client.network.SampleAction("allow");
            await Until(()=>Task.FromResult(host.network.LinkedSample && client.network.LinkedSample));
            Verify(host.network.RecoveryTicket!=oldTicket && host.network.SlotIdentity==original &&
                client.network.SlotIdentity==clientSlot && host.network.ChatOnlySample && client.network.ChatOnlySample);
        }
        finally { host.Close();client.Close(); }
    }

    // Both pages and the OG3 edge are real. Reproduce the two snapshots the
    // desktop sees on a pause without touching any physical network adapter.
    static async Task CheckRoomHold(TransportWindow host, TransportWindow guest)
    {
        Step("Room media: connect two hidden WebView2 pages with synthetic audio on the approved OG3 edge");
        static async Task<RoomPage> Open(TransportWindow window)
        {
            var group = window.network!;
            await Until(() => Task.FromResult(group.RemoteMembers.Single().MediaReady));
            var page = window.GetRoomPage(group, group.RemoteMembers.Single())!;
            await Until(() => Task.FromResult(page is { Ready:true, Status.Verified:true }));
            var browser = page.Page!.CoreWebView2;
            browser.IsMuted = true;
            Verify(await browser.ExecuteScriptAsync("""
                (() => {
                    window.captures = window.polls = 0;
                    const bridge=window.orbitBridge;
                    window.orbitBridge=(v,x)=>{
                        window.polls++;
                        bridge(window.testPause ? {...v,Paused:true} : v,x);
                    };
                    const Peer=window.RTCPeerConnection;
                    window.RTCPeerConnection=class extends Peer {
                        constructor(options) { super({...options, iceServers:[]}); }
                    };
                    navigator.mediaDevices.getDisplayMedia=async()=>{throw Error('No capture in tests')};
                    navigator.mediaDevices.getUserMedia=async({audio,video})=>{
                        if (!audio || video) throw Error('Synthetic audio only');
                        window.captures++;
                        const ctx=window.testAudio=new AudioContext(), out=ctx.createMediaStreamDestination();
                        const osc=ctx.createOscillator();
                        osc.connect(out);osc.start();
                        window.testTrack=out.stream.getAudioTracks()[0];
                        return out.stream;
                    };
                    return true;
                })()
                """) == "true");
            return page;
        }
        var caller = await Open(host);
        var receiver = await Open(guest);
        var a = caller.Page!.CoreWebView2;
        var b = receiver.Page!.CoreWebView2;
        await a.ExecuteScriptAsync("document.getElementById('callAudio').onclick()");
        await Until(() => Task.FromResult(receiver.Status.Ringing));
        Verify(!receiver.CanHold);
        await b.ExecuteScriptAsync("document.getElementById('callAccept').onclick()");
        await Until(() => Task.FromResult(caller.Status.Phase == "connected" && receiver.Status.Phase == "connected"));
        string key = caller.Status.Key;
        int pair = caller.Pair, call = caller.Call;
        Verify(caller.CanHold && receiver.CanHold && host.TryControl(key, "mute"));
        await Until(() => Task.FromResult(caller.Status.Muted));
        Step("Room media: preserve call, mute and state polls during an explicit 7 s pause, deny commands and new captures");
        await a.ExecuteScriptAsync("window.testPause=true;window.polls=0");
        await Until(() => Task.FromResult(caller.Status.Paused));
        await host.network!.WithRoomPause(async recovering =>
        {
            Verify(host.HoldingRoom(caller) && !host.CurrentRoom(caller) && !host.RoomAvailable(caller));
            Verify(!caller.Page.IsEnabled && !caller.Send("show") && !host.TryControl(key,"unmute"));
            Verify(host.GetRoomPage(host.network,recovering)==null);
            foreach (var path in new[] {"bulk","extensions","command","network","state","exchange"})
            {
                Verify(!host.RoomPoll(caller,"POST",caller.Address.Root+path));
                Verify(host.RoomPoll(caller,"GET",caller.Address.Root+path) == (path is "state" or "exchange"));
            }
            await Task.Delay(7000);
            Verify(await a.ExecuteScriptAsync("window.polls >= 4 && window.captures===1 && !window.testTrack.enabled") == "true");
            Verify(host.HoldingRoom(caller) && host.DisplayState.Paused && host.DisplayState.Key == key);
        });
        await a.ExecuteScriptAsync("window.testPause=false");
        await Until(() => Task.FromResult(caller.Status.Phase == "connected" && !caller.Status.Paused));
        Verify(host.CurrentRoom(caller) && host.RoomAvailable(caller) && caller.Page.IsEnabled &&
            caller.Pair == pair && caller.Call == call && caller.Status.Key == key && caller.Status.Muted);
        Verify(await a.ExecuteScriptAsync("window.captures===1 && !window.testTrack.enabled") == "true");
        Step("Room media: local hang-up during a second pause, no new invitation or device request");
        await host.network.WithRoomPause(_ =>
        {
            Verify(host.HoldingRoom(caller) && host.TryControl(key,"end") && !host.roomPages.ContainsKey(caller.Key));
            return Task.CompletedTask;
        });
        guest.ReleaseRoom(receiver);
    }

    static async Task CheckCallPathChange(OrbitSession sender,OrbitSession recipient,
        LocalMessenger left,LocalMessenger right)
    {
        int invites=0;
        right.CallSignalReceived+=signal=> { if (signal.Action==ChatCallAction.Invite) Interlocked.Increment(ref invites); };
        Step("Call recovery: establish a synthetic WebView2 call over a verified Orbit edge");
        await sender.DialFixture(right.Id);
        var outgoing=sender.TrackedFixture!;
        await Until(()=>Task.FromResult(recipient.TrackedFixture is { Ringing:true }));
        var incoming=recipient.TrackedFixture!;
        var session=outgoing.SessionId;
        Verify(incoming.SessionId==session && outgoing.InCenter);
        await incoming.Answer();
        Verify(!incoming.Ringing && incoming.InCenter);
        async Task AssertAudio(CallMediaPath path,int revision)
        {
            int tick=0;
            await Until(async()=>{
                if (++tick%14==0)
                    Step("ICE status: "+await outgoing.RouteStatusFixture()+" / "+await incoming.RouteStatusFixture());
                var ready=await Task.WhenAll(outgoing.SelectedPathFixture(path,revision),
                    incoming.SelectedPathFixture(path,revision));
                return ready.All(value=>value);
            });
            if (revision!=0)
            {
                await outgoing.VerifyCaptureFixture(true);
                await incoming.VerifyCaptureFixture(false);
            }
            int beforeLeft=await outgoing.AudioPacketsFixture(), beforeRight=await incoming.AudioPacketsFixture();
            await Task.Delay(1100);
            Verify(await outgoing.AudioPacketsFixture()>beforeLeft && await incoming.AudioPacketsFixture()>beforeRight);
            Verify(invites==1 && sender.TrackedFixture==outgoing && recipient.TrackedFixture==incoming &&
                incoming.SessionId==session && outgoing.SessionId==session);
            Step($"Both synthetic streams advancing, revision {revision}, selected {path}");
        }
        await AssertAudio(CallMediaPath.Orbit,0);
        await outgoing.RememberCaptureFixture();
        await incoming.RememberCaptureFixture();
        left.Enable(true);
        right.Enable(true);
        left.AddContact(right.ContactCode());
        right.AddContact(left.ContactCode());
        Verify(await left.VerifyCallLan(right.Id,CancellationToken.None) &&
            await right.VerifyCallLan(left.Id,CancellationToken.None));
        Step("Call recovery: simulate Orbit media loss, require a host candidate and audio on both ends");
        await outgoing.MuteFixture();
        outgoing.InterruptFixture();
        incoming.InterruptFixture();
        await AssertAudio(CallMediaPath.Local,1);
        Step("Call recovery: simulate LAN media loss with healthy chat, require Orbit and two-way audio");
        await outgoing.MuteFixture();
        outgoing.InterruptFixture();
        incoming.InterruptFixture();
        await AssertAudio(CallMediaPath.Orbit,2);
        Step("Call recovery: same-path restart with a legacy peer");
        left.Enable(false);
        right.Enable(false);
        await outgoing.MuteFixture();
        outgoing.InterruptFixture(legacy:true);
        incoming.InterruptFixture(legacy:true);
        await AssertAudio(CallMediaPath.Orbit,3);
        Step("Call recovery: one invitation and one session across three repairs, mute and capture preserved");
    }

    static async Task CheckDelayedAnswer(OrbitSession sender,OrbitSession recipient,string conversation)
    {
        await sender.DialFixture(conversation);
        var outgoing=sender.TrackedFixture;
        Verify(outgoing is { InCenter:true });
        await Until(()=>Task.FromResult(recipient.TrackedFixture is { Ringing:true }));
        var incoming=recipient.TrackedFixture!;
        Verify(incoming.SessionId==outgoing!.SessionId && outgoing.Conversation==conversation);
        // A signaling ACK alone passed on 3.0.6. Let both real DispatcherTimers
        // fire before touching the answer control to catch its one-second reset.
        await Task.Delay(2450);
        Verify(recipient.TrackedFixture==incoming && incoming.Ringing && sender.TrackedFixture==outgoing);
        await incoming.Answer();
        Verify(!incoming.Ringing && incoming.InCenter);
        await Until(async()=>await incoming.ReceivingFixture() && await outgoing.ReceivingFixture());
        await Until(() => Task.FromResult(incoming.OverlayVisible && outgoing.OverlayVisible));
        LocalCallBrowser.ToggleOverlay();
        Verify(!incoming.OverlayVisible && !outgoing.OverlayVisible);
        int before = await incoming.AudioPacketsFixture();
        await Task.Delay(1250);
        Verify(!incoming.OverlayVisible && !outgoing.OverlayVisible && await incoming.AudioPacketsFixture() > before);
        LocalCallBrowser.ToggleOverlay();
        await Until(() => Task.FromResult(incoming.OverlayVisible && outgoing.OverlayVisible));
        Verify(sender.TrackedFixture==outgoing && recipient.TrackedFixture==incoming &&
            await incoming.ReceivingFixture() && await outgoing.ReceivingFixture());
        outgoing.Shutdown();
        incoming.Shutdown();
        Verify(sender.TrackedFixture==null && recipient.TrackedFixture==null);
    }

    static async Task CheckLateGroupJoin(OrbitSession host, OrbitSession guest, LocalMessenger left,
        LocalMessenger right, ChatGroup room)
    {
        Step("Orbit only: decline a group invite, then enter the existing session from its live roster");
        Verify(!left.LanListening && !right.LanListening && left.HasOrbitRoute(right.Id) && right.HasOrbitRoute(left.Id));
        await host.DialFixture(room.Conversation);
        var caller=host.TrackedFixture!;
        Verify(caller is { InCenter:true });
        var session=caller.SessionId;
        await Until(()=>Task.FromResult(guest.TrackedFixture is { Ringing:true }));
        var declined=guest.TrackedFixture!;
        Verify(declined.SessionId==session);
        var ended=new TaskCompletionSource<ChatCallSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined=new TaskCompletionSource<ChatCallSignal>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(ChatCallSignal signal)
        {
            if (signal.Group!=room.Id || signal.Session!=session || signal.Peer!=right.Id) return;
            if (signal.Action==ChatCallAction.End) ended.TrySetResult(signal);
            if (signal.Action==ChatCallAction.Join) joined.TrySetResult(signal);
        }
        left.CallSignalReceived+=Observe;
        try
        {
            declined.Shutdown();
            var old=await ended.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await Task.Delay(1200);
            Verify(old.Member!=null && guest.TrackedFixture==null && host.TrackedFixture==caller);
            using var timeout=new CancellationTokenSource(30000);
            var roster=await right.GroupCallMembers(room.Id,timeout.Token);
            Verify(roster?.Session==session && roster.Members.SequenceEqual(new[]{left.Id}));
            string? error=null;
            await guest.JoinFixture(room.Conversation,roster!.Session,text=>error=text);
            var active=guest.TrackedFixture!;
            Verify(error==null && active is { InCenter:true, Ringing:false } && active.SessionId==session && active!=declined);
            var fresh=await joined.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Verify(fresh.Member!=null && fresh.Member!=old.Member);
            await Until(async()=>await active.ReceivingFixture() && await caller.ReceivingFixture());
            Step("Orbit only: a delayed End from the declined invitation does not interrupt fresh RTP on either side");
            int beforeHost=await caller.AudioPacketsFixture(), beforeGuest=await active.AudioPacketsFixture();
            Verify(beforeHost>2 && beforeGuest>2);
            Verify(await right.SendCall(left.Id,session,ChatCallAction.End,null,timeout.Token,room.Id,
                member:old.Member,target:old.Target));
            await Task.Delay(1250);
            Verify(host.TrackedFixture==caller && guest.TrackedFixture==active);
            Verify(await caller.AudioPacketsFixture()>beforeHost && await active.AudioPacketsFixture()>beforeGuest);
            caller.Shutdown();
            active.Shutdown();
            Step("Orbit only: stale Join reports an error and does not place another call");
            await guest.JoinFixture(room.Conversation,session,text=>error=text);
            Verify(!string.IsNullOrWhiteSpace(error) && guest.TrackedFixture==null && host.TrackedFixture==null);
            Verify(await right.GroupCallMembers(room.Id,timeout.Token)==null);
        }
        finally { left.CallSignalReceived-=Observe; }
    }

    internal static T? FindCenter<T>(DependencyObject root, Func<T,bool> match) where T:FrameworkElement
    {
        if (root is T part && match(part)) return part;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
            if (FindCenter(VisualTreeHelper.GetChild(root,i),match) is { } found) return found;
        return null;
    }

    void CaptureCenter(string file) => CaptureWindow(this,file);

    internal static bool PreviewCoordination(Window dialog, CheckBox server, CheckBox networks, CheckBox bot, TextBlock mode)
    {
        dialog.ShowActivated=dialog.ShowInTaskbar=dialog.IsHitTestVisible=false;
        dialog.WindowStyle=WindowStyle.None;
        dialog.Opacity=0;
        Native.MakeOverlayClickThrough(new WindowInteropHelper(dialog).EnsureHandle());
        dialog.Show();
        try
        {
            Verify(server.IsChecked==true && networks.IsChecked==false && bot.IsChecked==false);
            networks.IsChecked=true;
            networks.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Verify(mode.Text.Contains("Сети · Сервер"));
            CaptureWindow(dialog,"coordination-unified");
            server.IsChecked=false;
            server.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Verify(networks.IsEnabled==false && bot.IsEnabled && mode.Text.Contains("Без координации"));
            return false;
        }
        finally {dialog.Close();}
    }

    internal static void CaptureWindow(Window window,string file)
    {
        window.UpdateLayout();
        Verify(!window.IsActive && !window.ShowActivated && window.Opacity==0);
        var root=(FrameworkElement)window.Content;
        var margin = root.Margin;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth + margin.Left + margin.Right),
            (int)Math.Ceiling(root.ActualHeight + margin.Top + margin.Bottom),96,96,PixelFormats.Pbgra32);
        var fill = new DrawingVisual();
        using (var context = fill.RenderOpen()) context.DrawRectangle(window.Background,null,new Rect(0,0,bitmap.PixelWidth,bitmap.PixelHeight));
        bitmap.Render(fill);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output=File.Create(file+".png");
        encoder.Save(output);
    }

    // No HTTP transport: the only messages needed for a binding go over the
    // local authenticated edge. The fake bots can verify and idle, never send.
    sealed class SetupBot(long id,string alias,string? failAt=null,bool pauseGetMe=false) : HttpMessageHandler
    {
        internal string Token => id+":"+new string('_',36);
        internal bool Unexpected;
        internal readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            object result;
            string method=request.RequestUri!.Segments[^1];
            if (method==failAt || (pauseGetMe && method=="getMe"))
            {
                Paused.TrySetResult();
                await Release.Task.WaitAsync(cancel);
                if (method==failAt && method=="getMe") return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                {
                    Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
                        new {ok=false,error_code=401,description="fixture-only-"+Token}))
                };
            }
            switch(method)
            {
                case "getMe": result=new {id,is_bot=true,username=alias};break;
                case "getWebhookInfo": result=new {url=failAt==method ? "https://fixture-only.invalid/"+Token : ""};break;
                case "getUpdates": result=Array.Empty<object>();break;
                default: Unexpected=true;throw new InvalidOperationException();
            }
            return new HttpResponseMessage {
                Content=new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new {ok=true,result})) };
        }
    }

    static async Task CheckCoordination(GroupNetworkWindow host,GroupNetworkWindow guest)
    {
        Step("Coordination setup: visible BotFather instructions, protected token field and two isolated fake bots");
        static Button? Action(Window w,string text) => FindCenter<Button>(w,b=>b.IsVisible && AutomationProperties.GetName(b)==text);
        static bool Shows(Window w,string text) => FindCenter<TextBlock>(w,t=>t.IsVisible && t.Text.Contains(text))!=null;
        static void Press(Window w,string text)
        {
            var button=Action(w,text);
            Verify(button is {IsEnabled:true});
            button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        static Window ShowFixture(Window dialog)
        {
            dialog.ShowInTaskbar=dialog.ShowActivated=dialog.IsHitTestVisible=false;
            dialog.WindowStyle=WindowStyle.None;
            dialog.Opacity=0;
            Native.MakeOverlayClickThrough(new WindowInteropHelper(dialog).EnsureHandle());
            dialog.Show();
            dialog.UpdateLayout();
            Verify(!dialog.IsActive);
            return dialog;
        }
        static T Field<T>(Window w,string name) where T:FrameworkElement
        {
            w.UpdateLayout();
            var input=FindCenter<T>(w,b=>b.IsVisible && b.IsEnabled && AutomationProperties.GetName(b)==name);
            Verify(input!=null);
            return input!;
        }
        static async Task Finish(Window w,string text)
        {
            w.UpdateLayout();
            Press(w,text);
            await Until(()=>Task.FromResult(!w.IsVisible));
        }
        static async Task ProxyFixture(GroupNetworkWindow panel,NetworkCoordination control,bool socks)
        {
            // Only exercise the offline editor. Never press the connection test
            // or enable a bot before resetting its proxy to the default mode.
            Verify(!control.Connected && !control.Enabled && control.Proxy.Mode=="system");
            const string kind="socks5", label="Адрес SOCKS5", address="127.0.0.1:1080";
            string canonical="socks5://"+address;
            var proxy=ShowFixture(panel.MakeBotProxyDialog());
            Press(proxy,"SOCKS5");
            Field<TextBox>(proxy,label).Text=address;
            const string password="fixture-only-password";
            if (socks)
            {
                Press(proxy,"Cloudflare One Client");
                Verify(Field<TextBox>(proxy,label).Text=="127.0.0.1:40000" &&
                    Field<PasswordBox>(proxy,"Пароль SOCKS5").Password=="");
                CaptureWindow(proxy,"coordination-cloudflare");
                Field<TextBox>(proxy,label).Text=address;
                Field<TextBox>(proxy,"Логин SOCKS5").Text="demo";
                Field<PasswordBox>(proxy,"Пароль SOCKS5").Password=password;
                Verify(!Shows(proxy,password));
            }
            Verify(Action(proxy,"Проверить")!=null);
            if (socks) CaptureWindow(proxy,"coordination-socks5");
            await Finish(proxy,"Сохранить");
            var stored=control.Proxy;
            Verify(!control.Connected && !control.Enabled && stored.Mode==kind && stored.Address==canonical);
            Verify(socks ? stored.User=="demo" && stored.Password==password : stored.User=="" && stored.Password=="");
            Verify(!stored.ToString().Contains(password));
            string folder=Path.Combine(Catalog.Data,socks ? "dialog-host" : "dialog-guest");
            Verify(CoordinationProfile.Read(folder).Proxy==stored);
            var reopened=ShowFixture(panel.MakeBotProxyDialog());
            Verify(Field<TextBox>(reopened,label).Text==address);
            Press(reopened,"Напрямую");
            await Finish(reopened,"Отмена");
            Verify(control.Proxy==stored);
            var reset=ShowFixture(panel.MakeBotProxyDialog());
            Press(reset,"Система");
            await Finish(reset,"Сохранить");
            Verify(!control.Connected && control.Proxy is { Mode:"system",Address:"",User:"",Password:"" });
            Verify(CoordinationProfile.Read(folder).Proxy==control.Proxy);
        }
        static async Task<Window> Setup(GroupNetworkWindow panel,NetworkCoordination control,SetupBot bot,bool capture)
        {
            var dialog=ShowFixture(panel.MakeCoordinationDialog());
            var field=FindCenter<PasswordBox>(dialog,p=>p.IsVisible && p.IsEnabled);
            Verify(!dialog.IsActive && field!=null && field.Password.Length==0);
            Verify(Action(dialog,"Открыть BotFather") is {IsEnabled:true} && Action(dialog,"Подключить") is {IsEnabled:false});
            Verify(Shows(dialog,"/newbot") && Shows(dialog,"Bot-to-Bot Communication Mode"));
            if (capture) CaptureWindow(dialog,"coordination-setup");
            Verify(Action(dialog,"Прокси Telegram") is {IsEnabled:true});
            await ProxyFixture(panel,control,capture);
            field!.Password=bot.Token;
            Press(dialog,"Подключить");
            await Until(()=>Task.FromResult(control.Connected));
            Verify(field.Password.Length==0 && !dialog.IsActive);
            return dialog;
        }
        static async Task RejectedSetup(GroupNetworkWindow panel,string method,string reason)
        {
            Step("Bot setup failure at "+method+" is visible without exposing response data");
            using var bot=new SetupBot(9100000013,"DemoOrbitBot",method);
            bool socks=method=="getMe";
            using var retry=new SetupBot(9100000013,"DemoOrbitBot",pauseGetMe:socks);
            int attempt=0;
            var (control,restore)=panel.InstallBotFixture("failure-"+method,token=>new NetworkBotClient(token,++attempt==1?bot:retry));
            try
            {
                Verify(panel.ChatOnlySample && !control.Enabled && !control.Connected && control.Own==null);
                // Only the route label and saved settings are real. Both requests
                // always terminate in SetupBot, never at the proxy or Telegram.
                if (socks) Verify(control.SetProxy(new NetworkBotProxy {Mode="socks5",Address="127.0.0.1:1080"})=="");
                var dialog=ShowFixture(panel.MakeCoordinationDialog());
                var field=Field<PasswordBox>(dialog,"Токен бота из BotFather");
                field.Password=bot.Token;
                Press(dialog,"Подключить");
                await bot.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var pending=control.Check;
                var phase=method=="getMe" ? NetworkCoordination.CheckPhase.Telegram : NetworkCoordination.CheckPhase.Webhook;
                Verify(control.Busy && pending.Phase==phase && !pending.Failed);
                await panel.PollBotFixture();
                await panel.PollBotFixture();
                dialog.UpdateLayout();
                Verify(control.Busy && !control.Connected && control.Check==pending && attempt==1);
                Verify(dialog.IsVisible && field.IsVisible && field.Password==bot.Token);
                Verify(Shows(dialog,method) && Action(dialog,"Подключение…") is {IsEnabled:false});
                Verify(Action(dialog,"Отменить проверку") is {IsEnabled:true});
                if (socks)
                {
                    Verify(control.Check.Route=="SOCKS5" && Shows(dialog,"Маршрут · SOCKS5"));
                    CaptureWindow(dialog,"coordination-pending-socks5");
                }
                bot.Release.TrySetResult();
                await Until(()=>Task.FromResult(!control.Busy));
                var failure=control.Check;
                await panel.PollBotFixture();
                dialog.UpdateLayout();
                Verify(dialog.IsVisible && field.IsVisible && control.Check==failure);
                Verify(!control.Connected && !control.Enabled && !bot.Unexpected);
                Verify(control.Check.Phase==phase && control.Check.Failed && control.Check.Detail.Contains(reason));
                bool Sensitive(string text)=>text.Contains(bot.Token) || text.Contains("fixture-only");
                Verify(field.Password==bot.Token && field.PasswordChar=='●' && !Sensitive(control.Status) && !Sensitive(control.BotHealth) &&
                    FindCenter<TextBlock>(dialog,t=>Sensitive(t.Text))==null);
                Verify(Action(dialog,"Повторить") is {IsEnabled:true});
                foreach(string part in new[]{method,reason})
                {
                    var message=FindCenter<TextBlock>(dialog,t=>t.IsVisible && t.Text.Contains(part));
                    Verify(message!=null && message.ActualHeight>0);
                    var root=(FrameworkElement)dialog.Content;
                    double y=message!.TranslatePoint(new Point(),root).Y;
                    Verify(y>=0 && y+message.ActualHeight<=root.ActualHeight);
                }
                CaptureWindow(dialog,"coordination-error-"+method);
                Press(dialog,"Повторить");
                if (socks)
                {
                    await retry.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await panel.PollBotFixture();
                    Verify(control.Busy && !control.Check.Failed && control.Check.Route=="SOCKS5" && Shows(dialog,"getMe"));
                    retry.Release.TrySetResult();
                }
                await Until(()=>Task.FromResult(control.Connected && !control.Busy));
                await panel.PollBotFixture();
                Verify(control.Connected && control.Enabled && dialog.IsVisible);
                Verify(attempt==2 && !retry.Unexpected && !control.Check.Failed && field.Password.Length==0);
                Verify(!Shows(dialog,reason) && Action(dialog,"Повторить")==null);
            }
            finally { bot.Release.TrySetResult(); retry.Release.TrySetResult(); restore(); }
        }
        await RejectedSetup(host,"getMe","HTTP 401");
        await RejectedSetup(host,"getWebhookInfo","включён webhook");
        using var a=new SetupBot(9100000011,"MiraOrbitBot");
        using var b=new SetupBot(9100000012,"LevOrbitBot");
        var (left,restoreHost)=host.InstallBotFixture("host",token=>new NetworkBotClient(token,a));
        var (right,restoreGuest)=guest.InstallBotFixture("guest",token=>new NetworkBotClient(token,b));
        try
        {
            Step("Telegram proxy editor before connecting: SOCKS5, Cloudflare One Client, cancel and reset with no external requests");
            var sender=await Setup(host,left,a,true);
            var receiver=await Setup(guest,right,b,false);
            Step("Request and accept a binding through two real coordination dialogs, VPN stays off");
            var target=host.RemoteMembers.Single().ID;
            var source=guest.RemoteMembers.Single().ID;
            Press(sender,"Запросить привязку");
            await Until(()=>Task.FromResult(Action(receiver,"Принять привязку") is {IsEnabled:true}));
            Verify(left.Waiting(target) && left.Peer(target)==null && right.Peer(source)==null);
            Verify(Action(sender,"Запрос отправлен") is {IsEnabled:false});
            Verify(Shows(receiver,"Запрос на привязку") && Shows(receiver,"@MiraOrbitBot"));
            CaptureWindow(receiver,"coordination-request");
            Press(receiver,"Принять привязку");
            await Until(()=>Task.FromResult(left.Peer(target)!=null && right.Peer(source)!=null));
            Verify(left.Peer(target)!.Remote.Bot==right.Own!.Id && right.Peer(source)!.Remote.Bot==left.Own!.Id);
            Verify(!a.Unexpected && !b.Unexpected && host.ChatOnlySample && guest.ChatOnlySample);
            Verify(Action(receiver,"Принять привязку")==null && Action(receiver,"Пауза") is {IsEnabled:true} && !sender.IsActive);
            Verify(Shows(receiver,"Привязки сохранены") && Shows(receiver,"@MiraOrbitBot · автосвязь включена"));
            Verify(Shows(sender,"Привязки сохранены") && Shows(sender,"@LevOrbitBot · автосвязь включена"));
            CaptureWindow(receiver,"coordination-ready");
            Step("Pausing and resuming in coordination changes both LAN and bot recovery");
            Press(receiver,"Пауза");
            Verify(guest.Host.CurrentSlot!.Paused.Contains(source) && right.Peer(source)!.Paused);
            Press(receiver,"Возобновить");
            Verify(!guest.Host.CurrentSlot!.Paused.Contains(source) && !right.Peer(source)!.Paused);
            Verify(host.ChatOnlySample && guest.ChatOnlySample);
            var edit=ShowFixture(host.MakeBotProxyDialog());
            Press(edit,"Напрямую");
            Press(edit,"Отмена");
            await Until(()=>Task.FromResult(!edit.IsVisible));
            Verify(left.Proxy.Mode=="system" && left.Connected && left.Peer(target)!=null && right.Peer(source)!=null);
        }
        finally {restoreGuest();restoreHost();}
    }

    internal static async Task CheckCenter()
    {
        Step("One center, synthetic group, participant list, draft retention and cold code routing");
        Verify(OrbitJoinCode.Parse(" ** OG3.a\\_b\n** ") is { Network:true, Answer:false, Value:"OG3.a_b" });
        Verify(OrbitJoinCode.Parse("GA3.xx") is { Network:true, Answer:true });
        Verify(OrbitJoinCode.Parse("ANS2.xx") is { Network:false, Answer:true });
        Verify(OrbitJoinCode.Parse("OC1.xx")==null && OrbitJoinCode.Parse("ORB3.xx/unsafe")==null);
        using var owner=new OrbitSession(Application.Current,preview:false,networkPreview:true);
        var cert=ChatIdentity.Create();
        var self=ChatIdentity.Fingerprint(cert);
        var friends=new[] {"Мира","Саша","Лев","Рина"}.Select((name,index)=>
            new ChatContact(new string((char)('A'+index),64),name,Array.Empty<ChatRoute>())).ToArray();
        var group=new ChatGroup(Guid.NewGuid(),"Вечерняя команда",friends[0].Id,
            friends.Take(3).Select(f=>f.Id).Append(self).ToArray(),ChatGroupState.Joined);
        var time=new DateTimeOffset(DateTime.Today.AddHours(19).AddMinutes(40));
        ChatMessage Line(int index,int minutes,string body) => new(Guid.NewGuid(),friends[Math.Max(0,index)].Id,
            body,time.AddMinutes(minutes),index<0,true) { GroupId=group.Id };
        var profile=new ChatProfile("Лёша",false,friends,new[] {
            Line(0,0,"Все в сборе? Я открыла карту с маяком."),
            Line(1,1,"Я здесь! Покажешь, где вход в бухту?"),
            Line(-1,2,"Сейчас подключусь. Начнём у старого моста?"),
            Line(2,3,"Давайте. Возьму лодку и встречу вас там."),
            Line(-1,4,"Тогда созвонимся через пять минут."),
            new ChatMessage(Guid.NewGuid(),friends[3].Id,"Пришлю маршрут чуть позже",time.AddMinutes(6),false,true){Unread=true}
        }) { Groups = [group] };
        var folder=Directory.CreateDirectory(Path.Combine(Catalog.Data,"group-mock")).FullName;
        ChatIdentity.ReplaceFile(Path.Combine(folder,"profile.json"),System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(profile));
        using var messenger=new LocalMessenger(folder,cert,port:0);
        var center=new TransportWindow(new FontFamily("Segoe UI"),()=>{}) {
            ShowInTaskbar=false,ShowActivated=false,IsHitTestVisible=false,Opacity=0,WindowStyle=WindowStyle.None,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=0,Top=0,Width=1160,Height=740 };
        Native.MakeOverlayClickThrough(new WindowInteropHelper(center).EnsureHandle());
        try
        {
            OrbitPalette.Apply(null,false,Color.FromRgb(193,167,255),Color.FromRgb(22,20,33),Color.FromRgb(52,47,72),false);
            var chat=owner.CenterChat(messenger,center,group.Conversation);
            center.PresentLocal(chat,false);
            center.Show();
            await Task.Delay(170);
            center.UpdateLayout();
            Verify(center.session==null && !center.IsActive);
            var members=FindCenter<Button>(chat,b=>AutomationProperties.GetName(b)=="Участники группы");
            Verify(members is { IsVisible:true });
            members!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            center.RefreshCalls(1,false);
            var input=FindCenter<TextBox>(chat,b=>b.Name=="ChatMessageInput")!;
            input.Text="До встречи у моста!";
            center.CaptureCenter("center-chat");
            Step("Inline local call, compact collapse, draft and disposal with no microphone or network");
            owner.BindCenterFixture(center);
            members.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var call=owner.StartCenterFixture(messenger,group);
            await Until(()=>Task.FromResult(FindCenter<TextBlock>(center.callStrip,
                t=>t.IsVisible && t.Text==call.DockTitle)!=null));
            center.UpdateLayout();
            Verify(call.InCenter && center.callPane.IsVisible && chat.IsVisible && center.callStrip.IsVisible);
            center.CaptureCenter("center-call");
            center.Width=760;
            center.UpdateLayout();
            Verify(center.callPane.IsVisible && !chat.IsVisible);
            center.CollapseCall();
            center.UpdateLayout();
            Verify(!center.callPane.IsVisible && chat.IsVisible && input.Text=="До встречи у моста!");
            call.Fail("Не удалось связаться с участниками.");
            Verify(!call.InCenter && center.callPane.Content==null && center.callNotice.IsVisible);
            center.ClearCallResult();
            Verify(!center.callNotice.IsVisible && !center.noticeExpiry.IsEnabled);
            center.Width=1160;
            center.UpdateLayout();
            members.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Step("Light theme, network and local route preflight");
            OrbitPalette.Apply(Color.FromRgb(68,96,187),true,Color.FromRgb(44,79,190),animate:false);
            center.CaptureCenter("center-light");
            Verify(input.Text=="До встречи у моста!");
            center.SelectPage(true);
            await Until(()=>Task.FromResult(center.network?.HasProfile==true));
            Verify(center.session==null && !chat.IsVisible);
            center.PrepareInvite("group");
            center.CaptureCenter("center-network");
            center.PresentLocal(chat,false);
            Verify(input.Text=="До встречи у моста!" && chat.IsVisible);
            center.entry.Text="ORB3.AQAAAAAAAAAAAAAAAAAAAAAAAAAA";
            center.SubmitDraft();
            await Until(()=>Task.FromResult(center.ready && center.pending==null));
            var browser=center.view!.CoreWebView2;
            Verify(await browser.ExecuteScriptAsync("!byId('matchRoute').classList.contains('hide') && !byId('useStun').checked && byId('begin').disabled")=="true");
            await browser.ExecuteScriptAsync("byId('matchRoute').click();");
            Verify(await browser.ExecuteScriptAsync("byId('useStun').checked && byId('stun').value==='stun:stun.l.google.com:19302'")=="true");
            await browser.ExecuteScriptAsync("byId('invite').value=''; byId('invite').dispatchEvent(new Event('input')); byId('create').click()");
            OrbitPalette.Apply(null,false,Color.FromRgb(193,167,255),Color.FromRgb(22,20,33),Color.FromRgb(52,47,72),false);
            await Until(async()=>await browser.ExecuteScriptAsync("document.documentElement.dataset.orbit==='dark'")=="true");
            await Task.Delay(190);
            await CapturePage(browser,"center-direct");
            center.PresentLocal(chat,false);
            Verify(center.ready && input.Text=="До встречи у моста!" && !center.DirectActive);
        }
        finally { center.Close(); }
    }

    static Task<string> ObservePage(CoreWebView2 browser) =>
        browser.AddScriptToExecuteOnDocumentCreatedAsync("""
            window.__smokeErrors=0;
            addEventListener('error',()=>window.__smokeErrors++);
            addEventListener('unhandledrejection',()=>window.__smokeErrors++);
            """);

    static async Task Until(Func<Task<bool>> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException();
            await Task.Delay(80);
        }
    }

    static async Task CapturePage(CoreWebView2 browser, string name)
    {
        // This is the private, synthetic WebView's own rendered buffer.
        using var buffer = new MemoryStream();
        await browser.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, buffer);
        buffer.Position = 0;
        var frame = new FormatConvertedBitmap(BitmapFrame.Create(buffer, BitmapCreateOptions.None, BitmapCacheOption.OnLoad),
            PixelFormats.Bgra32, null, 0);
        Verify(frame.PixelWidth > 300 && frame.PixelHeight > 300);
        var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
        frame.CopyPixels(pixels, frame.PixelWidth * 4, 0);
        int bright = 0, dark = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 2] > 170) bright++;
            if (pixels[i + 2] < 80) dark++;
        }
        Verify(bright > 200 && dark > 200);
        File.WriteAllBytes(name + ".png", buffer.ToArray());
    }

    static void CheckPickerPolicy()
    {
        Step("Check native F2 identity, safe suggested names and UTF-8 stdin framing");
        string doc = new string('b', 32), pair = new string('c', 24), id = new string('1', 32);
        string choose = $"bulk1|{doc}|4|choose|{pair}||";
        string accept = $"bulk1|{doc}|4|accept|{pair}|{id}|";
        var source = TransportFileChoice.Parse(choose, doc)!;
        var target = TransportFileChoice.Parse(accept + "Отпуск 🌊.mp4", doc)!;
        Verify(source is { Link: 4, Accept: false } && target is { Link: 4, Accept: true, SuggestedName: "Отпуск 🌊.mp4" });
        Verify(TransportFileChoice.Parse(choose, id) == null);
        foreach (var invalid in new[] { choose + "path", choose.Replace("choose", "accept"),
            choose.Replace(pair, "123"), accept.Replace(id, "AB"), accept.Replace("accept", "choose"),
            choose.Replace("|4|", "|-1|"), accept + "bad|name", accept.Replace(pair, pair.ToUpperInvariant()) })
            Verify(TransportFileChoice.Parse(invalid, doc) == null);
        foreach (var unsafeName in new[] { @"..\target", @"C:\file.txt", @"\\host\secret", "a/b", "LPT2.dat",
            "x:y", "CON", "a.lnk", "malicious.url", "trailing.", "trailing ", "a\u202eb.txt", "a\nb", "" })
            Verify(TransportFileChoice.Parse(accept + unsafeName, doc)!.SuggestedName == "Orbit-файл.bin");
        foreach (var unsafePath in new[] { @"\\host\file", @"C:\temp\file:stream", @"C:\temp\..\file",
            "relative", @"\\.\NUL", @"C:\", "C:\\a\nb", "C:/junk" })
            Verify(target!.Encode(unsafePath, true) == null);

        const string example = @"C:\isolated\Файл 5 GiB 🌊.mp4";
        foreach (var choice in new[] { source!, target! })
        foreach (bool overwrite in new[] { true, false })
        {
            byte[] line = choice.Encode(example, overwrite)!;
            Verify(line[^1] == '\n' && Array.IndexOf(line, (byte)'\n') == line.Length - 1);
            using var json = System.Text.Json.JsonDocument.Parse(line);
            var data = json.RootElement;
            Verify(data.GetProperty("Action").GetString() == (choice.Accept ? "accept" : "choose") &&
                data.GetProperty("Session").GetString() == pair &&
                data.GetProperty("ID").GetString() == (choice.Accept ? id : "") &&
                data.GetProperty("Path").GetString() == example &&
                data.GetProperty("Overwrite").GetBoolean() == (choice.Accept && overwrite));
        }
        Step("Only an active, verified call can reach the system capture picker");
        var call = new TransportState("key", true, "connected", false, false, true, false, 0);
        Verify(MayShareScreen(call, true, true, true));
        Verify(!MayShareScreen(call, false, true, true) && !MayShareScreen(call, true, false, true) &&
            !MayShareScreen(call, true, true, false) && !MayShareScreen(call with { Paused = true }, true, true, true) &&
            !MayShareScreen(call with { Verified = false }, true, true, true) &&
            !MayShareScreen(call with { Phase = "ringing" }, true, true, true));
    }

    async Task CheckPickerGestures(CoreWebView2 browser)
    {
        Step("Ignore synthetic file button clicks, hidden pickers and stale pair selection");
        bool requested = false;
        browser.WebMessageReceived += (_, args) =>
        {
            if (args.WebMessageAsJson.StartsWith("\"bulk1|", StringComparison.Ordinal)) requested = true;
        };
        int old = link;
        await browser.ExecuteScriptAsync("""
            (()=>{
              const pair='a'.repeat(24);
              window.__testView(pair);
              for(const id of ['bulkChoose','bulkAccept']) {
                const b=document.createElement('button');
                b.id=id; b.type='button'; b.dataset.session=pair;
                b.dataset.id=id==='bulkChoose'?'':'1'.repeat(32);
                b.dataset.name='demo.txt';
                document.body.prepend(b);
                b.click();
                b.dispatchEvent(new MouseEvent('click',{bubbles:true}));
                b.remove();
              }
            })();
            """);
        await Until(() => Task.FromResult(link > old && State.Verified));
        var active = session!;
        var stale = TransportFileChoice.Parse($"bulk1|{active.PickerTag}|{old}|choose|{new string('a', 24)}||", active.PickerTag)!;
        var current = TransportFileChoice.Parse($"bulk1|{active.PickerTag}|{link}|choose|{new string('a', 24)}||", active.PickerTag)!;
        ChooseFile(active, stale, () => true);
        ChooseFile(active, current, () => false);
        Verify(!prompting && !requested && await browser.ExecuteScriptAsync("window.__smokeErrors===0") == "true");
    }

    static void CheckRules()
    {
        const string host = "http://127.0.0.1:4141";
        string root = host + "/" + new string('a', 48) + "/";
        var address = TransportAddress.Parse(root)!;
        Verify(address != null && address.Allows("GET", root) && address.Allows("POST", root + "command"));
        foreach (var bad in new[] { root.Replace("127.0.0.1", "localhost"), root.Replace("127.0.0.1", "user@127.0.0.1"),
            root.Replace(":4141", ":0"), root[..^1], root + "?other", root.Replace("aaaa", "zzzz") })
            Verify(TransportAddress.Parse(bad) == null);
        Verify(address!.Allows("POST", root + "bulk") && !address.Allows("GET", root + "bulk") &&
            !address.Allows("POST", root + "bulk?path=x") && !address.Allows("POST", root + "group"));
        string blob = "blob:" + host + "/" + Guid.NewGuid().ToString();
        Verify(address!.Allows("GET", blob) && !address.Allows("POST", blob) && !address.OwnsBlob(blob + "?file"));
        Verify(!address.Allows("GET", root + "command") && !address.Allows("POST", root + "state") &&
            !address.Allows("GET", root + "../state") && !address.Allows("GET", root + "state?x") &&
            !address.OwnsOrigin(host + ".invalid/") && !address.OwnsBlob(blob.Replace(":4141", ":4142")));
    }

    async Task CheckDirectControls(CoreWebView2 browser)
    {
        Step("Observe private status packets and synthesize local state without any media");
        int changes = 0;
        Changed += () => changes++;
        bool leak = false;
        browser.WebMessageReceived += (_, args) =>
        {
            if (args.WebMessageAsJson.Contains("sentinel", StringComparison.Ordinal)) leak = true;
        };
        async Task<bool> Is(string expression) => await browser.ExecuteScriptAsync("Boolean(" + expression + ")") == "true";
        Task Wait(Func<bool> done) => Until(() => Task.FromResult(done()));
        await Wait(() => State.Key.Length != 0);
        Verify(!State.Verified && State.Unread == 0 && !State.HasCall);
        await browser.ExecuteScriptAsync("""
            // Use the shipped bridge and actual call UI. Freeze the page's ordinary
            // refresh loop, replace signaling and disallow all media device access.
            window.fetch=()=>new Promise(()=>{});
            window.orbitSignal=()=>Promise.resolve();
            window.__captured=0;
            navigator.mediaDevices.getUserMedia=()=>{window.__captured++;throw new Error('test media blocked')};
            window.__testView=(pair,rows=[],paused=false,verified=true)=>{
              const v={Online:true,Verify:'sentinel-verify',Device:'sentinel-self',Paused:paused,Chat:rows};
              const ext={Session:pair,Verify:v.Verify,Capable:true,LocalOK:true,RemoteOK:verified};
              window.orbitBridge(v,{Ext:ext});
            };
            window.__testInvite=id=>window.OrbitCall.receive({v:1,type:'invite',id:id.repeat(32),media:'video'});
            window.__ended=id=>window.OrbitCall.receive({v:1,type:'end',id:id.repeat(32)});
            window.__packetCount=0;
            window.chrome.webview.addEventListener('message',()=>++window.__packetCount);
            window.__testView('sentinel-pair',[],false,false);
            """);
        await Wait(() => link > 0);
        Verify(!State.Verified);
        string unconfirmed = State.Key;
        await browser.ExecuteScriptAsync("""
            window.__testView('sentinel-pair');
            window.__rows=[{ID:'sentinel-mine',From:'sentinel-self',Body:'sentinel-body'},
              {ID:'sentinel-other',From:'sentinel-peer',Body:'sentinel-body'}];
            window.__testView('sentinel-pair',window.__rows);
            window.__testView('sentinel-pair',window.__rows);
            """);
        await Wait(() => State.Verified && State.Unread == 1);
        Verify(!leak && State.Key == unconfirmed);
        Step("Show and withdraw a friend's network on a verified direct link, keeping unread counts");
        var advert=new RoomSignal("show",new string('a',24),"Вечерняя команда",true);
        await browser.ExecuteScriptAsync("window.orbitNetworkReceive('sentinel-pair','"+advert.Encode()+"')");
        await Wait(()=>VisibleNetworks().Any());
        Verify(VisibleNetworks().Single().Room==advert && State.Unread==1);
        var withdraw=new RoomSignal("withdraw",advert.Room);
        await browser.ExecuteScriptAsync("window.orbitNetworkReceive('sentinel-pair','"+withdraw.Encode()+"')");
        await Wait(()=>!VisibleNetworks().Any());
        Verify(State.Unread==1);
        Step("Receive a video invitation and reject unsupported controls");
        await browser.ExecuteScriptAsync("window.__testInvite('a')");
        await Wait(() => State.Ringing);
        var first = State;
        string old = FormattableString.Invariant($"{link}|{generation}|decline");
        Verify(first.Video && first.HasCall && !first.CanMute && first.Key != unconfirmed);
        foreach (string forbidden in new[] { "accept", "camera", "start", "netStart", "end", "mute", "unmute" })
            Verify(!TryControl(first.Key, forbidden));
        Verify(await Is("""
            (()=>{document.getElementById('callAccept').click();return window.__captured===0})()
            """));
        Step("Reject stale host and in-flight page controls after two same-batch calls");
        await browser.ExecuteScriptAsync("window.__ended('a');window.__testInvite('b')");
        await Wait(() => State.Ringing && State.Key != first.Key);
        Verify(!TryControl(first.Key, "decline"));
        await browser.ExecuteScriptAsync("window.__packetCount=0");
        Verify(Post(old));
        await Until(() => Is("window.__packetCount>0"));
        Verify(State.Ringing && await Is("document.querySelector('#orbitCall').dataset.state==='ringing'"));
        Verify(TryControl(State.Key, "decline"));
        await Wait(() => !State.HasCall);
        Step("Control simulated microphone, reconnect and end the active call");
        await browser.ExecuteScriptAsync("""
            window.__testInvite('c');
            const callCard=document.getElementById('orbitCall');
            callCard.dataset.state='preparing';
            document.getElementById('callTools').hidden=false;
            const micButton=document.getElementById('callMic');
            micButton.disabled=micButton.hidden=false;
            micButton.setAttribute('aria-pressed','true');
            micButton.onclick=()=>micButton.setAttribute('aria-pressed',String(micButton.getAttribute('aria-pressed')!=='true'));
            """);
        await Wait(() => State.Phase == "connecting" && State.CanMute);
        string current = State.Key;
        await browser.ExecuteScriptAsync("document.getElementById('orbitCall').dataset.state='connected'");
        await Wait(() => State.Phase == "connected");
        Verify(!TryControl(current, "unmute") && TryControl(current, "mute"));
        await Wait(() => State.Muted);
        Step("Block new capture and unmute while a LAN call owns the microphone");
        CanStartMedia = () => false;
        RefreshMediaAccess();
        await Until(() => Is("document.querySelector('#orbitCall').lastElementChild.hidden===false"));
        Verify(!TryControl(current, "unmute"));
        Verify(Post(FormattableString.Invariant($"{link}|{generation}|unmute")));
        CanStartMedia = () => true;
        RefreshMediaAccess();
        await Until(() => Is("document.querySelector('#orbitCall').lastElementChild.hidden===true"));
        Verify(await Is("document.querySelector('#callMic').getAttribute('aria-pressed')==='false'"));
        Verify(!TryControl(current, "mute") && TryControl(current, "unmute"));
        await Wait(() => !State.Muted);
        await browser.ExecuteScriptAsync("document.getElementById('orbitCall').dataset.state='reconnecting'");
        await Wait(() => State.Paused && State.Phase == "connecting");
        Verify(State.Key == current && TryControl(current, "end"));
        await Wait(() => !State.HasCall);
        Step("Guard pending controls across pair replacement and ignore malformed input");
        await browser.ExecuteScriptAsync("window.__testView('sentinel-pair',window.__rows,true)");
        await Wait(() => State.Paused);
        var paused = State;
        await browser.ExecuteScriptAsync("window.__testView('sentinel-new');window.__testInvite('d')");
        await Wait(() => State.Ringing && !State.Paused && State.Key != paused.Key);
        Verify(State.Unread == 0 && !TryControl(current, "end"));
        var latest = State;
        await browser.ExecuteScriptAsync("""
            window.chrome.webview.postMessage({action:'camera'});
            window.chrome.webview.postMessage('direct1|1|0|connected|9|3');
            window.chrome.webview.postMessage('direct1|999|999|ringing|31|4');
            window.chrome.webview.postMessage('direct1|999|999|camera|1|4');
            window.__ended('d');
            """);
        await Wait(() => !State.HasCall);
        Verify(State.Verified && link < 999 && State.Unread == 0 && State.Key != latest.Key);
        Verify(!leak && changes >= 10 && await Is("window.__captured===0 && window.__smokeErrors===0"));
    }

    internal static async Task CheckContacts()
    {
        Step("Two WPF panels, synthetic DPAPI profiles, real coordinator on loopback, STUN disabled");
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);
        listener.Start();
        var origin = listener.LocalEndpoint.ToString();
        listener.Stop();
        using var broker = Process.Start(new ProcessStartInfo(Path.GetFullPath("Coordinator.exe"),"-listen " + origin)
        { CreateNoWindow = true, UseShellExecute = false })!;
        using var left = NetworkSignalChecks.Client("TestOne");
        using var right = NetworkSignalChecks.Client("TestTwo");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        TransportWindow PanelFor(LocalMessenger messenger, bool guest)
        {
            var window = new TransportWindow(new FontFamily("Segoe UI"), () => { })
            {
                LocalService = () => messenger, ShowInTaskbar=false,ShowActivated=false,
                IsHitTestVisible=false,Opacity=0,WindowStyle=WindowStyle.None
            };
            Native.MakeOverlayClickThrough(new WindowInteropHelper(window).EnsureHandle());
            Guest = guest;
            try { window.PresentLocal(new Grid(), false); window.Show(); window.Open(); }
            finally { Guest = false; }
            return window;
        }
        TransportWindow? a = null, b = null;
        try
        {
            var setup = Path.Combine(Catalog.Data, "CoordinatorSetup.txt");
            File.WriteAllText(setup,"http://" + origin);
            left.ImportCoordinatorSetup(setup);
            Verify(!File.Exists(setup) && left.SetupCoordinator == "http://" + origin && left.ActiveCoordinator == null);
            Verify(ContactServer.Origin("192.0.2.1:8443")=="https://192.0.2.1:8443");
            a = PanelFor(left,false);
            await Until(() => Task.FromResult(a.ready || a.session == null));
            Verify(a.ready);
            b = PanelFor(right,true);
            string url = "http://" + origin;
            await Until(() => Task.FromResult((a.session?.Ready.IsCompleted ?? true) && (b.session?.Ready.IsCompleted ?? true)));
            Step("Host address ready. Loading WebViews on hidden chat tabs.");
            await Until(() => Task.FromResult(a.ready && b.ready || a.session == null || b.session == null));
            if (!a.ready || !b.ready) Step("WebView status: " + a.message.Text + " / " + b.message.Text);
            Verify(a.ready && b.ready);
            Step("Validate URLs and exchange two unified cards");
            foreach (var invalid in new[] {"http://example.org", "https://a@b", "https://example.org/path", "https://example.org?x"})
            {
                try { ContactServer.Origin(invalid); Verify(false); } catch (FormatException) { }
            }
            Verify(ContactServer.Origin("https://EXAMPLE.org:443/") == "https://example.org");
            Verify((await left.UnifiedCode(token)).StartsWith("orbit-chat1:"));
            left.SaveCoordinator(await a.CheckContactServer(left,url,token));
            right.SaveCoordinator(await b.CheckContactServer(right,url,token));
            Step("Render shared coordination settings, toggle independent routes and discard edits");
            Verify(!ContactSettings.Configure(a,left) && !left.Profile.RestoreNetworks && left.ActiveCoordinator!=null);
            ContactCard alice = ContactCard.Parse(await left.UnifiedCode(token));
            ContactCard bob = ContactCard.Parse(await right.UnifiedCode(token));
            Verify(alice.Id == left.Id && bob.Id == right.Id && alice.Key != bob.Key);
            using (var fields = JsonDocument.Parse(Convert.FromBase64String(alice.Code()[ContactCard.Prefix.Length..])))
                Verify(fields.RootElement.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(new[]{"Id","Key","Lan","Name","Server"}));
            try { ContactCard.Parse((alice with { Lan = bob.Lan }).Code()); Verify(false); } catch (FormatException) { }
            static void Add(LocalMessenger owner,ContactCard card) =>
                owner.SaveContact(card.Contact,new(card.Id,card.Key,card.Server),owner.ActiveCoordinator);
            Add(left,bob);
            Add(right,alice);
            var otherKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            try { Add(left, bob with { Key = otherKey }); Verify(false); } catch (InvalidOperationException ex) when (ex.Message.Contains("Ключ")) { }
            Verify(await left.Ping(right.Id,token));
            Step("LAN message, both LAN adapters off, same contact IDs, no server or user secrets in the card");
            var hello = left.QueueMessage(right.Id,"LAN");
            await Until(()=>Task.FromResult(left.Profile.Messages.Any(m=>m.Id==hello.Id && m.Delivered)));
            left.Enable(false); right.Enable(false);
            Verify(ContactCard.Parse(await left.UnifiedCode(token)).Lan == "");
            var pa = a.ConnectContact(left,right.Id,true,()=>true,text=>Step("Left: "+text),token);
            var pb = b.ConnectContact(right,left.Id,true,()=>true,text=>Step("Right: "+text),token);
            await Until(()=>Task.FromResult(a.NativePeer(a.DirectThread)==right.Id && b.NativePeer(b.DirectThread)==left.Id));
            Step("Stop coordinator and exchange direct text through the original conversations");
            broker.Kill();
            var response = right.QueueMessage(left.Id,"Direct");
            await Until(()=>Task.FromResult(right.Profile.Messages.Any(m=>m.Id==response.Id && m.Delivered)));
            Verify(left.Profile.Contacts.Length==1 && left.Profile.Messages.Count(m=>m.Peer==right.Id)==2);
            left.SetContactBlocked(right.Id,true);
            a.CheckContactAccess(left);
            Verify(left.Profile.DirectPins.Length==0 && !a.UsingContact(right.Id));
            right.RemoveContact(left.Id);
            b.CheckContactAccess(right);
            Verify(right.Profile.DirectPins.Length==0 && !b.UsingContact(left.Id));
            await Task.WhenAll(pa,pb);
            left.SaveCoordinator(null);
            Verify(left.ActiveCoordinator==null);
        }
        finally
        {
            deadline.Cancel();
            a?.Close(); b?.Close();
            if (!broker.HasExited) broker.Kill();
        }
    }

    internal static async Task RunChecks()
    {
        Step("Check endpoint, method, origin and blob constraints");
        CheckRules();
        CheckPickerPolicy();
        Step("Prepare damaged cache in disposable profile");
        Verify(Available);
        using var binary = typeof(TransportSession).Assembly.GetManifestResourceStream(TransportSession.Resource)!;
        var digest = SHA256.HashData(binary);
        string folder = Path.Combine(Catalog.Data, "Cache", "Transport", Convert.ToHexString(digest));
        Directory.CreateDirectory(folder);
        string image = Path.Combine(folder, "OrbitTransport.exe");
        File.WriteAllBytes(image, new byte[] { 1, 2, 3 });

        Step("Create non-activating transparent window and start embedded host");
        var window = new TransportWindow(new FontFamily("Segoe UI"), () => throw new InvalidOperationException())
        {
            ShowInTaskbar = false, ShowActivated = false, IsHitTestVisible = false, Opacity = 0,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1080, Height = 750
        };
        Native.MakeOverlayClickThrough(new WindowInteropHelper(window).EnsureHandle());
        TransportSession? active = null;
        try
        {
            window.Show();
            window.Open();
            active = window.session!;
            window.Open();
            Verify(active != null && active == window.session);
            await Until(() => Task.FromResult(window.ready || window.session == null));
            if (!window.ready) Step("Startup failure: " + window.message.Text);
            Verify(window.ready && !window.IsActive && window.view != null && window.session == active);
            SingleChild(false);
            using (var file = File.OpenRead(image)) Verify(SHA256.HashData(file).AsSpan().SequenceEqual(digest));
            var endpoint = (await active!.Ready)!;
            var browser = window.view!.CoreWebView2;
            Verify(browser.Source == endpoint.Root && browser.Profile.IsInPrivateModeEnabled);
            Verify(!browser.Settings.AreHostObjectsAllowed && !browser.Settings.AreDevToolsEnabled &&
                browser.Settings.IsWebMessageEnabled && !browser.Settings.AreDefaultScriptDialogsEnabled);
            async Task<bool> Js(string check) => await browser.ExecuteScriptAsync("Boolean(" + check + ")") == "true";
            Step("Render initial page and switch roles without connecting to a peer");
            await Until(() => Js("window.OrbitTransport && document.querySelector('#home')?.offsetWidth > 0 && !document.querySelector('#offline')?.offsetWidth"));
            await CapturePage(browser, "desktop");
            Verify(await Js("""
                (()=>{ const choose=id=>{let b=document.getElementById(id);b.click();return b.getAttribute('aria-pressed')==='true'};
                return choose('accept') && choose('create') && choose('networkMode') && choose('chatMode'); })()
                """));
            Step("Verify compact viewport");
            window.Width = 405;
            await Until(() => Js("innerWidth < 440 && document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1"));
            await CapturePage(browser, "compact");
            Step("Exercise WebView2 request filters on local requests only");
            await browser.ExecuteScriptAsync("""
                Promise.all(['state','licenses','state?invalid=1','/no-token'].map(u=>fetch(u).then(r=>r.status)))
                    .then(v=>window.__statuses=v.join(','));
                """);
            await Until(() => Js("typeof window.__statuses==='string'"));
            Verify(await Js("window.__statuses==='200,200,403,403'"));
            Step("Block dialogs, downloads, popups and navigations from inactive window");
            bool dialog = false, download = false, popup = false, navigation = false;
            browser.ScriptDialogOpening += (_, e) => dialog = e.Kind == CoreWebView2ScriptDialogKind.Confirm;
            browser.DownloadStarting += (_, e) => download = e.Cancel && e.Handled && endpoint.OwnsBlob(e.DownloadOperation.Uri);
            browser.NewWindowRequested += (_, e) => popup = e.Handled;
            browser.NavigationStarting += (_, e) => navigation = e.Cancel;
            Verify(!window.IsActive);
            Verify(await Js("!confirm('Synthetic confirmation')") && dialog);
            await browser.ExecuteScriptAsync("window.open('about:blank','_blank');void 0");
            await Until(() => Task.FromResult(popup));
            await browser.ExecuteScriptAsync("""
                const a=document.createElement('a');
                a.download='synthetic.txt';a.href=URL.createObjectURL(new Blob(['synthetic']));
                a.click();
                """);
            await Until(() => Task.FromResult(download));
            browser.Navigate("about:blank");
            await Until(() => Task.FromResult(navigation));
            Verify(browser.Source == endpoint.Root);
            Step("Hide, restore and keep the original page and process");
            await browser.ExecuteScriptAsync("window.__smokePage=true");
            window.Hide();
            await Task.Delay(180);
            Verify(!window.Showing && window.suspended);
            window.Show();
            await Task.Delay(250);
            Verify(window.Showing && !window.suspended && active == window.session && browser == window.view?.CoreWebView2);
            Verify(await Js("window.__smokePage && window.__smokeErrors===0 && !!window.OrbitTransport"));
            SingleChild(false);
            await window.CheckDirectControls(browser);
            await window.CheckPickerGestures(browser);
            await OrbitSession.CheckDirectControls(window, browser);
            Step("Cancel another startup while the first session owns the profile");
            var pending = new TransportSession();
            pending.Stop();
            await pending.Ended.WaitAsync(TimeSpan.FromSeconds(4));
            Verify(await pending.Ready == null);
            SingleChild(false);
            Step("Drop the host during a synthetic call and clear all controls");
            await browser.ExecuteScriptAsync("window.__testInvite('e')");
            await Until(() => Task.FromResult(window.State.Ringing));
            string stale = window.State.Key;
            active.Stop();
            await active.Ended.WaitAsync(TimeSpan.FromSeconds(6));
            await Until(() => Task.FromResult(window.State == TransportState.Empty && window.session == null));
            Verify(!window.TryControl(stale, "decline") && window.view == null && !window.ready);
        }
        finally
        {
            window.Close();
            if (active != null) await active.Ended.WaitAsync(TimeSpan.FromSeconds(6));
        }
        Step("Check final disposal and host exit");
        Verify(window.closed && window.session == null && window.view == null && !window.ready &&
            window.State == TransportState.Empty);
        SingleChild(true);
    }
}

sealed partial class OrbitSession
{
    internal LocalCall? TrackedFixture => localCall;
    internal Task DialFixture(string peer) => CallContactAsync(peer);
    internal Task JoinFixture(string conversation,Guid session,Action<string> failed) =>
        CallContactAsync(conversation,joinSession:session,joinError:failed);
    internal void BindCallFixture(TransportWindow center, LocalMessenger service)
    {
        BindCenterFixture(center);
        localChat=service;
        service.CallSignalReceived+=OnCallSignal;
    }

    internal void EndCallFixture()
    {
        localCall?.Shutdown();
        localChat!.CallSignalReceived-=OnCallSignal;
        localChat=null;
    }

    internal void BindCenterFixture(TransportWindow center)
    {
        transportWindow=center;
        settings.CallNotifications=false;
        center.AttachCallControls(CallControls());
        center.Closed += (_,_)=>transportWindow=null;
    }

    internal LocalCall StartCenterFixture(LocalMessenger messenger,ChatGroup group)
    {
        var call = new LocalCall(messenger,null,group,Guid.NewGuid(),false,CallClosed);
        call.DisableFixtureSignal();
        TrackCall(call);
        call.Show();
        return call;
    }

    internal FrameworkElement CenterChat(LocalMessenger messenger, Window host, string peer) =>
        LocalChatContent(messenger,host,peer);
}

sealed partial class LocalCall
{
    internal void InterruptFixture(bool legacy=false)
    {
        var link = links.Values.Single();
        if (legacy) link.CanResetMedia=false;
        BeginRecovery(link);
    }

    internal async Task RememberCaptureFixture()
    {
        Verify(await browser!.View.CoreWebView2.ExecuteScriptAsync("""
            window.fixtureTrack=localTrack();
            window.fixtureInput=voiceInput();
            window.fixtureRecaptures=0;
            navigator.mediaDevices.getUserMedia=async()=>{ ++window.fixtureRecaptures; throw new Error('Already captured'); };
            !!window.fixtureTrack && !!window.fixtureInput && !muted
            """)=="true");
    }

    internal async Task MuteFixture() => Verify(await browser!.View.CoreWebView2.ExecuteScriptAsync(
        "if (!muted) toggleMute(); muted && !localTrack().enabled")=="true");

    internal async Task VerifyCaptureFixture(bool expectMuted)
    {
        var core=browser!.View.CoreWebView2;
        Verify(await core.ExecuteScriptAsync("""
            window.fixtureRecaptures===0 && localTrack()===window.fixtureTrack &&
            voiceInput()===window.fixtureInput && [...peers.values()][0].audioSender.track===window.fixtureTrack
            """)=="true");
        if (expectMuted)
            Verify(await core.ExecuteScriptAsync(
                "(()=>{const wasMuted=muted && !localTrack().enabled; if(muted) toggleMute(); return wasMuted;})()")=="true");
    }

    internal async Task<string> RouteStatusFixture()
    {
        if (ended || browser is not { IsReady:true } || links.Values.SingleOrDefault() is not {} link) return "inactive";
        string state = await browser.View.CoreWebView2.ExecuteScriptAsync("""
            (()=>{
              const peer=[...peers.values()][0];
              if (!peer) return 'waiting';
              const pc=peer.connection;
              const types=sdp=>[...new Set((sdp||'').match(/typ (host|relay)/g))];
              return [peer.revision,pc.connectionState,pc.iceConnectionState,pc.signalingState,
                pc.getConfiguration().iceTransportPolicy,types(pc.localDescription?.sdp),
                types(pc.remoteDescription?.sdp),window.fixtureStatus];
            })()
            """);
        return $"{link.Phase} {link.Revision} {link.LastMediaPath} {state}";
    }

    internal async Task<bool> SelectedPathFixture(CallMediaPath path,int revision)
    {
        if (ended || browser is not { IsReady:true } || links.Values.SingleOrDefault() is not { Phase:Phase.Connected } link ||
            link.Revision!=revision || link.LastMediaPath!=path) return false;
        // Verify the actual WebRTC selected pair, not only the requested routing policy.
        var core=browser.View.CoreWebView2;
        await core.ExecuteScriptAsync("""
            window.fixturePath=null;
            [...peers.values()][0].connection.getStats().then(stats=>{
              const t=[...stats.values()].find(x=>x.type==='transport'&&x.selectedCandidatePairId);
              const pair=stats.get(t?.selectedCandidatePairId);
              const local=stats.get(pair?.localCandidateId)?.candidateType;
              window.fixtureStatus=[pair?.state,local,stats.get(pair?.remoteCandidateId)?.candidateType];
              const pc=[...peers.values()][0].connection;
              // Chromium can report the selected host as peer-reflexive when
              // both browsers connect over loopback. Check both SDPs as well.
              const direct=[pc.localDescription,pc.remoteDescription].every(d=>
                d?.sdp.includes(' typ host') && !d.sdp.includes(' typ relay'));
              if (pair?.state!=='succeeded') return;
              if (local==='relay' && pc.getConfiguration().iceTransportPolicy==='relay')
                window.fixturePath='relay';
              if (direct && ['host','prflx'].includes(local) && pc.getConfiguration().iceTransportPolicy==='all')
                window.fixturePath='host';
            });
            """);
        await Task.Delay(60);
        return await core.ExecuteScriptAsync("window.fixturePath")==(path==CallMediaPath.Local ? "\"host\"" : "\"relay\"");
    }

    internal bool OverlayVisible => overlay?.IsVisible == true;
    internal async Task<bool> ReceivingFixture() => await AudioPacketsFixture()>2;

    internal async Task<int> AudioPacketsFixture()
    {
        if (ended || browser is not { IsReady:true } || links.Values.Count(x=>x.Phase==Phase.Connected)!=1)
            return 0;
        var core=browser.View.CoreWebView2;
        await core.ExecuteScriptAsync("window.checkOrbitPackets()");
        for (int attempt=0;attempt<30 && !ended;attempt++)
        {
            await Task.Delay(25);
            if (!ended && int.TryParse(await core.ExecuteScriptAsync("window.orbitPackets"),out int n)) return n;
        }
        return 0;
    }

    internal void DisableFixtureSignal() => sendEnd=false;
}

internal sealed partial class GroupNetworkWindow
{
    internal async Task CheckMcpPair(GroupNetworkWindow other)
    {
        Verify(CanOpenMcp && other.CanOpenMcp && !mesh.MCPEnabled && !other.mesh.MCPEnabled);
        Verify(await MeshCommand("mcp-api-on")==null && mesh.MCPEndpoint=="");
        Verify(await MeshCommand("mcp-on") is {MCPEnabled:true,MCPEndpoint:""});
        Verify(mesh.Members.All(m=>!m.MCPReady));
        Verify(await other.MeshCommand("mcp-on") is {MCPEnabled:true,MCPEndpoint:""});
        for(int i=0;i<60;i++)
        {
            await MeshCommand("");
            await other.MeshCommand("");
            if(mesh.Members.Any(m=>m.MCPReady) && other.mesh.Members.Any(m=>m.MCPReady)) break;
            await Task.Delay(60);
        }
        var remote=mesh.Members.Single(m=>NetworkMcpAccount.Online(m));
        var local=other.mesh.Members.Single(m=>NetworkMcpAccount.Online(m));
        Verify(!mesh.Active && !other.mesh.Active && remote.ID==other.mesh.Self && local.ID==mesh.Self);
        Verify(await MeshCommand("mcp-api-on") is {MCPEnabled:true,MCPToken:""});
        string key="";
        Verify(await MeshCommand("mcp-api-token",receiveMcpToken:v=>key=v) is {MCPToken:"",MCPEvents:[]});
        Verify(key.Length==64 && LocalMcpEndpoint(mesh.MCPEndpoint));
        using var http=new HttpClient(new HttpClientHandler { UseProxy=false, AllowAutoRedirect=false, UseCookies=false });
        http.Timeout=TimeSpan.FromSeconds(4);
        http.DefaultRequestHeaders.Authorization=new("Bearer",key);
        http.DefaultRequestHeaders.Add("MCP-Protocol-Version","2025-11-25");
        http.DefaultRequestHeaders.Add("Accept","application/json, text/event-stream");
        async Task<JsonElement> Tool(string name,object arguments)
        {
            string body=JsonSerializer.Serialize(new{jsonrpc="2.0",id=1,method="tools/call",@params=new{name,arguments}});
            using var content=new StringContent(body,System.Text.Encoding.UTF8,"application/json");
            using var response=await http.PostAsync(mesh.MCPEndpoint,content);
            response.EnsureSuccessStatusCode();
            using var json=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            return json.RootElement.GetProperty("result").GetProperty("structuredContent").Clone();
        }
        const string question="Слышно меня в MCP?", answer="Да, сообщение пришло по сети Orbit.";
        var queued=await Tool("orbit_mcp_send",new {peer_id=remote.ID,text=question});
        Verify(queued.GetProperty("queued").GetBoolean());
        for(int i=0;i<60 && other.mcp?.Get(local.ID)?.Lines.Count!=1;i++)
        {
            await Task.Delay(60);
            await other.MeshCommand("");
        }
        Verify(other.mcp!.Get(local.ID)!.Lines.Single() is {Mine:false,Body:question});
        var code=JsonSerializer.Serialize(new {ID=Guid.NewGuid().ToString("N"),Text=answer});
        Verify(await other.MeshCommand("mcp-text",code,local.ID,local.Ticket) is { Error:"" });
        for(int i=0;i<60 && mcp?.Get(remote.ID)?.Lines.Count!=2;i++)
        {
            await Task.Delay(60);
            await MeshCommand("");
        }
        Verify(mcp!.Get(remote.ID)!.Lines.Last() is {Mine:false,Body:answer});
        var page=await Tool("orbit_mcp_read",new{});
        Verify(page.GetProperty("messages")[1].GetProperty("text").GetString()==answer);
        Verify(mesh.Messages.Length==0 && mesh.SentMessages.Length==0 && other.mesh.Messages.Length==0 &&
               other.mesh.SentMessages.Length==0 && mesh.MCPEvents.Length==0 && !mesh.Active && !other.mesh.Active);
        Verify(await MeshCommand("mcp-api-off") is {MCPEndpoint:"",MCPEnabled:true});
        OpenMcp();
        var dialog=mcpWindow!;
        try
        {
            Verify(dialog!=null && !dialog.IsActive && !dialog.ShowActivated && dialog.Opacity==0);
            TransportWindow.CaptureWindow(dialog!,"mcp-profile");
            var enter=TransportWindow.FindCenter<Button>(dialog!,b=>b.IsVisible && (AutomationProperties.GetName(b)=="Войти в аккаунт" || TransportWindow.FindCenter<TextBlock>(b,t=>t.Text=="Войти в аккаунт")!=null));
            Verify(enter!=null);
            enter!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog!.UpdateLayout();
            var peer=TransportWindow.FindCenter<Button>(dialog,b=>b.IsVisible && TransportWindow.FindCenter<TextBlock>(b,t=>t.Text==remote.Name)!=null);
            Verify(peer!=null);
            peer!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            dialog.UpdateLayout();
            Verify(TransportWindow.FindCenter<TextBlock>(dialog,b=>b.IsVisible && b.Text==answer)!=null);
            TransportWindow.CaptureWindow(dialog,"mcp-thread");
        }
        finally { dialog?.Close(); }
        Verify(await MeshCommand("mcp-off") is { MCPEnabled:false } && mcp==null);
        Verify(await other.MeshCommand("mcp-off") is { MCPEnabled:false } && other.mcp==null);
    }

    internal async Task PollBotFixture()
    {
        // Use the ordinary room status request, including MeshUpdated and WPF refresh.
        var before=mesh;
        Verify(before.Established && before.Room!="" && before.Self!="");
        Verify(await MeshCommand("") is {Error:"",Established:true} status &&
            status.Room==before.Room && status.Self==before.Self && coordinationGroup==status);
    }

    internal (NetworkCoordination,Action) InstallBotFixture(string name,Func<string,NetworkBotClient> factory)
    {
        var original=Coordinator;
        var fixture=coordinator=new NetworkCoordination(
            (action,code,peer,ticket,session)=>MeshCommand(action,code:code,peer:peer,ticket:ticket,session:session),
            Path.Combine(Catalog.Data,"dialog-"+name),factory);
        fixture.Update(coordinationGroup);
        return (fixture,()=>
        {
            coordinationDialog?.Close();
            fixture.Disable(true);
            fixture.Dispose();
            coordinator=original;
            original.Update(coordinationGroup);
            Verify(coordinationDialog==null && refreshCoordination==null);
        });
    }

    internal void RouteSample(bool open=true) => MeshPage(open?"settings":"home");
    internal bool SampleIdle => mesh.Pending==null && !mesh.Starting && !mesh.Active;
    internal string? CheckWord => mesh.Pending is {Stage:"verify",Local:false,Remote:false} p &&
        !mesh.Active && !mesh.Starting ? p.Verify : null;
    internal bool CanAllow => mesh.Pending is { Stage:"allow" } && !mesh.Active;
    internal bool SampleVpnOn => mesh.Active;
    internal bool LinkedSample => SampleIdle && mesh.Members is [{ Linked:true, Active:false }];
    internal bool ChatOnlySample => LinkedSample && !mesh.Members.Single().Allowed && !mesh.Ready;
    internal async Task WithRoomPause(Func<GroupMember, Task> check)
    {
        await meshGate.WaitAsync();
        var before = mesh;
        try
        {
            var recovering = mesh.Members.Single() with { Phase="recovering", MediaReady=false };
            mesh = before with { Members=[recovering] };
            Host.UpdateRoomThreads(this);
            await check(recovering);
        }
        finally
        {
            mesh = before;
            meshGate.Release();
            Host.UpdateRoomThreads(this);
        }
    }
    internal string RecoveryTicket=>mesh.Members.Single(m=>m.Linked).Ticket;
    internal string? RecoveryCode(string stage)=>mesh.Pending is {Recovery:true,Allowed:false,Code.Length:>0} p &&
        p.Stage==stage ? p.Code : null;
    internal async Task SampleRecover(string code="")
    {
        var friend=mesh.Members.Single();
        Verify(!MayCommand("recover",friend.ID,"stale-ticket"));
        if (code!="") Verify(ReadInvite(code) is {} card && card.Room==mesh.Room && card.Target==mesh.Self &&
            card.Sender==friend.ID);
        Verify(await MeshCommand("recover",code,friend.ID,friend.Ticket) is {Error:"",Pending.Recovery:true});
    }
    internal async Task SampleFinish(string code)
    {
        var pending=mesh.Pending!;
        Verify(await MeshCommand("finish",code,pending.Peer,pending.Ticket) is {Error:""});
    }
    internal (string Room,string Address) SlotIdentity => (mesh.Room, mesh.Address);
    internal bool FreshSlot => mesh.Room=="" && mesh.Members.Length==0;
    internal bool StoredRestriction=>mesh.Members is [{Allowed:false}] && !mesh.Active;
    internal async Task CreateSample(string name="Вечерняя команда")
    {
        Verify(await MeshCommand("create",alias:"Мира",name:name) is { Established:true,Active:false });
        Verify(advertising==null);
    }
    internal static void CheckRoster()
    {
        var host=new GroupMember { ID="owner", Name="A", Linked=true, Founder=true, Approved=true, Ticket="admin" };
        var peer=new GroupMember { ID="peer", Name="A", Linked=true, Approved=true, Ticket="link", CanRequestVPN=true };
        var hint=new GroupHint {ID="via", Alias="A", Share=true, Via=host.ID, Ticket=host.Ticket};
        var entry=new GroupDirectoryEntry {Handle="opaque", Online=true, CanRequest=true, Ticket=host.Ticket};
        var s=new GroupStatus { Room="room", Self="me", Managed=true, OwnerID=host.ID, DirectoryReady=true,
            Members=[host,peer], Hints=[hint,hint,hint with { ID=peer.ID },hint with { ID="me" }],
            Directory=[entry,entry,entry with { Handle="other", Name="A" },entry with {Handle="old",Ticket="stale"}] };
        var rows=new NetworkRoster(s);
        Verify(rows.Count==6 && rows.People.Length==2 && rows.Hints.Length==1 && rows.Directory.Length==2);
        Verify(entry.Label=="Участник сети" && !entry.ToString().Contains(entry.Handle));
        Verify(NetworkRoster.CanSend(s,"directory-request","opaque","admin",""));
        Verify(!NetworkRoster.CanSend(s,"directory-request","opaque","stale",""));
        Verify(!NetworkRoster.CanSend(s with {DirectoryReady=false},"directory-request","opaque","admin",""));
        Verify(!NetworkRoster.CanSend(s with {Revoked=true},"directory-request","opaque","admin",""));
        var incoming=s with {Directory=[entry with { Incoming=true, Run="chat" }]};
        var outgoing=s with {Directory=[entry with { Outgoing=true, Run="chat" }]};
        Verify(!SameMeshPage(s,incoming,"home") && !SameMeshPage(incoming,outgoing,"home"));
        Verify(NetworkRoster.CanSend(incoming,"directory-accept","opaque","admin","chat"));
        Verify(!NetworkRoster.CanSend(incoming,"directory-accept","opaque","admin","expired"));
        Verify(!NetworkRoster.CanSend(outgoing,"directory-accept","opaque","admin","chat"));
        Verify(NetworkRoster.CanSend(outgoing,"directory-decline","opaque","admin","chat"));
        Verify(NetworkRoster.CanSend(s,"vpn-request","peer","link","") && !peer.Allowed);
        Verify(!NetworkRoster.CanSend(s,"vpn-request","owner","admin",""));
        var request=s with {Members=[host,peer with {VPNRequest="nonce"}]};
        Verify(!SameMeshPage(s,request,"home"));
        Verify(!SameMeshPage(s,s with {Members=[host,peer with {VPNRequested=true}]},"home"));
        Verify(!SameMeshPage(s,s with {Members=[host,peer with {VPNReply="accepted"}]},"home"));
        Verify(!SameMeshPage(s,s with {Members=[host,peer with {Phase="recovering"}]},"home"));
        foreach (var action in new[]{"vpn-accept","vpn-decline"})
        {
            Verify(NetworkRoster.CanSend(request,action,"peer","link","nonce"));
            Verify(!NetworkRoster.CanSend(request,action,"peer","old","nonce"));
            Verify(!NetworkRoster.CanSend(request,action,"peer","link","old"));
            Verify(!NetworkRoster.CanSend(request,action,"owner","admin","nonce"));
            Verify(!NetworkRoster.CanSend(s,action,"peer","link",""));
        }
    }

    internal async Task CheckMembership(bool owner)
    {
        CheckRoster();
        Verify(mesh.Managed && mesh.Admin==owner && mesh.CanInvite==owner && !mesh.Revoked && !mesh.NeedsApproval);
        var other = mesh.Members.Single();
        Verify(other.Approved && other.CanRevoke==owner && other.Founder!=owner);
        Verify(mesh.OwnerID==(owner ? mesh.Self : other.ID));
        Verify(!MayCommand("revoke-member",mesh.Self,""));
        Verify(!MayCommand("revoke-member",other.ID,"outdated-ticket"));
        foreach (var action in new[]{"vpn-on","vpn-off","disconnect","forget"})
        {
            Verify(!MayCommand(action,other.ID,"outdated-ticket") && MayCommand(action,other.ID,other.Ticket));
            Verify(await MeshCommand(action,peer:other.ID,ticket:"outdated-ticket")==null);
        }
        Verify(MayCommand("revoke-member",other.ID,other.Ticket)==owner);
        if (!owner)
        {
            PublishDirectory(true);
            Verify(advertising==null && !Host.ShouldPublish(mesh.Room));
            Verify(await MeshCommand("offer")==null);
            Verify(await MeshCommand("revoke-member",peer:other.ID,ticket:other.Ticket)==null);
        }
        Verify(LinkedSample);
    }
    internal void PublishSample()=>PublishDirectory(true);
    internal Task RequestSample(string peer,RoomSignal ad)=>RequestAccess(peer,ad,"Лев","");
    internal void AcceptSample()
    {
        var request=applications.Single();
        AnswerRequest(request.Key,request.Value.Request,true);
    }
    internal async Task SampleAction(string action)
    {
        var p=mesh.Pending!;
        Verify(await MeshCommand(action,peer:p.Peer,ticket:p.Ticket,session:p.Session) is { Error:"", Active:false,Starting:false });
    }
    internal async Task RevokeSample()
    {
        var m=mesh.Members.Single();
        Verify(m.Allowed);
        Verify(await MeshCommand("vpn-off",peer:m.ID,ticket:m.Ticket) is {Error:"",Members:[{Allowed:false,Linked:true}]});
        Verify(LinkedSample);
    }
}
