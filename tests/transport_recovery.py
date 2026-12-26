"""Exercise an interrupted direct Transport pair. Requires psutil, no STUN or adapter."""
from contextlib import ExitStack, contextmanager
import os
from pathlib import Path
import time

import psutil
from transport_pair import boot


EXE = Path(__file__).resolve().parents[1] / "artifacts" / "transport" / "OrbitTransport.exe"


def require(condition, stage):
    if not condition:
        raise RuntimeError(stage)


def pair(first, second):
    first.command("offer")
    invite = first.poll("exchange", lambda d: d["Stage"] == "offer", "offer")
    second.command("answer", invite["Code"])
    answer = second.poll("exchange", lambda d: d["Stage"] == "answer", "answer")
    first.command("finish", answer["Code"])
    checks = []
    for peer in (first, second):
        state = peer.poll("state", lambda d: d["Online"], "handshake")
        ext = peer.poll("exchange", lambda d: (d.get("Ext") or {}).get("Capable"), "capabilities")["Ext"]
        require(state["Mode"] == "direct-rtc" and not ext.get("Stun"), "unexpected route")
        require(ext["Session"] and ext["Verify"] and ext["Verify"] == state["Verify"], "inconsistent pair")
        peer.session = ext["Session"]
        checks.append(ext["Verify"])
    require(checks[0] == checks[1], "verification mismatch")
    for peer in (first, second):
        peer.api("extensions", {"Lane": "confirm"})
    for peer in (first, second):
        peer.poll("exchange", lambda d: d["Ext"]["RemoteOK"] and d["Ext"]["LocalOK"], "verification")





@contextmanager
def interrupted(child):
    require(child.poll() is None, "receiver exited")
    target = psutil.Process(child.pid)
    require(target.ppid() == os.getpid() and EXE.samefile(target.exe())
            and child.poll() is None, "not the test receiver")
    try:
        target.suspend()
        yield time.monotonic()
    finally:
        if child.poll() is None:
            target.resume()


def withdrawn(state):
    return not any(state[k] for k in ("Local", "Remote", "Ready", "Starting", "Active", "RemoteActive"))


def recovered(peer, field, count, deadline):
    while time.monotonic() < deadline:
        state = peer.api("state")
        require(state["Online"], "pair closed")
        if not state["Paused"] and state["Rows"][0][field] == count and not state["Queued"]:
            return
        time.sleep(.05)
    raise RuntimeError("recovery timeout")


def run():
    messages = [f"recovery-{i:02}" for i in range(16)]
    with ExitStack() as stack:
        a = stack.enter_context(boot(EXE, False))
        b = stack.enter_context(boot(EXE, False))
        receiver = b.process
        pair(a, b)
        for peer in (a, b):
            peer.poll("network", lambda n: n["Supported"], "shared capability")
            peer.api("network", {"Action": "request"})
        for peer in (a, b):
            net = peer.poll("network", lambda n: n["Ready"], "mutual consent")
            require(not net["Active"] and not net["Starting"], "unexpected adapter")

        with interrupted(receiver) as start:
            state = a.poll("state", lambda s: s["Paused"], "pause")
            require(state["Online"] and state["Queued"] == 0, "unexpected pause state")
            a.poll("network", withdrawn, "local withdrawal")
            a.api("network", {"Action": "request"}, reject=True)
            for message in messages:
                a.command("send", message)
            a.command("send", "overflow", reject=True)
            paused = a.api("state")
            require(paused["Paused"] and paused["Queued"] == len(messages)
                    and paused["Rows"][0]["Sent"] == 0, "queue limit")
            time.sleep(max(0, start + 6.7 - time.monotonic()))

        deadline = start + 30
        recovered(a, "Ack", len(messages), deadline)
        recovered(b, "Received", len(messages), deadline)
        require(time.monotonic() < deadline, "late delivery")
        # Allow another heartbeat so a duplicate or a delayed consent is visible.
        time.sleep(1.7)
        for peer in (a, b):
            state = peer.api("state")
            row = state["Rows"][0]
            require(state["Online"] and not state["Paused"] and not state["Queued"]
                    and not state["Held"] and not row["Expired"], "unsettled transfer")
            chat = state["Chat"] or []
            require([item["Body"] for item in chat] == messages
                    and len({item["ID"] for item in chat}) == len(messages), "missing or duplicate text")
            if peer is a:
                require(row["Pauses"] >= 1 and row["Recoveries"] >= 1
                        and row["Sent"] == row["Ack"] == len(messages), "sender counters")
            else:
                require(row["Received"] == len(messages), "receiver counters")
            require(withdrawn(peer.api("network")), "consent restored automatically")

        # Try a genuine previously valid token against a new, fully verified session.
        old = a.session
        for peer in (a, b):
            peer.command("stop")
            peer.session = ""
        pair(a, b)
        current = a.session
        require(current != old, "reused session")
        a.session = old
        try:
            a.command("send", "obsolete", reject=True)
            a.api("extensions", {"Lane": "confirm"}, reject=True)
            a.api("network", {"Action": "request"}, reject=True)
        finally:
            a.session = current
        a.command("send", "fresh")
        a.poll("state", lambda s: s["Rows"][0]["Ack"] == 1, "fresh ACK")
        require([m["Body"] for m in b.api("state")["Chat"]] == ["fresh"], "cross-session message")
        for peer in (a, b):
            require(withdrawn(peer.api("network")), "cross-session consent")
            peer.command("stop")


if __name__ == "__main__":
    try:
        run()
    except RuntimeError as error:
        raise SystemExit("FAIL Transport recovery: " + str(error)) from None
    except Exception:
        raise SystemExit("FAIL Transport recovery: local fixture error") from None
    print("PASS Transport recovery: pause, withdrawal, queue limit, ACK, no duplicates, stale session")
