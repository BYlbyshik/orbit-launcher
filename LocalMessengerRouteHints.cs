using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;

namespace Orbit;

sealed partial class LocalMessenger
{
    const int RouteHintLimit = 8;
    const int RouteHintLifetime = 30 * 60 * 1000;
    readonly ConcurrentDictionary<string, RouteHints> routeHints = new(StringComparer.Ordinal);
    HintInterface[] hintInterfaces = Array.Empty<HintInterface>();

    sealed record RouteHints(ChatRoute[] Routes, long ExpiresAt);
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
        return frame with { ListenPort = port, Addresses = alternates };
    }

    void RememberRouteHints(string peer, Frame frame)
    {
        if (listenPort == 0 || (frame.ListenPort != 0 && frame.ListenPort != listenPort) ||
            frame.Addresses is not { Length: <= RouteHintLimit } advertised || Contact(peer) is null) return;

        var accepted = advertised.Where(address => address is { Length: > 0 and <= 15 })
            .Select(address => new ChatRoute(address, listenPort))
            .Where(route => route.Ip is { } ip && !IPAddress.IsLoopback(ip) && route.Address == ip.ToString())
            .Distinct().ToArray();
        routeHints[peer] = new RouteHints(accepted, Environment.TickCount64 + RouteHintLifetime);
    }

    IEnumerable<ChatRoute> AdvertisedRoutes(string peer)
    {
        if (!routeHints.TryGetValue(peer, out var hints) || hints.ExpiresAt <= Environment.TickCount64)
            return Enumerable.Empty<ChatRoute>();
        var interfaces = Volatile.Read(ref hintInterfaces);
        return hints.Routes.Where(route => route.Ip is { } address &&
            ChatIdentity.WindowsInterfaceIndex(address) is int index &&
            interfaces.Any(item => item.Index == index && item.CanReach(address)));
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
