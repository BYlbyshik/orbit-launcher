# Orbit connections

Orbit 3.0.7 for Windows has [managed rooms and automatic reconnection](../docs/connections-3.0.7.md). Upgrade the Windows peers together. Earlier Windows and Android versions cannot enter the new rooms. The local chat protocol is separate.

Orbit 3.0.5 for Windows and the corresponding Android preview present **Chats** and **Networks**. The private pair and group protocols are still separate under the hood. A confirmed participant opens in the conversation list. [See the current controls](../docs/connections-3.0.5.md). The older 3.0.3 stable Android app calls its pair screen **Direct connection**.

## Orbit network on Windows

Open **Networks** in the communication center. Existing LAN contacts and local groups work without creating a network.

1. Choose **Create network**. The first pair can exchange the private OG3 invitation and GA3 answer as text or files. For an invitation through bots, see below.
2. Compare all three groups of the code with the other person. Each side must confirm and grant the direct link. Only the creator admits new PCs. A suggestion from another member carries no trust. A and B can both know C without gaining access to each other.
3. **Chat** opens the participant in your conversation list. With two compatible builds, the verified edge carries chat, calls, screen sharing and file offers with the virtual adapter off. The desktop coordination history holds up to 64 messages per peer and 512 overall in memory. An older client may only report a queued message.
4. To play over IP, enable the adapter on each PC and use the peer's displayed address. Windows may ask for elevation. Only approved direct peers receive individual IPv4 host routes. Services listening there may become reachable. Keep the firewall enabled. An enabled adapter can remain idle with no routes during outages and regain routes as trusted connections return. Turn it off to stop IP access.
5. **Disconnect** closes this PC's connections. **Forget on this PC** removes a local connection. The creator can use **Remove from network** to revoke membership. Other connected members receive a signed update. Offline partitions learn the change when a peer brings them an update. Deleting a creator profile removes the management key.

Membership uses an owner key pinned during admission. The creator signs a credential for each device. Reconnection checks proof of key possession and the last known address generation. The administrator signs generation changes. Each member can forward a newer signed state to other connected peers. Windows stores the local signing key under DPAPI. Existing members may need a new verification with the creator after upgrading.

A local profile keeps the network ID, device ID, names and virtual addresses. One profile holds one network with at most 250 address slots. Independently allocated conflicting slots prevent joining that pair. The limit is a format bound, not a measured concurrency target. There is no central directory, broadcast discovery over the adapter, exit node, guaranteed NAT traversal or traffic relay. You can opt into your own STUN service in network settings. Choose matching discovery modes on the two PCs. STUN learns your requesting IP. Android still has the two-party IP link described below.

### Choosing a coordinator

