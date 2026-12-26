using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Orbit;

static class MobileBeacon
{
    internal const int DiscoveryPort = 32721;
    internal static readonly IPEndPoint Multicast = new(IPAddress.Parse("239.255.71.29"), DiscoveryPort);
    internal static readonly IPEndPoint Broadcast = new(IPAddress.Broadcast, DiscoveryPort);
    static ReadOnlySpan<byte> Label => "ORB-MOB-1"u8;
    const int AddressLength = 4;
    const int NonceLength = 16;
    const int ProofLength = 32;

    internal static byte[] Encode(IPEndPoint server, IReadOnlyList<string> deviceVerifiers)
    {
        int addressOffset = Label.Length;
        int portOffset = addressOffset + AddressLength;
        int nonceOffset = portOffset + sizeof(ushort);
        int headerLength = nonceOffset + NonceLength;
        var packet = new byte[headerLength + deviceVerifiers.Count * ProofLength];
        Label.CopyTo(packet);
        if (!server.Address.TryWriteBytes(packet.AsSpan(addressOffset, AddressLength), out int length) ||
            length != AddressLength) throw new ArgumentException("Expected an IPv4 address.", nameof(server));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(portOffset), checked((ushort)server.Port));
        RandomNumberGenerator.Fill(packet.AsSpan(nonceOffset, NonceLength));
        var header = packet.AsSpan(0, headerLength);

        for (int i = 0; i < deviceVerifiers.Count; i++)
        {
            byte[] key = Convert.FromHexString(deviceVerifiers[i]);
            try { HMACSHA256.HashData(key, header, packet.AsSpan(headerLength + i * ProofLength, ProofLength)); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        return packet;
    }

    internal static UdpClient Open(IPAddress address)
    {
        var sender = new UdpClient(new IPEndPoint(address, 0));
        try
        {
            sender.EnableBroadcast = true;
            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
            return sender;
        }
        catch { sender.Dispose(); throw; }
    }
}
