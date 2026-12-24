using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

sealed record CallPeerStatus(string Id, bool Muted, bool Speaking);
sealed record CallOverlayRow(string Name, bool Muted, bool Speaking);

sealed record CallBrowserEvent(string Type, string? Peer, string? Sdp, bool Show, bool LocalSpeaking,
    bool LocalMuted, IReadOnlyList<CallPeerStatus> Peers, int Revision);

sealed class LocalCallBrowser : IDisposable
{
    const string Origin = "https://orbit-call.internal";
    const string Page = Origin + "/";
    const string Policy = "default-src 'none'; script-src 'self'; style-src 'self'; media-src blob:; " +
        "connect-src 'none'; frame-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
    static readonly Dictionary<string, (string Name, string Type)> Resources = new()
    {
        [Page] = ("index.html", "text/html"),
        [Origin + "/call.css"] = ("call.css", "text/css"),
        [Origin + "/call.js"] = ("call.js", "text/javascript"),
        [Origin + "/call-quality.js"] = ("call-quality.js", "text/javascript"),
        [Origin + "/call-screen.js"] = ("call-screen.js", "text/javascript"),
        [Origin + "/call-actions.js"] = ("call-actions.js", "text/javascript"),
        [Origin + "/voice-filter.js"] = ("voice-filter.js", "text/javascript"),
        [Origin + "/voice-test.js"] = ("voice-test.js", "text/javascript")
    };

    static Task<CoreWebView2Environment>? environment;
    static Task settingsSave = Task.CompletedTask;
    static JsonElement? settingsSnapshot;
    static string SettingsFile => Path.Combine(Catalog.Data, "LocalChat", "call-settings.json");
    readonly Action<CallBrowserEvent> receive;
    readonly Action<string> fail;
    readonly Queue<string> pending = new();
    readonly string localName;
    readonly string remoteName;
    readonly bool personal;
    readonly bool settingsOnly;
    readonly DispatcherTimer keys;
    readonly CallShortcutInput shortcutInput = new();
    int microphoneTestRequest;
    long microphoneTestExpires;
    bool ready, disposed;

    internal WebView2CompositionControl View { get; } = new() { DefaultBackgroundColor = System.Drawing.Color.Transparent };
    internal event Action? Ready;

    internal LocalCallBrowser(string localName, string remoteName, bool personal, Action<CallBrowserEvent> receive,
        Action<string> fail, bool settingsOnly = false)
    {
        this.localName = localName;
        this.remoteName = remoteName;
        this.personal = personal;
        this.settingsOnly = settingsOnly;
        this.receive = receive;
        this.fail = fail;
        keys = new DispatcherTimer(DispatcherPriority.Background, View.Dispatcher) { Interval = TimeSpan.FromMilliseconds(35) };
        keys.Tick += (_, _) => ReadKeys();
    }

    internal async Task Initialize()
    {
        try
        {
            environment ??= CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(Catalog.Data, "CallRuntime"));
            var browserEnvironment = await environment;
            if (disposed) return;
            await View.EnsureCoreWebView2Async(browserEnvironment);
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
                if (!disposed && !args.IsSuccess) fail("Не удалось открыть интерфейс звонка.");
            };
            browser.ProcessFailed += (_, _) =>
            {
                if (!disposed) _ = View.Dispatcher.InvokeAsync(() => fail("Модуль звонка закрылся."));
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
            browser.Navigate(Page);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            COMException or WebView2RuntimeNotFoundException or DllNotFoundException)
        {
            if (environment?.IsFaulted == true) environment = null;
            if (!disposed) fail(ex is WebView2RuntimeNotFoundException
                ? "Для звонка нужен Microsoft Edge WebView2 Runtime." : "Не удалось открыть модуль звонка.");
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
                Post(new { type = "init", localName, remoteName, personal, settingsOnly, light = OrbitPalette.IsLight, palette, settings = settingsSnapshot ?? LoadSettings() });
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
            else if (ready && !settingsOnly && type == "keys")
            {
                if (shortcutInput.Configure(Shortcut(data, "talk"), Shortcut(data, "mute"), Flag(data, "editing"), IsDown))
                    Post(new { type = "key-state", talk = false, toggle = false });
                if (shortcutInput.Active) keys.Start(); else keys.Stop();
            }
            else if (ready && type == "settings")
            {
                if (data.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object &&
                    value.GetRawText() is { Length: <= 4096 } serialized)
                {
                    settingsSnapshot = value.Clone();
                    settingsSave = settingsSave.ContinueWith(_ => SaveSettings(serialized), TaskScheduler.Default);
                }
            }
            else if (ready && type is "offer" or "answer" or "repair-offer" or "repair-answer" or "connected" or "disconnected" or
                "failed" or "end" or "overlay" or "mute-state" or
                "ask-help" or "accept-help" or "launch-help" or "close-help" or "send-help-invitation")
            {
                string? sdp = data.TryGetProperty("sdp", out var field) && field.ValueKind == JsonValueKind.String
                    ? field.GetString() : null;
                int revision = data.TryGetProperty("revision", out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt32(out int parsed) ? parsed : 0;
                receive(new CallBrowserEvent(type, StringField(data, "peer"), sdp, Flag(data, "show"),
                    Flag(data, "localSpeaking"), Flag(data, "localMuted"), ReadPeers(data), revision));
            }
        }
        catch (JsonException) { }
    }

