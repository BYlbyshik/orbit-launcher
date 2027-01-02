using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using static Orbit.Visuals;

namespace Orbit;

// Never send a token to the shell, an external browser or diagnostics.
sealed class TransportAddress
{
    internal string Root { get; }
    readonly string origin;
    TransportAddress(string root, string host) { Root = root; origin = host; }

    internal static TransportAddress? Parse(string? line)
    {
        if (line is not { Length: <= 96 } || !Uri.TryCreate(line, UriKind.Absolute, out var address) ||
            address.Port is < 1 or > 65535) return null;
        string host = $"http://127.0.0.1:{address.Port}";
        if (!line.StartsWith(host + "/", StringComparison.Ordinal) || !line.EndsWith('/') ||
            line.Length != host.Length + 50 || !line[(host.Length + 1)..^1].All(Uri.IsHexDigit)) return null;
        return new(line, host);
    }

    internal TransportAddress? Peer(string ticket) =>
        ticket.Length == 24 && ticket.All(char.IsAsciiHexDigitLower) && !Root.Contains("/peer/",StringComparison.Ordinal)
            ? new(Root + "peer/" + ticket + "/",origin) : null;

    internal bool OwnsOrigin(string source) => source == Root || source == origin || source == origin + "/";
    internal bool OwnsBlob(string address)
    {
        string prefix = "blob:" + origin + "/";
        return address.Length == prefix.Length + 36 && address.StartsWith(prefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(address.AsSpan(prefix.Length), "D", out _);
    }

    internal bool Allows(string method, string address)
    {
        if (!address.StartsWith(Root, StringComparison.Ordinal)) return method == "GET" && OwnsBlob(address);
        if (method == "POST" && Root.Contains("/peer/", StringComparison.Ordinal) && address[Root.Length..] == "network") return false;
        return (method, address[Root.Length..]) switch
        {
            ("GET", "" or "state" or "exchange" or "extensions" or "network" or "licenses") => true,
            ("POST", "command" or "extensions" or "network" or "bulk") => true,
            _ => false
        };
    }
}

// A file choice is issued only from a trusted gesture in the current document.
// Data supplied by the page can suggest a leaf name, never a path or a folder.
sealed class TransportFileChoice
{
    internal int Link { get; }
    internal bool Accept { get; }
    internal string SuggestedName { get; }
    readonly string session, id;

    TransportFileChoice(int link, bool accept, string session, string id, string name)
    {
        Link = link;
        Accept = accept;
        this.session = session;
        this.id = id;
        SuggestedName = SafeName(name) ? name : "Orbit-файл.bin";
    }

    static bool LowerHex(string value, int length) =>
        value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    static bool SafeName(string name)
    {
        if (name.Length is 0 or > 180 || name != name.Trim() || name[0] == '.' || name[^1] == '.' ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)) return false;
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[^1]))) return false;
        return Path.GetExtension(name).ToLowerInvariant() is not (".lnk" or ".url" or ".scf");
    }

    internal static TransportFileChoice? Parse(string? packet, string document)
    {
        if (packet is not { Length: > 0 and <= 360 } || document.Length != 32) return null;
        string[] fields = packet.Split('|');
        if (fields.Length != 7 || fields[0] != "bulk1" || fields[1] != document ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out int link) ||
            !LowerHex(fields[4], 24)) return null;
        bool accept = fields[3] == "accept";
        if (accept ? !LowerHex(fields[5], 32) : fields[3] != "choose" || fields[5] != "" || fields[6] != "")
            return null;
        return new(link, accept, fields[4], fields[5], fields[6]);
    }

    internal byte[]? Encode(string selectedPath, bool overwrite)
    {
        // Never allow an implicit network share, device namespace, stream name or
        // directory traversal. The only caller passes the native dialog result.
        if (selectedPath.Length is < 4 or > 8192 || !char.IsAsciiLetter(selectedPath[0]) ||
            selectedPath[1] != ':' || selectedPath[2] != '\\' ||
            selectedPath.AsSpan(3).IndexOfAny(':', '/', '\0') >= 0 ||
            selectedPath.Any(char.IsControl) || Path.GetFileName(selectedPath).Length == 0 ||
            Path.GetFullPath(selectedPath) != selectedPath) return null;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Action = Accept ? "accept" : "choose", Session = session, ID = id, Path = selectedPath,
            Overwrite = Accept && overwrite
        });
        Array.Resize(ref payload, payload.Length + 1);
        payload[^1] = (byte)'\n';
        return payload;
    }
}

