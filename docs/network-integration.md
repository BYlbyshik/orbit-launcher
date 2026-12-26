# Orbit network integration map

Orbit 3.0.3 ships compiled Transport modules in the official Windows installer and Android APK. The preview numbers below identify when each integration was introduced. See [the connection guide](../Transport/README.md) for user-facing instructions and the platform differences.

The [direct session integration](../Transport/README.md) is available from Desktop Preview 35 and Android Preview 32 when built with the private Transport 3.0 distribution. It handles a verified pair, consent-based file transfers, voice and video, and an optional IP link between the two participants. A failed direct session never redirects messages into the older messenger.

Desktop Preview 37 and Android Preview 34 add streamed originals in the direct session. Windows also has screen sharing and an independent [multi-PC network with optional coordination](../Transport/README.md#orbit-network-on-windows). Each network pair has its own approvals and transport session. Group IP links and short private network chats do not migrate existing group calls, the local conversation database or mobile assistant credentials. Bot coordination and backup text are separate opt-ins. The integration does not install a server.

Desktop Preview 38 and Android Preview 35 extend the verified direct session with [voice messages, attachment previews and assistant call handoff](../Transport/README.md#direct-calls-and-attachments). The PC handles the external call. The assistant uses its existing paired media path and can send its camera or screen in the call's video slot. The PC never forwards verification codes to the phone. Direct screen sharing carries microphone audio. The independent LAN call path still supports optional screen audio.

The Windows coordinator replaces a stale automatic invitation after a restart only for the same bound peer and its own unconfirmed attempt. The last verified text received at disconnect is retained for that final UI refresh. Local chats work without the coordinator. Manual disconnect pauses reconnection. Leaving the network removes its local coordination profile.

The map below covers the existing v1 paths. Standalone phones have their own contacts and history. The paired assistant uses the PC's identity and permissions. Groups, contact history and the PC assistant retain these paths during migration.

Windows paths start at the repository root. Android class names refer to [the mobile Java package](../mobile/android/src/dev/orbit/launcher/mobile). Android scripts live in [mobile assets](../mobile/android/assets).

## Direct profile and migration boundary

Starting with Windows 36 and Android 33, the previews implement the one-to-one profile from specification 0.2. The desktop controls and phone remote observe the active call. They do not merge the peer list or transfer the direct identity. A call button can open an incoming PC call without granting access to the camera. The game island, widget, footer and remote discard controls for a previous call. The Android direct camera path also checks the session before attaching the image.

```text
Lead                       Manual exchange                     Peer
create invitation   -->    ORB3                         -->    accept
finish              <--    ANS3                         <--    answer
      direct connection, welcome and comparison on both devices
      both users confirm this pair, then enable supported features
text                -->    application ACK              <--    receive
file offer          -->    acceptance before bytes      <--    decide
send file           -->    digest check, optional local save
call invitation     -->    answer and media permissions <--    decide
      separate media connection, stop tracks at the end of the call
optional IP link    <->    mutual grant, OS approval, two adapter endpoints
release IP link     -->    release both grants, keep the direct conversation
```

**Fallback.** A deliberately chosen 2.3 text session uses ORB2 and ANS2. Unsupported files, calls and IP links stay unavailable. A failed 3.0 connection requires a new attempt. A failed check never authorizes switching to a different contact or changing the route silently. Terminating the conversation discards its direct call state. Windows minimization leaves the current session active.

### Proposed next steps, outside the shipping wire profile

1. **Durable contacts.** Separate the user's local label, per-device identity and session ID. Evaluate a reviewed identity library on both platforms. Keep device keys in platform-protected storage. Bind a new device only after both people verify the current connection and approve the device. Treat an unexpected key change as an untrusted contact until fresh verification. Support explicit revocation. A copied device label, a reused network address and a mobile assistant credential must each fail to restore a contact on their own.
2. **History and delivery.** Offer separate opt-ins for local text history and saved media, with expiry and deletion controls. Use a protected local store. An identity-aware capability would negotiate stable message IDs and transactionally record receipt before sending an ACK. Deduplicate inside the verified peer identity. Test a lost ACK, receiver restart, expiry and device replacement. Never replay a queue to an unverified peer. Old peers keep the duplicate warning and manual retry.
3. **Groups.** Agree a separate version and membership rules before migrating existing conversations. Verify each member, enforce removals and test simultaneous invitations, rejoining and partial outages. Existing local groups remain available during this work.
4. **Assistant.** Retain per-device grants for launch, chat, media and calls. Revocation must interrupt pending work and clear cached actions. Verify PC identity on reconnect. Keep the phone's standalone profile independent of the PC and the optional IP link.
5. **Compatibility gate.** Test new and older peers in both roles. Require explicit agreement on each extension. Reject downgrade after a contact has required a newer profile. Keep the older local path selectable until the call, screen, delivery and revocation tests below pass for the new path.

## Current frame boundary

[OrbitFrames.cs](../OrbitFrames.cs) and [OrbitFrames.java](../mobile/android/src/dev/orbit/launcher/mobile/OrbitFrames.java) implement the v1 length prefix. The size counts UTF-8 bytes and excludes the four prefix bytes. Each side validates the length before allocating an incoming buffer or sending the header.

| Channel | Sender | Receiver | Valid payload length |
| --- | --- | --- | --- |
| Direct peer | Either peer | Other peer | 1–65,536 bytes |
| Assistant request | Android | Windows | 1–16,384 bytes |
| Assistant response | Windows | Android | 1–262,144 bytes |

Run `./tests/Check-OrbitFrames.ps1` with PowerShell 7, .NET SDK 8 or later and JDK 11 or later. This offline test uses the production frame readers and writers. Windows writes two consecutive frames and a raw attachment marker. Java reads the stream in fragments and writes its own copy for Windows. The test compares byte order, Unicode lengths, truncation, invalid sizes and the boundary before attachment data. It does not exercise pairing, TLS, JSON field compatibility or real media.

For the next protocol, keep v1 as a compatibility reference. Record which connections use the new transport, which endpoints initiate negotiation, how incompatible versions are reported, and when replay is safe. Never retry a launch, a transfer or a call invitation merely because the connection changed. A denied or revoked grant must remain denied across a retry. Confirm those decisions against the protocol specification before implementing a second transport.

## Standalone peers over LAN or VPN

Start at [LocalMessenger.cs](../LocalMessenger.cs) on Windows and [LanMessenger.java](../mobile/android/src/dev/orbit/launcher/mobile/LanMessenger.java) on Android. Both currently use mutually authenticated TLS over TCP. Their `Read`/`Write` and `read`/`write` methods frame UTF-8 JSON with a four-byte big-endian length. Attachment bytes follow a separate transfer handshake.

| Boundary | Windows | Android |
| --- | --- | --- |
| Discovery and trust | `ChatProfiles.cs` defines identity and contact routes. `LocalMessengerDiscovery.cs` and `LocalDiscovery.cs` handle optional nearby announcements and confirmed pairing. | `LanIdentity` and `LanContact` handle identity and contact codes. `LanMessenger.refreshListeners` tracks interfaces. Standalone contacts exchange text or QR codes with explicit confirmation. |
| Peer transport | `Receive`, `ExchangeReply`, `Connect` and `LocalMessengerRouteHints.cs` | `receive`, `exchangeFrame` and route selection in `LanMessenger` |
| Text, groups and receipts | `LocalMessengerOutbox.cs`, `LocalMessengerGroups.cs`, `LocalMessengerAbuse.cs` | `LanMessenger.deliverMessage`, `LanChatStore`, `LanGroup`, `LanDeliveryRetry` |
| File offers and transfer | `LocalMessengerFiles.cs` handles consent, `UploadFile` and `ReceiveUpload`. | `LanAttachment`, `LanMessenger.receiveAttachmentControl`, `receiveAttachmentBytes` and `sendDocument` |
| Call signaling | `LocalMessengerCalls.cs` exchanges signals. `LocalCall.cs` and `LocalCallRecovery.cs` manage sessions. | `LanCallSignal`, `LanMessenger.exchangeCallFrame`, `LanCalls`, `LanCallRecovery` and `LanGroupJoinRetry` |
| Call media | `LocalCallBrowser.cs` and [call.js](../Assets/LocalCall/call.js) | `LanCallMedia` and [lan-call.js](../mobile/android/assets/lan-call.js) |

Signaling carries invitations, joins, SDP and recovery revisions. WebRTC peer connections carry audio, camera and screen tracks. The `orbit-media-state` data channel handles peer state and viewer demand. Replacing message framing alone leaves these media paths intact.

## Paired assistant

- **Pairing and commands.** [MobileHost.cs](../MobileHost.cs) dispatches `Command`/`Reply` through `Handle` and `Process`. [OrbitLink.java](../mobile/android/src/dev/orbit/launcher/mobile/OrbitLink.java) pins the PC certificate and uses device credentials. `LinkStore` persists the pairing. `MobileBeacon.cs` and `MobilePcDiscovery` recover a paired PC's address.
- **Chat and files.** `AssistantOutbox` and `ChatSendQueue` submit through `OrbitLink`. `MobileHost.HandleChat`, `MobileChats.cs` and `MobileChatMedia.cs` hand off to the PC messenger. PC acceptance and final peer delivery are separate events.
- **Calls.** `AssistantCalls` and `MobileCalls.cs` control the PC call. `AssistantVoice` and `MobileVoice.cs` signal a separate phone-to-PC WebRTC connection. `orbit-voice.js` and `Assets/LocalCall/call-phone-voice.js` bridge media through the PC.

## Assistant invariants for the next protocol

| Event | Required behavior | Regression scenario |
| --- | --- | --- |
| The PC is busy or loses a receipt | Preserve the media request ID and the original PC and grant. A retry may produce one accepted item. A permanent denial ends the attempt. | `-ChatOutbox -ChatFileProvider -AssistantMedia` |
| The chat changes during an image fetch | Render a preview only after acceptance and only in the conversation that requested it. Discard stale callbacks. | Check photo consent and busy recovery with `-AssistantMedia`. Switch chats during a slow fetch as a separate manual check. |
| A second paired phone sends a mute command | Resolve the live input owner on the PC at dispatch. A matching revision alone grants no control over another phone's microphone. | `-PhoneViewer -Speaker -PhoneRestart` includes a simulated second phone. |
| The user forgets the PC during address recovery | Reject old writes, including callbacks from an earlier activity. A fresh pairing needs its own incoming-call preference. | `-CheckState` covers the write race. `-CheckForget` covers the Android restart. |

See the [assistant test setup](orbit-mobile-preview.md#test-the-assistant) for the full options. Keep these policies at the application boundary when mapping a new transport's error codes, session identity and cancellation events.

## Mixed build results

The panel tests paired Android Preview 29 with the Windows host from [Desktop Preview 31](https://github.com/BYlbyshik/orbit-launcher/commit/12b7aa0943a91073a2e5add6c1bed42021b76af5) and Android Preview 28 with Desktop Preview 32. Both pairs passed the `-PanelSizing` scenario on an Android 14 emulator. The panel kept its scroll position, matched the Windows preview in both orientations, applied scaling changes and disconnected when access was revoked.

The assistant call test paired Android Preview 30 with Desktop Preview 34, then Android Preview 31 with the host from [Desktop Preview 33](https://github.com/BYlbyshik/orbit-launcher/commit/9e47c5c9fc4d3355f94435087d0074e8cd95afbe). In both directions the speaker label appeared and cleared. Stopping the Android process with the microphone active returned audio to a muted PC. The same phone rejoined with a fresh bridge and no video. These tests use Android 14 emulation and synthetic WebRTC sources. Update the PC to Preview 34 to enforce microphone ownership across phones. An older host cannot enforce this restriction through the new Android UI alone.

Android Preview 31 also sent an 8 MiB document through the Desktop Preview 33 host. Text reached the peer during the interrupted upload. Transfer resumed at byte 1,048,576, the full file matched after consent and the next message appeared once after three dropped receipts. This covers the assistant upload direction on v1.

On two Android 14 emulators, standalone Preview 30 and Preview 29 exchanged text contact codes. Preview 30 withdrew a pending photo before consent, received an explicit decline, then delivered an image and a silent WAV. Preview 29 sent a voice recording and an 8 MiB document. The file exported by Preview 30 matched the source SHA-256. The two Preview 30 profiles also passed QR image import, reconnection on either side of a video call, rotation and remote hang-up.

## Baseline for the incoming protocol

Keep the v1 readers available for the compatibility run. Freeze the following behavior before changing any connection or format.

| Scenario | What Orbit must preserve |
| --- | --- |
| New contact | A direct contact code carries identity and routes. A PC pairing code grants a separate capability. The Android scanner must reject the wrong kind and require an explicit contact confirmation. |
| Busy recipient | A full queue or a spent rate budget leaves the offer pending. Only a recorded decision can acknowledge a decline or cancellation. A lost receipt must never create a second prompt. |
| Transfer | Match the peer, conversation and file ID before accepting body bytes. Revalidate consent, offset and length on resume. After deletion, blocking, group exit or assistant revocation, discard stale work. Verify the digest before publishing a completed file. |
| Reconnection | Keep the call identity, mute state and viewer demand. Replacing a failed video or audio track must not restart other viewers, restore a hidden stream or unmute a participant. |

When the protocol package arrives, record its supported platforms, entry points, framing, version negotiation, authentication, cancellation, retry and media semantics. Map its errors to the cases above. Agree how legacy peers are identified before enabling mixed versions. A failed identity or permission check must never trigger a weaker retry.

Run the offline checks first. The scripts use temporary profiles and local test data. The upload checks require Windows and the cached project dependencies.

```powershell
./tests/Check-OrbitFrames.ps1
./tests/Check-MobileUpload.ps1
node --test tests/lan-call.cjs tests/android-outbox.cjs tests/mobile-camera.cjs
```

Then run the [two Android peer scenario](orbit-mobile-preview.md#two-standalone-android-peers) with the synthetic picker. Use text contact codes for the mixed-version run if an older client cannot scan a QR. Test the assistant separately. Record the build on each end, which side originated the action and what actually arrived. Never include contact codes, screenshots of real pairings or private addresses in the report.

## Migration checks

Use the [isolated test setup](orbit-mobile-preview.md#reproduce-the-recovery-checks). The switches below identify scenarios in [Check-GameMobile.ps1](../tests/Check-GameMobile.ps1).

- **Peer compatibility.** Test old and new builds in both directions. Verify identity after route changes, blocked contacts, group membership checks and bounded reads on malformed input. Windows currently reuses the same signal ID when falling back from `call-v2` to `call`. Check that one invitation rings only once.
- **Delivery.** Exercise `-ChatOutbox -ChatFileProvider -OutboxRestart` with the [test picker](orbit-mobile-preview.md#reproducing-the-checks) and run [Check-MobileUpload.ps1](../tests/Check-MobileUpload.ps1). Drop receipts, interrupt transfers and revoke access. Require one copy per ID, consent before transfer, correct offsets and digests, and no retry under another PC or grant.
- **Media.** Use `-DirectPhone` for Android to Windows, `-GroupRecovery` for Android with two Windows peers, and [Check-AndroidPeers.ps1](../tests/Check-AndroidPeers.ps1) for two standalone phones. After network loss, verify fresh decoded frames, mute state and continuity for remaining peers. Use `-PhoneViewer` and `-PhoneRelay` to verify assistant viewing, sharing and stale stop events.
