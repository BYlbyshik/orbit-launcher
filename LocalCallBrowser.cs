using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using static Orbit.Visuals;

namespace Orbit;

sealed record CallPeerStatus(string Id, bool Muted, bool Speaking, bool Camera = false, bool Screen = false);
sealed record CallOverlayRow(string Name, bool Muted, bool Speaking);

sealed record CallBrowserEvent(string Type, string? Peer, string? Sdp, bool Show, bool LocalSpeaking,
    bool LocalMuted, IReadOnlyList<CallPeerStatus> Peers, int Revision, CallOverlayOptions? Overlay = null, int Generation = 0);

sealed record CallOverlayOptions(bool Right, bool Bottom, bool FollowCall, bool SpeakersOnly, int Scale, int Opacity)
{
    internal static CallOverlayOptions Default { get; } = new(true, false, false, false, 100, 95);
}

sealed class LocalCallBrowser : IDisposable
{
    const string Origin = "https://orbit-call.internal";
    const string Page = Origin + "/";
    const string Policy = "default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self'; media-src blob:; " +
        "connect-src 'none'; frame-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
    static readonly Dictionary<string, (string Name, string Type)> Resources = new()
    {
        [Page] = ("index.html", "text/html"),
        [Origin + "/call.css"] = ("call.css", "text/css"),
        [Origin + "/call.js"] = ("call.js", "text/javascript"),
        [Origin + "/call-phone-voice.js"] = ("call-phone-voice.js", "text/javascript"),
        [Origin + "/voice-ice.js"] = ("voice-ice.js", "text/javascript"),
        [Origin + "/call-quality.js"] = ("call-quality.js", "text/javascript"),
        [Origin + "/call-screen.js"] = ("call-screen.js", "text/javascript"),
        [Origin + "/call-actions.js"] = ("call-actions.js", "text/javascript"),
        [Origin + "/voice-filter.js"] = ("voice-filter.js", "text/javascript"),
        [Origin + "/voice-denoise.js"] = ("voice-denoise.js", "text/javascript"),
        [Origin + "/rnnoise-sync.js"] = ("rnnoise-sync.js", "text/javascript"),
        [Origin + "/voice-test.js"] = ("voice-test.js", "text/javascript"),
        [Origin + "/voice-transmission.js"] = ("voice-transmission.js", "text/javascript"),
        [Origin + "/call-output.js"] = ("call-output.js", "text/javascript")
    };

    static Task<CoreWebView2Environment>? environment;
    static int openBrowsers;
    static Task settingsSave = Task.CompletedTask;
    static JsonElement? settingsSnapshot;
    static string SettingsFile => Path.Combine(Catalog.Data, "LocalChat", "call-settings.json");
    readonly Action<CallBrowserEvent> receive;
    readonly Action<string, bool> fail;
    readonly Queue<string> pending = new();
    readonly string localName;
    readonly string remoteName;
    readonly bool settingsOnly;
    readonly DispatcherTimer keys;
    readonly CallShortcutInput shortcutInput = new();
    long nextTalkUpdate;
    int microphoneTestRequest;
    long microphoneTestExpires;
    bool ready, disposed;

    internal WebView2CompositionControl View { get; } = new() { DefaultBackgroundColor = System.Drawing.Color.Transparent };
    internal event Action? Ready;
    internal bool IsReady => ready && !disposed;

    internal LocalCallBrowser(string localName, string remoteName, Action<CallBrowserEvent> receive,
        Action<string, bool> fail, bool settingsOnly = false)
    {
        this.localName = localName;
        this.remoteName = remoteName;
        this.settingsOnly = settingsOnly;
        openBrowsers++;
        OverlayChanged += SyncOverlay;
        this.receive = receive;
        this.fail = fail;
        keys = new DispatcherTimer(DispatcherPriority.Input, View.Dispatcher) { Interval = TimeSpan.FromMilliseconds(35) };
        keys.Tick += (_, _) => ReadKeys(IsDown);
    }

