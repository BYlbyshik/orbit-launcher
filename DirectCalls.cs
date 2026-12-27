using System;
using System.Threading;

namespace Orbit;

sealed partial class OrbitSession
{
    // This is a presentation snapshot only. Never share the WebView's keys,
    // pairing codes or text with the LAN messenger or the phone assistant.
    TransportState DirectState => transportWindow?.DisplayState ?? TransportState.Empty;
    TransportState previousDirect = TransportState.Empty;
    Guid directCallId, directMicRevision;
    string? dismissedDirectKey;

    static string DirectTitle(TransportState call) => call.Video ? "Видеозвонок Orbit" : "Звонок Orbit";

    static string DirectStatus(TransportState call) => call.Paused ? "Восстанавливаем связь" : call.Phase switch
    {
        "ringing" => "Входящий звонок",
        "dialing" => "Вызываем собеседника",
        "connecting" => "Подключаем звонок",
        "connected" => "В разговоре",
        _ => call.Verified ? "На связи" : "Открыть беседу"
    };

    static string DirectDescription(TransportState call) =>
        DirectStatus(call) + (call.Muted && call.CanMute ? " · микрофон выключен" : "");

    // Button identity is independent of unread counts. Changing the session
    // or audio controls invalidates a pointer press already in progress.
    CallButtonState DisplayedCall => localCall?.Buttons ??
        (DirectState is { HasCall: true } link
            ? new(directCallId, link.Ringing, link.CanMute, link.Muted, directMicRevision, link.Key)
            : default);

    void DirectLinkChanged()
    {
        if (exiting) return;
        var state = DirectState;
        var old = previousDirect;
        previousDirect = state;
        bool swapped = old.Key != state.Key || state.HasCall != old.HasCall;
        if (swapped)
        {
            directCallId = state.HasCall ? Guid.NewGuid() : Guid.Empty;
            dismissedDirectKey = null;
        }
        if (swapped || old.CanMute != state.CanMute || old.Muted != state.Muted || old.Paused != state.Paused ||
            old.Phase != state.Phase || old.PhoneDevice != state.PhoneDevice)
            directMicRevision = state.HasCall ? Guid.NewGuid() : Guid.Empty;

        if (!state.Ringing) dismissedDirectKey = null;
        if (state.Ringing && !old.Ringing) RefreshFullscreen();
        if (state.HasCall && !state.Ringing) voiceSettingsWindow?.Close();
        if (localCall is null)
        {
            Volatile.Write(ref mobileCallStatus, state.HasCall ? DirectStatus(state) : "Нет звонка");
            PublishMobileIncomingCall();
        }
        RefreshChatEntry();
        RefreshIncomingCallNotice();
        GameDirectChanged();
        island?.RefreshCall();
        if (swapped) QueueChatPresenceRender();
        CallControlsChanged?.Invoke();
    }

    void DirectControl(string key, string action) => TryDirectControl(key, action);

    bool TryDirectControl(string key, string action)
    {
        if (preview || exiting || localCall is not null || transportWindow is not { } window ||
            window.DisplayState is not { HasCall: true } call || call.Key.Length == 0 || call.Key != key) return false;
        if (action == "open")
        {
            if (call.Ringing) DismissDirectNotice(key);
            HideLauncherImmediately();
            window.PresentCall();
            return true;
        }
        bool permitted = action switch
        {
            "decline" => call.Ringing,
            "end" => !call.Ringing,
            "mute" => call.CanMute && !call.Muted,
            "unmute" => call.CanMute && call.Muted && !call.Paused,
            _ => false
        };
        return permitted && window.TryControl(key, action);
    }

    void DismissDirectNotice(string key)
    {
        if (DirectState is not { Ringing: true } state || state.Key != key) return;
        dismissedDirectKey = key;
        RefreshIncomingCallNotice();
    }

    MobileCallInfo? DirectPhoneSnapshot() => DirectState is { HasCall: true } link && directCallId != Guid.Empty
        ? new(directCallId, link.Paused && !link.Ringing ? "reconnecting" : link.Phase, DirectTitle(link),
            link.CanMute && !(link.Paused && link.Muted), link.Muted,
            CanMoveAudio: transportWindow?.Phone.CanMove==true, PhoneAudio: link.PhoneDevice!=null,
            AudioRevision: directMicRevision, AudioDevice:link.PhoneDevice, Direct: true)
        : null;

    MobileCallResult ControlDirectFromPhone(MobileCallCommand command)
    {
        var link = DirectState;
        if (!link.HasCall || command.CallId == Guid.Empty || command.CallId != directCallId)
            return new("changed", MobileCallSnapshot());
        // The assistant can surface an incoming call. Microphone and camera
        // access for the new conversation require acceptance on the PC itself.
        string? action = command.Kind switch
        {
            "call-answer" when link.Ringing => "open",
            "call-decline" when link.Ringing => "decline",
            "call-end" when !link.Ringing => "end",
            "call-mute" when command.AudioRevision == directMicRevision && link.CanMute &&
                transportWindow?.Phone.CanMute(command.Device)==true =>
                command.Muted ? "mute" : "unmute",
            _ => null
        };
        return new(action is not null && TryDirectControl(link.Key, action) ? "accepted" : "changed",
            MobileCallSnapshot());
    }
}
