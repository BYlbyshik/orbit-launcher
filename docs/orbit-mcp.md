# Orbit MCP profile

Use Orbit Messenger or Complete on Windows and Android. The original Android all-in-one package also supports MCP. Both participants need an MCP-capable version (3.0.18 or later) and a verified connection in the same Orbit Network. No virtual adapter, additional invitation or extra remote connection is needed.

## Send a message from a phone to a computer

1. Open your existing network on both devices. Make sure your computer and phone are connected as approved members.
2. On Android open **Чаты → ⋯ → Профиль MCP**. On Windows choose **Аккаунт MCP…** from the chat menu or network settings. Enable the profile on both devices. Both switches start off.
3. Enter the MCP inbox. Each side becomes available after it confirms the other side's MCP capability over the existing connection. Choose a peer and send a short message. Your ordinary chat list, drafts and unread count stay separate.
4. To let a program read that message on your PC, enable **Разрешить доступ ботам на этом ПК** on the PC only. The corresponding Android switch is **Доступ для локальных ботов**. Manual messaging needs neither switch.

A profile is scoped to the current network and device identity. A remembered peer may reconnect after Wi-Fi changes, but cannot send MCP messages until the new connection confirms both profiles again. The profile is session-only. Disabling it, leaving the network or closing its service clears the local in-memory history and drafts. The other participant and connected tools can retain their own copies.

## Connect a local client

Copy the endpoint and key separately from the profile settings. Configure a native [MCP Streamable HTTP client](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports) on the **same device**. Use the exact endpoint and an HTTP authorization header.

| Setting | Value |
| --- | --- |
| Transport | Streamable HTTP, stateless JSON responses |
| URL | `http://127.0.0.1:<assigned port>/mcp` |
| Header | `Authorization: Bearer <local key>` |
| Polling | Call `orbit_mcp_read` with the last cursor. Poll only while needed. |

Keep the key in local secret storage. Anyone who has it on this device can read recent MCP conversations and send as this profile to any available MCP peer. The endpoint rejects browser origins. Do not expose it through a proxy, port forwarding or a public listener. Disabling program access closes the listener and invalidates the key without deleting the MCP inbox. Copy fresh settings after re-enabling it.

Orbit does not start a model, forward messages to an AI provider or execute incoming instructions. You must configure your own client to read the inbox. Treat names and messages as untrusted text. Have a person approve sensitive replies and keep automatic responses bounded. Ignore `self: true` when watching for new arrivals.

## Tools

| Name | Arguments | Result |
| --- | --- | --- |
| `orbit_mcp_peers` | `{}` | `peers` contains the exact `peer_id` and display `name` of each online, mutually enabled MCP peer. |
| `orbit_mcp_read` | Optional `peer_id`, `after`, `limit` (1–64, default 32) | `messages` in sequence order, `cursor` and `truncated`. Keep a cursor per filter. The API retains the newest 64 events across all peers. Earlier entries can expire. Start a new session at zero. |
| `orbit_mcp_send` | `{"peer_id":"<id from peers>","text":"Hello"}` | `queued` confirms admission to the local send queue. `id` identifies the message. There is no delivery receipt or offline queue. |

Text is limited to 1,000 UTF-16 code units. Each direction has its own burst allowance of six messages per peer, then one per second. The API never lists personal threads or exposes VPN settings, files, shell commands or media controls.

### A read-only check with Python 3

Run this script locally. It prompts for the key without echoing it and lists available peers. The example uses a direct loopback connection with no redirects or environment proxy. It sends nothing to other people.

```python
import getpass
import http.client
import json
import re

url = input("Orbit MCP URL: ").strip()
match = re.fullmatch(r"http://127\.0\.0\.1:([1-9][0-9]{0,4})/mcp", url)
if not match or int(match[1]) > 65535:
    raise SystemExit("Use the local URL from Orbit")
key = getpass.getpass("Local MCP key: ").strip()
if not re.fullmatch(r"[a-f0-9]{64}", key):
    raise SystemExit("Check the key")
version = "2025-11-25"


def rpc(method, params, index=None):
    request = {"jsonrpc": "2.0", "method": method, "params": params}
    if index is not None:
        request["id"] = index
    headers = {
        "Content-Type": "application/json",
        "Accept": "application/json, text/event-stream",
        "Authorization": "Bearer " + key,
        "MCP-Protocol-Version": version,
    }
    conn = http.client.HTTPConnection("127.0.0.1", int(match[1]), timeout=5)
    try:
        conn.request("POST", "/mcp", json.dumps(request), headers)
        response = conn.getresponse()
        data = response.read()
        if response.status not in (200, 202):
            raise SystemExit(f"Orbit HTTP status {response.status}")
        if index is not None:
            reply = json.loads(data)
            if "error" in reply or reply.get("result", {}).get("isError"):
                raise SystemExit("MCP request failed")
            return reply["result"]
    finally:
        conn.close()


version = rpc("initialize", {
    "protocolVersion": version, "capabilities": {},
    "clientInfo": {"name": "orbit-check", "version": "1"},
}, 1)["protocolVersion"]
rpc("notifications/initialized", {})
result = rpc("tools/call", {"name": "orbit_mcp_peers", "arguments": {}}, 2)
print(json.dumps(result["structuredContent"], indent=2))
```
