"""Two isolated Orbit hosts and Chromium calls with synthetic media.

Simulate one disconnected event. Separately suspend only our own fixture
child. ICE, SDP, the signaling bridge, peer connection and RTP are real.
"""
from contextlib import ExitStack
from pathlib import Path
import tempfile
from playwright.sync_api import sync_playwright
from transport_pair import boot
from transport_group_recovery import chat_pair, interrupted
from transport_mesh import Node
from transport_web import expect_js


PROBE = r"""
(() => {
    let active, before, calls = 0;
    const Original = window.RTCPeerConnection;
    const getMedia = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
    navigator.mediaDevices.getUserMedia = (...args) => { calls++; return getMedia(...args); };
    window.RTCPeerConnection = class extends Original {
        constructor(...args) { super(...args); active = this; }
    };
    const ufrag = sdp => /^a=ice-ufrag:([^\r\n]+)/m.exec(sdp || '')?.[1];
    window.markCall = () => {
        before = { pc:active, calls, local:ufrag(active.localDescription.sdp),
                   remote:ufrag(active.remoteDescription.sdp),
                   mic:active.getSenders().find(s => s.track?.kind === 'audio').track };
    };
    window.notifyLoss = () => {
        Object.defineProperty(active, 'connectionState', {value:'disconnected', configurable:true});
        active.dispatchEvent(new Event('connectionstatechange'));
        delete active.connectionState;
    };
    window.changed = () => before.pc === active && active.connectionState === 'connected' &&
        active.signalingState === 'stable' && before.local && before.remote &&
        before.local !== ufrag(active.localDescription?.sdp) &&
        before.remote !== ufrag(active.remoteDescription?.sdp) &&
        calls === before.calls && before.mic.readyState === 'live' &&
        before.mic === active.getSenders().find(s => s.track?.kind === 'audio')?.track &&
        document.querySelector('#orbitCall').dataset.state === 'connected';
    window.packets = async () => {
        let packets = 0;
        for (const r of (await active.getStats()).values())
            if (r.type === 'inbound-rtp' && r.kind === 'audio') packets += r.packetsReceived || 0;
        return packets;
    };
})();
"""


def inline_room(binary, browser):
    """Run the Android chat's actual JS, substituting only the Java host callbacks."""
    assets = Path(__file__).resolve().parents[1] / "mobile/android/assets"
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        left, right = [Node(binary, root, name) for name in "AB"]
        for node in (left, right):
            stack.callback(node.close)
            node.boot()
        chat_pair(left, right)
        pages = []
        for node, peer in ((left, right), (right, left)):
            pg = browser.new_page(viewport={"width": 375, "height": 785})
            stack.callback(pg.close)
            pg.add_init_script(script=PROBE)
            ticket = node.row(peer)["Ticket"]
            pg.goto(f"http://127.0.0.1:{node.port}{node.route[:-5]}peer/{ticket}/")
            pg.evaluate("""() => {
                document.documentElement.dataset.orbitGroup = 'true';
                document.documentElement.dataset.orbitInline = 'true';
                window.OrbitMobileDirectory = {session() {}, unread() {}, receive() {}};
                window.transitions = [];
                window.OrbitExport = {inlineHeight() {}, inlineBusy() {}, inlineCall(v) {transitions.push(v)}};
            }""")
            for name in ["call-projection.js", "direct-mobile.js", "direct-photo.js"]:
                pg.evaluate((assets / name).read_text(encoding="utf-8"))
            pg.add_style_tag(content=(assets / "direct-mobile.css").read_text(encoding="utf-8"))
            expect_js(pg, "!document.querySelector('#callAudio').disabled")
            pages.append(pg)
        a, b = pages
        a.evaluate("OrbitMobilePanel.openAction('AUDIO', 10000)")
        b.click("#callAccept")
        for pg in pages:
            pg.wait_for_selector("#orbitCall[data-state=connected]", state="attached")
            expect_js(pg, "async () => await packets() > 5")
            pg.evaluate("markCall()")
        with interrupted(right):
            a.wait_for_selector("#orbitCall[data-state=reconnecting]", state="attached", timeout=11000)
            a.wait_for_timeout(800)
        for pg in pages:
            pg.wait_for_selector("#orbitCall[data-state=connected]", state="attached")
            expect_js(pg, "async n => await packets() > n + 10", arg=pg.evaluate("packets()"))
            assert pg.evaluate("transitions.filter(Boolean).length === 1 && transitions.at(-1) === true")
        a.evaluate("notifyLoss()")
        for pg in pages:
            expect_js(pg, "changed()")
            expect_js(pg, "async n => await packets() > n + 10", arg=pg.evaluate("packets()"))
        a.click("#callEnd")
        for pg in pages:
            expect_js(pg, "transitions.at(-1) === false")
        print("PASS Android inline JS + two OG3 peers, signaling outage and ICE restart", flush=True)


def main():
    binary = Path(__file__).resolve().parents[1] / "artifacts/transport/OrbitTransport.exe"
    with ExitStack() as stack:
        peers = [stack.enter_context(boot(binary, False)) for _ in range(2)]
        lab = stack.enter_context(sync_playwright())
        browser = lab.chromium.launch(headless=True, args=[
            "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream",
            "--mute-audio", "--disable-background-networking"])
        stack.callback(browser.close)
        inline_room(binary, browser)
        pages = []
        for peer, width in zip(peers, (1190, 375)):
            peer.binary = binary
            pg = browser.new_page(viewport={"width": width, "height": 785})
            pg.set_default_timeout(16000)
            pg.add_init_script(script=PROBE)
            pg.goto(peer.base)
            pg.locator("#begin:enabled").wait_for()
            pages.append(pg)
        a, b = pages
        a.click("#begin")
        expect_js(a, "document.querySelector('#outCode').value.startsWith('ORB3.')")
        b.click("#accept")
        b.fill("#invite", a.input_value("#outCode"))
        b.click("#begin")
        expect_js(b, "document.querySelector('#outCode').value.startsWith('ANS3.')")
        a.fill("#back", b.input_value("#outCode"))
        a.click("#finish")
        for pg in pages:
            pg.locator("#trustPair:visible").wait_for()
        assert a.inner_text("#groups") == b.inner_text("#groups")
        for pg in pages:
            pg.click("#trustPair")
        for mode, affected in (("Audio", a), ("Video", b)):
            a.click("#call" + mode)
            b.click("#callAccept")
            for pg in pages:
                pg.wait_for_selector("#orbitCall[data-state=connected]", state="attached")
                expect_js(pg, "async () => await packets() > 5")
                pg.evaluate("markCall()")
            affected.evaluate("notifyLoss()")
            for pg in pages:
                expect_js(pg, "changed()")
                expect_js(pg, "async n => await packets() > n + 10", arg=pg.evaluate("packets()"))
            if mode == "Audio":
                with interrupted(peers[1]):
                    a.wait_for_selector("#orbitCall[data-state=reconnecting]", state="attached", timeout=11000)
                    a.wait_for_timeout(800)
                for pg in pages:
                    expect_js(pg, "changed()")
                    expect_js(pg, "async n => await packets() > n + 10", arg=pg.evaluate("packets()"))
                print("PASS temporary signaling outage, same connected audio call", flush=True)
            b.click("#callEnd")
            for pg in pages:
                pg.wait_for_selector("#orbitCall[data-state=idle]", state="attached")
            print("PASS", mode, "both ICE generations changed, same mic, two-way RTP", flush=True)


if __name__ == "__main__":
    main()
