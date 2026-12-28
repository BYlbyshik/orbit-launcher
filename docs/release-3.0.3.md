## Direct chat on Windows and Android

Open **Direct connection** on both devices, exchange an invitation and reply privately, then compare all three code groups over a trusted channel. Confirm on both devices. Keep **Local chats** for existing contacts, groups and chat history on a reachable LAN or VPN.

- Talk by voice or video, send text, record a voice message and review it before offering it. Open accepted photos and audio in the conversation.
- Send large originals with **Choose original**. The recipient chooses where to save the file before transfer begins. For small previews, the existing 16 MiB limit applies.
- Share a Windows screen or move an active PC call to a paired Android assistant. Direct screen sharing uses microphone audio. A video call can use the phone camera or screen at a time.
- Both platforms support an optional two-device IP link with separate consent. Android requests VPN access only when you choose the IP link.

Direct media needs a reachable path between the devices. On networks that block local address discovery or use restrictive NAT, text may work while a call cannot connect. Both peers can opt into a trusted STUN server. There is no automatic traffic relay.

## Orbit Network on Windows

Create a multi-PC network, approve each pair and keep its addresses on restart. The virtual adapter is optional. Only grant network access to people you trust.

**Coordination** is off by default. It can use dedicated Telegram bots to invite a friend and reconnect approved peers. Both participants must enable backup text for that pair. Sending through a bot is an explicit action. Telegram can see bot identities, timing and message sizes. Calls, files and IP packets stay on the direct connection. Android does not host the multi-PC network or bot coordinator.

## Calls and Game Mode

- Better recovery after screen rotation and interrupted Android screen audio in local calls. You can cancel an outgoing lookup from the assistant.
- Stale widget and Island actions cannot accept a replacement call or start a new one.
- Game Mode (Beta) adds ring meters, smoother cover changes and gamepad volume controls in the AURA quick menu.

## Update

Install **Orbit-Setup-x64.exe** or **Orbit-Mobile.apk** over the previous official version. Keep your existing Android installation to preserve its local data. Windows uses WebView2. Keep Android System WebView up to date.

[Connection and privacy guide](https://github.com/BYlbyshik/orbit-launcher/blob/v3.0.3/Transport/README.md) · [Report a problem](https://github.com/BYlbyshik/orbit-launcher/issues/new?template=bug.yml)

The [Transport 3.0 source](https://github.com/BYlbyshik/orbit-launcher/tree/v3.0.3/Transport/core) and [build instructions](https://github.com/BYlbyshik/orbit-launcher/blob/v3.0.3/Transport/README.md#local-build) are available in this release. Do not post invitation codes, tokens, private addresses or personal chat details in issues.
