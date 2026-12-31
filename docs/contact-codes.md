# One contact code for LAN and Internet

Orbit 3.0.22 adds an optional self-hosted rendezvous service. Friends exchange one card per device. Both people must approve the other's card. The service helps them set up a direct connection without a Telegram bot, network administrator or VPN adapter.

## Choose a server

The server operator downloads [Orbit Coordinator for Windows or Linux](https://github.com/BYlbyshik/orbit-launcher/releases/tag/v3.0.22) and follows the [server guide](../Coordinator/README.md). Only the operator runs this program. There is no public Orbit endpoint configured by default.

Use the same HTTPS origin on both devices, such as `https://orbit.example.org:8443`. Check that `https://orbit.example.org:8443/v1/health` returns `orbit-coordinator/1`. Enter just the origin in Orbit. For a literal IP the certificate must be valid for that IP and trusted on both devices. A hostname is usually easier. HTTP on a loopback IP is for single-machine testing only.

- **Windows Messenger or Complete** — enter a domain or IP and optional port during the first interactive installation. HTTPS is assumed. The installer stores only the requested address. Orbit checks it when you first request a code. Existing users can go to **Chats → + → Chat coordinator** or the profile menu to check, change or disable it. Silent updates leave this setting alone.
- **Android Messenger, Complete or Classic** — open **Chats → ⋯ → Coordinator**, enter the HTTPS address and tap **Check and save**. The lightweight Assistant edition does not have a chat account.
- **LAN only** — leave the address blank and enable LAN. Existing `orbit-chat1:` codes still work. Windows also offers a LAN-only copy action while both routes are configured.

## Connect a friend

1. On Windows choose **Chats → + → Copy my code**. On Android choose **My code → Copy**. When the coordinator is configured the code starts with `orbit-chat2:`. Share it privately.
2. Exchange codes in both directions. Use **Add contact** on Windows or **+ Contact** on Android. A new server suggested by a card needs explicit approval. Check both the device ID and key fingerprints with your friend through an independent trusted channel. Confirm on each device.
3. Open the saved conversation on both sides. Orbit checks for an authenticated local or existing Orbit route first. If needed, it requests a direct Internet connection. Leave both clients open while it connects. The direct panel supports one selected contact at a time.
4. To replace a trusted key, verify the change with your friend first. Forget the old binding or remove the contact and repeat the exchange. Changing servers requires matching settings on both devices, then a new exchange. Blocking or removing a contact revokes direct access.

## What to expect

Windows peers use the existing chat identity and history. For a direct session involving Android, Orbit opens its live Internet panel from the contact. That panel has a separate transcript. A long press on Android opens the saved LAN history. Approving a card does not grant system network access. The existing network membership, optional bot recovery and VPN controls are separate.

Only connection offers, replies and verification data go through the coordinator. Clients protect them with a key derived locally from the exchanged device keys. The card contains public keys or fingerprints, a display name, server address and optionally LAN addresses. It is not a password. Keep the whole card private. The server sees source IPs, timing, sizes and opaque mailbox handles. It could interrupt or delay connections. An Internet connection attempt also uses Google STUN for external address discovery. See [server visibility and retention](../Coordinator/README.md#what-the-server-can-see).

A running direct connection can survive a coordinator outage. A new connection or route recovery may need the server again. This is a rendezvous service only. It cannot guarantee a path between networks with restrictive NAT or blocked UDP. If setup fails, check the health URL from each network, the origin, the contact fingerprints and whether both devices have selected one another. Use an existing LAN or VPN route if direct connectivity is unavailable.
