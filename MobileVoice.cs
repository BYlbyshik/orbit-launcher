using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Orbit;

sealed record MobileVoiceCommand(string Kind, Guid Device, Guid CallId, Guid Bridge, string? Sdp, string Address,
    bool Video, bool Camera, bool Viewing, bool Screen, int Projection, Dictionary<string, int>? Volumes = null, bool ScreenAudio = false, bool ScreenDemand = false,
    Guid? VideoTarget = null);
sealed record MobileVoiceResult(string State, string? Sdp = null, bool Connected = false,
    bool Video = false, bool Camera = false, bool Viewing = false, bool CanShareScreen = false, bool Screen = false,
    MobileVideoSource[]? VideoSources = null);

// An opaque selection is valid for just one uninterrupted stream in one phone bridge.
sealed record MobileVideoSource(Guid Id, string Name, bool Screen,
    [property: System.Text.Json.Serialization.JsonIgnore] string Peer);

sealed partial class MobileHost
{
    readonly Func<MobileHost, MobileVoiceCommand, Func<bool>, Func<bool>, Func<bool>, CancellationToken, Task<MobileVoiceResult>>? dispatchVoice;
    readonly Dictionary<Guid, ChatRequestBudget> voiceBudgets = new();

    internal void SetCallScreenPermission(Guid id, bool allowed)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id && entry.Device.CanShareCallScreen != allowed)) return;
            SaveDevices(devices.Select(entry => entry.Device.Id == id
                ? entry with { Device = entry.Device with { CanShareCallScreen = allowed } } : entry).ToArray());
        }
        Changed?.Invoke();
    }

    internal void SetVideoPermission(Guid id, bool allowed)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id && entry.Device.CanUseCallVideo != allowed)) return;
            SaveDevices(devices.Select(entry => entry.Device.Id == id
                ? entry with { Device = entry.Device with { CanUseCallVideo = allowed } } : entry).ToArray());
        }
        Changed?.Invoke();
    }

    internal void SetVoicePermission(Guid id, bool allowed)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id && entry.Device.CanUseCallAudio != allowed)) return;
            SaveDevices(devices.Select(entry => entry.Device.Id == id
                ? entry with { Device = entry.Device with { CanUseCallAudio = allowed } } : entry).ToArray());
        }
        Changed?.Invoke();
    }

    async Task<Reply> HandleVoice(Command command, string digest, string? source, CancellationToken token)
    {
        bool Permitted(bool video, bool screen = false)
        {
            lock (gate)
                return !closed && devices.Any(entry => entry.Device.Id == command.Device &&
                    entry.Device.CanControlCalls && entry.Device.CanUseCallAudio &&
                    (!video || entry.Device.CanUseCallVideo) && (!screen || entry.Device.CanShareCallScreen) &&
                    MatchesSecret(entry.KeyHash, digest));
        }

        if (!Permitted(false)) return new Reply("denied");
        if (dispatchVoice is null || source is null) return new Reply("unavailable");
        if (command.CallId == Guid.Empty || command.Bridge == Guid.Empty) return new Reply("invalid");
        if (command.Kind == "voice-open")
        {
            if (command.Video && !Permitted(true)) return new Reply("video-denied");
            if (command.Screen && (!command.Video || !Permitted(true, true))) return new Reply("screen-denied");
            if (!MobileVoiceSdp.Valid(command.Sdp, command.Video, command.Screen, command.ScreenAudio, command.ScreenDemand)) return new Reply("invalid");
            lock (gate)
            {
                if (!voiceBudgets.TryGetValue(command.Device, out var budget))
                    voiceBudgets[command.Device] = budget = new ChatRequestBudget(4, 15000);
                if (!budget.TryTake()) return new Reply("busy");
            }
        }

        var volumes = command.VoiceVolumes;
        if (volumes is not null && (volumes.Count >= LocalMessenger.GroupMemberLimit ||
            volumes.Any(item => item.Key.Length != 64 || !item.Key.All(Uri.IsHexDigit) || item.Value is < 0 or > 200)))
            return new Reply("invalid");

        var request = new MobileVoiceCommand(command.Kind!, command.Device, command.CallId, command.Bridge, command.Sdp,
            source, command.Video, command.Camera, command.Viewing, command.Screen, command.Projection, volumes, command.ScreenAudio, command.ScreenDemand, command.VideoTarget);
        var result = await dispatchVoice(this, request, () => Permitted(false), () => Permitted(true),
            () => Permitted(true, true), token).ConfigureAwait(false);
        return Permitted(false) ? new Reply(result.State, Sdp: result.Sdp, VoiceConnected: result.Connected,
            CanUseCallVideo: result.Video, Camera: result.Camera, Viewing: result.Viewing,
            CanShareCallScreen: result.CanShareScreen, Screen: result.Screen,
            VideoSources: result.VideoSources != null && Permitted(true) ? result.VideoSources : null) : new Reply("denied");
    }
}

