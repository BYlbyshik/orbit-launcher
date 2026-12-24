using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    LocalDiscovery? discovery;
    ChatLanInterface[] searchInterfaces = Array.Empty<ChatLanInterface>();
    volatile bool discoverNearby;

    internal bool DiscoveryRequested => discoverNearby;
    internal bool Discovering => Volatile.Read(ref discovery) is not null;
    internal string? NearbyCode => Volatile.Read(ref discovery)?.Code;
    internal event Action<NearbyApproval>? NearbyApprovalRequested;
    internal event Action<ChatContact>? NearbyContactAdded;

    internal NearbyContact[] NearbyContacts() => Volatile.Read(ref discovery)?.Contacts() ?? Array.Empty<NearbyContact>();

    internal void EnableDiscovery(bool value, CancellationToken token = default)
    {
        lock (networkLock)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            if (value && discovery is null && !StartDiscovery(DiscoveryInterfaces()))
                throw new InvalidOperationException("Для поиска нужен доступный IPv4-интерфейс локальной сети.");
            discoverNearby = value;
            if (!value) StopDiscovery();
        }
        Changed?.Invoke();
    }

    ChatLanInterface[] DiscoveryInterfaces()
    {
        var active = Volatile.Read(ref routes);
        if (active.Length == 0) return Array.Empty<ChatLanInterface>();
        return ChatIdentity.DiscoveryInterfaces()
            .Where(item => active.Any(route => route.Ip?.Equals(item.Address) == true)).ToArray();
    }

    bool StartDiscovery(ChatLanInterface[] interfaces)
    {
        if (interfaces.Length == 0) return false;
        var search = LocalDiscovery.Open(this, certificate, interfaces, listenPort == 0 ? 0 : LocalDiscovery.Port);
        if (search is null) return false;
        searchInterfaces = interfaces;
        Volatile.Write(ref discovery, search);
        return true;
    }

    bool RefreshDiscovery()
    {
        if (!discoverNearby) return false;
        ChatLanInterface[] interfaces;
        try { interfaces = DiscoveryInterfaces(); }
        catch (NetworkInformationException) { return false; }
        bool running = discovery is not null;
        if (running && searchInterfaces.Length == interfaces.Length && searchInterfaces.All(interfaces.Contains))
            return false;
        StopDiscovery();
        return StartDiscovery(interfaces) || running;
    }

    void StopDiscovery()
    {
        searchInterfaces = Array.Empty<ChatLanInterface>();
        Interlocked.Exchange(ref discovery, null)?.Dispose();
    }

    internal int DiscoveryChatPort(IPAddress address) =>
        Volatile.Read(ref routes).FirstOrDefault(route => route.Ip?.Equals(address) == true)?.Port ?? 0;

    internal Task<ChatContact?> PairNearby(Guid contact, CancellationToken token) =>
        Volatile.Read(ref discovery) is { } active ? active.Connect(contact, token) : Task.FromResult<ChatContact?>(null);

    internal Task<bool> ApproveNearby(string peer, string name, string comparison, bool incoming, CancellationToken token)
    {
        if (NearbyApprovalRequested is not { } handler || token.IsCancellationRequested)
            return Task.FromResult(false);
        var approval = new NearbyApproval(peer, name, comparison, incoming, token);
        handler(approval);
        return approval.Result.WaitAsync(token);
    }

    internal void BlockNearby(NearbyApproval approval)
    {
        if (!approval.Incoming) throw new InvalidOperationException("Можно заблокировать входящий запрос.");
        SetPeerBlocked(approval.Peer, true, approval.Name);
    }

    internal ChatContact SaveNearby(LocalDiscovery owner, string code, CancellationToken token)
    {
        ChatContact contact;
        lock (networkLock)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(discovery, owner)) throw new OperationCanceledException();
            contact = AddContact(code);
        }
        NearbyContactAdded?.Invoke(contact);
        return contact;
    }
}

sealed class NearbyApproval(string peer, string name, string comparison, bool incoming, CancellationToken token)
{
    readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal string Peer { get; } = peer;
    internal string Name { get; } = name;
    internal string Comparison { get; } = comparison;
    internal bool Incoming { get; } = incoming;
    internal CancellationToken Token { get; } = token;
    internal Task<bool> Result => completion.Task;
    internal void Decide(bool approve) => completion.TrySetResult(approve);
}
