# Orbit Launcher

Orbit is a customizable launcher and dock for Windows. Open it with a tap of **Win**, keep your favorite apps and links together, and build workspaces with movable widgets.

![Orbit workspace with fictional apps, a picture widget, and a note](docs/screenshots/workspace.png)

**Windows · 3.0.29** — [Download the x64 installer](https://github.com/BYlbyshik/orbit-launcher/releases/download/v3.0.29/Orbit-Setup-x64.exe) or [see how to chat, call and play together](docs/connections-3.0.7.md). Installed users can check for updates in **Settings → Updates**. [Release notes](https://github.com/BYlbyshik/orbit-launcher/releases/tag/v3.0.29).

**Host your own coordinator** — [Windows and Linux downloads](https://github.com/BYlbyshik/orbit-launcher/releases/tag/v3.0.29) · [Server setup](Coordinator/README.md) · [Connect with a single contact code](docs/contact-codes.md). This is optional for Messenger and Complete.

**Android · 3.0.29 stable** — [Complete](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Complete.apk) · [Mobile Assistant](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Assistant.apk) · [Messenger](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Messenger.apk) · [Classic for existing stable profiles](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Classic.apk). [Which APK should I install?](#orbit-mobile)

Open **Coordination** from Chats or Networks. Orbit first looks for a trusted local connection. For automatic recovery over the Internet, choose an HTTPS server, paired Telegram bots or both. On both devices, turn on **Restore Orbit networks** to use an existing chat server for approved network members. [Set up automatic recovery](docs/contact-codes.md#choose-how-a-saved-network-reconnects).

## New in 3.0.29

**Local diagnostics for Windows and Android.** If friends cannot connect, reproduce the problem on both devices, then save an archive on each one. On Windows, open **Settings → System → Diagnostics**. On Android, open **Diagnostics** in chat settings, network settings or the PC remote menu. Choose **Collect logs** (Собрать логи). See [what is recorded and how to compare two archives](docs/diagnostics.md).

The journal records local activity by default and rotates automatically. You can turn it off or clear it. Orbit does not upload diagnostic archives.

## In 3.0.28

**Dock and desktop.** The dock follows the bottom edge of a full-screen game on the primary display. Orbit checks the desktop taskbar before showing the dock again when you switch back. Hidden conversations defer message layout and thumbnail work until you return.

**Call recovery.** Compatible Windows clients can switch an ongoing call between a verified local connection and Orbit Network. Android checks the local path before dialing when both paths are available. If a local call ends, the chat can offer a new call over Orbit Network. Brief interruptions can recover within the same verified Orbit session. Restart screen sharing manually if it stops.

**Reconnection.** Previously approved peers retry sooner after a confirmed disconnect. The coordinator helps devices find one another. Audio and video stay on the direct connection. For the full set of changes, update both devices.

## In 3.0.27

**Profile photos.** In Messenger, open the chat menu and choose **Profile photo** (Фото профиля). Drag to position your picture, zoom in, then save. Orbit creates a 256 × 256 JPEG of up to 28 KiB. In a one-to-one chat over LAN or Orbit Network, devices announce photo changes and request the image only while the conversation is open. The inbox reuses the cached picture. Both peers need a compatible version.

**Windows controls.** Right-click a local item in the launcher or dock and choose **Show in Explorer** (Показать в проводнике). To try opening the launcher exclusively with the Windows key, enable **Settings → Menu → Win key only** (Только клавиша Win) and confirm. Right-click the dock or tray icon to return to Settings.

## Install

Download `Orbit-Setup-x64.exe` from the [latest release](https://github.com/BYlbyshik/orbit-launcher/releases/latest) and run it on Windows 10 version 2004 or later, or Windows 11 x64. The installer includes the .NET Desktop Runtime and installs for the current user. Choose an installation folder and optional desktop shortcut on the setup screen. You can enable launch at sign-in during setup or through **Settings → System → Launch with Windows**. Running setup again upgrades Orbit in the registered folder and keeps your settings. Starting with 1.5.2, **Settings → Updates** checks versioned GitHub Releases, including previews and offers manual installation or optional automatic installation. Orbit verifies the downloaded installer against the SHA-256 digest published by GitHub before launching it.

### Choose what starts

| Setup option | Enabled features |
| --- | --- |
| Orbit Complete | Both apps with separate shortcuts, a shared profile, call widgets and desktop integration. Legacy installs with both components keep this edition. |
| Orbit Launcher | Dock, launcher, widgets and Game Mode. Chat, calls and Orbit VPN stay off. You can enable the phone remote separately. |
| Orbit Messenger | Chats, calls, file sharing, phone pairing and networks without a dock. The Windows shell and Win key stay unchanged. |

Run setup again to switch editions. The Windows entry points share a single engine and preserve your choice through updates. Your existing settings and history stay in the same profile. The installer lets you choose whether to create desktop shortcuts.

![Messenger group chat and live call roster](docs/screenshots/group-3.0.14.png)

**Chat shortcuts** — Press Ctrl+F to search the directory, Ctrl+Shift+F to search within a chat and Shift+Enter to start a new line. Right-click a message to copy or quote it. The Orbit Network badge shows when a chat uses the direct Orbit channel.

[Setup preview](docs/screenshots/setup-3.0.14.png) · [Messenger on a narrow screen](docs/screenshots/compact-3.0.14.png) · [Orbit Network](docs/screenshots/network-3.0.14.png)

## Make it yours

| Feature | How it works |
| --- | --- |
| Launcher | Tap **Win**, click the dock handle, or drag the handle upward. Search across local apps, pinned links, and your optional game library. |
| Workspaces | Create your own tabs. Drag cards to swap positions. New cards are added at the end. Browser links can be dropped directly in a tab. |
| Widgets | Use **Add → Widget library** to browse the available widgets. Keep them on the widget shelf, or drag individual widgets among apps. Choose a footprint from **1×1** to **3×3** in the widget menu. Picture cards support fill or fit, draggable framing, zoom, and optional captions. |
| Music | Windows media sessions expose the active track, artwork, and common transport controls. Choose an automatic or specific player and toggle artwork, the timeline, and Aura effects per card. Select a different source from the track label. [AURA 0.3.8](https://github.com/BYlbyshik/AURA/releases/tag/v0.3.8) shares its queue, favorite state and visualizer. The dedicated widget starts an installed copy of AURA when first shown if it is closed. It also offers an Open AURA button when no track is available. Add the **Aura** or **Yandex Music** widget for a dedicated queue layout. Yandex Music supplies the current track and artwork through Windows; favorite and upcoming tracks depend on accessible controls in its desktop window. Orbit keeps a short session history when the app provides no queue. |
| GitHub | Show a profile or switch between repository overview, releases, issues, pull requests, and Actions directly on the card. Wide cards show tabs. Compact cards use a picker. Set how many entries to show and refresh on demand. Public mode needs no account. For restricted data, choose **Connect GitHub**. Orbit prepares the official GitHub CLI in the user profile when needed, then opens GitHub for approval. |
| Chats and calls | Send messages and files with recipient approval, make personal and group calls, and share a camera or screen over LAN or an existing VPN. Open Chats from the launcher footer, Ctrl+Alt+M, or a widget. [Set up chats and calls](docs/local-chat.md). |
| ImLauncher | Open ImLauncher Beta 21 once and add the ImLauncher widget from the library. Choose a pack, join a server with its linked pack, or start a local server. The widget works in Orbit workspaces, on the desktop, and in the Island. [ImLauncher releases](https://github.com/BYlbyshik/ImLauncher/releases). |
| HTML widgets | Import a self-contained HTML file and run it locally inside a sandboxed WebView2 widget. [Build an HTML widget](docs/html-widgets.md). |
| Custom widgets | Add local declarative widgets with a documented JSON manifest and optional live state. [Build a widget](docs/custom-widgets.md). |
| Desktop | Copy a widget to the desktop from its menu. Use its controls directly, drag the top handle to move it, and drag the bottom-right corner to resize it. The clock opens a calendar, notes open their editor, pictures open on double-click, and GitHub entries open their page. The compact desktop clock can show seconds, reveal the date on hover, and snap to any corner. |
| Monitoring | Choose CPU, GPU, memory, disk, or network metrics and display them as a number, a bar, or a chart. Enable continuous monitoring in **Settings → System** to collect chart history even when Orbit is hidden. In this mode only configured charts sample in the background. With continuous monitoring off, widgets show a number or a bar when visible. History stays in memory while Orbit is running. Hover or click on a chart to inspect individual readings. GPU readings require Windows GPU Engine counters. |
| Dock | Show pinned and running apps together. With dock effects enabled, icons magnify and spread apart on hover. The launch animation plays when starting a new app. Minimized windows are restored in place. Choose glide or fold to animate minimizing an app into the dock. Apps running only in the notification area can be reached through the system tray command. |
| Appearance | New profiles follow the Windows light or dark mode and use its accent to tint the launcher, dock, cards, menus, and controls. Existing manual themes keep their saved palette. Choose either source under **Settings → Appearance**. Adjust menu dimensions, dock scale, opacity, and card shapes independently for apps and games. Use the visual HSV/RGB/HEX palette for theme colors. Choose whether to keep the default Windows Start behavior and taskbar. |

![Orbit monitoring workspace with synthetic GPU, CPU, disk, and network samples](docs/screenshots/monitoring.png)

![Orbit dock with fictional app icons](docs/screenshots/dock.png)

The screenshots use fictional shortcuts, original artwork, and synthetic performance data. They are rendered from a separate English documentation preview. The current application UI uses Russian.

## Chats and networks

**One conversation · 3.0.19** — On Windows and Android, a known contact with a verified device identity now has one conversation across LAN and Orbit Network. Update both devices. A matching display name alone never combines histories. Text messages can travel over either route without enabling VPN.

[Optional MCP profile for Windows and Android](docs/orbit-mcp.md). Use a separate inbox on a verified Orbit Network connection. Local bot access has its own switch. Both options start off.

In **Chats**, each verified Windows chat identity has a single conversation. Orbit picks an available route for each friend and keeps the conversation when a connection changes. Open a conversation to send messages, offer a file, call or share a screen. Open **Networks** to connect to a friend or create a network.

- **Orbit Network** supports individual and group calls, screen sharing and file offers with the virtual adapter off. For group calls, update each Windows PC to 3.0.7 and connect each pair of participants over Orbit or LAN.
- **Full VPN** adds private IPv4 routes to the participants you approve. Both people must enable VPN access. Connect a game to the other player's Orbit address.
- In **Networks**, the creator manages invitations and membership. Each PC chooses its own VPN permissions. Existing members can connect independently of the creator.
- Orbit remembers your last network. Under **Networks → Network settings**, choose a Windows adapter for new direct connections. Trusted peers can rejoin automatically when their authenticated LAN chat is reachable. VPN stays off until you enable it.
- **Coordination** lets you enable HTTPS and Telegram independently. Server settings apply to the local profile. Bot pairings belong to the selected network. Use **Proxy → SOCKS5** for the selected network's bot, including Cloudflare One Client in Local proxy mode. [Setup and screenshots](docs/bots-ru.md#proxy).

**Upgrading an existing room?** Update all Windows participants. A member may need to verify a new code with the creator once. Keep the existing network profile. Older builds with an incompatible network protocol cannot join upgraded rooms. Use the same network generation on every participating device.

[Connection guide and screenshots](docs/connections-3.0.7.md) · [Bot setup and automatic reconnection](docs/bots-ru.md) · [Telegram proxy](docs/bots-ru.md#proxy) · [Windows chat storage and migration](docs/local-chat.md) · [Transport internals](Transport/README.md)

## Orbit Mobile

<p align="center">
  <img src="docs/screenshots/android-3.0.15-assistant.png" width="31%" alt="Mobile Assistant with QR pairing and manual entry">
  <img src="docs/screenshots/android-3.0.15-messenger.png" width="31%" alt="Messenger with direct and local contact options">
  <img src="docs/screenshots/android-3.0.15-complete.png" width="31%" alt="Complete with a PC remote, chats and networks">
</p>

Set the grid and icon sizes for each phone orientation on your PC. Use the same theme in chats, even offline. [Customize your dashboard](mobile/android/README.md#customize-the-phone-dashboard).

With 3.0.19 on both devices, a signed device identity links a known phone contact to the same conversation on Orbit Network. [Merge older contacts or open a single PC web service from your phone](mobile/android/README.md#one-inbox-and-browser-access-in-3017).

Choose a package for Android 8 or later. Each app keeps its own identity, pairing and conversations on this device. No Orbit account is required.

| Android package | Best for | Upgrade over |
| --- | --- | --- |
| [Orbit Complete](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Complete.apk) | PC remote, chats, calls and Orbit Network | Complete Preview or the original all-in-one Preview |
| [Orbit Mobile](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Assistant.apk) | A lightweight PC remote | Assistant Preview |
| [Orbit Messenger](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Messenger.apk) | Standalone chats, calls and Orbit Network | Messenger Preview |
| [Orbit Classic](https://github.com/BYlbyshik/orbit-launcher/releases/download/android-3.0.29/Orbit-Classic.apk) | Complete features with the original stable app ID | The former stable Orbit Mobile, including 3.0.14 |

**Keep your installation.** Open the matching APK above, or update through [Bulba Launcher](https://github.com/BYlbyshik/Bulba-Launcher/releases/latest). The original Orbit Mobile updater can still find the Classic APK named Orbit-Mobile.apk in the [Windows 3.0.19 release](https://github.com/BYlbyshik/orbit-launcher/releases/tag/v3.0.19). If the old updater installs 3.0.15 first, reopen Orbit and check again for 3.0.19. Older Preview builds go through Preview 3 first. Android asks for confirmation before installing each APK. [Edition and build guide](mobile/android/README.md) · [Reconnection and SOCKS5](docs/mobile-3.0.8.md)

- **Assistant** lets you launch published shortcuts, control music and view PC information. Configure portrait and landscape layouts independently. In a call, move audio to the phone and choose a shared screen or camera.
- **Standalone** connects directly to other phones and Windows clients. Send text, voice, photos and files, join a group call or share your screen. File transfers require consent.

[Set up Orbit 3.0](docs/orbit-3.md) · [Report a bug](https://github.com/BYlbyshik/orbit-launcher/issues/new?template=bug.yml)

## Game Mode (Beta)

Press **Ctrl+Alt+F9** or choose **Games** in the footer. Launch a Steam game, an app or an ImLauncher action, customize the dashboard and open the in-game controls with **Ctrl+Alt+F8**. Choose **Exit to Windows** to leave. Start with a borderless window when using the overlay. Game Mode is optional.

**Appearance → Widgets** shows a live preview of your clock, photo and first visible metric. Resize the clock and photo independently and choose which part of the picture stays in view. On smaller displays, use the page counter or mouse wheel to browse longer sets of metrics.

![Game Mode on an 800 × 540 display with a photo, clock and five metrics](docs/screenshots/game-widgets.png)

### Windows call settings and WebView2

To hide or restore the floating speaker list, use **⋯** beside your profile or the in-call actions menu. This preference also appears in **Voice settings → Overlay** and persists across calls.

In **Call settings → Screen sharing**, adjust the volume of the selected presentation separately from voices. The default is 32%. Turn on **Listen in background** to hear a preview or keep listening while the call is minimized. With updated Windows peers, a hidden viewer requests audio alone. Older senders may still need video. **Hide presentation** stops both tracks for the desktop viewer. These controls are also available directly on the video.

Calls in Messenger and Complete use the [Microsoft Edge WebView2 Runtime](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution). Setup includes the Microsoft bootstrapper and offers to download the runtime if it is missing. For offline PCs, install Microsoft's Evergreen Standalone Installer first. If the runtime is already installed and calls still fail, open **How to fix → Copy diagnostics** in Orbit. The call browser stores its profile under the current Windows user, independently of the installation drive.

## Build from source

The standard build includes LAN messaging, the mobile assistant and Game Mode. To build the complete network features in the official packages, see the [Transport 3.0 source](Transport/core) and [build instructions](Transport/README.md#local-build) for Windows and Android.

On Windows with the .NET 8 SDK installed:

```powershell
dotnet build -c Release
.\Build-Installer.ps1
```

The installer build downloads and validates the signed Evergreen bootstrapper on first use. Unattended installs leave WebView2 alone unless you pass `--with-webview2` alongside `--quiet`. Exit code 2 in this mode means Orbit installed but the runtime could not be confirmed.

The installer is written to `dist/Orbit-Setup-x64.exe`. To regenerate the documentation screenshots from the repository root:

```powershell
.\bin\Release\net8.0-windows10.0.19041.0\Orbit.exe --preview docs\screenshots\workspace.png docs-workspace
.\bin\Release\net8.0-windows10.0.19041.0\Orbit.exe --preview docs\screenshots\monitoring.png docs-monitoring
```

Orbit stores settings in `%LOCALAPPDATA%\OrbitLauncher\settings.json`. To uninstall, use **Orbit → Settings → System** or the Windows installed apps list. Personal settings are kept for a future reinstall.

---

## 🥔 [Bulba Launcher](https://github.com/BYlbyshik/Bulba-Launcher)

**[Download for Windows](https://github.com/BYlbyshik/Bulba-Launcher/releases/latest/download/Bulba-Launcher.exe) · [Download for Android](https://github.com/BYlbyshik/Bulba-Launcher/releases/latest/download/Bulba-Launcher.apk)**

Browse, install and update BYlbyshik apps from one catalog. Each app also remains available on its own release page.
