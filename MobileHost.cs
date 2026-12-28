using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed record MobileShortcut(Guid Id, Item App);
sealed record MobileDevice(Guid Id, string Name, DateTimeOffset PairedAt, bool CanLaunch, bool CanReadMetrics = false, bool CanUseChats = false,
    bool CanControlCalls = false, bool CanUseCallAudio = false, bool CanUseCallVideo = false, bool CanShareCallScreen = false,
    bool CanControlMusic = false, Guid ChatGrant = default);
sealed record MobilePairRequest(Guid Id, string Name, string Comparison, DateTimeOffset ExpiresAt);
sealed record MobileLaunchRequest(Guid Device, Guid Shortcut, Guid RequestId, Guid? ResumeRevision = null);
enum MobileLaunchOutcome { Accepted, Forbidden, Unavailable, Busy }

sealed partial class MobileHost : IDisposable
{
    internal const int Port = 32720;
    internal const int ShortcutLimit = 48;
    const int DeviceLimit = 16;
    const int MaximumConnections = 8;
    internal const int MaximumIconBytes = 2600;
    static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 12,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    sealed record SavedDevice(MobileDevice Device, string KeyHash);
    sealed record Invitation(string Secret, DateTimeOffset ExpiresAt);
    sealed record Pairing(MobilePairRequest Request, string KeyHash);
    sealed record Command(int Version, string? Kind, Guid Device, string? Key, string? Invite, string? Name,
        Guid Shortcut, Guid RequestId, bool Landscape = false, string? Conversation = null,
        string? Text = null, string? Before = null, string[]? Seen = null, int Start = 0, long Length = 0,
        Guid PhotoId = default, Guid CallId = default, bool Muted = false, Guid Bridge = default, string? Sdp = null,
        bool Video = false, bool Camera = false, bool Viewing = false, bool Screen = false, int Projection = 0,
        string? MessageKey = null, MobileMusicRequest? Music = null, string? WallpaperId = null,
        Dictionary<string, int>? VoiceVolumes = null, Guid MediaId = default, string? Media = null,
        string? FileName = null, Guid CallRevision = default, long FileOffset = 0, bool StreamFile = false, bool ScreenAudio = false, bool ScreenDemand = false,
        Guid PanelRevision = default, Guid? GameRevision = null, Guid? VideoTarget = null, Guid? AudioRevision = null,
        string? FileDigest = null, Guid? ChatGrant = null,
        int PortraitWidthPx = 0, int PortraitHeightPx = 0, int PortraitDensityDpi = 0, int PortraitScale = 0,
        int LandscapeWidthPx = 0, int LandscapeHeightPx = 0, int LandscapeDensityDpi = 0, int LandscapeScale = 0,
        Guid[]? IconIds = null);
    sealed record GameActivity(Guid Revision, Guid? Shortcut, bool Starting);
    sealed record Tile(Guid Id, string Title, string? Icon, string? ImAction = null, string? IconHash = null);
    sealed record LayoutTile(Guid Id, int Columns, int Rows, string? Title = null, string? Unit = null);
    sealed record Reply(string State, string? Comparison = null, string? Name = null, Tile[]? Tiles = null,
        bool CanLaunch = false, LayoutTile[]? Portrait = null, LayoutTile[]? Landscape = null, bool CanReadMetrics = false,
        MobileReading[]? Readings = null, bool CanUseChats = false, MobileChatInfo[]? Chats = null,
        MobileChatMessage[]? Messages = null, bool More = false, string? MessageKey = null, int Length = 0,
        bool CanSendPhotos = false, bool CanControlCalls = false, MobileCallInfo? Call = null,
        bool CanUseCallAudio = false, string? Sdp = null, bool VoiceConnected = false,
        bool CanUseCallVideo = false, bool Camera = false, bool Viewing = false,
        bool CanShareCallScreen = false, bool Screen = false, int Scale = 100, bool CanDeleteMessages = false, long? HistoryRevision = null,
        bool CanControlMusic = false, MobileMusicState? Music = null, MobileAppearance? Appearance = null,
        bool CanUseChatSound = false, bool CanWatchCalls = false, Guid? CallRevision = null,
        bool CanUseChatFiles = false, long? FileLength = null, string? FileDigest = null, byte[]? FileData = null, bool PhoneScreenAudio = false, bool PhoneScreenDemand = false,
        Guid? PanelRevision = null, GameActivity? Game = null, MobileVideoSource[]? VideoSources = null,
        long? FileOffset = null, Guid? ChatGrant = null, MobileGridOptions? PortraitGrid = null,
        MobileGridOptions? LandscapeGrid = null, int[]? IconLengths = null);

