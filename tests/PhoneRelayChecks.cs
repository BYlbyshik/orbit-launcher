using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class OrbitSession
{
    Task<MobileVoiceResult> RelayDispatchVoice(MobileHost host, MobileVoiceCommand request,
        Func<bool> permitted, Func<bool> videoPermitted, Func<bool> screenPermitted, CancellationToken token)
    {
        // Lose only the first OFF, before it reaches the bridge. Status and voice
        // travel separately, so a failed status poll need not end the audio call.
        if (request.Kind == "voice-screen" && !request.Screen && File.Exists("relay-drop-stop") &&
            !File.Exists("relay-lost-stop"))
        {
            File.WriteAllText("relay-lost-stop", request.Projection.ToString());
            return Task.FromResult(new MobileVoiceResult("unavailable"));
        }
        return DispatchMobileVoice(host, request, permitted, videoPermitted, screenPermitted, token);
    }
}

// The Android assistant has one bridge to this host, not a peer connection
// to either recipient. Check decoded frames at the two recipients independently.
sealed partial class LocalCall
{
    async Task CheckPhoneRelay(MobileHost phone, LocalCall first, LocalCall second, PhoneVoice bridge, CancellationToken token)
    {
        const string sender = "Саша";
        const string findSender = "[...peers.values()].find(p => p.name === 'Саша')";
        static void Mark(string step) => File.WriteAllText(step, "ok");
        static void Require(bool expected, string step)
        {
            if (!expected) throw new Exception("Phone relay: " + step);
        }
        async Task Await(Func<Task<bool>> condition, string step, int seconds = 27)
        {
            File.WriteAllText("stage", step);
            long deadline = Environment.TickCount64 + seconds * 1000;
            while (!await condition())
            {
                if (ended || File.Exists("cancel")) throw new Exception("Cancelled at " + step);
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException(step + " " + await Probe("JSON.stringify({demand:phoneVoice.current?.sentDemand," +
                        "screen:phoneVoice.screenRequested,cam:!!phoneVoice.current?.forwardedCamera," +
                        "forwarded:!!phoneVoice.current?.forwardedScreen,watching:[...peers.values()].map(p=>p.remote)})"));
                await Task.Delay(150, token);
            }
        }
        Task Marker(string marker) => Await(() => Task.FromResult(File.Exists(marker)), marker, 65);
        Task<string> View(LocalCall receiver, string js) => receiver.Probe("((p)=>(" + js + "))(" + findSender + ")");
        Task State(LocalCall receiver, string js, string step) => Await(async () => await View(receiver, "Boolean(" + js + ")") == "true", step);
        Task<int> Count(LocalCall receiver, bool audio = false, bool camera = false) =>
            receiver.ProjectionCount(token, sound: audio, camera: camera, name: sender);
        Require(bridge.NegotiatedScreenDemand && bridge.NegotiatedScreenAudio && bridge.CanShareScreen, "missing screen capabilities");
        int audioBefore = await InboundAudioForTest();
        await first.Probe("window.checkViewerSource(true,false)");
        await second.Probe("window.checkViewerSource(false,false)");
        await Marker("relay-preview");
        Require(!bridge.Camera && !bridge.Screen, "private feed on PC");
        foreach (var call in new[] { first, second })
        {
            await State(call, "p && p.connected && !p.remote.camera", "private camera preview");
            Require(await Count(call, camera: true) == 0, "private frames received");
        }
        Mark("relay-private");
        foreach (var call in new[] { first, second })
            await State(call, "p.remote.camera && p.camera.videoWidth > 0 && !p.camera.hidden", "camera reaches each recipient");
        int a = await Count(first, camera: true), b = await Count(second, camera: true);
        Require(a > 0 && b > 0 && bridge.Camera, "camera not decoded");
        Console.WriteLine($"Assistant camera: private preview and cancellation, then {a} and {b} decoded frames on two peers.");
        Mark("relay-camera");
        await Marker("relay-projection");
        const string portrait = "p.remote.screen && p.receivingScreen && !p.screen.hidden && p.screen.videoHeight > p.screen.videoWidth && p.screen.videoWidth > 0";
        foreach (var call in new[] { first, second })
        {
            await State(call, "!p.remote.camera && " + portrait, "portrait through host");
            Require(await Count(call, audio: true) == 0, "audio before opening");
        }
        await View(second, "p.screenSlot.subscription.click()");
        await State(second, "!p.receivingScreen && p.screenAudio.paused", "second viewer hid video");
        await View(first, "p.screen.click()");
        await State(first, "p.screenOpen() && !p.screenAudio.paused", "first viewer expanded");
        await Await(async () => await Count(first, audio: true) > 0, "screen audio after expansion");
        await Task.Delay(1400, token);
        int hidden = await Count(second), firstFrames = await Count(first);
        Mark("relay-rotate");
        await State(first, "p.screen.videoWidth > p.screen.videoHeight && p.screen.videoHeight > 0", "rotated stream");
        int running = await Count(first), sound = await Count(first, audio: true);
        Require(running > firstFrames && await Count(second) == hidden && await Count(second, audio: true) == 0,
            "privacy during rotation");
        await View(first, "p.screen.click()");
        await State(first, "!p.screenOpen() && p.screenAudio.paused", "first viewer collapsed");
        await View(first, "p.screenSlot.subscription.click()");
        await Await(async () => await Probe("phoneVoice.current?.sentDemand === 'off'") == "true", "last viewer left");
        await Task.Delay(1550, token);
        int quiet = await Count(first), silent = await Count(first, audio: true);
        Mark("relay-hidden");
        await Marker("relay-portrait");
        Require(await Count(first) == quiet && await Count(first, audio: true) == silent &&
            await Count(second) == hidden, "hidden stream still running");
        await View(second, "p.screenSlot.subscription.click()");
        await State(second, portrait, "second viewer resumed");
        await Await(async () => await Count(second) > hidden, "fresh frame on rejoin");
        Require(await Count(first) == quiet && await Count(second, audio: true) == 0, "resumed for wrong peer");
        Console.WriteLine($"Assistant screen: viewer frames {firstFrames}->{running}, audio packets 0->{sound}. Hidden peer {hidden}->{await Count(second)} frames on rejoin, silent.");
        int stopped = bridge.Projection;
        Require(stopped > 0 && bridge.Screen, "expected live phone screen");
        Mark("relay-drop-stop");
        Mark("lose-status");
        await Marker("relay-lost-stop");
        await Await(async () => !bridge.Screen &&
            await Probe("!phoneVoice.screenRequested && !phoneVoice.current?.forwardedScreen") == "true",
            "retry dropped stop after phone status loss");
        Require(File.ReadAllText("relay-lost-stop") == stopped.ToString() && bridge == phoneVoice && PhoneAudio &&
            bridge.Projection == stopped && bridge.CanShareScreen, "wrong bridge or projection stopped");
        foreach (var call in new[] { first, second })
            await State(call, "p.connected && !p.remote.screen", "phone screen withdrawn on both recipients");
        Mark("relay-stopped");
        await Marker("resume-status");
        await Marker("relay-restarted");
        await Await(() => Task.FromResult(bridge.Screen && bridge.Projection > stopped), "new phone projection");
        await State(second, portrait, "new projection reaches viewer");
        int fresh = await Count(second);
        var lateStop = new MobileVoiceCommand("voice-screen", bridge.Device, SessionId, bridge.Id, null, "127.0.0.1",
            false, false, false, false, stopped);
        var result = await HandleMobileVoice(lateStop, bridge.Permitted, bridge.VideoPermitted, bridge.ScreenPermitted, token);
        Require(result.State == "changed" && bridge.Screen && phoneVoice == bridge && PhoneAudio, "stale stop accepted");
        await Await(async () => await Count(second) > fresh, "new frames after stale stop");
        Require(await Count(first) == quiet && await Count(second, audio: true) == 0, "paused viewer or audio resumed");
        Console.WriteLine($"Relay: recovered lost OFF for {stopped} and rejected it after restarting as {bridge.Projection}.");
        phone.SetVideoPermission(bridge.Device, false);
        await Await(() => Task.FromResult(!bridge.Screen && !bridge.Video), "revoked at host");
        foreach (var call in new[] { first, second }) await State(call, "!p.remote.screen && p.connected", "relay stopped on revoke");
        Mark("relay-revoked");
        await Marker("finish");
        await Await(() => Task.FromResult(!PhoneAudio && MicMuted), "muted on return");
        Require(new[] { this, first, second }.All(call => call.ConnectedForTest == 2) &&
            await InboundAudioForTest() > audioBefore, "call did not survive projection");
        Console.WriteLine("Relay: all viewers paused, explicit resume, live revocation and return to muted PC passed.");
    }
}
