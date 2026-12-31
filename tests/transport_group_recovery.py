"""Interrupt two real OG3 group hosts. No adapter, external STUN, user profile or bot.

Run with python tests/transport_group_recovery.py [path/to/OrbitTransport.exe].
Requires psutil. Both receiver and founder experience a short synthetic outage.
"""
from argparse import ArgumentParser
from contextlib import ExitStack, contextmanager
import os
from pathlib import Path
import tempfile
import time
import traceback

import psutil

from transport_mesh import Node, until


DEFAULT = Path(__file__).resolve().parents[1] / "artifacts" / "transport" / "OrbitTransport.exe"


@contextmanager
def interrupted(node):
    # Only ever suspend the specific live child this fixture launched.
    child = node.process
    assert child.poll() is None
    proc = psutil.Process(child.pid)
    if (proc.ppid() != os.getpid() or not Path(node.binary).samefile(proc.exe())
            or child.poll() is not None):
        raise RuntimeError("not a fixture process")
    try:
        proc.suspend()
        yield time.monotonic()
    finally:
        if child.poll() is None:
            proc.resume()


def chat_pair(owner, member):
    # The older mesh fixture expects Ready (VPN permission) on admission.
    # Here plain 'allow' must *not* opt new members into VPN access.
    nodes = (owner, member)
    owner.request("create")
    owner.request("offer")
    until(nodes, lambda: owner.pending.get("Stage") == "offer", "OG3 invitation")
    assert owner.pending["Code"].startswith("OG3.")
    member.request("answer", code=owner.pending["Code"])
    until(nodes, lambda: member.pending.get("Stage") == "answer", "GA3 answer")
    assert member.pending["Code"].startswith("GA3.")
    owner.request("finish", ticket=owner.pending["Ticket"], peer=member.uid, code=member.pending["Code"])
    until(nodes, lambda: all(p.pending.get("Stage") == "verify" and p.pending["Capable"]
                             for p in nodes), "verification")
    assert owner.pending["Verify"] and owner.pending["Verify"] == member.pending["Verify"]
    for p, q in (nodes, nodes[::-1]):
        p.progress("confirm", q)
    until(nodes, lambda: all(p.pending.get("Stage") == "allow" for p in nodes), "permission")
    for p, q in (nodes, nodes[::-1]):
        p.progress("allow", q)
    until(nodes, lambda: owner.linked(member) and member.linked(owner) and member.view["DirectoryReady"],
          "mutual approval and founder roster")
    assert owner.view["Founder"] and not member.view["Founder"]
    assert owner.view["Room"] == member.view["Room"] and owner.uid != member.uid


def check_peer(p, q, saved):
    row = p.row(q)
    assert p.identity == saved[p][0] and row["Ticket"] == saved[p][1]
    assert p.linked(q) and row["Approved"] and not p.pending
    assert not p.view["Ready"] and not row["Allowed"] and not row["Active"] and not row["Remote"]


def exchange(p, q, seq, history):
    ident = f"{seq:032x}"
    text = f"Сообщение {seq} · ✓"
    p.text(q, ident, text)
    history[q].append(dict(ID=ident, Text=text, Peer=p.uid, Ticket=q.row(p)["Ticket"]))
    until((p, q), lambda: q.view["Messages"] == history[q] and
          ident in p.row(q).get("TextReceipts", ()), "private text and receipt")
    assert p.linked(q) and q.linked(p)


def run(binary):
    if not __debug__:
        raise RuntimeError("requires Python assertions")
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="orbit-group-recovery-")))
        nodes = [Node(binary, root, name) for name in "AB"]
        a, b = nodes
        for p in nodes:
            stack.callback(p.close)
            p.boot()
            assert not p.uid and not p.view["Room"]
        chat_pair(a, b)
        saved = {p: (p.identity, p.row(q)["Ticket"]) for p, q in (nodes, nodes[::-1])}
        history = {a: [], b: []}
        for p, q in (nodes, nodes[::-1]):
            check_peer(p, q, saved)
        exchange(a, b, 1, history)
        exchange(b, a, 2, history)
        print("PASS OG3 signed pair, chat-only consent, two-way text and receipts", flush=True)

        for i, (p, q) in enumerate((nodes, nodes[::-1])):
            with interrupted(q) as start:
                def recovering():
                    check_peer(p, q, saved)
                    return p.row(q)["Phase"] == "recovering"

                until((p,), recovering, "interrupted partner stays linked", timeout=15)
                assert not p.row(q)["MediaReady"]
                # A paused session must not claim delivery. Resend this exact
                # message ID after recovery and require a single real receipt.
                seq = 3 + i * 2
                p.text(q, f"{seq:032x}", f"Сообщение {seq} · ✓", reject=True)
                assert f"{seq:032x}" not in p.row(q).get("TextReceipts", ())
                time.sleep(max(0, start + 6.7 - time.monotonic()))
                p.request()
                assert recovering()
            released = time.monotonic()

            def resumed():
                for local, remote in (nodes, nodes[::-1]):
                    check_peer(local, remote, saved)
                return b.view["DirectoryReady"] and all(
                    n.row(m)["Phase"] == "linked" and n.row(m)["MediaReady"]
                    for n, m in (nodes, nodes[::-1]))

            until(nodes, resumed, "same verified edge and directory resume", timeout=24)
            delay = time.monotonic() - released
            exchange(p, q, seq, history)
            exchange(q, p, seq + 1, history)
            print(f"PASS {q.name} interruption, recovery in {delay:.2f}s, same identity and ticket, "
                  "media ready, rejected paused send retried and delivered both ways", flush=True)
        time.sleep(1.7)
        for p, q in (nodes, nodes[::-1]):
            p.request()
            check_peer(p, q, saved)
            assert p.view["Messages"] == history[p]
            receipts = p.row(q)["TextReceipts"]
            assert sorted(receipts) == sorted(m["ID"] for m in history[q])
        print("PASS no duplicate, lost text, adapter startup or permission changes", flush=True)


if __name__ == "__main__":
    cli = ArgumentParser()
    cli.add_argument("binary", nargs="?", type=Path, default=DEFAULT)
    try:
        run(cli.parse_args().binary)
    except Exception as exc:
        # Keep credentials, verification codes and local contact IDs out of logs.
        checks = [f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename == __file__]
        raise SystemExit(f"FAIL {type(exc).__name__} at checks {checks}") from None
