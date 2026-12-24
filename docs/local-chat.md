# Orbit 2.1 network preview

Open **Chats** from the dock, launcher, or **Ctrl+Alt+M**. Enable the network on both PCs and exchange contact codes over a channel where you already know each other. Paste the friend's code in **Add contact**. A chat widget can open the contact list, open a conversation or call a selected contact directly. The widget shows confirmed presence.

Orbit tries the addresses in a contact card concurrently and uses the first route that authenticates. The Windows app detects adapter address changes while the network is enabled. A connection from a paired peer can refresh its reachable address during a session. If neither device can reach the other after an address change, exchange the current contact codes again to keep using the same conversations.

The text transport supports direct IPv4 connections on a local network or on existing VPN adapters, including Tailscale and Radmin VPN when the peers can reach one another. It listens on TCP 32718 on eligible interfaces while enabled. Windows Firewall and the VPN's network rules must allow traffic from the intended peers. Orbit does not modify those rules.

Each code contains a device's public certificate fingerprint and current addresses. The fingerprint is the persistent ID for that Windows profile. Both ends verify the other device's certificate before exchanging messages. Only devices added as contacts can send messages. The private key is kept in the current user's Windows certificate store. Chat history stays in the Orbit profile on each PC. The preview has no public directory or relay.

## Group conversations

Use **Add group** to select between two and seven contacts. Invitees can accept or decline. To receive messages directly from every participant, add each other as contacts. A failed delivery shows the number of participants still pending. Retrying sends to the remaining recipients and preserves the message ID.

## Calls

Open a personal conversation and select the call button. The other contact must accept before either side starts its media session. Both peers can switch microphones and speakers, adjust input gain and noise reduction, configure a function key for push-to-talk or mute, change voice pitch, enable a speaking overlay, and turn their camera on or off.

Use **Share screen** and select a screen or window in the capture picker. The 720p at 30 fps and 1080p at 60 fps presets set capture and sending limits. Actual quality depends on the selected source, bandwidth, and hardware. Screen sharing does not send system audio. The WebRTC media connection is direct and needs a route that can carry its traffic. A working text connection alone does not establish a media route.

This is a development preview. Group calls and session-based remote assistance are planned for 2.1. Physical microphone, camera, and screen capture tests across separate LAN and VPN PCs are still pending.
