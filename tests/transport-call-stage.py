"""Offline desktop call pane regression. Requires Python Playwright and its Chromium."""
import json
import re
from pathlib import Path

from playwright.sync_api import sync_playwright


def src(name):
    return (Path(__file__).resolve().parents[1] / "Transport" / name).read_text("utf-8")


# Exercise the shipped bridge, CSS, call handlers and DOM without IPC or real peers.
html = re.sub(r"<script[^>]*>.*?</script>", "", src("index.html"), flags=re.S)
for name in ["bridge", "call", "files"]:
    html = html.replace(f"/*inline:{name}.css*/", src(f"core/{name}.css"))
bridge = src("desktop-bridge.js").replace('/*orbit-theme*/""', json.dumps(src("desktop-theme.css")))
bridge = bridge.replace("__ORBIT_COLORS__", "dark|1|#080a0f|#14161d|#292c33|#101116|#fafafa|#b3b4ba|#9ee3c9|#131615|#707078|#ffc0b7")
calls = src("core/call.js").replace("/* orbit:screen */", src("screen.js")).replace("/* orbit:phone */", "const orbitPhone=null;")

stub = """
window.onerror=(msg,url,line)=>document.body.dataset.error=msg+' '+line;
window.chrome=window.chrome||{};
const host=[];
let requests=0;
navigator.mediaDevices.getUserMedia=()=>{requests++;throw Error("unexpected capture")};
window.chrome.webview={addEventListener(_,fn){host.push(fn)},postMessage(){}};
window.orbitSignal=()=>Promise.resolve();
window.orbitBridge=()=>{};
const q=id=>document.getElementById(id);
for (const id of ['chatPanel','orbitTools','orbitCall']) q(id).classList.remove('hide');
q('live').classList.add('active');
for (const id of ['acceptedMedia','voiceDraft']) {
 const section=document.createElement('section');section.className='orbitNote'; section.id=id; section.innerHTML='<audio controls></audio>';q('compose').before(section)
}
"""

check = """
document.addEventListener('DOMContentLoaded',async()=>{
try{
  const c=q('orbitCall'),sw=q('threadCallSwitch'),assert=(ok,what)=>{if(!ok)throw new Error(what)};
  const next=()=>new Promise(resolve=>setTimeout(resolve,30));
  const delivered=data=>host.forEach(fn=>fn({data}));
  const visible=id=>q(id).getBoundingClientRect().height>0;
  window.orbitBridge({Online:true,Verify:'t',Chat:[]},{Ext:{Session:'s',Verify:'t',Capable:true,LocalOK:true,RemoteOK:true}});
  window.OrbitCall.update({online:true,ready:true,verified:true,session:'s'});
  delivered('direct1|peer|Алексей');
  delivered('direct1|available'); delivered('direct1|foreground');
  assert(visible('acceptedMedia')&&visible('voiceDraft'),'hidden voice');
  let id='a'.repeat(32);
  window.OrbitCall.receive({v:1,type:'invite',id,media:'video'});
  await next();
  assert(c.dataset.callView==='stage','no stage '+c.dataset.state+' '+q('callStatus').textContent);
  assert(visible('callAccept')&&visible('callDecline')&&visible('callListen')&&!visible('compose')&&visible('threadPeer'),'bad accept layout');
  assert(c.offsetHeight>=innerHeight*.8,'small stage');
  sw.click(); await next();
  assert(visible('compose')&&visible('acceptedMedia')&&c.dataset.callView==='chat','chat unavailable');
  delivered('direct1|show'); await next();
  assert(c.dataset.callView==='stage','native reopen failed');
  q('callConsent').hidden=true; q('callStage').hidden=false; q('callTools').hidden=false; c.dataset.state='connected';
  await next();
  assert(visible('callRemote')&&!visible('threadVoice')&&visible('callEnd'),'bad video');
  q('callStage').hidden=true;await next();
  assert(visible('threadVoice')&&q('threadVoice').querySelector('time').textContent,'bad audio');
  window.OrbitCall.receive({v:1,type:'end',id}); await next();
  assert(!c.dataset.callView&&visible('compose')&&!visible('threadCallSwitch')&&!visible('threadVoice'),'cleanup');
  window.OrbitCall.receive({v:1,type:'invite',id:'b'.repeat(32),media:'audio'});await next();
  assert(visible('callAccept')&&!visible('callListen'),'bad audio invite');
  assert(!requests,'unexpected device access');
  document.body.dataset.test='PASS';
}catch(e){ document.body.dataset.error=String(e); }
});
"""

html = html.replace("</body>", "<script>" + "\n".join((stub, calls, bridge, check)) + "</script></body>")
url = "http://127.0.0.1:9292/" + "a" * 48 + "/"
with sync_playwright() as pw:
    browser = pw.chromium.launch(headless=True)
    for width, height in [(724, 760), (374, 540)]:
        page = browser.new_page(viewport={"width": width, "height": height}, offline=True)
        page.route("**/*", lambda route: route.fulfill(content_type="text/html", body=html)
                   if route.request.url == url else route.abort())
        page.goto(url)
        page.wait_for_function("document.body.dataset.error || document.body.dataset.test", timeout=5000)
        error = page.locator("body").get_attribute("data-error")
        assert not error and page.locator("body").get_attribute("data-test") == "PASS", error
        print(f"PASS desktop call stage {width}x{height}")
        page.close()
    browser.close()
