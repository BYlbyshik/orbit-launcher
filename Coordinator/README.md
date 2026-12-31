# Orbit Coordinator

Run one small executable on a Windows or Linux server to let Orbit devices exchange short connection offers and replies. The server requires no Orbit desktop installation, Telegram account, database or external package. It does not forward games, messages, file transfers or calls between devices. Networks that block direct connections may still prevent a session.

## Quick start

1. Download the matching `Orbit-Coordinator` archive for Windows or Linux and x64 or ARM64. Compare its SHA-256 with the entry in `Coordinator-SHA256SUMS.txt` from the release. Extract to a dedicated directory.
2. Run the server. By default it accepts local requests on `127.0.0.1:8787`.
3. Check that the health request prints exactly `orbit-coordinator/1`. Stop with Ctrl+C before changing the configuration.

Windows PowerShell, with the health check in another terminal

```powershell
.\Orbit-Coordinator.exe
curl.exe --fail http://127.0.0.1:8787/v1/health
```

Linux, with the health check in another terminal

```sh
./orbit-coordinator
curl --fail http://127.0.0.1:8787/v1/health
```

For remote clients choose **one** HTTPS option below. Check `https://orbit.example.com/v1/health` from both networks, including the port if needed. Enter the same HTTPS base address on both devices in Orbit's coordinator settings, for example `https://orbit.example.com` or `https://orbit.example.com:8443`. Leave off `/v1/health` and other paths. Use a certificate trusted by both devices and keep the private key on the server.

## Option A · Serve HTTPS directly

Point your DNS name at the server. Allow inbound TCP on the chosen HTTPS port. Use a PEM certificate chain for that hostname and the matching private key. Restrict key access to the service account. Restart the process after certificate renewal.

Windows

```powershell
.\Orbit-Coordinator.exe -listen 0.0.0.0:8443 -tls-cert fullchain.pem -tls-key server.key
```

Linux

```sh
./orbit-coordinator -listen 0.0.0.0:8443 -tls-cert fullchain.pem -tls-key server.key
```

The example binds all IPv4 interfaces. Use a specific server IP if you want to restrict the listener. The minimum TLS version is 1.2. Plain HTTP is restricted to literal loopback addresses.

## Option B · Use a local HTTPS reverse proxy

Use this option on a trusted host where only your proxy and administrators can access the loopback port. Replace `orbit.example.com` in the supplied `Caddyfile` with your own DNS name. Run Caddy on the same host as the coordinator. The example is a complete configuration for a **dedicated** Caddy instance. Check existing configuration before merging it into any shared server.

- Start Orbit Coordinator with `-proxy` on its default address. Keep TCP 8787 private. The Linux service below includes this flag.
- Configure [Caddy HTTPS](https://caddyserver.com/docs/automatic-https) and allow inbound TCP 443 and certificate validation traffic. Check the example with `caddy validate --config Caddyfile --adapter caddyfile`. Launch the dedicated proxy with `caddy run --config Caddyfile --adapter caddyfile` or load it via your existing Caddy service.
- The [reverse proxy](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy) must overwrite `X-Orbit-Client-IP` with the actual client address. The backend requires a single IP in this header even for health checks. Direct checks to the backend without this header receive HTTP 403. Use the public HTTPS path for checks.
- Do not cache, retry or redirect mailbox requests. Allow at least 35 seconds for responses. Disable URL and payload logging in the entire chain. The example excludes relevant [Caddy log categories](https://caddyserver.com/docs/caddyfile/options#log). Inspect your actual proxy configuration before use. Another proxy in front will cause clients to share its rate limit.

On Linux with systemd, install the supplied loopback-only service for option B from the extracted directory.

```sh
sudo install -m 755 orbit-coordinator /usr/local/bin/orbit-coordinator
sudo install -m 644 orbit-coordinator.service /etc/systemd/system/orbit-coordinator.service
sudo systemctl daemon-reload
sudo systemctl enable --now orbit-coordinator
systemctl status orbit-coordinator
```

When updating, replace the binary, then run `sudo systemctl restart orbit-coordinator`. To stop automatic startup, use `sudo systemctl disable --now orbit-coordinator`.

## What the server can see

The process keeps opaque envelopes in memory for up to **60 seconds**. Reading an envelope removes it. Restarting clears all pending requests and envelopes. A client that disconnects during a read can lose that envelope. Use one instance per hostname. Two independent backends do not share queues.

The server sees source addresses, timing, sizes, mailbox handles and the submitted bytes. It retains rate-limit buckets in memory for about two minutes after the last request. The application writes no request logs or mailbox files. Operating system dumps, swap, proxies and third-party monitoring may retain data independently.

Treat mailbox URLs as secrets. Anyone with a handle can add or consume envelopes in that mailbox. Anyone who can reach the server can create another mailbox, subject to quotas. There is no user directory, server login or mailbox listing. A compromised server or TLS terminator can record traffic metadata and envelopes, inject or replay bytes, delay delivery or drop requests. **Encryption and peer verification are the clients' responsibility.** Only send protected signaling envelopes. Check the peer's confirmation code independently before accepting a new identity. Keep HTTPS, service software and the host up to date.

## HTTP contract

The native client uses a 64-character lowercase hexadecimal mailbox handle in place of `{box}`. Use a high-entropy secret handle. Request paths must be literal and unescaped.

| Request | Successful response |
| --- | --- |
| `GET /v1/health` | `200` with `orbit-coordinator/1` |
| `POST /v1/mail/{box}` | `204` after queuing 1–65,536 raw bytes, with no content encoding |
| `GET /v1/mail/{box}?wait=15` | `200` with the oldest unexpired envelope as `application/octet-stream` or `204` if empty at timeout |

The optional `wait` parameter accepts integer seconds from 0 to 25 and defaults to 0. Avoid browser requests. The server rejects non-empty Origin headers and cross-site browser requests. Error bodies contain no handles. On HTTP 429 or 503, respect `Retry-After` and use backoff with jitter. Avoid automatic retries of requests with unknown delivery status.

## Capacity

Use `-help` for all flags and `-version` to print the protocol version. Defaults allow several installations behind a shared IPv4 address. IPv6 clients share a quota per /64.

| Flag | Default | Scope |
| --- | ---: | --- |
| `-max-bytes` | 16777216 | Queued payload, excluding process and connection overhead |
| `-max-messages` | 4096 | Queued envelopes across all mailboxes |
| `-max-per-box` | 32 | Envelopes per mailbox |
| `-max-active` | 512 | Requests across all clients |
| `-active-per-ip` | 96 | Concurrent requests per source |
| `-rate` | 24 | Requests per second per source |
| `-burst` | 128 | Request burst per source |

The server reserves one eighth of concurrency for writes and health checks, with a maximum of four waiting reads per mailbox. There are up to 8,192 active or recent source buckets. HTTP 429 indicates a source or mailbox limit. HTTP 503 indicates global capacity pressure. These limits bound local resources and cannot guarantee availability under attack.

## Build from source

From the repository's `Coordinator` directory with Go 1.24 or newer, run the following commands. The server uses only the Go standard library.

```sh
go test -buildvcs=false ./...
go vet ./...
go run -buildvcs=false release.go
```

The release script runs host tests, cross-compiles with CGO disabled and writes four archives plus `Coordinator-SHA256SUMS.txt` under `../artifacts/coordinator-build/`. Use the same Go toolchain and source bytes to reproduce checksums.
