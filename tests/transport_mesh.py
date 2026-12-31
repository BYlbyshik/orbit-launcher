"""Three real Orbit group engines, temporary profiles, no device, bot or external service."""
from argparse import ArgumentParser
from contextlib import ExitStack
from http.client import HTTPConnection
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import traceback


class Node:
    def __init__(self, binary, root, name):
        self.binary = str(binary.resolve())
        self.folder = root / name
        self.name = name
        self.folder.mkdir()
        self.process = None
        self.view = {}

    def boot(self):
        assert self.process is None
        env = dict(os.environ, APPDATA=str(self.folder), LOCALAPPDATA=str(self.folder))
        self.process = subprocess.Popen(
            [self.binary, "--group"], cwd=self.folder, env=env, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        endpoint = self.process.stdout.readline().strip()
        match = re.fullmatch(rb"http://127\.0\.0\.1:(\d+)/([0-9a-f]{48})/", endpoint)
        assert match
        self.port = int(match[1])
        self.route = "/" + match[2].decode("ascii") + "/group"
        self.request()
        return self

    def close(self):
        process, self.process = self.process, None
        if process is not None:
            try:
                process.stdin.close()
                process.wait(timeout=7)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
                raise RuntimeError("mesh host failed to stop on EOF") from None
            finally:
                process.stdout.close()
            assert process.returncode == 0

    def request(self, action="", *, peer="", code="", ticket="", session="", reject=False):
        if action not in ("", "create", "offer", "answer", "finish", "confirm", "allow", "bind", "text"):
            raise ValueError("disallowed operation in device-free fixture")
        conn = HTTPConnection("127.0.0.1", self.port, timeout=6)
        try:
            if action:
                body = dict(Action=action, Room=self.view["Room"], Alias="Fixture" + self.name,
                            Name="Local fixture", Share=True, Peer=peer, Code=code, Ticket=ticket, Session=session)
                conn.request("POST", self.route, json.dumps(body).encode(), {"Content-Type": "application/json"})
            else:
                conn.request("GET", self.route)
            result = conn.getresponse()
            assert result.status == 200
            self.view = json.loads(result.read(256 * 1024))
        finally:
            conn.close()
        if action:
            assert bool(self.view["Error"]) == reject
        assert not self.view["Starting"] and not self.view["Active"]
        assert not any(m["Active"] for m in self.view["Members"] or ())
        return self.view

    @property
    def pending(self):
        return self.view.get("Pending") or {}

    @property
    def uid(self):
        return self.view["Self"]

    @property
    def identity(self):
        return self.view["Room"], self.uid, self.view["Address"]

    def row(self, other):
        return next((row for row in self.view["Members"] or () if row["ID"] == other.uid), {})

    def linked(self, other):
        return bool(self.row(other).get("Linked"))

    def progress(self, action, other, reject=False):
        self.request(action, peer=self.uid if reject else other.uid, ticket=self.pending["Ticket"],
                     session=self.pending["Session"], reject=reject)

    def bind(self, other, label):
        assert self.linked(other)
        self.request("bind", peer=other.uid, ticket=self.row(other)["Ticket"], code=label)


    def text(self, other, ident, text, *, ticket=None, reject=False):
        assert self.linked(other)
        self.request("text", peer=other.uid, ticket=ticket or self.row(other)["Ticket"],
                     code=json.dumps(dict(ID=ident, Text=text)), reject=reject)


def until(nodes, ready, label, timeout=25):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        for node in nodes:
            node.request()
        if ready():
            return
        time.sleep(.075)
    print("Timeout:", label, flush=True)
    raise TimeoutError()


def pair(left, right):
    nodes = (left, right)
    if left.view["Founder"]:
        left.request("offer")
    else:
        # Only the owner may invite new members. Use the existing
        # authenticated hint to contact this specific admitted member.
        left.request("offer", reject=True)
        assert not left.pending and right.uid
        left.request("offer", peer=right.uid)
    until(nodes, lambda: left.pending.get("Stage") == "offer", "offer")
    right.request("answer", code=left.pending["Code"])
    until(nodes, lambda: right.pending.get("Stage") == "answer", "answer")
    ticket = left.pending["Ticket"]
    answer = right.pending["Code"]
    left.request("finish", ticket=ticket, peer=left.uid, code=answer, reject=True)
    assert not left.linked(right) and left.pending["Ticket"] == ticket
    left.request("finish", ticket=ticket, peer=right.uid, code=answer)
    until(nodes, lambda: all(p.pending.get("Stage") == "verify" and p.pending["Capable"] for p in nodes),
          "independent verification")
    assert left.pending["Verify"] and left.pending["Verify"] == right.pending["Verify"]
    assert left.pending["Peer"] == right.uid and right.pending["Peer"] == left.uid
    left.progress("confirm", right, reject=True)
    assert not left.pending["Local"]
    left.progress("confirm", right)
    until(nodes, lambda: right.pending.get("Remote"), "single confirmation")
    assert not right.pending["Local"] and not left.linked(right) and not right.linked(left)
    right.progress("confirm", left)
    until(nodes, lambda: all(p.pending.get("Stage") == "allow" for p in nodes), "allow")
    left.progress("allow", right, reject=True)
    assert not left.pending["Local"]
    left.progress("allow", right)
    until(nodes, lambda: right.pending.get("Remote"), "single consent")
    assert not right.pending["Local"] and not left.linked(right) and not right.linked(left)
    right.progress("allow", left)
    until(nodes, lambda: left.linked(right) and right.linked(left), "bilateral link")
    for p, q in (nodes, nodes[::-1]):
        # A confirmed new member has chat access. Ready indicates VPN
        # eligibility, which plain "allow" must no longer grant.
        row = p.row(q)
        assert not p.pending and row["Approved"] and row["Address"] == q.view["Address"]
        assert not p.view["Ready"] and not row["Allowed"] and not row["Remote"]


def test(binary):
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="orbit-mesh-test-")))
        nodes = [Node(binary, root, name) for name in "ABC"]
        for node in nodes:
            stack.callback(node.close)
            node.boot()
            assert not node.uid and not node.view["Room"]
        a, b, c = nodes
        a.request("create")
        pair(a, b)
        pair(a, c)
        assert len({n.view["Address"] for n in nodes}) == len({n.uid for n in nodes}) == 3
        assert len({n.view["Room"] for n in nodes}) == 1
        until(nodes, lambda: all(any(h["ID"] == q.uid for h in p.view["Hints"]) for p, q in ((b,c),(c,b))),
              "mutual hints")
        for _ in range(5):
            for p, q in ((b, c), (c, b)):
                p.request()
                assert p.linked(a) and not p.pending and not p.row(q)
            time.sleep(.1)
        print("PASS A-B + A-C, three unique addresses, hints never connect B-C", flush=True)

        pair(b, c)
        for p in nodes:
            assert all(p.linked(q) for q in nodes if q is not p)
        assert b.row(a)["Ticket"] != b.row(c)["Ticket"]
        b.request("bind", peer=c.uid, ticket=b.row(a)["Ticket"], code="InvalidEdge", reject=True)
        assert not c.request()["Pending"] and not c.row(b)["Binding"]
        wrong_ticket = b.row(a)["Ticket"]
        b.text(c, "01" * 16, "Invalid edge", ticket=wrong_ticket, reject=True)
        assert not c.request()["Messages"] and not a.request()["Messages"]
        saved = [p.identity for p in nodes]
        print("PASS six independent chat approvals without VPN, incorrect peer and cross-edge ticket rejected", flush=True)

        a.close()
        def founder_offline():
            assert b.linked(c) and c.linked(b)
            return not b.linked(a) and not c.linked(a)
        until((b, c), founder_offline, "founder offline", timeout=48)
        for p, q in ((b, c), (c, b)):
            assert p.row(q)["Approved"] and not p.view["Ready"] and not p.row(q)["Allowed"]
        b.bind(c, "Fixture_B_to_C")
        c.bind(b, "Fixture_C_to_B")
        until((b, c), lambda: c.row(b)["Binding"] == "Fixture_B_to_C" and
              b.row(c)["Binding"] == "Fixture_C_to_B", "bidirectional service markers")
        assert not b.linked(a) and not c.linked(a)
        print("PASS A exited, B-C remained linked and exchanged service markers both ways", flush=True)

        # The sender sees only its incoming queue. Each ticket is local to
        # its authenticated direction and never copied from the other peer.
        left = "32" * 16
        right = "54" * 16
        b.text(c, left, "Ignored", ticket=wrong_ticket, reject=True)
        b.text(c, "not-an-id", "Rejected", reject=True)
        b.text(c, left, " \n\t", reject=True)
        b.text(c, left, "\U0001f600" * 501, reject=True)
        single = "界" * 1000
        reply = "Проверка\n" + "\U0001f60a" * 495 + "!"
        b.text(c, left, single)
        assert not b.view["Messages"]
        b.text(c, left, "Duplicate", reject=True)
        c.text(b, right, reply)
        until((b, c), lambda: b.view["Messages"] and c.view["Messages"], "direct group text")
        for sender, receiver, ident, content in ((b, c, left, single), (c, b, right, reply)):
            assert receiver.view["Messages"] == [
                dict(ID=ident, Text=content, Peer=sender.uid, Ticket=receiver.row(sender)["Ticket"])]
        print("PASS B-C private Unicode text after A exits, cross-edge, invalid, oversized and duplicate sends rejected", flush=True)

        b.close()
        c.close()
        for p in nodes:
            p.boot()
        for _ in range(5):
            for p, identity in zip(nodes, saved):
                p.request()
                assert p.identity == identity and not p.pending and not p.view["Ready"] and not p.view["Messages"]
                for q in nodes:
                    if q is p:
                        continue
                    row = p.row(q)
                    assert row["Address"] == q.view["Address"] and not row["Linked"]
                    assert row["Approved"] and not row["Allowed"]
                    assert row["Phase"] == "offline" and not row["Binding"] and not row["Ticket"]
            time.sleep(.1)
        print("PASS restart retained identities and addresses, no automatic connections", flush=True)

        # An invitation pinned to B must not enroll a different known member.
        a.request("offer", peer=b.uid)
        until(nodes, lambda: a.pending.get("Stage") == "offer", "targeted offer")
        c.request("answer", peer=b.uid, code=a.pending["Code"], reject=True)
        assert not c.pending
        c.request("answer", peer=a.uid, code=a.pending["Code"], reject=True)
        assert not c.pending and not c.view["Ready"]
        b.request("answer", peer=a.uid, code=a.pending["Code"])
        until(nodes, lambda: b.pending.get("Stage") == "answer", "intended recipient")
        a.request("finish", code=b.pending["Code"], ticket=a.pending["Ticket"], peer=c.uid, reject=True)
        assert a.pending["Peer"] == b.uid and not a.view["Ready"] and not b.view["Ready"]
        print("PASS a targeted invitation cannot be completed by the third member", flush=True)


if __name__ == "__main__":
    cli = ArgumentParser()
    cli.add_argument("binary", type=Path)
    try:
        test(cli.parse_args().binary)
    except Exception as exc:
        # Never print service URLs, invitations, member IDs or verification codes.
        lines = [f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename == __file__]
        raise SystemExit(f"FAIL {type(exc).__name__} at checks {lines}") from None
