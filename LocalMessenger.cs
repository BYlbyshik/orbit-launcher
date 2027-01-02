using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger : IDisposable
{
    internal const int Port = 32718;
    internal const int MessageLimit = 2000;
    const int HistoryLimit = 500;
    const int ContactLimit = 64;
    static readonly SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;
    readonly string profilePath;
    readonly X509Certificate2 certificate;
    readonly Func<IPAddress[]> addresses;
    readonly int listenPort;
    readonly object profileLock = new();
    readonly object networkLock = new();
    readonly ConcurrentDictionary<string, long> seen = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, ObservedRoute[]> reachableRoutes = new(StringComparer.Ordinal);
    readonly SemaphoreSlim clients = new(8);
    readonly Dictionary<IPAddress, ListeningEndpoint> listeners = new();
    ChatProfile profile;
    ChatRoute[] routes = Array.Empty<ChatRoute>();
    CancellationTokenSource? listening;
    Timer? networkRefresh;
    bool disposed;
    // Presence probes, simultaneous address races and repeated listener failures
    // can generate many equivalent errors. Sample per stage, never per address.
    long nextAcceptError, nextBindError, nextIncomingTlsError, nextIncomingReadError, nextConnectError, nextTlsError;

    static void SampleLanError(ref long next, string stage, Exception error)
    {
        long due = Volatile.Read(ref next), now = Environment.TickCount64;
        if (now < due || Interlocked.CompareExchange(ref next, now + 15000, due) != due) return;
        OrbitDiagnostics.Failure("lan",stage,error);
    }

    internal LocalMessenger(string folder, X509Certificate2 certificate, Func<IPAddress[]>? addresses = null, int port = Port)
    {
        Directory.CreateDirectory(folder);
        profilePath = Path.Combine(folder, "profile.json");
        routeCachePath = Path.Combine(folder, "route-cache.json");
        this.certificate = certificate;
        this.addresses = addresses ?? ChatIdentity.LocalAddresses;
        listenPort = port;
        profile = ChatProfileStorage.Load(profilePath);
        Id = ChatIdentity.Fingerprint(certificate);
        RemoveOrphanedClipboardImages();
        foreach (var kind in Enum.GetValues<ChatCacheKind>()) RemoveOrphanedMediaFiles(kind);
        nameSyncTimer = new Timer(state => { _ = AnnounceName(); });
        outboxTimer = new Timer(state => { _ = DrainOutbox(); });
        fileTimer = new Timer(state => { _ = RunFileQueue(); });
        LoadRouteHints();
        routeCacheTimer = new Timer(_ => SaveRouteHints());
        avatarTimer = new Timer(state => { _ = FetchAvatar(); });
        ChatAvatars.ChangedByUser += AnnounceAvatar;
    }

    internal string Id { get; }
    internal ChatProfile Profile => Volatile.Read(ref profile);
    internal bool LanListening => Volatile.Read(ref routes).Length != 0;
    internal bool Listening => LanListening || !orbitRoutes.IsEmpty || !roomDeliveries.IsEmpty;
    internal event Action? Changed;

    internal static LocalMessenger Open(string folder, int port = Port)
    {
        var certificate = ChatIdentity.Open(folder);
        try
        {
            var service = new LocalMessenger(folder, certificate, port: port);
            service.ImportCoordinatorSetup(Path.Combine(Catalog.Data, "CoordinatorSetup.txt"));
            service.networkRefresh = new Timer(_ => service.RefreshNetwork());
            NetworkChange.NetworkAddressChanged += service.OnAddressesChanged;
            OrbitDiagnostics.Record("messenger","open",service.Profile.Enabled ? "lan-enabled" : "lan-disabled");
            return service;
        }
        catch (Exception ex) { certificate.Dispose(); OrbitDiagnostics.Failure("messenger","open",ex); throw; }
    }

    internal string ContactCode()
    {
        var current = Volatile.Read(ref routes);
        if (current.Length == 0) throw new InvalidOperationException("Сначала включите локальную сеть.");
        return new ChatContact(Id, Profile.Name, current).Code();
    }

    internal async Task<string> ContactCodeWithVpn(CancellationToken token)
    {
        var current = Volatile.Read(ref routes);
        if (current.Length == 0) return ContactCode();
        string? vpn = current.Any(route => route.Ip is { } ip && ChatTailnet.IsAddress(ip))
            ? await ChatTailnet.LocalName(token).ConfigureAwait(false) : null;
        token.ThrowIfCancellationRequested();
        return new ChatContact(Id, Profile.Name, current) { TailnetName = vpn }.Code();
    }

    internal ChatContact AddContact(string code)
    {
        return SaveContact(ChatContact.FromCode(code), null, null);
    }

    internal ChatContact SaveContact(ChatContact contact, ContactPin? pin, ContactServer? expected)
    {
        if (contact.Id == Id) throw new FormatException("Это ваш собственный код.");
        Change(value =>
        {
            if (IsBlocked(value, contact.Id)) throw new InvalidOperationException("Сначала разблокируйте контакт.");
            var others = value.Contacts.Where(item => item.Id != contact.Id).ToArray();
            if (others.Length >= ContactLimit) throw new InvalidOperationException("Достигнут лимит контактов.");
            if (value.Contacts.FirstOrDefault(item => item.Id == contact.Id) is { } existing)
                contact = contact with
                {
                    Routes = contact.Routes.Length == 0 ? existing.Routes : contact.Routes,
                    TailnetName = contact.Routes.Length == 0 ? existing.TailnetName : contact.TailnetName,
                    Alias = existing.Alias, NameRevision = existing.NameRevision,
                    Name = existing.NameRevision > 0 ? existing.Name : contact.Name
                };
            if (pin != null)
            {
                if (pin.Id != contact.Id || expected == null || value.Coordinator != expected ||
                    value.Coordinator.Server != pin.Server || pin.Server.Length == 0)
                {
                    OrbitDiagnostics.Record("contacts","save","coordinator-mismatch");
                    throw new InvalidOperationException("Сначала выберите тот же координатор, что и у друга.");
                }
                if (pin.Key == expected.Key)
                    throw new InvalidOperationException("В коде указан ключ этого устройства. Проверьте код друга.");
                if (value.DirectPins.Any(old => old.Id == pin.Id && old.Key != pin.Key))
                {
                    OrbitDiagnostics.Record("contacts","save","identity-changed");
                    throw new InvalidOperationException("Ключ друга изменился. Сверьте его с другом и удалите старую привязку в меню контакта.");
                }
                value = value with { DirectPins = value.DirectPins.Where(old => old.Id != pin.Id).Append(pin).ToArray() };
            }
            return value with { Contacts = others.Append(contact).ToArray() };
        });
        OrbitDiagnostics.Record("contacts","save",pin == null ? "lan" : "coordinator");
        WakeOutbox();
        WakeNameSync();
        return contact;
    }

    internal void RemoveContact(string peer)
    {
        Change(value => value with
        {
            DirectPins = value.DirectPins.Where(p => p.Id != peer).ToArray(),
            Contacts = value.Contacts.Where(contact => contact.Id != peer).ToArray(),
            Messages = TrimHistory(value.Messages.Select(row => row.Unread && row.GroupId is null && row.Peer == peer
                ? row with { Unread = false }
                : !WaitsFor(row, peer) ? row : row.GroupId.HasValue ? SettleRecipient(row, peer, declined: true) : Cancel(row)))
        });
        ForgetAvatarRequest(peer);
        WakeOutbox();
        announcedNames.TryRemove(peer, out _);
        seen.TryRemove(peer, out _);
        reachableRoutes.TryRemove(peer, out _);
        ForgetRouteHints(peer);
        incomingLimits.TryRemove(peer, out _);
        CancelPeerFiles(peer);
    }

    internal bool Online(string id) =>
        !IsBlocked(id) && (HasOrbitRoute(id) || MobileRoute(id)!=null ||
            LanListening && seen.TryGetValue(id, out long stamp) && Environment.TickCount64 - stamp < 30000);

    internal void MarkRead(string conversation, IReadOnlySet<(Guid Id, string Peer)> displayed)
    {
        Change(value =>
        {
            bool Matches(ChatMessage message) =>
                message.Unread && message.Conversation == conversation && displayed.Contains((message.Id, message.Peer));
            if (!value.Messages.Any(Matches)) return value;
            return value with { Messages = value.Messages.Select(message =>
                Matches(message) ? message with { Unread = false } : message).ToArray() };
        });
    }

    internal bool PresenceNeedsRefresh(string id) =>
        !IsBlocked(id) && (!seen.TryGetValue(id, out long stamp) || Environment.TickCount64 - stamp >= 12000);

    internal void Resume() => RefreshNetwork();

    internal void Enable(bool value)
    {
        lock (networkLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Change(state => state.Enabled == value ? state : state with { Enabled = value });
            if (value)
            {
                UpdateListeners(AddressSet());
                RefreshRouteHintScope();
                RefreshDiscovery();
            }
            else
            {
                discoverNearby = false;
                networkRefresh?.Change(Timeout.Infinite, Timeout.Infinite);
                StopListeners();
            }
        }
        OrbitDiagnostics.Record("lan","service",!value ? "disabled" : LanListening ? "listening" : "unavailable",
            Volatile.Read(ref routes).Length);
        WakeOutbox();
        WakeFiles();
        WakeNameSync();
        Changed?.Invoke();
    }

    // A verified Orbit network may be the ninth adapter. Keep the listener
    // budget and all existing bindings whenever the address already fits.
    IPAddress? preferredOrbitAddress;
    IPAddress[] AddressSet()
    {
        var available = addresses().Distinct().ToArray();
        if (available.Length <= 8) return available;
        var preferred = Volatile.Read(ref preferredOrbitAddress);
        var selected = available.Take(8).ToArray();
        if (preferred is not null && Array.IndexOf(available, preferred) >= selected.Length)
            selected[^1] = preferred;
        return selected;
    }

    void OnAddressesChanged(object? sender, EventArgs args)
    {
        lock (networkLock)
            if (!disposed && Profile.Enabled) networkRefresh?.Change(650, Timeout.Infinite);
    }

    void RefreshNetwork()
    {
        try
        {
            bool changed;
            lock (networkLock)
            {
                if (disposed || !Profile.Enabled) return;
                changed = UpdateListeners(AddressSet());
                RefreshRouteHintScope();
                changed |= RefreshDiscovery();
            }
            if (!changed) return;
            OrbitDiagnostics.Record("lan","refresh",LanListening ? "listening" : "unavailable",Volatile.Read(ref routes).Length);
            WakeOutbox();
            WakeFiles();
            WakeNameSync();
            Changed?.Invoke();
        }
        catch (Exception ex) when (NetworkError(ex) || ex is NetworkInformationException)
        {
            OrbitDiagnostics.Failure("lan","refresh",ex);
            Changed?.Invoke();
        }
    }

    bool UpdateListeners(IPAddress[] available)
    {
        var removed = listeners.Keys.Where(address => !available.Contains(address)).ToArray();
        foreach (var address in removed)
        {
            listeners[address].Dispose();
            listeners.Remove(address);
        }

        var added = new List<ListeningEndpoint>();
        foreach (var address in available.Where(address => !listeners.ContainsKey(address)))
        {
            var listener = new TcpListener(address, listenPort);
            try { listener.Start(12); }
            catch (SocketException ex)
            {
                listener.Stop();
                SampleLanError(ref nextBindError,"bind",ex);
                continue;
            }
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            var binding = new ListeningEndpoint(listener, new ChatRoute(address.ToString(), endpoint.Port));
            listeners.Add(address, binding);
            added.Add(binding);
        }

        // A newly attached adapter can take time to become ready to bind.
        if (listeners.Count < available.Length) networkRefresh?.Change(10000, Timeout.Infinite);
        if (added.Count == 0 && removed.Length == 0) return false;
        if (listeners.Count == 0)
        {
            StopListeners();
            return true;
        }

        listening ??= new CancellationTokenSource();
        deliveryDelays.Clear();
        Volatile.Write(ref routes, listeners.Values.Select(binding => binding.Route).ToArray());
        RefreshAvatarRoute();
        foreach (var binding in added) _ = Accept(binding.Listener, binding.Token);
        return true;
    }

    void StopListeners()
    {
        Volatile.Write(ref routes, Array.Empty<ChatRoute>());
        RefreshAvatarRoute();
        nameSyncTimer.Change(Timeout.Infinite, Timeout.Infinite);
        outboxTimer.Change(Timeout.Infinite, Timeout.Infinite);
        fileTimer.Change(Timeout.Infinite, Timeout.Infinite);
        deliveryDelays.Clear();
        announcedNames.Clear();
        StopDiscovery();
        if (disposed || orbitRoutes.IsEmpty && roomDeliveries.IsEmpty) StopChatBudget();
        foreach (var binding in listeners.Values) binding.Dispose();
        listeners.Clear();
        seen.Clear();
    }

    void StopChatBudget()
    {
        listening?.Cancel();
        listening?.Dispose();
        listening = null;
    }

    async Task Accept(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                if (clients.Wait(0)) _ = Receive(client, token);
                else client.Dispose();
            }
        }
        catch (Exception ex) when (NetworkError(ex))
        {
            if (!token.IsCancellationRequested) SampleLanError(ref nextAcceptError,"accept",ex);
        }
    }

    async Task Receive(TcpClient client, CancellationToken token)
    {
        using (client)
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            budget.CancelAfter(4500);
            bool controlSlot = true;
            bool authenticated = false;
            try
            {
                using var stream = new SslStream(client.GetStream(), false, (_, remote, _, _) =>
                    remote is not null && Contact(ChatIdentity.Fingerprint(remote)) is not null);
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = Protocols,
                    CertificateChainPolicy = ChatIdentity.ChainPolicy()
                }, budget.Token).ConfigureAwait(false);
                if (!stream.IsMutuallyAuthenticated || stream.RemoteCertificate is not { } remote)
                    return;
                string peer = ChatIdentity.Fingerprint(remote);
                if (Contact(peer) is null) return;
                authenticated = true;

                var frame = await Read(stream, budget.Token).ConfigureAwait(false);
                if (frame.Version != 1 || frame.Id == Guid.Empty || token.IsCancellationRequested) return;
                if (frame.ListenPort is >= 1024 and <= 65535 && client.Client.RemoteEndPoint is IPEndPoint source)
                    RememberRoute(peer, new ChatRoute(source.Address.ToString(), frame.ListenPort));
                if (frame.Kind == "file-upload")
                {
                    if (!inboundFiles.Wait(0)) return;
                    // The upload owns a transfer slot once the peer and frame have been authenticated.
                    controlSlot = false;
                    clients.Release();
                    try { await ReceiveUpload(peer, frame, stream, budget).ConfigureAwait(false); }
                    finally { inboundFiles.Release(); }
                    return;
                }
                // Avatar requests only use a mutually authenticated LAN socket.
                Frame? reply = frame.Kind == AvatarGet ? AnswerAvatar(peer, frame) : ProcessChatFrame(peer,frame);
                if (reply is null || Contact(peer) is null || token.IsCancellationRequested) return;
                RememberRouteHints(peer, frame);
                RememberName(peer, frame);
                ObserveAvatar(peer, frame);
                seen[peer] = Environment.TickCount64;
                int localPort = (client.Client.LocalEndPoint as IPEndPoint)?.Port ?? 0;
                await Write(stream, WithRouteHints(reply, localPort), budget.Token).ConfigureAwait(false);
                Changed?.Invoke();
            }
            catch (Exception ex) when (NetworkError(ex) || ex is JsonException)
            {
                if (!token.IsCancellationRequested)
                {
                    if (authenticated) SampleLanError(ref nextIncomingReadError,"receive",ex);
                    else SampleLanError(ref nextIncomingTlsError,"incoming-tls",ex);
                }
            }
            finally { if (controlSlot) clients.Release(); }
        }
    }

    Frame? ProcessChatFrame(string peer, Frame frame) => frame.Kind switch
    {
        "group-call-state" => GroupCallReply(peer, frame),
        "direct-call-state" => DirectCallReply(peer, frame),
        "file-offer" or "file-cancel" => ReceiveFileControl(peer, frame),
        _ => ReceiveFrame(peer, frame) is { } result ? new Frame(1, result, frame.Id) : null
    };

    internal Task<bool> Ping(string peer, CancellationToken token) => Contact(peer) is { } contact
        ? Exchange(contact, new Frame(1, "ping", Guid.NewGuid()), token) : Task.FromResult(false);

    ChatContact? Contact(string id, bool includeBlocked = false)
    {
        var current = Profile;
        return includeBlocked || !IsBlocked(current, id)
            ? current.Contacts.FirstOrDefault(contact => contact.Id == id) : null;
    }

    async Task<bool> Exchange(ChatContact contact, Frame request, CancellationToken token) =>
        await ExchangeReceipt(contact, request, token).ConfigureAwait(false) == "ack";

    async Task<string?> ExchangeReceipt(ChatContact contact, Frame request, CancellationToken token) =>
        (await ExchangeReply(contact, request, token).ConfigureAwait(false))?.Kind;

    async Task<Frame?> ExchangeReply(ChatContact contact, Frame request, CancellationToken token)
    {
        if (request.CallAction != ChatCallAction.End && IsBlocked(contact.Id)) return null;
        using var budget = NetworkBudget(token, 4000);
        if (budget is null) return null;
        try
        {
            var reply = await DeliverChatFrame(contact,request,budget.Token).ConfigureAwait(false);
            if (reply == null || budget.IsCancellationRequested)
            {
                if (budget.IsCancellationRequested && !token.IsCancellationRequested && request.Kind == RepeatableCall)
                    OrbitDiagnostics.Record("signaling","send","timeout");
                return null;
            }
            RememberName(contact.Id,reply);
            Changed?.Invoke();
            return reply;
        }
        catch (Exception ex) when (NetworkError(ex) || ex is JsonException)
        {
            if (!token.IsCancellationRequested && request.Kind == RepeatableCall)
            {
                if (budget.IsCancellationRequested) OrbitDiagnostics.Record("signaling","send","timeout");
                else OrbitDiagnostics.Failure("signaling","send",ex);
            }
            return null;
        }
    }

    async Task<RouteReply?> FirstReceipt(ChatContact contact, Frame request, CancellationToken token)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
        var started = new ConcurrentDictionary<ChatRoute, byte>();
        int leading = 0;
        var pending = ConnectCandidates(contact, race.Token).Select(Attempt).ToList();
        try
        {
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(completed);
                if (await completed.ConfigureAwait(false) is { } reply) return reply;
            }
            return null;
        }
        finally
        {
            race.Cancel();
            await Task.WhenAll(pending).ConfigureAwait(false);
        }

        Task<RouteReply?> Attempt(Task<RouteConnection?> connection) =>
            ExchangeOnRoute(connection, request, race.Token, async (route, cancel) =>
            {
                if (!started.TryAdd(route, 0)) return false;
                // Give the leading connection time to acknowledge before retrying the same frame.
                if (Interlocked.Exchange(ref leading, 1) != 0)
                    await Task.Delay(250, cancel).ConfigureAwait(false);
                return true;
            });
    }

    async Task<RouteReply?> ExchangeOnRoute(Task<RouteConnection?> pending, Frame request, CancellationToken token,
        Func<ChatRoute, CancellationToken, Task<bool>>? beforeSend = null)
    {
        try
        {
            using var connection = await pending.ConfigureAwait(false);
            if (connection is null || beforeSend is not null &&
                !await beforeSend(connection.Route, token).ConfigureAwait(false)) return null;
            token.ThrowIfCancellationRequested();
            await Write(connection.Stream, WithRouteHints(request, connection.LocalListenPort), token).ConfigureAwait(false);
            var reply = await Read(connection.Stream, token).ConfigureAwait(false);
            if (reply.Version != 1 || reply.Id != request.Id || !RepliesTo(request,reply)) return null;
            return new RouteReply(connection.Route, reply);
        }
        catch (Exception ex) when (NetworkError(ex) || ex is JsonException) { return null; }
    }

    static bool RepliesTo(Frame request, Frame reply) => request.Kind switch
    {
        AvatarGet => reply.Kind == AvatarResponse,
        "group-call-state" or "direct-call-state" =>
            reply.Kind == request.Kind && reply.GroupId == request.GroupId && reply.CallId != Guid.Empty,
        "file-offer" or "file-cancel" => FileReplyMatches(request, reply),
        "text" => reply.Kind is "ack" or RateLimited,
        "group-text" => reply.Kind is "ack" or "group-declined" or RateLimited,
        _ => reply.Kind == "ack"
    };

    CancellationTokenSource? NetworkBudget(CancellationToken token, int milliseconds)
    {
        lock (networkLock)
        {
            if (listening is null) return null;
            var budget = CancellationTokenSource.CreateLinkedTokenSource(token, listening.Token);
            budget.CancelAfter(milliseconds);
            return budget;
        }
    }

    sealed record ObservedRoute(ChatRoute Route, long Time);

    void RememberRoute(string peer, ChatRoute route)
    {
        if (!route.IsValid || Contact(peer) is null) return;
        var observed = new ObservedRoute(route, Environment.TickCount64);
        reachableRoutes.AddOrUpdate(peer, _ => new[] { observed }, (_, previous) =>
            previous.Where(item => item.Route.Address != route.Address).Prepend(observed).Take(8).ToArray());
    }

    IEnumerable<ChatRoute> VerifiedRoutes(string peer, long lifetime)
    {
        long cutoff = Environment.TickCount64 - lifetime;
        return reachableRoutes.TryGetValue(peer, out var observed)
            ? observed.Where(item => item.Time >= cutoff).Select(item => item.Route)
            : Enumerable.Empty<ChatRoute>();
    }

    IEnumerable<ChatRoute> CandidateRoutes(ChatContact contact)
    {
        var candidates = VerifiedRoutes(contact.Id, 30 * 60 * 1000).Concat(AdvertisedRoutes(contact.Id)).Concat(contact.Routes);
        if (Volatile.Read(ref discovery) is { } nearby)
            candidates = candidates.Concat(nearby.CandidateRoutes(contact.Id));
        return candidates.Distinct();
    }

    IEnumerable<Task<RouteConnection?>> ConnectCandidates(ChatContact contact, CancellationToken token)
    {
        if (!LanListening) yield break;
        foreach (var route in CandidateRoutes(contact)) yield return Connect(route, contact.Id, token);
        if (ChatTailnet.Normalize(contact.TailnetName) is { } host) yield return ConnectTailnet(host, contact, token);
    }

    Task<RouteConnection?> Fastest(ChatContact contact, CancellationToken token) =>
        FastestConnection(cancel => ConnectCandidates(contact, cancel), token);

    internal static async Task<T?> FastestConnection<T>(Func<CancellationToken, IEnumerable<Task<T?>>> connect,
        CancellationToken token) where T : class, IDisposable
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = connect(race.Token).ToList();
        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(completed);
            if (await completed.ConfigureAwait(false) is not { } stream) continue;
            race.Cancel();
            foreach (var other in pending) _ = Discard(other);
            return stream;
        }
        return null;
    }

    async Task<RouteConnection?> ConnectTailnet(string host, ChatContact contact, CancellationToken token)
    {
        try
        {
            await Task.Delay(250, token).ConfigureAwait(false);
            var addresses = await ChatTailnet.Resolve(host, token).ConfigureAwait(false);
            int port = contact.Routes.FirstOrDefault(route => route.Ip is { } ip && ChatTailnet.IsAddress(ip))?.Port ?? contact.Routes.FirstOrDefault()?.Port ?? Port;
            foreach (var address in addresses)
                if (await Connect(new ChatRoute(address.ToString(), port), contact.Id, token).ConfigureAwait(false) is { } connected)
                    return connected;
        }
        catch (Exception ex) when (NetworkError(ex)) { }
        return null;
    }

    async Task<RouteConnection?> Connect(ChatRoute route, string expected, CancellationToken token)
    {
        if (route.Ip is not { } address) return null;
        var client = new TcpClient(AddressFamily.InterNetwork);
        SslStream? stream = null;
        try
        {
            await client.ConnectAsync(address, route.Port, token).ConfigureAwait(false);
            stream = new SslStream(client.GetStream(), false, (_, remote, _, _) =>
                remote is not null && ChatIdentity.Fingerprint(remote) == expected);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "orbit-local",
                ClientCertificates = new X509CertificateCollection { certificate },
                EnabledSslProtocols = Protocols,
                CertificateChainPolicy = ChatIdentity.ChainPolicy()
            }, token).ConfigureAwait(false);
            if (!stream.IsMutuallyAuthenticated) throw new AuthenticationException();
            string? local = (client.Client.LocalEndPoint as IPEndPoint)?.Address.ToString();
            int localPort = Volatile.Read(ref routes).FirstOrDefault(candidate => candidate.Address == local)?.Port ?? 0;
            return new RouteConnection(stream, route, localPort);
        }
        catch (Exception ex) when (NetworkError(ex))
        {
            if (!token.IsCancellationRequested)
            {
                if (stream == null) SampleLanError(ref nextConnectError,"connect",ex);
                else SampleLanError(ref nextTlsError,"outgoing-tls",ex);
            }
            stream?.Dispose();
            client.Dispose();
            return null;
        }
    }

    static async Task Discard<T>(Task<T?> connection) where T : class, IDisposable
    {
        using var ignored = await connection.ConfigureAwait(false);
    }

    void Change(Func<ChatProfile, ChatProfile> change)
    {
        bool updated;
        lock (profileLock)
        {
            var next = change(profile);
            updated = !ReferenceEquals(next, profile);
            if (updated)
            {
                next = RememberTrimmedSubmissions(profile, next);
                var previousAttachments = profile.Attachments;
                ChatProfileStorage.Save(profilePath, next);
                Volatile.Write(ref profile, next);
                if (!ReferenceEquals(previousAttachments, next.Attachments) &&
                    previousAttachments.Length >= FileHistoryLimit - PendingFileLimit &&
                    previousAttachments.Any(row => row.CachedMedia))
                    RemoveRetiredMediaFiles(previousAttachments, next.Attachments);
            }
        }
        if (updated) Changed?.Invoke();
    }

    static ChatProfile Append(ChatProfile value, ChatMessage message) =>
        value with { Messages = TrimHistory(value.Messages.Append(message)) };

    static async Task<Frame> Read(Stream stream, CancellationToken token)
    {
        var body = await OrbitFrames.ReadAsync(stream, OrbitFrames.Peer, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<Frame>(body) ?? throw new InvalidDataException("Пустое сообщение.");
    }

    static async Task Write(Stream stream, Frame frame, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(frame);
        await OrbitFrames.WriteAsync(stream, body, OrbitFrames.Peer, token).ConfigureAwait(false);
    }

    static bool NetworkError(Exception ex) => ex is IOException or InvalidDataException or SocketException or AuthenticationException or
        OperationCanceledException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException;

    sealed record Frame(int Version, string Kind, Guid Id, string? Text = null, Guid? GroupId = null,
        string[]? Members = null, int ListenPort = 0, Guid? CallId = null, ChatCallAction? CallAction = null, int CallRevision = 0,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string[]? Addresses = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? CallProposal = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool CallReserved = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? CallMember = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Guid? CallTarget = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        FilePacket? File = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? AdvertisedName = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        long NameRevision = 0,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool CallScreenAudio = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? AvatarHash = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        bool CallMediaReset = false);

    sealed class ListeningEndpoint(TcpListener listener, ChatRoute route) : IDisposable
    {
        readonly CancellationTokenSource lifetime = new();

        internal TcpListener Listener => listener;
        internal ChatRoute Route => route;
        internal CancellationToken Token => lifetime.Token;

        public void Dispose()
        {
            lifetime.Cancel();
            listener.Stop();
            lifetime.Dispose();
        }
    }

    sealed record RouteReply(ChatRoute Route, Frame Reply);

    sealed record RouteConnection(SslStream Stream, ChatRoute Route, int LocalListenPort) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }

    public void Dispose()
    {
        lock (networkLock)
        {
            if (disposed) return;
            disposed = true;
            OrbitDiagnostics.Record("messenger","close");
            ChatAvatars.ChangedByUser -= AnnounceAvatar;
            lock (avatarLock) avatarTimer.Dispose();
            foreach (var route in orbitRoutes.Keys) route.Stop();
            orbitRoutes.Clear();
            roomDeliveries.Clear();
            if (networkRefresh is not null)
            {
                NetworkChange.NetworkAddressChanged -= OnAddressesChanged;
                networkRefresh.Dispose();
                networkRefresh = null;
            }
            discoverNearby = false;
            StopListeners();
            nameSyncTimer.Dispose();
            outboxTimer.Dispose();
            fileTimer.Dispose();
            CloseRouteCache();
            certificate.Dispose();
        }
    }
}
