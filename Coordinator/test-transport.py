"""Exercise the shipped Windows coordinator and two isolated OrbitTransport builds.

Run with Python 3 on Windows from anywhere in the repository after building both
artifacts. No installed Orbit profile or external coordination service is used.
"""
import base64
import http.client
import json
import secrets
import subprocess
import tempfile
import time
from contextlib import ExitStack, contextmanager
from pathlib import Path
from urllib.parse import urlsplit

ARTIFACTS = Path(__file__).resolve().parents[1] / "artifacts"
SERVER = ARTIFACTS / "coordinator-build/windows-x64/Orbit-Coordinator.exe"
TRANSPORT = ARTIFACTS / "transport/OrbitTransport.exe"


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


@contextmanager
def process(binary, *args):
    with tempfile.TemporaryDirectory() as profile:
        with subprocess.Popen(
            [binary, *args], cwd=profile, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW,
        ) as child:
            try:
                line = child.stdout.readline(1024).decode("ascii").strip()
                require(line, "Missing startup response")
                url = urlsplit(line.split()[-1])
                require(url.scheme == "http" and url.hostname == "127.0.0.1" and url.port,
                        "Expected an ephemeral loopback endpoint")
                yield child, url
            finally:
                child.stdin.close()
                if binary == SERVER and child.poll() is None:
                    child.terminate()
                try:
                    child.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    child.kill()
                    child.wait(timeout=5)


def request(panel, path, body=None, session=None):
    connection = http.client.HTTPConnection("127.0.0.1", panel.port, timeout=5)
    headers = {"Content-Type": "application/json"}
    if path == "contact":
        headers["X-Orbit-Contact"] = "1"
    if session:
        headers["X-Orbit-Session"] = session
    try:
        connection.request("POST" if body else "GET", panel.path + path,
                           json.dumps(body) if body else None, headers)
        response = connection.getresponse()
        data = response.read()
        require(response.status == (204 if path == "command" else 200),
                f"{path} returned HTTP {response.status}")
        return json.loads(data) if data else None
    finally:
        connection.close()


def contact(panel, action, **args):
    result = request(panel, "contact", {"Action": action, **args})
    require(result["OK"], f"{action} failed")
    return result


def wait_for_pair(panels, cards, previous=()):
    limit = time.monotonic() + 40
    while time.monotonic() < limit:
        status = [contact(panel, "status") for panel in panels]
        if all(s["Phase"] == "online" for s in status):
            for s, card in zip(status, cards):
                require(s["Platform"] == "windows" and s["Peer"] == card["Peer"],
                        "Wrong platform or peer")
                require(len(s["Session"]) == 24 and s["Session"] not in previous,
                        "Missing or stale session")
            return [s["Session"] for s in status]
        time.sleep(0.1)
    raise RuntimeError("Two peers did not reach online")


def message(sender, receiver, session):
    text = "Smoke test " + secrets.token_hex(8)
    request(sender, "command", {"Action": "send", "Message": text}, session)
    deadline = time.monotonic() + 6
    while time.monotonic() < deadline:
        if any(m["Body"] == text for m in request(receiver, "state").get("Chat") or []):
            return
        time.sleep(0.1)
    raise RuntimeError("Missing chat message")


def stop(panels):
    for panel in panels:
        require(contact(panel, "stop")["Phase"] == "off", "Stop failed")
        require(contact(panel, "status")["Phase"] == "off", "Stop not persisted")


def main():
    require(SERVER.is_file() and TRANSPORT.is_file(), "Build Coordinator and Transport first")
    with ExitStack() as stack:
        server, url = stack.enter_context(process(SERVER, "-listen", "127.0.0.1:0"))
        panels = [stack.enter_context(process(TRANSPORT))[1] for _ in range(2)]
        identities = [secrets.token_hex(32) for _ in panels]
        private = [base64.b64encode(secrets.token_bytes(32)).decode() for _ in panels]
        public = [contact(p, "key", Secret=s)["Key"] for p, s in zip(panels, private)]
        cards = [dict(Secret=private[i], Self=identities[i], Peer=identities[1-i],
                      Key=public[1-i], Server=url.geturl()) for i in range(2)]
        for p, card in zip(panels, cards):
            contact(p, "check", Server=url.geturl())
            contact(p, "connect", **card)
        first = wait_for_pair(panels, cards)
        print("PASS  two online Windows peers with matching identities")
        server.terminate()
        server.wait(timeout=5)
        message(panels[0], panels[1], first[0])
        message(panels[1], panels[0], first[1])
        print("PASS  bidirectional chat with coordinator stopped")
        stop(panels)
        for p, card in zip(panels, cards):
            contact(p, "connect", **card)
        limit = time.monotonic() + 10
        while not all(contact(p, "status")["Phase"] == "error" for p in panels):
            require(time.monotonic() < limit, "Missing coordinator outage indication")
            time.sleep(0.1)
        stack.enter_context(process(SERVER, "-listen", url.netloc))
        second = wait_for_pair(panels, cards, first)
        message(panels[0], panels[1], second[0])
        print("PASS  automatic retry and chat after coordinator restart")
        stop(panels)
        for p, card in zip(panels, cards):
            contact(p, "connect", **card)
        wait_for_pair(panels, cards, first + second)
        stop(panels)
        print("PASS  explicit stop, fresh session and final disconnect")


if __name__ == "__main__":
    main()
