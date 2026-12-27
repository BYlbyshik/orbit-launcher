using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit;

sealed partial class LocalMessenger
{
    const string NetworkSignalKind = "network-signal-v1";
    const int NetworkSignalLimit = 43000;
    readonly ChatRequestBudget networkSignalBudget = new(128, 10000);

    // The sender is the contact authenticated by TLS, never an ID from the
    // payload. An ACK means the signal was delivered, not a grant of access.
    internal event Action<string, string>? NetworkSignal;

    static bool ValidNetworkSignal(string? value) =>
        value is { Length: > 0 and <= NetworkSignalLimit } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal Task<bool> SendNetworkSignal(string contactId, string payload, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested || !Listening || Contact(contactId) is not { } contact ||
            !ValidNetworkSignal(payload)) return Task.FromResult(false);
        // Only while both clients are reachable. Never queue a stale invitation
        // in the chat outbox or fall back to a visible text message.
        return Exchange(contact, new Frame(1, NetworkSignalKind, Guid.NewGuid(), Text: payload), cancel);
    }

    bool ReceiveNetworkSignal(string peer, Frame frame)
    {
        if (frame is not { Text: { } payload, GroupId: null, Members: null, CallId: null,
            CallAction: null, File: null } || !ValidNetworkSignal(payload) ||
            NetworkSignal is not { } deliver || !Listening || Contact(peer) is null) return false;
        var limits = LimitsFor(peer);
        lock (limits.NetworkIds)
        {
            if (limits.NetworkIds.Contains(frame.Id)) return true;
            if (!limits.NetworkSignals.TryTake() || !networkSignalBudget.TryTake()) return false;
            limits.NetworkIds.Enqueue(frame.Id);
            if (limits.NetworkIds.Count > 32) limits.NetworkIds.Dequeue();
        }
        if (!Listening || Contact(peer) is null) return false;
        seen[peer] = Environment.TickCount64;
        deliver(peer, payload);
        return true;
    }
}
