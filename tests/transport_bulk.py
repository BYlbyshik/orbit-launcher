"""Two disposable desktop peers, native F2 over stdin and synthetic Chromium audio.

Run on Windows: python tests/transport_bulk.py artifacts/transport/OrbitTransport.exe
Add --ui to require and exercise native-picker buttons in a build containing the F2 panel.
"""
from argparse import ArgumentParser
from contextlib import ExitStack, contextmanager
from hashlib import sha256
import json
import msvcrt
from pathlib import Path
import random
import re
import tempfile
import time
import traceback

from playwright.sync_api import sync_playwright
from transport_metrics import PROBE, media_interval
from transport_pair import boot, wait
from transport_web import expect_js

MIB = 1024 * 1024
SIZE = 40 * MIB + 31337
PICKER = "A" * 32  # test-only browser nonce, unrelated to pairing or IPC
ASSETS = Path(__file__).resolve().parents[1] / "Transport"


def generate(source):
    rng = random.Random(761)
    digest = sha256()
    remaining = SIZE
    with source.open("xb") as file:
        while remaining:
            block = rng.randbytes(min(MIB, remaining))
            digest.update(block)
            file.write(block)
            remaining -= len(block)
    return digest.digest()


@contextmanager
def locked_first_byte(path):
    # Opening and stat remain possible. A premature streaming read would fail,
    # even if no ACK were sent and the UI still showed Done=0.
    with path.open("r+b", buffering=0) as lock:
        msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        try:
            with path.open("rb", buffering=0) as probe:
                try:
                    probe.read(1)
                except OSError:
                    pass
                else:
                    raise AssertionError("Windows byte lock not enforced")
            yield
        finally:
            msvcrt.locking(lock.fileno(), msvcrt.LK_UNLCK, 1)


def native(peer, action, path, transfer="", session=None, overwrite=False):
    # No path travels via HTTP, the DOM or the WebRTC connection.
    packet = dict(Action=action, Session=peer.session if session is None else session,
                  ID=transfer, Path=str(path), Overwrite=overwrite)
    peer.process.stdin.write((json.dumps(packet, ensure_ascii=False) + "\n").encode())
    peer.process.stdin.flush()


def bulk(peer):
    return peer.api("state")["Bulk"]


def phase(peer, wanted, more=lambda _: True, timeout=20):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        view = bulk(peer)
        if view["Phase"] == wanted and more(view):
            return view
        if view["Phase"] == "failed" and wanted != "failed":
            break
        time.sleep(.045)
    print("Unexpected F2 phase", wanted, view["Phase"], view["Done"], flush=True)
    raise AssertionError("F2 transition")


def command(peer, action, transfer="", limit=0, reject=False):
    peer.api("bulk", {"Action": action, "ID": transfer, "Limit": limit}, reject=reject)


def page_for(browser, peer, ui, errors):
    page = browser.new_page(viewport={"width": 1060, "height": 800})
    page.set_default_timeout(16000)
    page.on("pageerror", lambda e: errors.append(type(e).__name__))
    page.add_init_script(script=PROBE)
    page.add_init_script(path=ASSETS / "desktop-compose.js")
    if ui:
        # Simulate the WPF message channel, with no native host objects.
        bridge = (ASSETS / "desktop-bridge.js").read_text(encoding="utf-8")
        page.add_init_script(script="""
          (() => {
            const h = new EventTarget();
            h.postMessage = s => { if (s.startsWith('bulk1|')) window.fixturePicker=s.split('|') };
            window.fixtureFocus = () => {
              for(const data of ['direct1|available','direct1|foreground']) h.dispatchEvent(new MessageEvent('message',{data}));
            };
            if (!window.chrome) window.chrome={};
            window.chrome.webview=h;
          })();
        """ + bridge.replace("__ORBIT_PICKER__", PICKER))
    page.goto(peer.base)
    page.locator("#home").wait_for()
    if ui:
        page.evaluate("window.fixtureFocus()")
    peer.page = page
    peer.ui = ui
    return page


