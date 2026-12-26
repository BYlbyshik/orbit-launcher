using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class MobileHost
{
    // Use the emulator's paired identity and a second in-memory assistant. Both
    // go through the real request filter, UI dispatcher and response filter.
    internal async Task CheckInputOwner(Guid owner, Guid call, Guid previous, Guid current, CancellationToken token)
    {
        SavedDevice first;
        lock (gate) first = devices.Single(item => item.Device.Id == owner);
        Task<Reply> Send(SavedDevice from, string kind, Guid? revision, bool mute = false) =>
            HandleCall(new Command(1, kind, from.Device.Id, null, null, null, default, Guid.NewGuid(),
                CallId: call, Muted: mute, AudioRevision: revision), from.KeyHash, token);

        var status = await Send(first, "call-status", null);
        if (previous == current || status.Call is not { CanMute: true, PhoneAudio: true } ||
            status.Call.AudioRevision != current || (await Send(first, "call-mute", previous)).State != "changed")
            throw new Exception("Stale microphone revision accepted or owner not recognized");

        foreach (bool transfer in new[] { false, true })
        {
            var device = new MobileDevice(Guid.NewGuid(), "Second assistant", DateTimeOffset.UtcNow, false,
                CanControlCalls: true, CanUseCallAudio: transfer);
            var second = new SavedDevice(device, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
            lock (gate) devices = devices.Append(second).ToArray();
            try
            {
                static bool Restricted(Reply result) => result.Call is { PhoneAudio: true, CanMute: false,
                    AudioRevision: null, AudioDevice: null, Participants: null, Speaker: null };
                if (!Restricted(await Send(second, "call-status", current)))
                    throw new Exception("Another assistant saw microphone controls or private audio state");
                // Even a current revision, an old PC action and a legacy request must fail.
                foreach (var revision in new Guid?[] { current, previous, null })
                {
                    var attempt = await Send(second, "call-mute", revision);
                    if (attempt.State != "changed" || !Restricted(attempt))
                        throw new Exception("Another assistant could unmute the active phone");
                }
                if ((await Send(second, "call-mute", current, mute: true)).State != "changed")
                    throw new Exception("Another assistant could mute the active phone");
            }
            finally
            {
                lock (gate)
                {
                    devices = devices.Where(item => item.Device.Id != device.Id).ToArray();
                    ClearCallRequests(device.Id);
                }
            }
            if ((await Send(second, "call-mute", current)).State != "denied")
                throw new Exception("Removed assistant retained call access");
        }
    }
}

// Local-only, temporary profile. Android confirms the invitation before any media can move.
sealed partial class LocalCall
{
    internal Task<string> Probe(string js) => browser!.View.CoreWebView2.ExecuteScriptAsync(js);

    internal async Task CheckViewer(MobileHost phone, LocalCall screen, LocalCall camera, CancellationToken token)
    {
        static void Mark(string name, string text = "ok") => File.WriteAllText(name, text);
        async Task Await(Func<bool> ready, string checkpoint)
        {
            Mark("stage", checkpoint);
            while (!ready())
            {
                if (ended || File.Exists("cancel")) throw new Exception("Aborted at " + checkpoint);
                await Task.Delay(120, token);
            }
        }
        async Task CheckMedia(string expression)
        {
            for (int i = 0; i < 100; i++)
            {
                if (await Probe("Boolean(" + expression + ")") == "true") return;
                await Task.Delay(100, token);
            }
            throw new Exception("Video routing: " + expression + " " + await Probe(
                "({watch:phoneVoice.current?.viewing,demo:!!phoneVoice.current?.demoStream,kind:phoneVoice.current?.returnSender?.track?.kind,viewer:phoneVoice.screenViewer?.name})"));
        }
        phone.UpdateAppearance(MobileAppearance.Default.WithTheme(GameConsoleTheme.Violet), null);
        var code = phone.NewInvitation();
        int split = code.IndexOf(':') + 1;
        var config = JsonNode.Parse(Convert.FromBase64String(code[split..]))!;
        config["host"] = "10.0.2.2";
        Mark("invite-code", code[..split] + Convert.ToBase64String(Encoding.UTF8.GetBytes(config.ToJsonString())));
        await Await(() => phone.Pending != null, "pairing");
        var pending = phone.Pending!;
        Mark("comparison", pending.Comparison);
        await Await(() => File.Exists("approve"), "comparison");
        bool relay = File.Exists("phone-relay");
        if (!phone.Approve(pending.Id, allowLaunch: false, allowCalls: true, allowCallAudio: true, allowCallVideo: true,
            allowCallScreen: relay))
            throw new Exception("Pairing failed");
        await Await(() => phone.PhoneOnline(pending.Id), "phone online");
        // Even with the PC preview hidden, the mobile viewer can request this one screen.
        await Probe("for (const p of peers.values()) p.receivingScreen = false; refreshStage()");
        await screen.Probe("window.checkViewerSource(true,true)");
        await camera.Probe("window.checkViewerSource(false,true)");
        var pcRevision = AudioRevision;
        bool pcMuted = MicMuted;
        SetCallMicMuted(!pcMuted);
        await Await(() => MicMuted != pcMuted, "desktop microphone control");
        SetCallMicMuted(pcMuted);
        await Await(() => MicMuted == pcMuted, "restore desktop microphone");
        Mark("paired");
        await Await(() => PhoneAudio && phoneVoice?.Sources.Length == 2, "phone audio and both sources");
        var bridge = phoneVoice!;
        var share = bridge.Sources.Single(entry => entry.Screen);
        var cam = bridge.Sources.Single(entry => !entry.Screen);
        if (share.Name != "Мира" || cam.Name != "Никита" || bridge.Viewing || bridge.Camera)
            throw new Exception("Unexpected initial video choice");
        await CheckMedia("!phoneVoice.current.returnTrack && !phoneVoice.current.demoStream && !phoneVoice.screenViewer");
        var firstInput = AudioRevision;
        await phone.CheckInputOwner(bridge.Device, SessionId, pcRevision, firstInput, token);
        await CheckMedia("phoneVoice.current.active && muted");
        Console.WriteLine("Assistant input: owner verified, foreign, stale and legacy commands blocked on the phone.");
        int before = await InboundAudioForTest();
        async Task MinimizeHost()
        {
            var callHandle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (window.ShowActivated || window.ShowInTaskbar || window.Opacity != 0 || callHandle == 0)
                throw new Exception("Test requires a hidden and non-activating call window.");
            if (window.WindowState != System.Windows.WindowState.Minimized)
                ShowFixtureWithoutFocus(callHandle, 7); // SW_SHOWMINNOACTIVE
            await CheckMedia("!windowVisible && !callVisible() && [...peers.values()].every(p => !JSON.parse(p.publishedMedia).receivingCamera)");
            if (window.WindowState != System.Windows.WindowState.Minimized) throw new Exception("Expected a minimized host.");
        }

        bool checkSpeaker = File.Exists("speaker-test");
        if (checkSpeaker)
        {
            // Isolate one synthetic RTP source and let the actual WebView meter
            // detect it. The desktop overlay and visible call UI are both off.
            await Probe("prefs.overlay = false; hideVoiceOverlay(); syncVoiceMeter()");
            await MinimizeHost();
            camera.SetCallMicMuted(true);
            screen.SetCallMicMuted(false);
            await CheckMedia("phoneSpeakerRevision > 0 && voiceTimer !== undefined && !lastOverlay");
            await Await(() => camera.MicMuted && !screen.MicMuted && PhoneSpeaker == "Мира" &&
                CurrentSpeaker == null, "one active voice with overlay disabled");
            Mark("speaker-active");
            await Await(() => File.Exists("speaker-seen"), "assistant shows the current speaker");
            screen.SetCallMicMuted(true);
            await Await(() => screen.MicMuted && PhoneSpeaker == null, "speaker clears on remote mute");
            Mark("speaker-cleared");
        }
        Mark("sources");
        await Await(() => File.Exists("unmuted-phone") && !MicMuted, "unmute phone with current input revision");
        await CheckMedia("phoneVoice.current.active && !muted");
        if (checkSpeaker)
        {
            screen.SetCallMicMuted(false);
            camera.SetCallMicMuted(false);
        }
        Mark("input-on");
        if (File.Exists("restart-app"))
        {
            long since = Environment.TickCount64;
            await Await(() => !PhoneAudio && MicMuted, "ungraceful exit returns audio to muted PC");
            long elapsed = Environment.TickCount64 - since;
            await CheckMedia("!phoneVoice.current && muted");
            if (ConnectedForTest != 2 || phoneVoice != null) throw new Exception("Abandoned phone still owns audio");
            Mark("returned-muted");
            await Await(() => PhoneAudio && MicMuted && phoneVoice?.Device == bridge.Device &&
                phoneVoice.Id != bridge.Id, "same device, new bridge");
            await CheckMedia("phoneVoice.current.active && muted && !phoneVoice.current.camera && !phoneVoice.current.viewing");
            await phone.CheckInputOwner(bridge.Device, SessionId, firstInput, AudioRevision, token);
            Mark("moved-back");
            await Await(() => !PhoneAudio && MicMuted, "muted on second return");
            int restored = await InboundAudioForTest();
            if (restored <= before || new[] { this, screen, camera }.Any(p => p.ConnectedForTest != 2))
                throw new Exception("Call lost during Android restart");
            Console.WriteLine($"Android restart: paired app lost during live microphone, muted PC, same device rejoined, fresh bridge and no video. Audio {before} -> {restored}, {elapsed}ms from first unmute to muted PC.");
            return;
        }
        await Await(() => File.Exists("muted-phone") && MicMuted, "mute phone with current input revision");
        await CheckMedia("phoneVoice.current.active && muted");
        browser!.Post(new { type = "set-mute", input = "pc", muted = false });
        await Task.Delay(350, token);
        if (!MicMuted) throw new Exception("Stale PC command unmuted the phone");
        await CheckMedia("phoneVoice.current.active && muted");
        await MinimizeHost();
        Console.WriteLine("Assistant transfers continue with the desktop call minimized.");
        Mark("input-off");
        if (relay)
        {
            await CheckPhoneRelay(phone, screen, camera, bridge, token);
            return;
        }
        await Await(() => bridge.Target?.Id == share.Id && bridge.Viewing, "select screen");
        await CheckMedia("phoneVoice.screenViewer?.name === 'Мира' && phoneVoice.current.demoStream && phoneVoice.current.returnSender.track === phoneVoice.screenViewer.screen.srcObject.getVideoTracks()[0]");
        Mark("screen");
        await Await(() => bridge.Target?.Id == cam.Id && bridge.Viewing, "switch to camera");
        await CheckMedia("!phoneVoice.screenViewer && !phoneVoice.current.demoStream && phoneVoice.current.returnSender.track === [...peers.values()].find(p => p.name === 'Никита').camera.srcObject.getVideoTracks()[0]");
        await CheckMedia("peers.get(presentingPeer)?.name === 'Мира'");
        Mark("camera");
        await Await(() => File.Exists("stop-camera"), "stop remote camera");
        await camera.Probe("window.checkViewerSource(false,false)");
        await Await(() => bridge.Sources.Length == 1 && bridge.Target == null && !bridge.Viewing, "no automatic fallback");
        await CheckMedia("!phoneVoice.current.returnTrack && !phoneVoice.current.demoStream && !phoneVoice.screenViewer");
        await camera.Probe("window.checkViewerSource(false,true)");
        await Await(() => bridge.Sources.Length == 2, "new camera generation");
        var stale = new MobileVoiceCommand("voice-video", bridge.Device, SessionId, bridge.Id, null, "127.0.0.1",
            false, false, true, false, 0, VideoTarget: cam.Id);
        var result = await HandleMobileVoice(stale, bridge.Permitted, bridge.VideoPermitted, bridge.ScreenPermitted, token);
        if (result.Viewing || bridge.Target != null || bridge.Sources.Any(s => s.Id == cam.Id))
            throw new Exception("Stale target selected");
        Mark("stopped");
        await Await(() => bridge.Target?.Id == share.Id && bridge.Viewing, "select again");
        await CheckMedia("phoneVoice.current.demoStream && phoneVoice.current.returnSender.track");
        Mark("resumed");
        await Await(() => File.Exists("lose-status") && !bridge.Viewing, "pause video on control loss");
        await CheckMedia("!phoneVoice.current.returnTrack && !phoneVoice.current.demoStream && !phoneVoice.screenViewer");
        if (!PhoneAudio || phoneVoice != bridge || ConnectedForTest != 2) throw new Exception("Lost audio with status");
        if (checkSpeaker)
        {
            await CheckMedia("!phoneSpeakerRevision && voiceTimer === undefined && !lastOverlay");
            if (PhoneSpeaker != null) throw new Exception("Stale phone speaker without a live viewer");
        }
        Mark("status-lost");
        await Await(() => File.Exists("resume-status") && bridge.Viewing, "explicit viewer restart");
        await CheckMedia("phoneVoice.current.demoStream && phoneVoice.current.returnSender.track");
        if (checkSpeaker)
            await CheckMedia("phoneSpeakerRevision > 0 && voiceTimer !== undefined && !lastOverlay");
        Mark("watch-again");
        await Await(() => !bridge.Viewing, "hide viewer");
        await CheckMedia("!phoneVoice.current.returnTrack && !phoneVoice.current.demoStream && !phoneVoice.screenViewer");
        Mark("hidden");
        await Await(() => bridge.Viewing, "open for revocation");
        phone.SetVideoPermission(pending.Id, false);
        await Await(() => !bridge.Video && !bridge.Viewing && bridge.Sources.Length == 0, "revoke video");
        await CheckMedia("!phoneVoice.current.returnTrack && !phoneVoice.current.demoStream && !phoneVoice.screenViewer");
        int after = await InboundAudioForTest();
        if (after <= before || !PhoneAudio || ConnectedForTest != 2) throw new Exception("Voice interrupted");
        Mark("revoked");
        await Await(() => File.Exists("finish"), "confirm mobile controls");
        await Await(() => !PhoneAudio && MicMuted, "return to muted PC");
        await CheckMedia("!phoneVoice.current && muted");
        if (ConnectedForTest != 2) throw new Exception("Handoff disconnected a participant");
        Console.WriteLine("Android controls: mute, unmute, status loss, media suspension, explicit restart and return to muted PC passed.");
        Console.WriteLine($"Android viewer: independent screen with audio, camera, stale choice, source loss, hide and video revocation passed; minimum audio packets {before} -> {after}.");
    }
}
