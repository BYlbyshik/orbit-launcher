# Orbit network integration map

This map describes the current code. **The future protocol's wire format, port selection and negotiation mechanism are open decisions.** A standalone phone is a peer with its own contacts and history. A paired assistant acts through the PC's identity and permissions. Keep those trust boundaries separate.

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
| Discovery and trust | `ChatProfiles.cs` defines identity and contact routes. `LocalMessengerDiscovery.cs` and `LocalDiscovery.cs` handle optional nearby announcements and confirmed pairing. | `LanIdentity` and `LanContact` handle identity and contact codes. `LanMessenger.refreshListeners` tracks interfaces. Standalone contacts exchange codes. |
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

The panel tests paired Android Preview 29 with the Windows host from [Desktop Preview 31](https://github.com/BYlbyshik/orbit-launcher/commit/12b7aa0943a91073a2e5add6c1bed42021b76af5) and Android Preview 28 with Desktop Preview 32. Both pairs passed the `-PanelSizing` scenario on an Android 14 emulator. The panel kept its scroll position, matched the Windows preview in both orientations, applied scaling changes and disconnected when access was revoked. Mixed-version calls and file transfers remain separate tests.

## Migration checks

Use the [isolated test setup](orbit-mobile-preview.md#reproduce-the-recovery-checks). The switches below identify scenarios in [Check-GameMobile.ps1](../tests/Check-GameMobile.ps1).

- **Peer compatibility.** Test old and new builds in both directions. Verify identity after route changes, blocked contacts, group membership checks and bounded reads on malformed input. Windows currently reuses the same signal ID when falling back from `call-v2` to `call`. Check that one invitation rings only once.
- **Delivery.** Exercise `-ChatOutbox -ChatFileProvider -OutboxRestart` with the [test picker](orbit-mobile-preview.md#reproducing-the-checks) and run [Check-MobileUpload.ps1](../tests/Check-MobileUpload.ps1). Drop receipts, interrupt transfers and revoke access. Require one copy per ID, consent before transfer, correct offsets and digests, and no retry under another PC or grant.
- **Media.** Use `-DirectPhone` for Android to Windows, `-GroupRecovery` for Android with two Windows peers, and [Check-AndroidPeers.ps1](../tests/Check-AndroidPeers.ps1) for two standalone phones. After network loss, verify fresh decoded frames, mute state and continuity for remaining peers. Use `-PhoneViewer` and `-PhoneRelay` to verify assistant viewing, sharing and stale stop events.
