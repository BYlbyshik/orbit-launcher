# Orbit for Android

Choose **Orbit Mobile** to control your PC, **Orbit Messenger** to talk without a PC, or **Orbit Complete** for both. Android 8 or later is required. Each edition has its own private app data, permissions and update provider. They can run side by side.

| Edition | What opens first | Stable APK | Android package |
| --- | --- | --- | --- |
| Orbit Mobile | PC pairing and the remote dashboard | [Orbit-Assistant.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.16/Orbit-Assistant.apk) | `dev.orbit.launcher.mobile.assistant.preview` |
| Orbit Messenger | Chats, calls and Orbit Network | [Orbit-Messenger.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.16/Orbit-Messenger.apk) | `dev.orbit.launcher.mobile.messenger.preview` |
| Orbit Complete | The remote dashboard and Messenger | [Orbit-Complete.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.16/Orbit-Complete.apk) | `dev.orbit.launcher.mobile.preview` |

Orbit Mobile uses the camera to scan a pairing QR code. Its APK omits the native transport, voice assets, VPN and call services, microphone access and screen capture permissions. Orbit Messenger works without a PC pairing. Complete also supports PC call integration.

## Keep your existing profile

**Install the matching APK over your existing app.** Uninstalling clears that app's private data. Installing a different edition creates a separate profile.

- **Existing stable Orbit Mobile 3.0.3 or 3.0.14** — use the in-app updater to install Classic 3.0.15 from the [combined release](https://github.com/BYlbyshik/orbit-launcher/releases/tag/v3.0.15). Reopen Orbit and check again for 3.0.16. To skip the intermediate update, install [Orbit-Classic.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.16/Orbit-Classic.apk) once. This build has all of Complete's features under the original `dev.orbit.launcher.mobile` ID. The old updater only understands combined Windows release tags. From 3.0.15 onward it checks the Android channel.
- **Android Preview** — choose the matching APK in the table or use the in-app updater. The latter first installs [3.0.14 Preview 3](https://github.com/BYlbyshik/orbit-launcher/releases/tag/android-3.0.14-preview.3), which can read the stable Android feed. Reopen Orbit and check for the stable update. If your previous file was `Orbit-Mobile-…-Preview.2.apk`, choose **Orbit Complete**.
- **New installation** — use the table. The `.preview` package suffix is retained for Android upgrade compatibility. All three applications now use the stable channel.

Orbit checks GitHub when opened, at most once per day per version unless you check manually. It downloads an update only when you request it. Orbit checks the release URL, size, SHA-256 digest, package ID, version name, increasing Android version code and signing history before Android asks for permission to install.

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

The stable release uses tag `android-3.0.15` and version code `30150`. The one-time migration uses the same source with `-Transition`, tag `android-3.0.14-preview.3` and version code `30142`. Publish stable Android assets before the migration prerelease. Keep the Windows release marked Latest.

The APK checks inspect package names, providers, permissions, native libraries and Android signatures offline. Pass `-PreviousStable <old-stable.apk>` and `-PreviousPreview <old-preview.apk>` to verify both signing identities. The [upgrade test](../../tests/Check-MobileUpgrade.ps1) runs only on a blank Android 15 emulator named `OrbitUpgrade35`. Its previous-release folder must contain the original APKs in subdirectories named `v3.0.3`, `v3.0.14` and `android-3.0.14-preview.2`. Use `-Direct` to test skipping the migration APK on a separate blank emulator.
