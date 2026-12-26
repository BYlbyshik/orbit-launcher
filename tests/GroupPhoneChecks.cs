using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// Only the copied integration project references these fault injection points.
sealed partial class LocalMessenger
{
    internal string? GroupPhoneForTest { get; set; }
}

sealed partial class OrbitSession
{
    int phoneJoins;

    bool DropFirstPhoneJoin(ChatCallSignal signal)
    {
        if (signal.Group is null || signal.Action != ChatCallAction.Join || signal.Peer != localChat?.GroupPhoneForTest)
            return false;
        return Interlocked.Increment(ref phoneJoins) == 1;
    }

    async Task CheckGroupPhone(LocalMessenger first, ChatContact phone, CancellationToken token)
    {
        using var second = new OrbitSession(app, preview: false, desktopPreview: true);
        var other = await second.TestChatClient("Никита");
        first.GroupPhoneForTest = other.GroupPhoneForTest = phone.Id;
        first.AddContact(other.ContactCode());
        other.AddContact(first.ContactCode());
        other.AddContact(phone.Code());
        var contact = ChatContact.FromCode(other.ContactCode());

        void Mark(string name, string content = "ok") => File.WriteAllText(name, content);
        async Task Wait(Func<bool> done, string label, int seconds = 55)
        {
            Mark("stage", label);
            long deadline = Environment.TickCount64 + seconds * 1000;
            while (!done())
            {
                if (File.Exists("cancel")) throw new Exception("Aborted at " + label);
                if (Environment.TickCount64 >= deadline)
                    throw new TimeoutException($"{label}, JOINs {phoneJoins}/{second.phoneJoins}, connected {localCall?.ConnectedForTest}/{second.localCall?.ConnectedForTest}");
                await Task.Delay(100, token);
            }
        }
        Task Marker(string marker) => Wait(() => File.Exists(marker), marker);
        Mark("second-code", (contact with { Routes = new[] { new ChatRoute("10.0.2.2", contact.Routes.Single().Port) } }).Code());
        await Marker("all-contacts");
        var room = first.CreateGroup("Меридиан", new[] { other.Id, phone.Id });
        AssertChat(await first.InviteGroup(room.Id, token) == 2, "phone group invitation");
        other.DecideGroup(room.Id, true);
        Mark("invited");
        await Marker("joined-room");
        var restoreFirst = first.InterceptCallsForTest(signal => !DropFirstPhoneJoin(signal));
        var restoreOther = other.InterceptCallsForTest(signal => !second.DropFirstPhoneJoin(signal));
        try
        {
            await CallContactAsync(room.Conversation);
            await Wait(() => second.localCall?.Ringing == true, "second PC ringing");
            await second.localCall!.Answer();
            var a = localCall!;
            var b = second.localCall!;
            bool Original() => localCall == a && second.localCall == b && a.SessionId == b.SessionId &&
                a.Conversation == room.Conversation && b.Conversation == room.Conversation &&
                mobileHost == null && second.mobileHost == null;
            bool Peers(int n) => Original() && a.ConnectedForTest == n && b.ConnectedForTest == n;
            await Wait(() => Peers(1), "PCs connected");
            Mark("desktop-pair");
            await Wait(() => phoneJoins > 0 && second.phoneJoins > 0, "discard first phone JOIN at both peers");
            AssertChat(Peers(1), "missed JOIN changed desktop participants");
            int baseline = await a.GroupPackets(other.Id, token);
            await Wait(() => phoneJoins >= 2 && second.phoneJoins >= 2, "automatic group JOIN retry", 22);
            await Wait(() => Peers(2), "three connected peers", 32);
            AssertChat(await a.GroupPackets(other.Id, token) > baseline && phoneJoins <= 4 && second.phoneJoins <= 4,
                "desktop audio stalled or excessive retry traffic");
            Console.WriteLine($"Standalone group: recovered first missing JOIN on both Windows clients ({phoneJoins}/{second.phoneJoins} attempts).");

            string peer = "peers.get(" + JsonSerializer.Serialize(phone.Id) + ")";
            async Task ExpectBoth(string expr, string label)
            {
                Mark("stage", label);
                string script = "((p)=>Boolean(p && p.connected && (" + expr + ")))(" + peer + ")";
                for (int i = 0; i < 160; i++)
                {
                    if (!Original() || File.Exists("cancel")) throw new Exception("Interrupted at " + label);
                    if (await a.Probe(script) == "true" && await b.Probe(script) == "true") return;
                    await Task.Delay(160, token);
                }
                throw new TimeoutException(label);
            }
            const string live = "p.remote.camera && !p.camera.hidden && p.camera.videoWidth > 0";
            Mark("three-voices");
            await Marker("group-preview");
            await ExpectBoth("!p.remote.camera && p.camera.hidden", "private camera preview");
            AssertChat(await a.GroupPackets(phone.Id, token, true) == 0 &&
                await b.GroupPackets(phone.Id, token, true) == 0, "camera sent before confirmation");
            Mark("private-preview");
            await ExpectBoth(live, "camera on both PCs");
            await ExpectBoth("p.remote.muted", "mute received by both peers");
            int beforeA = await a.GroupPackets(phone.Id, token, true);
            int beforeB = await b.GroupPackets(phone.Id, token, true);
            Mark("ready-to-disconnect");
            await Marker("wifi-off");
            int ab = await a.GroupPackets(other.Id, token), ba = await b.GroupPackets(first.Id, token);
            await Task.Delay(2400, token);
            int nextAb = await a.GroupPackets(other.Id, token), nextBa = await b.GroupPackets(first.Id, token);
            AssertChat(Original() && nextAb > ab && nextBa > ba, "desktop pair interrupted during virtual Wi-Fi loss");
            Console.WriteLine($"Desktop voice during Wi-Fi loss: {ab}->{nextAb} and {ba}->{nextBa} packets.");
            Mark("desktop-voice");
            await Marker("wifi-on");
            await Marker("phone-connected");
            await Wait(() => Peers(2), "same group after virtual Wi-Fi loss");
            await ExpectBoth(live + " && p.remote.muted", "camera and mute recovered");
            // Counters can restart after renegotiation. Compare fresh samples on the new transport.
            int firstA = await a.GroupPackets(phone.Id, token, true);
            int firstB = await b.GroupPackets(phone.Id, token, true);
            int afterA = firstA, afterB = firstB;
            int goodSamples = 0;
            // An ICE transition can briefly report connected before both video
            // decoders settle. Require consecutive fresh samples on both PCs.
            for (int attempt = 0; attempt < 30 && goodSamples < 5; attempt++)
            {
                await Task.Delay(1400, token);
                int priorA = afterA, priorB = afterB;
                afterA = await a.GroupPackets(phone.Id, token, true);
                afterB = await b.GroupPackets(phone.Id, token, true);
                goodSamples = Peers(2) && afterA > priorA && afterB > priorB ? goodSamples + 1 : 0;
            }
            if (goodSamples < 5)
            {
                foreach (var receiver in new[] { a, b })
                    Console.WriteLine(await receiver.Probe("window.groupStats"));
            }
            bool videoRecovered = beforeA > 0 && beforeB > 0 && goodSamples == 5;
            Console.WriteLine($"Android camera decoded after recovery: {firstA}->{afterA}, {firstB}->{afterB} frames.");
            Mark("group-recovered");
            await ExpectBoth("!p.remote.muted && !p.remote.camera", "camera stopped and microphone enabled");
            int x = await a.GroupPackets(phone.Id, token), y = await b.GroupPackets(phone.Id, token);
            await Task.Delay(1750, token);
            int endA = await a.GroupPackets(phone.Id, token), endB = await b.GroupPackets(phone.Id, token);
            AssertChat(endA > x && endB > y && Peers(2), $"phone audio did not resume: {x}->{endA}, {y}->{endB}");
            AssertChat(videoRecovered, $"missing fresh video after recovery: {beforeA}/{beforeB}, then {firstA}->{afterA}, {firstB}->{afterB}");
            Mark("phone-voice");
            await Wait(() => Peers(1), "phone leaves without ending desktop group");
            AssertChat(await a.Probe("!" + peer) == "true" && await b.Probe("!" + peer) == "true",
                "phone stayed in group after leave");
            Console.WriteLine($"Phone voice after unmute: {x}->{endA} and {y}->{endB} packets. Phone left, desktop pair stayed connected.");
            Mark("passed");
        }
        finally
        {
            restoreFirst();
            restoreOther();
            second.localCall?.Shutdown();
            localCall?.Shutdown();
        }
    }
}

