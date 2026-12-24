# Orbit 2.1 local chat preview

Open **Chats** from the dock, launcher, or **Ctrl+Alt+M**. Enable the network on both PCs and exchange contact codes over a channel where you already know each other. Paste the friend's code in **Add contact**. A widget can open the contact list or a specific conversation.

The prototype supports direct IPv4 connections on a local network or on existing VPN adapters, including Tailscale and Radmin VPN when the peers can reach one another. It listens on TCP 32718 on eligible interfaces while enabled. Windows Firewall and the VPN's network rules must allow traffic from the intended peers. Orbit does not modify those rules.

Each code contains a device's public certificate fingerprint and current addresses. The fingerprint is the persistent ID for that Windows profile. Both ends verify the other device's certificate before exchanging messages. Only devices added as contacts can send messages. The private key is kept in the current user's Windows certificate store. Chat history stays in the Orbit profile on each PC.

Orbit tries the addresses in a contact card concurrently and uses the first authenticated route that connects. If all of a friend's addresses change, paste their new code to update the routes while keeping the same conversation. Toggle the network off and on to refresh the local addresses in your own card. The preview has no public directory or relay.

## Voice and screen sharing

The voice overlay design uses a compact participant list, an active-speaker indicator and mute state. Production voice controls will include microphone and output selection, input gain, adjustable noise suppression, push-to-talk and mute keybinds, and an optional basic voice changer with pitch and effect strength.

Group calls, webcams, and configurable screen sharing are separate milestones. The initial screen-share target is 720p at 30 fps, with 1080p at 60 fps where the connection and hardware support it. Remote assistance will require an explicit session approval, a separate grant for control, a visible session indicator, and an immediate disconnect control.
