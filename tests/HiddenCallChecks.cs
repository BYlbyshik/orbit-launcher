using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace Orbit;

// Runs only in the isolated three-person WebView2 fixture. The launcher script
// enforces transparent, click-through windows and synthetic media on all clients.
sealed partial class LocalCall
{
    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    static extern bool ShowFixtureWithoutFocus(nint handle, int command);

    internal async Task CheckHiddenVideo(LocalCall first, LocalCall second, CancellationToken cancellation)
    {
        const int showMinNoActive = 7, showNoActivate = 4;
        var handle = new WindowInteropHelper(window).Handle;
        var calls = new[] { this, first, second };
        if (handle == 0 || calls.Any(c => c.window.Opacity != 0 || c.window.ShowActivated || c.window.ShowInTaskbar))
            throw new InvalidOperationException("Video checks require non-activating fixture windows.");

        string viewerId = JsonSerializer.Serialize(messenger.Id);
        string mira = JsonSerializer.Serialize(first.messenger.Id), nikita = JsonSerializer.Serialize(second.messenger.Id);
        string route = $"window.fixtureRoute({viewerId})";
        const string visible = "windowVisible && callVisible()", hidden = "!windowVisible && !callVisible()";
        const string details = "({windowVisible, hidden:document.hidden, visible:callVisible(), expanded:!!expandedScreen," +
            " peers:[...peers.values()].map(p=>({name:p.name, selected:presentingPeer===p.id, " +
            "requested:p.receivingScreen, screen:p.remote.screen, camera:p.remote.camera, media:p.publishedMedia}))})";

        async Task Expect(string stage, string desktop, string fromMira, string fromNikita)
        {
            long until = Environment.TickCount64 + 9500;
            while (true)
            {
                var state = await Task.WhenAll(Probe($"Boolean({desktop})"), first.Probe(route), second.Probe(route))
                    .WaitAsync(TimeSpan.FromSeconds(5), cancellation);
                if (state[0] == "true" && JsonSerializer.Deserialize<string>(state[1]) == fromMira &&
                    JsonSerializer.Deserialize<string>(state[2]) == fromNikita && calls.All(c => c.ConnectedForTest == 2))
                    return;
                if (Environment.TickCount64 >= until)
                    throw new TimeoutException($"Video / {stage}: expected {fromMira}, {fromNikita}, " +
                        $"actual {string.Join(" / ", state)}, WPF {window.WindowState}/{window.IsVisible}, " + await Probe(details));
                await Task.Delay(65, cancellation);
            }
        }

        // Bring up both incoming tracks before advertising the competing screen.
        // This makes Mira the initial presentation regardless of signaling order.
        await Task.WhenAll(first.Probe("window.checkViewerSource(true,true)"),
            second.Probe("window.checkViewerSource(false,true)"));
        await Expect("screen and camera", $"{visible} && presentingPeer==={mira} && " +
            $"!peers.get({mira}).screen.hidden && !peers.get({nikita}).camera.hidden", "screen", "camera");
        await second.Probe("window.checkViewerSource(true,true)");
        await Expect("second screen stays detached", $"{visible} && screenChoices.size===2 && presentingPeer==={mira}",
            "screen", "camera");

        // Explicitly pause the selected screen. Even a hidden desktop must still
        // relay the phone's independent selection and stop when that viewer leaves.
        await Probe($"peers.get({mira}).screenSlot.subscription.click()");
        await Expect("manual pause", $"{visible} && !peers.get({mira}).receivingScreen", "off", "camera");
        window.Hide();
        await Expect("hidden window", hidden, "off", "off");
        await Probe($"window.fixturePhoneView({mira},true)");
        await Expect("assistant requests paused screen", hidden, "screen+sound", "off");
        await Probe($"window.fixturePhoneView({nikita},false)");
        await Expect("assistant switches to camera", hidden, "off", "camera");
        await Probe("window.fixturePhoneView(null,false)");
        await Expect("last viewer left", hidden, "off", "off");
        window.Show();
        await Expect("manual pause survives return", $"{visible} && !peers.get({mira}).receivingScreen && " +
            $"!peers.get({nikita}).camera.hidden", "off", "camera");

        await Probe($"peers.get({mira}).screenSlot.subscription.click()");
        await Expect("resume manually", $"{visible} && !peers.get({mira}).screen.hidden", "screen", "camera");
        await Probe($"screenChoices.get({nikita}).click()");
        string selected = $"{visible} && presentingPeer==={nikita} && !peers.get({nikita}).screen.hidden";
        await Expect("choose second presentation", selected, "off", "screen+camera");
        await Probe($"window.fixturePhoneView({mira},true)");
        await Expect("different presentations on phone and desktop", selected, "screen+sound", "screen+camera");
        await Probe("window.fixturePhoneView(null,false)");
        await Expect("phone leaves desktop selection intact", selected, "off", "screen+camera");
        await Probe($"peers.get({nikita}).screen.click()");
        string enlarged = $"{selected} && expandedScreen===peers.get({nikita}).screenSlot.frame";
        await Expect("large viewer covers cameras", enlarged, "off", "screen+sound");

        // Do not call Activate/Focus or SW_RESTORE on the user's desktop.
        ShowFixtureWithoutFocus(handle, showMinNoActive);
        await Expect("minimized", hidden, "off", "off");
        if (window.WindowState != WindowState.Minimized) throw new Exception("Call did not minimize.");
        Console.WriteLine("Minimized WebView2: " + await Probe("({windowVisible, hidden:document.hidden})"));
        await CheckFixtureSpeech(calls, cancellation);
        await Expect("still minimized after voice packets", hidden, "off", "off");
        ShowFixtureWithoutFocus(handle, showNoActivate);
        await Expect("restore only selected screen and its sound", enlarged, "off", "screen+sound");
        if (window.WindowState != WindowState.Normal || window.IsActive || window.ShowActivated || window.Opacity != 0)
            throw new Exception("Call did not restore as a background fixture.");
        await Probe($"peers.get({nikita}).screen.click()");
        await Expect("close viewer restores visible camera", selected + $" && !expandedScreen && !peers.get({nikita}).camera.hidden",
            "off", "screen+camera");

        // Change the mix from the player, with neither video expanded. Check
        // actual sender tracks on both PCs, not just the local player volume.
        await Probe("""
            byId('quickScreenVolume').value='47';
            byId('quickScreenVolume').dispatchEvent(new Event('input'));
            byId('quickScreenVolume').dispatchEvent(new Event('change'));
            byId('quickScreenBackground').click()
            """);
        string listening = $"!peers.get({nikita}).screenAudio.paused && Math.abs(peers.get({nikita}).screenAudio.volume - .47)<.01" +
            $" && peers.get({mira}).screenAudio.paused && byId('screenBackground').checked && byId('screenVolume').value==='47'";
        await Expect("background listening in preview", selected + " && " + listening, "off", "screen+camera+sound");
        ShowFixtureWithoutFocus(handle, showMinNoActive);
        await Expect("audio alone while minimized", hidden + " && " + listening, "off", "sound");
        await CheckFixtureSpeech(calls, cancellation);
        await Probe("byId('screenBackground').click()");
        await Expect("stop while minimized", hidden + $" && peers.get({nikita}).screenAudio.paused", "off", "off");
        await Probe("byId('screenBackground').click()");
        await Expect("start while minimized", hidden + " && " + listening, "off", "sound");
        ShowFixtureWithoutFocus(handle, showNoActivate);
        await Expect("restore with background listening", selected + " && " + listening, "off", "screen+camera+sound");
        await Probe($"peers.get({nikita}).screenSlot.subscription.click()");
        await Expect("explicit opt-out stops both tracks", visible + $" && peers.get({nikita}).screenAudio.paused", "off", "camera");
        await Probe($"screenChoices.get({mira}).click()");
        await Expect("switch presentation", visible + $" && !peers.get({mira}).screen.hidden && " +
            $"screenMixer.parentElement === peers.get({mira}).screenSlot.frame && !screenMixer.hidden", "screen+sound", "camera");
        await Probe($"peers.get({mira}).screen.click(); byId('quickScreenVolume').focus({{preventScroll:true}})");
        await Expect("mixer in the large viewer", visible + " && expandedScreen === screenMixer.parentElement && " +
            "byId('quickScreenVolume').getBoundingClientRect().width > 20", "screen+sound", "off");
        await Task.Delay(320, cancellation);
        using (var preview = System.IO.File.Create("screen-mixer.png"))
            await browser!.View.CoreWebView2.CapturePreviewAsync(
                Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, preview);
        await Probe($"peers.get({mira}).screen.click(); byId('screenBackground').click()");
        await Expect("disable listening from preview", visible + $" && peers.get({mira}).screenAudio.paused", "screen", "camera");
        Console.WriteLine("Screen mix: live volume, background audio-only, hidden restart, explicit stop and uninterrupted voice passed.");

        await Task.WhenAll(first.Probe("window.checkViewerSource(true,false)"),
            second.Probe("window.checkViewerSource(true,false); window.checkViewerSource(false,false)"));
        await Expect("end synthetic feeds", $"{visible} && [...peers.values()].every(p=>!p.remote.camera&&!p.remote.screen)",
            "off", "off");
        Console.WriteLine("Hidden video: three desktops, two screens, camera, separate assistant selection, " +
            "manual pause, true minimize, speech and selected-only restore passed.");
    }

    static async Task CheckFixtureSpeech(LocalCall[] calls, CancellationToken cancellation)
    {
        async Task<long[]> Sample(LocalCall call)
        {
            await call.Probe("window.sampleFixtureSpeech()");
            for (int i = 0; i < 60; ++i)
            {
                await Task.Delay(25, cancellation);
                var value = await call.Probe("window.fixtureSpeech");
                if (value == "null") continue;
                if (JsonSerializer.Deserialize<long[]>(value) is { Length: 2 } counts) return counts;
                throw new Exception("Invalid inbound speech statistics: " + value);
            }
            throw new TimeoutException("No inbound speech statistics while minimized.");
        }

        async Task<long[]> All() => (await Task.WhenAll(calls.Select(Sample))).SelectMany(row => row).ToArray();
        var before = await All();
        long until = Environment.TickCount64 + 4000;
        while (true)
        {
            await Task.Delay(140, cancellation);
            var now = await All();
            if (before.Zip(now).All(pair => pair.Second > pair.First + 2)) return;
            if (Environment.TickCount64 >= until)
                throw new TimeoutException($"Speech stalled: {string.Join(",", before)} -> {string.Join(",", now)}");
        }
    }
}
