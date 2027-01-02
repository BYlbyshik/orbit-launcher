using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

enum ChatCallAction
{
    Invite, Accept, Offer, Answer, End, Join, Ready,
    RepairRequest = 10, RepairOffer, RepairAnswer, DirectRejoin
}

sealed record ChatCallSignal(string Peer, Guid Session, ChatCallAction Action, string? Description,
    Guid? Group = null, int Revision = 0, Guid? Member = null, Guid? Target = null, bool ScreenAudio = false,
    bool MediaReset = false);

sealed partial class LocalMessenger
{
    internal const int CallDescriptionLimit = 24 * 1024;
    const string RepeatableCall = "call-v2";
    const int RecentCallLimit = 2048;
    readonly HashSet<(string Peer, Guid Frame)> receivedCalls = new();
    readonly Queue<(string Peer, Guid Frame)> recentCallOrder = new();
    internal event Action<ChatCallSignal>? CallSignalReceived;
    internal event Action<Guid>? GroupCallChanged;
    readonly object groupProposalLock = new();
    ActiveGroupCall? groupCall;
    DirectCallState? directCall;
    GroupCallProposal? groupProposal;
    sealed record ActiveGroupCall(Guid Room, Guid Session);
    sealed record DirectCallState(string Peer, Guid Session, DateTime Until);

    sealed class GroupCallProposal(Guid room, Guid session)
    {
        internal readonly Guid Room = room;
        internal readonly Guid Session = session;
        internal Guid Preferred = session;
        internal bool Decided;
        internal bool PrefersReservation;
        internal bool ReservedHere;

        internal void Consider(Guid candidate, bool reserved = false)
        {
            if (Decided || candidate == Guid.Empty || PrefersReservation && !reserved) return;
            if (reserved == PrefersReservation && candidate.CompareTo(Preferred) >= 0) return;
            Preferred = candidate;
            PrefersReservation = reserved;
        }
    }

    internal void AdvertiseGroupCall(Guid room, Guid session)
    {
        Volatile.Write(ref groupCall, new ActiveGroupCall(room, session));
        GroupCallChanged?.Invoke(room);
    }

    internal void RetireGroupCall(Guid session)
    {
        var active = Volatile.Read(ref groupCall);
        if (active?.Session == session && ReferenceEquals(Interlocked.CompareExchange(ref groupCall, null, active), active))
            GroupCallChanged?.Invoke(active.Room);
    }

