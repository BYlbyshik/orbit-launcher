using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using static Orbit.TransportChecks;

namespace Orbit;

sealed partial class OrbitSession
{
    static async Task CheckPhoneRelayPermissions()
    {
        Step("Direct assistant: explicit grants, one handset, fresh session and projection IDs");
        var state=new TransportState("alpha",true,"connected",false,false,true,true,0,PhoneReady:true);
        var packets=new System.Collections.Generic.List<string>();
        var relay=new DirectPhoneRelay(()=>state,packet=>{packets.Add(packet);return true;},()=>{});
        Guid device=Guid.NewGuid(), bridge=Guid.NewGuid(), call=Guid.NewGuid(), other=Guid.NewGuid();
        bool audio=false, video=false, screen=false;
        const string sdp="v=0\r\na=fingerprint:sha-256 fixture-only-1234567890123456789012345678901234567890\r\n"+
            "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n";
        var open=new MobileVoiceCommand("voice-open",device,call,bridge,sdp,"127.0.0.1",true,false,false,true,0);
        var keep=open with {Kind="voice-keep",Screen=false};
        Task<MobileVoiceResult> Send(MobileVoiceCommand message) =>
            relay.Handle(message,()=>audio,()=>video,()=>screen,default);
        void Signal(string type,Guid peer,bool live=true) =>
            relay.Receive(System.Text.Json.JsonSerializer.Serialize(new{peer,type,sdp,live}));
        Verify((await Send(open)).State=="denied");
        audio=true;
        Verify((await Send(open)).State=="video-denied");
        video=true;
        Verify((await Send(open)).State=="screen-denied");
        screen=true;
        Verify(packets.Count==0 && relay.CanMove);
        var pending=Send(open);
        Verify(!pending.IsCompleted&&!relay.CanMove);
        Signal("connected",bridge);
        Signal("answer",other);
        Verify(!pending.IsCompleted && relay.Device==null);
        Verify((await Send(open with {Device=other})).State=="busy");
        Signal("answer",bridge);
        Verify(await pending is {State:"voice-answer",Video:true,CanShareScreen:true});
        Signal("connected",bridge);
        Verify(relay.Device==device && relay.CanMute(device) && !relay.CanMute(other));
        Verify((await Send(keep with {Device=other})).State=="changed");
        Verify((await Send(keep with {Bridge=other})).State=="changed");
        Verify((await Send(keep with {CallId=other})).State=="changed");
        Signal("source",bridge);
        var available=await Send(keep);
        Verify(available.VideoSources?.Length==1);
        var target=available.VideoSources![0].Id;
        var view=keep with {Kind="voice-video",Viewing=true,VideoTarget=target,Camera=true};
        Verify(await Send(view) is {Camera:true,Viewing:true});
        Signal("source",bridge,false);
        Signal("source",bridge);
        Verify(await Send(view) is {Viewing:false});
        var demo=keep with {Kind="voice-screen",Screen=true,Projection=5};
        Verify((await Send(demo)).Screen);
        Verify((await Send(demo)).State=="changed");
        Verify((await Send(demo with {Screen=false,Projection=4})).State=="changed");
        screen=false;
        relay.Check();
        Verify(await Send(keep) is {Screen:false,Camera:true,CanShareScreen:false,Connected:true});
        video=false;
        relay.Check();
        Verify(await Send(keep) is {Screen:false,Camera:false,Viewing:false,Video:false,Connected:true,VideoSources:null});
        Verify((await Send(view)).State=="video-denied");
        audio=false;
        relay.Check();
        Verify(relay.Device==null && packets[^1].Contains("\"close\""));
        Signal("connected",bridge);
        Verify(relay.Device==null);
        audio=video=screen=true;
        pending=Send(open with {Bridge=other});
        state=state with {Key="replacement"};
        relay.Check();
        Signal("answer",other);
        Verify((await pending).State=="unavailable" && relay.Device==null);
        state=state with {PhoneReady=false};
        Verify(!relay.CanMove && (await Send(open)).State=="unavailable");
        var phone=new MobileDevice(device,"Test",DateTimeOffset.UtcNow,false,CanControlCalls:true);
        var request=new MobileCallCommand("call-status",call,null,false);
        var snap=new MobileCallInfo(call,"connected","Direct",CanMoveAudio:true,Direct:true);
        Verify(!snap.ForPhone(phone,request).CanMoveAudio);
        Verify(snap.ForPhone(phone with {CanUseCallAudio=true},request).CanMoveAudio);
    }

