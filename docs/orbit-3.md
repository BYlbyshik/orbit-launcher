# Getting started with Orbit 3.0

## Update or install

- On Windows x64, choose **Настройки → Обновления → Проверить сейчас** in Orbit or run [Orbit-Setup-x64.exe](https://github.com/BYlbyshik/orbit-launcher/releases/latest/download/Orbit-Setup-x64.exe). Keep the existing installation folder. Game Mode is optional and marked **Бета**.
- On Android 8 or later, open [Orbit-Mobile.apk](https://github.com/BYlbyshik/orbit-launcher/releases/latest/download/Orbit-Mobile.apk) and confirm installation. Update over the previous official APK to keep local chats. If Android rejects a different signing identity, keep the old installation and report the issue before removing anything.
- On both devices you need a local network or VPN route between peers for messaging and calls. Windows calls use WebView2. Keep Android System WebView current.

## Updates on Android

Open **Обновления** on the pairing screen, under **⋯** on the remote or in **Локальные чаты → Настройки**. Orbit checks public GitHub releases when you open the app, at most once per day by default. Turn off **Автопроверка при входе** for manual checks only. The check contacts GitHub directly and does not send chat or pairing data.

Choose **Проверить сейчас**, then **Скачать** when a newer APK is available. Orbit checks the download size, GitHub SHA-256 digest, package name, version and Android signing identity. If prompted, allow Orbit to install this update in Android settings. Return to Orbit, tap **Установить** and confirm the system prompt. Finish calls before updating. You can turn the installation permission off again afterward.

## Use the phone as a remote

1. Open **Телефон** in the Windows menu. Select the local address the phone can reach and choose **Включить и привязать**.
2. On the phone, tap **Сканировать QR** or paste the invitation. Compare all six digits on the two devices. Approve on Windows only if they match.
3. In the device settings, grant just the actions you want. Launching apps, system information, music, chat and call controls have separate permissions. Revoke a device with **Отвязать**.
4. Use **Выбрать плитки** to choose shortcuts. Under **Настроить раскладку**, arrange and resize tiles separately for each orientation. Turn the phone sideways to use the landscape controller.
5. For a call, enable call controls, audio and video on the PC. In the phone's call panel choose **Звук на телефоне**. Tap **Видео** to select a camera or a shared screen. Tap the name in the top left to switch sources. **Звук на ПК** moves audio back.

## Use local chats without a PC

Choose **Локальные чаты → Настройки → Локальная сеть**. Each phone has its own identity and local history. Exchange **Мой код** with someone you trust and use **Добавить** on both devices. A contact code contains network addresses. Keep it private.

Use **+** for photos and files, or tap the microphone to record a voice message. The other person can accept or decline. Use the handset in a conversation for personal and group calls. In a direct call, tap the video label to choose a camera or screen. **Сетка камер** is available with multiple cameras. **Скрыть видео** and **Скрыть показ** leave voice connected. Background call notifications are optional. [More on chats and calls](local-chat.md)

## Game Mode (Beta)

Choose **Игры** or press **Ctrl+Alt+F9**. Start with a borderless game if you want to use the island. Keyboard shortcuts can have a fallback when already in use. Check the footer for the active combination. Use **Выйти в Windows** to leave.

| Control | Action |
| --- | --- |
| Ctrl+P | Configure the phone remote from the library |
| Ctrl+Tab | Switch windows |
| Ctrl+Alt+F8 | Show the game island while a supported window is active |
| Ctrl+Alt+Shift+G | Leave Game Mode |

Use **Оформление → Тема и вид** for presets, including **Рубин**, **Аметист** and **Обсидиан**. Open **Палитра** to tune nine individual colors per theme. The phone can follow the PC or use a local wallpaper and palette.

## Feedback

In Windows use **Настройки → Обновления → Сообщить об ошибке** or [open an issue](https://github.com/BYlbyshik/orbit-launcher/issues/new?template=bug.yml). Include the version of each device, the screen you used and the steps to reproduce the problem. Remove invitations, contact codes, network addresses and private messages from screenshots. Nothing is submitted automatically.
