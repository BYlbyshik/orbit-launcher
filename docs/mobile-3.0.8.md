# Orbit Mobile 3.0.8 Preview 1

[Download the Android APK](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.8-preview.1/Orbit-Mobile-3.0.8-Preview.1.apk) · [Windows 3.0.8](https://github.com/BYlbyshik/orbit-launcher/releases/tag/v3.0.8) · [Phone setup](#phone-setup)

Android 8 or later, ARM64 or x86-64. Install this APK directly over Orbit Preview 3.0.5. The stable app keeps its own identity, data and settings. From this build onwards, **Updates** can check GitHub for newer Android previews. Download and installation both require your action. Orbit checks the release URL, file digest, package, version and Android signing history.

![Orbit Mobile in landscape on a test phone](screenshots/mobile-3.0.8-wide.png)

## Return to a network

1. Open **Networks** and create or join a shared network. Verify the code together before approving the connection. **Orbit only** is enough for messaging, calls and file offers.
2. Open **Coordination**. Enable automatic return to restore the most recently joined network when you open Orbit. Each participant can pause automatic connections. Disconnecting from the network keeps the saved profile offline until you select it again.
3. For local return, join through a trusted local chat contact and keep local chat enabled on both devices. A manual code alone does not establish a local chat identity.
4. For changing internet addresses, pair Telegram bots while the two members are already connected. Set up a separate bot per device and enable [Bot-to-Bot Communication Mode](https://core.telegram.org/bots/features#bot-to-bot-communication) for both. Send a binding request to the other member and accept it there. Keep each token on its own device. Automatic binding is optional.
5. To connect two friends without the creator online, establish their own verified link and pair their bots first. A shared membership alone does not establish a route.

The Android client uses Telegram to exchange encrypted connection information. Telegram can still see metadata such as timing and message size. Calls, files and VPN data travel directly. Successful recovery needs a working route, and Android may suspend the app in the background. Opening Orbit resumes the search. VPN activation stays manual.

**Coordination → Proxy** applies to Telegram for the selected network only. Choose system routing, direct HTTPS, or SOCKS5 with an optional username and password. The test button works without a bot token. The address `127.0.0.1` refers to the phone. A SOCKS5 service running only on a PC's loopback interface is unavailable there. Android routing and VPN policies still apply.

<a id="ru"></a>

## Phone setup

1. Install the APK over the previous preview. The stable app stays installed alongside it. Use **Updates** (`Обновления`) to check for later preview builds.
2. In **Networks** (`Сети`), create a shared network or join with a code. Verify it with your friend and choose **Orbit only** (`Только Orbit`) for messaging and calls. Set VPN access separately for each member.
3. Enable **Networks → Coordination → Automatic reconnection** (`Сети → Координация → Автосвязь`). The next time you open Orbit, your phone will return to the last network. If you selected **Disconnect** (`Отключиться`), choose the saved profile under **Switch network** (`Сменить сеть`).
4. To reconnect over Wi-Fi, join through a verified local contact. Keep local chats enabled on both devices. After a manual code exchange, Orbit may still need to associate a network member with a local contact.
5. For devices on different networks, tap **Set up bot** (`Настроить бота`). Create a separate bot on each device. In [BotFather](https://t.me/BotFather), enable **Bot-to-Bot Communication Mode** for both. With your friend online, tap **Request pairing** (`Запросить привязку`) and approve the request on the other device. Never share your token.
6. If Telegram needs a proxy, open **Coordination → Proxy → SOCKS5** (`Координация → Прокси → SOCKS5`). Enter the address and port. Fill in both authentication fields or leave both blank. Tap **Test** (`Проверить`), then **Save** (`Сохранить`). The address `127.0.0.1` refers to the phone itself.

To connect without the creator online, friends must verify their own connection once. If their internet connection changes, the bots help them find a new direct route. Reopen Orbit if Android stops the app. VPN permissions persist, but starting the tunnel requires a separate action.

## Verification

The release was exercised with an Android 14 x86-64 emulator and a temporary Windows peer. The desktop and Android transport exchanged messages in both directions with VPN off. The test opened the call and attachment controls. It did not capture a live call. Local tests cover encrypted coordination messages, retry and interruption behavior, and a simulated Telegram API over TLS through SOCKS5. Live Telegram, physical ARM64 phones, and routing through third-party VPN clients still need field tests.

Build the Android transport following the repository build instructions, then run `mobile/android/Build-Preview.ps1 -Isolated -WithTransport -CheckState`. Run `tests/Check-MobileBot.ps1` for the local protocol and SOCKS5 fixtures. The isolated APK uses your own local preview signing key. It cannot replace a preview signed by a different key.
