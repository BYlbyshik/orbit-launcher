using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Orbit;

// Dispatcher-owned relay for exactly one verified direct call. The phone speaks
// the existing assistant protocol. Its only WebRTC peer is the local PC.
internal sealed class DirectPhoneRelay
{
    readonly Func<TransportState> state;
    readonly Func<string,bool> post;
    readonly Action changed;
    readonly DispatcherTimer watch;
    Connection? active;

    sealed class Connection(MobileVoiceCommand request,string key,Func<bool> permitted,
        Func<bool> videoAllowed,Func<bool> screenAllowed,bool video)
    {
        internal readonly string Key=key;
        internal readonly Guid Device=request.Device, Id=request.Bridge, Call=request.CallId;
        internal readonly bool OfferVideo=request.Video, OfferScreen=request.Screen,
            OfferAudio=request.ScreenAudio, OfferDemand=request.ScreenDemand;
        internal readonly Func<bool> Allowed=permitted, VideoAllowed=videoAllowed, ScreenAllowed=screenAllowed;
        internal readonly TaskCompletionSource<string?> Answer=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Video=video, CanShare=video&&request.Screen;
        internal bool Connected, Viewing, Camera, Screen;
        internal int Projection;
        internal Guid? Source;
        internal long Deadline=Environment.TickCount64+11000;
    }

    internal DirectPhoneRelay(Func<TransportState> state,Func<string,bool> post,Action changed)
    {
        this.state=state;
        this.post=post;
        this.changed=changed;
        watch=new DispatcherTimer(DispatcherPriority.Input) {Interval=TimeSpan.FromMilliseconds(400)};
        watch.Tick+=(_,_)=>Check();
    }

    internal Guid? Device => active is {Connected:true} a ? a.Device : null;
    internal bool CanMove => active==null && Ready(state());
    static bool Ready(TransportState s) => s is {Verified:true,Phase:"connected",Paused:false,PhoneReady:true};
    internal bool CanMute(Guid? device) => active==null ||
        active is {Connected:true} a && device==a.Device && a.Allowed();

    bool Send(Connection a,string kind) => post(JsonSerializer.Serialize(new {
        type=kind,peer=a.Id,camera=a.Camera,viewing=a.Viewing,screen=a.Screen
    }));

    void Close(Connection a,bool notify=true)
    {
        if (active!=a) return;
        active=null;
        watch.Stop();
        a.Answer.TrySetResult(null);
        if (state().Key==a.Key) Send(a,"close");
        if (notify) changed();
    }

    internal void Check(bool notify=true)
    {
        if (active is not { } a) return;
        var current=state();
        if (a.Key!=current.Key || !Ready(current) || !a.Allowed() || Environment.TickCount64>=a.Deadline)
        {
            Close(a,notify);
            return;
        }
        if (a.Video && (!a.VideoAllowed() || !current.Video))
        {
            a.Video=a.CanShare=a.Camera=a.Viewing=a.Screen=false;
            a.Source=null;
            if (!Send(a,"video")) Close(a,notify);
        }
        else if (a.CanShare && !a.ScreenAllowed())
        {
            a.CanShare=a.Screen=false;
            if (!Send(a,"video")) Close(a,notify);
        }
    }

    // Only the reply for this bridge can complete the pending SDP exchange.
    // The browser never supplies names, account IDs or permission decisions.
    internal void Receive(string raw)
    {
        Check();
        if (active is not { } a || raw.Length is <10 or >24576) return;
        try
        {
            using var doc=JsonDocument.Parse(raw,new JsonDocumentOptions{MaxDepth=4});
            var r=doc.RootElement;
            if (r.ValueKind!=JsonValueKind.Object || !r.TryGetProperty("peer",out var id) ||
                id.ValueKind!=JsonValueKind.String || !id.TryGetGuid(out var peer) || peer!=a.Id ||
                !r.TryGetProperty("type",out var type) || type.ValueKind!=JsonValueKind.String) return;
            switch (type.GetString())
            {
                case "closed": Close(a); break;
                case "answer" when !a.Answer.Task.IsCompleted:
                    if (r.TryGetProperty("sdp",out var value) && value.ValueKind==JsonValueKind.String &&
                        MobileVoiceSdp.Valid(value.GetString(),a.OfferVideo,a.OfferScreen,a.OfferAudio,a.OfferDemand))
                        a.Answer.TrySetResult(value.GetString());
                    else Close(a);
                    break;
                case "connected" when a.Answer.Task.IsCompletedSuccessfully && !a.Connected:
                    a.Connected=true;
                    changed();
                    break;
                case "source" when a.Video:
                    if (r.TryGetProperty("live",out var live) && live.ValueKind==JsonValueKind.True)
                        a.Source??=Guid.NewGuid();
                    else
                    {
                        a.Source=null;
                        if (a.Viewing) { a.Viewing=false; Send(a,"video"); }
                    }
                    break;
                case "camera-off": a.Camera=false;break;
                case "screen-off": a.Screen=false;break;
            }
        }
        catch (JsonException) { }
    }

