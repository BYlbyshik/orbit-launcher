# Orbit 2.1 network preview

Open **Chats** from the dock, launcher, or **Ctrl+Alt+M**. Change or disable the global chat shortcut in Orbit’s **System** settings. Enable the network on both PCs and exchange contact codes over a channel where you already know each other. Paste the friend's code in **Add contact**. A chat widget can open the contact list, open a conversation or call the selected person or group. The widget shows confirmed presence.

Orbit tries the known addresses concurrently and selects the first route that authenticates. The Windows app detects adapter address changes while the network is enabled. Connections from paired peers refresh their reachable address during a session. A new code can also contain the device's Tailscale MagicDNS name. This gives another way to connect when an IP changes if both devices can resolve each other through their tailnet. When neither side can reach the other, exchange current contact codes to keep using the same conversations.

The text transport supports direct IPv4 connections on a local network or on existing VPN adapters, including Tailscale and Radmin VPN where the peers can reach one another. It listens on TCP 32718 on eligible interfaces while enabled. Windows Firewall and the VPN's network rules must allow traffic from the intended peers. Orbit does not modify those rules.

Each code contains a device's public certificate fingerprint and current addresses. The fingerprint is the persistent ID for that Windows profile. Both ends verify the other device's certificate before exchanging messages. Only devices added as contacts can send messages. The private key is kept in the current user's Windows certificate store. Chat history stays in the Orbit profile on each PC.

## Nearby contacts

In **Chats**, choose **Nearby contacts** and turn on search on both PCs. Orbit advertises the chosen profile name and a rotating nearby code on the local IPv4 segment. The permanent contact code is exchanged directly over an authenticated connection after both people confirm the same pairing code. Compare the pairing code in person or over a channel where you already know the other person.

Switch search off or close the discovery window to stop advertising and cancel pending pairing requests. Contacts who already know one another can use nearby search to recover an address that changed. The app still verifies the known certificate before using the advertised route.

Nearby search uses IPv4 multicast on UDP 32719 and direct pairing on TCP 32719. It requires a local network that allows those connections. Contact codes and the Tailscale route remain available for networks without multicast.

## Groups and calls

Use **Add group** to select between two and seven contacts. Invitees can accept or decline. Each pair of participants needs to add one another as contacts to exchange text and media directly. A failed text delivery shows the number of participants still pending. Retrying sends to the remaining recipients and preserves the message ID.

Select the call button in a personal conversation or group. Incoming participants must accept. In a group call, people can join as the others speak or leave independently. Participants can switch microphones and speakers, adjust input gain and noise reduction, record a chosen key or combination for push-to-talk or mute, change voice pitch, enable a speaking overlay, and turn their camera on or off.

Open **Voice settings** in Chats or in the dock button’s context menu to set voice preferences before a call. While a call is active the dock button opens it, and its context menu offers microphone and hang-up controls. Voice shortcuts work while the call is open, including when its window is minimized.

Use **Share screen** and select a screen or window in the capture picker. The 720p at 30 fps and 1080p at 60 fps presets set capture and sending limits. You can change presets while sharing the same display. Actual quality depends on the selected source, bandwidth, and hardware. Screen sharing does not send system audio. The WebRTC media connection is direct. A working text connection alone does not establish a media route.

When a call link drops, compatible Orbit clients try to reconnect for up to 50 seconds. Camera and screen sharing remain selected within the call. In a group, reconnecting one participant leaves other links open.

## Remote assistance

In a personal call, select **Ask for help**. The other participant can agree. Both can then open Windows Remote Assistance and finish setting up the session. Either person can revoke the Orbit request before opening Windows Remote Assistance. Breaking the call connection also revokes the Orbit request. Windows handles access to the screen, a separate grant for control, and ending the session. Windows Remote Assistance must be available and enabled on the PC being helped.

This is a development preview. Physical microphone, camera, screen capture, and remote assistance tests still need separate Windows PCs. A direct media route must also be verified for each intended VPN.
