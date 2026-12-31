"""Two local Direct hosts, a synthetic phone with the Android assistant JS,
and a stub of the WebView message pipe. Never use a physical camera or mic."""
from argparse import ArgumentParser
from contextlib import ExitStack
from pathlib import Path
import ipaddress
import re
import socket
from uuid import uuid4

from playwright.sync_api import sync_playwright
from transport_pair import boot
from transport_web import expect_js

ROOT = Path(__file__).resolve().parents[1]
MEDIA = """
(() => {
    window.pcs=[];
    const PC=RTCPeerConnection;
    window.RTCPeerConnection=class extends PC {
        constructor(opts){super(opts); pcs.push(this)}
    };
    window.fixtureStats=async i=>{
        const values=await pcs[i].getStats();
        let energy=0,frames=0;
        for(const v of values.values()) if(v.type==='inbound-rtp') {
            if(v.kind==='audio')energy+=v.totalAudioEnergy||0;
            if(v.kind==='video')frames+=v.framesDecoded||0;
        }
        return {energy,frames};
    };
    window.fixtureVideo=(color)=>{
        const canvas=document.createElement('canvas'), ctx=canvas.getContext('2d');
        canvas.width=320;canvas.height=240;
        const t=canvas.captureStream(20).getVideoTracks()[0];
        let f=0;
        const draw=()=>{
            ctx.fillStyle=color;ctx.fillRect(0,0,320,240);
            ctx.fillStyle='#fefffe';ctx.fillRect(20,++f%240,10,5);
            if(t.readyState==='live')setTimeout(draw,50);
        };
        draw();
        return t;
    };
    window.fixtureColor=(id)=>{
        const element=document.getElementById(id);
        const ctx=document.createElement('canvas').getContext('2d');
        if(!element.videoWidth)return -1;
        ctx.drawImage(element,0,0,1,1);
        const a=ctx.getImageData(0,0,1,1).data;
        return a[0]+a[1]+a[2]<80?-1:a.indexOf(Math.max(a[0],a[1],a[2]));
    };
    window.fixtureCaptures=0;
    navigator.mediaDevices.getUserMedia=async o=>{
        window.fixtureCaptures++;
        const stream=new MediaStream();
        if(o.audio){
            const ctx=window.testAudio=new AudioContext(), src=ctx.createOscillator(), gain=ctx.createGain();
            gain.gain.value=.18;
            src.frequency.value=window.pilotHz||305;
            const output=ctx.createMediaStreamDestination();
            src.connect(gain).connect(output);src.start();await ctx.resume();
            stream.addTrack(output.stream.getAudioTracks()[0]);
        }
        if(o.video)stream.addTrack(fixtureVideo(window.testColor));
        window.fixtureStream=stream;
        return stream;
    };
})();
"""
PIPE = """
(() => {
    if(!window.chrome)window.chrome={};
    const h=window.chrome.webview=new EventTarget();
    window.events=[];
    h.postMessage=msg=>{
        if(msg.startsWith('direct1|'))window.statusParts=msg.split('|');
        if(msg.startsWith('note1|begin|'))queueMicrotask(()=>nativeSend('direct1|note-ok|'+msg.slice(12)));
        if(msg.startsWith('phone1|'))events.push(JSON.parse(msg.split('|').slice(3).join('|')));
    };
    window.nativeSend=data=>h.dispatchEvent(new MessageEvent('message',{data}));
    window.phoneSend=([packet,epoch])=>{
        nativeSend('direct1|phone|'+(epoch||statusParts[1]+'|'+statusParts[2])+'|'+JSON.stringify(packet));
    };
})();
"""
PHONE = """
window.logs=[];
window.OrbitPhoneVoice={send:(kind,payload)=>{logs.push(kind);if(kind==='offer')window.offer=payload;}};
window.CallProjection=class {
    constructor(use){this.use=use;}
    update(enabled) {
        if(enabled&&!this.track){this.track=fixtureVideo('#1334de');this.use(this.track);}
        else if(!enabled&&this.track){this.track.stop();this.track=null;this.use(null);}
    }
};
window.replaceProjectedTrack=(sender,track)=>sender.replaceTrack(track);
"""


