using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

// A VPN slot is a possible route, never a contact identity. Only the local
// messenger can match an existing, unblocked contact by mutual TLS and ACK.
internal sealed partial class GroupNetworkWindow
{
    sealed class LanHint(string ticket, string address)
    {
        internal readonly string Ticket = ticket, Address = address;
        internal readonly CancellationTokenSource Stop = new();
        internal string? Contact;
        internal long Due;
        internal int FailureCount;
        internal bool Checking;
    }

    readonly Dictionary<string, LanHint> lanHints = new(StringComparer.Ordinal);
    LocalMessenger? lanService;
    string lanAddress = "";
    int lanChecks;

    internal string? ConfirmedContact(string memberId)
    {
        if (meshClosed || !meshLoaded || !mesh.Active || !lanHints.TryGetValue(memberId, out var hint) ||
            hint.Contact is not { } id || lanService is not { Listening:true } service ||
            Host.LocalService?.Invoke() != service || !service.KnowsOrbitContact(id)) return null;
        return id;
    }

    void RefreshOrbitLan(GroupStatus? status)
    {
        var service = status is { Active:true, Established:true } && Host.LocalService?.Invoke() is { } current &&
            current.Profile.Enabled ? current : null;
        var address = service != null ? status!.Address : "";
        bool reset = lanService != service || lanAddress != address;
        bool changed = false;
        if (reset)
        {
            lanService?.PreferOrbitAdapter(null);
            lanAddress = address;
            lanService = service;
            service?.PreferOrbitAdapter(address);
        }
        if (service == null && lanHints.Count == 0) return;
        var allowed = new Dictionary<string,GroupMember>(StringComparer.Ordinal);
        if (service != null && service.HasOrbitListener(address) && service.Profile.Contacts.Length != 0)
            foreach (var m in status!.Members)
                if (m.Linked && m.Active && m.Allowed && m.Remote && m.Ticket.Length != 0 && m.ID != status.Self)
                    allowed[m.ID] = m;
        foreach (var (member, hint) in lanHints.ToArray())
        {
            if (!reset && allowed.TryGetValue(member, out var m) && m.Ticket == hint.Ticket && m.Address == hint.Address) continue;
            lanHints.Remove(member);
            hint.Stop.Cancel();
            hint.Stop.Dispose();
            changed |= hint.Contact != null;
        }
        if (service is { Listening:true })
        {
            foreach (var m in allowed.Values)
            {
                if (!lanHints.TryGetValue(m.ID, out var hint))
                    lanHints[m.ID] = hint = new LanHint(m.Ticket, m.Address);
                if (hint.Contact is { } id && !service.KnowsOrbitContact(id))
                {
                    hint.Contact = null;
                    changed = true;
                }
            }
            // Prefer new arrivals and overdue checks so a large room cannot
            // starve later peers if some endpoints are offline or refuse TLS.
            if (lanChecks < 3)
            {
                long now = Environment.TickCount64;
                foreach (var pair in lanHints.Where(p => !p.Value.Checking && now >= p.Value.Due &&
                    (p.Value.Contact is not { } known || !service.Online(known)))
                    .OrderBy(p => p.Value.Due).Take(3 - lanChecks).ToArray())
                    _ = CheckOrbitLan(service, address, pair.Key, pair.Value);
            }
        }
        if (changed) Host.InboxChanged();
    }

    async Task CheckOrbitLan(LocalMessenger service, string local, string member, LanHint hint)
    {
        lanChecks++;
        hint.Checking = true;
        var cancel = hint.Stop.Token;
        try
        {
            var match = await Task.Run(() => service.ConfirmOrbitRoute(local, hint.Address, cancel));
            if (meshClosed || lanService != service || cancel.IsCancellationRequested ||
                !lanHints.TryGetValue(member, out var current) || current != hint) return;
            if (match is { } confirmed && service.KnowsOrbitContact(confirmed.Id))
            {
                hint.FailureCount = 0;
                if (service.Profile.Contacts.FirstOrDefault(c=>c.Id == confirmed.Id) is not { } peer) return;
                var room = mesh.Room;
                if (!await Task.Run(()=>service.BindOrbitContact(peer.Id,peer.Name,room,member,cancel)) ||
                    cancel.IsCancellationRequested || room != mesh.Room || meshClosed) return;
                service.UseOrbitRoute(confirmed.Id, confirmed.Route);
                if (hint.Contact != confirmed.Id)
                {
                    hint.Contact = confirmed.Id;
                    ImportRoomText(member);
                    Host.InboxChanged();
                }
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or CryptographicException or OperationCanceledException) { }
        finally
        {
            hint.Checking = false;
            // Windows can take a moment to finish installing the first route.
            int delay = hint.Contact != null ? 60000 : ++hint.FailureCount switch { 1 => 4000, 2 => 12000, _ => 60000 };
            hint.Due = Environment.TickCount64 + delay;
            lanChecks--;
        }
    }
}

sealed partial class LocalMessenger
{
    internal void PreferOrbitAdapter(string? local)
    {
        IPAddress.TryParse(local, out var address);
        lock (networkLock)
        {
            if (disposed || Equals(preferredOrbitAddress, address)) return;
            Volatile.Write(ref preferredOrbitAddress, address);
            if (Profile.Enabled) networkRefresh?.Change(150, Timeout.Infinite);
        }
    }

