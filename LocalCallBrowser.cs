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
        [Origin + "/voice-filter.js"] = ("voice-filter.js", "text/javascript")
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
                args.State = ready && !settingsOnly && (args.Uri is Page or Origin) &&
                    (args.PermissionKind is CoreWebView2PermissionKind.Microphone or CoreWebView2PermissionKind.Camera)
                    ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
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
                    ["surface"] = ToCss(Chrome(ThemeTone.Surface, "#A72C3B55")),
                    ["inset"] = ToCss(Chrome(ThemeTone.Inset, "#7D1B2740")),
                    ["control"] = ToCss(Chrome(ThemeTone.Control, "#50476285")),
                    ["text"] = ToCss(Text), ["muted"] = ToCss(Muted), ["accent"] = ToCss(OrbitPalette.Accent),
                    ["edge"] = ToCss(Line), ["ink"] = ToCss(Dark)
                };
                Post(new { type = "init", localName, remoteName, personal, settingsOnly, palette, settings = settingsSnapshot ?? LoadSettings() });
                Ready?.Invoke();
                while (pending.TryDequeue(out var command)) View.CoreWebView2.PostWebMessageAsJson(command);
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
    readonly StackPanel rows = new();
    readonly string localName;
    CallOverlayRow[] previous = Array.Empty<CallOverlayRow>();

    internal LocalCallOverlay(string localName)
    {
        this.localName = localName;
        window = new Window
        {
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true,
            Topmost = true, ResizeMode = ResizeMode.NoResize, Background = Brushes.Transparent,
            SizeToContent = SizeToContent.Height, Width = 195, WindowStartupLocation = WindowStartupLocation.Manual,
            FontFamily = new("Segoe UI"), Focusable = false
        };
        window.SourceInitialized += (_, _) => Native.MakeOverlayClickThrough(new WindowInteropHelper(window).Handle);
        var plate = Panel(Chrome(ThemeTone.Window, "#182137"), 14, new Thickness(12, 9, 12, 10),
            Chrome(ThemeTone.Edge, "#635F84A9"));
        var stack = new StackPanel();
        stack.Children.Add(Label("Голосовой чат", 11, Muted, true));
        stack.Children.Add(rows);
        plate.Child = stack;
        window.Content = plate;
    }

    static TextBlock Participant(StackPanel stack)
    {
        var name = Label("", 12, Text, true);
        name.Margin = new Thickness(0, 3, 0, 0);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        stack.Children.Add(name);
        return name;
    }

    internal void Update(bool localMuted, bool localSpeaking, IEnumerable<CallOverlayRow> remote)
    {
        var current = remote.Prepend(new CallOverlayRow(localName, localMuted, localSpeaking)).ToArray();
        if (!current.SequenceEqual(previous))
        {
            rows.Children.Clear();
            foreach (var status in current) Set(Participant(rows), status.Name, status.Speaking, status.Muted);
            previous = current;
        }
        if (window.IsVisible) return;
        window.Left = SystemParameters.WorkArea.Right - window.Width - 16;
        window.Top = SystemParameters.WorkArea.Top + 85;
        window.Show();
    }

    static void Set(TextBlock row, string name, bool speaking, bool muted)
    {
        row.Text = (muted ? "○  " : speaking ? "●  " : "·  ") + name + (muted ? " · выкл." : "");
        row.Foreground = muted ? Muted : speaking ? OrbitPalette.Accent : Text;
    }

    internal void Hide() => window.Hide();
    internal void Close() => window.Close();
}