def connect(a, b):
    left, right = a.page, b.page
    left.click("#begin")
    expect_js(left, "document.querySelector('#outCode').value.startsWith('ORB3.')")
    right.click("#accept")
    right.fill("#invite", left.input_value("#outCode"))
    right.click("#begin")
    expect_js(right, "document.querySelector('#outCode').value.startsWith('ANS3.')")
    left.fill("#back", right.input_value("#outCode"))
    left.click("#finish")
    for p in (a, b):
        p.page.locator("#trustPair:visible").wait_for()
        p.session = p.api("exchange")["Ext"]["Session"]
        assert re.fullmatch("[0-9a-f]{24}", p.session)
        command(p, "limit", limit=256, reject=True)
    assert left.inner_text("#groups") == right.inner_text("#groups")
    left.click("#trustPair")
    command(a, "limit", limit=256, reject=True)
    right.click("#trustPair")
    for p in (a, b):
        v = phase(p, "idle", lambda row: row["Ready"])
        assert v["Session"] == p.session and v["Capable"]
        command(p, "limit", limit=257, reject=True)
        p.api("bulk", {"Action": "choose", "Path": "not-a-path"}, reject=True)
    print("PASS mutual trust, private file selection and capability", flush=True)


def pick(peer, action, path, transfer="", overwrite=False):
    if peer.ui:
        pg = peer.page
        pg.bring_to_front()
        pg.evaluate("window.fixturePicker=null")
        if action == "choose":
            pg.locator("#bulkChoose:enabled").wait_for()
            pg.click("#directAttach" if getattr(peer, "use_clip", False) else "#bulkChoose")
            peer.use_clip = not getattr(peer, "use_clip", False)
        else:
            pg.click("#bulkAccept")
        expect_js(pg, "!!window.fixturePicker")
        request = pg.evaluate("window.fixturePicker")
        assert len(request) == 7 and request[:2] == ["bulk1", PICKER]
        assert request[3:6] == [action, peer.session, transfer]
        assert request[6] == (bulk(peer)["Name"] if action == "accept" else "")
    native(peer, action, path, transfer, overwrite=overwrite)


def offer(a, b, source):
    pick(a, "choose", source)
    selected = phase(a, "chosen")
    transfer = selected["ID"]
    assert re.fullmatch("[0-9a-f]{32}", transfer)
    assert selected["Size"] == SIZE and selected["Name"] == source.name and not selected["Done"]
    assert bulk(b)["Phase"] != "incoming"
    if a.ui:
        a.page.click("#bulkOffer")
    else:
        command(a, "offer", transfer)
    incoming = phase(b, "incoming")
    assert incoming["ID"] == transfer and incoming["Size"] == SIZE
    assert incoming["Name"] == source.name and incoming["Done"] == 0
    return transfer


def cancel(a, b, transfer):
    if b.ui:
        b.page.click("#bulkCancel")
    else:
        command(b, "cancel", transfer)
    return [phase(p, "cancelled") for p in (a, b)]


def set_limit(peer, limit):
    if peer.ui:
        peer.page.bring_to_front()
        if not peer.page.is_visible("#bulkLimit"):
            peer.page.click("#bulkPanel details summary")
        peer.page.select_option("#bulkLimit", str(limit))
    else:
        command(peer, "limit", limit=limit)
    wait(lambda: bulk(peer), lambda v: v["Limit"] == limit, "F2 limit")


def reject_and_cancel(a, b, source, target):
    with locked_first_byte(source):
        old = offer(a, b, source)
        time.sleep(.65)
        assert bulk(a)["Phase"] == "offered" and bulk(a)["Done"] == 0
        assert all(v["Done"] == 0 for v in cancel(a, b, old))
        assert not target.exists() and not list(target.parent.glob("*.part"))
    print("PASS refused before first read, 0 bytes transferred", flush=True)

    set_limit(a, 256)
    current = offer(a, b, source)
    assert current != old
    stale = "0" * 24 if b.session != "0" * 24 else "1" * 24
    native(b, "accept", target, old)
    native(b, "accept", target, current, session=stale)
    command(b, "cancel", old, reject=True)
    time.sleep(.55)
    assert phase(b, "incoming")["Done"] == 0
    assert not target.exists() and not list(target.parent.glob("*.part"))
    previous = b"keep original until atomic replacement"
    target.write_bytes(previous)
    native(b, "accept", target, current)
    phase(b, "incoming", lambda v: bool(v["Error"]))
    assert target.read_bytes() == previous and not list(target.parent.glob("*.part"))
    pick(b, "accept", target, current, overwrite=True)
    started = phase(b, "receiving", lambda v: v["Done"] > 0)
    assert list(target.parent.glob("*.part")) and target.read_bytes() == previous
    assert all(v["Done"] < SIZE for v in cancel(a, b, current))
    wait(lambda: list(target.parent.glob("*.part")), lambda leftovers: not leftovers, "partial cleanup")
    assert target.read_bytes() == previous
    print("PASS stale session/ID and overwrite rejection, cancellation at", started["Done"],
          "bytes, original intact, no .part", flush=True)