    internal bool HasOrbitListener(string address) => Volatile.Read(ref routes).Any(r => r.Address == address);

    internal bool KnowsOrbitContact(string id) => Contact(id) != null;

    internal void UseOrbitRoute(string id, ChatRoute route)
    {
        if (!Listening || Contact(id) == null) return;
        RememberRoute(id, route);
        seen[id] = Environment.TickCount64;
        WakeOutbox();
        WakeFiles();
        Changed?.Invoke();
    }

    // Only the adapter for this room may carry the check. A coincidentally
    // matching home network or a stale default route is never a substitute.
    static bool UsesOrbitAdapter(IPAddress local, IPAddress peer)
    {
        if (local.Equals(peer) || local.GetAddressBytes() is not [10, 215, > 0 and < 255, > 0 and <= 250] ||
            peer.GetAddressBytes() is not [10, 215, > 0 and < 255, > 0 and <= 250] ||
            local.GetAddressBytes()[2] != peer.GetAddressBytes()[2] ||
            ChatIdentity.WindowsInterfaceIndex(peer) is not int index) return false;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                !adapter.Name.StartsWith("Orbit ", StringComparison.OrdinalIgnoreCase) ||
                !adapter.Supports(NetworkInterfaceComponent.IPv4)) continue;
            var properties = adapter.GetIPProperties();
            if (properties.GetIPv4Properties()?.Index == index &&
                properties.UnicastAddresses.Any(entry => entry.Address.Equals(local))) return true;
        }
        return false;
    }

    internal async Task<(string Id, ChatRoute Route)?> ConfirmOrbitRoute(string local, string peer, CancellationToken token)
    {
        try
        {
            using var budget = NetworkBudget(token, 4500);
            if (budget == null || !Profile.Contacts.Any(c => !IsBlocked(c.Id)) ||
                !IPAddress.TryParse(local, out var source) || !IPAddress.TryParse(peer, out var target) ||
                !UsesOrbitAdapter(source, target) ||
                Volatile.Read(ref routes).FirstOrDefault(r => r.Address == local) is not { } binding) return null;
            // Do not guess arbitrary ports. A custom port must be recorded for
            // this exact address, either in the address book or by a known peer.
            var ports = Profile.Contacts.Where(c => Contact(c.Id) != null)
                .SelectMany(c => c.Routes.Concat(VerifiedRoutes(c.Id, 1800000)))
                .Where(r => r.IsValid && r.Address == peer).Select(r => r.Port)
                .Distinct().Take(2).Append(Port).Distinct();
            foreach (var port in ports)
            {
                if (budget.IsCancellationRequested) return null;
                var route = new ChatRoute(peer, port);
                if (await ConfirmOrbitEndpoint(source, target, binding.Port, port, budget.Token).ConfigureAwait(false) is { } id)
                    return (id, route);
            }
        }
        catch (Exception ex) when (NetworkError(ex) || ex is NetworkInformationException or CryptographicException) { }
        return null;
    }

    async Task<string?> ConfirmOrbitEndpoint(IPAddress source, IPAddress target, int localPort, int port, CancellationToken token)
    {
        try
        {
            using var client = new TcpClient(new IPEndPoint(source, 0));
            await client.ConnectAsync(target, port, token).ConfigureAwait(false);
            using var stream = new SslStream(client.GetStream(), false, (_, remote, _, _) =>
                remote != null && Contact(ChatIdentity.Fingerprint(remote)) != null);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "orbit-local", ClientCertificates = new X509CertificateCollection { certificate },
                EnabledSslProtocols = Protocols, CertificateChainPolicy = ChatIdentity.ChainPolicy()
            }, token).ConfigureAwait(false);
            if (!stream.IsMutuallyAuthenticated || stream.RemoteCertificate is not { } certificateOfPeer) return null;
            string id = ChatIdentity.Fingerprint(certificateOfPeer);
            if (Contact(id) == null) return null;
            var ping = new Frame(1, "ping", Guid.NewGuid(), ListenPort:localPort);
            await Write(stream, ping, token).ConfigureAwait(false);
            var reply = await Read(stream, token).ConfigureAwait(false);
            if (reply.Version == 1 && reply.Id == ping.Id && RepliesTo(ping, reply) && Contact(id) != null)
                return id;
        }
        catch (Exception ex) when (NetworkError(ex) || ex is JsonException or CryptographicException) { }
        return null;
    }
}
