using System;
using System.Diagnostics;
using System.IO;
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
    static string step = "initialization";
    static int children;
    static Process? child;

    internal static void Record(Process process)
    {
        child = Process.GetProcessById(process.Id);
        _ = child.Handle;
        Interlocked.Increment(ref children);
    }

    internal static void Verify(bool value)
    {
        if (!value) throw new InvalidOperationException();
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
        if (args is not ["--transport-check"] ||
            !Path.GetFileName(Environment.CurrentDirectory).StartsWith("orbit-link-check-", StringComparison.Ordinal)) return 2;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            int result = 1;
            try
            {
                typeof(Catalog).GetProperty("Data", BindingFlags.Static | BindingFlags.NonPublic)!
                    .SetValue(null, Path.Combine(Environment.CurrentDirectory, "synthetic-profile"));
                MenuTheme.Install(app);
                await NetworkBotChecks.Run();
                await TransportWindow.RunChecks();
                Step("PASS");
                result = 0;
            }
            catch (Exception ex)
            {
                // Never log a capability URL or a JS exception containing one.
                File.AppendAllText("report.txt", "FAIL " + step + " (" + ex.GetType().Name + ")\n");
            }
            finally
            {
                child?.Dispose();
                app.Shutdown(result);
            }
        };
        return app.Run();
    }
}

sealed partial class TransportWindow
{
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
