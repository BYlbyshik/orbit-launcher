using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Orbit;

sealed record CallMediaRoute(string Adapter, bool WindowsRoute)
{
    internal static CallMediaRoute? Resolve(string? local, string? remote)
    {
        static IPAddress? Address(string? value) =>
            value is { Length: > 0 and <= 64 } && IPAddress.TryParse(value, out var address)
                ? address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address : null;

        var localAddress = Address(local);
        var remoteAddress = Address(remote);
        if (localAddress is null && remoteAddress is null) return null;
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
                .Select(adapter => (Adapter: adapter, Properties: adapter.GetIPProperties())).ToArray();
            if (localAddress is not null)
            {
                var bound = interfaces.FirstOrDefault(item =>
                    item.Properties.UnicastAddresses.Any(entry => entry.Address.Equals(localAddress))).Adapter;
                if (bound is not null) return new CallMediaRoute(Label(bound), false);
            }

            // Report the Windows route separately when WebRTC hides the local candidate address.
            if (remoteAddress is null) return null;
            var destination = new IPEndPoint(remoteAddress, 0).Serialize();
            if (GetBestInterfaceEx(destination.Buffer.Span[..destination.Size].ToArray(), out int index) != 0)
                return null;

            bool ipv4 = remoteAddress.AddressFamily == AddressFamily.InterNetwork;
            var family = ipv4 ? NetworkInterfaceComponent.IPv4 : NetworkInterfaceComponent.IPv6;
            var next = interfaces.Where(item => item.Adapter.Supports(family)).FirstOrDefault(item => index == (ipv4
                ? item.Properties.GetIPv4Properties()?.Index
                : item.Properties.GetIPv6Properties()?.Index)).Adapter;
            return next is null ? null : new CallMediaRoute(Label(next), true);
        }
        catch (NetworkInformationException) { return null; }
    }

    static string Label(NetworkInterface adapter) => ChatIdentity.VpnName(adapter) ?? adapter.NetworkInterfaceType switch
    {
        NetworkInterfaceType.Loopback => "Loopback",
        NetworkInterfaceType.Wireless80211 => "Wi-Fi",
        NetworkInterfaceType.Ethernet or NetworkInterfaceType.FastEthernetFx or
            NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.GigabitEthernet => "Ethernet",
        NetworkInterfaceType.Tunnel => "Туннель",
        _ => "Сетевой адаптер"
    };

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint GetBestInterfaceEx([In] byte[] destinationAddress, out int bestInterfaceIndex);
}
