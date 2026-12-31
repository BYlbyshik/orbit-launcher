using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orbit;

sealed record ChatRoute(string Address, int Port)
{
    internal IPAddress? Ip => IPAddress.TryParse(Address, out var address) &&
        address.AddressFamily == AddressFamily.InterNetwork &&
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.Broadcast) &&
        address.GetAddressBytes()[0] < 224 ? address : null;

    internal bool IsValid => Ip is not null && Port is >= 1024 and <= 65535;
}

sealed record ChatContact(string Id, string Name, ChatRoute[] Routes)
{
    const string Prefix = "orbit-chat1:";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TailnetName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Alias { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long NameRevision { get; init; }

    internal string DisplayName => string.IsNullOrWhiteSpace(Alias) ? Name : Alias;

    internal string Code()
    {
        var shared = new ChatContact(Id, Name, Routes) { TailnetName = TailnetName };
        return Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(shared));
    }

    internal static ChatContact FromCode(string value)
    {
        value = value.Trim();
        if (value.Length > 4096 || !value.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException("Нужен код контакта Orbit.");
        ChatContact? contact;
        try { contact = JsonSerializer.Deserialize<ChatContact>(Convert.FromBase64String(value[Prefix.Length..])); }
        catch (JsonException ex) { throw new FormatException("Код контакта повреждён.", ex); }
        if (contact is not { Id.Length: 64, Name.Length: > 0 and <= 48, Routes.Length: > 0 and <= 8 } ||
            !contact.Id.All(Uri.IsHexDigit) || contact.Routes.Any(route => route?.IsValid != true) ||
            contact.Name.Any(char.IsControl))
            throw new FormatException("В коде контакта неверный ID, имя или адрес.");
        return contact with
        {
            Id = contact.Id.ToUpperInvariant(), Routes = contact.Routes.Distinct().ToArray(),
            TailnetName = ChatTailnet.Normalize(contact.TailnetName), Alias = null, NameRevision = 0
        };
    }
}

enum ChatGroupState { Invited, Joined, Left }

sealed record ChatGroup(Guid Id, string Name, string Owner, string[] Members, ChatGroupState State)
{
    internal string Conversation => "group:" + Id.ToString("N");
}

sealed record ChatMessage(Guid Id, string Peer, string Text, DateTimeOffset Stamp, bool Outgoing, bool Delivered)
{
    public Guid? GroupId { get; init; }
    public string[] PendingRecipients { get; init; } = Array.Empty<string>();
    public bool Cancelled { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unread { get; init; }
    public int SkippedRecipients { get; init; }
    internal bool Waiting => Outgoing && !Delivered && !Cancelled &&
        (GroupId is null || PendingRecipients.Length > 0);
    internal string Conversation => GroupId is Guid group ? "group:" + group.ToString("N") : Peer;
}
sealed record ChatReceipt(Guid Id, string Peer, Guid? GroupId);
// A verified room membership can disappear without losing the chat identity.
sealed record ChatRoomLink(string Room, string Member, string Contact);
sealed record BlockedChatContact(string Id, string Name);
sealed record ChatProfile(string Name, bool Enabled, ChatContact[] Contacts, ChatMessage[] Messages)
{
    // Private to the existing DPAPI profile. Never include these fields in discovery or a contact card.
    public ContactServer? Coordinator { get; init; }
    // Both flags default to false so older profiles keep chat-only coordination.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CoordinatorPaused { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RestoreNetworks { get; init; }
    public ContactPin[] DirectPins { get; init; } = [];
    public ChatRoomLink[] RoomLinks { get; init; } = Array.Empty<ChatRoomLink>();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long NameRevision { get; init; }
    public ChatGroup[] Groups { get; init; } = Array.Empty<ChatGroup>();
    public ChatReceipt[] Receipts { get; init; } = Array.Empty<ChatReceipt>();
    public BlockedChatContact[] BlockedContacts { get; init; } = Array.Empty<BlockedChatContact>();
    public ChatAttachment[] Attachments { get; init; } = Array.Empty<ChatAttachment>();
    public ChatReceipt[] FileCancellations { get; init; } = Array.Empty<ChatReceipt>();
    public ChatReceipt[] RemovedFileCancellations { get; init; } = Array.Empty<ChatReceipt>();
    public ChatReceipt[] RemovedFileReceipts { get; init; } = Array.Empty<ChatReceipt>();
    public Guid[] DeletedSubmissions { get; init; } = Array.Empty<Guid>();
    public long HistoryRevision { get; init; }

