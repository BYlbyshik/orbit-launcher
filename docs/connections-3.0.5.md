# Orbit 3.0.5 · Chats and networks

[Windows x64 installer](https://github.com/BYlbyshik/orbit-launcher/releases/download/v3.0.5/Orbit-Setup-x64.exe) · [Android Preview 1](https://github.com/BYlbyshik/orbit-launcher/releases/tag/android-3.0.5-preview.1)

## One conversation list

Open **Chats**. The green dot indicates an active connection. The subtitle identifies a local contact or the network you share. Search by name and select a conversation. Use the phone, camera or display buttons beside the name. Use the paperclip to offer a file. The recipient chooses whether to accept. Leaving the conversation keeps the call open.

![Windows conversation with a local friend and an Orbit network participant](screenshots/3.0.5-chats.png)

## Choose what to share

| What you want to do | How to connect |
| --- | --- |
| Message someone on your LAN | Use **Chats → +**. Exchange contact codes or search nearby. |
| Talk across different internet connections | Open **Networks → Connect a friend**. Use **Over the internet**, exchange the invitation and response and compare all three verification groups. |
| Chat, call, show a screen or send files | Choose **Orbit only**. Both peers need compatible builds for media on a named network. |
| Play a LAN game | Both players grant each other VPN access and enable **Full VPN**. Connect by the host's Orbit IP. |
| Chat or call in a local group with both LAN and VPN contacts | Enable local chats, add the participants as contacts and use **Chats → + → Create group**. The group uses authenticated local routes, including an active Orbit VPN. |

Group calls require reachable paths between the participating devices. With the adapter off, an Orbit-only conversation provides individual calls. VPN grants are independent for each pair. A route to a friend's computer can expose services listening on that address. Keep your firewall enabled. Games relying exclusively on LAN broadcast discovery may require manual IP entry. Orbit does not reroute general internet traffic.

## Stay connected when the founder leaves

1. Create a named network. Establish the initial connections with both friends. A nearby contact can use the existing LAN chat to request access.
2. The two friends allow introductions within that network. In **Through mutual friends** one selects **Connect**, the other accepts.
3. Compare the verification groups with each other over a trusted channel. Approve only the intended peer. For games both players enable VPN and allow the other device.
4. Once the new pair is online, the founder can disconnect. The pair carries its own traffic. If both go offline, reconnect by invitation or configured coordination. An existing game server must still be running on a reachable computer.

![Remote players can connect through a mutual friend](screenshots/3.0.5-introductions.png)

## Privacy and updates

The Windows installer upgrades the registered installation. Windows local chat profiles migrate to protection tied to your current Windows account. Older Orbit releases cannot open the migrated file. Read [storage and rollback instructions](local-chat.md) before updating if you need to return to a previous version. Files you explicitly save, cached attachments and separate route hints do not receive that protection. Private Orbit conversations keep session text in memory.

LAN messages use mutually authenticated TLS. Orbit Transport protects packets with AES-GCM. Voice, video and shared screens use WebRTC. Keep invitations, verification codes, contact data and bot credentials out of screenshots and issue reports.

## Android

Install **Orbit-Mobile-3.0.5-Preview.1.apk** on Android 8 or later, arm64-v8a or x86_64. This build updates the previous preview profile and installs alongside [stable Android 3.0.3](https://github.com/BYlbyshik/orbit-launcher/releases/download/v3.0.3/Orbit-Mobile.apk). The preview has its own identity and contacts. Android requires separate system consent to start a VPN.

## Test coverage

Local tests used disposable profiles, a Windows WebView2 pair, an Android 14 emulator, synthetic audio and screen tracks, and three independent network engines with simulated adapters. Real game traffic across two internet providers and hardware capture devices still require field testing.