sealed class TransportSession
{
    internal const string Resource = "Orbit.Transport.Host";
    internal string PickerTag { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    // A close and immediate reopen must never have two writers in the same profile.
    static readonly SemaphoreSlim directWriter = new(1, 1), groupWriter = new(1, 1);
    static readonly object imageLock = new();
    readonly SemaphoreSlim writer;
    readonly bool group;
    readonly Guid groupSlot;
    readonly Channel<byte[]> input = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false
    });
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource<TransportAddress?> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<TransportAddress?> Ready => ready.Task;
    internal Task Ended { get; }
    internal TransportSession(bool group = false, Guid groupSlot = default)
    {
        this.group = group;
        this.groupSlot = groupSlot;
        writer = group ? groupWriter : directWriter;
        Ended = Task.Run(Run);
    }
    internal void Stop() => stop.Cancel();

    internal bool Submit(TransportFileChoice choice, string selectedPath, bool overwrite)
    {
        if (stop.IsCancellationRequested || Ended.IsCompleted ||
            !Ready.IsCompletedSuccessfully || Ready.Result == null) return false;
        byte[]? frame = choice.Encode(selectedPath, overwrite);
        if (frame == null) return false;
        if (input.Writer.TryWrite(frame)) return true;
        CryptographicOperations.ZeroMemory(frame);
        return false;
    }

    // One writer, one pending choice at most. A slow reader must neither block
    // the WPF dispatcher nor keep the child alive indefinitely during shutdown.
    async Task Pump(StreamWriter destination)
    {
        try
        {
            await foreach (var frame in input.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                try
                {
                    stop.Token.ThrowIfCancellationRequested();
                    await destination.BaseStream.WriteAsync(frame.AsMemory(), stop.Token).ConfigureAwait(false);
                    await destination.BaseStream.FlushAsync(stop.Token).ConfigureAwait(false);
                }
                finally { CryptographicOperations.ZeroMemory(frame); }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            stop.Cancel();
        }
        finally
        {
            input.Writer.TryComplete();
            while (input.Reader.TryRead(out var frame)) CryptographicOperations.ZeroMemory(frame);
            try { destination.Close(); } catch (IOException) { }
        }
    }

    internal static FileStream OpenVerified(string cache, Stream source)
    {
        // Both profiles can start at once and share the same verified executable.
        lock (imageLock) return OpenImage(cache, source);
    }

    static FileStream OpenImage(string cache, Stream source)
    {
        byte[] expected = SHA256.HashData(source);
        string directory = Path.Combine(cache, Convert.ToHexString(expected));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "OrbitTransport.exe");
        FileStream? Verify()
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (file.Length == source.Length && SHA256.HashData(file).AsSpan().SequenceEqual(expected))
                    return file;
            }
            catch { file.Dispose(); throw; }
            file.Dispose();
            return null;
        }
        if (Verify() is { } cached) return cached;
        string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            source.Position = 0;
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                source.CopyTo(output);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
        return Verify() ?? throw new InvalidDataException();
    }

    Process Launch(CancellationToken token)
    {
        if (!OrbitComponents.Transport) throw new InvalidOperationException("Messenger отключён в установщике.");
        string folder = group ? NetworkSlot.Folder(groupSlot) : Path.Combine(Catalog.Data,"Transport");
        Directory.CreateDirectory(folder);
        using var source = typeof(TransportSession).Assembly.GetManifestResourceStream(Resource) ?? throw new FileNotFoundException();
        using var binary = OpenVerified(Path.Combine(Catalog.Data, "Cache", "Transport"), source);
        token.ThrowIfCancellationRequested();
        // Keep the verified image open without write/delete sharing through CreateProcess.
        return Process.Start(new ProcessStartInfo(binary.Name)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
            StandardInputEncoding = new UTF8Encoding(false), Arguments = group ? "--group" : "",
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        }) ?? throw new InvalidOperationException();
    }

    async Task Run()
    {
        bool held = false;
        try
        {
            await writer.WaitAsync(stop.Token).ConfigureAwait(false);
            held = true;
            OrbitDiagnostics.Record("transport","host-start");
            using var process = Launch(stop.Token);
            var pump = Pump(process.StandardInput);
            try
            {
                _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15), stop.Token).ConfigureAwait(false);
                var address = TransportAddress.Parse(line);
                if (address == null || stop.IsCancellationRequested)
                {
                    OrbitDiagnostics.Record("transport","host-start",stop.IsCancellationRequested ? "cancelled" : "bad-address");
                    return;
                }
                OrbitDiagnostics.Record("transport","host-ready");
                _ = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                ready.TrySetResult(address);
                await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            }
            finally
            {
                // EOF is the host's normal shutdown. Only end our own unresponsive child.
                input.Writer.TryComplete();
                if (!process.HasExited)
                {
                    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        if (!process.HasExited) process.Kill();
                        await process.WaitForExitAsync().ConfigureAwait(false);
                    }
                }
                await pump.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception or OperationCanceledException or TimeoutException or CryptographicException or InvalidDataException)
        { if (!stop.IsCancellationRequested) OrbitDiagnostics.Failure("transport","host",ex); }
        finally
        {
            OrbitDiagnostics.Record("transport","host-end",stop.IsCancellationRequested ? "stopped" : "unexpected");
            ready.TrySetResult(null);
            if (held) writer.Release();
        }
    }
}

internal sealed record TransportState(string Key, bool Verified, string Phase, bool Paused, bool Muted,
    bool CanMute, bool Video, int Unread, bool PhoneReady = false, Guid? PhoneDevice = null)
{
    internal static readonly TransportState Empty = new("", false, "idle", false, false, false, false, 0);
    internal bool HasCall => Phase is "ringing" or "dialing" or "connecting" or "connected";
    internal bool Ringing => Phase == "ringing";
}

sealed partial class OrbitSession
{
    TransportWindow? transportWindow;

    void OpenCommunicationCenter()
    {
        if (exiting || preview || !OrbitComponents.Transport) return;
        if (DirectState.Ringing || DirectState.Unread > 0 && dockUnread == 0) { OpenMessenger(); return; }
        if (transportWindow is { HasVisitedPage: true } center)
        {
            HideLauncherImmediately();
            center.ReturnToPage();
        }
        else ChatFromMenu();
    }

