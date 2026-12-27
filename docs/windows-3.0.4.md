# Orbit 3.0.4 for Windows

[Install Orbit for Windows x64](https://github.com/BYlbyshik/orbit-launcher/releases/download/v3.0.4/Orbit-Setup-x64.exe) · [Stable Android app](https://github.com/BYlbyshik/orbit-launcher/releases/download/v3.0.3/Orbit-Mobile.apk) · [Android Preview 2](orbit-mobile-3.0.4-preview.md)

## Update an existing installation

Open **Настройки → Обновления → Проверить сейчас** in the installed app. You can also run the installer directly. It updates your registered Orbit installation and keeps your settings. If you have been testing the standalone Windows preview, close it before starting the installed app. Preview settings stay in their own profile.

## Settings and apps

Use the settings search to jump to a control. Compare portrait and landscape layouts in the phone preview. Preview palette changes and undo a color before saving. The dock checks for existing Steam and AURA windows when restoring background apps.

## Game Mode (Beta)

Press **Ctrl+Alt+F9**. In **Настройки → Тема и вид**, select **Жидкое стекло · Рубин** and save. Use the same panel to change the layout, scale and glow. The library stays beside the selected game. On wide screens the player and system metrics share a row. **Ctrl+Alt+F8** opens the in-game controls.

![Ruby theme with a fictional ringed planet game, library, player and system gauges](screenshots/preview-2-game.png)

## Choose a connection

| Goal | Where to start |
| --- | --- |
| Message someone on your LAN or existing VPN | Open **Чаты → +**. Find a nearby contact or exchange contact codes. |
| Talk directly over different internet connections | Open **Прямая связь → Пригласить**, enable **Через интернет**, then select **Получить код**. Your friend selects **У меня есть код** and returns the response. Compare the three verification groups together. |
| Connect PCs for a game | Open **Сети**. Create a network, join by private invitation or request access to a friend’s visible network. |

![Chat list, conversation and participants in a single window](screenshots/preview-2-chats.png)

Use Windows 3.0.4 on both PCs for network discovery. If you choose to show your network, online LAN contacts and your verified direct peer can see its name. Approving a request sends connection details through the existing conversation. Both people still verify the connection and choose permissions. Optional bot coordination supports invitations and reconnects.

Select **Только чат** to keep messaging without VPN access. To play over the virtual network, both people grant VPN permission and enable VPN on their own PC. You can revoke a single participant’s VPN access while keeping the chat connected. Use **Мои сети** to switch between saved profiles. Switching disconnects the current network. One network can be active at a time.

![A friend’s network and the request to join](screenshots/preview-2-networks.png)

## Testing scope

The local checks used two isolated clients on one PC, simulated network adapters, a local bot fixture and synthetic call media. Game Mode checks covered compact and ultrawide layouts, controller input, launch retries and keeping a call connected when returning to Windows. Connections across different providers, physical VPN adapters, live bots and performance during demanding games still need field testing. Mobile group networks are available separately in Android Preview 2.

[Report an issue](https://github.com/BYlbyshik/orbit-launcher/issues/new?template=bug.yml) with your display size or network type and the step that failed. Remove codes, contact names, IP addresses, bot tokens and message contents.

## Build the installer

Follow the [Transport prerequisites](../Transport/README.md) and run these commands from the repository root in PowerShell.

```powershell
.\Transport\Build-Core.ps1 -Desktop -Test
.\Build-Installer.ps1 -WithTransport
```
