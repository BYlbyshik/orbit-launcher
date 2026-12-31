using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Orbit;

sealed partial class LocalMessenger
{
    const string RateLimited = "rate-limited";
    const int BlockLimit = 256;
    readonly ConcurrentDictionary<string, IncomingLimits> incomingLimits = new(StringComparer.Ordinal);

    sealed class IncomingLimits
    {
        internal readonly ChatRequestBudget Messages = new(12, 10000);
        internal readonly ChatRequestBudget CallPrompts = new(4, 30000);
        internal readonly ChatRequestBudget GroupInvites = new(3, 60000);
        internal readonly ChatRequestBudget FileOffers = new(4, 60000);
        internal readonly ChatRequestBudget NetworkSignals = new(8, 10000);
        internal readonly Queue<Guid> NetworkIds = new();
        internal readonly ChatRequestBudget AvatarRequests = new(8, 20000);
        internal readonly Queue<Guid> AvatarIds = new();
    }

    IncomingLimits LimitsFor(string peer) => incomingLimits.GetOrAdd(peer, _ => new IncomingLimits());

    static bool IsBlocked(ChatProfile value, string peer) => value.BlockedContacts.Any(contact => contact.Id == peer);

    internal bool IsBlocked(string peer) => IsBlocked(Profile, peer);

    internal void SetContactBlocked(string peer, bool blocked) => SetPeerBlocked(peer, blocked, null);

    void SetPeerBlocked(string peer, bool blocked, string? nearbyName)
    {
        Change(value =>
        {
            if (IsBlocked(value, peer) == blocked) return value;
            if (!blocked)
                return value with { BlockedContacts = value.BlockedContacts.Where(contact => contact.Id != peer).ToArray() };
            string name = value.Contacts.FirstOrDefault(contact => contact.Id == peer)?.DisplayName ?? nearbyName ??
                throw new InvalidOperationException("Контакт больше недоступен.");
            if (value.BlockedContacts.Length >= BlockLimit)
                throw new InvalidOperationException("Список заблокированных заполнен.");

            return value with
            {
                DirectPins = value.DirectPins.Where(p => p.Id != peer).ToArray(),
                BlockedContacts = value.BlockedContacts.Append(new BlockedChatContact(peer, name)).ToArray(),
                Groups = value.Groups.Select(group => group.Owner == peer && group.State == ChatGroupState.Invited
                    ? group with { State = ChatGroupState.Left } : group).ToArray(),
                Messages = TrimHistory(value.Messages.Select(row =>
                {
                    if (WaitsFor(row, peer))
                        return row.GroupId.HasValue ? SettleRecipient(row, peer, declined: true) : Cancel(row);
                    return row.Unread && row.Peer == peer ? row with { Unread = false } : row;
                }))
            };
        });
        if (blocked)
        {
            ForgetAvatarRequest(peer);
            announcedNames.TryRemove(peer, out _);
            seen.TryRemove(peer, out _);
            reachableRoutes.TryRemove(peer, out _);
            ForgetRouteHints(peer);
            System.Threading.Volatile.Read(ref discovery)?.CancelPair(peer);
            CancelPeerFiles(peer);
        }
        if (!blocked) WakeNameSync();
        incomingLimits.TryRemove(peer, out _);
        WakeOutbox();
    }
}

sealed class ChatRequestBudget(int limit, int period)
{
    readonly Queue<long> admitted = new();

    internal bool TryTake()
    {
        lock (admitted)
        {
            long now = Environment.TickCount64;
            while (admitted.TryPeek(out long oldest) && now - oldest >= period) admitted.Dequeue();
            if (admitted.Count >= limit) return false;
            admitted.Enqueue(now);
            return true;
        }
    }
}