    // A group invite is not proof of attendance. Each trusted member can
    // report only its own session through the existing authenticated route.
    internal sealed record CallRoster(Guid Session, string[] Members);
    internal async Task<CallRoster?> GroupCallMembers(Guid roomId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Listening || Group(roomId) is not { State: ChatGroupState.Joined } room) return null;
        using var budget = NetworkBudget(token, 1800);
        if (budget is null) return null;
        async Task<(string Peer, Guid? Session)> ReadMember(ChatContact contact)
        {
            var request = new Frame(1, "group-call-state", Guid.NewGuid(), GroupId: roomId);
            try
            {
                var reply = await DeliverChatFrame(contact, request, budget.Token).ConfigureAwait(false);
                return (contact.Id, reply?.CallId);
            }
            catch (Exception ex) when (NetworkError(ex) || ex is System.Text.Json.JsonException)
            {
                return (contact.Id, null);
            }
        }
        var responses = await Task.WhenAll(Profile.Contacts.Where(c => room.Members.Contains(c.Id) && Online(c.Id))
            .Select(ReadMember)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!Listening || Group(roomId) is not { State: ChatGroupState.Joined } current) return null;
        var local = Volatile.Read(ref groupCall);
        var sessions = responses.Where(m => m.Session.HasValue && current.Members.Contains(m.Peer) && Contact(m.Peer) != null)
            .ToLookup(m => m.Session!.Value, m => m.Peer);
        // Never combine two temporary split calls in one roster.
        var chosen = local?.Room == roomId ? local.Session :
            sessions.OrderByDescending(g => g.Count()).ThenBy(g => g.Key).FirstOrDefault()?.Key;
        if (!chosen.HasValue) return null;
        return new CallRoster(chosen.Value, current.Members.Where(id => id == Id ? local?.Room == roomId :
            sessions[chosen.Value].Contains(id)).ToArray());
    }

    internal async Task<Guid?> CoordinateGroupCall(ChatGroup room, Guid session, CancellationToken token)
    {
        var proposal = new GroupCallProposal(room.Id, session);
        lock (groupProposalLock) groupProposal = proposal;
        var active = await FindGroupCall(room, token, proposal).ConfigureAwait(false);
        if (active.HasValue) return active;

        lock (groupProposalLock)
        {
            proposal.Decided = true;
            proposal.ReservedHere = proposal.Preferred == session;
            if (proposal.ReservedHere) return null;
        }

        // Wait until the other starter can accept Join. Its proposal alone does not mean that the call is open.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(1700);
        try
        {
            while (Listening && !wait.IsCancellationRequested)
            {
                active = await FindGroupCall(room, wait.Token).ConfigureAwait(false);
                if (active.HasValue) return active;
                await Task.Delay(150, wait.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        lock (groupProposalLock) proposal.ReservedHere = true;
        return null;
    }

    internal void ClearGroupCallProposal(Guid session)
    {
        lock (groupProposalLock)
        {
            if (groupProposal?.Session == session) groupProposal = null;
        }
    }

    internal Task<Guid?> FindGroupCall(ChatGroup room, CancellationToken token) => FindGroupCall(room, token, null);

    // A Join click refers to one advertised session. In a split group the
    // fastest contact may be in a different call. Only a fresh match counts.
    internal async Task<string?> CheckGroupJoin(ChatGroup room, Guid expected, CancellationToken token)
    {
        if (Group(room.Id) is not { State: ChatGroupState.Joined } current)
        {
            OrbitDiagnostics.Record("group","check-call","not-member");
            return "Группа недоступна. Проверьте, что вы приняли приглашение.";
        }
        var contacts=Profile.Contacts.Where(c=>current.Members.Contains(c.Id) && !IsBlocked(c.Id)).ToArray();
        if (contacts.Length==0)
        {
            OrbitDiagnostics.Record("group","check-call","no-contacts");
            return "Нет доступных контактов в группе. Подтвердите связь хотя бы с одним участником звонка в «Сетях».";
        }
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(4200);
        var request=new Frame(1,"group-call-state",Guid.NewGuid(),GroupId:current.Id);
        var pending=contacts.Select(c=>ExchangeReply(c,request,budget.Token)).ToList();
        bool different=false, responded=false;
        while (pending.Count>0)
        {
            var next=await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(next);
            var reply=await next.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (reply==null) continue;
            responded=true;
            if (reply.CallId is not Guid session) continue;
            if (session==expected)
            {
                OrbitDiagnostics.Record("group","check-call","confirmed");
                budget.Cancel();
                return null;
            }
            different=true;
        }
        OrbitDiagnostics.Record("group","check-call",different ? "stale-session" : responded ? "ended" :
            budget.IsCancellationRequested ? "timeout" : "no-response");
        return different ? "Участники ответили из другого звонка. Обновляем состав группы. Нажмите «Войти» ещё раз." :
            responded ? "Ответившие участники уже не в этом звонке. Обновляем состав группы." :
            "Не получили подтверждение звонка. В «Сетях» проверьте связь с участниками, которые сейчас в звонке.";
    }

    async Task<Guid?> FindGroupCall(ChatGroup room, CancellationToken token, GroupCallProposal? proposal)
    {
        if (Group(room.Id)?.State != ChatGroupState.Joined) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(1400);
        var request = new Frame(1, "group-call-state", Guid.NewGuid(), GroupId: room.Id, CallProposal: proposal?.Session);
        var pending = Profile.Contacts.Where(contact => room.Members.Contains(contact.Id))
            .Select(contact => ExchangeReply(contact, request, budget.Token)).ToList();
        while (pending.Count != 0)
        {
            var next = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(next);
            var reply = await next.ConfigureAwait(false);
            if (reply?.CallId is Guid session)
            {
                budget.Cancel();
                return session;
            }
            if (proposal is not null && reply?.CallProposal is Guid candidate)
            {
                lock (groupProposalLock) proposal.Consider(candidate, reply.CallReserved);
            }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }

    internal void AdvertiseDirectCall(string peer, Guid session, DateTime until) =>
        Volatile.Write(ref directCall, new DirectCallState(peer, session, until));

    internal void RetireDirectCall(Guid session)
    {
        var active = Volatile.Read(ref directCall);
        if (active?.Session == session) Interlocked.CompareExchange(ref directCall, null, active);
    }

    internal async Task<Guid?> FindDirectCall(string peer, CancellationToken token)
    {
        if (Contact(peer) is not { } contact) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(900);
        var request = new Frame(1, "direct-call-state", Guid.NewGuid());
        var reply = await ExchangeReply(contact, request, budget.Token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return reply?.CallId;
    }

    Frame DirectCallReply(string peer, Frame request)
    {
        var active = Volatile.Read(ref directCall);
        return new Frame(1, request.Kind, request.Id,
            CallId: active?.Peer == peer && active.Until > DateTime.UtcNow ? active.Session : null);
    }

    internal async Task<string[]> CallAddresses(string peer, CancellationToken token)
    {
        if (!LanListening) return [];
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
        lock (groupProposalLock)
        {
            var active = Volatile.Read(ref groupCall);
            if (active?.Room == room)
                return new Frame(1, request.Kind, request.Id, GroupId: room, CallId: active.Session);
            if (request.CallProposal is not Guid remote || remote == Guid.Empty || groupProposal is not { } local || local.Room != room)
                return new Frame(1, request.Kind, request.Id, GroupId: room);
            local.Consider(remote);
            return new Frame(1, request.Kind, request.Id, GroupId: room, CallProposal: local.Session, CallReserved: local.ReservedHere);
        }
    }

    internal async Task<bool> SendCall(string peer, Guid session, ChatCallAction action, string? description,
        CancellationToken token, Guid? group = null, int revision = 0, Guid? member = null, Guid? target = null,
        bool resetMedia = false)
    {
        if (session == Guid.Empty || !ValidCall(action, description, group, revision) || !ValidCallMembers(action, session, group, member, target) ||
            !CanCall(peer, group, allowLeft: action == ChatCallAction.End) ||
            Contact(peer, includeBlocked: action == ChatCallAction.End) is not { } contact)
            return false;
        // Initial offer/answer advertise support. Only a later repair offer
        // can request a fresh PeerConnection inside the accepted session.
        var frame = new Frame(1, RepeatableCall, Guid.NewGuid(), Text: description, GroupId: group, CallId: session,
            CallAction: action, CallRevision: revision, CallMember: member, CallTarget: target, CallScreenAudio: true,
            CallMediaReset: action is ChatCallAction.Offer or ChatCallAction.Answer ||
                action == ChatCallAction.RepairOffer && resetMedia);
        if (await Exchange(contact, frame, token).ConfigureAwait(false)) return true;

        // Older receivers ignore call-v2. Their fallback goes over one route and keeps the original frame ID.
        bool legacy = !token.IsCancellationRequested && Contact(peer, includeBlocked: action == ChatCallAction.End) is { } current &&
            await Exchange(current, frame with { Kind = "call" }, token).ConfigureAwait(false);
        if (!token.IsCancellationRequested)
            OrbitDiagnostics.Record("signaling",action switch
            {
                ChatCallAction.Invite => "invite", ChatCallAction.Accept => "accept", ChatCallAction.Offer => "offer",
                ChatCallAction.Answer => "answer", ChatCallAction.Join => "join", ChatCallAction.Ready => "ready",
                ChatCallAction.End => "end", ChatCallAction.DirectRejoin => "rejoin", _ => "repair"
            },legacy ? "legacy-ack" : "no-receipt");
        return legacy;
    }

    bool ReceiveCall(string peer, Frame frame)
    {
        if (frame.CallId is not Guid session || session == Guid.Empty || frame.CallAction is not ChatCallAction action ||
            !ValidCall(action, frame.Text, frame.GroupId, frame.CallRevision) ||
            !ValidCallMembers(action, session, frame.GroupId, frame.CallMember, frame.CallTarget) || !CanCall(peer, frame.GroupId) ||
            CallSignalReceived is not { } received) return false;
        lock (receivedCalls)
        {
            if (IsBlocked(peer)) return false;
            var key = (peer, frame.Id);
            if (receivedCalls.Contains(key)) return true;
            if (action is ChatCallAction.Invite or ChatCallAction.DirectRejoin && !LimitsFor(peer).CallPrompts.TryTake())
                return false;
            receivedCalls.Add(key);
            recentCallOrder.Enqueue(key);
            if (recentCallOrder.Count > RecentCallLimit) receivedCalls.Remove(recentCallOrder.Dequeue());
            received(new ChatCallSignal(peer, session, action, frame.Text, frame.GroupId, frame.CallRevision,
                frame.CallMember, frame.CallTarget, frame.CallScreenAudio, frame.CallMediaReset));
            if (frame.GroupId is Guid room && action is ChatCallAction.Invite or ChatCallAction.Join or ChatCallAction.End)
                GroupCallChanged?.Invoke(room);
            return true;
        }
    }

    bool CanCall(string peer, Guid? group, bool allowLeft = false) => group is null ||
        Group(group.Value) is { } room && room.Members.Contains(peer) &&
        (room.State == ChatGroupState.Joined || allowLeft && room.State == ChatGroupState.Left);

    static bool ValidCallMembers(ChatCallAction action, Guid session, Guid? group, Guid? member, Guid? target) =>
        action == ChatCallAction.DirectRejoin
            ? group is null && target is null && member.HasValue && member != Guid.Empty && member != session
            : member is null ? target is null : group.HasValue && member != Guid.Empty && target != Guid.Empty;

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
            ChatCallAction.Accept or ChatCallAction.DirectRejoin => group is null && description is null,
            ChatCallAction.Join or ChatCallAction.Ready => group is not null && description is null,
            _ => false
        };
    }

    static bool ValidDescription(string? description) =>
        description is { Length: > 4 and <= CallDescriptionLimit } &&
        description.StartsWith("v=0\r\n", StringComparison.Ordinal);
}
