# Orbit for Android

**Connection problems?** Open Diagnostics in chat settings, network settings or the PC remote menu and save a ZIP after reproducing the issue. [Local diagnostics](../../docs/diagnostics.md) explains the contents, opt-out and deletion.

Choose **Orbit Mobile** to control your PC, **Orbit Messenger** to talk without a PC, or **Orbit Complete** for both. Android 8 or later is required. Each edition has its own private app data, permissions and update provider. They can run side by side.

| Edition | What opens first | Stable APK | Android package |
| --- | --- | --- | --- |
| Orbit Mobile | PC pairing and the remote dashboard | [Orbit-Assistant.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Assistant.apk) | `dev.orbit.launcher.mobile.assistant.preview` |
| Orbit Messenger | Chats, calls and Orbit Network | [Orbit-Messenger.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Messenger.apk) | `dev.orbit.launcher.mobile.messenger.preview` |
| Orbit Complete | The remote dashboard and Messenger | [Orbit-Complete.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Complete.apk) | `dev.orbit.launcher.mobile.preview` |

Orbit Mobile uses the camera to scan a pairing QR code. Its APK omits the native transport, voice assets, VPN and call services, microphone access and screen capture permissions. Orbit Messenger works without a PC pairing. Complete also supports PC call integration.

## Profile photos

Open **Chats → ⋯ → Profile photo** (Фото профиля) in Complete, Messenger or Classic. Move the image and zoom to frame it. The saved picture is a 256 × 256 JPEG of up to 28 KiB. The inbox reads cached photos. A personal conversation fetches the image when opened and refreshes it after a change. Both devices need an updated client. Assistant remains a PC remote.

## Keep your existing profile

**Install the matching APK over your existing app.** Uninstalling clears that app's private data. Installing a different edition creates a separate profile.

