# Orbit 2.1 network preview

Open **Chats** from the dock, launcher, or **Ctrl+Alt+M**. Change or disable the global chat shortcut in Orbit’s **System** settings. Enable the network on both PCs and exchange contact codes over a channel where you already know each other. Paste the friend's code in **Add contact**. A Chat widget can open all chats, open one conversation, or call the chosen person or group. Use **Configure chat** in the widget menu to choose its main action. That menu also gives you the other action. The widget shows confirmed presence or a confirmed participant count. In a quick-call widget, the main button returns you to an active call with the same person or group. Visible widgets and the chat window share presence checks, which pause in fullscreen mode.

Orbit tries the known addresses concurrently and selects the first route that authenticates. Orbit updates affected bindings when Windows reports an adapter change and keeps working listeners on the other interfaces. If Windows has no eligible IPv4 address, Chats shows that it is waiting for LAN or VPN. The network setting stays enabled, and queued messages can resume when an adapter returns. Already paired devices exchange their current LAN and VPN addresses over an existing authenticated connection. Orbit temporarily remembers these alternatives and authenticates a new connection to the same contact before using it. This lets a contact keep the same conversation if the original route goes away after a new one has been shared. A new code can also contain the device's Tailscale MagicDNS name. This gives another way to connect when an IP changes if both devices can resolve each other through their tailnet. When neither side can reach the other, exchange current contact codes to keep using the same conversations.

The text transport supports direct IPv4 connections on a local network or on existing VPN adapters, including Tailscale and Radmin VPN where the peers can reach one another. It listens on TCP 32718 on eligible interfaces while enabled. Windows Firewall and the VPN's network rules must allow traffic from the intended peers. Orbit does not modify those rules.

Each code contains a device's public certificate fingerprint and current addresses. The fingerprint is the persistent ID for that Windows profile. Both ends verify the other device's certificate before exchanging messages. Only devices added as contacts can send messages. The private key is kept in the current user's Windows certificate store. Chat history and messages waiting to send stay in the Orbit profile on each PC.

You can write to existing contacts and groups while the network is off. Orbit saves the message before clearing the composer and retries after the network is available. The chat shows whether the message is queued or acknowledged. Right-click a queued message to try again or cancel further attempts.

## Nearby contacts

In **Chats**, choose **Nearby contacts** and turn on search on both PCs. Orbit advertises the chosen profile name and a rotating nearby code on the local IPv4 segment. The permanent contact code is exchanged directly over an authenticated connection after both people confirm the same pairing code. Compare the pairing code in person or over a channel where you already know the other person.

Switch search off or close the discovery window to stop advertising and cancel pending pairing requests. Contacts who already know one another can use nearby search to recover an address that changed. The app still verifies the known certificate before using the advertised route.

Nearby search uses IPv4 multicast on UDP 32719 and direct pairing on TCP 32719. It requires a local network that allows those connections. Contact codes and the Tailscale route remain available for networks without multicast.

## Groups and calls

![Orbit call window with fictional contacts](screenshots/call.png)
![Orbit call window in its compact layout](screenshots/call-compact.png)
![Orbit voice overlay with fictional contacts](screenshots/voice-overlay.png)

Use **Add group** to select between two and seven contacts. Invitees can accept or decline. Each pair of participants needs to add one another as contacts to exchange text and media directly. Queued group messages show the number of people still waiting. Retries reuse the same message ID and only send to people who have not acknowledged it. If someone has declined the group or left, their device can close its part of the delivery and Orbit shows how many recipients did not receive the message.

Select the call button in a personal conversation or group. Incoming participants must accept. In a group call, people can join as the others speak or leave independently. Open the group conversation or its call widget and select **Call** to rejoin an ongoing call. Orbit checks the group's reachable contacts for an active session before starting a new one. Participants running this preview can keep a group call going after its initiator leaves.

Participants can switch microphones and speakers, adjust input gain and noise reduction, record a chosen key or combination for push-to-talk or mute, change voice pitch, enable a speaking overlay, and turn their camera on or off. Selecting a different camera while broadcasting switches it in the current call. If the replacement fails, Orbit keeps the working camera. When the microphone is unplugged, Orbit marks the voice stream muted and offers to reconnect it from the call. Strong noise reduction has an adjustable threshold and holds through short pauses in speech. Muting or releasing push-to-talk closes the input and clears the voice effect buffer before transmission resumes.

