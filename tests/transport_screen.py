"""Synthetic display track through the real C1 connection. Never capture the desktop."""
from argparse import ArgumentParser
from contextlib import ExitStack
from pathlib import Path
from playwright.sync_api import sync_playwright
from transport_metrics import PROBE, media_interval
from transport_pair import boot
from transport_web import expect_js

DISPLAY = """
(() => {
    const devices = navigator.mediaDevices;
    const getMic = devices.getUserMedia.bind(devices);
    const test = window.testScreen = {camera:0, requests:0, policy:'reject', tracks:[]};
    devices.getUserMedia = options => {
        if (options.video) {
            test.camera++;
            throw new Error('test blocks camera access');
        }
        return getMic(options);
    };
    Object.defineProperty(devices, 'getDisplayMedia', {value: async options => {
        test.requests++;
        if (test.policy==='reject') throw new DOMException('test refused','NotAllowedError');
        if (test.policy==='wait') await new Promise(resolve=>{test.approve=resolve});
        const canvas=document.createElement('canvas'), p=canvas.getContext('2d',{alpha:false});
        canvas.width=options.video.width.max;
        canvas.height=options.video.height.max;
        const fps=options.video.frameRate.max;
        test.target=[canvas.width,canvas.height,fps,options.audio];
        const stream=canvas.captureStream(fps);
        const t=stream.getVideoTracks()[0];
        test.tracks.push(t);
        let seq=0;
        const draw=()=>{
            if(t.readyState==='ended')return;
            p.fillStyle='#192e3d';p.fillRect(0,0,canvas.width,canvas.height);
            p.fillStyle='#df7256';p.fillRect((seq++*7)%canvas.width,64,100,100);
            requestAnimationFrame(draw);
        };
        draw();
        return stream;
    }});
})();
"""


def check(binary):
    with ExitStack() as stack:
        peers = [stack.enter_context(boot(binary, False)) for _ in range(2)]
        lab = stack.enter_context(sync_playwright())
        browser = lab.chromium.launch(headless=True, args=[
            "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream",
            "--mute-audio", "--disable-background-networking", "--disable-background-timer-throttling"])
        stack.callback(browser.close)
        pages, errors = [], []
        for i, peer in enumerate(peers):
            pg = browser.new_page(viewport={"width": 1200 if not i else 375, "height": 800})
            pg.set_default_timeout(12000)
            pg.on("pageerror", lambda e: errors.append(type(e).__name__))
            pg.add_init_script(script=PROBE)
            pg.add_init_script(script=DISPLAY)
            pg.goto(peer.base)
            pages.append(pg)
        a,b = pages
        a.click("#begin")
        expect_js(a, "document.querySelector('#outCode').value.startsWith('ORB3.')")
        b.click("#accept")
        b.fill("#invite",a.input_value("#outCode"))
        b.click("#begin")
        expect_js(b, "document.querySelector('#outCode').value.startsWith('ANS3.')")
        a.fill("#back",b.input_value("#outCode"))
        a.click("#finish")
        for pg in pages:
            pg.locator("#trustPair:visible").wait_for()
        assert a.inner_text("#groups") == b.inner_text("#groups")
        a.click("#trustPair")
        b.click("#trustPair")
        a.click("#callDesk")
        b.click("#callListen")
        for pg in pages:
            pg.wait_for_selector("#orbitCall[data-state=connected]", state="attached", timeout=25000)
            assert pg.evaluate("testScreen.requests===0 && testScreen.camera===0")
            assert pg.evaluate("document.documentElement.scrollWidth <= innerWidth")
        a.bring_to_front()
        a.eval_on_selector("#callShare","el=>el.click()")
        assert a.evaluate("testScreen.requests===0")
        a.click("#callShare")
        expect_js(a, "testScreen.requests===1 && document.getElementById('desktopShareHint').textContent.includes('отменён')")
        print("PASS voice, no camera, no automatic capture, refused picker",flush=True)
        a.evaluate("testScreen.policy='ok'")
        for opt,w,h,fps in (("0",1280,720,30),("2",1920,1080,60)):
            a.select_option("#shareMode",opt)
            a.click("#callShare")
            expect_js(a,"testScreen.tracks.at(-1)?.readyState==='live'")
            assert a.evaluate("testScreen.target")==[w,h,fps,False]
            expect_js(b,"document.getElementById('callRemote').videoWidth>0")
            expect_js(a,"document.getElementById('shareReading').textContent.includes('кадр/с')",timeout=17000)
            b.click("#shareZoom")
            size=b.locator("#callStage").bounding_box()
            assert 0.79 < size["width"]/375 < 0.94 and 0.79 < size["height"]/800 < 0.94, size
            b.keyboard.press("Escape")
            assert not b.is_visible("#shareClose")
            first=b.evaluate("fixtureMedia()")
            a.wait_for_timeout(3100)
            sample=media_interval(first,b.evaluate("fixtureMedia()"))
            assert sample["decoded"]>0 and sample["audio_in_bytes"]>0
            print("PASS target",w,h,fps,"receiver",b.evaluate("[callRemote.videoWidth,callRemote.videoHeight]"),
                  "decoded fps",round(sample["decoded"]*1000/sample["interval_ms"],1),flush=True)
            a.click("#callShare")
            expect_js(a,"testScreen.tracks.every(t=>t.readyState==='ended')")
        a.evaluate("testScreen.policy='wait'")
        a.click("#callShare")
        expect_js(a,"!!testScreen.approve")
        b.click("#callEnd")
        a.wait_for_selector("#orbitCall[data-state=idle]",state="attached")
        a.evaluate("testScreen.approve()")
        expect_js(a,"testScreen.tracks.length===3&&testScreen.tracks.every(t=>t.readyState==='ended')")
        for pg in pages:
            assert pg.evaluate("testScreen.camera===0")
            assert not pg.evaluate("Array.from(document.querySelectorAll('audio,video')).some(v=>v.srcObject?.active)")
        assert not errors,errors
        print("PASS late picker after peer hangup stops all tracks",flush=True)


if __name__=="__main__":
    cli=ArgumentParser()
    cli.add_argument("binary",type=Path)
    check(cli.parse_args().binary)
