# Reconnect Orbit devices with Telegram

After you verify a connection for the first time, Orbit remembers the network and the devices you approved. On both PCs, open **Networks → Network settings** (`Сети → Настройки сети`) and turn on **Return to this network when Orbit starts** (`Возвращаться в эту сеть при запуске Orbit`). Orbit will check those devices again at startup without asking for new codes. Starting Orbit at Windows sign-in is a separate setting.

## Choose a reconnection method

- **On the same LAN**, both devices need local chat enabled and a reachable saved contact. A saved name alone is insufficient. Orbit checks available local networks before trying the paired bots.
- **On different networks**, connect a separate Telegram bot on each PC. The bots exchange encrypted connection details to help Orbit find a new direct route after a restart, a Wi-Fi change, or a new IP address. Voice, screen sharing, and VPN traffic travel directly between devices. Both people must agree separately to fallback text delivery.
- **In a group**, pair devices that need to reconnect independently. For example, in a three-person network, the two guests should pair with each other to stay connected when the creator goes offline.

**Disconnect** (`Отключиться`) stops automatic reconnection until you reopen the network. To pause reconnection for one friend, use that member's menu. A pause applies to both local and bot-assisted recovery. Reconnecting preserves VPN permissions. Starting the VPN adapter takes a separate action.

On Windows, **Direct connection adapter** (`Адаптер прямой связи`) lets you choose Wi-Fi or Ethernet for new connections in the selected network. This setting applies only to the current PC. Reconnect for it to take effect on an existing session. A VPN policy that blocks traffic outside the tunnel still applies.

![Reconnection settings and direct connection adapter](screenshots/3.0.8-network-settings.png)

## 1. Connect your own bot

Each person should complete these steps on their own PC under **Networks → Coordination** (`Сети → Координация`).

1. Choose **Open BotFather** (`Открыть BotFather`) to open Telegram's official [@BotFather](https://t.me/BotFather).
2. Send `/newbot`, choose a name, and enter a unique username ending in `bot`.
3. Open the bot's settings in BotFather. Enable **Bot-to-Bot Communication Mode** on [both bots](https://core.telegram.org/bots/features#bot-to-bot-communication) for private exchanges.
4. Copy the token from BotFather's reply. Paste it into Orbit and choose **Connect** (`Подключить`). Wait for your bot's name and the connected status (`на связи`). **Keep the token private.** Your friend needs only their own token.

![Connecting a Telegram bot to Orbit](screenshots/3.0.8-setup.png)

<a id="proxy"></a>

### SOCKS5 and Cloudflare One Client

In Orbit for Windows 3.0.8, open **Networks → Coordination → Proxy** (`Сети → Координация → Прокси`). The setting applies only to the selected network's Telegram bot on this PC. You can set it before entering the token.

