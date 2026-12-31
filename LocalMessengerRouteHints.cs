using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;

namespace Orbit;

sealed partial class LocalMessenger
{
    const int RouteHintLimit = 8;
    const int RouteCacheLimit = 128 * 1024;
    static readonly TimeSpan RouteHintLifetime = TimeSpan.FromDays(7);
    static readonly TimeSpan RouteHintRenewal = TimeSpan.FromDays(1);
    readonly ConcurrentDictionary<string, RouteHints> routeHints = new(StringComparer.Ordinal);
    readonly object routeHintsLock = new();
    readonly string routeCachePath;
    readonly Timer routeCacheTimer;
    bool routeCacheDirty, routeCacheClosed;
    HintInterface[] hintInterfaces = Array.Empty<HintInterface>();

    sealed record RouteHints(ChatRoute[] Routes, DateTimeOffset ExpiresAt);
    sealed record HintInterface(int Index, bool Vpn, ChatLanInterface[] Networks)
    {
        internal bool CanReach(IPAddress address) => Vpn
            ? ChatLanInterface.IsPrivate(address) || ChatTailnet.IsAddress(address) ||
                Networks.Any(network => network.ContainsAddress(address))
            : Networks.Any(network => network.Contains(address));
    }

    Frame WithRouteHints(Frame frame, int port)
    {
        string[]? alternates = listenPort != 0 ? Volatile.Read(ref routes)
            .Where(route => route.Port == listenPort && route.Ip is { } address && !IPAddress.IsLoopback(address))
            .Select(route => route.Address).Take(RouteHintLimit).ToArray() : null;
        var current = Profile;
        return frame with
        {
            ListenPort = port, Addresses = alternates,
            AdvertisedName = current.Name, NameRevision = Math.Max(1, current.NameRevision),
            AvatarHash = frame.Kind is "ping" or "ack" ? ChatAvatars.Revision : frame.AvatarHash
        };
    }

    void RememberRouteHints(string peer, Frame frame)
    {
        if (listenPort == 0 || (frame.ListenPort != 0 && frame.ListenPort != listenPort) ||
            frame.Addresses is not { Length: <= RouteHintLimit } advertised) return;

        var accepted = advertised.Where(address => address is { Length: > 0 and <= 15 })
            .Select(address => new ChatRoute(address, listenPort))
            .Where(ValidRouteHint).Distinct().OrderBy(route => route.Address, StringComparer.Ordinal).ToArray();
        lock (routeHintsLock)
        {
            if (routeCacheClosed || Contact(peer) is null) return;
            if (accepted.Length == 0)
            {
                if (advertised.Length == 0 && routeHints.TryRemove(peer, out _)) ScheduleRouteCacheSave();
                return;
            }

            var expiry = DateTimeOffset.UtcNow + RouteHintLifetime;
            if (routeHints.TryGetValue(peer, out var previous) && previous.Routes.SequenceEqual(accepted) &&
                expiry - previous.ExpiresAt < RouteHintRenewal) return;

            routeHints[peer] = new RouteHints(accepted, expiry);
            ScheduleRouteCacheSave();
        }
    }

    IEnumerable<ChatRoute> AdvertisedRoutes(string peer)
    {
        if (Contact(peer) is null || !routeHints.TryGetValue(peer, out var hints) || hints.ExpiresAt <= DateTimeOffset.UtcNow)
            return Enumerable.Empty<ChatRoute>();
        var interfaces = Volatile.Read(ref hintInterfaces);
        return hints.Routes.Where(route => route.Ip is { } address &&
            ChatIdentity.WindowsInterfaceIndex(address) is int index &&
            interfaces.Any(item => item.Index == index && item.CanReach(address)));
    }

    bool ValidRouteHint(ChatRoute? route) => route is { Address.Length: > 0 and <= 15 } &&
        route.Port == listenPort && route.Ip is { } ip && !IPAddress.IsLoopback(ip) && route.Address == ip.ToString();

    void LoadRouteHints()
    {
        if (listenPort == 0) return;
        try
        {
            if (new FileInfo(routeCachePath) is not { Exists: true, Length: > 0 and <= RouteCacheLimit }) return;
            var saved = JsonSerializer.Deserialize<Dictionary<string, RouteHints>>(File.ReadAllBytes(routeCachePath));
            if (saved is null) return;
            var now = DateTimeOffset.UtcNow;
            foreach (var contact in Profile.Contacts)
            {
                if (!IsBlocked(contact.Id) && saved.TryGetValue(contact.Id, out var hints) &&
                    hints is { Routes.Length: > 0 and <= RouteHintLimit } && hints.ExpiresAt > now &&
                    hints.ExpiresAt <= now + RouteHintLifetime && hints.Routes.All(ValidRouteHint))
                    routeHints[contact.Id] = hints;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    void ForgetRouteHints(string peer)
    {
        lock (routeHintsLock)
        {
            if (routeCacheClosed || !routeHints.TryRemove(peer, out _)) return;
            routeCacheDirty = true;
            SaveRouteHints();
        }
    }

    // Route updates share one write. Presence acknowledgements with the same addresses do not write to disk.
    void ScheduleRouteCacheSave()
    {
        if (routeCacheDirty) return;
        routeCacheDirty = true;
        routeCacheTimer.Change(800, Timeout.Infinite);
    }

    void SaveRouteHints()
    {
        lock (routeHintsLock)
        {
            if (!routeCacheDirty) return;
            routeCacheDirty = false;
            var now = DateTimeOffset.UtcNow;
            var saved = routeHints.Where(pair => pair.Value.ExpiresAt > now && Contact(pair.Key) is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            try { ChatIdentity.ReplaceFile(routeCachePath, JsonSerializer.SerializeToUtf8Bytes(saved)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    void CloseRouteCache()
    {
        lock (routeHintsLock)
        {
            routeCacheClosed = true;
            routeCacheTimer.Dispose();
            SaveRouteHints();
        }
    }

    void RefreshRouteHintScope()
    {
        if (listenPort == 0) return;
        var interfaces = new List<HintInterface>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                    continue;
                var properties = adapter.GetIPProperties();
                if (properties.GetIPv4Properties()?.Index is not int index) continue;
                bool vpn = ChatIdentity.VpnName(adapter) is not null;
                var networks = properties.UnicastAddresses
                    .Where(entry => entry.Address.AddressFamily == AddressFamily.InterNetwork &&
                        (vpn || ChatLanInterface.IsPrivate(entry.Address)) && entry.PrefixLength is >= 8 and < 32)
                    .Select(entry => new ChatLanInterface(entry.Address, entry.PrefixLength)).ToArray();
                if (vpn || networks.Length != 0) interfaces.Add(new HintInterface(index, vpn, networks));
            }
        }
        catch (NetworkInformationException) { }
        Volatile.Write(ref hintInterfaces, interfaces.ToArray());
    }
}
