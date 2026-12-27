# Orbit Mobile 3.0.8 Preview 1

[Download the Android APK](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.8-preview.1/Orbit-Mobile-3.0.8-Preview.1.apk) · [Windows 3.0.8](https://github.com/BYlbyshik/orbit-launcher/releases/tag/v3.0.8) · [Инструкция на русском](#ru)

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

## Как настроить на телефоне

1. Установите APK поверх прежней Preview. Стабильная версия останется рядом. Следующие сборки Preview можно будет проверять в разделе **Обновления**.
2. В разделе **Сети** создайте общую сеть или войдите по коду. Сверьте код с другом и выберите **Только Orbit** для чата и звонков. Доступ по VPN настраивается отдельно для каждого участника.
3. Откройте **Сети → Координация → Автосвязь**. При следующем открытии Orbit телефон вернётся в последнюю сеть. Если нажали **Отключиться**, выберите сохранённый профиль в меню **Сменить сеть**.
4. Для возврата по Wi-Fi войдите в сеть через подтверждённый локальный контакт. Оставьте локальные чаты включёнными с обеих сторон. После ручного обмена кодами у Orbit может ещё не быть связи между участником сети и локальным контактом.
5. Для разных сетей нажмите **Настроить бота**. Создайте отдельного бота на каждом устройстве. Включите у обоих **Bot-to-Bot Communication Mode** в [BotFather](https://t.me/BotFather). Пока друг на связи, нажмите **Запросить привязку** и подтвердите запрос на втором устройстве. Токен никому не отправляйте.
6. Если для Telegram нужен прокси, откройте **Координация → Прокси → SOCKS5**. Укажите адрес и порт. Заполните оба поля авторизации или оставьте их пустыми. Нажмите **Проверить**, затем **Сохранить**. Адрес `127.0.0.1` относится к самому телефону.

Для работы без создателя друзья должны один раз подтвердить соединение друг с другом. При смене интернета боты помогают им найти новый прямой маршрут. Если Android остановил приложение, откройте Orbit снова. Разрешения VPN сохраняются, создание туннеля требует отдельного действия.

## Verification

The release was exercised with an Android 14 x86-64 emulator and a temporary Windows peer. The desktop and Android transport exchanged messages in both directions with VPN off. The test opened the call and attachment controls. It did not capture a live call. Local tests cover encrypted coordination messages, retry and interruption behavior, and a simulated Telegram API over TLS through SOCKS5. Live Telegram, physical ARM64 phones, and routing through third-party VPN clients still need field tests.

Build the Android transport following the repository build instructions, then run `mobile/android/Build-Preview.ps1 -Isolated -WithTransport -CheckState`. Run `tests/Check-MobileBot.ps1` for the local protocol and SOCKS5 fixtures. The isolated APK uses your own local preview signing key. It cannot replace a preview signed by a different key.