    readonly object gate = new();
    readonly SemaphoreSlim requestSlots = new(MaximumConnections, MaximumConnections);
    sealed record ListenerBinding(TcpListener Listener, IPEndPoint Address);
    ListenerBinding listener;
    bool startedDiscovery;
    readonly X509Certificate2 certificate;
    readonly string deviceFile;
    readonly CancellationTokenSource lifetime = new();
    readonly CancellationToken stop;
    readonly Func<MobileHost, MobileLaunchRequest, CancellationToken, Task<MobileLaunchOutcome>> dispatchLaunch;
    readonly Dictionary<Guid, long> lastLaunch = new();
    readonly Dictionary<(Guid Device, Guid Request), (long Admitted, MobileLaunchRequest Command)> recentLaunches = new();
    SavedDevice[] devices;
    MobileShortcut[] shortcuts = Array.Empty<MobileShortcut>();
    Tile[] tiles = Array.Empty<Tile>();
    MobilePanelCell[] portrait = Array.Empty<MobilePanelCell>(), landscape = Array.Empty<MobilePanelCell>();
    int uiScale = 100;
    Guid panelRevision = Guid.NewGuid();
    GameActivity game = new(Guid.NewGuid(), null, false);
    string? gameTarget;
    Guid? gamePackId;
    bool gameStarting;
    readonly Dictionary<Guid, TaskCompletionSource> panelWatchers = new();
    readonly MobileMetricReader metricReader;
    readonly MobileMusic music;
    readonly Dictionary<Guid, ChatRequestBudget> chatBudgets = new();
    readonly Func<MobileHost, CancellationToken, Task<LocalMessenger?>>? openChat;
    Invitation? invitation;
    Pairing? pairing;
    bool closed;

    internal event Action? Changed;
    internal IPEndPoint Address => Volatile.Read(ref listener).Address;
    internal string Fingerprint { get; }

    internal MobileHost(string folder, IPAddress address,
        Func<MobileHost, MobileLaunchRequest, CancellationToken, Task<MobileLaunchOutcome>> dispatchLaunch, int port = Port,
        X509Certificate2? testIdentity = null, Func<MobileStatusWidget, string?>? readStatus = null,
        Func<MobileHost, CancellationToken, Task<LocalMessenger?>>? openChat = null,
        Func<MobileHost, MobileCallCommand, Func<bool>, CancellationToken, Task<MobileCallResult>>? dispatchCall = null,
        Func<MobileHost, MobileVoiceCommand, Func<bool>, Func<bool>, Func<bool>, CancellationToken, Task<MobileVoiceResult>>? dispatchVoice = null,
        MobileMusic? music = null)
    {
        this.dispatchLaunch = dispatchLaunch;
        metricReader = new MobileMetricReader(readStatus);
        this.music = music ?? new MobileMusic();
        this.openChat = openChat;
        this.dispatchCall = dispatchCall;
        this.dispatchVoice = dispatchVoice;
        deviceFile = Path.Combine(folder, "devices.json");
        devices = LoadDevices();
        certificate = testIdentity ?? ChatIdentity.Open(folder, "CN=Orbit Mobile Host");
        Fingerprint = ChatIdentity.Fingerprint(certificate);
        stop = lifetime.Token;
        try { listener = Listen(address, port); }
        catch
        {
            certificate.Dispose();
            lifetime.Dispose();
            throw;
        }
        _ = AcceptConnections();
        EnsureDiscovery();
    }

