using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// A standalone Android client has its own identity and speaks directly to LocalMessenger.
// The emulator maps its private address to a local port, not to an assistant connection.
sealed partial class OrbitSession
{
    internal async Task CheckDirectPhone()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token = limit.Token;
        var service = await TestChatClient("Мира");
        void Step(string name) => File.WriteAllText("stage", name);
        void Mark(string name, string text = "ok") => File.WriteAllText(name, text);
        async Task Await(Func<bool> ready, string checkpoint)
        {
            Step(checkpoint);
            while (!ready())
            {
                if (File.Exists("cancel")) throw new Exception("Aborted at " + checkpoint);
                await Task.Delay(100, token);
            }
        }
        try
        {
            var desktop = ChatContact.FromCode(service.ContactCode());
            Mark("windows-code", (desktop with { Routes = new[] { new ChatRoute("10.0.2.2", desktop.Routes.Single().Port) } }).Code());
            await Await(() => File.Exists("phone-ready"), "phone contact");
            var contact = ChatContact.FromCode(File.ReadAllText("phone-code").Trim());
            var peer = service.AddContact((contact with { Routes = new[] { new ChatRoute("127.0.0.1", 45918) } }).Code());
            AssertChat(peer.Id != desktop.Id && mobileHost == null, "standalone identity");
            Mark("contact-added");
            if (File.Exists("group-recovery"))
            {
                await CheckGroupPhone(service, peer, token);
                return;
            }
            await Await(() => localCall?.Ringing == true && localCall.Conversation == peer.Id, "Android invitation");
            var call = localCall!;
            await call.Answer();
            await Await(() => call.ConnectedForTest == 1, "direct WebRTC connect");
            int before = await call.InboundAudioForTest();
            async Task State(string expr, string label)
            {
                Step(label);
                for (int i = 0; i < 160; i++)
                {
                    if (File.Exists("cancel") || localCall != call) throw new Exception("Disconnected at " + label);
                    if (await call.DirectProbe("Boolean(" + expr + ")") == "true") return;
                    await Task.Delay(125, token);
                }
                throw new TimeoutException(label + " / " + await call.DirectProbe(
                    "JSON.stringify({remote:p.remote,screen:!!p.screenSender?.track,sound:!!p.screenAudioSender?.track,hidden:document.hidden})"));
            }
            await State("p.control?.readyState === 'open' && p.remote.supportsSubscription", "control negotiation");
            await call.DirectProbe("window.checkViewerSource(true,true)");
            await State("!p.remote.receivingScreen && !p.screenSender.track && !p.screenAudioSender.track", "no media before opt-in");
            Mark("pc-sharing");
            await State("p.remote.watchingScreen && p.screenSender.track && p.screenAudioSender.track", "phone subscribed");

            Mark("watching");
            await Await(() => File.Exists("hidden-on-phone"), "hide on Android");
            await State("!p.remote.receivingScreen && !p.remote.watchingScreen && !p.screenSender.track && !p.screenAudioSender.track",
                "stop both outgoing tracks");
            await call.DirectProbe("window.checkViewerSource(true,false)");
            Mark("pc-stopped");
            await Await(() => File.Exists("projection-granted"), "start Android projection");
            const string portrait = "p.screen.videoHeight > p.screen.videoWidth && p.screen.videoWidth > 0";
            await State("p.remote.screen && p.receivingScreen && !p.screen.hidden && " + portrait, "Android portrait frames");
            await State("!p.screenOpen() && p.screenAudio.paused && !!p.screenAudio.srcObject", "silent preview");
            int first = await call.ProjectionCount(token);
            int silent = await call.ProjectionCount(token, sound: true);
            await call.DirectProbe("p.screen.click()");
            await State("p.screenOpen() && !p.screenAudio.paused", "expanded with playback");
            Mark("rotate");
            await State("p.screen.videoWidth > p.screen.videoHeight && p.screen.videoHeight > 0", "live landscape on Windows");
            await Task.Delay(1200, token);
            int running = await call.ProjectionCount(token);
            int audio = await call.ProjectionCount(token, sound: true);
            Console.WriteLine($"Projection: frames {first}->{running}, screen audio packets {silent}->{audio}.");
            AssertChat(first >= 0 && running > first, "landscape did not deliver fresh frames");
            AssertChat(silent == 0 && audio > 0, "system audio must start only in expanded view");
            await call.DirectProbe("p.screen.click()");
            await State("!p.screenOpen() && p.screenAudio.paused && p.receivingScreen", "collapsed with silent video");
            await Task.Delay(1400, token);
            int quiet = await call.ProjectionCount(token, sound: true);
            await call.DirectProbe("p.screenSlot.subscription.click()");
            await State("!p.receivingScreen && !p.screenOpen() && p.screenAudio.paused", "unsubscribe on Windows");
            await Task.Delay(2050, token);
            int paused = await call.ProjectionCount(token);
            Mark("suppressed");
            await Await(() => File.Exists("portrait"), "rotation while hidden");
            int hidden = await call.ProjectionCount(token);
            AssertChat(paused == hidden && paused >= running, $"frames leaked after hide {paused} -> {hidden}");
            await call.DirectProbe("(() => { window.firstNewSize = null; p.screen.requestVideoFrameCallback((_,frame) => " +
                "window.firstNewSize = { width:frame.width, height:frame.height }); })()");
            await call.DirectProbe("p.screenSlot.subscription.click()");
            await State("p.receivingScreen && !p.screen.hidden && p.screenAudio.paused && " + portrait, "fresh portrait on rejoin");
            await State("window.firstNewSize != null", "resumed frame dimensions");
            Console.WriteLine("First rendered frame after resume: " + await call.DirectProbe("window.firstNewSize"));
            AssertChat(await call.DirectProbe("window.firstNewSize.height > window.firstNewSize.width") == "true",
                "stale landscape frame after rotation while hidden");
            int resumed = await call.ProjectionCount(token);
            int quietAfter = await call.ProjectionCount(token, sound: true);
            AssertChat(quietAfter == quiet && quiet >= audio, $"audio leaked during preview {quiet} -> {quietAfter}");
            int after = await call.InboundAudioForTest();
            AssertChat(resumed > hidden && after > before && call.ConnectedForTest == 1 && mobileHost == null, "resume and audio");
            Console.WriteLine($"Direct Android: screen video and sound gated, decoded frames {first}->{running}, hidden {paused}->{hidden}, resumed {resumed}, inbound audio {before}->{after}.");
            Mark("resumed");
            await Await(() => File.Exists("projection-stopped"), "end projection");
            await State("!p.remote.screen && p.connected", "ended without losing voice");
            if (File.Exists("camera-test"))
            {
                Mark("test-camera");
                await Await(() => File.Exists("camera-ready"), "camera preview and cancel");
                AssertChat(await call.DirectProbe("!p.remote.camera && p.camera.hidden") == "true" &&
                    await call.ProjectionCount(token, camera: true) == 0, "private preview reached peer");
                Mark("preview-private");
                await State("p.remote.camera && !p.camera.hidden && p.camera.videoWidth > 0", "camera published after explicit confirmation");
                int cameraFrames = await call.ProjectionCount(token, camera: true);
                AssertChat(cameraFrames > 0, "no camera frames decoded");
                Mark("camera-playing");
                await Await(() => File.Exists("camera-landscape"), "turn phone with live camera");
                await State("p.connected && p.remote.camera && !p.camera.hidden", "rotation kept the camera live");
                AssertChat(await call.ProjectionCount(token, camera: true) > cameraFrames, "camera stalled during rotation");
                Mark("camera-rotated");
                foreach (string action in new[] { "close", "back" })
                {
                    await Await(() => File.Exists("camera-" + action), "dismiss camera sheet with " + action);
                    await State("!p.remote.camera && p.camera.hidden && p.connected", "camera stopped on " + action);
                    await Task.Delay(750, token); // Drain in-flight video packets before taking the baseline.
                    int lastFrame = await call.ProjectionCount(token, camera: true);
                    int voiceBefore = await call.InboundAudioForTest();
                    Mark("camera-quiet-" + action);
                    await Await(() => File.Exists("preview-" + action), "private preview after " + action);
                    int privateFrames = await call.ProjectionCount(token, camera: true);
                    int voiceAfter = await call.InboundAudioForTest();
                    AssertChat(lastFrame == privateFrames && await call.DirectProbe("!p.remote.camera && p.camera.hidden") == "true",
                        $"camera leaked after {action}: {lastFrame} -> {privateFrames}");
                    AssertChat(localCall == call && call.ConnectedForTest == 1 && voiceAfter > voiceBefore,
                        $"speech interrupted after {action}: {voiceBefore} -> {voiceAfter}");
                    Mark("still-private-" + action);
                    await State("p.remote.camera && !p.camera.hidden && p.camera.videoWidth > 0", "camera confirmed after " + action);
                    int joined = await call.ProjectionCount(token, camera: true);
                    await Task.Delay(1200, token);
                    int live = await call.ProjectionCount(token, camera: true);
                    AssertChat(live > joined, "camera failed to resume after " + action);
                    Console.WriteLine($"Camera {action}: private frames {lastFrame}->{privateFrames}, speech {voiceBefore}->{voiceAfter}, resumed frames {joined}->{live}.");
                    Mark("camera-resumed-" + action);
                }
                await State("!p.remote.camera && p.camera.hidden && p.connected", "camera stopped");
                Console.WriteLine($"Virtual camera: private previews, rotation, dismissals and explicit stop passed, {cameraFrames} initial frames.");
            }
            Mark("end-call");
            await Await(() => localCall == null, "end direct call");
            Console.WriteLine("Direct phone: standalone IDs, Android invitation, Windows answer, both screen directions and hangup passed.");
            Mark("passed");
        }
        finally { localCall?.Shutdown(); }
    }
}

sealed partial class LocalCall
{
    internal Task<string> DirectProbe(string expression) =>
        Probe("((p)=>(" + expression + "))([...peers.values()][0])");

    internal async Task<int> ProjectionCount(CancellationToken token, bool sound = false, bool camera = false, string? name = null)
    {
        string media = sound ? "screenAudio" : camera ? "camera" : "screen";
        string field = sound ? "packetsReceived" : "framesDecoded";
        string peer = name == null ? "[...peers.values()][0]" :
            "[...peers.values()].find(p => p.name === " + System.Text.Json.JsonSerializer.Serialize(name) + ")";
        await Probe("((p) => { window.directCount = null; const track=p." + media + ".srcObject.getTracks()[0]; " +
            "p.connection.getStats(track).then(stats=>{window.directCount=[...stats.values()].find(s=>s.type==='inbound-rtp')?." +
            field + "??0;}); })(" + peer + ")");
        for (int i = 0; i < 80; i++)
        {
            await Task.Delay(25, token);
            if (int.TryParse(await Probe("window.directCount"), out int count)) return count;
        }
        throw new TimeoutException("Direct screen inbound statistics");
    }
}
