using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

enum ChatCallAction { Invite, Accept, Offer, Answer, End, Join, Ready, AssistRequest, AssistAccept, AssistCancel }

sealed record ChatCallSignal(string Peer, Guid Session, ChatCallAction Action, string? Description, Guid? Group = null);

sealed partial class LocalMessenger
{
    internal const int CallDescriptionLimit = 24 * 1024;
    internal event Action<ChatCallSignal>? CallSignalReceived;

    internal Task<bool> SendCall(string peer, Guid session, ChatCallAction action, string? description,
        CancellationToken token, Guid? group = null)
    {
        if (session == Guid.Empty || !ValidCall(action, description, group) ||
            !CanCall(peer, group) || Contact(peer) is not { } contact) return Task.FromResult(false);
        var frame = new Frame(1, "call", Guid.NewGuid(), Text: description, GroupId: group, CallId: session, CallAction: action);
        return Exchange(contact, frame, token);
    }

    bool ReceiveCall(string peer, Frame frame)
    {
        if (frame.CallId is not Guid session || session == Guid.Empty || frame.CallAction is not ChatCallAction action ||
            !ValidCall(action, frame.Text, frame.GroupId) || !CanCall(peer, frame.GroupId) ||
            CallSignalReceived is not { } received) return false;
        received(new ChatCallSignal(peer, session, action, frame.Text, frame.GroupId));
        return true;
    }

    bool CanCall(string peer, Guid? group) => group is null ||
        Group(group.Value) is { State: ChatGroupState.Joined } room && room.Members.Contains(peer);

    static bool ValidCall(ChatCallAction action, string? description, Guid? group) => action switch
    {
        ChatCallAction.Offer or ChatCallAction.Answer =>
            description is { Length: > 4 and <= CallDescriptionLimit } &&
            description.StartsWith("v=0\r\n", StringComparison.Ordinal),
        ChatCallAction.Invite or ChatCallAction.End => description is null,
        ChatCallAction.Accept => group is null && description is null,
        ChatCallAction.Join or ChatCallAction.Ready => group is not null && description is null,
        ChatCallAction.AssistRequest or ChatCallAction.AssistAccept or ChatCallAction.AssistCancel =>
            group is null && Guid.TryParseExact(description, "N", out var request) && request != Guid.Empty,
        _ => false
    };
}
