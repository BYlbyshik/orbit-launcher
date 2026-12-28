# Orbit for Android

The three editions install side by side on Android 8 or later. Each has a separate app ID, private storage, permissions, update provider and shortcuts.

| Edition | What opens first | Preview app ID | Asset prefix |
| --- | --- | --- | --- |
| Orbit Mobile | PC pairing and the remote dashboard | `dev.orbit.launcher.mobile.assistant.preview` | `Orbit-Assistant-` |
| Orbit Messenger | Chats, calls and Orbit Network | `dev.orbit.launcher.mobile.messenger.preview` | `Orbit-Messenger-` |
| Orbit Complete | The remote dashboard and Messenger | `dev.orbit.launcher.mobile.preview` | `Orbit-Mobile-` |

**Upgrading an existing Preview?** Install Orbit Complete over it. Its app ID and asset name preserve the original update path and profile. Mobile and Messenger start with their own identities. The stable Android app has a separate channel. Its [3.0.14 source](https://github.com/BYlbyshik/orbit-launcher/tree/android-stable-3.0.14) carries the adaptive icon fix on the 3.0.3 codebase.

Orbit Mobile can pair with a PC and use the camera to scan a pairing QR code. Its APK omits the native transport, voice assets, VPN and call services, microphone and screen capture permissions. Orbit Messenger does not load a PC pairing, and Android Back from the inbox puts it in the background. Complete retains the two modes and PC call integration.

## Build and check Preview APKs

Run these commands from the repository root with a JDK, Android SDK 34 or later and the Android NDK for the shared native library. See the [transport build guide](../../Transport/README.md) for Go and NDK prerequisites.

```powershell
./Transport/Build-Core.ps1 -Android
./mobile/android/Build-Preview.ps1 -Isolated -Edition Assistant -CheckState
./mobile/android/Build-Preview.ps1 -Isolated -Edition Messenger -WithTransport -CheckState
./mobile/android/Build-Preview.ps1 -Isolated -Edition Complete -WithTransport -CheckState
./tests/Check-MobileEditions.ps1
```

Default output goes to `dist`. Use `-TransportRoot` to select an alternate directory containing `lib/arm64-v8a` and `lib/x86_64`. The Assistant build needs neither dependency. Build tools verify the ZXing download, or accept a local pinned JAR via `-QrLibrary`.

The install check reads packaged manifests, permissions, providers, assets, native libraries and Android signatures without connecting to a phone. Supply `-PreviousPreview <old.apk>` to check signer continuity for Complete. Local builds use the developer's Preview signing identity. Keep it outside the repository.

Preview updates come from the public GitHub prerelease tagged `android-3.0.14-preview.2` with asset names ending in `3.0.14-Preview.2.apk`. Each edition filters the feed by its own name before checking the digest, package, Android version code and signing identity.