def voice_and_bulk(a, b, source, target, digest):
    a.page.bring_to_front()
    a.page.click("#callAudio")
    b.page.bring_to_front()
    b.page.click("#callAccept")
    for p in (a, b):
        p.page.locator("#orbitCall[data-state=connected]").wait_for(timeout=25000)
        expect_js(p.page, """() => {let d=document.querySelector('#callStats').dataset;
            return +d.inAudio>0 && +d.outAudio>0;}""", timeout=20000)
    set_limit(a, 1024)
    transfer = offer(a, b, source)
    pick(b, "accept", target, transfer, overwrite=True)
    begun = phase(a, "sending", lambda v: v["Done"] > 0)
    start = time.monotonic()
    before = [p.page.evaluate("fixtureMedia()") for p in (a, b)]
    for p, q in ((a, b), (b, a)):
        text = "Сигнал A" if p == a else "Сигнал B"
        p.page.fill("#msg", text)
        p.page.click("#send")
        q.poll("state", lambda v: any(m["Body"] == text for m in v["Chat"] or ()), "chat during F2")
        p.poll("state", lambda v: v["Rows"][-1]["Ack"] == 1, "ACK during F2")
    a.page.wait_for_timeout(1800)
    samples = [media_interval(first, p.page.evaluate("fixtureMedia()")) for first, p in zip(before, (a, b))]
    assert all(s["audio_in_bytes"] > 0 and s["audio_out_bytes"] > 0 for s in samples)
    progress = phase(a, "sending", lambda v: v["Done"] > begun["Done"])
    print("PASS two text ACKs with F2 advancing", begun["Done"], "->", progress["Done"],
          "audio RX/TX", [(s["audio_in_bytes"], s["audio_out_bytes"]) for s in samples], flush=True)
    set_limit(a, 0)
    assert phase(b, "received", timeout=120)["Done"] == SIZE
    assert phase(a, "sent")["Done"] == SIZE
    elapsed = time.monotonic() - start
    assert target.stat().st_size == SIZE and not list(target.parent.glob("*.part"))
    result = sha256()
    with target.open("rb") as file:
        for chunk in iter(lambda: file.read(MIB), b""):
            result.update(chunk)
    assert digest == result.digest()
    for p in (a, b):
        assert p.page.get_attribute("#orbitCall", "data-state") == "connected"
    b.page.click("#callEnd")
    for p in (a, b):
        p.page.locator("#orbitCall[data-state=idle]").wait_for(state="attached")
        assert not p.page.evaluate("Array.from(document.querySelectorAll('audio,video')).some(v=>v.srcObject?.active)")
    print("PASS", SIZE, "bytes, matching SHA-256, elapsed", round(elapsed, 2), "s, media released", flush=True)


def run(binary, ui):
    with ExitStack() as stack:
        folder = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix="orbit-bulk-")))
        source = folder / "Испытание 🌊.bin"
        target = folder / "Результат.bin"
        digest = generate(source)
        peers = [stack.enter_context(boot(binary, False)) for _ in range(2)]
        lab = stack.enter_context(sync_playwright())
        browser = lab.chromium.launch(headless=True, args=[
            "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream",
            "--mute-audio", "--disable-background-networking"])
        stack.callback(browser.close)
        errors = []
        for p in peers:
            page_for(browser, p, ui, errors)
        connect(*peers)
        reject_and_cancel(*peers, source, target)
        voice_and_bulk(*peers, source, target, digest)
        assert not errors


if __name__ == "__main__":
    cli = ArgumentParser()
    cli.add_argument("binary", type=Path)
    cli.add_argument("--ui", action="store_true")
    options = cli.parse_args()
    try:
        run(options.binary, options.ui)
    except Exception as exc:
        # Browser error text can contain local capabilities. Log only own check lines.
        lines = [f.lineno for f in traceback.extract_tb(exc.__traceback__) if f.filename == __file__]
        raise SystemExit(f"FAIL {type(exc).__name__} at checks {lines}") from None