    internal static async Task CheckDirectControls(TransportWindow window, CoreWebView2 browser)
    {
        await CheckPhoneRelayPermissions();
        static async Task Wait(Func<bool> done)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed.TotalSeconds > 7) throw new TimeoutException();
                await Task.Delay(35);
            }
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Step("Bind the real widget, island, launcher entry and assistant to one direct call");
        using var owner = new OrbitSession(Application.Current, preview: false, networkPreview: true);
        owner.settings.CallNotifications = false;
        owner.transportWindow = window;
        window.Changed += owner.DirectLinkChanged;
        var panel = new StackPanel();
        var host = new Window
        {
            Width = 480, Height = 510, WindowStyle = WindowStyle.None, ShowActivated = false,
            ShowInTaskbar = false, IsHitTestVisible = false, Opacity = 0, Content = panel
        };
        try
        {
            owner.DirectLinkChanged();
            var widget = (DockPanel)owner.CallControls();
            var actions = (StackPanel)widget.Children[0];
            var answer = (Button)actions.Children[0];
            var mic = (Button)actions.Children[1];
            var end = (Button)actions.Children[2];
            var island = (DockPanel)owner.IslandChatPage(() => { });
            var strip = (DockPanel)((Border)island.Children[0]).Child;
            var cloud = (StackPanel)strip.Children[0];
            panel.Children.Add(widget);
            panel.Children.Add(island);
            panel.Children.Add(owner.SystemActionsBar());
            Native.MakeOverlayClickThrough(new WindowInteropHelper(host).EnsureHandle());
            host.Show();
            host.UpdateLayout();
            await Wait(() => widget.IsLoaded && strip.IsVisible);
            await browser.ExecuteScriptAsync("window.__testView('fixture-commands');window.__testInvite('f')");
            await Wait(() => owner.DirectState.Ringing && answer.IsVisible);
            var first = owner.MobileCallSnapshot()!;
            var key = owner.DirectState.Key;
            Verify(first is { Direct: true, Phase: "ringing", Id: not null, CanMute: false });
            Verify(owner.chatEntry?.Badge.Text == "●" && cloud.Children[0].IsVisible && !mic.IsVisible);
            Step("Reject delayed pointer release and phone commands after a replacement call");
            widget.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
            await browser.ExecuteScriptAsync("window.__ended('f');window.__testInvite('1')");
            await Wait(() => owner.DirectState.Ringing && owner.DirectState.Key != key);
            Click(end);
            widget.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Verify(!owner.TryDirectControl(key, "decline"));
            Verify(owner.ControlDirectFromPhone(new("call-decline", first.Id!.Value, null, false)).State == "changed");
            await Task.Delay(150);
            Verify(owner.DirectState.Ringing && owner.directCallId != first.Id);
            Click((Button)cloud.Children[2]);
            await Wait(() => !owner.DirectState.HasCall && !end.IsVisible);
            Step("Change the microphone on the assistant and widget, reject stale revisions");
            await browser.ExecuteScriptAsync("""
                window.__testInvite('2');
                document.getElementById('orbitCall').dataset.state='connected';
                document.getElementById('callTools').hidden=false;
                {const mic=document.getElementById('callMic');
                mic.disabled=mic.hidden=false;
                mic.setAttribute('aria-pressed','true');
                mic.onclick=()=>mic.setAttribute('aria-pressed',String(mic.getAttribute('aria-pressed')!=='true'));}
                """);
            await Wait(() => owner.DirectState.Phase == "connected" && mic.IsVisible);
            var live = owner.MobileCallSnapshot()!;
            Verify(live is { Direct: true, CanMute: true, Muted: false, AudioRevision: not null });
            Guid id = live.Id!.Value;
            Verify(owner.ControlDirectFromPhone(new("call-mute", id, null, true)).State == "changed");
            Verify(owner.ControlDirectFromPhone(new("call-mute", id, null, true, live.AudioRevision)).State == "accepted");
            await Wait(() => owner.DirectState.Muted);
            Verify(owner.ControlDirectFromPhone(new("call-mute", id, null, false, live.AudioRevision)).State == "changed");
            Verify(Equals(((Button)cloud.Children[1]).ToolTip, "Включить микрофон"));
            Click(mic);
            await Wait(() => !owner.DirectState.Muted);
            Click(end);
            await Wait(() => !owner.DirectState.HasCall && !cloud.Children[2].IsVisible);
            Verify(owner.chatEntry?.Badge.Text == "" && owner.DirectState.Verified);
            Verify(await browser.ExecuteScriptAsync("window.__captured===0 && window.__smokeErrors===0") == "true");
        }
        finally
        {
            window.Changed -= owner.DirectLinkChanged;
            owner.transportWindow = null;
            host.Close();
        }
    }
}
