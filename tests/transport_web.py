"""UI integration in two temporary profiles. All media sources are synthetic."""
from argparse import ArgumentParser
from contextlib import ExitStack
from hashlib import sha256
from pathlib import Path
import json
import tempfile
import time
from playwright.sync_api import sync_playwright
from transport_pair import boot
from transport_metrics import Evidence, PROBE, elapsed, now


def expect_js(page, expression, arg=None, timeout=12000):
    deadline = time.monotonic() + timeout / 1000
    while not page.evaluate(expression, arg):
        if time.monotonic() >= deadline:
            raise TimeoutError("UI condition timed out")
        page.wait_for_timeout(80)


def test(binary, screenshot=None, max_file=False, evidence=None):
    with ExitStack() as stack:
        peers = [stack.enter_context(boot(binary, False)) for _ in range(2)]
        lab = stack.enter_context(sync_playwright())
        browser = lab.chromium.launch(headless=True, args=[
            "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream",
            "--mute-audio", "--disable-background-networking"])
        stack.callback(browser.close)
        if evidence:
            evidence.result["chromium"] = browser.version
            evidence.stage = "landing"
        pages = []
        errors = []
        for i, peer in enumerate(peers):
            pg = browser.new_page(viewport={"width": 1190 if not i else 375, "height": 785})
            pg.set_default_timeout(12000)
            pg.on("pageerror", lambda e: errors.append(type(e).__name__))
            pg.add_init_script(path=Path(__file__).resolve().parents[1] / "Transport" / "desktop-compose.js")
            if evidence:
                pg.add_init_script(script=PROBE)
            pg.goto(peer.base)
            pg.locator("#home").wait_for()
            pg.locator("#begin:enabled").wait_for()
            assert pg.evaluate("document.documentElement.scrollWidth <= innerWidth")
            pages.append(pg)
        a, b = pages
        if screenshot:
            a.screenshot(path=screenshot, animations="disabled")
        print("PASS responsive landing", flush=True)
        if evidence:
            evidence.stage = "invitation"
        a.click("#begin")
        expect_js(a, "document.querySelector('#outCode').value.startsWith('ORB3.')")
        b.click("#accept")
        b.fill("#invite", a.input_value("#outCode"))
        b.click("#begin")
        expect_js(b, "document.querySelector('#outCode').value.startsWith('ANS3.')")
        a.fill("#back", b.input_value("#outCode"))
        if evidence:
            evidence.stage = "handshake"
        a.click("#finish")
        for pg in pages:
            pg.locator("#trustPair:visible").wait_for()
            assert not pg.is_visible("#msg")
        assert a.inner_text("#groups") == b.inner_text("#groups")
        if evidence:
            evidence.stage = "verification"
        a.click("#trustPair")
        assert not a.is_visible("#msg")
        b.click("#trustPair")
        for pg in pages:
            pg.fill("#msg", "Orbit • Тест <img onerror=alert()>")
            pg.click("#send")
            expect_js(pg, "document.querySelector('#messages .mine small')?.textContent.includes('Доставлено')")
            assert pg.evaluate("document.documentElement.scrollWidth <= innerWidth")
        print("PASS matching code, two approvals and ACK", flush=True)
        for pg in pages:
            pg.evaluate("""() => {
                window.testCopies=[];
                Object.defineProperty(navigator,'clipboard',{value:{
                    writeText: async text => window.testCopies.push(text)
                }});
            }""")
            for selector in ('.mine', ':not(.mine)'):
                bubble = pg.locator('#messages .message' + selector).first
                bubble.locator('small').click(button='right')
                pg.keyboard.press('Escape')
                assert not pg.locator('#copyMessage').count()
                bubble.locator('bdi').click(button='right')
                pg.locator('#copyMessage').click()
            copied = pg.evaluate("window.testCopies")
            assert copied == ["Orbit • Тест <img onerror=alert()>"] * 2, repr(copied)
        print("PASS message context menu, Escape and text-only copying in both directions", flush=True)
        if evidence:
            evidence.stage = "text"
            for n in range(7):
                for pg in pages:
                    pg.fill("#msg", f"Тест {n+1}")
                    pg.click("#send")
                    expect_js(pg, """count => Array.from(document.querySelectorAll('#messages .mine small'))
                        .filter(label => label.textContent.includes('Доставлено')).length === count""", n+2)
            evidence.record_text(peers)
            evidence.stage = "paste"
        a.bring_to_front()
        a.locator("#directAttach:enabled").wait_for()
        a.fill("#msg", "Текст останется в черновике")
        # No access to the machine clipboard. Build a local paste event just for this page.
        a.evaluate("""() => {
            window.fixturePaste = async count => {
                const picture = document.createElement('canvas');
                picture.width = 42; picture.height = 24;
                picture.getContext('2d').fillRect(0,0,42,24);
                const png = await new Promise(resolve => picture.toBlob(resolve));
                const transfer = new DataTransfer();
                for(let i=0;i<count;i++) transfer.items.add(new File([png],'test'+i+'.png',{type:'image/png'}));
                return document.getElementById('msg').dispatchEvent(new ClipboardEvent('paste',
                    {clipboardData:transfer,bubbles:true,cancelable:true}));
            };
        }""")
        assert a.evaluate("window.fixturePaste(0)")
        assert not a.evaluate("window.fixturePaste(2)")
        assert a.is_visible("#directHint") and not a.is_visible("#ofSend")
        assert not a.evaluate("window.fixturePaste(1)")
        expect_js(a, "document.getElementById('directPreview')?.naturalWidth===42")
        assert a.input_value("#msg") == "Текст останется в черновике"
        assert a.is_visible("#ofSend") and not b.is_visible("#ofAccept")
        a.click("#ofCancel")
        a.locator("#directPreview").wait_for(state="detached")
        assert not b.is_visible("#ofAccept")
        assert not a.evaluate("window.fixturePaste(1)")
        a.click("#ofSend")
        b.locator("#ofAccept:visible").wait_for()
        assert not b.is_visible("#ofSave")
        b.click("#ofAccept")
        b.locator("#ofSave:visible").wait_for()
        b.click("#ofClear")
        a.locator("#directAttach:enabled").wait_for()
        a.fill("#msg", "")
        print("PASS local preview, draft, cancellation and explicit file consent", flush=True)
        if evidence:
            evidence.stage = "diagnostics"
        a.click("#diagnostics summary")
        with a.expect_download() as save:
            a.click("#saveReport")
        report = json.loads(save.value.path().read_bytes())
        assert report["Ack"] == (8 if evidence else 1) and report["Role"] == "lead" and report["Mode"] == "direct-rtc"
        assert all(isinstance(v, (int, float)) for k, v in report.items() if k not in ("Role", "Mode"))
        print("PASS diagnostics omit messages, codes, identity and addresses", flush=True)
        a.click("#diagnostics summary")
        if evidence:
            evidence.stage = "network_consent"
        a.click("#openNetwork")
        a.click("#netRequest")
        b.click("#netRequest")
        for pg in pages:
            pg.locator("#netStart:visible").wait_for()
        b.click("#netStop")
        a.locator("#netStart").wait_for(state="hidden")
        print("PASS network invitation and withdrawal without an OS route", flush=True)
        if evidence:
            evidence.stage = "file"
        with tempfile.TemporaryDirectory() as work:
            cap = 16 * 1024 * 1024
            if max_file:
                big = Path(work) / "over-limit.bin"
                with big.open("wb") as file:
                    file.truncate(cap + 1)
                with a.expect_file_chooser() as picker:
                    a.click("#ofChoose")
                picker.value.set_files(big)
                assert "16 МиБ" in a.inner_text("#ofStatus")
                assert not a.is_visible("#ofSend")
            with a.expect_file_chooser() as picker:
                a.click("#directAttach")
            picker.value.set_files({"name": "decline.bin", "mimeType": "application/octet-stream", "buffer": b"demo"})
            a.click("#ofSend")
            b.click("#ofDecline")
            a.locator("#ofChoose:visible").wait_for()
            assert not b.is_visible("#ofSave")
            sizes = [0, 24577, 262150]
            if max_file:
                sizes += [16383, 16384, 16385, cap]
            for i, size in enumerate(sizes):
                source, target = pages[i % 2], pages[1 - i % 2]
                payload = (bytes(range(251)) * (size // 251 + 1))[:size]
                with source.expect_file_chooser() as picker:
                    source.click("#ofChoose")
                picker.value.set_files({"name": "orbit.bin", "mimeType": "application/octet-stream", "buffer": payload})
                source.click("#ofSend")
                accepted = time.monotonic()
                target.click("#ofAccept")
                target.locator("#ofSave:visible").wait_for(timeout=120000)
                with target.expect_download() as save:
                    target.click("#ofSave")
                path = Path(work) / f"received-{i}.bin"
                save.value.save_as(path)
                matched = sha256(path.read_bytes()).digest() == sha256(payload).digest()
                if evidence:
                    evidence.result["files"].append({"sender": "lead" if source == a else "peer",
                        "bytes": size, "matched": matched, "verified_utc": now(),
                        "accept_to_disk_check_ms": elapsed(accepted)})
                assert matched
                target.click("#ofClear")
                print("PASS consent, transfer, disk save and SHA-256", size, flush=True)
        if evidence:
            evidence.stage = "decline"
        a.click("#callAudio")
        b.click("#callDecline")
        a.wait_for_selector("#orbitCall[data-state=idle]", state="attached")
        for mode, caller, recipient in (("Audio", a, b), ("Video", b, a)):
            if evidence:
                evidence.stage = mode.lower()
            caller.click("#call" + mode)
            recipient.click("#callAccept")
            for pg in pages:
                pg.wait_for_selector("#orbitCall[data-state=connected]", state="attached", timeout=25000)
                expect_js(pg, """video => {
                    let stats = document.querySelector('#callStats').dataset;
                    return +stats.inAudio>0 && +stats.outAudio>0 &&
                        (!video || (+stats.inFrames>0 && +stats.outFrames>0));
                }""", arg=mode == "Video", timeout=20000)
            for pg in pages:
                expect_js(pg, """first => {
                    const d = document.querySelector('#callStats').dataset;
                    return +d.inAudio > +first.inAudio && (!+first.inFrames || +d.inFrames > +first.inFrames);
                }""", arg=pg.eval_on_selector("#callStats", "el=>({...el.dataset})"))
            if evidence:
                samples = [pg.evaluate("fixtureMedia()") for pg in pages]
                caller.wait_for_timeout(3000)
                evidence.record_call(pages, samples, mode == "Video")
                evidence.stage = "track_cleanup"
            caller.click("#callMic")
            caller.click("#callMic")
            recipient.click("#callEnd")
            for pg in pages:
                pg.wait_for_selector("#orbitCall[data-state=idle]", state="attached")
                assert not pg.evaluate("Array.from(document.querySelectorAll('audio,video')).some(v=>v.srcObject?.active)")
            print("PASS synthetic", mode, "both directions and cleanup", flush=True)
        assert not errors, errors


if __name__ == "__main__":
    cli = ArgumentParser()
    cli.add_argument("binary", type=Path)
    cli.add_argument("--landing", type=Path)
    cli.add_argument("--max-file", action="store_true")
    cli.add_argument("--measure", type=Path, help="write one local JSON report to a new path")
    args = cli.parse_args()
    evidence = Evidence(args.measure) if args.measure else None
    success = False
    try:
        test(args.binary, args.landing, args.max_file, evidence)
        success = True
    finally:
        if evidence:
            evidence.finish(success)