Open **Voice settings** in Chats or in the dock button’s context menu to set voice preferences before a call. While a call is active the dock button opens it, and its context menu offers microphone and hang-up controls. Incoming calls show a small card on the active monitor while you work in another app. You can answer from the card or the dock. The chat shortcut opens an incoming call when one is waiting. The **System** settings let you disable the card or allow it over fullscreen windows. Voice shortcuts work while the call is open, including when its window is minimized. The call controls stay visible while the video area, quality report or settings scroll. Voice settings group devices and screen quality, voice processing, and shortcuts. In the separate voice settings window, start the microphone check to compare input and processed levels. Turn on monitoring to hear the current effects through the selected output. The check runs locally and stops when the window is minimized or closed.

Open **More → Settings → Toolbar** to choose adaptive labels, icons, or visible labels and pin the actions you use most. The microphone and hang-up stay on the main toolbar, while other actions stay available in **More**. If audio needs attention, the overflow button is marked **Audio**.

In **Overlay**, choose the active application's monitor or the monitor where the call window is located, then choose a corner, size, and opacity. Show every participant or just the current speakers. The speaker indicator holds briefly through a pause and clears when the microphone is muted. The overlay stays click-through so you can keep using the app underneath. Settings apply during a call and are saved for future calls.

Use **Share screen** and select a screen or window in the capture picker. The 720p at 30 fps and 1080p at 60 fps presets set capture and sending limits. You can change presets while sharing the same display. Actual quality depends on the selected source, bandwidth, and hardware. Screen sharing does not send system audio. The WebRTC media connection is direct. A working text connection alone does not establish a media route. During call setup and reconnection, Orbit offers WebRTC recently authenticated IPv4 alternatives for peers that are reachable on several interfaces. This lets calls try a LAN or VPN interface even when the corresponding local name is unavailable.

**Screen sharing priority** defaults to text detail for 720p and smooth motion for 1080p. You can select either priority for both presets and switch while sharing. The quality panel shows the measured capture rate when reported by WebRTC, the outgoing stream's frame rate and resolution, and whether the encoder is limited by bandwidth or processing capacity.

Open **Connection quality** in a call to check the selected media route, transport, round-trip delay, packet loss and the actual frame size, frame rate and bitrate for each participant’s camera and screen. The panel reads the selected WebRTC candidate pair while it is visible. **Media interface** identifies the local adapter when WebRTC exposes its address. If it only exposes the peer address, **Windows route** shows which adapter the Windows routing table would use for that address. Diagnostics stay on the local PC, addresses stay off the screen, and rate and packet loss samples restart when the selected media route changes. Check the receiving participant’s panel while the shared screen is moving to compare 720p30 and 1080p60. In group calls, Orbit shares the outgoing screen bitrate budget among active links and adjusts the limits when people join or leave.

When a call link drops, compatible Orbit clients try to reconnect for up to 50 seconds. Camera and screen sharing remain selected within the call. Receiving participants see a reconnecting state in place of interrupted video until the stream resumes. In a group, reconnecting one participant leaves other links open.

## Remote assistance

In a personal call, select **Ask for help** and wait for the other person to accept. On the PC being helped, open Windows Remote Assistance and save a password-protected invitation as a file. Use **Send invitation** in Orbit to pass the file directly to the helper. The helper opens it from the call and enters the password shown by Windows. The invitation is exchanged separately from the chat history.

Either person can revoke a pending request or select **End assistance** after opening Windows Remote Assistance from Orbit. Orbit clears pending invitation data and requests closure of the Windows process it started. Leaving the call or losing the connection also requests closure. If Windows blocks closure, or if you opened assistance separately, use the Windows controls to end it. When Windows requests elevation, confirm or cancel in its own system prompt.

The Windows consent prompts grant screen viewing and control separately. Use the Windows controls to withdraw control while continuing to share the screen. Windows Remote Assistance must be available and enabled on the PC being helped.

This is a development preview. Physical microphone, camera, screen capture, and remote assistance tests still need separate Windows PCs. A direct media route must also be verified for each intended VPN.
