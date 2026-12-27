"""Real desktop call page, synthetic audio, private per-pair ICE. No VPN or real capture."""
from argparse import ArgumentParser
from contextlib import ExitStack
import json
from pathlib import Path
import re
from urllib.parse import urlsplit
from urllib.request import Request
from playwright.sync_api import sync_playwright
from transport_pair import boot, http

ROOT = Path(__file__).resolve().parents[1]
ASSETS = ROOT / 'Assets/LocalCall'


def gateway_pair(stack, binary):
    a, b = [stack.enter_context(boot(binary, False)) for _ in range(2)]
    a.command("offer")
    b.command("answer", a.poll("exchange", lambda d: d["Stage"] == "offer", "offer")["Code"])
    a.command("finish", b.poll("exchange", lambda d: d["Stage"] == "answer", "answer")["Code"])
    verified = []
    for peer in (a, b):
        ext = peer.poll("exchange", lambda d: (d.get("Ext") or {}).get("Capable"), "extensions")["Ext"]
        peer.session = ext["Session"]
        verified.append(ext["Verify"])
    assert verified[0] and verified[0] == verified[1]
    for peer in (a, b):
        peer.api("extensions", {"Lane": "confirm"})
    for peer in (a, b):
        peer.poll("exchange", lambda d: d["Ext"]["RemoteOK"] and d["Ext"]["LocalOK"], "verified")
        assert not peer.api("network")["Active"]
    return a, b


def load_page(browser):
    def respond(route):
        url = urlsplit(route.request.url)
        path = url.path.removeprefix("/")
        if url.hostname == "call.orbit.test" and re.fullmatch(r"[a-z0-9-]+\.(?:js|html|css)", path):
            route.fulfill(path=ASSETS / path)
        else:
            route.abort()

    page = browser.new_page()
    page.set_default_timeout(12000)
    page.route("**/*", respond)
    page.add_init_script("""
        window.chrome ??= {};
        window.events = [];
        chrome.webview = Object.assign(new EventTarget(), {
            postMessage: item => events.push(item)
        });
    """)
    page.goto("https://call.orbit.test/index.html")
    page.wait_for_function("events.some(event => event.type === 'ready')")
    emit(page, {"type": "init", "localName": "North", "remoteName": "Lake",
                "settings": {"noise": "0", "overlay": False}})
    return page


def emit(page, command):
    page.evaluate("data => chrome.webview.dispatchEvent(new MessageEvent('message', {data}))", command)


def signal(page, kind, contact, revision, gateway, sdp=None):
    cmd = {"type": kind, "peer": contact, "name": contact, "revision": revision,
           "generation": 0, "ice": gateway, "screenAudio": True, "addresses": [], "sdp": sdp}
    emit(page, cmd)
    if kind.endswith("connect"):
        return
    page.wait_for_function("""([peer,type,revision]) => events.some(
        item => item.peer === peer && (item.revision || 0) === revision &&
            (item.type === type || item.type === 'failed'))""", arg=[contact, kind, revision])
    result = page.evaluate("""([peer,type,revision]) => events.find(
        item => item.peer === peer && (item.revision || 0) === revision && item.type === type)?.sdp""",
                           [contact, kind, revision])
    assert result, "No local WebRTC description for " + kind
    assert len(result) <= 24 * 1024
    if gateway:
        candidates = [line.split() for line in result.splitlines() if line.startswith("a=candidate:")]
        assert candidates and all(line[4] == gateway['LocalIP'] and line[7] == 'relay' for line in candidates)
        for key in ("Username", "Credential", "Url"):
            assert gateway[key] not in result, 'Unexpected local ICE secret in SDP'
    else:
        assert ' typ host' in result and ' typ relay' not in result
    return result


def gateway_config(peer):
    request = Request(peer.base + "native/turn", data=b"", headers={
        "Content-Type": "application/octet-stream", "X-Orbit-Session": peer.session})
    try:
        with http.open(request, timeout=3) as reply:
            return json.loads(reply.read(2048))
    except OSError:
        raise RuntimeError(f"Local ICE unavailable, transport status {peer.process.poll()}") from None


