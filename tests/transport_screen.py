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
    devices.getUserMedia = async options => {
        if (!options.video) return getMic(options);
        test.camera++;
        if (!test.allowSyntheticCamera) throw new Error('test blocks camera access');
        const canvas=document.createElement('canvas'), pen=canvas.getContext('2d',{alpha:false});
        canvas.width=320;
        canvas.height=240;
        const stream=options.audio ? await getMic({audio:options.audio,video:false}) : new MediaStream();
        const camera=test.cameraTrack=canvas.captureStream(20).getVideoTracks()[0];
        stream.addTrack(camera);
        let frame=0;
        function draw() {
            if (camera.readyState!=='live') return;
            pen.fillStyle='#283952';pen.fillRect(0,0,320,240);
            pen.fillStyle='#61d3b6';pen.fillRect((frame++*4)%320,60,55,120);
            requestAnimationFrame(draw);
        }
        draw();
        return stream;
    };
    const replace=RTCRtpSender.prototype.replaceTrack;
    RTCRtpSender.prototype.replaceTrack=async function(next) {
        if (!test.tracks.includes(next)) return replace.call(this,next);
        test.sender=this;
        if (test.swap==='reject') throw new DOMException('synthetic refusal','InvalidModificationError');
        await replace.call(this,next);
        if (test.swap==='end') next.stop();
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


def check_phone_guard(browser):
    # Exercise the desktop chooser race without a phone or a real capture
    # picker. The fake DOM supplies only the C1 symbols used by screen.js.
    pg = browser.new_page()
    try:
        pg.set_content("""<div id="orbitCall"><button id="callVideo"></button>
            <div id="callConsent"><button id="callAccept"></button></div>
            <div id="callStage"><video id="callLocal"></video></div>
            <button id="callCamera"></button></div>""")
        pg.evaluate("""() => {
            const sender = {replaceTrack: async () => ++attempt.swaps};
            const source = {readyState:'live',stop:()=>source.readyState='ended'};
            const call = {state:'connected',orbitPhoneBusy:true,
                pc:{signalingState:'stable',getTransceivers:()=>[{sender,receiver:{track:{kind:'video'}}}]}};
            const test = {requests:0,swaps:0,source};
            Object.assign(window,{attempt:test,active:call,current:c=>c===call,video:()=>true,
                supported:true,canSignal:()=>true,track:()=>null,root:document.getElementById('orbitCall'),
                local:document.getElementById('callLocal'),el:name=>document.getElementById('call'+name),
                paint:()=>orbitScreen.draw(),stopped:s=>s.getTracks().forEach(t=>t.stop())});
            Object.defineProperty(navigator,'mediaDevices',{value:{getDisplayMedia:()=>{
                test.requests++;
                return new Promise(resolve=>{test.approve=()=>resolve({
                    getTracks:()=>[source],getVideoTracks:()=>[source]})});
            }}});
        }""")
        pg.add_script_tag(path=Path(__file__).resolve().parents[1] / "Transport" / "screen.js")
        pg.evaluate("orbitScreen.draw()")
        assert pg.is_disabled("#callShare") and pg.is_disabled("#shareMode")
        pg.evaluate("active.orbitPhoneBusy=false; orbitScreen.draw()")
        pg.click("#callShare")
        assert pg.evaluate("active.orbitPending && attempt.requests===1")
        # A transient handover while the native chooser is open must also
        # invalidate the pending picker once the phone releases the source.
        pg.evaluate("active.orbitPhoneBusy=true; orbitScreen.draw(); active.orbitPhoneBusy=false; attempt.approve()")
        expect_js(pg,"attempt.source.readyState==='ended' && !active.orbitPending")
        assert pg.evaluate("!active.orbitSharing && attempt.swaps===0")
        assert pg.is_enabled("#callShare")
        print("PASS phone source blocks desktop sharing and cancels a late chooser",flush=True)
    finally:
        pg.close()


def check(binary):
    with ExitStack() as stack:
        peers = [stack.enter_context(boot(binary, False)) for _ in range(2)]
        lab = stack.enter_context(sync_playwright())
        browser = lab.chromium.launch(headless=True, args=[
            "--use-fake-device-for-media-stream", "--use-fake-ui-for-media-stream",
            "--mute-audio", "--disable-background-networking", "--disable-background-timer-throttling"])
        stack.callback(browser.close)
        check_phone_guard(browser)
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

        # A second call has a CPU-generated camera. Failure before replacing
        # the source must keep it enabled. Failure after replacement must also
        # reattach it. Neither case may require the other person to redial.
        a.evaluate("testScreen.allowSyntheticCamera=true; testScreen.policy='ok'")
        a.click("#callVideo")
        b.click("#callListen")
        for pg in pages:
            pg.wait_for_selector("#orbitCall[data-state=connected]",state="attached",timeout=25000)
        expect_js(a,"testScreen.cameraTrack?.readyState==='live' && testScreen.cameraTrack.enabled")
        expect_js(b,"callRemote.videoWidth===320")
        for mode in ("reject","end"):
            a.evaluate("mode => {testScreen.swap=mode; testScreen.sender=null}",mode)
            a.click("#callShare")
            expect_js(a,"testScreen.sender && testScreen.tracks.at(-1)?.readyState==='ended' && !document.getElementById('callShare').disabled")
            assert a.evaluate("testScreen.sender.track===testScreen.cameraTrack && testScreen.cameraTrack.enabled")
            first=b.evaluate("fixtureMedia()")
            a.wait_for_timeout(1450)
            sample=media_interval(first,b.evaluate("fixtureMedia()"))
            assert sample["decoded"]>0 and sample["audio_in_bytes"]>0
            print("PASS camera and audio continue after screen swap",mode,flush=True)
        a.evaluate("testScreen.swap='ok'")
        a.select_option("#shareMode","0")
        a.click("#callShare")
        expect_js(a,"testScreen.sender.track===testScreen.tracks.at(-1) && testScreen.sender.track.enabled && !testScreen.cameraTrack.enabled")
        expect_js(b,"callRemote.videoWidth>320")
        a.click("#callShare")
        expect_js(a,"testScreen.sender.track===testScreen.cameraTrack && !testScreen.cameraTrack.enabled")
        a.click("#callEnd")
        expect_js(a,"testScreen.cameraTrack.readyState==='ended' && testScreen.tracks.every(t=>t.readyState==='ended')")
        assert not errors,errors
        print("PASS retry without redial, successful sharing leaves the camera off",flush=True)


if __name__=="__main__":
    cli=ArgumentParser()
    cli.add_argument("binary",type=Path)
    check(cli.parse_args().binary)
