using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Orbit;

sealed record MobileCallInfo(Guid? Id, string Phase, string Title, bool CanMute = false, bool Muted = false,
    bool CanMoveAudio = false, bool PhoneAudio = false, MobileCallParticipant[]? Participants = null, Guid? AudioRevision = null,
    string? Speaker = null, [property: System.Text.Json.Serialization.JsonIgnore] Guid? AudioDevice = null, bool Direct = false,
    bool Searching = false)
{
    // Recheck audio permission after dispatch. Only the phone carrying the call gets the volume roster.
    internal MobileCallInfo ForPhone(MobileDevice device, MobileCallCommand request)
    {
        bool controlInput = device.CanControlCalls && (!PhoneAudio || device.CanUseCallAudio && AudioDevice == device.Id);
        bool audio = controlInput && device.CanUseCallAudio;
        bool current = audio && request.Kind == "call-status" && Phase == "connected" &&
            Id != null && Id == request.CallId && AudioRevision != null && AudioRevision == request.AudioRevision;
        return this with { CanMoveAudio = audio && CanMoveAudio, CanMute = controlInput && CanMute, AudioRevision = controlInput ? AudioRevision : null,
            Speaker = current ? Speaker : null, Participants = audio && PhoneAudio ? Participants : null, AudioDevice = null };
    }
}
sealed record MobileCallParticipant(string Id, string Name);
sealed record MobileCallCommand(string Kind, Guid CallId, string? Conversation, bool Muted, Guid? AudioRevision = null,
    Guid? Device = null);
sealed record MobileCallResult(string State, MobileCallInfo? Call = null);

sealed partial class MobileHost
{
    readonly Func<MobileHost, MobileCallCommand, Func<bool>, CancellationToken, Task<MobileCallResult>>? dispatchCall;
    readonly Dictionary<Guid, ChatRequestBudget> callBudgets = new();
    readonly Dictionary<(Guid Device, Guid Request), long> recentCallRequests = new();
    readonly Dictionary<Guid, TaskCompletionSource> callWatchers = new();
    Guid callRevision = Guid.NewGuid();
    MobileCallInfo? incomingCall;

    internal void SetIncomingCall(MobileCallInfo? value)
    {
        lock (gate)
        {
            if (closed || incomingCall == value) return;
            incomingCall = value;
            callRevision = Guid.NewGuid();
            foreach (var watcher in callWatchers.Values) watcher.TrySetResult();
        }
    }

    bool CallAccess(Guid device, string digest) => !closed && devices.Any(entry => entry.Device.Id == device &&
        entry.Device.CanControlCalls && MatchesSecret(entry.KeyHash, digest));

    internal bool SpeakerPermitted(Guid device)
    {
        lock (gate) return !closed && devices.Any(entry => entry.Device.Id == device &&
            entry.Device.CanControlCalls && entry.Device.CanUseCallAudio);
    }