def local_ip(sdp):
    for value in re.findall(r"^a=candidate:\S+ 1 udp \d+ (\S+) \d+ typ host", sdp, re.I | re.M):
        if re.fullmatch(r"[0-9.]+", value) and ipaddress.ip_address(value).version == 4:
            return value
    return next((addr[4][0] for addr in socket.getaddrinfo(socket.gethostname(),None,socket.AF_INET)
                 if not addr[4][0].startswith("127.")), "127.0.0.1")


def notes(a,b,inline=False):
    # A programmatic click must never start capture.
    a.set_viewport_size(dict(width=350,height=740))
    a.wait_for_selector("#voiceNote:visible")
    assert a.evaluate("!!document.getElementById('directAttach') && compose.scrollWidth<=compose.clientWidth")
    a.evaluate("voiceNote.click()")
    assert a.evaluate("!fixtureCaptures && voiceDraft.hidden")
    a.click("#voiceNote")
    a.wait_for_selector("#draftStop:visible")
    a.evaluate("nativeSend('direct1|note-stop')")
    expect_js(a,"voiceDraft.hidden && fixtureStream.getAudioTracks()[0].readyState==='ended'")
    for decision in ("draftDiscard","draftOffer"):
        a.click("#voiceNote")
        a.wait_for_selector("#draftStop:visible")
        a.wait_for_timeout(850)
        a.click("#draftStop")
        a.wait_for_selector("#voicePreview")
        assert a.evaluate("fixtureStream.getAudioTracks()[0].readyState==='ended'")
        a.click("#"+decision)
        if decision=="draftDiscard":
            assert a.evaluate("voiceDraft.hidden && !document.getElementById('voicePreview')")
    b.wait_for_selector("#playVoice:visible")
    assert not b.is_visible("#ofAccept") and not b.is_visible("#ofSave")
    b.evaluate("document.getElementById('playVoice').click()")
    assert b.evaluate("!document.querySelector('#acceptedMedia audio') && !document.getElementById('playVoice').disabled")
    b.click("#playVoice")
    expect_js(b,"document.querySelector('#acceptedMedia audio')?.currentTime>0")
    assert not b.is_visible("#ofSave") and b.is_enabled("#voiceNote")
    b.click("#acceptedMedia .voiceDismiss")
    assert b.evaluate("acceptedMedia.hidden && !document.querySelector('#acceptedMedia audio')")
    if inline:
        # A second native mic tap should work on the same live channel, even
        # after a cancelled recording. No extra page or file picker involved.
        expect_js(b,"!window.noteHeight")
        b.evaluate("OrbitMobilePanel.openAction('VOICE',12000)")
        b.wait_for_selector("#draftStop:visible")
        b.click("#draftDiscard")
        expect_js(b,"!window.noteHeight")
        b.evaluate("OrbitMobilePanel.openAction('VOICE',12000)")
        b.wait_for_selector("#draftStop:visible")
        b.wait_for_timeout(900)
        b.click("#draftStop")
        b.click("#draftOffer")
        a.wait_for_selector("#playVoice:visible")
        a.click("#playVoice")
        expect_js(a,"document.querySelector('#acceptedMedia audio')?.currentTime>0")
        a.click("#acceptedMedia .voiceDismiss")
        print("PASS inline incoming voice, cancel, reply and playback",flush=True)
        return
    # Simulate the Android F1 picker with a tiny real PNG.
    import base64
    photo=b.evaluate("""() => {
        const c=document.createElement('canvas');
        c.width=91; c.height=24;
        return c.toDataURL('image/png').split(',')[1];
    }""")
    with b.expect_file_chooser() as picker:
        b.click("#ofChoose")
    picker.value.set_files(dict(name="photo.png",mimeType="image/png",buffer=base64.b64decode(photo)))
    b.click("#ofSend")
    a.click("#ofAccept")
    a.click("#previewAccepted")
    expect_js(a,"document.querySelector('#acceptedMedia img')?.naturalWidth===91")
    a.click("#ofClear")
    assert a.evaluate("acceptedMedia.hidden && !document.querySelector('#acceptedMedia img')")
    a.evaluate("fixtureCaptures=0")
    a.set_viewport_size(dict(width=1280,height=780))
    print("PASS voice consent, suspension, discard, preview, offer, playback and verified photo",flush=True)


