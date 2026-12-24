using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed record NearbyContact(Guid Id, string Name, string? ExistingContactId = null)
{
    internal string Code => Id.ToString("N")[..10].ToUpperInvariant();
}

sealed class LocalDiscovery : IDisposable
{
    internal const int Port = 32719;
    const int BeaconLimit = 1024;
    const int PairLimit = 8192;
    const int NearbyLimit = 48;
    const int NearbyRouteLimit = 8;
    const int NearbyLifetime = 8000;
    const int PromptWindow = 30000;
    const int PromptLimit = 6;
    const int PromptLimitPerPeer = 4;
    const string Protocol = "orbit-nearby1";
    static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.71.18"), Port);
    static readonly SslProtocols Tls = SslProtocols.Tls12 | SslProtocols.Tls13;

    sealed record Link(ChatLanInterface Network, TcpListener Listener, UdpClient Announcer, int ChatPort);
    sealed record Beacon(string Version, Guid Id, string Name, int Port, int ChatPort, string Commitment);
    sealed record Observation(Beacon Beacon, IPEndPoint EndPoint, long Seen);
    sealed record NearbyConnection(SslStream Stream, Observation Route, string Peer) : IDisposable
    {
        public void Dispose() => Stream.Dispose();
    }
    sealed record Lease(Guid Id, long Issued, Guid Previous);
    sealed record PairFrame(string Kind, Guid Attempt, Guid Target = default, string? Value = null);
    sealed record PairClaim(bool Outgoing, CancellationTokenSource Budget)
    {
        internal void Cancel()
        {
            try { Budget.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    readonly LocalMessenger messenger;
    readonly X509Certificate2 certificate;
    readonly Link[] links;
    readonly UdpClient receiver;
    readonly CancellationTokenSource lifetime = new();
    readonly CancellationToken stopping;
    readonly ConcurrentDictionary<Guid, Observation[]> nearby = new();
    readonly ConcurrentDictionary<string, PairClaim> pending = new(StringComparer.Ordinal);
    readonly SemaphoreSlim inbound = new(3);
    readonly SemaphoreSlim outbound = new(1);
    readonly Queue<(string Peer, long At)> pairingPrompts = new();
    Lease lease = new(Guid.NewGuid(), Environment.TickCount64, Guid.Empty);

    LocalDiscovery(LocalMessenger messenger, X509Certificate2 certificate, UdpClient receiver, Link[] links)
    {
        this.messenger = messenger;
        this.certificate = certificate;
        this.receiver = receiver;
        this.links = links;
        stopping = lifetime.Token;
        foreach (var link in links) _ = Accept(link);
        _ = ReceiveBeacons();
        _ = Announce();
    }

    internal string Code => new NearbyContact(Volatile.Read(ref lease).Id, "").Code;

    internal static LocalDiscovery? Open(LocalMessenger messenger, X509Certificate2 certificate,
        ChatLanInterface[] networks, int pairingPort)
    {
        var receiver = new UdpClient(AddressFamily.InterNetwork);
        var links = new List<Link>();
        try
        {
            receiver.ExclusiveAddressUse = false;
            receiver.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            receiver.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
            foreach (var network in networks)
            {
                int chatPort = messenger.DiscoveryChatPort(network.Address);
                if (chatPort != 0 && OpenLink(receiver, network, pairingPort, chatPort) is { } link) links.Add(link);
            }
            if (links.Count > 0) return new LocalDiscovery(messenger, certificate, receiver, links.ToArray());
        }
        catch (SocketException) { }
        receiver.Dispose();
        foreach (var link in links) Close(link);
        return null;
    }

    static Link? OpenLink(UdpClient receiver, ChatLanInterface network, int port, int chatPort)
    {
        var listener = new TcpListener(network.Address, port);
        UdpClient? announcer = null;
        try
        {
            listener.Start(5);
            announcer = new UdpClient(new IPEndPoint(network.Address, 0));
            announcer.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, network.Address.GetAddressBytes());
            announcer.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            receiver.JoinMulticastGroup(Group.Address, network.Address);
            return new Link(network, listener, announcer, chatPort);
        }
        catch (SocketException)
        {
            listener.Stop();
            announcer?.Dispose();
            return null;
        }
    }

    async Task Announce()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            do
            {
                var current = Volatile.Read(ref lease);
                if (Environment.TickCount64 - current.Issued >= 120000)
                {
                    current = new Lease(Guid.NewGuid(), Environment.TickCount64, current.Id);
                    Volatile.Write(ref lease, current);
                }
                string commitment = Commitment(current.Id, messenger.Id);
                foreach (var link in links)
                {
                    int port = ((IPEndPoint)link.Listener.LocalEndpoint).Port;
                    var beacon = new Beacon(Protocol, current.Id, messenger.Profile.Name, port, link.ChatPort, commitment);
                    try { await link.Announcer.SendAsync(JsonSerializer.SerializeToUtf8Bytes(beacon), Group, stopping).ConfigureAwait(false); }
                    catch (SocketException) { }
                }
            } while (await timer.WaitForNextTickAsync(stopping).ConfigureAwait(false));
        }
        catch (Exception ex) when (NetworkError(ex)) { }
    }