    void RefreshCenter() => transportWindow?.RefreshCalls(dockUnread, localCall != null);

    void OpenMessenger()
    {
        if (!OrbitComponents.Transport) return;
        if (!TransportWindow.Available) { ChatFromMenu(); return; }
        if (preview || exiting) return;
        HideLauncherImmediately();
        ConnectionCenter().OpenCurrentThread();
    }

    TransportWindow ConnectionCenter()
    {
        if (transportWindow is null)
        {
            transportWindow = new TransportWindow(launcher.FontFamily, ChatFromMenu);
            transportWindow.SettingsRequested = OpenTransportSettings;
            ConnectDirectory(transportWindow);
            transportWindow.AttachCallControls(CallControls());
            RefreshCenter();
            transportWindow.CanStartMedia = () => localCall is null;
            transportWindow.Changed += DirectLinkChanged;
            transportWindow.Closing += (_, e) =>
            {
                if (exiting || transportWindow is not { IsVisible:true } center) return;
                if (localCall is { InCenter:true } || center.DisplayState.HasCall)
                {
                    if (MessageBox.Show(center, "Завершить звонок и закрыть окно? Если выбрать «Нет», разговор продолжится в фоне.",
                        "Звонок Orbit", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes) return;
                }
                else if (!OrbitComponents.TransportOnly) return;
                e.Cancel = true;
                center.Hide();
            };
            transportWindow.DirectFocused += () =>
            {
                if (DirectState is { Ringing: true } call) DismissDirectNotice(call.Key);
            };
            transportWindow.Closed += (_, _) =>
            {
                transportWindow = null;
                DirectLinkChanged();
            };
        }
        return transportWindow;
    }
}

sealed partial class TransportWindow : Window
{
    internal static readonly bool Available =
        OrbitComponents.Transport &&
        typeof(TransportSession).Assembly.GetManifestResourceInfo(TransportSession.Resource) != null &&
        typeof(TransportWindow).Assembly.GetManifestResourceInfo("Orbit.Transport.Bridge") != null;

    readonly Grid stage = new();
    readonly StackPanel prompt = new() { VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24), MaxWidth = 350 };
    readonly TextBlock message = Label("", 15, Text, true);
    readonly Button retry;
    readonly Button runtimeHelp;
    readonly Queue<Action> requests = new();
    TransportSession? session;
    WebView2CompositionControl? view;
    bool closed, ready, prompting, suspended;

    // Keep signalling and notifications alive while letting WebView2 trim
    // idle documents. Calls and visible pages always get the normal budget.
    sealed class BrowserBudget
    {
        readonly System.Windows.Threading.DispatcherTimer idle = new() { Interval = TimeSpan.FromSeconds(25) };
        WebView2CompositionControl? page;
        bool low;

        internal BrowserBudget()
        {
            idle.Tick += (_,_) => { idle.Stop(); Apply(true); };
        }

        internal void Update(WebView2CompositionControl? current, bool active)
        {
            if (page != current)
            {
                idle.Stop();
                page = current;
                low = false;
            }
            if (page == null) return;
            if (active)
            {
                idle.Stop();
                if (low) Apply(false);
            }
            else if (!low && !idle.IsEnabled) idle.Start();
        }

        void Apply(bool reduce)
        {
            if (page == null) return;
            try
            {
                page.CoreWebView2.MemoryUsageTargetLevel = reduce
                    ? CoreWebView2MemoryUsageTargetLevel.Low : CoreWebView2MemoryUsageTargetLevel.Normal;
                low = reduce;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or NotImplementedException or NotSupportedException)
            { /* An older WebView2 runtime can keep its own budget. */ }
        }
    }

    readonly BrowserBudget directBudget = new();
    void RefreshDirectBudget() => directBudget.Update(ready ? view : null, Showing || State.HasCall);

    internal TransportState State { get; private set; } = TransportState.Empty;
    internal event Action? Changed;
    internal Func<bool>? CanStartMedia { get; set; }
    bool MediaAvailable => CanStartMedia?.Invoke() != false && ActiveRoomCall == null;
    string? noteTag;
    bool CanRecord => State.Verified && !State.HasCall && !State.Paused && MediaAvailable;
    void StopNote()
    {
        if (noteTag is null) return;
        noteTag=null;
        Post("note-stop");
    }
    internal DirectPhoneRelay Phone { get; }
    internal void RefreshMediaAccess()
    {
        RefreshRoomControls();
        Phone.Check();
        if (!MediaAvailable) StopNote();
        Post(MediaAvailable ? "available" : "busy");
    }
    int link = -1, generation = -1, received;
    bool showCall;

    void UpdateState(TransportState next)
    {
        var previous=State;
        State=next;
        Phone.Check(false);
        State=next with { PhoneDevice=Phone.Device };
        if (previous.Key!=State.Key || (noteTag!=null && !CanRecord)) StopNote();
        if (previous.HasCall != State.HasCall) RefreshDirectBudget();
        if (previous!=State) { DrawTabs(); InboxChanged(); Changed?.Invoke(); RefreshRoomControls(); }
    }

