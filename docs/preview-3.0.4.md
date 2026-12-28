# Orbit 3.0.4 Preview 2 for Windows

[Download the Windows x64 preview](https://github.com/BYlbyshik/orbit-launcher/releases/tag/windows-3.0.4-preview.2) · [Windows 3.0.4 installer](windows-3.0.4.md) · [Android Preview 2](orbit-mobile-3.0.4-preview.md)

Run `Orbit-3.0.4-Preview.2-x64.exe` directly. Exit any previous desktop preview first. This build shares the desktop preview profile with Preview 1 and keeps the installed app’s settings separate. Exit the installed app to test the preview dock. The interface is in Russian. The screenshots use fictional games and contacts.

## Game Mode (Beta)

Press **Ctrl+Alt+F9**. In **Settings → Theme and layout**, select **Liquid Glass · Ruby** and save. Use the same panel to change the layout, scale and glow. The library stays beside the selected game. On wide screens the player and system metrics share a row. **Ctrl+Alt+F8** opens the in-game controls.

![Ruby theme with a fictional ringed planet game, library, player and system gauges](screenshots/preview-2-game.png)

## Choose a connection

| Goal | Where to start |
| --- | --- |
| Message someone on your LAN or existing VPN | Open **Chats → +**. Find a nearby contact or exchange contact codes. |
| Talk directly over different internet connections | Open **Direct connection → Invite**, enable **Over the internet**, then select **Get a code**. Your friend selects **I have a code** and returns the response. Compare the three verification groups together. |
| Connect PCs for a game | Open **Networks**. Create a network, join by private invitation or request access to a friend’s visible network. |

![Chat list, conversation and participants in a single window](screenshots/preview-2-chats.png)

For discovery tests run Preview 2 on both PCs. If you choose to show your network, online LAN contacts and your verified direct peer can see its name. Approving a request sends connection details through the existing conversation. Both people still verify the connection and choose permissions. Optional bot coordination supports invitations and reconnects.

Select **Chat only** to keep messaging without VPN access. To play over the virtual network, both people grant VPN permission and enable VPN on their own PC. You can revoke a single participant’s VPN access while keeping the chat connected. Use **My networks** to switch between saved profiles. Switching disconnects the current network. One network can be active at a time.

![A friend’s network and the request to join](screenshots/preview-2-networks.png)

## Testing scope

The local checks used two isolated clients on one PC, simulated network adapters, a local bot fixture and synthetic call media. Game Mode checks covered compact and ultrawide layouts, controller input, launch retries and keeping a call connected when returning to Windows. Connections across different providers, physical VPN adapters, live bots and performance during demanding games still need field testing. This release has no Android update.

[Report an issue](https://github.com/BYlbyshik/orbit-launcher/issues/new?template=bug.yml) with your display size or network type and the step that failed. Remove codes, contact names, IP addresses, bot tokens and message contents.

## Build the standalone preview

Use the [Transport build prerequisites](../Transport/README.md) and run these commands from the repository root in PowerShell with the .NET 8 SDK.

```powershell
.\Transport\Build-Core.ps1 -Desktop -Test
dotnet publish Orbit.csproj -c Release -r win-x64 --self-contained true -o artifacts/preview-2 `
  -p:OrbitRuntimeVersion=8.0.34 -p:TargetLatestRuntimePatch=true -p:OrbitTransport=true `
  -p:StartupObject=Orbit.DesktopPreview -p:Version=3.0.4-preview.2 -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None
```

The executable is written to `artifacts/preview-2/Orbit.exe`. The public prerelease tag starts with `windows-` so installed clients only consider installer releases when checking for updates.
