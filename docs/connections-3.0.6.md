# One conversation per verified friend

[Orbit 3.0.6 for Windows](https://github.com/BYlbyshik/orbit-launcher/releases/download/v3.0.6/Orbit-Setup-x64.exe) · [Android Preview 1](connections-3.0.5.md#android)

## Find a friend

Open **Chats**. Both friends should update to Windows 3.0.6. For a first connection use **Chats → +** on the LAN or **Networks → Connect a friend** over the internet. Exchange the invitation and response and check all three verification groups with your friend.

Orbit signs a fresh connection proof using the existing Windows chat certificate. The same verified profile uses one contact, nickname, unread count, message history and outbox across LAN, an approved VPN and an Orbit connection. Contact names and IP addresses never establish identity. Two profiles with identical names stay separate, including a phone with its own identity.

![A single Windows chat after LAN is switched off](screenshots/3.0.6-one-person.png)

If an older network entry has no verified association, connect the two updated clients once. Unused offline network entries remain in **Networks**. Old room text that disappeared when a 3.0.5 session closed cannot be restored. Orbit can move remaining room messages into the confirmed contact's history while they are available. See [Windows storage and rollback](local-chat.md) before downgrading.

## Start a group call

1. Confirm a connection between each pair of friends. Members of a named network can use **Networks → Through mutual friends → Connect** to meet through a mutual contact. Select **Orbit only** to leave the VPN off.
2. Open **Chats → + → Create group**. Add two to seven friends, enter a name and send invitations. Each friend accepts the group.
3. Press the phone button in the group. Each participant hears the peers they have connected to. **No contact** in the roster means that a pair still needs to connect. The host does not forward voice for unconnected participants.
4. Use the call controls to share a screen. A participant can leave without ending the conversation between remaining connected pairs.

On a mixed call, two nearby players can use their LAN while a third talks to both over Orbit. All three pairs can also use Orbit. The private WebRTC relay is created locally on demand and is scoped to one verified connection. No public media server or Windows VPN adapter is required.

## Choose a route

The contact header and group roster show the available path. Orbit prefers recently verified local connections. It tries another available path if acknowledgements stall, keeping the same message ID. File transfers still need consent. An interrupted transfer resumes from the progress the recipient confirms.

**Full VPN** adds private IPv4 connectivity for other applications and games. Each player explicitly grants access. For setup and game hosting, see the [network guide](connections-3.0.5.md#stay-connected-when-the-founder-leaves).

## Compatibility and checks

The new identity and call features require Orbit 3.0.6 on both Windows endpoints. Previous versions and the separate Android preview keep their compatible connection modes. The test suite uses disposable profiles, actual local Transport processes, WebView2, synthetic media in three Chromium pages, simulated network changes and loopback. Real hardware and conditions across separate providers may affect quality.
