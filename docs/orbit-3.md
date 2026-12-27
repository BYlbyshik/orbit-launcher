# Getting started with Orbit 3.0

## Update or install

- On Windows x64, choose **Настройки → Обновления → Проверить сейчас** in Orbit or run [Orbit-Setup-x64.exe](https://github.com/BYlbyshik/orbit-launcher/releases/latest/download/Orbit-Setup-x64.exe). Keep the existing installation folder. Game Mode is optional and marked **Бета**.
- On Android 8 or later, open [Orbit-Mobile.apk](https://github.com/BYlbyshik/orbit-launcher/releases/download/v3.0.3/Orbit-Mobile.apk) and confirm installation. Update over the previous official APK to keep local chats. If Android rejects a different signing identity, keep the old installation and report the issue before removing anything.
- Local chats and the assistant need a reachable LAN or VPN route. For a direct session the devices need a working peer-to-peer route. Windows calls use WebView2. Keep Android System WebView current.

For the current Windows controls, see [Connections in Orbit 3.0.4](windows-3.0.4.md#choose-a-connection).

## Connect directly in 3.0.3

1. Open **Прямая связь** from the main menu on Windows or the connection screen on Android. Create an invitation on one device and choose **Принять** on the other.
2. Exchange the invitation and response privately. Compare all three groups of the code using another trusted channel. Stop if anything differs. Each participant confirms the match.
3. Start a call or type a message. The IP link has a separate consent step. Windows can also connect multiple PCs through **Сеть Orbit**. **Координация** and backup text are optional Windows features. See [the full guide](../Transport/README.md) before granting network access.

## Updates on Android

Open **Обновления** on the pairing screen, under **⋯** on the remote or in **Локальные чаты → Настройки**. Orbit checks public GitHub releases when you open the app, at most once per day by default. Turn off **Автопроверка при входе** for manual checks only. The check contacts GitHub directly and does not send chat or pairing data.

Choose **Проверить сейчас**, then **Скачать** when a newer APK is available. Orbit checks the download size, GitHub SHA-256 digest, package name, version and Android signing identity. If prompted, allow Orbit to install this update in Android settings. Return to Orbit, tap **Установить** and confirm the system prompt. Finish calls before updating. You can turn the installation permission off again afterward.

## Use the phone as a remote

1. Open **Телефон** in the Windows menu. Select the local address the phone can reach and choose **Включить и привязать**.
2. On the phone, tap **Сканировать QR** or paste the invitation. Compare all six digits on the two devices. Approve on Windows only if they match.
3. In the device settings, grant just the actions you want. Launching apps, system information, music, chat and call controls have separate permissions. Revoke a device with **Отвязать**.
4. Use **Выбрать плитки** to choose shortcuts. Under **Настроить раскладку**, arrange and resize tiles separately for each orientation. Turn the phone sideways to use the landscape controller.
5. For a call, enable call controls, audio and video on the PC. In the phone's call panel choose **Звук на телефоне**. Tap **Видео** to select a camera or a shared screen. Tap the name in the top left to switch sources. **Звук на ПК** moves audio back.

Turn the phone sideways for an edge-to-edge board. The Windows layout editor shows sample values. The phone shows the readings sent by the PC. A wide CPU, GPU or memory tile includes a circular gauge. A compact tile uses a short bar.

![Landscape board with fictional shortcuts and example readings](screenshots/mobile-board.png)

## Use local chats without a PC

Choose **Локальные чаты → Настройки → Локальная сеть**. Each phone has its own identity and local history. Exchange **Мой код** with someone you trust and use **Добавить** on both devices. A contact code contains network addresses. Keep it private.

Use **+** for photos and files, or tap the microphone to record a voice message. The other person can accept or decline. Use the handset in a conversation for personal and group calls. In a direct call, tap the video label to choose a camera or screen. **Сетка камер** is available with multiple cameras. **Скрыть видео** and **Скрыть показ** leave voice connected. Background call notifications are optional. [More on chats and calls](local-chat.md)

With networking enabled, new text messages go straight to the delivery queue. Offline messages stay on the phone for the next connection. The app preserves message order per recipient and conversation.

## Choose a camera in a call

In either mode, tap **Enable camera** and allow camera access. The first view is private. Tap **Switch camera** to change between front and rear when both are available. Choose **Start sharing** to send video or **Cancel** to leave the call audio-only. To change lenses while publishing, stop the camera and open the preview again.

## Game Mode (Beta)

Choose **Игры** to enter Game Mode. Start with a borderless game if you want to use the island. Orbit tries the global shortcuts below in order and registers the first available combination for each action. Check the console footer for the active shortcuts.

| Control | Action |
| --- | --- |
| Ctrl+P | Configure the phone remote from the library |
| Ctrl+Tab | Switch windows |
| Ctrl+Alt+F9 or Ctrl+Alt+Shift+F9 | Open Game Mode or switch between Orbit and the current game |
| Ctrl+Alt+F8 or Ctrl+Alt+Shift+F8 | Show the game island while a supported window is active |
| Ctrl+Alt+G or Ctrl+Alt+Shift+G | Leave Game Mode, including while a game has focus |
| Esc or controller B | Back out of a panel, then leave Game Mode from the library |

Desktop Preview 24 also tries **Ctrl+Alt+Shift+F11** if both exit shortcuts are busy. If all global exit shortcuts are taken, switch back to Orbit and choose **Выйти в Windows**. Leaving Game Mode keeps the game running.

Use **Оформление → Тема и вид** for presets, including **Рубин**, **Аметист** and **Обсидиан**. Open **Палитра** to tune nine individual colors per theme. The phone can follow the PC or use a local wallpaper and palette.

Under **Оформление → Тема и вид**, switch between a centered board and full width. The TV layout always uses full width. You can turn off the entry animation here.

Open **Оформление → Виджеты** to show the clock, choose a local photo and adjust their widths separately. Use the eight arrows or center dot to keep a particular part of the picture in view. The preview follows the available space and the current meter page. **Сохранить** keeps your changes. **Отмена** restores the previous size and crop.

If you see a page counter such as **1/3 ›**, click it, focus it and press **A** on a controller, or use the mouse wheel over the row. Orbit pauses readings on hidden pages unless you enable continuous charts. On small screens the graph icon opens the meter editor.

In 3.0.3, choose a number, a bar or a ring for live percentages. Narrow cards can switch to a bar for readability. Charts require continuous monitoring. Cover transitions respect reduced motion and keep the last image visible until a new one is ready.

Choose **Metrics → For this game** to save independent presets, sampling intervals and chart history for a game or pack. Switching back to the shared set and saving removes that game's overrides. You can cancel before saving.

## Feedback

In Windows use **Настройки → Обновления → Сообщить об ошибке** or [open an issue](https://github.com/BYlbyshik/orbit-launcher/issues/new?template=bug.yml). Include the version of each device, the screen you used and the steps to reproduce the problem. Remove invitations, contact codes, network addresses and private messages from screenshots. Nothing is submitted automatically.