    async Task<Reply> WatchCalls(Command command, string digest, CancellationToken token)
    {
        if (dispatchCall is null) return new Reply("unavailable");
        TaskCompletionSource watcher;
        lock (gate)
        {
            if (!CallAccess(command.Device, digest)) return new Reply("denied");
            seenPhones[command.Device] = Environment.TickCount64;
            if (panelWatchers.TryGetValue(command.Device, out var panelWatcher)) panelWatcher.TrySetResult();
            if (command.CallRevision != callRevision) return CallWatchSnapshot();
            if (callWatchers.TryGetValue(command.Device, out var previous)) previous.TrySetResult();
            callWatchers[command.Device] = watcher = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        try
        {
            try { await watcher.Task.WaitAsync(TimeSpan.FromSeconds(22), token).ConfigureAwait(false); }
            catch (TimeoutException) { }
            lock (gate)
            {
                if (!CallAccess(command.Device, digest)) return new Reply("denied");
                return callWatchers.GetValueOrDefault(command.Device) == watcher ? CallWatchSnapshot() : new Reply("changed");
            }
        }
        finally
        {
            lock (gate)
                if (callWatchers.GetValueOrDefault(command.Device) == watcher) callWatchers.Remove(command.Device);
        }
    }

    Reply CallWatchSnapshot() => new("call-watch", Call: incomingCall, CallRevision: callRevision);

    internal void SetCallPermission(Guid id, bool allowed)
    {
        lock (gate)
        {
            if (closed || !devices.Any(entry => entry.Device.Id == id && entry.Device.CanControlCalls != allowed)) return;
            SaveDevices(devices.Select(entry => entry.Device.Id == id
                ? entry with { Device = entry.Device with { CanControlCalls = allowed } } : entry).ToArray());
            if (!allowed) ClearCallRequests(id);
        }
        Changed?.Invoke();
    }

    // A search lives past the original request's reply, but not past the
    // initiating device's grant or this host. Its ID is never a call session.
    internal sealed record CallSearch(Guid Id, Guid? Device, string Title, CancellationTokenSource Stop);
    CallSearch? pendingSearch;

    internal CallSearch? BeginSearch(Guid? device, string title, Func<bool> permitted)
    {
        lock (gate)
        {
            if (closed || pendingSearch != null || !permitted()) return null;
            return pendingSearch = new(Guid.NewGuid(), device, title, CancellationTokenSource.CreateLinkedTokenSource(stop));
        }
    }

    internal void FinishSearch(CallSearch search)
    {
        lock (gate)
            if (ReferenceEquals(search, pendingSearch)) pendingSearch = null;
        search.Stop.Dispose();
    }

    void ClearCallRequests(Guid device)
    {
        if (pendingSearch is { } search && search.Device == device) search.Stop.Cancel();
        callBudgets.Remove(device);
        if (callWatchers.TryGetValue(device, out var watcher)) watcher.TrySetResult();
        foreach (var key in recentCallRequests.Keys.Where(key => key.Device == device).ToArray())
            recentCallRequests.Remove(key);
    }

    async Task<Reply> HandleCall(Command command, string digest, CancellationToken token)
    {
        if (dispatchCall is null) return new Reply("unavailable");
        string kind = command.Kind!;
        bool status = kind == "call-status";
        var key = (command.Device, command.RequestId);

        bool HasPermission() => CallAccess(command.Device, digest);

        bool MayDispatch()
        {
            lock (gate) return HasPermission() && (status || recentCallRequests.ContainsKey(key));
        }

        lock (gate)
        {
            if (!HasPermission()) return new Reply("denied");
            if (!status)
            {
                if (command.RequestId == Guid.Empty || (kind == "call-start"
                    ? command.Conversation is not { Length: > 0 and <= 64 }
                    : command.CallId == Guid.Empty)) return new Reply("invalid");

                long now = Environment.TickCount64;
                foreach (var old in recentCallRequests.Where(item => now - item.Value >= 120000).Select(item => item.Key).ToArray())
                    recentCallRequests.Remove(old);
                if (recentCallRequests.ContainsKey(key)) return new Reply("duplicate");
                if (!callBudgets.TryGetValue(command.Device, out var budget))
                    callBudgets[command.Device] = budget = new ChatRequestBudget(8, 10000);
                if (!budget.TryTake()) return new Reply("busy");
                recentCallRequests.Add(key, now);
            }
        }

        var request = new MobileCallCommand(kind, command.CallId, command.Conversation, command.Muted, command.AudioRevision, command.Device);
        var result = await dispatchCall(this, request, MayDispatch, token).ConfigureAwait(false);
        lock (gate)
        {
            if (!HasPermission()) return new Reply("denied");
            var device = devices.First(entry => entry.Device.Id == command.Device).Device;
            return new Reply(result.State, Call: result.Call?.ForPhone(device, request));
        }
    }
}

sealed partial class LocalCall
{
    internal bool CanMuteFromPhone(MobileCallCommand command)
    {
        // Legacy clients omit the revision. Always check the live input owner on
        // the UI thread, even if an earlier snapshot allowed microphone controls.
        if (command.AudioRevision is { } revision && revision != AudioRevision) return false;
        return phoneVoice is not { Connected: true } bridge ||
            command.Device == bridge.Device && bridge.Permitted();
    }
}

sealed partial class OrbitSession
{
    MobileHost.CallSearch? mobileDialing;

    MobileCallInfo? MobileCallSnapshot(bool showSpeaker = false) => localCall is { } call
        ? new(call.SessionId, call.CallPhase, call.DockTitle, call.HasMedia, call.MicMuted, call.CanMoveAudio, call.PhoneAudio,
            call.PhoneAudio ? call.PhoneParticipants() : null, call.AudioRevision, showSpeaker ? call.PhoneSpeaker : null,
            call.PhoneAudioDevice)
        : DirectPhoneSnapshot() ?? (mobileDialing is { Stop.IsCancellationRequested: false } search
            ? new(search.Id, "dialing", search.Title, Searching: true) : null);