    static readonly ConditionalWeakTable<ChatProfile, Dictionary<string, int>> unreadCounts = new();
    internal IReadOnlyDictionary<string, int> UnreadCounts => unreadCounts.GetValue(this, static profile =>
    {
        var counts = profile.Messages.Where(message => message.Unread).GroupBy(message => message.Conversation)
            .ToDictionary(rows => rows.Key, rows => rows.Count(), StringComparer.Ordinal);
        foreach (var request in profile.Attachments.Where(file => !file.Outgoing && file.State == ChatFileState.Offered))
            counts[request.Conversation] = counts.GetValueOrDefault(request.Conversation) + 1;
        return counts;
    });

    internal static ChatProfile Empty => new("Orbit", false, Array.Empty<ChatContact>(), Array.Empty<ChatMessage>());
}

sealed record ChatLanInterface(IPAddress Address, int PrefixLength)
{
    internal bool Contains(IPAddress other) => IsPrivate(other) && ContainsAddress(other);

    internal bool ContainsAddress(IPAddress other)
    {
        if (other.AddressFamily != AddressFamily.InterNetwork) return false;
        uint mask = uint.MaxValue << (32 - PrefixLength);
        uint local = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
        uint remote = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(other.GetAddressBytes());
        return (local & mask) == (remote & mask);
    }

    internal static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
            b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254;
    }
}

static class ChatIdentity
{
    internal static X509Certificate2 Open(string folder, string subject = "CN=Orbit Local Chat")
    {
        Directory.CreateDirectory(folder);
        string identity = Path.Combine(folder, "identity.txt");
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(File.Exists(identity) ? OpenFlags.ReadOnly : OpenFlags.ReadWrite);
        if (File.Exists(identity))
        {
            string id = File.ReadAllText(identity).Trim();
            X509Certificate2? match = null;
            foreach (var cert in store.Certificates)
            {
                if (match is null && cert.HasPrivateKey && Fingerprint(cert) == id) match = cert;
                else cert.Dispose();
            }
            return match ?? throw new InvalidOperationException("Сертификат этого ID не найден в профиле Windows.");
        }

        using var generated = Create(subject);
        byte[] pfx = generated.Export(X509ContentType.Pfx);
        try
        {
            var persisted = new X509Certificate2(pfx, (string?)null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
            try
            {
                store.Add(persisted);
                ReplaceFile(identity, Encoding.ASCII.GetBytes(Fingerprint(persisted)));
                return persisted;
            }
            catch { persisted.Dispose(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal static X509Certificate2 Create(string subject = "CN=Orbit Local Chat")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid("1.3.6.1.5.5.7.3.1"),
            new Oid("1.3.6.1.5.5.7.3.2")
        }, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(12));
    }

    internal static string Fingerprint(X509Certificate certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    internal static X509ChainPolicy ChainPolicy() => new()
    {
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck
    };

    internal static void ReplaceFile(string path, byte[] bytes)
    {
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static ChatLanInterface[] DiscoveryInterfaces() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.SupportsMulticast &&
            adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
        .Where(entry => entry.PrefixLength is >= 8 and < 32 && ChatLanInterface.IsPrivate(entry.Address))
        .Select(entry => new ChatLanInterface(entry.Address, entry.PrefixLength)).Distinct().Take(8).ToArray();

    static readonly string[] VpnNames = { "Radmin VPN", "Tailscale", "WireGuard", "Wintun", "OpenVPN", "ZeroTier", "Hamachi" };

    internal static string? VpnName(NetworkInterface adapter)
    {
        string label = adapter.Name + " " + adapter.Description;
        return VpnNames.FirstOrDefault(name => label.Contains(name == "Radmin VPN" ? "Radmin" : name,
            StringComparison.OrdinalIgnoreCase));
    }

    internal static int? WindowsInterfaceIndex(IPAddress address)
    {
        var destination = new IPEndPoint(address, 0).Serialize();
        return GetBestInterfaceEx(destination.Buffer.Span[..destination.Size].ToArray(), out int index) == 0 ? index : null;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint GetBestInterfaceEx([In] byte[] destinationAddress, out int bestInterfaceIndex);

    internal static IPAddress[] LocalAddresses() => LocalInterfaceAddresses().Select(entry => entry.Address).Distinct().ToArray();

    internal static (string Adapter, IPAddress Address)[] LocalInterfaceAddresses()
    {
        var addresses = new List<(string Adapter, IPAddress Address)>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            bool vpn = VpnName(adapter) is not null;
            foreach (var entry in adapter.GetIPProperties().UnicastAddresses)
            {
                var ip = entry.Address;
                if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ip.GetAddressBytes();
                if (vpn || b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
                    b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] is >= 64 and <= 127 ||
                    b[0] == 169 && b[1] == 254) addresses.Add((adapter.Id, ip));
            }
        }
        return addresses.Distinct().ToArray();
    }
}