    // The status packet is metadata only. Phone SDP has a separate, bounded
    // path scoped to the current document, verified pair, call and bridge.
    // The WPF key stays in this process and is never the transport/session ID.
    void ReadStatus(string? value, RoomPage? room = null)
    {
        int priorLink = room?.Pair ?? link, priorCall = room?.Call ?? generation, priorTotal = room?.Count ?? received;
        var priorState = room?.Status ?? State;
        if (value is not { Length: > 0 and <= 72 }) return;
        string[] fields = value.Split('|');
        static bool Number(string field, out int result) =>
            int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out result);
        if (fields.Length != 6 || fields[0] != "direct1" ||
            !Number(fields[1], out int pair) || !Number(fields[2], out int call) ||
            !Number(fields[4], out int flags) || !Number(fields[5], out int total) ||
            pair < priorLink || call < priorCall || flags > 63 ||
            (pair == priorLink ? total < priorTotal : call <= priorCall)) return;

        string phase = fields[3];
        if (phase is not ("idle" or "ringing" or "dialing" or "connecting" or "connected")) return;
        bool verified = (flags & 1) != 0, paused = (flags & 2) != 0, muted = (flags & 4) != 0,
            canMute = (flags & 8) != 0, video = (flags & 16) != 0;
        if ((!verified && (phase != "idle" || flags != 0)) || (muted && !canMute) ||
            (phase is "idle" or "ringing" && canMute) || (phase == "idle" && video)) return;

