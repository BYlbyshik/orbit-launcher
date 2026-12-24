using System;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

enum ChatCallAction { Invite, Accept, Offer, Answer, End }

sealed record ChatCallSignal(string Peer, Guid Session, ChatCallAction Action, string? Description);

sealed partial class LocalMessenger
{
    internal const int CallDescriptionLimit = 24 * 1024;
    internal event Action<ChatCallSignal>? CallSignalReceived;

    internal Task<bool> SendCall(string peer, Guid session, ChatCallAction action, string? description,
        CancellationToken token)
    {
        if (session == Guid.Empty || !ValidCall(action, description) || Contact(peer) is not { } contact)
            return Task.FromResult(false);
        var frame = new Frame(1, "call", Guid.NewGuid(), Text: description, CallId: session, CallAction: action);
        return Exchange(contact, frame, token);
    }

    bool ReceiveCall(string peer, Frame frame)
    {
        if (frame.CallId is not Guid session || session == Guid.Empty ||
            frame.CallAction is not ChatCallAction action || !ValidCall(action, frame.Text) ||
            CallSignalReceived is not { } received) return false;
        received(new ChatCallSignal(peer, session, action, frame.Text));
        return true;
    }

    static bool ValidCall(ChatCallAction action, string? description) => action switch
    {
        ChatCallAction.Offer or ChatCallAction.Answer =>
            description is { Length: > 4 and <= CallDescriptionLimit } &&
            description.StartsWith("v=0\r\n", StringComparison.Ordinal),
        ChatCallAction.Invite or ChatCallAction.Accept or ChatCallAction.End => description is null,
        _ => false
    };
}
