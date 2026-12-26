# Orbit Direct

**Прямая связь** is the one-to-one messenger in the local Transport previews. The Windows entry is in the main menu and the chat shortcut. On Android, open **Прямая связь** from the connection screen, standalone chat list or the remote menu. A direct session on a phone uses that phone's identity, including when opened from the remote.

## Direct calls and attachments

In Desktop Preview 36, the launcher footer, call widget, island, Game Mode and a paired assistant follow the same direct call. Minimize the direct window to keep the current session on Windows. Closing it ends the session. The footer badge counts incoming messages when the window is inactive. The context menu keeps **Локальные чаты** available. Only the current session can handle its controls. An active local call takes priority.

**Открыть на ПК** on the phone brings up the PC call for a local answer. Accept camera and microphone access on the PC. A phone with call control permission can decline, mute or end the PC call. The assistant does not receive direct chat text, media or verification codes. For a call using the phone's own camera and mic, start a separate direct session on Android.

- On Windows, use the paperclip or paste a single file or screenshot in the message field with Ctrl+V. Preview local PNG, JPEG or WebP images and cancel without sending. Windows sends the original file, which may contain metadata.
- On Android Preview 33, choose **Выбрать файл**, then **Галерея** or **Камера**. Review the shot and select **Прикрепить фото**. Orbit prepares a JPEG without EXIF, up to 1600 pixels on the long edge and 2 MiB. Choose **Файл** for the original, including any metadata.
- **Предложить** shares the offered name, size and digest. The receiver has to accept before transfer starts. The 16 MiB limit applies to this direct profile. **Сохранить** is a separate action.

## Connect

1. On either device choose **Создать**. Choose **Чат и звонки** for a conversation or **Общая сеть** to also invite a peer to a point-to-point IP link. You can add the IP link during a conversation.
2. Share the temporary invitation privately. On the other device choose **Принять**, paste the invitation or load its text file, then send the response back. Enter that response on the first device.
3. Compare **all three groups** of the verification code over a channel you already trust. If they differ, cancel. Each person must verify before the two current clients allow text, files, media or network access.
4. An incoming file needs acceptance before transfer. Use **Сохранить** to write the received file to a location you select. A delivery acknowledgement means that the other application received the message. It says nothing about whether a person read it.

Use the default addresses-only profile on a shared LAN. If addresses from the two devices cannot reach each other, both people can select the STUN profile and enter a service they trust. The service learns the requesting address. Invitations and responses contain connection data. Never post them in an issue. There is no automatic relay or guarantee of a path between arbitrary providers.

The **Orbit 2.3** option creates an older invitation. A peer without modern extensions can exchange text after manual verification. A failure to negotiate modern extensions on a modern invitation never unlocks the legacy option.

## Optional IP link

A conversation can stay open while either participant leaves the IP link. First both people must explicitly grant consent. Then each person connects their device. Windows asks to start a separate elevated adapter process. Android asks for VPN permission and shows a foreground notification. Review your current VPN before proceeding. A phone may disconnect its previous VPN when you accept.

Use the **peer's virtual address** for a direct game connection. Services listening on that address may be reachable by your peer. Only approve people you trust. Keep your firewall rules in place. Use **Отключить сеть** to withdraw both grants. Losing the session or a prolonged pause also releases the adapter. Reconnection requires fresh grants.

- Each verified session derives two temporary IPv4 addresses. Each operating system gets one peer route (`/32`), MTU 1280. No default gateway, DNS replacement, subnet advertising or automatic firewall changes.
- The additional capability uses its own versioned messages over the established pair. Both endpoints must advertise support. Grants are per pair. A fresh activation binds packets to both consent tokens.
- Only peer-to-peer IPv4 TCP, UDP and ICMP packets pass the address and size checks. Fragmented packets and source-routing options are rejected. Bounded queues drop packets under congestion. This preview uses the existing reliable transport, so packet loss can delay later game traffic.
- Scope is two devices and direct IP entry. Broadcast game discovery, multicast, multi-peer routing, subnet sharing, exit nodes and always-on connectivity are outside this preview.

## Data and recovery

The panel uses a temporary loopback origin and a single consumer for the active session. The embedded host persists a random device identifier. Direct text history stays in process memory and the visible conversation is reset for a new pairing. The ID is not a permanent identity credential. There is no unattended transfer of a pending conversation to a new pair. After a lost acknowledgement, compare the code again and review the warning about possible duplicates before choosing a manual retry.

During brief outages the message queue can hold 16 texts. A lost session requires a fresh invitation. The optional JSON report under **О соединении** contains an allowlist of roles, modes, durations and counters. It omits invitations, verification codes, identifiers, addresses, text and filenames.

The separate **Локальные чаты** path still handles existing contacts, groups and the PC assistant. There is no silent fallback to it for an unsuccessful direct message. Persistent verified identities, encrypted history and migration of group and assistant sessions require separate compatibility checks.

## Local build

This repository contains the integration only. The private Transport archive, reference clients, generated executables and mobile libraries are excluded. Normal public builds work without them. Never attach a private preview to a public release or upload a workspace build cache.

Windows prerequisites include the Orbit .NET 8 build prerequisites, Python 3, Go 1.26.4 and an authorized local copy of the exact 3.0 source archive. For Windows supply the unmodified [Wintun distribution](https://www.wintun.net/) 0.14.1. For Android supply Android NDK r28c, SDK 34 and the usual Android preview dependencies. The assembly helper checks both input archives against pinned hashes. Only the local temporary build tree receives the private sources. The app exposes bundled notices under **Лицензии компонентов**.

```powershell
./Transport/Build-Core.ps1 -Desktop -Android -Test -Archive $archive -WintunArchive $driver -Ndk $ndk
./Build-Network-Preview.ps1 -Desktop -SkipTransportBuild
./mobile/android/Build-Preview.ps1 -Isolated -WithTransport -CheckState -Sdk $sdk -QrLibrary $qr
```

With the default private paths, `./Build-Network-Preview.ps1 -Desktop -WithTransport` also builds the Windows host. Plain `-Desktop` and plain Android `-Isolated` omit the native modules. The Android Transport option requires an isolated preview.

## Reproduction on a Windows test machine

```powershell
$hostImage = 'artifacts/transport/OrbitTransport.exe'
node tests/transport-ui.cjs
./tests/Check-Transport.ps1
./tests/Check-GameConsole.ps1 -GameDirect
node tests/direct-photo.cjs
python -B tests/transport_pair.py --orbit $hostImage --reference $reference3 --reference23 $reference23
python -B tests/transport_web.py $hostImage --max-file
python -B tests/transport_recovery.py
```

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
