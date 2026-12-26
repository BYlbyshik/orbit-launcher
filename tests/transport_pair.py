"""Two local, independent Orbit processes. No personal profiles or external STUN."""
import argparse
from contextlib import ExitStack, contextmanager
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import time
import urllib.error
import urllib.request

http = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def wait(get, check, stage):
    timeout = time.monotonic() + 22
    while time.monotonic() < timeout:
        item = get()
        if check(item):
            return item
        time.sleep(.045)
    raise RuntimeError("Timed out at " + stage)


class Peer:
    def __init__(self, base, original):
        self.base = base
        self.original = original
        self.session = ""

    def api(self, path, body=None, reject=False):
        headers = {"Content-Type": "application/json"}
        if self.session:
            headers["X-Orbit-Session"] = self.session
        req = urllib.request.Request(self.base + path, headers=headers,
                                     data=None if body is None else json.dumps(body).encode())
        try:
            with http.open(req, timeout=5) as reply:
                raw = reply.read()
        except urllib.error.HTTPError as error:
            if reject and error.code in (400, 403, 409):
                return
            raise RuntimeError("HTTP " + str(error.code) + " at " + path) from None
        if reject:
            raise RuntimeError("Should have been rejected at " + path)
        return json.loads(raw) if raw not in (b"ok", b"") else None

    def command(self, action, msg="", reject=False, compact=True, stun=""):
        config = {"Mode": "direct-rtc", "Compact": compact}
        if stun:
            config.update(Mode="direct-rtc-stun", Stun=stun)
        return self.api("command", {"Action": action, "Message": msg,
                                    "Config": config}, reject)

    def poll(self, path, check, stage):
        return wait(lambda: self.api(path), check, stage)