static class MobileVoiceSdp
{
    internal static bool Valid(string? sdp, bool video = false, bool screen = false, bool screenAudio = false, bool screenDemand = false)
    {
        if (sdp is not { Length: >= 100 and <= 12000 } || !sdp.StartsWith("v=0\r\n", StringComparison.Ordinal))
            return false;
        var sections = sdp.Split("\r\nm=", StringSplitOptions.None);
        var withoutBreaks = sdp.Replace("\r\n", "", StringComparison.Ordinal);
        int trackSections = screenAudio ? 5 : screen ? 4 : video ? 3 : 2;
        return (!(screenAudio || screenDemand) || screen) && (!screen || video) &&
            sections.Length == trackSections + (screenDemand ? 1 : 0) &&
            sections[1].StartsWith("audio ", StringComparison.Ordinal) &&
            (!video || sections[2].StartsWith("video ", StringComparison.Ordinal)) &&
            (!screen || sections[3].StartsWith("video ", StringComparison.Ordinal)) &&
            (!screenAudio || sections[4].StartsWith("audio ", StringComparison.Ordinal)) &&
            (!screenDemand || sections[trackSections].StartsWith("application ", StringComparison.Ordinal)) &&
            sdp.Contains("\r\na=fingerprint:", StringComparison.Ordinal) &&
            !withoutBreaks.Contains('\n') && !withoutBreaks.Contains('\r');
    }
}

sealed partial class OrbitSession
{
    internal async Task<MobileVoiceResult> DispatchMobileVoice(MobileHost host, MobileVoiceCommand request,
        Func<bool> permitted, Func<bool> videoPermitted, Func<bool> screenPermitted, CancellationToken token)
    {
        if (app.Dispatcher.HasShutdownStarted) return new("unavailable");
        bool Available() => !exiting && ReferenceEquals(mobileHost, host) && permitted();
        return await app.Dispatcher.InvokeAsync(async () =>
        {
            if (token.IsCancellationRequested || !Available()) return new MobileVoiceResult("denied");
            if (localCall is null && transportWindow is { } window && directCallId!=Guid.Empty &&
                request.CallId==directCallId && window.State.HasCall)
            {
                bool SameCall() => Available() && localCall is null && transportWindow==window &&
                    directCallId==request.CallId && window.State.HasCall;
                return await window.Phone.Handle(request, SameCall, videoPermitted, screenPermitted, token);
            }
            if (localCall is not { } current || current.SessionId != request.CallId) return new MobileVoiceResult("changed");
            return await current.HandleMobileVoice(request, Available, videoPermitted, screenPermitted, token);
        }, DispatcherPriority.Input, token).Task.Unwrap().ConfigureAwait(false);
    }
}

