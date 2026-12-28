# Orbit Mobile 3.0.4 Preview 2

This Android build runs alongside the stable app. The preview has its own contacts, settings and network identity. It supports Android 8 or later on arm64-v8a and x86_64 devices. Existing stable profiles and their update channel are unchanged.

[Get the APK from GitHub Releases](https://github.com/BYlbyshik/orbit-launcher/releases/tag/android-3.0.4-preview.2)

<p>
  <img src="screenshots/mobile-3.0.4-home.png" height="420" alt="The three connection choices on an Android emulator">
  <img src="screenshots/mobile-3.0.4-direct.png" height="420" alt="Direct invitation controls at a phone width of 360 pixels">
</p>

## Pick a connection

The main screen has three destinations. Pairing with a PC is optional.

- **Chats** opens your independent contact list for an existing LAN or VPN.
- **Direct connection** lets two devices send messages, voice notes and files, or make a call. Create an invitation on one device, return the answer and check all three groups of symbols together. Select **Over the internet** on both devices for different networks. The STUN service learns the requesting address and port.
- **Networks** opens saved PC and phone networks. Use the same Windows and Android preview generation for friend discovery. To create a network, name it and choose whether connected friends can see its name. For a private network, turn visibility off and send an invitation directly. Treat codes as private.

Friends can request access through an existing direct conversation or a local contact. Orbit sends the network invitation and response after approval. Always compare the verification text with your friend before you confirm. Pick **Chat only** for messaging alone. Choose **Chat and VPN access** only for participants you want to connect over IP.

## VPN and saved profiles

Grant access to each person separately. Both participants enable VPN on their own devices. Android shows its VPN approval prompt when required. An existing VPN may be disconnected by Android. Orbit requests routes to individual approved peer addresses. VPN permissions can be changed through **Access**. If the set of connected routes changes, review the participants and start VPN again. You can stop the service from its notification.

Use **Switch network** to create another network or return to an existing one. One network is active at a time. Android background restrictions can suspend discovery. Keep both apps open during pairing. This preview uses Orbit channels for network invitations. Telegram bot configuration remains on Windows.

## Build and test

Use the [Transport prerequisites](../Transport/README.md), Android platform 35, SDK Build Tools and a JDK. From the repository root in PowerShell, run

```powershell
.\Transport\Build-Core.ps1 -Android
.\mobile\android\Build-Preview.ps1 -Isolated -WithTransport -CheckState
```

For the cross-platform tests, prepare a disposable AOSP Android 14 test emulator named `OrbitDirect35` at 720 × 1280 with virtual cameras, no host audio and a dedicated ADB server. Install the isolated build with test permissions, set the emulator to portrait and follow the prerequisites in `tests/transport_android.py`. Use a Windows Transport host from Preview 2. Run `tests/transport_android_groups.py` first to create the synthetic mobile network, then `tests/transport_android_directory.py` with the same arguments. These tests use private in-memory invitations. Do not copy test codes or addresses into reports.

The local tests cover two-way messages with VPN off, manual invitations, automatic code exchange over a verified direct link, opening and closing the VPN interface on a disposable Android 14 emulator, a simulated peer adapter and synthetic calls. Physical phones, cross-provider NAT traversal and real game traffic need field tests.