    static MobileVideoSource[]? Sources(Connection a) => !a.Video ? null :
        a.Source is { } id ? [new(id,"Прямая связь",false,"direct")] : [];

    internal async Task<MobileVoiceResult> Handle(MobileVoiceCommand r,Func<bool> allowed,
        Func<bool> videoAllowed,Func<bool> screenAllowed,CancellationToken cancel)
    {
        Check();
        if (cancel.IsCancellationRequested || !allowed()) return new("denied");
        if (r.Device==Guid.Empty || r.CallId==Guid.Empty || r.Bridge==Guid.Empty) return new("invalid");
        if (r.Kind=="voice-open")
        {
            if (active!=null) return new("busy");
            if (!CanMove) return new("unavailable");
            if (r.Video&&!videoAllowed()) return new("video-denied");
            if (r.Screen&&!screenAllowed()) return new("screen-denied");
            if (!MobileVoiceSdp.Valid(r.Sdp,r.Video,r.Screen,r.ScreenAudio,r.ScreenDemand)) return new("invalid");
            var a=active=new Connection(r,state().Key,allowed,videoAllowed,screenAllowed,r.Video&&state().Video);
            watch.Start();
            if (!post(JsonSerializer.Serialize(new {type="open",peer=a.Id,sdp=r.Sdp,address=r.Address,
                video=r.Video,screen=r.Screen,screenAudio=r.ScreenAudio,screenDemand=r.ScreenDemand})))
            {
                Close(a);
                return new("unavailable");
            }
            changed();
            try
            {
                var sdp=await a.Answer.Task.WaitAsync(TimeSpan.FromSeconds(5),cancel);
                Check();
                if (active==a && sdp!=null && !cancel.IsCancellationRequested)
                    return new("voice-answer",sdp,Video:a.Video,CanShareScreen:a.CanShare,VideoSources:Sources(a));
            }
            catch(Exception e) when (e is OperationCanceledException or TimeoutException) { }
            Close(a);
            return new("unavailable");
        }
        if (active is not { } current || current.Id!=r.Bridge || current.Device!=r.Device || current.Call!=r.CallId)
            return new("changed");
        current.Deadline=Environment.TickCount64+11000;
        switch (r.Kind)
        {
            case "voice-close": Close(current);return new("closed");
            case "voice-video":
                if (!current.Connected || !current.Video || !videoAllowed()) return new("video-denied");
                current.Camera=r.Camera;
                current.Viewing=r.Viewing && current.Source!=null && (r.VideoTarget==null||r.VideoTarget==current.Source);
                if (!Send(current,"video")) {Close(current);return new("changed");}
                break;
            case "voice-screen":
                if (r.Projection<=0) return new("invalid");
                if (r.Screen)
                {
                    if (!current.Connected || !current.CanShare || !screenAllowed()) return new("screen-denied");
                    if (r.Projection<=current.Projection) return new("changed");
                    current.Projection=r.Projection;
                }
                else if (r.Projection!=current.Projection) return new("changed");
                current.Screen=r.Screen;
                if (!Send(current,"video")) {Close(current);return new("changed");}
                break;
            case "voice-keep":break;
            default:return new("invalid");
        }
        return new("voice",Connected:current.Connected,Video:current.Video,Camera:current.Camera,
            Viewing:current.Viewing,CanShareScreen:current.CanShare,Screen:current.Screen,VideoSources:Sources(current));
    }
}