sealed partial class LocalCall
{
    sealed class PhoneVoice(Guid device, Guid bridge, Func<bool> permitted, Func<bool> videoPermitted,
        Func<bool> screenPermitted, bool video, bool screen, bool screenAudio, bool screenDemand)
    {
        internal readonly Guid Device = device, Id = bridge;
        internal readonly Func<bool> Permitted = permitted, VideoPermitted = videoPermitted, ScreenPermitted = screenPermitted;
        internal readonly bool NegotiatedVideo = video, NegotiatedScreen = screen, NegotiatedScreenAudio = screenAudio,
            NegotiatedScreenDemand = screenDemand;
        internal bool Video = video, CanShareScreen = screen, Camera, Viewing, Screen;
        internal int Projection;
        internal readonly TaskCompletionSource<string?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long Deadline = Environment.TickCount64 + 11000;
        internal bool Connected;
        internal MobileVideoSource[] Sources = Array.Empty<MobileVideoSource>();
        internal MobileVideoSource? Target;
        internal Dictionary<string, int> Volumes = new(StringComparer.Ordinal);
    }

    PhoneVoice? phoneVoice;
    // A round trip PC → phone → PC must invalidate the first PC's pending unmute.
    internal Guid AudioRevision { get; private set; } = Guid.NewGuid();
    internal bool CanMoveAudio => CallPhase == "connected" && browser?.IsReady == true;
    internal bool PhoneAudio => phoneVoice?.Connected == true;
    internal Guid? PhoneAudioDevice => phoneVoice is { Connected: true } bridge ? bridge.Device : null;
    // Sampling is leased by the visible assistant sheet, independently of the
    // desktop overlay. The existing call tick releases it after two missed polls.
    int phoneSpeakerRevision;
    long phoneSpeakerUntil;
    Func<bool>? phoneSpeakerPermitted;
    Link? phoneSpeakerPeer;
    bool phoneSpeaking;

    internal void WatchPhoneSpeaker(Func<bool> permitted)
    {
        if (ended || browser?.IsReady != true) return;
        long now = Environment.TickCount64;
        bool start = phoneSpeakerPermitted is null || now >= phoneSpeakerUntil;
        phoneSpeakerPermitted = permitted;
        phoneSpeakerUntil = now + 2700;
        if (!start) return;
        phoneSpeakerPeer = null;
        phoneSpeaking = false;
        browser.Post(new { type = "voice-monitor", enabled = true, revision = ++phoneSpeakerRevision });
    }

    void StopPhoneSpeaker()
    {
        if (phoneSpeakerPermitted is null) return;
        phoneSpeakerPermitted = null;
        phoneSpeakerPeer = null;
        phoneSpeaking = false;
        if (!ended) browser?.Post(new { type = "voice-monitor", enabled = false, revision = phoneSpeakerRevision });
    }

    void ReceivePhoneSpeaker(CallBrowserEvent message)
    {
        if (phoneSpeakerPermitted is null || message.Revision != phoneSpeakerRevision ||
            Environment.TickCount64 >= phoneSpeakerUntil) return;
        phoneSpeakerPeer = message.Peer is { } id && links.TryGetValue(id, out var link) &&
            link.Phase == Phase.Connected && link.Generation == message.Generation ? link : null;
        phoneSpeaking = message.Peer is null && message.LocalSpeaking && !message.LocalMuted && !MicMuted;
    }

    internal string? PhoneSpeaker
    {
        get
        {
            if (!HasMedia) return null;
            bool watching = phoneSpeakerPermitted is not null;
            if (watching && Environment.TickCount64 >= phoneSpeakerUntil) return null;
            var peer = watching ? phoneSpeakerPeer : speakingPeer;
            if (peer is null)
            {
                if (MicMuted || watching && !phoneSpeaking) return null;
                return watching ? messenger.Profile.Name : CurrentSpeaker;
            }
            return peer.Phase == Phase.Connected && links.GetValueOrDefault(peer.Peer.Id) == peer &&
                !messenger.IsBlocked(peer.Peer.Id) ? peer.Peer.DisplayName : null;
        }
    }

    internal MobileCallParticipant[] PhoneParticipants() => links.Values
        .Select(link => new MobileCallParticipant(link.Peer.Id, link.Peer.DisplayName)).ToArray();

