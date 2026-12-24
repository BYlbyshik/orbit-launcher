# Orbit 2.1 network preview

Open **Chats** from the dock, launcher, or **Ctrl+Alt+M**. Enable the network on both PCs and exchange contact codes over a channel where you already know each other. Paste the friend's code in **Add contact**. A chat widget can open the contact list, open a conversation or call the selected person or group. The widget shows confirmed presence.

Orbit tries the known addresses concurrently and selects the first route that authenticates. The Windows app detects adapter address changes while the network is enabled. Connections from paired peers refresh their reachable address during a session. A new code can also contain the device's Tailscale MagicDNS name. This gives another way to connect when an IP changes if both devices can resolve each other through their tailnet. When neither side can reach the other, exchange current contact codes to keep using the same conversations.

The text transport supports direct IPv4 connections on a local network or on existing VPN adapters, including Tailscale and Radmin VPN where the peers can reach one another. It listens on TCP 32718 on eligible interfaces while enabled. Windows Firewall and the VPN's network rules must allow traffic from the intended peers. Orbit does not modify those rules.

Each code contains a device's public certificate fingerprint and current addresses. The fingerprint is the persistent ID for that Windows profile. Both ends verify the other device's certificate before exchanging messages. Only devices added as contacts can send messages. The private key is kept in the current user's Windows certificate store. Chat history stays in the Orbit profile on each PC.

## Groups and calls

Use **Add group** to select between two and seven contacts. Invitees can accept or decline. Each pair of participants needs to add one another as contacts to exchange text and media directly. A failed text delivery shows the number of participants still pending. Retrying sends to the remaining recipients and preserves the message ID.

Select the call button in a personal conversation or group. Incoming participants must accept. In a group call, people can join as the others speak or leave independently. Participants can switch microphones and speakers, adjust input gain and noise reduction, configure a function key for push-to-talk or mute, change voice pitch, enable a speaking overlay, and turn their camera on or off.

Use **Share screen** and select a screen or window in the capture picker. The 720p at 30 fps and 1080p at 60 fps presets set capture and sending limits. Actual quality depends on the selected source, bandwidth, and hardware. Screen sharing does not send system audio. The WebRTC media connection is direct. A working text connection alone does not establish a media route.

## Remote assistance

In a personal call, select **Ask for help**. The other participant can agree. Both can then open Windows Remote Assistance and finish setting up the session. Windows handles access to the screen, a separate grant for control, and ending the session. Windows Remote Assistance must be available and enabled on the PC being helped.

This is a development preview. Physical microphone, camera, screen capture, and remote assistance tests still need separate Windows PCs. A direct media route must also be verified for each intended VPN.
