using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

enum ChatCallAction
{
    Invite, Accept, Offer, Answer, End, Join, Ready, AssistRequest, AssistAccept, AssistCancel,
    RepairRequest, RepairOffer, RepairAnswer, AssistInvitation, AssistInvitationReceived
}

sealed record ChatCallSignal(string Peer, Guid Session, ChatCallAction Action, string? Description,
    Guid? Group = null, int Revision = 0);

sealed partial class LocalMessenger
{
    internal const int CallDescriptionLimit = 24 * 1024;
    internal event Action<ChatCallSignal>? CallSignalReceived;
    ActiveGroupCall? groupCall;
    sealed record ActiveGroupCall(Guid Room, Guid Session);

    internal void AdvertiseGroupCall(Guid room, Guid session) =>
        Volatile.Write(ref groupCall, new ActiveGroupCall(room, session));

    internal void RetireGroupCall(Guid session)
    {
        var active = Volatile.Read(ref groupCall);
        if (active?.Session == session) Interlocked.CompareExchange(ref groupCall, null, active);
    }

    internal async Task<Guid?> FindGroupCall(ChatGroup room, CancellationToken token)
    {
        if (Group(room.Id)?.State != ChatGroupState.Joined) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(1400);
        var request = new Frame(1, "group-call-state", Guid.NewGuid(), GroupId: room.Id);
        var pending = Profile.Contacts.Where(contact => room.Members.Contains(contact.Id))
            .Select(contact => ExchangeReply(contact, request, budget.Token)).ToList();
        while (pending.Count != 0)
        {
            var next = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(next);
            if ((await next.ConfigureAwait(false))?.CallId is not Guid session) continue;
            budget.Cancel();
            return session;
        }
        token.ThrowIfCancellationRequested();
        return null;
    }

    internal async Task<string[]> CallAddresses(string peer, CancellationToken token)
    {
        var contact = Contact(peer);
        using var budget = NetworkBudget(token, 1000);
        if (contact is null || budget is null) return Array.Empty<string>();

        var observed = VerifiedRoutes(peer, 30000).ToArray();
        var addresses = observed.Select(route => route.Address).ToHashSet(StringComparer.Ordinal);
        var probes = CandidateRoutes(contact).Where(route => !addresses.Contains(route.Address)).Take(6)
            .Select(route => Connect(route, peer, budget.Token)).ToList();
        if (ChatTailnet.Normalize(contact.TailnetName) is { } host &&
            !observed.Any(route => route.Ip is { } ip && ChatTailnet.IsAddress(ip)))
            probes.Add(ConnectTailnet(host, contact, budget.Token));

        var authenticated = await Task.WhenAll(probes.Select(Verify)).ConfigureAwait(false);
        if (budget.IsCancellationRequested && (!Listening || token.IsCancellationRequested))
            return Array.Empty<string>();
        return observed.Select(route => route.Address).Concat(authenticated.OfType<string>())
            .Distinct(StringComparer.Ordinal).Take(4).ToArray();

        async Task<string?> Verify(Task<RouteConnection?> pending)
        {
            using var connection = await pending.ConfigureAwait(false);
            if (connection is null) return null;
            RememberRoute(peer, connection.Route);
            return connection.Route.Address;
        }
    }

    Frame? GroupCallReply(string peer, Frame request)
    {
        if (request.GroupId is not Guid room || !CanCall(peer, room)) return null;
        var active = Volatile.Read(ref groupCall);
        Guid? session = active?.Room == room ? active.Session : null;
        return new Frame(1, request.Kind, request.Id, GroupId: room, CallId: session);
    }

    internal Task<bool> SendCall(string peer, Guid session, ChatCallAction action, string? description,
        CancellationToken token, Guid? group = null, int revision = 0)
    {
        if (session == Guid.Empty || !ValidCall(action, description, group, revision) ||
            !CanCall(peer, group, allowLeft: action == ChatCallAction.End) || Contact(peer) is not { } contact)
            return Task.FromResult(false);
        var frame = new Frame(1, "call", Guid.NewGuid(), Text: description, GroupId: group, CallId: session,
            CallAction: action, CallRevision: revision);
        return Exchange(contact, frame, token);
    }

    bool ReceiveCall(string peer, Frame frame)
    {
        if (frame.CallId is not Guid session || session == Guid.Empty || frame.CallAction is not ChatCallAction action ||
            !ValidCall(action, frame.Text, frame.GroupId, frame.CallRevision) || !CanCall(peer, frame.GroupId) ||
            CallSignalReceived is not { } received) return false;
        received(new ChatCallSignal(peer, session, action, frame.Text, frame.GroupId, frame.CallRevision));
        return true;
    }

    bool CanCall(string peer, Guid? group, bool allowLeft = false) => group is null ||
        Group(group.Value) is { } room && room.Members.Contains(peer) &&
        (room.State == ChatGroupState.Joined || allowLeft && room.State == ChatGroupState.Left);

    static bool ValidCall(ChatCallAction action, string? description, Guid? group, int revision)
    {
        if (action is ChatCallAction.RepairOffer or ChatCallAction.RepairAnswer)
            return revision > 0 && ValidDescription(description);
        if (action == ChatCallAction.RepairRequest) return revision >= 0 && description is null;
        if (revision != 0) return false;
        return action switch
        {
            ChatCallAction.Offer or ChatCallAction.Answer => ValidDescription(description),
            ChatCallAction.Invite or ChatCallAction.End => description is null,
            ChatCallAction.Accept => group is null && description is null,
            ChatCallAction.Join or ChatCallAction.Ready => group is not null && description is null,
            ChatCallAction.AssistRequest or ChatCallAction.AssistAccept or ChatCallAction.AssistCancel =>
                group is null && Guid.TryParseExact(description, "N", out var request) && request != Guid.Empty,
            ChatCallAction.AssistInvitation or ChatCallAction.AssistInvitationReceived =>
                group is null && WindowsAssistanceInvitation.ValidWire(description, action == ChatCallAction.AssistInvitation),
            _ => false
        };
    }

    static bool ValidDescription(string? description) =>
        description is { Length: > 4 and <= CallDescriptionLimit } &&
        description.StartsWith("v=0\r\n", StringComparison.Ordinal);
}