    static ListenerBinding Listen(IPAddress address, int port)
    {
        var socket = new TcpListener(address, port);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.Start(MaximumConnections * 2);
            return new ListenerBinding(socket, (IPEndPoint)socket.LocalEndpoint);
        }
        catch { socket.Stop(); throw; }
    }

    internal void Rebind(IPAddress address)
    {
        lock (gate)
        {
            if (closed || listener.Address.Address.Equals(address)) return;
            ListenerBinding previous = listener;
            var next = Listen(address, previous.Address.Port);
            Volatile.Write(ref listener, next);
            previous.Listener.Stop();
        }
        Changed?.Invoke();
    }

    void EnsureDiscovery()
    {
        lock (gate)
        {
            if (closed || startedDiscovery || devices.Length == 0) return;
            startedDiscovery = true;
            _ = Task.Run(AnnounceAddress);
        }
    }

    async Task AnnounceAddress()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        UdpClient? sender = null;
        IPAddress? route = null;
        try
        {
            do
            {
                IPEndPoint address;
                string[] verifiers;
                lock (gate)
                {
                    if (closed) return;
                    address = listener.Address;
                    verifiers = devices.Select(device => device.KeyHash).ToArray();
                }
                if (verifiers.Length == 0 || IPAddress.IsLoopback(address.Address))
                {
                    sender?.Dispose();
                    sender = null;
                    continue;
                }

                if (sender is null || !address.Address.Equals(route))
                {
                    sender?.Dispose();
                    sender = null;
                    try { sender = MobileBeacon.Open(address.Address); }
                    catch (SocketException) { continue; }
                    route = address.Address;
                }
                var packet = MobileBeacon.Encode(address, verifiers);
                try { await sender.SendAsync(packet, MobileBeacon.Multicast, stop).ConfigureAwait(false); }
                catch (SocketException) { }
                try { await sender.SendAsync(packet, MobileBeacon.Broadcast, stop).ConfigureAwait(false); }
                catch (SocketException) { }
            } while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { sender?.Dispose(); }
    }

    SavedDevice[] LoadDevices()
    {
        if (!File.Exists(deviceFile)) return Array.Empty<SavedDevice>();
        if (new FileInfo(deviceFile).Length > 64 * 1024) throw new InvalidDataException("Список устройств слишком большой.");
        var loaded = JsonSerializer.Deserialize<SavedDevice[]>(File.ReadAllBytes(deviceFile), Wire);
        if (loaded is null || loaded.Length > DeviceLimit ||
            loaded.Any(entry => entry?.Device is not { Id: var id, Name: { Length: > 0 and <= 48 } } ||
                id == Guid.Empty || !ValidSecret(entry.KeyHash)) ||
            loaded.Select(entry => entry.Device.Id).Distinct().Count() != loaded.Length)
            throw new InvalidDataException("Список подключённых устройств повреждён.");
        return loaded;
    }

    internal MobileDevice[] Devices
    {
        get { lock (gate) return devices.Select(entry => entry.Device).ToArray(); }
    }

    internal bool HasInvitation
    {
        get { lock (gate) return invitation?.ExpiresAt > DateTimeOffset.UtcNow; }
    }

    internal MobilePairRequest? Pending
    {
        get
        {
            lock (gate)
                return pairing?.Request.ExpiresAt > DateTimeOffset.UtcNow ? pairing.Request : null;
        }
    }

    internal void UpdateShortcuts(IEnumerable<MobileShortcut> allowed, IReadOnlyDictionary<Guid, string>? icons = null,
        IEnumerable<MobilePanelCell>? portraitLayout = null, IEnumerable<MobilePanelCell>? landscapeLayout = null, int scale = 100,
        MobileGridOptions? portraitGrid = null, MobileGridOptions? landscapeGrid = null,
        IReadOnlyDictionary<Guid, MobileIconAsset>? artwork = null)
    {
        var next = allowed.Where(tile => tile.Id != Guid.Empty && !string.IsNullOrWhiteSpace(tile.App.Name) &&
            !string.IsNullOrWhiteSpace(tile.App.Target)).DistinctBy(tile => tile.Id).Take(ShortcutLimit).ToArray();
        var first = MobilePanelCell.Normalize(portraitLayout, next.Select(tile => tile.Id));
        var second = MobilePanelCell.Normalize(landscapeLayout, next.Select(tile => tile.Id));
        var visible = first.Concat(second).Where(cell => !cell.IsWidget).Select(cell => cell.Id).ToHashSet();
        next = next.Where(tile => visible.Contains(tile.Id)).ToArray();
        lock (gate)
        {
            if (closed) return;
            var previousIcons = tiles.ToDictionary(tile => tile.Id, tile => tile.Icon);
            var retained = icons is null && artwork is null ? shortcuts.ToDictionary(s => s.Id, s => s.App) : null;
            var pictures = new Dictionary<Guid, MobileIconAsset>();
            var published = next.Select(tile =>
            {
                bool keep = retained?.GetValueOrDefault(tile.Id) == tile.App;
                var asset = (keep ? panelArtwork : artwork)?.GetValueOrDefault(tile.Id);
                if (asset != null) pictures.Add(tile.Id, asset);
                string? icon = asset?.Preview ?? (keep ? previousIcons.GetValueOrDefault(tile.Id) : icons?.GetValueOrDefault(tile.Id));
                return new Tile(tile.Id, TrimTitle(tile.App.Name), icon is { Length: <= MaximumIconBytes * 2 } ? icon : null,
                    MobileImLauncher.ActionOf(tile.App), asset?.Hash);
            }).ToArray();
            int nextScale = Math.Clamp(scale, 85, 125);
            var tall = (portraitGrid ?? new()).Normalize();
            var wide = (landscapeGrid ?? new()).Normalize();
            panelArtwork = pictures;
            shortcuts = next;
            RefreshGameActivity();
            if (nextScale == uiScale && tall == portraitOptions && wide == landscapeOptions && tiles.SequenceEqual(published) &&
                portrait.SequenceEqual(first) && landscape.SequenceEqual(second)) return;
            tiles = published;
            portrait = first;
            landscape = second;
            portraitOptions = tall;
            landscapeOptions = wide;
            uiScale = nextScale;
            ChangePanel();
        }
    }

    void ChangePanel()
    {
        panelRevision = Guid.NewGuid();
        foreach (var watcher in panelWatchers.Values) watcher.TrySetResult();
    }

    // Keep executable paths on the PC. Only a shortcut already published on a board can be marked.
    internal void UpdateGameActivity(string? target, bool starting, Guid? linkedPackId = null)
    {
        lock (gate)
        {
            if (closed || gameTarget == target && gamePackId == linkedPackId && gameStarting == starting) return;
            gameTarget = target;
            gamePackId = linkedPackId;
            gameStarting = starting;
            RefreshGameActivity();
        }
    }

    void RefreshGameActivity()
    {
        // A server can keep both its ID and its tile when it changes packs.
        // Retire the old resume revision on rebind without exposing either pack ID.
        Guid? shortcut = gameTarget is null ? null : shortcuts.FirstOrDefault(tile =>
            string.Equals(tile.App.Target, gameTarget, StringComparison.Ordinal) && tile.App.ImLauncherPackId == gamePackId)?.Id;
        bool starting = shortcut is not null && gameStarting;
        if (game.Shortcut == shortcut && game.Starting == starting) return;
        game = new GameActivity(Guid.NewGuid(), shortcut, starting);
        foreach (var client in devices)
            if (client.Device.CanLaunch && panelWatchers.TryGetValue(client.Device.Id, out var waiter))
                waiter.TrySetResult();
    }

    async Task<Reply> WatchPanel(Command command, string digest, CancellationToken token)
    {
        SavedDevice? Paired() => closed ? null :
            devices.FirstOrDefault(entry => entry.Device.Id == command.Device && MatchesSecret(entry.KeyHash, digest));

        Reply? Update(MobileDevice device)
        {
            if (command.PanelRevision != panelRevision) return PhonePanel(device, "panel");
            if (device.CanLaunch && command.GameRevision is { } known && known != game.Revision)
                return new Reply("activity", PanelRevision: panelRevision, Game: game);
            return null;
        }

        TaskCompletionSource watcher;
        lock (gate)
        {
            if (Paired() is not { } paired) return new Reply("denied");
            seenPhones[command.Device] = Environment.TickCount64;
            RecordPanelSize(command);
            if (callWatchers.TryGetValue(command.Device, out var callWatcher)) callWatcher.TrySetResult();
            if (Update(paired.Device) is { } changed) return changed;
            if (panelWatchers.TryGetValue(command.Device, out var previous)) previous.TrySetResult();
            panelWatchers[command.Device] = watcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            try { await watcher.Task.WaitAsync(TimeSpan.FromSeconds(22), token).ConfigureAwait(false); }
            catch (TimeoutException) { }
            lock (gate)
            {
                if (Paired() is not { } paired) return new Reply("denied");
                if (panelWatchers.GetValueOrDefault(command.Device) != watcher) return new Reply("changed");
                return Update(paired.Device) ?? new Reply("online", PanelRevision: panelRevision);
            }
        }
        finally
        {
            lock (gate)
                if (panelWatchers.GetValueOrDefault(command.Device) == watcher) panelWatchers.Remove(command.Device);
        }
    }

    readonly Dictionary<Guid, long> seenPhones = new();
    const int PhonePresenceMilliseconds = 70000;

    internal bool PhoneOnline(Guid id)
    {
        lock (gate) return IsPhoneOnline(id, Environment.TickCount64);
    }

    bool IsPhoneOnline(Guid id, long now) => !closed && seenPhones.TryGetValue(id, out long stamp) &&
        now - stamp < PhonePresenceMilliseconds;

    internal string? InvitationCode
    {
        get
        {
            lock (gate) return invitation is { } current && current.ExpiresAt > DateTimeOffset.UtcNow
                ? EncodeInvitation(current) : null;
        }
    }

    internal string NewInvitation()
    {
        var current = new Invitation(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            DateTimeOffset.UtcNow.AddMinutes(2));
        lock (gate)
        {
            if (closed) throw new InvalidOperationException("Подключения с телефона выключены.");
            pairing = null;
            invitation = current;
        }
        Changed?.Invoke();
        return EncodeInvitation(current);
    }

    string EncodeInvitation(Invitation current)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(
            new { host = Address.Address.ToString(), port = Address.Port, pin = Fingerprint, invite = current.Secret }, Wire);
        return "orbit-mobile1:" + Convert.ToBase64String(data);
    }

    internal void CancelInvitation()
    {
        lock (gate)
        {
            invitation = null;
            pairing = null;
        }
        Changed?.Invoke();
    }

    internal bool Approve(Guid id, bool allowLaunch, bool allowMetrics = false, bool allowChat = false, bool allowCalls = false,
        bool allowCallAudio = false, bool allowCallVideo = false, bool allowCallScreen = false, bool allowMusic = false)
    {
        lock (gate)
        {
            if (closed || pairing is not { } waiting || waiting.Request.Id != id ||
                waiting.Request.ExpiresAt <= DateTimeOffset.UtcNow) return false;
            if (devices.Length >= DeviceLimit && !devices.Any(entry => entry.Device.Id == id))
                throw new InvalidOperationException("Сначала отключите одно из подключённых устройств.");
            var device = new MobileDevice(id, waiting.Request.Name, DateTimeOffset.UtcNow, allowLaunch, allowMetrics, allowChat,
                allowCalls, allowCallAudio, allowCallVideo, allowCallScreen, allowMusic, allowChat ? Guid.NewGuid() : default);
            SaveDevices(devices.Where(entry => entry.Device.Id != id).Append(new SavedDevice(device, waiting.KeyHash)).ToArray());
            ClearLaunchRequests(id);
            ClearCallRequests(id);
            ClearUploads(id);
            seenPhones.Remove(id);
            screens.Remove(id);
            pairing = null;
            invitation = null;
        }
        Changed?.Invoke();
        return true;
    }

    internal void SetLaunchPermission(Guid id, bool allowed)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id && entry.Device.CanLaunch != allowed)) return;
            SaveDevices(devices.Select(entry => entry.Device.Id == id
                ? entry with { Device = entry.Device with { CanLaunch = allowed } } : entry).ToArray());
            if (!allowed) ClearLaunchRequests(id);
        }
        Changed?.Invoke();
    }

    internal void SetMetricsPermission(Guid id, bool allowed)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id && entry.Device.CanReadMetrics != allowed)) return;
            SaveDevices(devices.Select(entry => entry.Device.Id == id
                ? entry with { Device = entry.Device with { CanReadMetrics = allowed } } : entry).ToArray());
        }
        Changed?.Invoke();
    }

    internal void SetChatPermission(Guid id, bool allowed)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id && entry.Device.CanUseChats != allowed)) return;
            SaveDevices(devices.Select(entry => entry.Device.Id == id
                ? entry with { Device = entry.Device with { CanUseChats = allowed, ChatGrant = allowed ? Guid.NewGuid() : default } }
                : entry).ToArray());
            if (!allowed) ClearUploads(id);
        }
        Changed?.Invoke();
    }

    internal void Revoke(Guid id)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id)) return;
            SaveDevices(devices.Where(entry => entry.Device.Id != id).ToArray());
            ClearLaunchRequests(id);
            seenPhones.Remove(id);
            screens.Remove(id);
            ClearCallRequests(id);
            voiceBudgets.Remove(id);
            chatBudgets.Remove(id);
            ClearUploads(id);
            if (pairing?.Request.Id == id) { pairing = null; invitation = null; }
        }
        Changed?.Invoke();
    }

    void ClearLaunchRequests(Guid device)
    {
        lastLaunch.Remove(device);
        foreach (var key in recentLaunches.Keys.Where(key => key.Device == device).ToArray()) recentLaunches.Remove(key);
    }

    void SaveDevices(SavedDevice[] next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(deviceFile)!);
        ChatIdentity.ReplaceFile(deviceFile, JsonSerializer.SerializeToUtf8Bytes(next, Wire));
        devices = next;
        ChangePanel();
        EnsureDiscovery();
    }

    bool CurrentResume(Guid? expected, Guid shortcut) => expected is null ||
        (expected == game.Revision && game.Shortcut == shortcut && !game.Starting);

    internal Item? ResolveLaunch(MobileLaunchRequest request)
    {
        lock (gate)
        {
            // Regranting access can admit the same wire request ID again. An
            // older in-flight activation must not inherit that new permission.
            if (closed || !devices.Any(entry => entry.Device.Id == request.Device && entry.Device.CanLaunch) ||
                !recentLaunches.TryGetValue((request.Device, request.RequestId), out var admission) ||
                !ReferenceEquals(admission.Command, request) ||
                !CurrentResume(request.ResumeRevision, request.Shortcut)) return null;
            return shortcuts.FirstOrDefault(tile => tile.Id == request.Shortcut)?.App;
        }
    }

    async Task AcceptConnections()
    {
        var active = new HashSet<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var current = Volatile.Read(ref listener);
                TcpClient socket;
                try { socket = await current.Listener.AcceptTcpClientAsync(stop).ConfigureAwait(false); }
                catch (Exception ex) when ((ex is SocketException or ObjectDisposedException) &&
                    !ReferenceEquals(current, Volatile.Read(ref listener))) { continue; }
                active.RemoveWhere(task => task.IsCompleted);
                if (active.Count >= MaximumConnections + DeviceLimit || stop.IsCancellationRequested ||
                    !ReferenceEquals(current, Volatile.Read(ref listener))) socket.Dispose();
                else active.Add(Handle(socket));
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
        finally
        {
            await Task.WhenAll(active).ConfigureAwait(false);
            metricReader.Dispose();
            certificate.Dispose();
        }
    }

    async Task Handle(TcpClient socket)
    {
        using (socket)
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            budget.CancelAfter(TimeSpan.FromSeconds(7));
            try
            {
                    string? source = (socket.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString();
                using var tls = new SslStream(socket.GetStream(), leaveInnerStreamOpen: false);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, budget.Token).ConfigureAwait(false);
                var body = await OrbitFrames.ReadAsync(tls, OrbitFrames.AssistantRequest, budget.Token).ConfigureAwait(false);
                if (JsonSerializer.Deserialize<Command>(body, Wire) is not { Version: 1 } command) return;
                if (command.Kind is "call-watch" or "panel-watch")
                {
                    budget.CancelAfter(TimeSpan.FromSeconds(27));
                    await WriteReply(tls, await Process(command, source, budget.Token).ConfigureAwait(false), budget.Token)
                        .ConfigureAwait(false);
                    return;
                }
                if (!requestSlots.Wait(0))
                {
                    await WriteReply(tls, new Reply("busy"), budget.Token).ConfigureAwait(false);
                    return;
                }
                try
                {
                    if (command.Kind is "chat-photo" or "chat-photo-accept" or "chat-photo-decline" or "chat-photo-view" or
                        "chat-sound" or "chat-sound-accept" or "chat-sound-decline" or "chat-sound-view" or
                        "chat-file" or "chat-file-accept" or "chat-file-decline" or "chat-file-view")
                        await HandleChatMedia(command, tls, budget).ConfigureAwait(false);
                    else if (command.Kind == "panel-icons") await SendPanelIcons(command, tls, budget.Token).ConfigureAwait(false);
                    else if (command.Kind == "wallpaper") await SendWallpaper(command, tls, budget.Token).ConfigureAwait(false);
                    else await WriteReply(tls, await Process(command, source, budget.Token).ConfigureAwait(false), budget.Token)
                        .ConfigureAwait(false);
                }
                finally { requestSlots.Release(); }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or
                AuthenticationException or JsonException or InvalidDataException or InvalidOperationException) { }
        }
    }

    static async Task WriteReply(Stream connection, Reply reply, CancellationToken token)
    {
        byte[] answer = JsonSerializer.SerializeToUtf8Bytes(reply, Wire);
        await OrbitFrames.WriteAsync(connection, answer, OrbitFrames.AssistantReply, token).ConfigureAwait(false);
    }

    async Task<Reply> Process(Command command, string? source, CancellationToken token)
    {
        if (command.Device == Guid.Empty || !ValidSecret(command.Key)) return new Reply("denied");
        string digest = Convert.ToHexString(SHA256.HashData(Convert.FromHexString(command.Key!)));
        if (command.Kind == "begin") return BeginPairing(command, digest);
        if (command.Kind == "metrics") return ReadMetrics(command, digest);
        if (command.Kind == "music") return await HandleMusic(command, digest, token).ConfigureAwait(false);
        if (command.Kind == "call-watch") return await WatchCalls(command, digest, token).ConfigureAwait(false);
        if (command.Kind == "panel-watch") return await WatchPanel(command, digest, token).ConfigureAwait(false);
        if (command.Kind is "call-status" or "call-start" or "call-answer" or "call-decline" or "call-end" or "call-mute")
            return await HandleCall(command, digest, token).ConfigureAwait(false);
        if (command.Kind is "voice-open" or "voice-keep" or "voice-close" or "voice-video" or "voice-screen")
            return await HandleVoice(command, digest, source, token).ConfigureAwait(false);
        if (command.Kind is "chat-list" or "chat-history" or "chat-send" or "chat-read" or "chat-delete")
            return await HandleChat(command, digest, token).ConfigureAwait(false);
        MobileLaunchRequest request;
        lock (gate)
        {
            if (closed) return new Reply("denied");
            var device = devices.FirstOrDefault(entry => entry.Device.Id == command.Device);
            bool authenticated = device is not null && MatchesSecret(device.KeyHash, digest);
            if (authenticated && command.Kind is "pair" or "panel" or "presence")
            {
                seenPhones[command.Device] = Environment.TickCount64;
                RecordPanelSize(command);
            }
            if (command.Kind == "pair")
            {
                if (authenticated) return PhonePanel(device!.Device, "paired");
                bool pending = pairing is { } waiting && waiting.Request.Id == command.Device &&
                    waiting.Request.ExpiresAt > DateTimeOffset.UtcNow && MatchesSecret(waiting.KeyHash, digest);
                return new Reply(pending ? "pending" : "denied", pending ? pairing!.Request.Comparison : null);
            }
            if (!authenticated) return new Reply("denied");
            if (command.Kind == "presence") return new Reply("online", Scale: uiScale, Appearance: appearance);
            if (command.Kind == "panel") return PhonePanel(device!.Device, "panel");
            if (command.Kind != "launch" || command.RequestId == Guid.Empty || !device!.Device.CanLaunch ||
                !shortcuts.Any(tile => tile.Id == command.Shortcut)) return new Reply("forbidden");

            long now = Environment.TickCount64;
            foreach (var key in recentLaunches.Where(row => now - row.Value.Admitted >= 30000).Select(row => row.Key).ToArray())
                recentLaunches.Remove(key);
            var attempt = (command.Device, command.RequestId);
            if (recentLaunches.ContainsKey(attempt)) return new Reply("duplicate");
            if (!CurrentResume(command.GameRevision, command.Shortcut)) return new Reply("changed");
            if (lastLaunch.TryGetValue(command.Device, out long previous) && now - previous < 650) return new Reply("busy");
            lastLaunch[command.Device] = now;
            request = new MobileLaunchRequest(command.Device, command.Shortcut, command.RequestId, command.GameRevision);
            recentLaunches.Add(attempt, (now, request));
        }

        return await dispatchLaunch(this, request, token).ConfigureAwait(false) switch
        {
            MobileLaunchOutcome.Accepted => new Reply("accepted"),
            MobileLaunchOutcome.Unavailable => new Reply("unavailable"),
            MobileLaunchOutcome.Busy => new Reply("busy"),
            _ => new Reply(request.ResumeRevision is null ? "forbidden" : "changed")
        };
    }

    Reply PhonePanel(MobileDevice device, string state) => new(state, Name: Environment.MachineName,
        Tiles: tiles, CanLaunch: device.CanLaunch,
        Portrait: Layout(portrait, device.CanReadMetrics), Landscape: Layout(landscape, device.CanReadMetrics),
        CanReadMetrics: device.CanReadMetrics, CanUseChats: openChat is not null && device.CanUseChats,
        CanSendPhotos: openChat is not null && device.CanUseChats,
        CanDeleteMessages: openChat is not null && device.CanUseChats, CanUseChatSound: openChat is not null && device.CanUseChats,
        CanUseChatFiles: openChat is not null && device.CanUseChats, ChatGrant: openChat is not null && device.CanUseChats ? device.ChatGrant : null,
        CanControlMusic: device.CanControlMusic,
        CanControlCalls: dispatchCall is not null && device.CanControlCalls,
        CanWatchCalls: dispatchCall is not null && device.CanControlCalls,
        CanUseCallAudio: dispatchVoice is not null && device.CanControlCalls && device.CanUseCallAudio,
        CanUseCallVideo: dispatchVoice is not null && device.CanControlCalls && device.CanUseCallAudio && device.CanUseCallVideo,
        CanShareCallScreen: dispatchVoice is not null && device.CanControlCalls && device.CanUseCallAudio &&
            device.CanUseCallVideo && device.CanShareCallScreen, Scale: uiScale, Appearance: appearance,
        PhoneScreenAudio: dispatchVoice is not null, PhoneScreenDemand: dispatchVoice is not null, PanelRevision: panelRevision,
        Game: device.CanLaunch ? game : null, PortraitGrid: portraitOptions, LandscapeGrid: landscapeOptions);

    static LayoutTile[] Layout(MobilePanelCell[] cells, bool showMetrics) => cells
        .Where(cell => showMetrics || !cell.IsWidget)
        .Select(cell => cell.IsWidget
            ? new LayoutTile(cell.Id, cell.Columns, cell.Rows, cell.Title, cell.IsMetric ? WidgetMetrics.Unit(cell.Metric) : null)
            : new LayoutTile(cell.Id, cell.Columns, cell.Rows)).ToArray();

    Reply ReadMetrics(Command command, string digest)
    {
        bool Permitted() => !closed && devices.Any(entry => entry.Device.Id == command.Device &&
            entry.Device.CanReadMetrics && MatchesSecret(entry.KeyHash, digest));

        MobilePanelCell[] first, second;
        lock (gate)
        {
            if (!Permitted()) return new Reply("denied");
            first = portrait;
            second = landscape;
        }
        var selected = (command.Landscape ? second : first).Where(cell => cell.IsWidget).ToArray();
        var values = metricReader.Read(selected, first.Concat(second).Where(cell => cell.IsWidget).ToArray());
        lock (gate)
        {
            if (!Permitted()) return new Reply("denied");
            if (portrait != first || landscape != second) return new Reply("changed");
            return new Reply("metrics", Readings: values);
        }
    }

    // A grant scopes queued messages to one continuous permission period. Older
    // clients omit the field, while an explicit empty ID belongs to an old profile.
    bool ChatPermitted(Command command, string digest) => openChat != null && !closed && devices.Any(entry =>
        entry.Device.Id == command.Device && entry.Device.CanUseChats &&
        (command.ChatGrant is null || command.ChatGrant == entry.Device.ChatGrant) && MatchesSecret(entry.KeyHash, digest));

    async Task<Reply> HandleChat(Command command, string digest, CancellationToken token)
    {
        bool Permitted() => ChatPermitted(command, digest);

        lock (gate)
            if (!Permitted()) return new Reply("denied");
        try
        {
            var service = openChat is null ? null : await openChat(this, token).ConfigureAwait(false);
            if (service is null) return new Reply("unavailable");
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!Permitted()) return new Reply("denied");
                if (command.Kind == "chat-list")
                {
                    if (command.Start is < 0 or > 10000) return new Reply("invalid");
                    var chats = MobileChats.Conversations(service, command.Start);
                    return new Reply("chats", Chats: chats.Take(MobileChats.ConversationPageSize).ToArray(),
                        More: chats.Length > MobileChats.ConversationPageSize);
                }
                if (command.Conversation is not { Length: > 0 and <= 72 } conversation) return new Reply("invalid");
                if (command.Kind == "chat-history")
                {
                    if (command.Before is { Length: not 34 }) return new Reply("invalid");
                    var history = MobileChats.History(service, conversation, command.Before);
                    return history is { } found ? new Reply("history", Messages: found.Messages, More: found.More, HistoryRevision: found.Revision) :
                        new Reply("unavailable");
                }
                if (command.Kind == "chat-delete")
                {
                    if (command.MessageKey is not { Length: 34 } key) return new Reply("invalid");
                    return MobileChats.Delete(service, conversation, key)
                        ? new Reply("deleted", HistoryRevision: service.Profile.HistoryRevision) : new Reply("unavailable");
                }
                if (command.Kind == "chat-read")
                {
                    if (command.Seen is not { Length: > 0 and <= MobileChats.PageSize } keys ||
                        keys.Any(key => key is not { Length: 34 })) return new Reply("invalid");
                    return new Reply(MobileChats.MarkRead(service, conversation, keys) ? "read" : "unavailable");
                }
                if (command.RequestId == Guid.Empty || command.Text is not { Length: > 0 and <= LocalMessenger.MessageLimit } text)
                    return new Reply("invalid");
                Guid id = MobileChats.MessageId(command.Device, command.RequestId);
                if (uploads.ContainsKey(id) || LocalMessenger.ConflictingSubmission(service.Profile, id, null))
                    return new Reply("invalid");
                if (!service.Profile.Messages.Any(message => message.Outgoing && message.Id == id) &&
                    !TakeChatBudget(command.Device)) return new Reply("busy");
                var message = service.QueueMessage(conversation, text, id);
                return new Reply("queued", MessageKey: MobileChats.Key(message));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            InvalidDataException or FormatException or CryptographicException or JsonException)
        {
            return new Reply("unavailable");
        }
    }

    Reply BeginPairing(Command command, string digest)
    {
        string? name = command.Name?.Trim();
        if (name is not { Length: > 0 and <= 48 } || name.Any(char.IsControl) || !ValidSecret(command.Invite))
            return new Reply("denied");
        MobilePairRequest request;
        lock (gate)
        {
            if (closed || invitation is not { } current || current.ExpiresAt <= DateTimeOffset.UtcNow ||
                !MatchesSecret(current.Secret, command.Invite!)) return new Reply("denied");
            if (pairing is { } pending)
            {
                if (pending.Request.Id != command.Device || !MatchesSecret(pending.KeyHash, digest))
                    return new Reply("busy");
                return new Reply("pending", pending.Request.Comparison);
            }
            request = new MobilePairRequest(command.Device, name, RandomNumberGenerator.GetInt32(100000, 1000000).ToString(),
                current.ExpiresAt);
            pairing = new Pairing(request, digest);
        }

        Changed?.Invoke();
        return new Reply("pending", request.Comparison);
    }

    static string TrimTitle(string name) => name.Length > 80 ? name[..80] : name;
    static bool ValidSecret(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    static bool MatchesSecret(string first, string second) =>
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(first), Convert.FromHexString(second));

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            ClearUploads();
            pairing = null;
            invitation = null;
        }
        lifetime.Cancel();
        Volatile.Read(ref listener).Listener.Stop();
    }
}
