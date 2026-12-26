# Orbit Mobile development notes

For the public Windows and Android builds, use the [Orbit 3.0 guide](orbit-3.md). The following notes describe development builds with isolated profiles and their test history.

## Mobile Preview 35 and Desktop Preview 38

- In the assistant, **Отменить вызов** stops lookup before a call is sent. The attempt has its own ID so an old tap cannot end the next call. The PC rechecks permission before sending an invitation.
- A verified direct call on Windows can move audio to a paired phone. The Direct video slot can show the phone camera or screen. See [Direct calls and attachments](../Transport/README.md#direct-calls-and-attachments) for permissions, microphone behavior and the local package requirements.
- In LAN screen sharing, a late viewer can receive a static image. A rotation with a missing first frame retries the surface on the same projection. An interrupted playback capture can resume independently of the picture. The phone reports a persistent audio failure.
- Run `node tests/mobile-projection.cjs` for the renderer. The disposable fixture in [New-ProjectionFixture.ps1](../tests/New-ProjectionFixture.ps1) exercises the real projection path with injected failures. On an Android 14 emulator the relay recovered a rotated picture and test tone. The second, closed viewer received neither stream. Revoke, return to muted PC and stale stop checks passed. Physical devices, app-specific capture policies and external networks remain field tests.

The Windows assistant opens in a separate window and uses its own profile in `%LOCALAPPDATA%\OrbitMobilePreview`. It can run alongside the stable Orbit launcher. The Android preview uses Android 8.0 or later.

## Desktop Preview 37 with Android Preview 34

Both devices can offer original files without the legacy attachment size ceiling. Select **Выбрать оригинал** and approve a location on the receiver. The preview and camera paths still prepare a small attachment. Android may ask to stage a local copy if the storage provider cannot report the size. It tries to remove or truncate unfinished documents. Check the destination if the provider refuses cleanup.

The [Windows group network](../Transport/README.md#orbit-network-on-windows) and its optional bot settings are currently desktop features. A standalone phone keeps its own one-to-one direct connection and the optional two-device IP link.

## Desktop Preview 36 with Android Preview 33

In the [local direct preview](../Transport/README.md), **Выбрать файл** opens a camera, gallery and original-file chooser. Check the preview and tap **Прикрепить фото**, then **Предложить**. The receiver can decline before the image is sent. The original-file option retains metadata. The camera and gallery options produce a smaller JPEG without EXIF.

When the phone controls a PC, **Открыть на ПК** displays the incoming direct call on that computer. The PC user accepts there. The launcher, widgets, island and Game Mode share the call status. Control access on the phone still requires pairing and permission. Opening a separate direct chat on the phone starts an independent session.

## Desktop Preview 35 with Android Preview 32

The [direct session guide](../Transport/README.md) covers the optional Transport build, consent flow and local tests. Use **Прямая связь** for a new direct session. Use **Локальные чаты** for existing contacts. The assistant still acts through the PC. The direct panel has its own device identity and asks for a fresh verification code. The optional IP link is limited to the two participants.

## Desktop Preview 34 with Android Preview 31

### Camera and delivery

In a chat choose **+ → Камера**. The private preview starts with the rear lens when available. Change lenses, rotate the phone and take a photo. Orbit keeps a local draft until you tap Send. Removing the draft sends nothing. If the device cannot capture stills through this preview, the camera dialog offers the system camera. Incoming photos require acceptance before the recipient can see the image.

A temporary busy reply from a paired PC leaves the same media item in the queue. Automatic retries reuse the original request ID. Accepted photos get up to two quick preview retries for a transient failure. Leaving the conversation invalidates pending previews. Permanent access failures require user action.

### Microphone and pairing

When one assistant supplies the microphone, only that phone can change its mute state remotely. Other phones with call control can still end the call. The Windows host checks the active audio source even when an older assistant omits the revision. Forgetting the PC invalidates pending address saves and clears the preference for incoming calls from that PC.

### Test the assistant

Use a disposable Android 14 emulator named `OrbitPanel28` with two emulated cameras, rendering enabled, host audio disabled, portrait locked at rotation 0 and a 720 × 1280 display at 240 dpi. Use a test image without DocumentsUI for the synthetic picker. The picker belongs only on the emulator. Build in PowerShell with the Android SDK and Java on PATH. Set `$sdk` to the SDK root and `$serial` to the emulator serial.

```powershell
./mobile/android/Build-Preview.ps1 -Sdk $sdk -Isolated -CheckState
./tests/Build-ChatPicker.ps1 -Sdk $sdk -Output "$env:TEMP/OrbitPicker34.apk"
adb -s $serial install -t "$env:TEMP/OrbitPicker34.apk"
adb -s $serial install -g ./dist/Orbit-Mobile-3.0.3-Preview.31.apk
adb -s $serial shell am start -n dev.orbit.launcher.mobile.preview/.MainActivity
```

Run each scenario separately from a fresh pairing screen with an empty preview profile. A snapshot taken after these steps lets you restore the starting state between runs. The Windows fixtures use temporary profiles. `-CheckState` runs the Java state tests against the compiled app classes.

```powershell
./tests/Check-GameMobile.ps1 -Serial $serial -Isolated -PhoneViewer -Speaker -PhoneRestart
./tests/Check-GameMobile.ps1 -Serial $serial -Isolated -PhoneRelay -VirtualCameras -AllowEmulatorProjection
./tests/Check-GameMobile.ps1 -Serial $serial -Isolated -ChatOutbox -ChatFileProvider -AssistantMedia
./tests/Check-GameMobile.ps1 -Serial $serial -Isolated -CheckForget
```

Check for an unchanged mute state after a simulated second phone issues commands, recovery after restarting the audio owner, and screen audio only for the viewer who opened the share. The chat test compares the rendered photo with a two-colour fixture, interrupts a WAV receipt, discards a front-camera draft and checks a portrait JPEG after consent. The final scenario restores the original test window, revokes access and checks that a forgotten PC stays forgotten after process restart.

## Desktop Preview 33 with Android Preview 30

- **Add a phone.** Open local chats on both devices, turn on networking and choose **Мой код** on the first phone. On the other phone use **Добавить** → **Сканировать QR** or select an image of the code. Review the name and compare the four groups of hexadecimal characters with the sender before confirming. Exchange codes in both directions. The original text code works with previous versions. Keep this code private because it contains local connection addresses.
- **Send attachments.** Android now starts work when a message arrives in the queue or a route returns. Two deliveries may run at once. Idle queues have no polling timer. Temporary limits on either platform leave the sender waiting. A declined offer still ends delivery. Removing a pending item withdraws the prompt. A recipient who already received the file keeps their copy.
- **Slow networks.** The Android payload watchdog allows 15 seconds without progress. It also bounds the total time by transfer size, up to 10 minutes per connection. Documents can resume from a saved offset. Inline media restart at byte zero. A title, size or digest mismatch never authorizes a different file.
- **Screen sharing.** After a failed track replacement, Orbit retries the affected track for that viewer. Stopping or hiding the share invalidates the pending retry.

Use the [two-phone test](#two-standalone-android-peers) and the [network integration map](network-integration.md) before introducing a different transport. These previews still use v1.

## Desktop Preview 32 with Android Preview 29

- **Game launch.** While Steam or ImLauncher opens a game, the PC library, quick menu and assistant show its pending state. Repeated taps on that game stay blocked until Orbit recognizes its window or reaches the existing two-minute observation limit. Other tiles become available after the short Windows handoff. The quiet desktop profile follows actual focus.
- **Steam.** Dock pins resolve their installation folder from the local catalog even after restarting Orbit. Launching checks current windows in that folder. If several processes have matching windows, select one yourself. A matching title alone cannot select an unrelated application.
- **ImLauncher.** Leaving Game Mode and returning retains a confirmed pack identity. An exact widget action can resume an existing game. A new launch checks the current catalog again, so a detached server is no longer started from a stale widget.
- **Android.** While a request is awaiting a PC response, other launch tiles show a disabled state. The phone continues reading widgets and permission changes on separate connections. A disabled tap is never queued for later.

Use `./tests/Check-GameConsole.ps1 -IsolatedInput` on its own and then separately with `-Steam` and `-Tray`. The latter creates a private desktop with a second executable in the same folder and checks that Orbit leaves both alone. For Android, run `./tests/Check-GameMobile.ps1 -Isolated -Serial $guest -AdbPort $port -ImLauncher` on a disposable emulator using the setup below. The fixture holds an admitted command, verifies another metric sample arrives, revokes permission, and checks that neither the denied action nor a tap on a disabled tile is replayed. A later command waits past the initial shell handoff before checking for duplicate starts.

See the [network integration map](network-integration.md) for v1 framing, protocol boundaries and migration checks. The protocol under development is not included in this build.

## Desktop Preview 31 with Android Preview 28

### Calls with a group

The Android call panel shows one card per participant in a standalone group and while a paired phone is handling group audio. Tap a card to adjust just that person's volume on the phone from 0 to 200% in steps of 5%. **Без звука** sets it to zero. **Сбросить** returns it to 100%. The phone remembers the level for that contact across calls. **Громкость** opens all levels together.

When you accept an invitation or join an existing group, a lost join message no longer requires another tap. The phone retries after about seven seconds. Windows makes up to three additional attempts. Only missing participants are contacted. A retry does not ring the group again. The initial retry window ends after 40 seconds on Android and 35 seconds on Windows.

### Reproduce the recovery checks

Use disposable profiles. The guest must be an Android 14 AVD named `OrbitPanel28` with both emulated cameras, synthetic audio, rendering enabled, Wi-Fi and virtual data active and portrait orientation locked. Install the isolated APK with permissions granted. Start each Android scenario with an empty Preview profile at the pairing screen. The PowerShell scripts never reset a profile for you.

```powershell
./tests/Check-GameConsole.ps1 -GameChat -IsolatedInput
./tests/Check-GameMobile.ps1 -Serial $guest -AdbPort $port -Isolated -GroupRecovery -VirtualCameras -AllowVirtualNetworkLoss -Screenshots
./tests/Check-GameMobile.ps1 -Serial $guest -AdbPort $port -Isolated -PhoneRelay -VirtualCameras -AllowEmulatorProjection -Screenshots
```

Use the emulator console serial for `$guest` and your isolated ADB server port for `$port`. The standalone test reserves loopback TCP port 45918. It drops the first acknowledged JOIN at each Windows client and blocks reverse JOINs. It then interrupts both virtual networks for at least ten seconds. The two desktop clients must continue exchanging voice packets. After reconnection, both must decode new frames from the phone and preserve its mute state. Leaving on Android must keep the desktop pair connected.

The relay check simulates a lost stop message while the PC call status is unavailable. The audio session must survive, both viewers must lose the ended share, and a delayed stop for the old share must leave a newly confirmed one alone. No personal desktop, camera or microphone is captured.

## Desktop Preview 30 with Android Preview 27

### Open the running app

Click a pinned app or use its tile on the phone. Orbit first looks for a window belonging to that installation. If the app is running without a visible window, Orbit looks for one matching notification icon, including in the hidden icons panel. The AURA button in Game Mode now uses the dock's window history and can reveal the compact tray. **Продолжить** follows the original process even if the app created a new window.

If Windows exposes several matching icons or the app has no usable icon, Orbit skips the click. It can still show a previously visible main window that it recognizes. When the running app cannot be restored, use its own tray menu. Orbit will not start another copy as a fallback. For a cold launch, repeated clicks are suppressed while Windows processes the command and for another 1.8 seconds after it returns.

The assistant shows **Ждём ПК…** during a slow request. A successful response means Windows accepted the launch or Orbit restored the existing window. It does not measure application load time. Removing a shortcut or revoking launch access invalidates a pending request, even if access is granted again. A timeout never sends another launch.

### Calls

* With the call panel open on an authorized phone, the current speaker stays visible when the Windows call window is minimized and the voice overlay is off. The extra speaker sampling stops shortly after the phone stops requesting it.
* In standalone mode, rotating the phone keeps the live camera running. Closing the call sheet with **×** or **Back** stops the camera while keeping voice connected. Reopen the call and confirm the private preview to send video again.

### Verification

Run `./tests/Check-GameConsole.ps1 -IsolatedInput -Tray` on Windows. The test uses a private desktop, a separate WPF process and Windows UI Automation. It checks visible and hidden buttons, duplicate names, focus transitions, window recreation, launch permissions and slow shell responses. It does not click real Explorer icons.

The Android checks used an isolated API 34 emulator, virtual cameras and synthetic audio. Test physical cameras and microphones, actual Explorer icon behavior, installed players and exclusive full-screen games separately.

## Desktop Preview 29 with Android Preview 26

### Ruby glass

On Windows, choose **Настройки → Оформление → Готовые темы → Жидкое стекло**. The dock has a moving red highlight when dock effects are enabled. The menu uses the ruby artwork with the **Атлас** background. A custom photo or a plain glass background keeps its place. The optional **Применить** action also switches Game Mode to ruby glass and sends the matching palette to phones that follow the PC.

To try it only in Game Mode, open **Оформление → Тема и вид → Фон и стекло → Жидкое стекло · Рубин** and save. The backdrop is generated once on a worker and shared while in use. Highlights run on hover, focus and press. Minimize stops them, and Windows reduced motion disables them. Games with missing covers get a local illustration.

Open **Быстрый запуск** with **Ctrl+K** or **L3**. Use **Виджеты**, **Ctrl+I** or **Menu** to show the player, photo, clock and meters. **LT / RT** switch pages. The on-screen keyboard temporarily uses the space taken by the shelf. Returning from chats, queue or meter settings restores the search and selection. Background charts follow the game actually running, even if a different entry is selected.

### Reopen a running application

Select an application in the dock or launcher, or open a player from its music widget. Orbit looks for a live window first. If the matching process is still running in the background, Orbit requests its notification icon's default action through Windows UI Automation. The hidden icons panel may open briefly. Orbit checks the process lifetime again before accepting a new window. A previously visible main window can be restored directly if its handle is still valid. Repeated clicks share an in-flight recovery.

Some programs expose no accessible action, use an unrelated tooltip, or open a context menu. Orbit cannot guarantee restoration in those cases. A recognized live process prevents a second launch. If the tray label is ambiguous, open the icon manually. Standard executable shortcuts and Squirrel shortcuts using an Update.exe processStart argument are supported. Other launcher wrappers can conceal the identity of the actual app.

### Call visibility and checks

Minimizing the desktop call suspends video subscriptions for that viewer. Other people and a paired phone keep their independent choices. Voice stays connected. Returning restores the requested view unless it was paused or permission was revoked.

Run `tests/Check-GameConsole.ps1 -IsolatedInput` separately with each of `-Tray`, `-Boards`, `-DesktopCycle`, `-QuickScreens`, `-GameChat` and `-FrameTiming`. For the board screenshots add `-FixtureCover Assets/Gateway.png`. The tray test uses a real helper process on a private desktop and substitutes the Explorer action, foreground request and cold launch. For a live compatibility check, compare the PID and start time before and after restoring an app from a pinned icon and from overflow. Repeat while switching focus. The timing test uses an offscreen Direct3D scene. It does not measure a specific game's performance.

## Desktop Preview 28 and Android Preview 26

### Fit the launcher to a paired phone

Open the assistant on the phone and turn it once in each direction. On Windows, open **Телефон → Настроить раскладку**. The device selector appears after a paired phone reports its usable area. Choose the phone to see its grid, or **Пример экрана** for a sample. The same choice is available in **Оформление телефона**. The layout is still shared by all phones.

The preview uses Android's integer pixel calculations, including the screen density, system insets and any local scale override. It marks an unmeasured orientation as an example. Switch to PC appearance settings on the phone if you want the desktop size slider to control it. Widgets that the device lacks permission to see are hidden in that preview. The editor keeps separate scroll positions for portrait and landscape. Text metrics, the connection label and example readings are illustrative.

The phone sends dimensions over its existing authenticated connection. No screenshot is transmitted. Windows keeps them in memory for the current host session and clears them when the phone is forgotten. Older clients still work with sample dimensions.

### Controller and call changes

Open the game chat list and press **Y** to type a contact or group name. Use the D-pad and **A** to type, **LB/RB** to switch languages and **X** to erase. **B** closes the keyboard, clears a query, then returns to the console on successive presses. **Ctrl+F** focuses chat search from either the chat list or an open conversation. Reply drafts and keyboard language are separate from search.

An application that recreates its window during play can keep its profile. Resume checks the process identity again before using a new window. Slow controller discovery moves away from the polling path for known controllers. In standalone Android group calls, an individual sender can retry attaching the camera or microphone without stopping capture for everyone.

### Preview checks

Build the Windows preview with `./Build-Network-Preview.ps1 -Desktop` and Android with `./mobile/android/Build-Preview.ps1 -Isolated`. Run `./tests/Check-GameConsole.ps1 -IsolatedInput` and `./tests/Check-GameConsole.ps1 -GameChat -IsolatedInput`. These use test processes, local peers and simulated controller input.

For Android use a fresh, disposable Android 14 AVD at the pairing screen, portrait orientation, automatic rotation off, rendering enabled and the isolated APK installed with `-g`. Each command requires a fresh pairing. Set `$serial` to the emulator's serial. For a dedicated ADB server pass `-AdbPort` and the path to `-Adb`.

- `./tests/Check-GameMobile.ps1 -Serial $serial -PanelSizing -Isolated -Screenshots` compares the WPF and Android grids. Use 480 × 960 at 240 dpi for this compact case. The test scrolls through 36 tiles, changes the final tile remotely and rotates twice before returning to 100% scale.
- `./tests/Check-GameMobile.ps1 -Serial $serial -ImLauncher -Isolated -Screenshots` exercises the assistant on a 720 × 1280 screen. It launches and resumes the same test process and routes pack, join and host actions to the fixture launcher.
- `./tests/Check-GameMobile.ps1 -Serial $serial -PhoneRelay -Isolated -VirtualCameras -AllowEmulatorProjection` exercises the other direction of the call bridge. Use an empty English API 34 AVD named `OrbitPanel28` with both cameras emulated, host audio disabled, rendering enabled and the isolated APK installed with `-g`. This switch accepts the system capture prompt on that test guest. No real desktop or camera is captured. Two Windows recipients verify private preview, camera publication, screen rotation, audio on demand, unsubscribe, rejoin and host revocation. Packet counts indicate routing only. They do not measure intelligibility or frame rate.

## Desktop Preview 27 and Android Preview 25

On Windows, press **Ctrl+F** in Chats to search saved conversations, contact names, groups, messages, file names and captions. Each conversation shows its latest matching message. Press Enter to open the first result, or choose a conversation. Orbit can load older history around a match. Clear the query with Escape. Search runs locally, without sending queries to peers.

Use the paperclip, drag a file or paste an image with **Ctrl+V** in the desktop or game chat. The draft keeps one attachment and its caption. Switch **Фото** to **Файл** for the original bytes, including any embedded metadata. Photo mode creates a JPEG up to 1,600 pixels on the longest side and 2 MiB. Larger or unsupported source files use regular transfer. Each recipient decides separately whether to accept. You can keep typing while Orbit prepares a file. Accepted short audio clips play on request.

In standalone Android calls, declining microphone access lets you stay in the call and listen. Keep the app open in this mode. Tap **Подключить микрофон** to request access, then **Включить микрофон** to speak. A disconnected track stops transmitting. Camera preview stays private until you decide to share.

### Reproducing the checks

Build with `./Build-Network-Preview.ps1 -Desktop` and `./mobile/android/Build-Preview.ps1 -Isolated`. Run `./tests/Check-GameConsole.ps1 -GameChat -IsolatedInput` on Windows for the three-peer call, desktop and game chat, search, separate photo consent and original file checks. The paste tests supply synthetic data directly to the controls. Run `./tests/Check-MobileUpload.ps1` for retries and permission changes. Follow **Two standalone Android peers** below for the live call tests on virtual phones.

## Desktop Preview 26 and Android Preview 24

The assistant saves outgoing chat messages before sending them. Reconnect to the paired PC and open **Chats** to resume after Android stops Orbit. The first successful chat read unlocks the queue. Closing Orbit does not start a background service. An unsent draft still belongs to the current session.

The outgoing strip shows when Orbit is saving a message. After the save finishes, the same request ID, recipient, caption and contents survive an Android process restart. Up to 32 unconfirmed submissions and three attachments can be pending. Tap an item for details. Opening its cancellation dialog pauses scheduled retries for that item. An item held after a permanent failure or older than 24 hours waits for a manual retry. A phone storage error leaves the item in memory for retry while the app stays open.

The Android Keystore protects the queue metadata, including text and file names. Attachments use private, backup-excluded app storage. A large file moves from temporary storage without a second copy. Inline attachments load one at a time. Regular files resume at the offset returned by the PC while the partial upload exists. Photos, inline audio and voice notes restart from the beginning. A receipt means the PC accepted the item. File delivery still requires consent from the recipient.

The queue follows the same pairing across IP changes. Forgetting the PC or receiving a panel with chat disabled clears pending sends. With both new builds, the PC also changes a chat permission ID on reauthorization. Even if the phone was offline for both changes, it drops messages saved under the old permission. Older PCs cannot signal a permission change that happened entirely offline. Existing clients can still use the original protocol.

Windows retains the last 4,096 removed submission IDs, including those evicted automatically. For a group attachment this happens after the last outgoing copy leaves history. The guard survives a PC restart. A very old request can fall outside this window.

### Restart and permission tests

Build the isolated pair with `./Build-Network-Preview.ps1 -Desktop` and `./mobile/android/Build-Preview.ps1 -Isolated`. Run `./tests/Check-MobileUpload.ps1` for the TLS checks, permission changes and history trimming.

On a disposable Android 14 emulator at the pairing screen, install the isolated APK and the test picker described below. Run `./tests/Check-GameMobile.ps1 -Isolated -ChatOutbox -ChatFileProvider -OutboxRestart -Serial emulator-5554` using the emulator's serial. This stops **only the isolated preview package** four times. It checks a file interrupted at 1 MiB, a text with three lost receipts, a revoked chat permission visible to the phone and a revocation followed by reauthorization entirely offline. Both permission tests send a fresh message and check that the old one never retries. The optional synthetic voice check requires the audio-disabled test emulator described below.

## Desktop Preview 25 and Android Preview 23

Use the two isolated builds together for resumable uploads from the assistant. Build them with `./Build-Network-Preview.ps1 -Desktop` and `./mobile/android/Build-Preview.ps1 -Isolated`. Neither changes the production update channel.

### Sending from the phone

Send a file, then type another message in the same chat. Text can reach the recipient before the file. A new draft stays in the composer while the earlier message is awaiting confirmation. Tap the outgoing strip to check progress, retry a failed submission or remove an item that is waiting. Removing a pending item stops future attempts. A copy already accepted by the PC or a recipient stays there.

Orbit keeps one text operation and one attachment operation in flight. Within each conversation, texts keep their order and attachments keep theirs. When a reply is lost, the phone reuses the request ID for two quick retries. After a network failure it can try once more when the paired PC successfully serves a chat read. A failed item stays available for manual retry. A blocked chat does not hold up the corresponding queue in another conversation.

Android Preview 23 held up to 32 unconfirmed submissions in memory, including at most three attachments across drafts and pending sends. These limits apply to queued items, not file size. Android Preview 24 adds durable storage for submitted assistant messages. After acceptance, the PC owns the outbox. The standalone client stores accepted messages in its own local database.

### File recovery and consent

For regular files the assistant sends the SHA-256 digest calculated while preparing the draft. The PC returns the byte offset already written for the same device, conversation, request, name, size, caption and digest. A completed request receives its receipt without another upload. A legacy host asks for the whole file. Photos, voice notes and inline audio still use their existing whole-message protocol.

The PC keeps up to four interrupted uploads for two minutes each. Permission revocation, forgetting the phone or stopping the host invalidates that state. A later retry can start from zero. The recipient still decides whether to accept the completed file. The phone's progress indicator measures bytes written towards the PC, not delivery to the recipient.

### Reproducing the checks

- Run `./tests/Check-MobileUpload.ps1` for two local Windows peers and a TLS client. It covers interrupted uploads, an unread receipt, duplicate writers, changed metadata, corrupt content, expiry, revocation, cleanup and old clients.
- On a fresh disposable Android 14 emulator at the pairing screen, use `./tests/Check-GameMobile.ps1 -Isolated -ChatOutbox -Serial emulator-5554` with its actual serial. The host pauses an 8 MiB file after 1 MiB, waits for a text to reach the second peer, then breaks the upload. The check verifies the resume offset, consent, exact bytes and one copy of each submission. It also drops three text receipts and checks that the next attempt keeps the same ID.
- For an Android test image without DocumentsUI, build the test-only picker with `./tests/Build-ChatPicker.ps1 -Sdk $env:ANDROID_SDK_ROOT -Output "$env:TEMP/Picker.apk"`. Install it only on the disposable emulator with `adb -s emulator-5554 install -t "$env:TEMP/Picker.apk"` and add `-ChatFileProvider` to the outbox test. It serves synthetic images, silence and a deterministic binary file to the isolated preview package.
- For the optional `-SyntheticVoiceDraft` check, use a fresh AVD named `OrbitChatRecovery34` with host audio input and output disabled and the emulator's `-no-audio` flag. Install the isolated APK with `-g`. The test cancels the first recording and sends the second to a test peer. It checks consent and the WAV data. It cannot assess microphone fidelity.
- Compile `ChatSendQueue.java`, `LanDeliveryRetry.java` and their two matching classes in `tests/*Checks.java` together with Java 11 or later. Run `dev.orbit.launcher.mobile.ChatSendQueueChecks` and `dev.orbit.launcher.mobile.LanDeliveryRetryChecks`. Run `node --test tests/android-outbox.cjs` with Node 22.13 or later for the SQLite restart and cancellation checks.

## Desktop Preview 24

The Game Mode footer shows the first available global exit shortcut. Orbit tries **Ctrl+Alt+G**, **Ctrl+Alt+Shift+G** and **Ctrl+Alt+Shift+F11** in that order. If another app already owns all three combinations, switch back to Orbit and choose **Выйти в Windows**. Esc or controller B backs out of open panels first.

When a controller takes time to respond, Orbit drops an outdated confirmation if a phone has answered the call or taken over its microphone. The same check protects AURA playback when the player, track or play state changes. Speaker names and elapsed time can still update during a press.

Build the standalone Windows test EXE with `./Build-Network-Preview.ps1 -Desktop`. The current Android counterpart remains Preview 22. Desktop Preview leaves the Windows taskbar alone. The regular launcher can now recover the taskbar shape at startup if both Orbit and its helper exited unexpectedly. Compact mode stores one 64 KiB snapshot per Windows session under the local Orbit profile. Recovery requires the same shell window, owner process lifetime, window marker and matching Orbit region.

| Windows check | What to verify |
| --- | --- |
| `./tests/Check-GameConsole.ps1 -Taskbar` | Hidden substitute windows and independent processes check normal exit, loss of one or both processes, recovery on relaunch, a changed region, a replacement window, missing marker, damaged snapshot and a live owner. |
| `./tests/Check-GameConsole.ps1 -DesktopCycle -IsolatedInput` | Exercise all exit shortcut conflicts and three console round trips, including exit over an open chat. Closed console windows and phone subscriptions should be released. |
| `./tests/Check-GameConsole.ps1 -GameChat -IsolatedInput` | Three local peers, synthetic voice, file integrity, delayed controller input, a simulated phone handoff and a fixture AURA player. |
| `./tests/Check-GameConsole.ps1 -FrameTiming` | Offscreen D3D11 test with a 60 Hz target. Check for background library rebuilds and a single refresh on return. |

`-IsolatedInput` replaces global key registration and physical controller reads only in the temporary test build. The frame timing check uses this isolation automatically. Hardware focus, real controller input, shell integration and frame times in a running game still need a separate check.

## Desktop Preview 23 and Android Preview 22

Build with `./Build-Network-Preview.ps1 -Desktop` and `./mobile/android/Build-Preview.ps1 -Isolated`. These Windows and Android builds use the existing preview profiles. The Android package name ends in `.preview`. Neither build replaces a production installation.

### Calls after Wi-Fi loss

In standalone mode the clock starts with the first connection. It keeps counting through an interruption. While the call sheet is open, its clock lights up for incoming speech. The group roster identifies each speaker. This meter uses the voice track only. It stops when the sheet closes or the app goes into the background. The independent camera and screen controls still need explicit consent to start sending.

On an ICE restart a browser can report the previous gathering cycle as complete while its new local description has no host candidates. Windows and Android now wait for a usable UDP candidate. The existing peer and address checks still apply. Android retries a missed offer on a bounded schedule. The wait for a new direct call session gives a returning route a chance to work. A group never uses this direct retry. Late rejoin messages require a matching active session.

An assistant with call control and audio permission can show the Windows voice overlay's current speaker in its open call sheet. When audio is on a phone, only the phone carrying it gets the speaker name and volume roster. Close the sheet or disable the Windows voice overlay to stop displaying the name. The assistant uses its existing status requests and can miss brief utterances between polls.

### Checks for these builds

| Check | Expected result |
| --- | --- |
| `node --test (Get-ChildItem tests -Filter '*.cjs').FullName` | ICE restart with an empty first description, late candidates, no-route timeout, independent speech meters, mute, screen audio isolation and cleanup |
| Compile `LanCallRecovery.java` and `tests/LanCallRecoveryChecks.java` together with Java 11 or later, then run `dev.orbit.launcher.mobile.LanCallRecoveryChecks` | Retry spacing, both negotiation roles, stale requests, direct fallback and group isolation |
| `./tests/Check-GameConsole.ps1 -GameChat` | Three Windows peers, permission and call identity checks for the speaker, text and media during a transfer, consent and return from the game console |
| `./tests/Check-GameConsole.ps1 -Steam` | Two fictional Steam libraries, modern and legacy manifests, cover and icon loading, quick search and phone shortcut routing. When a game was moved, the existing directory wins and the newest play time survives. The launch callback is intercepted. |

### Two standalone Android peers

Use PowerShell 7.4 on Windows and two disposable Android 14 AVDs with shared virtual Wi-Fi. The test uses no forwarded chat ports. Use `OrbitDuo5690` and `OrbitDuo5692` as AVD names with console ports 5690 and 5692. Launch with synthetic front and rear cameras, host audio off, portrait at 720 × 1280 and density 240. Enable rendering, turn off automatic rotation and mobile data, and keep Wi-Fi on. Install the isolated APK on both fresh profiles and open the pairing screen. Keep both devices unpaired with a computer.

```powershell
adb connect 127.0.0.1:5691
adb connect 127.0.0.1:5693
foreach ($device in '127.0.0.1:5691','127.0.0.1:5693') {
    adb -s $device install -g ./dist/Orbit-Mobile-3.0.3-Preview.30.apk
    adb -s $device shell am start -n dev.orbit.launcher.mobile.preview/.MainActivity
}
./tests/Check-AndroidPeers.ps1 -AllowVirtualWifiLoss -CheckOutbox -CheckListenOnly
```

For the full attachment test, use test images without a system document picker. Build the fixture once with `./tests/Build-ChatPicker.ps1 -Sdk $env:ANDROID_SDK_ROOT -Output "$env:TEMP/Picker.apk"` and install it on both emulators with `adb -s $device install -t -r "$env:TEMP/Picker.apk"`. Run the following on fresh preview profiles in place of the last command above.

```powershell
./tests/Check-AndroidPeers.ps1 -AllowVirtualWifiLoss -CheckContactQr -CheckMedia -CheckOutbox -CheckListenOnly
```

`-CheckContactQr` reads each disposable profile's QR image through the other phone's picker and checks the fingerprint before confirming. It exercises image decoding. Physical camera focus requires a separate device test. `-CheckMedia` withdraws a photo, declines a second one and checks two colors in the accepted image. It then exchanges an emulated voice message and a silent WAV in opposite directions and verifies the SHA-256 of an exported 8 MiB file. Omit `-CheckContactQr` for text codes. Use `-ChatOnly` to skip the call and its network changes.

The optional `-CheckListenOnly` check revokes microphone permission on the first disposable emulator before the call. It verifies receive-only mode, grants permission again, then checks that enabling the microphone requires an explicit action. Use these switches only with the isolated preview on disposable virtual devices.

On some test images the mobile network remains connected when the mobile data setting reads zero. On the two disposable emulators only, enable airplane mode and then enable Wi-Fi again. Check that Wi-Fi is the only connected network in `adb shell dumpsys connectivity`. On ATD images, set `debug.hwui.drawing_enabled` to `1` before starting the app to enable video frame checks. The outbox check takes the receiver offline, deletes the first queued message, restarts the sender and checks that only the second message arrives.

With a dedicated ADB server, supply its port to each `adb -P` call and pass `-AdbPort` to the script. It checks the AVD names, synthetic cameras and permissions, creates two test contacts, sends a message and places calls in both directions across a process restart. It checks the private camera preview before publishing, interrupts each guest's Wi-Fi in turn, verifies mute and timer continuity, samples the rendered camera area, rotates the viewer and hangs up. It leaves the test contacts in the disposable profiles. Use a fresh pair for a repeat run. UI polling includes Android accessibility delays and cannot measure one-way media latency.

For the assistant check, use a fresh, isolated AVD at the pairing screen and run `./tests/Check-GameMobile.ps1 -Isolated -PhoneViewer -Speaker -Screenshots -Serial emulator-5554` with the actual serial. A simulated speech event enters the Windows call handler. The test verifies the name appears on the linked Android device, disappears on silence, then continues with microphone, screen and camera checks. The integration test does not rate microphone quality. Verify speech clarity, battery use, physical Wi-Fi roaming and interruptions by cellular calls separately.

For a standalone phone calling Windows, use the separate `-DirectPhone -VirtualCameras -AllowEmulatorProjection` scenario below. The AVD console's TCP redirection targets the guest's emulated cellular interface. On a shared Wi-Fi AVD use that interface alone for this check, then restore Wi-Fi before the two-phone test. If the first display surface produces no image, Orbit makes one replacement while a viewer is still requesting frame zero. It reuses the authorized virtual display. In a separate test copy we suppressed the initial image listener. The replacement started delivering frames with the original grant. This injection is absent from both preview binaries.

## Desktop Preview 22

Build with `./Build-Network-Preview.ps1 -Desktop`. The desktop preview keeps the separate `OrbitGamePreview` profile and uses the same phone protocol as Android Preview 21.

Open a title in the library, choose **Профиль**, enable **Меню с геймпада**, then **Сохранить**. Launch the title from Orbit. Release the controls after switching windows. While Orbit recognizes the foreground game, hold **View + Menu** together on one XInput controller for one second to bring the console back. Release both, then press **Menu** to resume. Windows still decides which window receives focus. The game also receives those buttons, so leave this shortcut off for titles that use the same combination. It is off by default, including for previously saved profiles. Steam entries without a known install directory cannot enable it.

In the main library **LT** and **RT** cycle through Steam, apps and ImLauncher. Orbit remembers a selection for each tab until the console closes. The D-pad moves through the launch profile, **A** activates a control and **B** cancels. Using a keyboard or clicking returns to mouse and keyboard hints.

When a game or application has no cover, Orbit draws a planet using the current palette. The matte background and Windows high contrast keep a simple gradient. The drawing is shared across titles and has no animation timer.

Run `./tests/Check-GameConsole.ps1` for input sequences and tab switching, `-Boards` for layout captures and `-FrameTiming` for the controller shortcut in a hidden D3D11 session. The last test uses a real child window with simulated foreground transitions and controller reports. Verify foreground activation and input conflicts separately with a physical controller and a borderless game.

## Desktop and Android Preview 21

Build with `./mobile/android/Build-Preview.ps1 -Isolated` and `./Build-Network-Preview.ps1 -Desktop`. The Windows preview uses the existing `OrbitGamePreview` profile. Production builds use a separate package and profile. The desktop update keeps the same mobile protocol.

### Returning to a game

The desktop keeps the selected game profile during the short interval between a bootstrap process and the main window. Switching to another app releases that profile and cancels automatic return until the game regains focus. The controller, menu and in-game island use the same motion preference. The animation timer stops after the last transition or on minimize.

Run these checks individually from PowerShell on Windows x64 after building the preview.

| Command | What it exercises |
| --- | --- |
| `./tests/Check-GameConsole.ps1` | Temporary child windows, a two-process game handoff, automatic return guards and restoring desktop timers |
| `./tests/Check-GameConsole.ps1 -Sampling` | Three sets of four monitors, concurrent subscribers, separate intervals, adapter polling and GPU aggregation. Requires Windows CPU and GPU performance counters. |
| `./tests/Check-GameConsole.ps1 -FrameTiming` | Offscreen D3D11 scene, opening the island, refreshing a hidden catalog, returning to the menu and interrupting the entrance. Requires Visual C++ x64, Windows SDK and hardware D3D11. |

The timing run writes `frames.json` and `frame-summary.txt` under the temporary path it prints. Input delay measures time from posting work to its execution on the WPF dispatcher. It excludes physical input, monitor scanout and the initial cost of building the window. The hidden test windows use generated data. The separate 180-frame GPU check runs after the timing passes.

The call controls skip unchanged text on network heartbeats in both phone modes. During a standalone screen share, rotating the phone while a viewer was unsubscribed could send one landscape frame on return to a portrait screen. Orbit now drops the cached JPEG on resize and when a newer image arrives while nobody is watching. An unchanged, static screen can still resume without waiting for motion.

### Direct Windows and Android call

Use a disposable Android 14 emulator in English with a fresh **Orbit Preview** profile on the pairing screen. Start in portrait with auto-rotate off, rendering enabled and microphone permission granted. Use synthetic input and no personal content. The following test grants Android screen capture **inside the emulator**, toggles local networking and creates a test contact. It requires a free loopback TCP port 45918.

```powershell
./tests/Check-GameMobile.ps1 -Serial emulator-5554 -Isolated -DirectPhone -AllowEmulatorProjection -Screenshots
```

Replace the serial with the test emulator's serial. The Windows peer uses a generated canvas and audio with local playback muted. The test exchanges local contact codes without pairing the phone, initiates a direct call from Android and checks both directions of the screen share. The emulator's temporary port mapping is removed at the end. Discard its test profile after the run.

| Action | Expected result |
| --- | --- |
| Open the Windows stream on Android, then hide it | The image reaches Android. Both Windows sender tracks detach on hide. |
| Start Android screen sharing with sound | Windows shows a silent thumbnail. Screen audio packets arrive only when the viewer expands the stream. |
| Rotate during playback, collapse, hide and rotate back | The Windows video changes shape. After in-flight frames drain, decoded frames and screen audio packets stop increasing. |
| Reopen the preview | The first frame is already portrait and playback stays silent until expanded. |
| End the share | Voice remains connected until the caller hangs up. |

Add `-VirtualCameras` with camera permission granted and both cameras set to `emulated` on an AOSP test emulator. The test checks the private front camera preview, cancels, reopens and switches to the rear camera. Windows must decode zero camera frames before confirmation, receive video afterward and stay connected after the camera stops.

On Android 14 ATD, Windows decoded 15 frames by the time the subscription stopped, 15 after the hidden rotation and 16 on return. The first resumed frame measured 720 × 1280. The screen audio counter went from zero in the preview to 97 packets while expanded and stopped increasing after collapse and drain. These are counts from one local run with virtual devices. Real speaker volume, microphone quality and physical Wi-Fi behavior still require device testing.

## Desktop and Android Preview 20

The Preview 20 pair is available at commit `87bbe83f`. Build the test clients using `./Build-Network-Preview.ps1 -Desktop` and `./mobile/android/Build-Preview.ps1 -Isolated`. The latter creates a debug-signed APK with the launcher label **Orbit Preview**, package `dev.orbit.launcher.mobile.preview`, its own providers and local identity. It skips release update checks. Install it alongside Orbit Mobile and pair it separately. The Windows preview uses the existing `%LOCALAPPDATA%\OrbitGamePreview` profile. A previous desktop preview may already have contacts there.

1. Start a call on the Windows preview. In its phone settings, enable call control and audio for the paired test phone. Enable video separately to try viewing a screen.
2. Move the call audio to the phone. The new input starts muted. Try both microphone controls and return audio to the PC. A delayed unmute from an earlier input must leave the new one muted, even after switching back to the same PC. Both peers need Preview 20 for the mobile input check. Older phones still send commands without an input revision.
3. If the call status service drops while the audio link works, the phone keeps the call title and shows the local microphone state. You can stop phone audio locally. The app suspends camera, screen capture and viewing, checks the connection again and offers a manual retry. Reopen video explicitly after recovery.
4. If the audio link itself fails to recover, the PC keeps the call with a muted input. Move audio to the phone again once it reconnects. A temporary outage does not grant capture permission.

Run `./tests/Check-GameMobile.ps1 -Serial emulator-5554 -PhoneViewer -Screenshots -Isolated` with the actual disposable emulator serial. The test pauses only the call status responses, keeping the WebRTC and media control links alive. The separate JavaScript test exercises ICE state transitions with a simulated clock.

For abrupt loss of the device, run `./tests/Check-GameMobile.ps1 -Serial emulator-5554 -PhoneViewer -Isolated -PhoneRestart` from the pairing screen. This stops **Orbit Preview** in the emulator while its microphone is live and opens it again without clearing the pairing. It verifies a muted return to the PC, both remaining participants, fresh audio negotiation with the same device, and no camera or viewer on rejoin.

On the Android 14 test image, Orbit Mobile 3.0.2 and Preview 20 installed under different Android user IDs. The viewer test detected frames from a synthetic screen and a camera, then verified that video stayed closed after a control outage until the user chose a stream. The minimum inbound audio packet count rose from 858 to 3900. The independent restart run went from 869 to 2479 packets. Those counts describe the Windows WebRTC peers in local test calls. They do not measure microphone quality or network latency.

Use `-Isolated -ImLauncher -Screenshots` for the separate remote panel scenario. Preview 20 restored the same fixture window after rotation, recovered from a host restart, respected launch permissions, and sent pack, join and host actions to the test catalog. The test removes a catalog entry and revokes the paired device at the end.

## Connect

### Standalone delivery checks in 3.0.2

Two disposable Android 14 emulators exchanged contact codes on the same virtual Wi-Fi. With the receiver stopped, the sender queued three numbered messages. Two seconds later the test reopened the receiver. On 3.0.1 all three were first visible at 14.48 s. After installing 3.0.2 over the same two profiles, all three were visible at the first UI check at 3.58 s. Both sides retained their previous conversation and the three new messages appeared once each in order. These timings include opening the conversation and polling its UI.

In another run the sender lost virtual Wi-Fi, queued three more messages, then reconnected. All three appeared in order by 8.15 s after re-enabling Wi-Fi. The same two clients also completed a direct call, selected the rear simulated camera in the private preview and displayed its frames on the other client. Physical networks, lenses and microphone quality need separate checks.

The Java test in `tests/LanDeliveryRetryChecks.java` covers the retry schedule, disposal of stale waits and a peer's rate limit across route changes. Compile it alongside `mobile/android/src/dev/orbit/launcher/mobile/LanDeliveryRetry.java` and run `dev.orbit.launcher.mobile.LanDeliveryRetryChecks`.

### Pair an assistant

In the Windows game console starting with Preview 8, select the phone icon or press **Ctrl+P**. The console opens the landscape layout first. Pick a Steam game or Windows app in the library and choose **Добавить на пульт** to place it on both layouts without moving existing tiles. This publishes the shortcut to devices paired with this profile. Launch permission remains a separate choice for each device. Press **Esc** or **B** to return to the library.

The standalone game preview stores its pairing in `%LOCALAPPDATA%\OrbitGamePreview`. Pair it separately from the assistant-only preview. Enable the phone listener on only one Windows profile at a time for the same address.

1. Install and open the latest Orbit Mobile preview APK. In the Windows Orbit launcher, choose **Телефон** in the footer. The standalone Windows preview opens these settings directly. Choose the address the phone can reach over Wi‑Fi or VPN, then click **Включить и привязать**.
2. Open **Выбрать плитки** and select the shortcuts to publish. Use **Настроить раскладку** to arrange the portrait and landscape boards separately, resize tiles, and add widgets. Drag tiles on the large phone preview to reorder them. The mint marker shows where the tile will be inserted. Click a preview tile to jump to its row. Later tiles fill gaps left by wider widgets when they fit.
3. In Preview 29, choose **Сканировать QR** in Orbit Mobile and point the camera at the Windows invitation. You can also use **Выбрать изображение** to scan a saved picture, or paste the invitation and tap **Подключиться**. The invitation expires after two minutes. Choose **Привязать телефон** on Windows to create another.
4. Compare the six digits on the two screens. On Windows, choose whether this device can launch apps and view PC information, then click **Подтвердить**.
5. The phone receives the panel with the approval. Rotate it sideways for the full-screen layout. Tap a tile to launch or reopen that app on Windows. With Preview 33 on both devices, edits and permission changes appear while the panel is open. An older Windows preview still accepts **⋯ → Обновить панель**.

If the desktop address changes, Preview 30 follows the selected Windows network adapter. With Orbit Mobile open, a paired phone can find that PC again on the same local network. Orbit verifies the saved PC identity and the device's access before saving the new address. Discovery uses UDP port 32721 and the assistant connection uses TCP port 32720. If your Wi-Fi or VPN blocks local discovery, use **⋯ → Изменить адрес ПК** on the phone.

Use the device list on Windows to change launch permission or revoke the pairing with **Отвязать**. **Отключить** stops the listener and preserves the list. An app launched earlier stays open on Windows.

The panel supports CPU, GPU, memory, disks, network, the current AURA track, and Orbit call status. The phone polls visible orientation widgets while it is in the foreground. PC information and app launch are separate permissions. On Windows, **Открыть чаты на ПК** opens the local chat profile used by the assistant. Set up contacts and enable the local chat network there as needed.

### Resume a game from the phone

Use **Game Mode Preview 9** on Windows with **Orbit Mobile Preview 34** on Android. Open the console, add the game or app to the remote, and grant launch permission to the phone. Start it from the console or the remote. A short **Запуск…** label marks the handoff. Once Orbit identifies the game window, tap **Продолжить** to bring it back. The two orientations use their own layout and share this status.

The PC sends a shortcut ID for a matching published tile. The update contains no executable path or icon data. The phone disables launching when it detects a lost connection and refreshes the board after reconnecting. A delayed resume request for a game that has already closed cannot start a new process. Older previews still support regular app tiles.

To repeat the integration check, install the APK on a disposable Android 14 emulator in portrait mode with automatic rotation off. Leave the pairing form open. On the Windows host, run `./tests/Check-GameMobile.ps1 -Serial emulator-5554` with the actual emulator serial. The script accepts optional `-Adb` and `-AdbPort`. It checks the comparison code, uses a temporary loopback-only host and an invisible Windows test window, restores the orientation, and revokes the test pairing. The test substitutes non-activating window restoration so it does not take focus from other Windows programs.

### Desktop session continuity

Use `Orbit-Mobile-Preview.36.apk` with `Orbit-3.0-Desktop-Preview.17-x64.exe` for independent video selection on the phone. Start the EXE and use **Игры** or **Ctrl+Alt+F9**. The desktop and console share the Game Preview profile and its paired devices. Close any older standalone Game Preview before opening Desktop Preview. The separate Windows assistant profile and the stable launcher keep their own devices and settings.

Leaving the console keeps the phone connection and chat identity. A published tile can resume a recognized game from the desktop while the original window and launch permission remain valid. A delayed resume request cannot relaunch a closed game. Use **Завершить Orbit 3.0** in the tray to close the shared session.

Select **Рубин**, **Аметист** or **Обсидиан** under **Настройки → Оформление** in the desktop menu. Press **Применить** below the presets to use that theme in the console and on the remote. Choose **С компьютера** on Android to follow the PC palette. Applying the theme once preserves wallpaper, shade, opacity, scale and per-theme console adjustments. You can continue editing each surface independently.

### Game island

Starting with Desktop Preview 16, open **Оформление → Палитра → Акцент** to choose a theme color, the current game cover, the current background (**Из фона**) or a custom color. The background option samples the image that the console has already loaded. A matte or neutral background falls back to the theme. Each of the six previews reflects its own palette, including unsaved edits. Use **Отмена** to revert the draft or **Сохранить** to keep it. The mobile app keeps its own appearance unless you choose to sync it.

Starting with Desktop Preview 15, use **Ctrl+Alt+F8** while the game library or a game window recognized by Orbit is in front. If that shortcut is taken, check the library footer for **Ctrl+Alt+Shift+F8**. Under **Оформление → Остров**, choose top, bottom or off, preview the position and save a timeout of 5, 10 or 20 seconds, or select manual dismissal. Switching to another application closes the island. Start testing in a borderless window. Exclusive fullscreen has not been verified.

The island shows unread chats, a clock, calls and AURA playback. The microphone and player buttons keep the game in focus. Opening the library, chat or full call window switches to that window. Tap the end button twice within three seconds to leave an active call. While the island is visible, use **Ctrl+Alt+F5** to switch between an active call and music, **Ctrl+Alt+F6** for play or pause on the music page and **Ctrl+Alt+F7** for the call microphone. These shortcuts are temporary and depend on availability. When the library itself has focus, use the D-pad and A/B or the arrow keys, Enter and Escape.

### In-game conversations

Starting with Desktop Preview 14, press **Ctrl+T** in the game library. Open a personal or group thread. **Enter** sends and **Shift+Enter** inserts a line break. Suggested replies fill the composer for review. Drafts are separate for each conversation while the library stays open. Use the arrow in the header to open the full chat for sending attachments and reading older history.

Press **Y** for the on-screen keyboard. Navigate with the D-pad and select with **A**. **LB/RB** switch languages, **X** deletes a character, and **B** dismisses the keyboard. With the keyboard closed, **LB/RB** page through messages.

Accept or decline each photo, voice message or supported audio file separately. Select play to listen. Leaving the thread stops playback. A live call continues when you return to Windows. Opening the call panel lets you answer, mute or leave the call. A paired phone still needs call permission. A command for a previous call cannot end the current one.

### ImLauncher on the remote

Use Windows Game Mode Preview 12 and Android Preview 35. In the **ImLauncher** library, select a pack, a linked server to join, or a local server to start. Press **Ctrl+P** and choose **Добавить на пульт** to publish that action on both boards. **Выбрать плитки** also offers **Сборки**, **Вход**, and **Свои серверы** filters. Each action has its own icon and caption, even when the names match. Older clients can display the action as part of the shortcut title.

Grant launch permission to the paired device. The phone submits an opaque shortcut ID. Windows checks permissions again after reading the current ImLauncher catalog, then resolves the exact action and object ID locally. A missing target produces an error. **Продолжить** is available only for the matching tracked game while its window can be restored.

Run `./tests/Check-GameMobile.ps1 -Serial emulator-5554 -ImLauncher` using the emulator setup above and your actual serial. A temporary Windows executable records all three requests using fictional entries with the same title. The check removes the test server and verifies that the phone shows an error. A real game server and physical device still need a separate play test.

## Appearance

**Рубин**, **Аметист**, and **Обсидиан** apply the console's red, violet, and neutral dark colors to the remote. Choose a palette in **Оформление телефона** on the PC or in **Оформление → Телефон** on Android, then adjust the background, surface and accent independently. Changing palettes keeps the wallpaper, dimming, opacity and scale. On paired phones select **С компьютера** to use the PC's version.

On Windows, open **Оформление телефона** to set a wallpaper, background and panel colors, the button accent, panel opacity, wallpaper shading, and interface size. Preview the actual layout in portrait and landscape before saving. A connected phone following the PC picks up these changes on its next check-in. The wallpaper is downloaded separately after pairing and requested again when the picture changes.

On Android, open **⋯ → Оформление** or the gear on the pairing screen. Use **Телефон** for local choices and **С компьютера** to follow the paired PC. The same editor is available from the standalone chat settings. A local wallpaper stays on the phone and also appears in local chats.

## PC music remote

Enable **Управлять музыкой на ПК** for the paired phone in the Windows phone settings. Refresh the phone panel and open **Музыка на ПК**. The remote follows the active player until you pick a specific source. It shows the current title, cover when available, playback progress, and the controls that player supports. You can play, pause, skip, and seek. AURA also exposes its favorite button. Playback stays on the PC.

The phone requests music status while the remote is open. The PC shares music metadata and accepts controls only from devices with the music permission.

## Chats through the PC

In the Windows phone settings, enable **Разрешить чтение, отправку и удаление в чатах** for the paired phone. Refresh the panel and open **Чаты** on Android. Personal and joined group chats use the same local Windows profile, including your contact nicknames. Open a conversation to read the recent text, and use **Показать ранние сообщения** to load earlier pages. Viewed text updates the unread indicators on both devices. Hold a message or an attachment card and choose **Удалить у себя**. In the assistant, this edits the history on the paired PC. In local mode, it edits the history on the phone.

Text is stored in the Windows outbox before the phone receives confirmation. The PC delivers it when its chat network is available. If the phone loses its connection before confirmation, submit the unchanged draft again to retry the same message. Android drafts are kept during the current app session.

Use **+** in a chat to choose the camera or gallery. Preview the photo or add a caption before sending. The preview sends one JPEG at a time, up to 2 MB with a longest side of 1600 pixels. Orbit converts the image without carrying over the original camera metadata. The recipient accepts the offer before their PC receives the image. An authorized assistant can accept or decline that offer and open the received photo in the chat. The Windows chat can show these photos too.

Starting with Preview 22 on both devices, the assistant can also record a voice message with the phone's microphone or attach an MP3, M4A, or WAV file up to 8 MB from **+ → Аудиофайл**. Listen to the draft, then send it with an optional caption. The paired PC keeps the attachment in its conversation and offers it to recipients under the PC's identity. They choose whether to receive it. For incoming audio, the assistant can accept or decline on behalf of the PC and play an accepted attachment directly in the chat. The Windows chat permission covers these actions. Revoking it also closes the assistant's access to the audio.

### Files in mobile chats

Preview 25 adds **+ → Файл** in the assistant and standalone chat modes. Choose a file from Android's document picker, add an optional caption, and send the draft. The receiver can accept or decline before the transfer starts. Once a file has arrived, use **Сохранить…** to pick an export location. [Android document picker](https://developer.android.com/training/data-storage/shared/documents-files)

The assistant sends and receives using the paired Windows PC's chat profile. Standalone transfers use the phone's own profile and resume interrupted uploads from the portion already written by the receiver. Preview 26 on both devices removes the fixed file-size limits. The sender and receiver need space to stage or save a copy. The Windows assistant streams approved files to the chosen Android document and resumes an interrupted download from the bytes already saved. Older Orbit versions still apply their original limits.

### Paste from the Android clipboard

Preview 26 adds **+ → Вставить из буфера** and **Ctrl+V** in both chat modes. Text is pasted at the cursor. A file copied as an Android attachment is staged beside the current caption. Images show a photo preview, supported MP3, M4A, and WAV files use the audio player, and other files use the regular file card. Paste one attachment at a time. If a draft already contains an attachment, remove it or send it before pasting another. Tap **Отправить** to offer the attachment to the recipient, who can accept or decline it. [Android clipboard formats](https://developer.android.com/develop/ui/views/touch-and-input/copy-paste)

## Call controls

Android Preview 32 keeps the microphone and hang-up buttons in the bottom row in both call modes. In portrait, video sits above the other controls. In landscape on wider screens, Orbit puts video and those controls side by side. Rotating the phone rearranges the open call window.

Enable **Управлять звонками и микрофоном ПК** for the paired phone in Windows settings. This permission is separate from chats. Tap the phone button on the remote or in a chat. From an open conversation you can start a personal or group call. If there is already a call, the panel shows its state and offers answer, decline, mute and hang up where applicable. Control actions target the displayed call, so a delayed tap from an old call cannot affect a new one.

With Preview 24 on both devices, open **⋯ → Звонки с ПК в фоне** in assistant mode and grant Android notification access. While Orbit is minimized, it keeps one waiting connection to the paired PC. The PC sends new invitations as they arrive. Use **Ответить** to open the assistant and answer on the PC, or **Отклонить** to refuse a pending invitation. To move the call audio to the phone after answering, open **Звук на телефоне**. Choose **Отключить** in the ongoing notification to stop waiting for calls. Revoking call permissions on Windows also stops the phone from receiving these notifications.

Enable **Переносить звук звонка на телефон** for that device to use the phone during an established call. Open the call panel, tap **Звук на телефоне**, and grant Android microphone access. Orbit moves the conversation audio to the phone and starts with its microphone muted. Use **Включить микрофон** to speak. The PC relays the audio to the existing call participants. On Android, open **Громкость** after moving the sound. Each slider adjusts one voice from 0% to 200% for this phone, with 100% as the default. Levels are saved by contact on this phone. Windows keeps its own levels, accessible from the speaker button on each participant. Both outputs limit voice peaks.

Starting in Android Preview 31, you can tap **Свернуть Orbit** to keep using the phone's microphone and speaker while another app is open. If Android asks for permission, allow notifications to access the ongoing call card. Tap the card to reopen the call controls, or tap **Вернуть звук на ПК** to move the audio back during the same call. Orbit turns off the phone camera and pauses incoming video when you switch apps. You can turn them on again in the call. Screen sharing continues under its own Android controls.

Tap **Звук на ПК** in the mobile call panel to return audio to Windows. Orbit also returns audio when the phone loses its connection or its audio permission. The PC microphone stays muted until someone re-enables it.

### Choose a participant's screen or camera

On the PC, enable **Камера телефона и видео звонка** for the paired phone before moving sound to it. On Android, **Включить камеру** asks for camera access and sends the front camera through the PC. You can watch someone else's video with your own camera off.

In Mobile Preview 36 with Desktop Preview 17, **Видео · 2** means two feeds are available. Tap the button to choose a screen or camera by name. With several feeds available, tap the label in the top left of the picture to switch. **Развернуть** gives the video more space and keeps the microphone and hang-up controls visible. Tap **Свернуть** to return to the panel. This choice is local to the phone. On an older PC that does not send a source list, **Видео участников** follows the screen selected on Windows or an available camera.

**Скрыть видео** stops the incoming picture and its shared audio. A camera never adds the sound of another person's screen. When the selected feed ends, choose another to resume viewing. Closing the panel stops incoming video and the phone camera while keeping voice on the phone. Returning sound to Windows also stops mobile video.

## Share the phone screen

Enable **Разрешить показ экрана телефона** along with call audio and video in the paired device settings on the PC. Move the call audio to the phone and tap **Показать экран**. Select the app or display to share in Android’s permission dialog. Orbit relays the captured screen through the PC to the other callers. Picture and microphone controls remain separate.

Sharing continues while you switch apps. Stop it from Orbit on either device, from Android’s system capture control, or from the ongoing Orbit notification when notifications are available. Each new screen share opens the Android consent dialog. The preview captures at up to 1280 pixels on the long side and targets up to 30 FPS, depending on the device and network.

### Device audio during screen sharing

Starting with Preview 27, Android 10 or later can share eligible app and game audio. Choose **Экран со звуком** for the whole display or **Без звука** for a silent share. Android asks for permission each time. The call microphone remains separate. Orbit excludes its own playback and follows each source app's capture policy. Preview 27 on Windows also relays device audio from the paired assistant. Recipients hear the demonstration while their viewer is open. Hiding the share unsubscribes that recipient and leaves the voice call active. Playback starts with a short fade at a lower level. [Android playback capture](https://developer.android.com/media/platform/av-capture)

With Preview 28 on both the phone and paired PC, the PC requests one upstream screen feed only while at least one recipient subscribes. A preview requests picture only. An open viewer also requests device audio if it was included in the Android share. When the last recipient hides the share, the phone releases the audio capture and pauses encoding the picture. The approved Android share stays available for viewers to reopen. The voice call and its microphone controls stay active.

The launcher footer and paired-device list show whether the phone has checked in. Orbit Mobile checks in while the assistant is open.

## Standalone local chats

Choose **Локальные чаты** on the first screen or from the remote’s menu. Turn on **Локальная сеть** in the standalone settings. Use **Мой код** to share this phone’s contact code and **Добавить** to paste the other device’s code. For a Windows contact, use the code from Orbit’s Windows chat window. Each side needs to add the other before delivery.

The phone has its own persistent identity, contacts, and conversation history. It connects directly to the other device over local Wi‑Fi or a compatible VPN. Text waits in the phone’s outbox when a peer is unavailable. Reopen local mode to resume delivery. The chat menu lets you set a nickname, block a contact, or remove them.

Standalone mode supports personal and group text chats. Choose **Группа** to select two to seven contacts. Invitations are stored on the phone and retried when the recipients return. Open a received invitation and choose **Принять** or **Отклонить**. Messages are sent directly to each group member. Add each participant’s code on both devices so that they can exchange group messages. Messages stay queued for unavailable members, and the chat reports when some recipients declined or could not be included.

Use **+** in a personal or group chat to take a picture or choose one from the gallery. Add a caption if you like. Orbit keeps the photo in the phone’s local queue and sends the image directly after the recipient accepts the offer. Each group member can accept or decline separately. Reopen local chat mode to continue processing the queue. Open a received or outgoing photo using **Посмотреть**. Accepted photos open visibly in the chat. Tap the image to enlarge it. Images are JPEGs up to 2 MB, with the longest side limited to 1600 pixels.

Tap the microphone to record a voice message. Tap the square to stop, then listen to the draft, add a caption, or send it. Recordings last up to 60 seconds. The recipient can accept or decline before the audio is sent. Completed clips can be played from the conversation.

For Windows contacts, use a Windows preview that supports photo and voice attachments. Both devices need each other’s contact codes, as with text messages. Voice messages were tested between Windows and Android in both directions and between two Android emulators.

### Audio files in standalone chats

In Orbit Mobile Preview 21, tap **+ → Аудиофайл** and choose an MP3, M4A, or WAV file up to 8 MB. Add a caption if you want and send the draft. The receiver can accept or decline before any audio data is transferred. Use the play and stop buttons inside the message after receiving it. In the Windows preview, attach the same formats with the normal file picker. An incoming file opens the save dialog when accepted and can play from the message once the transfer finishes. The Preview 21 transfer check used a synthetic WAV and a Windows client. It verified consent before transfer, refusal, identical bytes in the reverse direction, and playback completion on both Windows and the Android 14 emulator.

### Direct personal and group calls

Open a personal conversation or joined group in **Локальные чаты** and tap the phone button. In a group Orbit looks for an existing call before inviting members to a new one. Participants accept the call through Orbit and need each other’s contact codes for direct media links.

Orbit Mobile asks for microphone access when you start or join the call. The call panel shows connected participants and includes microphone, camera, and individual volume controls. Tap **Смотреть показ** to choose a participant’s shared screen. The share’s sound plays while it is open. **Скрыть показ** unsubscribes with compatible Orbit clients.

To share the phone screen, use **Показать экран** and confirm the Android capture prompt. The preview sends the image from the phone screen. The microphone remains a separate control. Android’s screen-share service keeps an approved capture running while switching apps. An established voice call can continue while another app is open. Tap **Свернуть Orbit** to minimize the app and allow call notifications if prompted. The notification can return to the call or hang up. Orbit pauses the phone camera when leaving the call screen for another app. Opening Orbit again lets you resume camera use. The foreground call service starts from the active call window after you grant microphone access. [Android microphone service requirements](https://developer.android.com/develop/background-work/services/fgs/service-types#microphone)

### Incoming local calls while minimized

In Android Preview 23, open **Локальные чаты → Настройки** and turn on **Входящие звонки в фоне**. Allow Orbit notifications. The ongoing **Orbit · Локальные звонки** notification shows that the local receiver is available. Choose **Отключить** there or use the switch to stop waiting for new calls in the background.

An incoming call from a saved contact can display **Ответить** and **Отклонить** while another app is open. Answering returns to Orbit and starts the usual microphone permission and connection flow. Declining closes that invitation without opening Orbit. The background setting is off on a fresh install and applies while local chat mode and its network are enabled. Closing the task ends its background session. Reopening local chats restores the saved setting. [Android foreground service types](https://developer.android.com/develop/background-work/services/fgs/service-types#special-use)

The upgrade test preserved a previously queued personal message and personal history. One Android emulator and two Windows peers verified group creation in both directions, delivery after joining, and the partial receipt when a member declined.

The remote menu’s **Анимации пульта** switch controls the entrance transition and tile press feedback. Android’s system animation setting takes precedence.

## Build

- Windows with the .NET 8 SDK. Run `./Build-Network-Preview.ps1 -Mobile` for the standalone Windows test EXE. For an existing development build, pass `--mobile-preview`.
- Android on Windows with a JDK, Android SDK Platform 34 or later and Android Build Tools installed. Run `./mobile/android/Build-Preview.ps1` for the debug-signed test APK. Android builds use ZXing Core 3.5.4 from Maven Central. For an offline build, supply its verified JAR with `-QrLibrary`. The app scans locally on the phone.

## Verification

For the Android viewer test, open the pairing screen in a disposable Android 14 emulator with rendering enabled, microphone and notification permissions granted, portrait orientation and automatic rotation off. Use synthetic input only. Run `./tests/Check-GameMobile.ps1 -Serial emulator-5554 -PhoneViewer -Screenshots` with the actual emulator serial. The optional `-Adb` and `-AdbPort` arguments select the Android tools and local test server.

The test uses three Windows call clients, an Android assistant and synthetic media. It compares the pairing digits, checks screen audio routing, checks the rendered colors of both feeds in landscape and tests loss of a source, rejection of a stale choice, hiding video and revoking video access during voice chat. Hardware tests with separate PCs, physical phones and live microphones remain open.

Preview 33 paired the Android 14 emulator with Windows, switched between both orientations, and received layout and launch-permission updates without a manual refresh. The Windows host retained the published icons during layout changes. The Windows test app recorded a real launch from the updated landscape tile. The board closed its update connection on minimization, resumed on return, and removed the launch tiles when Windows revoked the pairing.

Preview 32 exercised an active assistant video call between the Android 14 emulator and two Windows call clients. The check compared the visible video and control positions in portrait and landscape, then returned to portrait and ended the call from the fixed action row. The same audio connection stayed active during both rotations. A standalone call between the emulator and a Windows client also stayed connected through rotation in both directions. The direct video, secondary controls and fixed action row remained visible.

Preview 31 used an Android 14 emulator and two Windows call clients with synthetic input. The assistant held the same audio connection while the phone was minimized, stopped camera video, reopened the controls from the Android notification, and returned sound to Windows within the same call. Ending the call from the other Windows client removed the ongoing Android notification and released the phone audio route.

The direct-call test used the Android 14 emulator and a Windows WebView2 peer with synthetic media. Both clients initiated and answered a call. Windows received Android mute state and decoded a phone camera frame. The receiving peer decoded the phone demonstration, stopped receiving new frames after unsubscribing, and received frames again after subscribing. Ending the call from either side closed the other client's call. The group checks connected an Android 14 emulator and two Windows peers over WebRTC. When one Windows peer left, the other Windows peer and Android stayed connected. The Windows peer then returned to the original session. This worked in the final Preview 20 APK even when the test withheld its first join signal to Android. Android also left and rejoined while the two Windows peers stayed in the call. A separate check adjusted two participant levels independently on Android. The background check kept the Android–Windows voice connection while Orbit was minimized and verified that returning to it preserved the call. Preview 23 used two Android 14 emulators to verify a direct incoming call with the recipient in another app. A test notification listener invoked the real Android notification actions. Declining closed the caller's invitation, answering connected both clients, and the ongoing notification's stop action disabled background reception.

Two Android 14 emulators on a shared Wi-Fi network made a direct call, opened and hid a screen share, and restored the call after disabling and re-enabling Wi-Fi on one device. Neither caller accepted a second invitation. On a longer interruption the direct call can negotiate a fresh WebRTC connection while keeping the call controls and microphone settings. Physical phones and transitions between different networks still need verification.

The Windows fixture exercises the settings UI, confirmation, launch permissions, opaque shortcut IDs, an actual local process launch, duplicate requests, authorization after restart, certificate pinning, and revocation. A separate check exercises both saved orientations and widget footprints, live memory readings, AURA metadata, call status, and access revocation. A separate relay check verifies that a phone-side request sends to real local Windows peers using the PC identity, that the outbox resumes delivery, that repeating a request adds no duplicate, and that chat access can be revoked while paired. The photo relay check covers upload, consent before download, a real transfer between Windows peers, JPEG preview, retries, and independent group decisions. The call control check covers separate permissions, a real personal dial and answer across Windows peers, invitations to two group members, mute and unmute in WebView2, stale session IDs, duplicate requests, and access revocation. The voice relay check establishes real WebRTC audio streams in WebView2, measures the phone microphone and two remote participant signals, and checks that the return mix excludes the phone microphone. A separate control check negotiates a live bridge, renews its lease, rejects another lease ID, and verifies that revoking permission keeps the call open. The video check sends camera, screen, and return video through real WebRTC tracks. It switches the returned video and stops the screen independently of the camera and voice. The control check verifies that screen permission is separate, another projection cannot stop the active stream, and an old approval cannot restart sharing. The Android 14 emulator granted MediaProjection through the system dialog. The test received JPEG frames at 720 × 1280 before and after opening Settings and verified that stopping the service releases the frame stream. It does not measure typical phone frame rates. In Preview 22 an Android 14 emulator paired with one of two Windows clients. It accepted and played an M4A, declined an MP3, sent a WAV with unchanged bytes, and relayed a phone microphone recording and a JPEG. Revoking the Windows chat permission closed the phone chat. A separate local protocol check covered the size limit, invalid audio, retries with the same submission ID, requests for another conversation, revocation during upload, and cache removal after deletion. In Preview 24 a Windows Orbit session received real local call invitations from a second Windows contact. An Android 14 emulator waited for call events while another app was open. From the notification it declined a call and answered another. Windows rejected a late decline after answering, and revoking the call permission woke the waiting phone connection and removed the background notification. This check covered signaling and notification actions. In Preview 25 the direct file transfer test used an Android 14 emulator and a Windows client. It verified the consent and decline states, resumed an interrupted transfer from byte 524288, and compared the saved file hashes in both directions. The assistant used two Windows chat nodes and Android. The saved copy from the paired PC matched the original over the emulator's ADB test tunnel after its virtual network path failed during file download. Upload through the PC matched the original as well. Physical Android interoperability remains to be verified.


Preview 26 verified keyboard text and photo paste, clipboard file drafts, caption preservation, and an unreadable clipboard item on Android 14. Two Android 14 emulators transferred and exported an 80 MiB file after approval. Windows and the Android assistant exchanged that file in both directions in a local test using an ADB tunnel. The test stopped the PC download at 1048576 bytes and verified that Android resumed from that offset. Both exported hashes matched the original. Two Windows clients transferred a file of 1073741921 bytes with matching hashes, and the recipient declined a 2147483691-byte offer before any body was sent.

Preview 27 used an Android 14 emulator playing a synthetic test tone to verify real device audio in a direct call with a second emulator and in a call relayed by Windows WebView2 to a Windows viewer. Both tests measured separate voice and demonstration RTP tracks. The closed viewer received zero demo audio packets. Opening it delivered the tone, and hiding it stopped the demo audio while the microphone track continued. A static screen rendered when opening the viewer after capture had already started. The Windows relay test used muted local outputs and finished by closing the live bridged call.

Preview 28 paired an Android 14 emulator with a Windows Orbit session relaying a live call to a second Windows client. The hidden viewer received zero demo packets while its voice track stayed connected. The idle phone-to-PC leg carried no demo audio. The phone sent picture without sound for a preview, resumed both tracks when the viewer reopened, and returned to idle when the last viewer unsubscribed. The test read RTP counters on each leg and kept both Windows output devices muted.

Preview 29 rendered the invitation in the Windows phone settings and paired from the Android 14 emulator camera using that image. A separate Android 14 emulator paired from an image selected through the Android document picker after camera access was denied. Both phones showed the same six digits as Windows. Before approval the host had no paired device. After approval it saw the phone online and removed the invitation. The live scan released the camera when it returned to the pairing screen. The image test also verified that an expired invitation was rejected.