        bool samePair = pair == priorLink;
        if (room != null)
        {
            if (room.Hold != null && (!samePair || call != priorCall || !verified ||
                !(phase == "connected" || (phase == "connecting" && paused))))
            {
                // Never replace a suspended call with a new one. Avoid disposing
                // the WebView inside its own message callback.
                room.Ready = false;
                Dispatcher.InvokeAsync(() => EndHeldRoom(room));
                return;
            }
            string roomKey = call == priorCall && samePair ? priorState.Key : Guid.NewGuid().ToString("N");
            room.Pair = pair;
            room.Call = call;
            room.Count = total;
            room.Status = new TransportState(roomKey, verified, phase, paused, muted, canMute, video, 0);
            if (verified && phase == "connected") room.ConnectedKey = roomKey;
            else if (!room.CanHold) room.ConnectedKey = null;
            if (room.Status != priorState) RoomCallChanged(room);
            return;
        }
        bool refreshPeers = !samePair || State.Verified != verified || State.Paused != paused;
        int unread = !verified || (Showing && IsActive) ? 0 :
            samePair ? State.Unread + (total - received) : total;
        string key = call == generation && samePair ? State.Key : Guid.NewGuid().ToString("N");
        link = pair;
        generation = call;
        received = total;
        bool phoneReady=(flags & 32)!=0 && verified && !paused && phase=="connected" && canMute;
        UpdateState(new TransportState(key, verified, phase, paused, muted, canMute, video, unread, phoneReady));
        if (!samePair) pairedName = null;
        if (!samePair || !verified) pairedContact = null;
        if (!samePair || State.Verified != priorState.Verified || (verified && priorState.Paused && !paused))
            DirectConversationChanged();
        if (refreshPeers) { RefreshPairChat(); RefreshNetworkDirectory(); }
    }

    bool Post(string command)
    {
        if (!ready || session is not { } active || active.Ended.IsCompleted ||
            view is not { } page || !active.Ready.IsCompletedSuccessfully) return false;
        try
        {
            if (page.CoreWebView2.Source != active.Ready.Result?.Root) return false;
            page.CoreWebView2.PostWebMessageAsString("direct1|" + command);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { return false; }
    }

    internal bool TryControl(string key, string action)
    {
        var state = DisplayState;
        if (!state.Verified || !state.HasCall || key != state.Key) return false;
        bool allowed = action switch
        {
            "mute" => state.CanMute && !state.Muted,
            "unmute" => state.CanMute && state.Muted && !state.Paused && MediaAvailable,
            "decline" => state.Ringing,
            "end" => !state.Ringing,
            _ => false
        };
        // Recheck the two epochs and the target state inside the document too.
        if (ActiveRoomCall is { } room && room.Status.Key == key)
        {
            if (room.Hold != null) return action == "end" && EndHeldRoom(room);
            return allowed && room.Send(FormattableString.Invariant($"{room.Pair}|{room.Call}|{action}"));
        }
        return allowed && Post(FormattableString.Invariant($"{link}|{generation}|{action}"));
    }

    internal void PresentCall()
    {
        if (ActiveRoomCall is { } room && room.Status.Key == DisplayState.Key)
        {
            SelectThread(room.Key);
            BringForward();
            room.Send("show");
            return;
        }
        Present();
        showCall = !Post("show");
    }

    static System.Drawing.Color PageBackground
    {
        get
        {
            var c = Chrome(ThemeTone.Window, "#20263F").Color;
            return System.Drawing.Color.FromArgb(c.R, c.G, c.B);
        }
    }

    // Only opaque hex colours and two flags cross the local boundary.
    // No profile, filesystem, paint strings or wallpaper path are exposed.
    internal static string PageColors()
    {
        static string Tone(ThemeTone role, string fallback) => OrbitSession.Hex(Chrome(role, fallback).Color);
        return string.Join('|', OrbitPalette.IsLight ? "light" : "dark", OrbitPalette.MotionEnabled ? "1" : "0",
            Tone(ThemeTone.Window, "#20263F"), Tone(ThemeTone.Surface, "#2C3B55"),
            Tone(ThemeTone.Control, "#384866"), Tone(ThemeTone.Inset, "#171F34"),
            Tone(ThemeTone.Text, "#F2F4FF"), Tone(ThemeTone.Muted, "#BCC5DB"),
            OrbitSession.Hex(OrbitPalette.Accent.Color), Tone(ThemeTone.AccentInk, "#13162A"),
            Tone(ThemeTone.Edge, "#7489A8"), Tone(ThemeTone.Danger, "#FFABB1"));
    }

    void SendPalette()
    {
        if (!closed && IsLoaded) Native.SetDarkTitle(this, !OrbitPalette.IsLight);
        foreach (var room in roomPages.Values) room.Send("palette|" + PageColors());
        if (closed || !ready || view is null) return;
        Post("palette|" + PageColors());
    }

    void UpdateForeground()
    {
        RefreshDirectBudget();
        bool foreground = Showing && IsActive;
        if (foreground && State.Ringing) DirectFocused?.Invoke();
        RefreshMediaAccess();
        Post(foreground ? "foreground" : "background");
        if (foreground && State.Unread != 0) UpdateState(State with { Unread = 0 });
    }

    internal TransportWindow(FontFamily font, Action local)
    {
        Phone=new DirectPhoneRelay(()=>State,
            json=>Post("phone|"+this.link+"|"+generation+"|"+json),
            ()=>{State=State with {PhoneDevice=Phone?.Device};Changed?.Invoke();});
        Title = "Orbit Messenger";
        Icon = OrbitComponents.MessengerIcon;
        FontFamily = font;
        Background = Chrome(ThemeTone.Window, "#161421");
        Foreground = Text;
        var work = SystemParameters.WorkArea;
        MinWidth = 374;
        MinHeight = 394;
        Width = Math.Clamp(work.Width * .78, Math.Min(904, work.Width), 1230);
        Height = Math.Clamp(work.Height * .84, Math.Min(644, work.Height), 884);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SourceInitialized += (_, _) => Native.SetDarkTitle(this, !OrbitPalette.IsLight);

        Content = BuildCenter(local);
        prompt.Children.Add(Glyph("\uE968", 31, OrbitPalette.Accent));
        message.Margin = new Thickness(0, 14, 0, 0);
        message.TextWrapping = TextWrapping.Wrap;
        message.TextAlignment = TextAlignment.Center;
        prompt.Children.Add(message);
        runtimeHelp = WebView2Recovery.HelpButton();
        runtimeHelp.HorizontalAlignment = HorizontalAlignment.Center;
        runtimeHelp.Margin = new Thickness(0, 16, 0, 0);
        runtimeHelp.Visibility = Visibility.Collapsed;
        prompt.Children.Add(runtimeHelp);
        retry = Button(Label("Повторить", 13, Dark, true), Open, OrbitPalette.Accent);
        retry.HorizontalAlignment = HorizontalAlignment.Center;
        retry.Margin = new Thickness(0, 16, 0, 0);
        prompt.Children.Add(retry);
        stage.Children.Add(prompt);
        Loaded += (_, _) => { if (!closed && !networkVisible && !localVisible && session is null) Open(); };
        OrbitPalette.Changed += SendPalette;
        IsVisibleChanged += (_, _) => UpdateVisibility();
        StateChanged += (_, _) => UpdateVisibility();
        Activated += (_, _) => UpdateForeground();
        Deactivated += (_, _) => UpdateForeground();
        Closed += (_, _) =>
        {
            closed = true;
            signalLifetime.Cancel();
            signalLifetime.Dispose();
            OrbitPalette.Changed -= SendPalette;
            ClearDraft();
            DropRoomViews();
            network?.Close();
            Stop();
        };
    }

    internal void Present()
    {
        SelectPage(false);
        BringForward();
    }

    void BringForward()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (!networkVisible && !localVisible && ready) view?.Focus();
    }

    // The parent's visibility notification can precede inheritance by its children.
    bool Showing => !closed && IsVisible && !networkVisible && !localVisible &&
        pages.Visibility == Visibility.Visible && WindowState != WindowState.Minimized;

    async void UpdateVisibility()
    {
        UpdateForeground();
        if (!Showing) { StopNote(); suspended = true; return; }
        if (!suspended) return;
        suspended = false;
        // OrbitCall.background is mobile-only and terminates the call. Keep
        // the same WebView and the same media tracks alive on desktop.
        if (ready && view is { } page)
        {
            try { await page.CoreWebView2.ExecuteScriptAsync("window.OrbitTransport?.refresh()"); }
            catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
        }
    }

    void RestoreDirectStage()
    {
        if (networkVisible || localVisible) stage.Visibility = Visibility.Collapsed;
        stage.Opacity = 1;
        stage.IsHitTestVisible = true;
    }

    void Stop()
    {
        directBudget.Update(null,false);
        RestoreDirectStage();
        TrimChats(false);
        pairedContact = null;
        ready = false;
        noteTag=null;
        session?.Stop();
        session = null;
        link = generation = -1;
        received = 0;
        showCall = false;
        UpdateState(TransportState.Empty);
        if (RemoteSelected && !networkVisible && !closed) ReturnToChats();
        RefreshNetworkDirectory();
        if (view is not { } page) return;
        view = null;
        stage.Children.Remove(page);
        page.Dispose();
    }

    void Fail(TransportSession active, string reason, bool runtimeFailure = false)
    {
        if (closed || session != active) return;
        prepareKind = null;
        if (pending is { Network: false }) FinishDraft("Не удалось открыть личную связь.");
        Stop();
        stage.Background = Background;
        message.Text = reason;
        runtimeHelp.Visibility = runtimeFailure ? Visibility.Visible : Visibility.Collapsed;
        prompt.Visibility = retry.Visibility = Visibility.Visible;
    }

    async void Open()
    {
        if (closed || session != null) return;
        message.Text = "Открываем подключение…";
        stage.Background = Background;
        retry.Visibility = runtimeHelp.Visibility = Visibility.Collapsed;
        var active = session = new TransportSession();
        try
        {
            var endpoint = await active.Ready;
            if (session != active) return;
            if (endpoint == null)
            {
                Fail(active, "Не удалось запустить прямую связь. Локальные чаты по-прежнему доступны.");
                return;
            }
            _ = ObserveExit(active);
            await LoadPage(active,endpoint,null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
        { Fail(active,"Не удалось открыть подключение."); }
    }

    async Task LoadPage(TransportSession active, TransportAddress endpoint, RoomPage? room)
    {
        bool Current() => room != null ? CurrentRoom(room) : !closed && session == active;
        bool creatingView = true;
        try
        {
            var environment = await WebViewRuntimeSupport.OpenAsync(Path.Combine(Catalog.Data, "TransportRuntime"));
            if (!Current()) return;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            var page = new WebView2CompositionControl
            {
                DefaultBackgroundColor = PageBackground,
                AllowExternalDrop = false, IsHitTestVisible = false
            };
            if (room == null) { view=page; stage.Children.Insert(0, page); }
            else { room.Page=page; room.Content.Children.Insert(0, page); }
            // The composition control waits for its first layout. A direct contact
            // can be opened from Chats while the direct tab is still collapsed.
            bool bootstrap = room == null && stage.Visibility == Visibility.Collapsed;
            if (bootstrap)
            {
                stage.Opacity = 0;
                stage.IsHitTestVisible = false;
                stage.Visibility = Visibility.Visible;
            }
            try { await page.EnsureCoreWebView2Async(environment, options); }
            finally
            {
                if (bootstrap && view == page) RestoreDirectStage();
            }
            creatingView = false;
            if (!Current()) return;
            using var script = new StreamReader(typeof(TransportWindow).Assembly.GetManifestResourceStream("Orbit.Transport.Bridge")
                ?? throw new FileNotFoundException());
            using var theme = new StreamReader(typeof(TransportWindow).Assembly.GetManifestResourceStream("Orbit.Transport.Theme")
                ?? throw new FileNotFoundException());
            string bridge = script.ReadToEnd().Replace("__ORBIT_PICKER__", active.PickerTag, StringComparison.Ordinal)
                .Replace("__ORBIT_COLORS__", PageColors(), StringComparison.Ordinal)
                .Replace("/*orbit-theme*/\"\"", JsonSerializer.Serialize(theme.ReadToEnd()), StringComparison.Ordinal);
            await page.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(bridge);
            if (!Current()) return;
            using var composer = new StreamReader(typeof(TransportWindow).Assembly.GetManifestResourceStream("Orbit.Transport.Compose")
                ?? throw new FileNotFoundException());
            await page.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(composer.ReadToEnd());
            if (!Current()) return;
            Navigate(active, page, environment, endpoint, room);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or DllNotFoundException or
            InvalidOperationException or COMException or UnauthorizedAccessException or IOException or
            ArgumentException or NotSupportedException or OperationCanceledException or BadImageFormatException or
            EntryPointNotFoundException or System.ComponentModel.Win32Exception)
        {
            if (!Current()) return;
            OrbitDiagnostics.Failure("transport",creatingView ? "webview-start" : "webview-load",ex);
            string? runtimeIssue = creatingView || ex is WebView2RuntimeNotFoundException
                ? WebViewRuntimeSupport.FailureMessage(ex) : null;
            if (room != null) { FailRoom(room, runtimeIssue); return; }
            Fail(active, runtimeIssue ?? "Не удалось открыть интерфейс прямой связи.", runtimeIssue != null);
        }
    }

    async Task ObserveExit(TransportSession active)
    {
        await active.Ended;
        Fail(active, "Модуль прямой связи остановлен. Открыть заново?");
    }

    void Navigate(TransportSession active, WebView2CompositionControl page, CoreWebView2Environment environment, TransportAddress endpoint, RoomPage? room)
    {
        var browser = page.CoreWebView2;
        var settings = browser.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = true;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        settings.IsSwipeNavigationEnabled = false;

        bool Current() => !closed && !active.Ended.IsCompleted && (room == null ? session == active : CurrentRoom(room));
        bool LoadedPage() => room?.Ready ?? ready;
        bool Live() => Current() && LoadedPage() && browser.Source == endpoint.Root;
        bool UserHere() => (room == null ? Showing : ReadingRoom && room.Key == SelectedThread && room.Content.IsVisible) && IsActive && Live();
        TransportState Snapshot() => room?.Status ?? State;
        bool AvailableNow() => room == null ? MediaAvailable : RoomAvailable(room);
        void Failed(string message)
        {
            if (room == null) Fail(active,message);
            else FailRoom(room);
        }
        browser.WebMessageReceived += (_, args) =>
        {
            if (args.Source != endpoint.Root) return;
            bool held = room != null && HoldingRoom(room) && browser.Source == endpoint.Root;
            if (!held && !Live()) return;
            try
            {
                string? packet = args.TryGetWebMessageAsString();
                if (room != null)
                {
                    if (held) { ReadStatus(packet,room); return; }
                    if (packet?.StartsWith("bulk1|", StringComparison.Ordinal) == true)
                    {
                        if (UserHere() && TransportFileChoice.Parse(packet, active.PickerTag) is { } selected)
                            ChooseFile(active,selected,UserHere,room);
                    }
                    else if (packet?.StartsWith("note1|",StringComparison.Ordinal)==true)
                        RoomNote(room,packet,UserHere());
                    else ReadStatus(packet,room);
                    return;
                }
                if (packet is {Length: <= 43040} && packet.StartsWith("network1|",StringComparison.Ordinal))
                {
                    string prefix="network1|"+link+"|";
                    if (DirectPeer is {} peer && packet.StartsWith(prefix,StringComparison.Ordinal))
                        ReceiveSignal(peer,packet[prefix.Length..]);
                    return;
                }
                if (ReceiveDraftStatus(packet)) return;
                if (packet?.StartsWith("bulk1|", StringComparison.Ordinal) == true)
                {
                    if (UserHere() && TransportFileChoice.Parse(packet, active.PickerTag) is { } choice)
                        ChooseFile(active, choice, UserHere);
                    return;
                }
                if (packet is { Length: <= 64 } && packet.StartsWith("note1|",StringComparison.Ordinal))
                {
                    if (noteTag!=null && packet=="note1|done|"+noteTag) noteTag=null;
                    string tag=link+"|"+generation+"|";
                    string begin="note1|begin|"+tag;
                    if (noteTag==null && UserHere() && CanRecord && packet.Length==begin.Length+24 &&
                        packet.StartsWith(begin,StringComparison.Ordinal) && packet[begin.Length..].All(char.IsAsciiHexDigitLower))
                    {
                        noteTag=tag+packet[begin.Length..];
                        if (!Post("note-ok|"+noteTag)) noteTag=null;
                    }
                    return;
                }
                if (packet is {Length: <= 24650} && packet.StartsWith("phone1|",StringComparison.Ordinal))
                {
                    string prefix="phone1|"+link+"|"+generation+"|";
                    if (packet.StartsWith(prefix,StringComparison.Ordinal)) Phone.Receive(packet[prefix.Length..]);
                    return;
                }
                ReadStatus(packet);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or COMException) { }
        };
        bool loading = false;
        browser.NavigationStarting += (_, args) =>
        {
            if (loading || !Current() || args.Uri != endpoint.Root) args.Cancel = true;
            else loading = true;
        };
        browser.NavigationCompleted += (_, args) =>
        {
            if (!Current() || LoadedPage() || !loading) return;
            if (!args.IsSuccess || browser.Source != endpoint.Root)
            {
                Dispatcher.InvokeAsync(() => Failed("Страница прямой связи не открылась."));
                return;
            }
            if (room != null)
            {
                room.Ready = page.IsHitTestVisible = true;
                room.Prompt.Visibility = Visibility.Collapsed;
                PlaceRoom(room,SelectedThread == room.Key && networkVisible);
                RefreshRoomControls();
                room.Send("sync");
                if (network?.LookupThread(room.Key) is { } member)
                {
                    room.Send("peer|" + member.Name);
                    if (ChatAvatars.RoomKey(room.Key) is { } avatarKey)
                        ChatAvatars.BindWeb(room.Content, avatarKey, network.AvatarAlias(member), jpeg =>
                        {
                            if (CurrentRoom(room)) room.Send("avatar|" + jpeg);
                        });
                }
                if (UserHere()) page.Focus();
                return;
            }
            ready = true;
            prompt.Visibility = Visibility.Collapsed;
            stage.Background = Background;
            SendPalette();
            SendPreparation();
            FillDirectDraft();
            page.IsHitTestVisible = true;
            UpdateForeground();
            Post("sync");
            if (showCall) { showCall = false; Post("show"); }
            if (UserHere()) page.Focus();
        };
        browser.FrameNavigationStarting += (_, args) => args.Cancel = true;
        browser.NewWindowRequested += (_, args) => args.Handled = true;
        browser.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        browser.ProcessFailed += (_, args) =>
        {
            if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                Dispatcher.InvokeAsync(() => Failed("Окно связи завершило работу."));
        };
        browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        browser.WebResourceRequested += (_, args) =>
        {
            if (room != null && RoomPoll(room, args.Request.Method, args.Request.Uri)) return;
            if (!Current() || !endpoint.Allows(args.Request.Method, args.Request.Uri))
                args.Response = environment.CreateWebResourceResponse(Stream.Null, 403, "Blocked", "");
        };
        // A successful check only permits the built-in screen/window picker.
        // Never preselect a capture source or suppress its consent UI.
        browser.ScreenCaptureStarting += (_, args) =>
            args.Cancel = !MayShareScreen(Snapshot(), UserHere(), AvailableNow(), args.OriginalSourceFrameInfo?.Source == endpoint.Root);
        browser.PermissionRequested += (_, args) =>
        {
            args.SavesInProfile = false;
            args.State = CoreWebView2PermissionState.Deny;
            if (!Live() || !endpoint.OwnsOrigin(args.Uri)) return;
            if (args.PermissionKind == CoreWebView2PermissionKind.Autoplay)
            {
                args.State = CoreWebView2PermissionState.Allow;
                return;
            }
            string? input = args.PermissionKind switch
            {
                CoreWebView2PermissionKind.Microphone => "микрофон",
                CoreWebView2PermissionKind.Camera => "камеру",
                _ => null
            };
            string key = Snapshot().Key;
            string? Note() => room == null ? noteTag : room.Note;
            string? recording=Note();
            bool Permitted() => Snapshot().Key == key && AvailableNow() && (recording is null
                ? Snapshot().HasCall
                : recording==Note() && Snapshot() is { Verified:true, HasCall:false, Paused:false } &&
                  args.PermissionKind==CoreWebView2PermissionKind.Microphone);
            if (input == null || !UserHere() || !Permitted()) return;
            string prompt=recording is null
                ? $"Разрешить Orbit использовать {input} на этом компьютере?\n\nПри сворачивании звонок продолжится. Завершить разговор можно кнопкой в чате."
                : "Включить микрофон для голосового сообщения? До отправки запись можно прослушать или удалить.";
            Ask(args.GetDeferral(), () =>
            {
                if (UserHere() && Permitted() && Confirm(prompt) && Live() && Permitted() &&
                    (room == null ? Showing : ReadingRoom && room.Key == SelectedThread && room.Content.IsVisible))
                    args.State = CoreWebView2PermissionState.Allow;
            });
        };
        browser.ScriptDialogOpening += (_, args) =>
        {
            if (args.Kind != CoreWebView2ScriptDialogKind.Confirm || !UserHere() ||
                args.Uri != endpoint.Root || args.Message.Length > 720) return;
            Ask(args.GetDeferral(), () =>
            {
                if (UserHere() && Confirm(args.Message) && Live() && (room == null ? Showing : ReadingRoom && room.Key == SelectedThread)) args.Accept();
            });
        };
        browser.DownloadStarting += (_, args) =>
        {
            args.Handled = true;
            args.Cancel = true;
            if (!UserHere() || !endpoint.OwnsBlob(args.DownloadOperation.Uri)) return;
            Ask(args.GetDeferral(), () =>
            {
                if (!UserHere()) return;
                var picker = new SaveFileDialog { Title = "Сохранить вложение", AddExtension = false,
                    OverwritePrompt = true, CheckPathExists = true, FileName = Path.GetFileName(args.ResultFilePath) };
                if (picker.ShowDialog(this) != true || !UserHere()) return;
                args.ResultFilePath = picker.FileName;
                args.Cancel = false;
            });
        };
        browser.Navigate(endpoint.Root);
    }

    static bool MayShareScreen(TransportState state, bool userHere, bool mediaAvailable, bool localDocument) =>
        userHere && localDocument && mediaAvailable &&
        state is { Verified: true, Phase: "connected", Paused: false };

    void ChooseFile(TransportSession active, TransportFileChoice choice, Func<bool> userHere, RoomPage? room = null)
    {
        bool Current() => (room != null ? CurrentRoom(room) : session == active) &&
            (room?.Pair ?? link) == choice.Link && userHere() &&
            (room?.Status ?? State) is { Verified: true, Paused: false };
        if (prompting || !Current()) return;
        // Don't enter modal UI from the WebView callback. The pair can change
        // while the native file chooser runs its nested dispatcher loop.
        Ask(null, () =>
        {
            if (!Current()) return;
            FileDialog picker = choice.Accept
                ? new SaveFileDialog { Title = "Сохранить файл от собеседника", FileName = choice.SuggestedName,
                    OverwritePrompt = false }
                : new OpenFileDialog { Title = "Выбрать файл для передачи", CheckFileExists = true, Multiselect = false };
            picker.AddExtension = false;
            picker.CheckPathExists = true;
            picker.DereferenceLinks = false;
            picker.RestoreDirectory = true;
            picker.ValidateNames = true;
            picker.Filter = "Все файлы|*.*";
            if (picker.ShowDialog(this) != true || !Current()) return;
            // Bind replacement consent to the same selection and pair. A file
            // that appears after this check must never gain implicit consent.
            bool overwrite = choice.Accept && File.Exists(picker.FileName);
            if (overwrite && (!Confirm("Файл с таким именем уже существует. Заменить его после успешного завершения передачи?") ||
                !Current())) return;
            if (!active.Submit(choice, picker.FileName, overwrite))
                MessageBox.Show(this, "Не удалось передать выбор. Выберите локальный файл и повторите попытку.",
                    Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        });
    }

    bool Confirm(string message) => MessageBox.Show(this, message, Title, MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    // Leave the WebView2 callback before entering a native dialog. A combined
    // audio/video request can enqueue two independent permissions.
    void Ask(CoreWebView2Deferral? deferral, Action decide)
    {
        requests.Enqueue(() =>
        {
            try { decide(); }
            catch (Exception ex) when (ex is InvalidOperationException or COMException or ArgumentException or
                IOException or UnauthorizedAccessException) { }
            finally
            {
                try { deferral?.Complete(); }
                catch (Exception ex) when (ex is InvalidOperationException or COMException) { }
            }
        });
        if (prompting) return;
        prompting = true;
        Dispatcher.InvokeAsync(() =>
        {
            try { while (requests.TryDequeue(out var next)) next(); }
            finally { prompting = false; }
        });
    }
}