    void PublishMobileIncomingCall()
    {
        var call = localCall;
        mobileHost?.SetIncomingCall(call is { Ringing: true } ? new(call.SessionId, "ringing", call.DockTitle) :
            call is null && DirectState.Ringing ? DirectPhoneSnapshot() : null);
    }

    internal async Task<MobileCallResult> DispatchMobileCall(MobileHost host, MobileCallCommand request,
        Func<bool> permitted, CancellationToken token)
    {
        if (app.Dispatcher.HasShutdownStarted) return new("unavailable");
        bool Available() => !exiting && ReferenceEquals(mobileHost, host) && permitted();

        return await app.Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested || !Available()) return new MobileCallResult("denied");
            if (request.Kind == "call-status")
            {
                // A visible assistant sheet echoes both the call and microphone revision.
                // General presence and incoming-call polls never turn on a meter.
                if (request.Device is { } device && localCall is { CallPhase: "connected" } active &&
                    request.CallId == active.SessionId && request.AudioRevision == active.AudioRevision &&
                    (active.PhoneAudioDevice is null || active.PhoneAudioDevice == device) && host.SpeakerPermitted(device))
                {
                    active.WatchPhoneSpeaker(() => host.SpeakerPermitted(device));
                    return new MobileCallResult("call", MobileCallSnapshot(true));
                }
                return new MobileCallResult("call", MobileCallSnapshot());
            }
            if (request.Kind == "call-start")
            {
                if (localCall is not null || DirectState.HasCall || mobileDialing is not null || findingDirectCall || findingGroupCall)
                    return new MobileCallResult("busy", MobileCallSnapshot());

                var service = localChat;
                if (service?.Listening != true) return new MobileCallResult("offline");
                string? title = service.Profile.Contacts.FirstOrDefault(contact => contact.Id == request.Conversation &&
                    !service.IsBlocked(contact.Id))?.DisplayName ??
                    service.Profile.Groups.FirstOrDefault(room => room.Conversation == request.Conversation &&
                        room.State == ChatGroupState.Joined)?.Name;
                if (title is null) return new MobileCallResult("unavailable");
                var search = host.BeginSearch(request.Device, title, Available);
                if (search == null) return new MobileCallResult("denied");
                mobileDialing = search;
                _ = DialMobileCall(host, search, request.Conversation!, Available);
                return new MobileCallResult("accepted", MobileCallSnapshot());
            }
            if (localCall is null && DirectState.HasCall) return ControlDirectFromPhone(request);
            if (localCall is null && request.Kind == "call-end" &&
                mobileDialing is { Stop.IsCancellationRequested: false } pending && pending.Id == request.CallId)
            {
                pending.Stop.Cancel();
                return new MobileCallResult("accepted", MobileCallSnapshot());
            }
            if (localCall is not { } current || current.SessionId != request.CallId)
                return new MobileCallResult("changed", MobileCallSnapshot());

            switch (request.Kind)
            {
                case "call-answer" when current.Ringing:
                    _ = AnswerMobileCall(current);
                    break;
                case "call-decline" when current.Ringing:
                case "call-end":
                    current.Shutdown();
                    break;
                case "call-mute" when current.HasMedia && current.CanMuteFromPhone(request):
                    current.SetCallMicMuted(request.Muted);
                    break;
                default:
                    return new MobileCallResult("changed", MobileCallSnapshot());
            }
            return new MobileCallResult("accepted", MobileCallSnapshot());
        }, DispatcherPriority.Input, token).Task.ConfigureAwait(false);
    }

    async Task DialMobileCall(MobileHost host, MobileHost.CallSearch search, string conversation, Func<bool> permitted)
    {
        bool Current() => ReferenceEquals(mobileDialing, search) && !search.Stop.IsCancellationRequested && permitted();
        // Retire the ticket before sending INVITE. Ending a call while its first
        // response is in flight must not expose the old search a second time.
        void Complete()
        {
            if (!ReferenceEquals(mobileDialing, search)) return;
            mobileDialing = null;
            host.FinishSearch(search);
        }
        try { await CallContactAsync(conversation, Current, searchToken: search.Stop.Token, searchComplete: Complete); }
        finally { Complete(); }
    }

    async Task AnswerMobileCall(LocalCall call)
    {
        try { await call.Answer(); }
        catch (Exception ex) when (ChatError(ex)) { if (!exiting) call.Fail(ex.Message); }
    }
}