    static string? StringField(JsonElement data, string field) =>
        data.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static IReadOnlyList<CallPeerStatus> ReadPeers(JsonElement data)
    {
        if (!data.TryGetProperty("peers", out var peers) || peers.ValueKind != JsonValueKind.Array ||
            peers.GetArrayLength() > LocalMessenger.GroupMemberLimit - 1) return Array.Empty<CallPeerStatus>();
        var status = new List<CallPeerStatus>();
        foreach (var item in peers.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && StringField(item, "id") is { Length: 64 } id)
                status.Add(new CallPeerStatus(id, Flag(item, "muted"), Flag(item, "speaking")));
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

    static JsonElement? LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile) || new FileInfo(SettingsFile).Length > 4096) return null;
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

    void ReadKeys()
    {
        var state = shortcutInput.Read(IsDown);
        if (state.Changed) Post(new { type = "key-state", talk = state.Talking, toggle = state.ToggleMute });
    }

    static bool IsDown(int key) => GetAsyncKeyState(key) < 0;

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int virtualKey);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        keys.Stop();
        pending.Clear();
        View.Dispose();
    }
}

sealed class LocalCallOverlay
{
    readonly Window window;
    readonly StackPanel rows;
    readonly string localName;
    CallOverlayRow[] previous = Array.Empty<CallOverlayRow>();

    internal LocalCallOverlay(string localName)
    {
        this.localName = localName;
        window = new Window
        {
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true,
            Topmost = true, ResizeMode = ResizeMode.NoResize, Background = Brushes.Transparent,
            SizeToContent = SizeToContent.Height, Width = 220, WindowStartupLocation = WindowStartupLocation.Manual,
            FontFamily = new("Segoe UI"), Focusable = false
        };
        window.SourceInitialized += (_, _) => Native.MakeOverlayClickThrough(new WindowInteropHelper(window).Handle);
        window.Content = Surface(out rows);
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

    static Border Participant(CallOverlayRow state)
    {
        var accent = OrbitPalette.Accent;
        bool active = state.Speaking && !state.Muted;
        var background = Chrome(active ? ThemeTone.Selected : ThemeTone.Inset, active ? "#674B6E9C" : "#40405271");
        var plate = Panel(background, 9, new Thickness(5, 4, 7, 4), active ? accent : null);
        plate.Margin = new Thickness(0, 2, 0, 0);
        var row = new DockPanel();
        plate.Child = row;
        var avatar = Panel(Chrome(ThemeTone.Control, "#59476285"), 7);
        avatar.Width = avatar.Height = 22;
        avatar.Margin = new Thickness(0, 0, 7, 0);
        var initials = Label(string.IsNullOrEmpty(state.Name)
            ? "•" : System.Globalization.StringInfo.GetNextTextElement(state.Name), 11, active ? accent : Text, true);
        initials.HorizontalAlignment = HorizontalAlignment.Center;
        initials.VerticalAlignment = VerticalAlignment.Center;
        avatar.Child = initials;
        row.Children.Add(avatar);

        var mic = Glyph(state.Muted ? "\uE198" : "\uE720", 11, active ? accent : Muted);
        mic.VerticalAlignment = VerticalAlignment.Center;
        mic.Margin = new Thickness(5, 0, 0, 0);
        DockPanel.SetDock(mic, Dock.Right);
        row.Children.Add(mic);
        var name = Label(state.Name, 12, state.Muted ? Muted : Text, active);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(name);
        string status = state.Muted ? "микрофон выключен" : active ? "говорит" : "на связи";
        System.Windows.Automation.AutomationProperties.SetName(plate, state.Name + " · " + status);
        return plate;
    }

    internal static Border Preview(params CallOverlayRow[] states)
    {
        var surface = Surface(out var list);
        foreach (var state in states) list.Children.Add(Participant(state));
        return surface;
    }

    internal void Update(bool localMuted, bool localSpeaking, IEnumerable<CallOverlayRow> remote)
    {
        var current = remote.Prepend(new CallOverlayRow(localName, localMuted, localSpeaking)).ToArray();
        if (!current.SequenceEqual(previous))
        {
            while (rows.Children.Count > current.Length) rows.Children.RemoveAt(rows.Children.Count - 1);
            for (int i = 0; i < current.Length; i++)
            {
                if (i >= rows.Children.Count) rows.Children.Add(Participant(current[i]));
                else if (current[i] != previous[i])
                {
                    rows.Children.RemoveAt(i);
                    rows.Children.Insert(i, Participant(current[i]));
                }
            }
            previous = current;
        }
        if (window.IsVisible) return;
        window.Left = SystemParameters.WorkArea.Right - window.Width - 16;
        window.Top = SystemParameters.WorkArea.Top + 85;
        window.Show();
    }

    internal void Hide() => window.Hide();
    internal void Close() => window.Close();
}
