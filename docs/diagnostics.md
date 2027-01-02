# Troubleshooting connections with local logs

Orbit 3.0.29 adds a small local journal to Windows and Android. The best report for a failed connection contains two ZIPs from the same attempt. Each device can save its own archive even when the network is down.

1. Update both devices. Make sure both clocks are set automatically. Logging starts with the updated app. It cannot reconstruct an earlier failure.
2. Leave recording on. Optionally clear old events on both devices just before reproducing a problem. Keep the existing contact and network.
3. Try to connect once. If it stalls, wait for the timeout or reconnect message. Note the approximate time and the type of connection, such as LAN or Orbit Network.
4. Choose **Собрать логи** on both devices and save each ZIP in a separate location. Share them privately with someone you trust. Include which side initiated the action. Do not send invitation codes, tokens or passwords.

| Client | Where to find diagnostics |
|---|---|
| Windows Launcher, Complete and Messenger | Settings → System → Diagnostics (Настройки → Система → Диагностика). Search for «логи». Standalone Messenger also has settings in the tray menu. |
| Android Complete, Messenger and Classic | Open Diagnostics from chat settings or network settings. |
| Android Mobile Assistant | Open Diagnostics from the PC remote menu or pairing screen. |

## What stays on the device

The local journal is enabled by default. Windows rotates two files of up to 512 KiB each. Android rotates two files of up to 256 KiB each in private app storage. Disk writes run in the background. Repeated events can be combined or skipped during heavy activity. The journal is intended for troubleshooting. Forced termination can lose the last batch.

Turning recording off preserves previous entries for export. Clear removes the journal from this installation. Copies already saved with the file picker remain wherever you placed them. Orbit does not automatically send reports. Choosing a synchronized folder in the system file picker may cause your storage provider to sync a saved ZIP.

The export includes version, edition, operating system version, UTC event times, categories of actions, connection stages, outcomes and applicable status codes. This can reveal when you used a feature. It excludes chat content, media, device and contact names, invitation strings, IP addresses, server URLs, passwords and API keys. Only structured diagnostic rows are exported. There is no profile backup or memory dump.

## Comparing reports

Windows packages contain `summary.txt` and `events.jsonl`. Android packages contain `about.txt` and `events.tsv`. Compare timestamps in UTC. Windows uses a hyphen for the same transport stage that Android writes with an underscore. For example, `peer-linked` corresponds to `peer_linked`. Several connections can overlap, so a single attempt is easier to interpret.

| Event | Interpretation |
|---|---|
| `coord_dns_timeout`, `coord_tcp_timeout`, `coord_tls_timeout` | Name lookup, TCP connection or the TLS handshake exceeded its deadline. |
| `coord_response_timeout`, `coord_http` | Waiting for the service or an HTTP response code. A 429 indicates throttling. |
| `coord_match`, `coord_wait` | The coordinator matched a contact or the client is waiting. A successful health check alone does not establish a peer link. |
| `og3_invalid`, `og3_mismatch`, `og3_expired`, `og3_denied` | Check the invitation stage, matching request and answer, expiry, consent and membership. |
| `ice_no_response`, `ice_failed` | Direct connectivity checks did not complete. This alone does not identify a router, operator or filtering policy as the cause. |
| `peer_linked`, `peer_lost`, `peer_restored` | The peer link became available, dropped or recovered. Check the subsequent call and delivery events separately. |

Developers can run `./tests/Check-Diagnostics.ps1` for the desktop journal, `./tests/Check-Transport.ps1 -PhoneRoom` for a synthetic peer connection and export, and the Android build with `-CheckState` for the mobile journal. See [Transport](../Transport/README.md) for build prerequisites.