    async Task ReceiveBeacons()
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var packet = await receiver.ReceiveAsync(stopping).ConfigureAwait(false);
                if (packet.Buffer.Length is < 40 or > BeaconLimit ||
                    !links.Any(link => link.Network.Contains(packet.RemoteEndPoint.Address))) continue;
                try
                {
                    var beacon = JsonSerializer.Deserialize<Beacon>(packet.Buffer);
                    if (beacon is not { Version: Protocol, Port: >= 1024 and <= 65535, ChatPort: >= 1024 and <= 65535, Commitment.Length: 64 } ||
                        beacon.Id == Guid.Empty || OwnLease(beacon.Id) || !ValidName(beacon.Name) ||
                        !beacon.Commitment.All(Uri.IsHexDigit)) continue;
                    RecordObservation(new Observation(beacon, new IPEndPoint(packet.RemoteEndPoint.Address, beacon.Port),
                        Environment.TickCount64));
                }
                catch (JsonException) { }
            }
        }
        catch (Exception ex) when (NetworkError(ex)) { }
    }

    void RecordObservation(Observation observation)
    {
        var id = observation.Beacon.Id;
        if (nearby.Count >= NearbyLimit && !nearby.ContainsKey(id)) Prune();
        if (nearby.Count >= NearbyLimit && !nearby.ContainsKey(id)) return;
        nearby.AddOrUpdate(id, _ => new[] { observation }, (_, routes) =>
        {
            if (routes[0].Beacon.Commitment != observation.Beacon.Commitment) return routes;
            // Each adapter advertises the same device ID but a different listening address.
            return routes.Where(route => !route.EndPoint.Address.Equals(observation.EndPoint.Address))
                .Prepend(observation).Take(NearbyRouteLimit).ToArray();
        });
    }

    internal NearbyContact[] Contacts()
    {
        Prune();
        var profile = messenger.Profile;
        var known = profile.Contacts;
        return nearby.Values.Select(routes => routes[0])
            .Where(item => !profile.BlockedContacts.Any(contact => MatchesContact(item, contact.Id))).Select(item =>
        {
            string? existing = known.FirstOrDefault(contact => MatchesContact(item, contact.Id))?.Id;
            return new NearbyContact(item.Beacon.Id, item.Beacon.Name, existing);
        }).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Id).ToArray();
    }

    internal ChatRoute[] CandidateRoutes(string peer)
    {
        long expiry = Environment.TickCount64 - NearbyLifetime;
        return nearby.Values.Where(routes => MatchesContact(routes[0], peer)).SelectMany(routes => routes)
            .Where(item => item.Seen >= expiry)
            .Select(item => new ChatRoute(item.EndPoint.Address.ToString(), item.Beacon.ChatPort))
            .Distinct().Take(8).ToArray();
    }

    static bool MatchesContact(Observation observation, string peer) =>
        Commitment(observation.Beacon.Id, peer) == observation.Beacon.Commitment;

    void Prune()
    {
        long expiry = Environment.TickCount64 - NearbyLifetime;
        foreach (var item in nearby)
        {
            if (item.Value.All(route => route.Seen >= expiry)) continue;
            var recent = item.Value.Where(route => route.Seen >= expiry).ToArray();
            if (recent.Length == 0) nearby.TryRemove(item);
            else nearby.TryUpdate(item.Key, recent, item.Value);
        }
    }

    bool OwnLease(Guid value)
    {
        var current = Volatile.Read(ref lease);
        return value == current.Id || value == current.Previous && Environment.TickCount64 - current.Issued < 10000;
    }

    async Task Accept(Link link)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var client = await link.Listener.AcceptTcpClientAsync(stopping).ConfigureAwait(false);
                if (client.Client.RemoteEndPoint is IPEndPoint from && link.Network.Contains(from.Address) && inbound.Wait(0))
                    _ = ReceivePairing(client);
                else client.Dispose();
            }
        }
        catch (Exception ex) when (NetworkError(ex)) { }
    }

    bool ClaimPair(string peer, PairClaim claim)
    {
        while (!pending.TryAdd(peer, claim))
        {
            // When requests cross, both sides keep the same direction.
            if (claim.Outgoing || string.CompareOrdinal(messenger.Id, peer) < 0) return false;
            if (!pending.TryGetValue(peer, out var previous)) continue;
            if (!previous.Outgoing) return false;
            if (!pending.TryUpdate(peer, claim, previous)) continue;
            previous.Cancel();
            return true;
        }
        return true;
    }

    internal void CancelPair(string peer)
    {
        if (pending.TryGetValue(peer, out var claim)) claim.Cancel();
    }

    bool TakePairingPrompt(string peer)
    {
        lock (pairingPrompts)
        {
            long now = Environment.TickCount64;
            while (pairingPrompts.TryPeek(out var oldest) && now - oldest.At >= PromptWindow)
                pairingPrompts.Dequeue();
            if (pairingPrompts.Count >= PromptLimit || pairingPrompts.Count(prompt => prompt.Peer == peer) >= PromptLimitPerPeer)
                return false;
            pairingPrompts.Enqueue((peer, now));
            return true;
        }
    }

    async Task ReceivePairing(TcpClient client)
    {
        using (client)
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(stopping))
        {
            string? claimed = null;
            var claim = new PairClaim(Outgoing: false, budget);
            budget.CancelAfter(6000);
            try
            {
                using var stream = new SslStream(client.GetStream(), false, (_, remote, _, _) =>
                    remote is not null && ChatIdentity.Fingerprint(remote) != messenger.Id);
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = Tls,
                    CertificateChainPolicy = ChatIdentity.ChainPolicy()
                }, budget.Token).ConfigureAwait(false);
                if (!stream.IsMutuallyAuthenticated || stream.RemoteCertificate is not { } remote) return;
                string peer = ChatIdentity.Fingerprint(remote);
                var hello = await Read(stream, budget.Token).ConfigureAwait(false);
                if (hello.Kind != "request" || hello.Attempt == Guid.Empty || hello.Target == Guid.Empty ||
                    !OwnLease(hello.Target) || !ValidName(hello.Value) || messenger.IsBlocked(peer) || !ClaimPair(peer, claim)) return;
                claimed = peer;
                if (messenger.IsBlocked(peer) || !TakePairingPrompt(peer)) return;
                budget.CancelAfter(50000);
                string comparison = Comparison(hello.Target, hello.Attempt, peer, messenger.Id);
                var approval = messenger.ApproveNearby(peer, hello.Value!, comparison, incoming: true, budget.Token);
                var response = Read(stream, budget.Token);
                if (await Task.WhenAny(approval, response).ConfigureAwait(false) == response)
                {
                    budget.Cancel();
                    _ = Observe(approval);
                    await response.ConfigureAwait(false);
                    return;
                }
                if (!await approval.ConfigureAwait(false))
                {
                    await Write(stream, new PairFrame("declined", hello.Attempt), budget.Token).ConfigureAwait(false);
                    budget.Cancel();
                    _ = Observe(response);
                    return;
                }
                await Write(stream, new PairFrame("accepted", hello.Attempt), budget.Token).ConfigureAwait(false);
                var reply = await response.ConfigureAwait(false);
                if (reply is not { Kind: "card", Value: not null } || reply.Attempt != hello.Attempt ||
                    ChatContact.FromCode(reply.Value).Id != peer) return;
                string ownCode = await messenger.ContactCodeWithVpn(budget.Token).ConfigureAwait(false);
                messenger.SaveNearby(this, reply.Value, budget.Token);
                await Write(stream, new PairFrame("card", hello.Attempt, Value: ownCode), budget.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (NetworkError(ex)) { }
            finally
            {
                if (claimed is not null) pending.TryRemove(new KeyValuePair<string, PairClaim>(claimed, claim));
                budget.Cancel();
                inbound.Release();
            }
        }
    }

    internal async Task<ChatContact?> Connect(Guid id, CancellationToken token)
    {
        if (!nearby.TryGetValue(id, out var routes)) return null;
        long expiry = Environment.TickCount64 - NearbyLifetime;
        var candidates = routes.Where(route => route.Seen >= expiry).ToArray();
        if (candidates.Length == 0 || !outbound.Wait(0)) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stopping, token);
        budget.CancelAfter(6000);
        string? claimed = null;
        var claim = new PairClaim(Outgoing: true, budget);
        try
        {
            using var connected = await LocalMessenger.FastestConnection(
                cancel => candidates.Select(candidate => ConnectNearby(candidate, cancel)), budget.Token).ConfigureAwait(false);
            if (connected is null || budget.IsCancellationRequested) return null;
            var stream = connected.Stream;
            string peer = connected.Peer;
            if (peer == messenger.Id || messenger.IsBlocked(peer) || !ClaimPair(peer, claim)) return null;
            claimed = peer;
            Guid attempt = Guid.NewGuid();
            await Write(stream, new PairFrame("request", attempt, id, messenger.Profile.Name), budget.Token).ConfigureAwait(false);
            budget.CancelAfter(51000);
            string comparison = Comparison(id, attempt, messenger.Id, peer);
            var approval = messenger.ApproveNearby(peer, connected.Route.Beacon.Name, comparison, incoming: false, budget.Token);
            var reply = Read(stream, budget.Token);
            if (await Task.WhenAny(approval, reply).ConfigureAwait(false) == reply &&
                (await reply.ConfigureAwait(false) is not { Kind: "accepted" } early || early.Attempt != attempt))
            {
                budget.Cancel();
                _ = Observe(approval);
                return null;
            }
            if (!await approval.ConfigureAwait(false))
            {
                budget.Cancel();
                _ = Observe(reply);
                return null;
            }
            if (await reply.ConfigureAwait(false) is not { Kind: "accepted" } accepted || accepted.Attempt != attempt) return null;
            string ownCode = await messenger.ContactCodeWithVpn(budget.Token).ConfigureAwait(false);
            await Write(stream, new PairFrame("card", attempt, Value: ownCode), budget.Token).ConfigureAwait(false);
            var card = await Read(stream, budget.Token).ConfigureAwait(false);
            if (card is not { Kind: "card", Value: not null } || card.Attempt != attempt ||
                ChatContact.FromCode(card.Value).Id != peer) return null;
            return messenger.SaveNearby(this, card.Value, budget.Token);
        }
        catch (Exception ex) when (NetworkError(ex)) { return null; }
        finally
        {
            budget.Cancel();
            if (claimed is not null) pending.TryRemove(new KeyValuePair<string, PairClaim>(claimed, claim));
            outbound.Release();
        }
    }

    async Task<NearbyConnection?> ConnectNearby(Observation target, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        SslStream? stream = null;
        try
        {
            await client.ConnectAsync(target.EndPoint, token).ConfigureAwait(false);
            stream = new SslStream(client.GetStream(), false, (_, remote, _, _) =>
                remote is not null && Commitment(target.Beacon.Id, ChatIdentity.Fingerprint(remote)) == target.Beacon.Commitment);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "orbit-nearby",
                ClientCertificates = new X509CertificateCollection { certificate },
                EnabledSslProtocols = Tls,
                CertificateChainPolicy = ChatIdentity.ChainPolicy()
            }, token).ConfigureAwait(false);
            if (stream.IsMutuallyAuthenticated && stream.RemoteCertificate is { } remote)
                return new NearbyConnection(stream, target, ChatIdentity.Fingerprint(remote));
        }
        catch (Exception ex) when (NetworkError(ex)) { }
        stream?.Dispose();
        client.Dispose();
        return null;
    }

    static async Task Observe(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) when (NetworkError(ex)) { }
    }

    static bool ValidName(string? name) => name is { Length: > 0 and <= 48 } && !name.Any(char.IsControl);

    static string Commitment(Guid lease, string id) => Digest(Protocol + ":" + lease.ToString("N") + ":" + id);
    static string Comparison(Guid lease, Guid attempt, string requester, string recipient) =>
        Digest(Protocol + ":" + lease.ToString("N") + ":" + attempt.ToString("N") + ":" + requester + ":" + recipient)[..12];
    static string Digest(string input) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(input)));

    static async Task<PairFrame> Read(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32BigEndian(header);
        if (size is < 1 or > PairLimit) throw new InvalidDataException("Пакет подключения превышает допустимый размер.");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<PairFrame>(payload) ?? throw new InvalidDataException("Пустой пакет подключения.");
    }

    static async Task Write(Stream stream, PairFrame frame, CancellationToken token)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(frame);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }

    static bool NetworkError(Exception ex) => ex is IOException or SocketException or AuthenticationException or
        OperationCanceledException or ObjectDisposedException or InvalidOperationException or UnauthorizedAccessException or
        FormatException or JsonException;

    static void Close(Link link)
    {
        link.Listener.Stop();
        link.Announcer.Dispose();
    }

    public void Dispose()
    {
        lifetime.Cancel();
        receiver.Dispose();
        foreach (var link in links) Close(link);
        lifetime.Dispose();
    }
}