def connect(a, b, gateways=None, revision=0, left="alpha", right="beta"):
    x, y = (gateway_config(p) for p in gateways) if gateways else (None, None)
    if gateways:
        assert x["LocalIP"] == y["PeerIP"] and y["LocalIP"] == x["PeerIP"]
    prefix = "repair-" if revision else ""
    offer = signal(a, prefix + "offer", right, revision, x)
    answer = signal(b, prefix + "answer", left, revision, y, offer)
    signal(a, prefix + "connect", right, revision, None, answer)
    for page, target in [(a, right), (b, left)]:
        page.wait_for_function("""async ([peer, revision, expected]) => {
            const item = peers.get(peer);
            if (!item?.connected || item.revision !== revision || item.control?.readyState !== 'open') return false;
            const report = await item.connection.getStats();
            return selectedMediaRoute(report)?.type === expected &&
                [...report.values()].some(stat => stat.type === 'inbound-rtp' && stat.kind === 'audio' && stat.packetsReceived > 2);
        }""", arg=[target, revision, "relay" if gateways else "direct"])
    print("PASS", "Orbit" if gateways else "LAN", "voice + media control", "restart" if revision else "initial", flush=True)


def check_group(pages):
    # Confirm active media on all six paths after the latest ICE negotiation.
    packets = """async () => Promise.all([...peers.values()].map(async peer => {
        const stats = await peer.connection.getStats();
        return peer.connected && peer.control?.readyState === 'open' ?
            [...stats.values()].filter(s => s.type === 'inbound-rtp' && s.kind === 'audio')
                .reduce((n,s) => n + (s.packetsReceived || 0), 0) : 0;
    }))"""
    baseline = [page.evaluate(packets) for page in pages]
    pages[0].wait_for_timeout(450)
    for page, before in zip(pages, baseline):
        after = page.evaluate(packets)
        assert len(before) == len(after) == 2, f'Group not fully connected {before}, {after}'
        assert all(now > prev for now, prev in zip(after, before)), f'Group audio stalled {before}, {after}'


def check_screen(sender, viewers):
    # The source is always a local synthetic canvas. Never open a desktop picker.
    sender.evaluate("""async () => {
        Object.defineProperty(navigator.mediaDevices, "getDisplayMedia", {value: async () => {
            const canvas = document.createElement('canvas');
            canvas.width = 640;
            canvas.height = 360;
            const ctx = canvas.getContext("2d");
            const stream = canvas.captureStream(20);
            const track = stream.getVideoTracks()[0];
            let tick = 0;
            const draw = () => {
                if (track.readyState !== 'live') return;
                ctx.fillStyle = '#122036';
                ctx.fillRect(0, 0, canvas.width, canvas.height);
                ctx.fillStyle = '#8ff4c1';
                ctx.fillRect((tick++ * 9) % canvas.width, 45, 70, 165);
                setTimeout(draw, 50);
            };
            draw();
            return stream;
        }});
        await setVideo('screen');
    }""")
    for viewer in viewers:
        viewer.wait_for_function("""async () => {
            const peer = peers.get("gamma");
            const report = await peer.connection.getStats();
            return peer.remote.screen && selectedMediaRoute(report)?.type === 'relay' &&
                [...report.values()].some(s => s.type === 'inbound-rtp' && s.kind === 'video' && s.framesDecoded >= 5);
        }""")
    sender.evaluate("setVideo('screen')")
    print("PASS synthetic group screen received over two Orbit links", flush=True)


def check(binary, lan_only):
    with ExitStack() as stack:
        lab = stack.enter_context(sync_playwright())
        browser = lab.chromium.launch(headless=True, args=[
            "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream",
            "--mute-audio", "--disable-background-networking", "--disable-background-timer-throttling"])
        stack.callback(browser.close)
        a, b = load_page(browser), load_page(browser)
        connect(a, b)
        connect(a, b, revision=1)
        if lan_only:
            return
        c = load_page(browser)
        ac = gateway_pair(stack, binary)
        bc = gateway_pair(stack, binary)
        connect(a, c, ac, right="gamma")
        connect(b, c, bc, left="beta", right="gamma")
        check_group([a, b, c])
        check_screen(c, [a, b])
        connect(a, c, ac, revision=1, right="gamma")
        connect(a, c, revision=2, right="gamma")
        connect(a, c, ac, revision=3, right="gamma")
        check_group([a, b, c])
        print("PASS 3-way audio on simultaneous LAN and Orbit links without VPN, route changes", flush=True)
        ab = gateway_pair(stack, binary)
        connect(a, b, ab, revision=2)
        check_group([a, b, c])
        for p in (*ab, *ac, *bc):
            assert not p.api("network")["Active"]
        print("PASS all three links over Orbit, six audio directions, no VPN", flush=True)


if __name__ == "__main__":
    parser = ArgumentParser()
    parser.add_argument("--binary", type=Path, default=ROOT / "artifacts/transport/OrbitTransport.exe")
    parser.add_argument("--lan-only", action="store_true")
    args = parser.parse_args()
    check(args.binary, args.lan_only)