def check(binary,inline=False):
    with ExitStack() as cleanup:
        hosts=[cleanup.enter_context(boot(binary,False)) for _ in range(2)]
        lab=cleanup.enter_context(sync_playwright())
        browser=lab.chromium.launch(headless=True,args=[
            "--use-fake-device-for-media-stream","--use-fake-ui-for-media-stream",
            "--mute-audio","--disable-background-networking","--disable-background-timer-throttling",
            "--autoplay-policy=no-user-gesture-required"])
        cleanup.callback(browser.close)
        a,b,phone=[browser.new_page() for _ in range(3)]
        errors=[]
        for i,page in enumerate((a,b,phone)):
            page.set_default_timeout(12000)
            page.on("pageerror",lambda e: errors.append(type(e).__name__))
            page.add_init_script(script=MEDIA+f"window.pilotHz={350+i*180};window.testColor='{['#9b2099','#14cc17','#dd1617'][i]}';")
        a.add_init_script(script=PIPE+(ROOT/"Transport/desktop-bridge.js").read_text("utf-8")
                          +"\n"+(ROOT/"Transport/desktop-compose.js").read_text("utf-8"))
        phone.route("**/*",lambda route:route.fulfill(content_type="text/html",body=
            '<audio id="incoming" autoplay></audio><video id="returnVideo" autoplay muted></video><video id="selfView" autoplay muted></video>'))
        phone.goto(hosts[0].base+"test-assistant")
        phone.add_script_tag(content=PHONE)
        phone.add_script_tag(path=ROOT/"Assets/LocalCall/voice-ice.js")
        phone.add_script_tag(path=ROOT/"mobile/android/assets/orbit-voice.js")
        if inline:
            import mobile_direct_ui as mobile
            b.add_init_script(script=mobile.stub.split('window.fetch=')[0])
        a.goto(hosts[0].base)
        b.goto(hosts[1].base)
        a.evaluate("nativeSend('direct1|foreground');nativeSend('direct1|available')")
        a.click("#begin")
        expect_js(a,"document.querySelector('#outCode').value.startsWith('ORB3.')")
        b.click("#accept")
        b.fill("#invite",a.input_value("#outCode"))
        b.click("#begin")
        expect_js(b,"document.querySelector('#outCode').value.startsWith('ANS3.')")
        a.fill("#back",b.input_value("#outCode"))
        a.click("#finish")
        for p in (a,b):
            p.locator("#trustPair:visible").wait_for()
        assert a.inner_text("#groups")==b.inner_text("#groups")
        a.click("#trustPair")
        b.click("#trustPair")
        a.bring_to_front()
        if inline:
            b.set_viewport_size(dict(width=390,height=498))
            b.evaluate("""() => {
                Object.assign(document.documentElement.dataset,{orbit:'dark',orbitGroup:'true',orbitInline:'true'});
                Object.assign(window.OrbitExport,{
                    inlineHeight:h=>window.noteHeight=h, inlineBusy:b=>window.noteBusy=b, inlineCall:c=>window.calling=c
                });
            }""")
            theme = mobile.read(mobile.src/'desktop-theme.css').partition('/* A confirmed session lives')[0]
            b.add_style_tag(content=theme+mobile.read(mobile.mobile/'direct-mobile.css')+mobile.palette)
            b.evaluate(mobile.read(mobile.mobile/'call-projection.js')+'\n'+mobile.read(mobile.mobile/'direct-mobile.js'))
            b.evaluate("OrbitMobilePanel.openAction('INBOX',12000)")
        notes(a,b,inline)
        a.click("#callVideo")
        b.click("#callAccept")
        for p in (a,b):
            p.wait_for_selector("#orbitCall[data-state=connected]",state="attached",timeout=25000)
        if inline:
            expect_js(b,"window.calling && noteHeight>0")
            assert not b.is_visible("#chatPanel")
            b.click("#callEnd")
            expect_js(b,"!window.calling && !noteHeight")
            expect_js(a,"orbitCall.dataset.state==='idle'")
            assert not errors,errors
            print("PASS inline call, hangup and return to zero height",flush=True)
            return
        expect_js(a,"statusParts && (Number(statusParts[4]) & 32)!==0")
        print("PASS two verified endpoints, assistant available after answer",flush=True)
        phone.evaluate("startOrbitVoice(true,true,false,true)")
        expect_js(phone,"typeof window.offer==='string'")
        offer=phone.evaluate("window.offer")
        tag=str(uuid4())
        def send(kind,stale=False,**params):
            a.evaluate("x=>phoneSend(x)",[dict(type=kind,peer=tag,**params),"0|0" if stale else None])
        opts=dict(sdp=offer,address=local_ip(offer),video=True,screen=True,screenAudio=False,screenDemand=True)
        send("open",True,**opts)
        assert a.evaluate("pcs.length===1 && events.length===0")
        send("open",**opts)
        expect_js(a,"events.some(e=>['answer','closed'].includes(e.type))")
        assert a.evaluate("events.some(e=>e.type==='answer')")
        answer=a.evaluate("events.find(e=>e.type==='answer').sdp")
        phone.evaluate("x=>answerOrbitVoice(...x)",[answer,local_ip(answer)])
        expect_js(a,"events.some(e=>e.type==='connected') && !phoneReturn.hidden")
        assert a.evaluate("callRemote.muted && fixtureCaptures===1 && pcs.length===2")
        phone.evaluate("muteOrbitVoice(false)")
        expect_js(phone,"fixtureStats(0).then(s=>s.energy>0.00005)")
        expect_js(b,"fixtureStats(0).then(s=>s.energy>0.00005)")
        a.click("#callMic")
        expect_js(a,"callMic.getAttribute('aria-pressed')==='false'")
        b.wait_for_timeout(650)
        mid=b.evaluate("fixtureStats(0)")
        b.wait_for_timeout(650)
        muted=b.evaluate("fixtureStats(0)")
        assert muted['energy']-mid['energy']<0.00001
        a.click("#callMic")
        expect_js(b,"limit=>fixtureStats(0).then(s=>s.energy>limit)",muted["energy"]+.0001)
        print("PASS stale opening rejected, two-way audio energy, PC silent, mute and restore",flush=True)
        send("video",camera=True,viewing=True,screen=False)
        phone.evaluate("watchOrbitVideo(true);cameraOrbitVoice(true)")
        expect_js(b,"fixtureColor('callRemote')===0")
        expect_js(phone,"fixtureColor('returnVideo')===1")
        phone.evaluate("screenOrbitVoice(true,true)")
        send("video",camera=False,viewing=True,screen=True)
        expect_js(b,"fixtureColor('callRemote')===2")
        assert a.evaluate("callShare.disabled && callCamera.hidden && fixtureCaptures===1")
        send("video",camera=False,viewing=False,screen=False)
        expect_js(b,"fixtureColor('callRemote')===-1")
        print("PASS phone camera and display to remote peer, return picture to phone, stop video",flush=True)
        send("close")
        expect_js(a,"!callRemote.muted && phoneReturn.hidden && pcs[1].connectionState==='closed'")
        assert a.evaluate("callMic.getAttribute('aria-pressed')==='false' && document.querySelectorAll('audio').length===0")
        a.click("#callMic")
        expect_js(a,"callMic.getAttribute('aria-pressed')==='true'")
        b.click("#callEnd")
        expect_js(a,"orbitCall.dataset.state==='idle'")
        assert a.evaluate("pcs.every(pc=>pc.connectionState==='closed')")
        assert not errors,errors
        print("PASS release phone, PC mic remains muted until click, no leaked PC connections",flush=True)


if __name__=="__main__":
    cli=ArgumentParser()
    cli.add_argument("binary",type=Path)
    cli.add_argument("--inline",action="store_true",help="exercise the Android in-chat panel on the receiving peer")
    args=cli.parse_args()
    check(args.binary,args.inline)