    internal async Task Initialize()
    {
        bool creatingView = true;
        try
        {
            environment ??= WebViewRuntimeSupport.OpenAsync(Path.Combine(Catalog.Data, "CallRuntime"));
            var browserEnvironment = await environment;
            if (disposed) return;
            await View.EnsureCoreWebView2Async(browserEnvironment);
            creatingView = false;
            if (disposed) return;
            var browser = View.CoreWebView2;
            var settings = browser.Settings;
            settings.AreHostObjectsAllowed = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultScriptDialogsEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsStatusBarEnabled = false;

            browser.NavigationStarting += (_, args) => args.Cancel = args.Uri != Page || ready;
            browser.FrameNavigationStarting += (_, args) => args.Cancel = true;
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
            browser.DownloadStarting += (_, args) => args.Cancel = true;
            browser.PermissionRequested += (_, args) =>
            {
                args.SavesInProfile = false;
                bool allowed = ready && (args.Uri is Page or Origin) && (args.PermissionKind switch
                {
                    CoreWebView2PermissionKind.Microphone => !settingsOnly || ConsumeMicrophoneTestPermission(),
                    CoreWebView2PermissionKind.Camera => !settingsOnly,
                    // Answering from the console, island or remote does not click inside WebView2.
                    CoreWebView2PermissionKind.Autoplay => !settingsOnly,
                    _ => false
                });
                args.State = allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            };
            browser.ScreenCaptureStarting += (_, args) => args.Cancel = !ready || settingsOnly || args.OriginalSourceFrameInfo.Source != Page;
            browser.WebMessageReceived += (_, args) =>
            {
                if (!disposed && args.Source == Page) OnMessage(args.WebMessageAsJson);
            };
            browser.NavigationCompleted += (_, args) =>
            {
                if (!disposed && !args.IsSuccess) fail("Не удалось открыть интерфейс звонка.", false);
            };
            browser.ProcessFailed += (_, _) =>
            {
                if (!disposed) _ = View.Dispatcher.InvokeAsync(() => fail("Модуль звонка закрылся.", false));
            };

            browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            browser.WebResourceRequested += (_, args) =>
            {
                if (args.Request.Method != "GET" || !Resources.TryGetValue(args.Request.Uri, out var item))
                {
                    args.Response = browserEnvironment.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "");
                    return;
                }
                var stream = typeof(LocalCallBrowser).Assembly.GetManifestResourceStream("Orbit.Call." + item.Name);
                args.Response = stream is null
                    ? browserEnvironment.CreateWebResourceResponse(Stream.Null, 404, "Missing", "")
                    : browserEnvironment.CreateWebResourceResponse(stream, 200, "OK",
                        "Content-Type: " + item.Type + "; charset=utf-8\r\nContent-Security-Policy: " + Policy);
            };
            if (!settingsOnly)
            {
                // A native answer does not activate the embedded page. Scope playback to the
                // bundled call origin in Orbit's private CallRuntime profile. No input permissions.
                try
                {
                    await browser.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Autoplay,
                        Origin, CoreWebView2PermissionState.Allow);
                }
                catch (Exception ex) when (ex is NotImplementedException or NotSupportedException or COMException
                    or ArgumentException or InvalidOperationException)
                {
                    // Older runtimes can still offer the explicit audio button inside the call.
                }
                if (disposed) return;
            }
            browser.Navigate(Page);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            COMException or WebView2RuntimeNotFoundException or DllNotFoundException or BadImageFormatException or
            EntryPointNotFoundException or System.ComponentModel.Win32Exception or NotSupportedException or
            ArgumentException or OperationCanceledException)
        {
            if (environment?.IsFaulted == true || environment?.IsCanceled == true || creatingView && !disposed) environment = null;
            if (disposed) return;
            bool runtimeFailure = creatingView || ex is WebView2RuntimeNotFoundException;
            fail(runtimeFailure ? WebViewRuntimeSupport.FailureMessage(ex) : "Не удалось открыть модуль звонка.", runtimeFailure);
        }
    }

    internal void Post(object message)
    {
        if (disposed) return;
        string json = JsonSerializer.Serialize(message);
        if (ready) View.CoreWebView2.PostWebMessageAsJson(json);
        else pending.Enqueue(json);
    }

    internal void StopVoiceTest()
    {
        microphoneTestRequest = 0;
        Post(new { type = "stop-voice-test" });
    }

    bool VoiceSettingsVisible() => View.IsVisible && Window.GetWindow(View) is { WindowState: not WindowState.Minimized };

    bool ConsumeMicrophoneTestPermission()
    {
        bool allowed = microphoneTestRequest != 0 && Environment.TickCount64 < microphoneTestExpires && VoiceSettingsVisible();
        microphoneTestRequest = 0;
        return allowed;
    }

    void OnMessage(string json)
    {
        if (json.Length > LocalMessenger.CallDescriptionLimit * 2) return;
        try
        {
            using var document = JsonDocument.Parse(json);
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("type", out var tag) ||
                tag.ValueKind != JsonValueKind.String) return;
            string type = tag.GetString()!;
            if (type == "ready" && !ready)
            {
                ready = true;
                var palette = new Dictionary<string, string>
                {
                    ["window"] = ToCss(Chrome(ThemeTone.Window, "#182137")),
                    ["surface"] = ToCss(Chrome(ThemeTone.Surface, "#A72C3B55")),
                    ["inset"] = ToCss(Chrome(ThemeTone.Inset, "#7D1B2740")),
                    ["control"] = ToCss(Chrome(ThemeTone.Control, "#50476285")),
                    ["text"] = ToCss(Text), ["muted"] = ToCss(Muted), ["accent"] = ToCss(OrbitPalette.Accent),
                    ["edge"] = ToCss(Line), ["ink"] = ToCss(Dark)
                };
                Post(new { type = "init", localName, remoteName, settingsOnly, light = OrbitPalette.IsLight, palette, settings = CurrentSettings });
                Ready?.Invoke();
                while (pending.TryDequeue(out var command)) View.CoreWebView2.PostWebMessageAsJson(command);
            }
            else if (ready && settingsOnly && (type is "voice-test-start" or "voice-test-stop") &&
                data.TryGetProperty("request", out var request) && request.ValueKind == JsonValueKind.Number &&
                request.TryGetInt32(out int requestId) && requestId > 0)
            {
                if (type == "voice-test-start")
                {
                    bool allowed = VoiceSettingsVisible();
                    microphoneTestRequest = allowed ? requestId : 0;
                    microphoneTestExpires = Environment.TickCount64 + 3000;
                    Post(new { type = "voice-test-permission", request = requestId, allowed });
                }
                else if (microphoneTestRequest == requestId) microphoneTestRequest = 0;
            }
            else if (ready && !settingsOnly && type == "media-route" &&
                data.TryGetProperty("request", out var routeRequest) && routeRequest.ValueKind == JsonValueKind.Number &&
                routeRequest.TryGetInt32(out int routeId) && routeId > 0)
            {
                _ = ReportMediaRoute(routeId, StringField(data, "local"), StringField(data, "remote"));
            }
            else if (ready && !settingsOnly && type == "copy-quality-report")
            {
                CopyQualityReport(StringField(data, "report"));
            }
            else if (ready && !settingsOnly && type == "keys")
            {
                if (shortcutInput.Configure(Shortcut(data, "talk"), Shortcut(data, "mute"), Flag(data, "editing"), IsDown))
                    Post(new { type = "key-state", talk = false, toggle = false });
                if (shortcutInput.Active) keys.Start(); else keys.Stop();
            }
            else if (ready && type == "settings")
            {
                if (data.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object)
                {
                    if (settingsOnly && CurrentSettings is { ValueKind: JsonValueKind.Object } prior &&
                        prior.TryGetProperty("voiceVolumes", out var volumes))
                    {
                        var merged = value.EnumerateObject().ToDictionary(item => item.Name, item => item.Value);
                        merged["voiceVolumes"] = volumes;
                        value = JsonSerializer.SerializeToElement(merged);
                    }
                    StoreSettings(value);
                }
            }
            else if (ready && type is "offer" or "answer" or "repair-offer" or "repair-answer" or "connected" or "disconnected" or
                "failed" or "end" or "overlay" or "voice-activity" or "mute-state" or "audio-paused" or "screen-view" or
                "voice-bridge-answer" or "voice-bridge-connected" or "voice-bridge-closed" or "voice-bridge-camera-off" or "voice-bridge-screen-off" or "voice-bridge-sources")
            {
                string? sdp = data.TryGetProperty("sdp", out var field) && field.ValueKind == JsonValueKind.String
                    ? field.GetString() : null;
                int revision = data.TryGetProperty("revision", out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt32(out int parsed) ? parsed : 0;
                int generation = data.TryGetProperty("generation", out var link) && link.ValueKind == JsonValueKind.Number &&
                    link.TryGetInt32(out int parsedGeneration) ? parsedGeneration : 0;
                receive(new CallBrowserEvent(type, StringField(data, "peer"), sdp, Flag(data, "show"),
                    Flag(data, "localSpeaking"), Flag(data, "localMuted"), ReadPeers(data), revision,
                    type == "overlay" ? ReadOverlayOptions(data) : null, generation));
            }
        }
        catch (JsonException) { }
    }

    async Task ReportMediaRoute(int request, string? local, string? remote)
    {
        var route = await Task.Run(() => CallMediaRoute.Resolve(local, remote));
        Post(new { type = "media-route", request, adapter = route?.Adapter, windowsRoute = route?.WindowsRoute == true });
    }

    void CopyQualityReport(string? report)
    {
        if (report is not { Length: > 0 and <= 8192 }) return;
        bool copied;
        try
        {
            var assembly = typeof(LocalCallBrowser).Assembly;
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString();
            string webView = View.CoreWebView2.Environment.BrowserVersionString;
            Clipboard.SetText($"Orbit {version}\nWindows {Environment.OSVersion.Version}\nWebView2 {webView}\n\n{report}");
            copied = true;
        }
        catch (ExternalException) { copied = false; }
        Post(new { type = "quality-report-copied", ok = copied });
    }

    static string? StringField(JsonElement data, string field) =>
        data.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static CallOverlayOptions ReadOverlayOptions(JsonElement data)
    {
        string? corner = StringField(data, "corner");
        int Bounded(string name, int min, int max, int fallback) =>
            data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int parsed) && parsed >= min && parsed <= max ? parsed : fallback;
        return new CallOverlayOptions(corner is not ("top-left" or "bottom-left"),
            corner is "bottom-left" or "bottom-right", StringField(data, "monitor") == "call",
            StringField(data, "mode") == "speakers", Bounded("scale", 75, 125, CallOverlayOptions.Default.Scale),
            Bounded("opacity", 55, 100, CallOverlayOptions.Default.Opacity));
    }

    static IReadOnlyList<CallPeerStatus> ReadPeers(JsonElement data)
    {
        if (!data.TryGetProperty("peers", out var peers) || peers.ValueKind != JsonValueKind.Array ||
            peers.GetArrayLength() > LocalMessenger.GroupMemberLimit - 1) return Array.Empty<CallPeerStatus>();
        var status = new List<CallPeerStatus>();
        foreach (var item in peers.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && StringField(item, "id") is { Length: 64 } id)
                status.Add(new CallPeerStatus(id, Flag(item, "muted"), Flag(item, "speaking"), Flag(item, "camera"), Flag(item, "screen")));
        return status;
    }

    static bool Flag(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    static CallShortcut Shortcut(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int key) ? CallShortcut.Parse(key) : default;

    static string ToCss(Brush source)
    {
        var c = (source as SolidColorBrush)?.Color ?? Colors.Transparent;
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}";
    }

    // The WPF menus and the call page use the same setting, including when
    // switching the overlay before the WebView has finished loading.
    static event Action<bool>? OverlayChanged;
    static JsonElement CurrentSettings => settingsSnapshot ??= LoadSettings() is { ValueKind: JsonValueKind.Object } saved
        ? saved : JsonSerializer.SerializeToElement(new { });

    internal static bool OverlayEnabled => !CurrentSettings.TryGetProperty("overlay", out var value)
        || value.ValueKind != JsonValueKind.False;

    internal static void ToggleOverlay()
    {
        var settings = new Dictionary<string, JsonElement>();
        foreach (var item in CurrentSettings.EnumerateObject()) settings[item.Name] = item.Value;
        settings["overlay"] = JsonSerializer.SerializeToElement(!OverlayEnabled);
        StoreSettings(JsonSerializer.SerializeToElement(settings));
    }

    static void StoreSettings(JsonElement value)
    {
        var serialized = value.GetRawText();
        if (System.Text.Encoding.UTF8.GetByteCount(serialized) > 8192) return;
        bool before = OverlayEnabled;
        settingsSnapshot = value.Clone();
        settingsSave = settingsSave.ContinueWith(_ => SaveSettings(serialized), TaskScheduler.Default);
        if (before != OverlayEnabled) OverlayChanged?.Invoke(OverlayEnabled);
    }

    void SyncOverlay(bool enabled)
    {
        if (disposed || !ready) return;
        if (!enabled && !settingsOnly)
            receive(new CallBrowserEvent("overlay", null, null, false, false, false, [], 0));
        if (!disposed) Post(new { type = "set-overlay", enabled });
    }

    static JsonElement? LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile) || new FileInfo(SettingsFile).Length > 8192) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(SettingsFile));
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static void SaveSettings(string settings)
    {
        try
        {
            string path = SettingsFile;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            ChatIdentity.ReplaceFile(path, System.Text.Encoding.UTF8.GetBytes(settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void ReadKeys(Func<int, bool> isDown)
    {
        var state = shortcutInput.Read(isDown);
        long now = Environment.TickCount64;
        if (!state.Changed && (!state.Talking || now < nextTalkUpdate)) return;
        nextTalkUpdate = now + 100;
        long until = state.Talking ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 400 : 0;
        Post(new { type = "key-state", talk = state.Talking, toggle = state.ToggleMute, until });
    }

    static bool IsDown(int key) => GetAsyncKeyState(key) < 0;

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int virtualKey);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        OverlayChanged -= SyncOverlay;
        keys.Stop();
        pending.Clear();
        if (--openBrowsers == 0) environment = null;
        View.Dispose();
    }
}

sealed class LocalCallOverlay
{
    const double DefaultWidth = 220;
    readonly Window window;
    readonly Window callWindow;
    readonly WindowInteropHelper interop;
    readonly Border surface;
    readonly StackPanel rows;
    readonly string localName;
    readonly DispatcherTimer placement;
    readonly List<Participant> participants = new();
    CallOverlayOptions options = CallOverlayOptions.Default;

    internal bool IsVisible => window.IsVisible;

    internal LocalCallOverlay(Window callWindow, string localName)
    {
        this.callWindow = callWindow;
        this.localName = localName;
        window = new Window
        {
            Title = "Голосовой оверлей Orbit", WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
            AllowsTransparency = true, Topmost = true, ResizeMode = ResizeMode.NoResize, Background = Brushes.Transparent,
            SizeToContent = SizeToContent.Height, Width = DefaultWidth, WindowStartupLocation = WindowStartupLocation.Manual,
            FontFamily = new("Segoe UI"), Focusable = false, UseLayoutRounding = true, Opacity = 0
        };
        interop = new WindowInteropHelper(window);
        window.SourceInitialized += (_, _) => Native.MakeOverlayClickThrough(interop.Handle);
        window.DpiChanged += (_, _) => window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Place);
        window.SizeChanged += (_, _) => Place();
        surface = Surface(out rows);
        window.Content = surface;
        placement = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
        placement.Tick += (_, _) => Place();
    }

    void Place()
    {
        if (!window.IsVisible) return;
        nint anchor = options.FollowCall ? new WindowInteropHelper(callWindow).Handle : Native.GetForegroundWindow();
        if (anchor == 0) anchor = new WindowInteropHelper(callWindow).Handle;
        int padding = (int)Math.Round(16 * VisualTreeHelper.GetDpi(window).DpiScaleX);
        Native.PlaceOverlayAtWorkArea(interop.Handle, anchor, padding, options.Right, options.Bottom);
    }

    static Border Surface(out StackPanel list)
    {
        var plate = Panel(Chrome(ThemeTone.Window, "#182137"), 16, new Thickness(10, 9, 10, 10),
            Chrome(ThemeTone.Edge, "#635F84A9"));
        var content = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(3, 0, 3, 6) };
        var microphone = Glyph("\uE720", 12, OrbitPalette.Accent);
        DockPanel.SetDock(microphone, Dock.Right);
        header.Children.Add(microphone);
        header.Children.Add(Label("Голосовой чат", 11.5, Text, true));
        content.Children.Add(header);
        list = new StackPanel();
        content.Children.Add(list);
        plate.Child = content;
        return plate;
    }

    sealed class Participant
    {
        static readonly Brush SpeakingBackground = Chrome(ThemeTone.Selected, "#8C416583");
        static readonly Brush IdleBackground = Chrome(ThemeTone.Inset, "#40405271");
        readonly TextBlock initials = Label("", 11, Text, true);
        readonly TextBlock mic = Glyph("\uE720", 11, Muted);
        readonly TextBlock name = Label("", 12);
        CallOverlayRow? previous;

        internal Border Plate { get; } = Panel(IdleBackground, 9, new Thickness(5, 4, 7, 4), Brushes.Transparent);

        internal Participant()
        {
            Plate.Margin = new Thickness(0, 2, 0, 0);
            var row = new DockPanel();
            Plate.Child = row;
            var avatar = Panel(Chrome(ThemeTone.Control, "#59476285"), 7);
            avatar.Width = avatar.Height = 22;
            avatar.Margin = new Thickness(0, 0, 7, 0);
            initials.HorizontalAlignment = HorizontalAlignment.Center;
            avatar.Child = initials;
            row.Children.Add(avatar);
            mic.Margin = new Thickness(5, 0, 0, 0);
            DockPanel.SetDock(mic, Dock.Right);
            row.Children.Add(mic);
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            row.Children.Add(name);
        }

        internal void Update(CallOverlayRow state)
        {
            if (state == previous) return;
            if (state.Name != previous?.Name)
            {
                name.Text = state.Name;
                initials.Text = string.IsNullOrEmpty(state.Name) ? "•" : System.Globalization.StringInfo.GetNextTextElement(state.Name);
            }
            previous = state;
            bool active = state.Speaking && !state.Muted;
            var accent = OrbitPalette.Accent;
            Plate.Background = active ? SpeakingBackground : IdleBackground;
            Plate.BorderBrush = active ? accent : Brushes.Transparent;
            initials.Foreground = mic.Foreground = active ? accent : Muted;
            name.Foreground = state.Muted ? Muted : Text;
            mic.Text = state.Muted ? "\uEC54" : "\uE720";
            string status = state.Muted ? "микрофон выключен" : active ? "говорит" : "на связи";
            System.Windows.Automation.AutomationProperties.SetName(Plate, state.Name + " · " + status);
        }
    }

    internal static Border Preview(params CallOverlayRow[] states)
    {
        var surface = Surface(out var list);
        foreach (var state in states)
        {
            var participant = new Participant();
            participant.Update(state);
            list.Children.Add(participant.Plate);
        }
        return surface;
    }

    internal void Update(bool localMuted, bool localSpeaking, IEnumerable<CallOverlayRow> remote, CallOverlayOptions next)
    {
        var visible = remote.Prepend(new CallOverlayRow(localName, localMuted, localSpeaking));
        if (next.SpeakersOnly) visible = visible.Where(row => row.Speaking && !row.Muted);
        var current = visible.ToArray();
        if (current.Length == 0) { Hide(); return; }

        for (int i = current.Length; i < participants.Count; i++)
            participants[i].Plate.Visibility = Visibility.Collapsed;
        for (int i = 0; i < current.Length; i++)
        {
            if (i == participants.Count)
            {
                var participant = new Participant();
                participants.Add(participant);
                rows.Children.Add(participant.Plate);
            }
            participants[i].Update(current[i]);
            participants[i].Plate.Visibility = Visibility.Visible;
        }

        bool changed = next != options;
        if (next.Scale != options.Scale)
        {
            double scale = next.Scale / 100d;
            surface.LayoutTransform = new ScaleTransform(scale, scale);
            window.Width = DefaultWidth * scale;
        }
        options = next;

        if (!window.IsVisible)
        {
            window.Opacity = 0;
            window.Show();
            Place();
            placement.Start();
        }
        else if (changed) Place();
        window.Opacity = options.Opacity / 100d;
    }

    internal void Hide()
    {
        placement.Stop();
        if (window.IsVisible) window.Hide();
    }

    internal void Close()
    {
        placement.Stop();
        window.Close();
    }
}