    internal async Task<MobileVoiceResult> HandleMobileVoice(MobileVoiceCommand request, Func<bool> permitted,
        Func<bool> videoPermitted, Func<bool> screenPermitted, CancellationToken token)
    {
        CheckMobileVoice();
        if (request.Kind != "voice-open")
        {
            if (phoneVoice is not { } current || current.Device != request.Device || current.Id != request.Bridge)
                return new("changed");
            if (request.Kind == "voice-close") { CloseMobileVoice(); return new("closed"); }
            current.Deadline = Environment.TickCount64 + 11000;
            if (request.Kind == "voice-keep" && request.Volumes is { } volumes &&
                (current.Volumes.Count != volumes.Count || volumes.Any(item =>
                    !current.Volumes.TryGetValue(item.Key, out int level) || level != item.Value)))
            {
                current.Volumes = volumes;
                browser?.Post(new { type = "voice-bridge-volumes", peer = current.Id, volumes });
            }
            if (request.Kind == "voice-video")
            {
                if (!current.Connected || !current.Video || !current.VideoPermitted()) return new("video-denied");
                var target = request.VideoTarget is { } sourceId
                    ? current.Sources.FirstOrDefault(source => source.Id == sourceId) : null;
                // Older phones follow the desktop. An expired explicit choice must never use this fallback.
                bool watch = request.Viewing && (request.VideoTarget is null || target != null);
                SetMobileVideo(current, request.Camera, watch, current.Screen, target);
            }
            else if (request.Kind == "voice-screen")
            {
                if (request.Projection <= 0) return new("invalid");
                if (request.Screen)
                {
                    if (!current.Connected || !current.CanShareScreen || !current.ScreenPermitted()) return new("screen-denied");
                    if (request.Projection <= current.Projection) return new("changed");
                    current.Projection = request.Projection;
                }
                else if (request.Projection != current.Projection) return new("changed");
                SetMobileVideo(current, current.Camera, current.Viewing, request.Screen);
            }
            return new("voice", Connected: current.Connected, Video: current.Video, Camera: current.Camera, Viewing: current.Viewing,
                CanShareScreen: current.CanShareScreen, Screen: current.Screen,
                VideoSources: current.Video && current.VideoPermitted() ? current.Sources : null);
        }
        if (!CanMoveAudio || browser is null) return new("unavailable");
        if (phoneVoice is not null) return new("busy");

        if (request.Video && !videoPermitted()) return new("video-denied");
        if (request.Screen && !screenPermitted()) return new("screen-denied");
        var bridge = new PhoneVoice(request.Device, request.Bridge, permitted, videoPermitted, screenPermitted, request.Video, request.Screen, request.ScreenAudio, request.ScreenDemand);
        if (request.Volumes is not null) bridge.Volumes = request.Volumes;
        phoneVoice = bridge;
        browser.Post(new { type = "voice-bridge-open", peer = bridge.Id, sdp = request.Sdp, address = request.Address,
            video = bridge.NegotiatedVideo, screen = bridge.NegotiatedScreen, screenAudio = bridge.NegotiatedScreenAudio,
            screenDemand = bridge.NegotiatedScreenDemand, volumes = bridge.Volumes });
        try
        {
            var answer = await bridge.Answer.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            if (answer is not null && ReferenceEquals(phoneVoice, bridge) && permitted())
                return new("voice-answer", answer, Video: bridge.Video, CanShareScreen: bridge.CanShareScreen,
                    VideoSources: bridge.Video && videoPermitted() ? bridge.Sources : null);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { }
        if (ReferenceEquals(phoneVoice, bridge)) CloseMobileVoice();
        return new("unavailable");
    }

    bool HandleMobileVoiceEvent(CallBrowserEvent message)
    {
        if (message.Type is not ("voice-bridge-answer" or "voice-bridge-connected" or "voice-bridge-closed" or "voice-bridge-camera-off" or "voice-bridge-screen-off" or "voice-bridge-sources")) return false;
        if (phoneVoice is not { } current || !Guid.TryParse(message.Peer, out var id) || id != current.Id) return true;
        if (!current.Permitted() || message.Type == "voice-bridge-closed") CloseMobileVoice();
        else if (message.Type == "voice-bridge-sources")
        {
            if (!current.Video || !current.VideoPermitted()) return true;
            var available = new List<MobileVideoSource>();
            foreach (var member in message.Peers)
            {
                if (!links.TryGetValue(member.Id, out var link)) continue;
                void Add(bool screen)
                {
                    var previous = current.Sources.FirstOrDefault(source => source.Peer == member.Id && source.Screen == screen);
                    available.Add(new(previous?.Id ?? Guid.NewGuid(), link.Peer.DisplayName, screen, member.Id));
                }
                if (member.Screen) Add(true);
                if (member.Camera) Add(false);
            }
            current.Sources = available.ToArray();
            if (current.Target is { } target && !available.Any(source => source.Id == target.Id))
                SetMobileVideo(current, current.Camera, false, current.Screen);
        }
        else if (message.Type == "voice-bridge-answer")
            current.Answer.TrySetResult(MobileVoiceSdp.Valid(message.Sdp, current.NegotiatedVideo,
                current.NegotiatedScreen, current.NegotiatedScreenAudio, current.NegotiatedScreenDemand) ? message.Sdp : null);
        else if (message.Type == "voice-bridge-camera-off") SetMobileVideo(current, false, current.Viewing, current.Screen);
        else if (message.Type == "voice-bridge-screen-off") SetMobileVideo(current, current.Camera, current.Viewing, false);
        else if (!current.Connected)
        {
            current.Connected = true;
            StopPhoneSpeaker();
            AudioRevision = Guid.NewGuid();
            if (speakingPeer is null) SetSpeaker();
            DockChanged?.Invoke();
        }
        return true;
    }

    void SetMobileVideo(PhoneVoice current, bool camera, bool viewing, bool screen) =>
        SetMobileVideo(current, camera, viewing, screen, current.Target);

    void SetMobileVideo(PhoneVoice current, bool camera, bool viewing, bool screen, MobileVideoSource? target)
    {
        if (!viewing) target = null;
        if (current.Camera == camera && current.Viewing == viewing && current.Screen == screen && current.Target == target) return;
        current.Target = target;
        current.Camera = camera;
        current.Viewing = viewing;
        current.Screen = screen;
        browser?.Post(new { type = "voice-bridge-video", peer = current.Id, camera, viewing, screen,
            viewPeer = target?.Peer, viewScreen = target?.Screen == true });
    }

    void CheckMobileVoice()
    {
        if (phoneSpeakerPermitted is { } allowed && (Environment.TickCount64 >= phoneSpeakerUntil ||
            CallPhase != "connected" || !allowed())) StopPhoneSpeaker();
        if (phoneVoice is not { } current) return;
        if (!current.Permitted() || Environment.TickCount64 >= current.Deadline) CloseMobileVoice();
        else if (current.Video && !current.VideoPermitted())
        {
            current.Video = current.CanShareScreen = false;
            current.Sources = Array.Empty<MobileVideoSource>();
            SetMobileVideo(current, false, false, false);
        }
        else if (current.CanShareScreen && !current.ScreenPermitted())
        {
            current.CanShareScreen = false;
            SetMobileVideo(current, current.Camera, current.Viewing, false);
        }
    }

    void CloseMobileVoice()
    {
        if (phoneVoice is not { } current) return;
        phoneVoice = null;
        if (current.Connected)
        {
            StopPhoneSpeaker();
            AudioRevision = Guid.NewGuid();
            if (speakingPeer is null) SetSpeaker();
            DockChanged?.Invoke();
        }
        current.Answer.TrySetResult(null);
        if (!ended) browser?.Post(new { type = "voice-bridge-close", peer = current.Id });
    }
}