1. Choose **SOCKS5**. Enter the address and port, then fill in the separate username and password fields. Leave both credentials blank if the proxy does not require authentication.
2. If your [Cloudflare One Client](https://developers.cloudflare.com/cloudflare-one/team-and-resources/devices/cloudflare-one-client/configure/modes/#local-proxy-mode) device profile uses **Local proxy** with MASQUE, choose **Cloudflare One Client**. This fills in `127.0.0.1:40000`. If your profile uses a different port, enter it instead. Your Zero Trust administrator manages the device profile. The local port may be unavailable in full-tunnel mode.
3. Choose **Test** (`Проверить`), then **Save** (`Сохранить`). The test contacts Telegram without using the bot token. Saving keeps your friend pairings. If the proxy goes offline, Orbit does not automatically switch to a direct connection.
4. To stop using SOCKS5, choose **System** (`Система`) to follow Windows proxy settings or **Direct** (`Напрямую`) to connect without the system proxy. Both modes use Windows network routes, including any active VPN.

![Cloudflare One Client local SOCKS5 settings](screenshots/3.0.8-cloudflare.png)

![SOCKS5 with password authentication](screenshots/3.0.8-socks5.png)

## 2. Pair the two devices

If both people already appear online in **Networks**, go straight to the pairing request.

If you currently use only local chat, add each other in **Chats** (`Чаты`). One person creates an Orbit network and turns on **Show to friends** (`Показывать друзьям`). The other person opens **Networks → Friends' networks → Request access** (`Сети → Сети друзей → Запросить вход`). Once approved, compare the verification code and choose **Orbit Network** (`Только Orbit` in older builds). To reconnect across different internet connections later, configure **Over the internet** (`Через интернет`) and STUN on both PCs.

1. **First PC** — open **Coordination** and choose **Request pairing** (`Запросить привязку`) next to your friend's name.
2. **Second PC** — open the request, check the friend's name, and choose **Accept pairing** (`Принять привязку`).
3. **Both PCs** — check that automatic reconnection is enabled (`автосвязь включена`). Orbit exchanges bot names and reconnection details automatically over the verified channel.

To pair all verified members this way, turn on **Automatically pair verified devices** (`Автопривязка подтверждённых устройств`) on both PCs. For individual friends, a pairing request is enough. To resume after an app restart, enable **Start coordination with Orbit** (`Запускать координацию вместе с Orbit`) on both PCs.

![A pairing request between test profiles](screenshots/3.0.7-request.png)

![Status after successful pairing](screenshots/3.0.7-ready.png)

## 3. Restore a connection after changing Wi-Fi

Keep the existing network in **My networks** (`Мои сети`). Orbit retries when internet access returns. Wait for Telegram to connect. The bots help find a direct route. If a router or internet provider blocks that route, coordination cannot relay game traffic.

| Status | Next step |
| --- | --- |
| No automatic reconnection | Connect once in the existing network and accept the request on the second PC. |
| Waiting for approval | Ask your friend to open **Coordination** and approve the request. |
| Automatic reconnection paused | Choose **Resume** (`Возобновить`) on the PC where you paused it. |
| Bot disconnected | Reconnect the saved bot. Check Telegram access and the bot-to-bot communication setting on both bots. |
| Reconnecting | Check that both PCs are using their original profiles, both bots are reachable, and the network modes match. Choose **Retry** (`Повторить`). |
| Two identical display names | Compare the ID under each name with **My ID** (`Мой ID`) in your friend's header. These are different profiles. A matching name is insufficient to transfer permissions. |

Use **••• → Forget on this PC** (`Забыть на этом ПК`) only after identifying the old connection by ID. The administrator can remove an obsolete registration separately. A Wi-Fi change alone requires no new invitation, network deletion, or change to VPN permissions.

## Find where recovery stopped

Open **Networks → Coordination** on both devices. The top section shows your own bot's status. The text under each friend's name tracks recovery for that pair. Each device uses its local clock for timestamps. You can retry while keeping the network open and the profile intact.

If Orbit 3.0.11 for Windows returns to the start of the form without an error during **Telegram** or **Webhook**, update to 3.0.12 or later and reconnect in the same network. Keep the existing network and token.

### Check the four setup stages on Windows

1. **Token** — Orbit checks the token format and local settings. Paste the complete token alone, without a link, quotes, or a command.
2. **Telegram · `getMe`** — Orbit requests your bot's details. If the connection fails, test the route in **Proxy**. This test does not use your token. If Telegram rejects the token, get the current one from BotFather.
3. **Webhook · `getWebhookInfo`** — if another app already receives events from this bot, use a separate bot. Orbit leaves the other integration in place.
4. **Profile** — Orbit saves the settings on this PC. If this fails, check free disk space and access to your Windows profile.

After setup, **Receiving signals · `getUpdates`** appears separately. The check may wait for an active pairing. Two apps receiving messages from the same bot can conflict. When reporting an issue, share the stage name and error text. Keep the bot token and proxy password private.

### Compare the two devices

| What you see | What to check |
| --- | --- |
| Searching the local network | Orbit tries the saved contact on available local chat networks first. Paired bots help find another path if the local one fails. A manual pause applies to both paths. |
| Your bot failed verification or cannot receive signals | Check access to Telegram and SOCKS5 on this device. If a conflict appears, check where else the same bot is running. |
| Telegram accepted the request, but there is no reply | Delivery to your friend is still unconfirmed. Compare the times of the last verified signals on both devices and check reception at each end. |
| Your friend sees a recent signal from you | The request arrived. Check whether their device sent the reply and whether yours received it. |
| A reply arrived, but there is no direct route | Check that both network modes match, the selected adapter is available, and a direct connection is possible. Retry after switching networks. |
| Verification codes differ | Stop the attempt and contact your friend through an independent channel. Confirm only if the entire code matches. |

## Exchange recovery codes for an existing network

1. Open the saved network on both devices. On Windows, choose **••• → Recovery code → Create recovery code** (`Код восстановления → Создать код восстановления`) next to your friend's name. On Android, open the member actions and choose recovery by code.
2. Send the **OG3** code privately. Your friend can paste it in the same window next to your name on Windows or choose **Enter code** (`Ввести код`) on Android. They should return the **GA3** response privately. The codes contain connection details. Keep them out of public posts.
3. Enter the response, compare the three groups of characters aloud, and confirm recovery on both devices. Generate another code if the first expires.

Each code is tied to a previously verified device and a specific network. It cannot replace a lost profile. You can cancel before confirmation and keep using the existing connection. Switching channels can interrupt an active transfer or call. Addresses and permissions stay the same. On Android, you may need to turn VPN back on after switching.