@contextmanager
def boot(exe, original):
    with tempfile.TemporaryDirectory() as work:
        args = [str(exe.resolve())] + (["--no-browser", "--profile", "check"] if original else [])
        p = subprocess.Popen(args, cwd=work, env=dict(os.environ, APPDATA=work, LOCALAPPDATA=work),
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                             creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        try:
            for _ in range(6):
                url = p.stdout.readline().strip().decode("ascii", "ignore")
                if re.fullmatch(r"http://127\.0\.0\.1:\d+/[0-9a-f]{48}/", url):
                    peer = Peer(url, original)
                    peer.process = p
                    yield peer
                    return
            raise RuntimeError("Invalid local origin")
        finally:
            p.stdin.close()
            if original:
                p.terminate()
            try:
                p.wait(timeout=6)
            except subprocess.TimeoutExpired:
                p.kill()
                p.wait()
                raise RuntimeError("Transport did not stop on EOF")


def run(left, right, compact):
    with ExitStack() as stack:
        a, b = [stack.enter_context(boot(*item)) for item in (left, right)]
        a.command("offer", compact=compact)
        offer = a.poll("exchange", lambda row: row["Stage"] == "offer", "offer")["Code"]
        prefix = "3." if compact else "2."
        assert offer.startswith("ORB" + prefix)
        b.command("answer", offer)
        answer = b.poll("exchange", lambda row: row["Stage"] == "answer", "answer")["Code"]
        assert answer.startswith("ANS" + prefix)
        a.command("finish", answer)
        verified = []
        for p in (a, b):
            state = p.poll("state", lambda row: row["Online"], "welcome")
            ext = p.poll("exchange", lambda row: (row.get("Ext") or {}).get("Capable"), "capabilities")["Ext"]
            p.session = ext["Session"]
            assert state["Verify"] == ext["Verify"] and ext["Verify"]
            verified.append(ext["Verify"])
            if not p.original:
                p.command("send", "unverified", reject=True)
                p.api("network", {"Action": "request"}, reject=True)
        assert verified[0] == verified[1]
        a.api("extensions", {"Lane": "confirm"})
        b.poll("exchange", lambda x: x["Ext"]["RemoteOK"], "single confirmation")
        for p in (a, b):
            if not p.original:
                p.command("send", "unilateral", reject=True)
        b.api("extensions", {"Lane": "confirm"})
        for p in (a, b):
            p.poll("exchange", lambda x: x["Ext"]["RemoteOK"] and x["Ext"]["LocalOK"], "verified")
        for p, q, msg in [(a, b, "Полюс 🌔"), (b, a, "Орбита 🚀")]:
            p.command("send", msg)
            q.poll("state", lambda row: any(m["Body"] == msg for m in row["Chat"] or ()), "text")
            p.poll("state", lambda row: row["Rows"][-1]["Ack"] == 1, "ACK")
            payload = {"id": "test", "data": "a" * 14000}
            p.api("extensions", {"Lane": "file", "Data": payload})
            assert q.api("extensions") == [{"Lane": "file", "Data": payload}]
        assert len(a.api("state")["Chat"]) == len(b.api("state")["Chat"]) == 2
        if not (a.original or b.original):
            for p in (a, b):
                v = p.poll("network", lambda x: x["Supported"], "lan capability")
                assert not v["Local"] and not v["Ready"] and not v["Active"]
            a.api("network", {"Action": "request"})
            assert not b.poll("network", lambda x: x["Remote"], "invitation")["Ready"]
            b.api("network", {"Action": "request"})
            x, y = [p.poll("network", lambda n: n["Ready"], "mutual agreement") for p in (a, b)]
            assert x["PeerIP"] == y["LocalIP"] and y["PeerIP"] == x["LocalIP"]
            assert not x["Active"] and not y["Active"]
            a.api("network", {"Action": "stop"})
            b.poll("network", lambda n: not n["Remote"] and not n["Local"], "withdraw")
            b.command("send", "После выхода")
            b.poll("state", lambda row: row["Rows"][-1]["Ack"] == 2, "text after withdraw")
        for p in (a, b):
            if not p.original:
                p.session = "obsolete"
                p.command("send", "stale", reject=True)
                p.api("network", {"Action": "request"}, reject=True)
        a.command("stop")
        b.command("stop")
        print("PASS", "reference" if a.original else "Orbit", "->", "reference" if b.original else "Orbit",
              "ORB" + prefix[0], "welcome, verification, ACK 2/2, bidirectional fragmented x3", flush=True)


def legacy_pair(orbit, reference23, initiator):
    with ExitStack() as stack:
        app = stack.enter_context(boot(orbit, False))
        old = stack.enter_context(boot(reference23, True))
        first, second = (app, old) if initiator else (old, app)
        # S1 is negotiated only by the STUN profile. Intentionally omit a
        # STUN response and require both clients to recover on host candidates.
        sink = stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
        sink.bind(("127.0.0.1", 0))
        endpoint = "stun:127.0.0.1:" + str(sink.getsockname()[1])
        first.command("offer", compact=False, stun=endpoint)
        card = first.poll("exchange", lambda d: d["Stage"] == "offer", "legacy offer")["Code"]
        assert card.startswith("ORB2.")
        second.command("answer", card, stun=endpoint)
        reply = second.poll("exchange", lambda d: d["Stage"] == "answer", "legacy answer")["Code"]
        assert reply.startswith("ANS2.")
        first.command("finish", reply)
        codes = [p.poll("state", lambda v: v["Online"], "legacy handshake")["Verify"] for p in (app, old)]
        assert codes[0] and codes[0] == codes[1]
        app.session = app.api("exchange")["Ext"]["Session"]
        app.command("send", "unconfirmed", reject=True)
        app.poll("network", lambda d: d["LegacyAvailable"], "v2 fallback")
        app.api("network", {"Action": "trust2"})
        app.api("network", {"Action": "request"}, reject=True)
        app.api("extensions", {"Lane": "file", "Data": {"test": 1}}, reject=True)
        for p in (app, old):
            p.command("send", "Проверка 2.3")
            p.poll("state", lambda v: v["Rows"][0]["Ack"] == 1, "legacy ACK")
        old.poll("state", lambda d: (d["Rows"][0].get("PeerStats") or {}).get("Ack") == 1, "S1")
        print("PASS Orbit", "initiates" if initiator else "answers", "2.3 ORB2, consent, two ACK, S1, no extensions", flush=True)


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("--reference", type=Path)
    cli.add_argument("--orbit", type=Path)
    cli.add_argument("--reference23", type=Path)
    opts = cli.parse_args()
    if not opts.orbit and not opts.reference:
        cli.error("Supply --orbit or --reference")
    ref = opts.reference, True
    app = opts.orbit, False
    if opts.orbit:
        if opts.reference23:
            legacy_pair(opts.orbit, opts.reference23, True)
            legacy_pair(opts.orbit, opts.reference23, False)
        if opts.reference:
            run(app, ref, True)
            run(ref, app, True)
            run(app, ref, False)
        run(app, app, True)
    else:
        run(ref, ref, True)
        run(ref, ref, False)
