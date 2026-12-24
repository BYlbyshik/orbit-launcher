using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    LocalDiscovery? discovery;
    bool discoverNearby;

    internal bool Discovering => Volatile.Read(ref discovery) is not null;
    internal string? NearbyCode => Volatile.Read(ref discovery)?.Code;
    internal event Action<NearbyApproval>? NearbyApprovalRequested;
    internal event Action<ChatContact>? NearbyContactAdded;

    internal NearbyContact[] NearbyContacts() => Volatile.Read(ref discovery)?.Contacts() ?? Array.Empty<NearbyContact>();

    internal void EnableDiscovery(bool value)
    {
        lock (networkLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            discoverNearby = value;
            if (!value) StopDiscovery();
            else if (discovery is null && !StartDiscovery())
            {
                discoverNearby = false;
                throw new InvalidOperationException("Для поиска нужен доступный IPv4-интерфейс локальной сети.");
            }
        }
        Changed?.Invoke();
    }

    bool StartDiscovery()
    {
        if (!discoverNearby || !Listening) return false;
        var active = Volatile.Read(ref routes);
        var interfaces = ChatIdentity.DiscoveryInterfaces()
            .Where(item => active.Any(route => route.Ip?.Equals(item.Address) == true)).ToArray();
        if (interfaces.Length == 0) return false;
        Volatile.Write(ref discovery, LocalDiscovery.Open(this, certificate, interfaces, listenPort == 0 ? 0 : LocalDiscovery.Port));
        return discovery is not null;
    }

    void StopDiscovery() => Interlocked.Exchange(ref discovery, null)?.Dispose();

    internal int DiscoveryChatPort(IPAddress address) =>
        Volatile.Read(ref routes).FirstOrDefault(route => route.Ip?.Equals(address) == true)?.Port ?? 0;

    internal Task<ChatContact?> PairNearby(Guid contact, CancellationToken token) =>
        Volatile.Read(ref discovery) is { } active ? active.Connect(contact, token) : Task.FromResult<ChatContact?>(null);

    internal Task<bool> ApproveNearby(string name, string comparison, bool incoming, CancellationToken token)
    {
        if (NearbyApprovalRequested is not { } handler || token.IsCancellationRequested)
            return Task.FromResult(false);
        var approval = new NearbyApproval(name, comparison, incoming, token);
        handler(approval);
        return approval.Result.WaitAsync(token);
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

sealed class NearbyApproval(string name, string comparison, bool incoming, CancellationToken token)
{
    readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal string Name { get; } = name;
    internal string Comparison { get; } = comparison;
    internal bool Incoming { get; } = incoming;
    internal CancellationToken Token { get; } = token;
    internal Task<bool> Result => completion.Task;
    internal void Decide(bool approve) => completion.TrySetResult(approve);
}