Open **Coordination** from chats or the network. The HTTPS address used for contact cards can also [restore approved network connections](../docs/contact-codes.md#choose-how-a-saved-network-reconnects) when both peers opt in. Telegram has an independent switch for the selected network. Keep both enabled for peers with different preferences, or disable both to rely on local recovery and manual invitations. A network member who has never been approved still needs an invitation and confirmation.

### Optional private bot coordination

Windows 3.0.8 remembers the active network and can reconnect approved members over their existing authenticated chat. The network profile and saved chat certificate must both match. Orbit exchanges fresh connection cards and verification codes only after both clients respond. Manual pauses, a missing or revoked profile, blocked contacts, and an explicit disconnect are respected. This does not start the VPN adapter. A reachable chat path or a configured pair of bots is still necessary when addresses change.

**Networks → Network settings → Direct connection adapter** selects the outgoing adapter for new direct group connections on this PC. The default uses normal Windows routing. An explicit choice limits ICE candidates and UDP sockets, including STUN, to the selected adapter. A missing adapter causes an error until it is available again or the choice is changed. DNS, legacy standalone WebView media, Telegram, firewall rules and system routes are separate. A VPN may prevent traffic outside its tunnel.

**Networks → Coordination → Proxy** controls only the Telegram bot for this network. System keeps .NET defaults. Direct ignores the system proxy. SOCKS5 uses a host and port plus optional credentials. The [Cloudflare One Client](https://developers.cloudflare.com/cloudflare-one/team-and-resources/devices/cloudflare-one-client/configure/modes/#local-proxy-mode) preset fills in the default loopback address for Local proxy mode. It does not configure Cloudflare or enable that mode. The settings are stored in the protected coordination profile. **Test** requests the Telegram API root without a bot token or redirects. Saving switches the bot transport and preserves trusted peers. Orbit does not fall back to direct connections on proxy failure. Run `tests/Check-BotProxy.ps1` for the isolated transport checks.

- Off by default. In **Orbit Network → Coordination**, use a different dedicated Telegram bot per PC. In BotFather enable [Bot-to-Bot Communication Mode](https://core.telegram.org/bots/features#bot-to-bot-communication) on both. Enter only your own bot token on its PC. Do not copy tokens to friends or issues. Orbit refuses an existing webhook or a conflicting update consumer.
- **Already connected**. Enable **Automatically pair verified devices** on both PCs or choose **Request pairing** on the first PC and **Accept pairing** on the other while the verified direct session is live. See the [step-by-step guide with screenshots](../docs/bots-ru.md). Both devices must acknowledge fresh requests. The long-term pair of independent directional keys travels directly.
- **First meeting**. The host shares the numeric bot ID shown in **First connection**. The guest enters that ID, selects **Copy one-time contact** and passes the OC1 card privately to the host through a trusted channel outside the bots. Treat this code as a secret. It contains temporary keys, expires after ten minutes and requires the guest to keep the service running. Clear the clipboard after use. The host pastes it into **Invite to my network** and sends the invitation. The guest may decline. Accepting starts a direct connection. Compare codes independently before granting access. Both sides then exchange fresh persistent binding keys over the verified connection.
- **Reconnect**. With coordination running, approved pairs can exchange new connection details and compare the session proof automatically. When several devices are paired, a short availability exchange keeps an offline creator from occupying the only connection slot. Launch with Orbit is a separate choice. This cannot start an OS adapter. Pause, disconnect, revoke the binding or forget the bot from its settings. Revoking a binding stops future coordination. Disconnect separately to end an active direct link.
- **Backup text**. Both users must opt in per peer. When the direct link is down, use the explicit bot send action in that member's chat. There is no automatic forwarding from the LAN messenger. A short message is at most 1000 UTF-16 units. The receiver ignores old envelopes after three minutes and rejects repeats. Keep both clocks accurate. A successful Bot API request gives no guarantee that the other person received or read a message.
- The integration encrypts invitation data, replies, verification signals and optional backup text with AES-256-GCM. The Telegram service can observe bot identities, timing, message sizes and transport headers. Calls, files and IP packets never use the bots. The Windows user profile protects saved credentials, binding keys and counters via DPAPI. This integration has no independent security audit. It does not protect against a compromised endpoint or provide a ratchet for old bot ciphertext.

## Streaming files and screen sharing

Use **Choose original** on both current builds, or the Windows paperclip. F2 offers a filename and 64-bit size. **Accept and save…** opens the destination picker before the source stream starts. The sender reads 24 KiB blocks with at most 16 unacknowledged blocks. An optional bandwidth setting leaves room for calls. The receiver checks the length and SHA-256 digest before completing the file. The file system, storage provider, disk space and connection still impose practical limits. A lost session requires a fresh offer. A brief interruption in a surviving session can recover. On Android a provider without a known size may require a temporary local copy. Cancellation depends on the provider's delete and truncation support.

On Windows, choose **Screen** and let the peer answer with **Answer without camera**. Then choose **Share screen** and select a source in the system picker. The 720p30, 1080p30 and 1080p60 presets request quality from WebRTC. Monitor the actual outgoing resolution and rate in the call. Audio uses the microphone. This path does not capture desktop sound.

## Direct calls and attachments

The launcher footer, call widget, island, Game Mode and a paired assistant follow the same direct call. Minimize the direct window to keep the current session on Windows. Closing it ends the session. The footer badge counts incoming messages when the window is inactive. The context menu keeps **Local chats** available. Only the current session can handle its controls. An active local call takes priority.

**Open on PC** on the phone brings up the PC call for a local answer. Accept camera and microphone access on the PC. A phone with call control permission can decline, mute or end the PC call. The assistant does not receive direct chat history or verification codes.

In 3.0.3 choose **Audio on phone** in the assistant after the PC call connects. Give the paired device call and audio permission first. A video call can use the phone camera or screen with separate grants. Sharing the screen replaces the camera image. Direct calls carry microphone audio only. The PC must stay connected. Return with **Audio on PC** or **Return audio to PC**. The PC microphone stays muted until you turn it on again. Revocation and a missed phone heartbeat release the bridge. A standalone direct session on Android still uses the phone's own identity.

- In a verified direct conversation with no active call or F1 transfer, press the microphone beside the message. Stop, listen, then discard or choose **Offer**. The recipient can decline before any recording bytes are sent. A draft lasts up to three minutes and 8 MiB in memory. Hiding the window during capture cancels recording. Recording needs WebM support in the installed WebView.
- Use **Open photo** or **Listen** to preview a received F1 image or audio file after acceptance and verification. Playback requires an explicit action. Clear removes the in-memory copy. Streamed F2 originals are saved separately.

- On Windows, use the paperclip or paste a single file or screenshot in the message field with Ctrl+V. Preview local PNG, JPEG or WebP images and cancel without sending. Windows sends the original file, which may contain metadata.
- On Android, choose **Choose file**, then **Gallery** or **Camera**. Review the shot and select **Attach photo**. Orbit prepares a JPEG without EXIF, up to 1600 pixels on the long edge and 2 MiB. Choose **File** for the original, including any metadata.
- The F1 preview path for small attachments, paste and legacy clients retains its 16 MiB ceiling. **Offer** shares name, size and digest. After acceptance use **Save**. For larger originals select the F2 path above.

## Connect

1. On either device choose **Create**. Choose **Chat and calls** for a conversation or **Shared network** to also invite a peer to a point-to-point IP link. You can add the IP link during a conversation.
2. Share the temporary invitation privately. On the other device choose **Accept**, paste the invitation or load its text file, then send the response back. Enter that response on the first device.
3. Compare **all three groups** of the verification code over a channel you already trust. If they differ, cancel. Each person must verify before the two current clients allow text, files, media or network access.
4. An incoming file needs acceptance before transfer. For F1 use **Save** to write the received file to a location you select. A delivery acknowledgement means that the other application received the message. It says nothing about whether a person read it.

Use the default addresses-only profile on a shared LAN. If addresses from the two devices cannot reach each other, both people can select the STUN profile and enter a service they trust. The service learns the requesting address. Invitations and responses contain connection data. Never post them in an issue. There is no automatic relay or guarantee of a path between arbitrary providers.

The **Orbit 2.3** option creates an older invitation. A peer without modern extensions can exchange text after manual verification. A failure to negotiate modern extensions on a modern invitation never unlocks the legacy option.

## Optional IP link in a one-to-one call or chat

A conversation can stay open while either participant leaves the IP link. First both people must explicitly grant consent. Then each person connects their device. Windows asks to start a separate elevated adapter process. Android asks for VPN permission and shows a foreground notification. Review your current VPN before proceeding. A phone may disconnect its previous VPN when you accept.

Use the **peer's virtual address** for a direct game connection. Services listening on that address may be reachable by your peer. Only approve people you trust. Keep your firewall rules in place. Use **Disconnect network** to withdraw both grants. Losing the session or a prolonged pause also releases the adapter. Reconnection requires fresh grants.

- Each verified session derives two temporary IPv4 addresses. Each operating system gets one peer route (`/32`), MTU 1280. No default gateway, DNS replacement, subnet advertising or automatic firewall changes.
- The additional capability uses its own versioned messages over the established pair. Both endpoints must advertise support. Grants are per pair. A fresh activation binds packets to both consent tokens.
- Only peer-to-peer IPv4 TCP, UDP and ICMP packets pass the address and size checks. Fragmented packets and source-routing options are rejected. Bounded queues drop packets under congestion. The IP link uses the existing reliable transport, so packet loss can delay later game traffic.
- This conversation link covers two devices and direct IP entry. For multiple devices use a named network in **Networks**.

## Data and recovery

The panel uses a temporary loopback origin and a single consumer for the active session. The embedded host persists a random device identifier. Direct text history stays in process memory and the visible conversation is reset for a new pairing. The ID is not a permanent identity credential. There is no unattended transfer of a pending conversation to a new pair. After a lost acknowledgement, compare the code again and review the warning about possible duplicates before choosing a manual retry.

During brief outages the message queue can hold 16 texts. A lost one-time session requires a fresh invitation. Approved room members with coordination configured can re-establish their connection without exchanging new codes. The optional JSON report under **About this connection** contains an allowlist of roles, modes, durations and counters. It omits invitations, verification codes, identifiers, addresses, text and filenames.

Existing LAN contacts, local groups and the PC assistant use the local messenger. A confirmed VPN peer is matched to an existing contact by mutual TLS. Orbit never identifies a person by a nickname or IP address alone. Windows protects saved local chat profiles with DPAPI in 3.0.5. [Migration and rollback](../docs/local-chat.md).

### Call recovery

- On a new start, local discovery gets a nine-second head start. After the transport declares an approved connection lost, the next coordinator attempt can start after one second, subject to polling, server cooldowns and available invitation slots. The transport can keep a silent connection for up to 30 seconds before declaring it lost. Disconnecting manually, pausing or revoking a peer prevents automatic re-entry.
- On a compatible, established direct call, a short outage starts a bounded recovery window. The original caller negotiates a fresh ICE path for the same verified session. The first attempt waits 900 ms for a brief disruption to heal. Recovery ends after 27 seconds at most. A different session requires a new call. Screen sharing must be started again.
- Two compatible Windows clients can switch an individual call participant between an authenticated local route and the existing Orbit connection. The loopback WebView2 adapter stays on the participant's PC. The coordinator never carries the audio or video.
- In the Android chat, when both routes belong to the same verified contact, a short reachability check can select Orbit before sending an audio invitation. During an interrupted local call the open conversation can offer an explicit audio redial over Orbit. This starts a new call with its own acceptance. A matching display name or a manually combined history cannot authorize automatic switching.

## Local build

The [network engine](core), protocol adapters, call and file panels, and mobile bridge are included in this repository. The build prepares a temporary directory, assembles the shared JavaScript used by the assistant and Direct, and compiles the modules with Go. No lab archive, private reference builds or test profiles are needed.

Use Windows x64, PowerShell 7, Python 3 and Go 1.26.4 on PATH. The desktop app uses the .NET 8 SDK. Download the original [Wintun 0.14.1 ZIP](https://www.wintun.net/) and keep it intact. The build verifies its SHA-256 and embeds the vendor DLL and notice. The first build also needs access to the Go modules in [go.mod](core/go.mod). The connection window displays bundled notices under **Component licenses**.

### ICE checks in desktop and mobile builds

Pion WebRTC v4.2.9 exposes a fixed request limit per candidate pair. Adjusting the search interval or sharing a budget across pairs requires access to the ICE scheduler. [prepare.py](prepare.py) uses Go's normal module verification and checks the pinned WebRTC and ICE versions and checksums. It independently verifies the contents of the ICE v4.2.1 module archive, extracts it into the temporary build tree, and adds two optional scheduler callbacks in that copy. The temporary `go.mod` selects this copy on Windows and every Android ABI. The original source and Go module cache are never patched. Offline builds require the cached module archives. Changing either Pion version or the expected hook locations stops the build until the integration is reviewed.

The [Orbit policy](core/direct_ice.go) applies during direct STUN connectivity checks. Initiators and extended-answer peers start at 200 ms and move to 500 ms after one second. The initiator gets up to 24 scheduled checks per pair for up to eight pairs. Larger checklists divide 192 checks across the pairs, retaining Pion’s original eight checks per pair as a floor. The answerer's local opt-in and existing per-address budget still apply. Established connections keep the regular keepalive schedule. [Regression tests](core/direct_ice_test.go) cover candidate counts and six seconds of complete packet loss on two virtual network interfaces inside the test process.

When running `prepare.py` on its own with Go outside PATH, set `GOROOT` or pass `--go C:\Go\bin\go.exe`. Use the same `GOPATH` or `GOMODCACHE` as your regular build for offline preparation.

### Windows with Direct and Orbit Network

```powershell
$driver = Read-Host "Path to wintun-0.14.1.zip"
./Transport/Build-Core.ps1 -Desktop -Test -WintunArchive $driver
./Build-Installer.ps1 -WithTransport
```

For an isolated launcher instead, run `./Build-Network-Preview.ps1 -Desktop -SkipTransportBuild` after building the host. A standard `./Build-Installer.ps1` build includes local chat without the native module.

### Android with Direct

Use Android SDK 34 with Build Tools, JDK 17 and NDK r28c. The Android script checks the pinned ZXing dependency. The following commands build an isolated, locally signed app with an independent identity.

```powershell
$sdk = Read-Host "Android SDK directory"
$ndk = Read-Host "Android NDK r28c directory"
./Transport/Build-Core.ps1 -Android -Ndk $ndk
./mobile/android/Build-Preview.ps1 -Isolated -WithTransport -CheckState -Sdk $sdk
```

The test APK includes ARM64 and x86-64. Add `-AllAndroidAbis` to the core step for ARMv7 and x86. Official updates require all four ABIs, `-Release -WithTransport` and the established signing lineage. Keep signing keys and passwords outside the checkout. Local preview and release profiles are separate.

## Reproduction on a Windows test machine

```powershell
$hostImage = 'artifacts/transport/OrbitTransport.exe'
node tests/transport-ui.cjs
node --test tests/transport-call-recovery.cjs tests/transport-call-consent.cjs
./tests/Check-Transport.ps1 -CallRecovery
python -B tests/transport_call_restart.py
python -B tests/transport_group_recovery.py
./tests/Check-Transport.ps1
./tests/Check-GameConsole.ps1 -GameDirect
node tests/direct-photo.cjs
python -B tests/transport_pair.py --orbit $hostImage --reference $reference3 --reference23 $reference23
python -B tests/transport_web.py $hostImage --max-file
python -B tests/transport_recovery.py
python -B tests/transport_mesh.py $hostImage
python -B tests/transport_bulk.py $hostImage --ui
python -B tests/transport_screen.py $hostImage
python -B tests/transport_assistant.py $hostImage
./tests/Check-GameConsole.ps1 -GameCallCycle -IsolatedInput
./tests/Check-Coordination.ps1
```

The assistant check runs two local Direct hosts with the Android assistant script on a third Chromium page. It exercises discard, capture interruption, voice and photo consent, two-way audio, muted handoff, picture replacement and cleanup. The browser test uses a mock WebView message pipe and generated media. The game cycle check follows a real local WebRTC call from a fixture game window to the island and desktop widget.

The mesh test runs three separate local hosts. The coordination test uses two hosts with a synthetic HTTP broker and no real Telegram accounts. File checks use temporary data. The screen test decodes synthetic canvas frames on the receiving peer. These checks do not measure carrier NAT, VPN drivers, the live Telegram service or real gameplay performance.

The pair test creates temporary profiles. The optional reference arguments point to authorized local headless builds. The recovery test uses psutil to pause only the second temporary child, then resumes it in a finally block. The web test needs Python Playwright and its Chromium installation. It uses synthetic inputs and muted playback. The Go adapter tests use in-memory devices and a local pipe. These commands do not grant VPN permission, run UAC or change system routing.

### Measuring a local pair

Run `python -B tests/transport_web.py $hostImage --max-file --measure "$env:TEMP/orbit-attempt-01.json"` in PowerShell with a fresh report filename per attempt. The test refuses to replace an earlier file. The report includes the stage of a failure, even when later checks could not run. Measurements stay on the test PC.

- Both roles use the same Windows host. The fixture automatically exchanges codes, sends eight texts per side and counts their application acknowledgements. RTT samples come from the sender's displayed result in milliseconds. Null values indicate unavailable observations. The panel omits transport ICE pair types and gathering time.
- File timings run from the automated acceptance action through checking the saved bytes against the original. This includes UI and disk latency. File sizes and RTP byte deltas measure application data. They cannot establish wire throughput.
- Synthetic audio and video use a separate media connection. During each interval the test checks received and sent audio bytes, plus encoded and decoded frames for video. Each side reports candidate types if available, packet loss deltas, dropped frames and the last observed jitter. The probe exists only inside the temporary test browser.
- A field test still needs two consenting people. Record the client versions, date, roles, network type on each side, profile, connection stage, accepted or declined actions and number of successful attempts out of all attempts. Test Wi-Fi and mobile data separately. Verify a spoken phrase and live motion in both directions. Check that the capture indicators go away after hang-up. Omit codes, addresses and message bodies.

### Local verification log

Desktop Preview 36 tests use an isolated WebView2 window with simulated call state for the footer, island, widget and phone commands. Checks cover an old mouse press across calls, outdated microphone commands, host failure and simultaneous local media use. Game Mode checks use four window sizes. Chromium exercises file paste, draft preservation, cancellation and acceptance. On an Android 14 x86-64 emulator paired to a temporary Windows peer, tests covered gallery cancellation, denied camera permission, switching cameras, rotation, rejection and JPEG transfer with matching hashes. The emulator tests use generated images.

The first run used an unchanged 3.0 build in both roles. The integration then exchanged text in both roles with 3.0 and 2.3. Checks included verification gates, application acknowledgements, fragmented extension objects, the STUN profile with unavailable discovery, S1 counters on 2.3, a stale session and refusal of unsupported capabilities. A second Orbit pair exchanged filtered IP packets using the real direct connection and simulated devices. It released both endpoints on withdrawal.

Two temporary Chromium contexts tested a narrow and a wide view, text, file acceptance, saving with independent SHA-256 comparison, refusal of a call, synthetic two-way audio and video, track cleanup and report filtering. A separate WPF test covered WebView2 startup, request restrictions, hiding, restoring and process teardown. Real VPN drivers, networks across providers, game traffic, microphone quality and physical camera recovery still need live testing.
