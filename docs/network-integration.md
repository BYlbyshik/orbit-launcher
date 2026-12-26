# Orbit network integration map

This map describes Orbit's current v1 implementation. A replacement transport has not been enabled. A standalone phone is a peer with its own contacts and history. A paired assistant acts through the PC's identity and permissions. Keep those trust boundaries separate.

Windows paths start at the repository root. Android class names refer to [the mobile Java package](../mobile/android/src/dev/orbit/launcher/mobile). Android scripts live in [mobile assets](../mobile/android/assets).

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

## Mixed build results

The panel tests paired Android Preview 29 with the Windows host from [Desktop Preview 31](https://github.com/BYlbyshik/orbit-launcher/commit/12b7aa0943a91073a2e5add6c1bed42021b76af5) and Android Preview 28 with Desktop Preview 32. Both pairs passed the `-PanelSizing` scenario on an Android 14 emulator. The panel kept its scroll position, matched the Windows preview in both orientations, applied scaling changes and disconnected when access was revoked. Mixed-version calls and assistant file transfers remain separate tests.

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
