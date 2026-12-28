# Orbit 3.0.7 · Windows networks

Update **each Windows PC** from **Settings → Updates → Check now** (`Настройки → Обновления → Проверить сейчас`). The Windows installer is [Orbit-Setup-x64.exe](https://github.com/BYlbyshik/orbit-launcher/releases/download/v3.0.7/Orbit-Setup-x64.exe).

## One administrator per network

![The administrator's network view with two fictional participants](screenshots/3.0.7-admin.png)

The creator approves requests, invites people and removes members. Open **Networks → Add member** (`Сети → Добавить участника`) to send a private invitation. Exchange the answer and compare the verification code over an independent channel. The other person can decline.

- **Remove from network…** (`Исключить из сети…`) in the member menu revokes membership. The administrator's PC disconnects immediately. Other devices enforce the decision as they receive the signed update. Isolated peers can keep talking until then.
- **Forget on this PC…** (`Забыть на этом ПК…`) only removes your local connection. **Disconnect** (`Отключиться`) takes this PC offline. Deleting the administrator's network profile destroys its local administration key. Use **Disconnect** for a temporary absence.
- **Allow VPN** (`Разрешить VPN`) applies to your PC and the selected member. Both people must grant access and enable the adapter to play over IP. Chat, calls, screen sharing and file offers work in **Orbit only** (`Только Orbit`).

## Keep playing when the creator goes offline

![A member can connect to an existing participant without inviting outsiders](screenshots/3.0.7-member.png)

Suppose Alex created the network and admitted Jo and Sam. Jo and Sam need to approve their own connection once. With Alex online they can use **Through mutual friends → Connect** (`Через общих друзей → Связаться`) if both have enabled introductions. With Alex offline, one can use **Member code** (`Код для участника`) and the other **Enter code** (`Ввести код`). This code only connects current members. Compare the verification code, then choose access on each PC.

Open **Networks → Coordination** (`Сети → Координация`) on **Jo's and Sam's PCs**. See the [bot setup guide with screenshots](bots-ru.md).

1. Connect a dedicated Telegram bot on each PC. Keep the two tokens private. See [bot setup](../Transport/README.md#optional-private-bot-coordination).
2. Enable **Automatically pair verified devices** (`Автопривязка подтверждённых устройств`) on both PCs or choose **Request pairing** (`Запросить привязку`) on one and **Accept pairing** (`Принять привязку`) on the other while connected. Orbit exchanges the bot details through the verified connection. Check that the device appears as paired on both sides. A bot invitation already initiates pairing after approval.
3. Enable **Start coordination with Orbit** (`Запускать координацию вместе с Orbit`) on both if you want to restore the active network after restarting Orbit. The coordinator needs to be running, with working access to Telegram.
4. Jo and Sam can now reconnect without Alex. Orbit checks which paired devices respond and exchanges fresh connection details. It keeps existing VPN restrictions. If the adapter was stopped, turning it on is a separate action.

**Pause** (`Пауза`) stops automatic attempts for one device. **Unpair** (`Отвязать`) removes the binding. Enabling automatic pairing again will not silently undo an explicit unlink. Pair manually to restore it.

After a network interface change, Orbit waits briefly for the new route and retries eligible offline devices. **Retry** (`Повторить`) retries one friend. When two users share a name, compare the ID beside the name with **My ID** (`Мой ID`) on the other PC. Reopening a saved room preserves the device identity. A new profile creates a different identity and needs separate approval.

Only previously verified, mutually paired devices can reconnect this way. A link from each person to the creator alone is insufficient. The bots exchange coordination data. Media, files and game traffic need a working direct path. If your routers prevent one, coordination alone cannot relay that traffic. See [connection modes and group calls](connections-3.0.6.md).

## Upgrading an existing room

The creator's profile upgrades locally. Other PCs may show **Confirm membership after the update** (`Подтвердите участие после обновления`). Keep the original profile and exchange fresh codes with the creator once. Confirm on both PCs. If a previously connected pair still needs verification, reconnect them once too. Their chat identities and history remain in Orbit.

The managed room handshake requires compatible peers. Older Windows and Android builds cannot join these upgraded rooms. Existing LAN chat is separate. This release updates Windows only.