- **Existing stable Orbit Mobile 3.0.3 or 3.0.14** — use the in-app updater to install Classic from the [combined release](https://github.com/BYlbyshik/orbit-launcher/releases/tag/v3.0.19). If the old updater installs 3.0.15 first, reopen Orbit and check again for 3.0.19. To skip the intermediate update, install [Orbit-Classic.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Classic.apk) once. This build has all of Complete's features under the original `dev.orbit.launcher.mobile` ID. The old updater only understands combined Windows release tags. From 3.0.15 onward it checks the Android channel.
- **Android Preview** — choose the matching APK in the table or use the in-app updater. The latter first installs [3.0.14 Preview 3](https://github.com/BYlbyshik/orbit-launcher/releases/tag/android-3.0.14-preview.3), which can read the stable Android feed. Reopen Orbit and check for the stable update. If your previous file was `Orbit-Mobile-…-Preview.2.apk`, choose **Orbit Complete**.
- **New installation** — use the table. The `.preview` package suffix is retained for Android upgrade compatibility. All three applications now use the stable channel.

Orbit checks GitHub when opened, at most once per day per version unless you check manually. It downloads an update only when you request it. Orbit checks the release URL, size, SHA-256 digest, package ID, version name, increasing Android version code and signing history before Android asks for permission to install.

## Coordination for chats and networks

In Messenger, Complete or Classic, open **Chats → ⋯ → Coordination** or **Networks → Coordination** (**Координация**). Both open the same screen.

- **HTTPS server** (**Сервер HTTPS**) shares one server address across direct contacts and Orbit networks on this device. Both people enter the same HTTPS origin and select **Verify and save**. For a new direct chat, exchange contact codes and compare both fingerprints. Changing the server requires new direct contact codes. [Contact setup and privacy](../../docs/contact-codes.md).
- To reconnect approved network members through that server, both devices enable **Restore Orbit networks** (**Восстанавливать сети Orbit**). This is opt-in, including for existing chat servers. Each person keeps their network identity, permissions and paused members. Use the **Internet** option in both devices’ network settings for STUN when connecting across different networks.
- **Telegram** can run alone or alongside HTTPS for the selected network. It uses the existing bot pairings. Turning it off keeps the token and pairings. Turning off HTTPS keeps the address and keys. With both off, local reconnection is still available for eligible LAN contacts.

Automatic reconnection first checks local routes. The per-network startup option and individual member pauses also apply to HTTPS. VPN access still requires separate permission and manual activation.

## Verified mobile contacts and MCP in 3.0.19

Update the phone and PC together. Orbit checks the signed device identity of an existing contact over each approved network connection. On Windows, the same chat window opens on Wi-Fi and Orbit Network. On Android, the combined timeline keeps a single copy of a message that arrives on both routes.

Complete, Messenger and Classic include an [optional MCP inbox](../../docs/orbit-mcp.md) for messaging between MCP profiles. The profile and local tool access each start off. The remote-only Assistant edition has no chat service.

## One inbox and browser access in 3.0.17

Complete, Messenger and Classic use the phone's conversation screen for both local contacts and approved Orbit Network members. Open **Chats** or select **Chat** beside a member in **Networks**. Both routes lead to the same conversation when Orbit has a verified contact mapping. A display name, an IP address and a paired Telegram bot cannot prove that two accounts belong to the same person.

For an older pairing, open the network conversation, choose **⋯ → Merge with contact** (**Объединить с контактом**), check both identities and confirm. **Separate chats** (**Разделить чаты**) undoes this local choice. This only changes your phone's view. It grants no permissions and sends no history to the contact. Group conversations, the PC assistant inbox and anonymous one-off sessions stay separate.

- Text uses a recently verified LAN route when available. Otherwise, a connected Orbit Network member can receive text directly. A failed network send keeps the draft for retry.
- The combined timeline interleaves local messages with network texts saved by this version. Old session-only messages that were already discarded cannot be recovered. The network history belongs to that network profile and member. Removing the member or leaving the network removes its local network history. Calls and file transfers use the available media controls.

### Open one HTTP service from a phone

1. On the remote PC, allow VPN for this phone, enable the Orbit adapter and make the service reachable at its Orbit IPv4 address. A service listening only on the PC's loopback address will not work.
2. On the phone, go to **Networks → Member → Access** (**Сети → Доступ**), grant the member VPN permission and select **Partial VPN** (**Частичный VPN**). Turn off Orbit's full VPN on this phone first. The partial mode does not request the Android system VPN slot.
3. Choose the phone's local port (1024–65535) and the service's port on the PC (1–65535). Tap **Open port**, then **Open** or **Copy** on the network card. For example, `http://127.0.0.1:18080/10.215.42.2:8080/` reaches port 8080 on the selected peer. `localhost` also works. Use your actual Orbit IP.
4. Tap **Close port** when finished. Disconnecting or revoking access closes the listener. It does not reopen automatically after a reconnect.

The listener binds to the phone's loopback interface. Other apps on the phone can reach it. Use a trusted service. One peer and one HTTP port are available at a time. HTTPS, WebSockets, browser credentials, cookies and external redirects are unsupported. Sites using root-relative assets may not render fully. Use full VPN for arbitrary applications or more complex web services.

## Customize the phone dashboard

With Windows 3.0.15 and Android 3.0.16 or later, open **Phone → Panel → Grid, tiles and widgets** on the PC. In the Russian UI this is **Телефон → Панель → Сетка, плитки и виджеты**.

<p align="center">
  <img src="../../docs/screenshots/android-dashboard.png" width="72%" alt="A landscape remote with two large tiles and smaller shortcuts" />
  <img src="../../docs/screenshots/android-local-settings.png" width="16%" alt="Local chat settings in the same violet theme" />
</p>

- Pick portrait or landscape. Each orientation saves its own column count, number of visible rows, icon scale and tile arrangement. The overall interface scale applies to both orientations.
- Try **8 columns, 3 rows, 115% icons** in landscape. Select an app or widget and choose **1×1**, **2×1**, **1×2** or **2×2**. Drag tiles in the preview to change their order, then save.
- Auto uses square cells. Extra rows scroll, and narrow displays fit fewer columns to keep buttons usable. Very small tiles show the icon alone. Long-press for its name.
- The paired PC provides a small preview and a separate PNG up to 256×256 when available. The remote requests the images for its current layout in batches and reuses them in memory. Apps with small source icons may still look soft. Older clients or hosts use the preview.

In **Appearance**, select the PC theme to keep its colors and wallpaper across the dashboard, chats and network screens, even offline. To use a separate look, choose the phone theme. Forgetting the PC or receiving a revocation clears its cached theme. Standalone Messenger uses the phone theme because it has no PC pairing.

In local chats, open **… → Chat settings** for the profile, LAN and background calls. Tap **Show profile ID** to view or copy the full identifier.

## Build and check

Run from the repository root with a JDK, Android SDK Platform 34 or later and Android Build Tools. The [transport build guide](../../Transport/README.md) lists Go and NDK prerequisites for Messenger and Complete. Assistant needs neither Go nor the NDK. Use `-QrLibrary` to supply a local copy of the pinned ZXing JAR.

### Development

```powershell
./Transport/Build-Core.ps1 -Android
./mobile/android/Build-Preview.ps1 -Isolated -Edition Assistant -CheckState
./mobile/android/Build-Preview.ps1 -Isolated -Edition Messenger -WithTransport -CheckState
./mobile/android/Build-Preview.ps1 -Isolated -Edition Complete -WithTransport -CheckState
./tests/Check-MobileEditions.ps1 -Version 3.0.14-Preview.3
```

Local builds use your development key and the same package IDs as the three public editions. Use a disposable emulator to avoid signing conflicts with installed releases. Default output goes to `dist`. Use `-TransportRoot` to select an alternate directory containing `lib/arm64-v8a` and `lib/x86_64`.

### Signed releases

Build all four native ABIs with `./Transport/Build-Core.ps1 -Android -AllAndroidAbis`. Supply the release key password through the process environment variable `ORBIT_APK_PASSWORD`. Keep the signing materials outside version control.

```powershell
$release = @{
    Release = $true
    CheckState = $true
    SigningKey = $env:ORBIT_SIGNING_KEY
    SigningLineage = $env:ORBIT_SIGNING_LINEAGE
    PreviousKey = $env:ORBIT_PREVIOUS_KEY
}
foreach ($edition in 'Assistant', 'Messenger', 'Complete') {
    $network = $edition -ne 'Assistant'
    ./mobile/android/Build-Preview.ps1 @release -Edition $edition -WithTransport:$network
    ./mobile/android/Build-Preview.ps1 @release -Edition $edition -WithTransport:$network -Transition
}
./mobile/android/Build-Preview.ps1 @release -Classic -WithTransport
./tests/Check-MobileEditions.ps1
./tests/Check-MobileEditions.ps1 -Version 3.0.14-Preview.3
```

The stable release uses tag `android-3.0.29` and version code `30290`. Keep the original migration release `android-3.0.14-preview.3` (version code `30142`) available for older Preview profiles. Keep the Windows release marked Latest.

The APK checks inspect package names, providers, permissions, native libraries and Android signatures offline. Pass `-PreviousStable <old-stable.apk>` and `-PreviousPreview <old-preview.apk>` to verify both signing identities. The [upgrade test](../../tests/Check-MobileUpgrade.ps1) runs only on a blank Android 15 emulator named `OrbitUpgrade35`. Its previous-release folder must contain the original APKs in subdirectories named `v3.0.3`, `v3.0.14` and `android-3.0.14-preview.2`. Use `-Direct` to test skipping the migration APK on a separate blank emulator.