sealed partial class LocalCall
{
    internal async Task<int> GroupPackets(string id, CancellationToken token, bool camera = false)
    {
        // Count only the requested peer and media kind, excluding screen audio.
        string source = camera ? "p.camera.srcObject.getVideoTracks()[0]" : "p.connection.getTransceivers()[0].receiver.track";
        string field = camera ? "framesDecoded" : "packetsReceived";
        await Probe("((p)=>{window.groupCount=null; const track=" + source + "; p.connection.getStats(track).then(stats=>{" +
            "const rows=[...stats.values()].filter(s=>s.type==='inbound-rtp');" +
            "window.groupStats={online:p.connected,revision:p.revision,ice:p.connection.iceConnectionState," +
            "visibility:callVisible(),track:track.readyState,muted:track.muted,sub:p.publishedMedia," +
            "data:p.control?.readyState,streams:rows.map(s=>[s.ssrc,s.packetsReceived,s.bytesReceived,s.framesDecoded,s.keyFramesDecoded,s.pliCount])};" +
            "window.groupCount=rows.reduce((n,s)=>n+(s." + field +
            "??0),0);});})(peers.get(" + JsonSerializer.Serialize(id) + "))");
        for (int i = 0; i < 75; i++)
        {
            await Task.Delay(35, token);
            if (int.TryParse(await Probe("window.groupCount"), out int value)) return value;
        }
        throw new TimeoutException("Group receiver statistics for " + (camera ? "camera" : "voice"));
    }
}
