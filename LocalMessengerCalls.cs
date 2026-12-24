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

    internal Task<bool> SendCall(string peer, Guid session, ChatCallAction action, string? description,
        CancellationToken token, Guid? group = null, int revision = 0)
    {
        if (session == Guid.Empty || !ValidCall(action, description, group, revision) ||
            !CanCall(peer, group) || Contact(peer) is not { } contact) return Task.FromResult(false);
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

    bool CanCall(string peer, Guid? group) => group is null ||
        Group(group.Value) is { State: ChatGroupState.Joined } room && room.Members.Contains(peer);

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
