"""Verify the Android Direct page in isolated Chromium, without a network or device.

Run python -B tests/mobile_direct_ui.py [--screenshots OUTPUT_DIRECTORY].
The optional screenshots show the WebView content, excluding the native toolbar.
"""
import argparse
from pathlib import Path
import sys
import tempfile

from playwright.sync_api import sync_playwright

root = Path(__file__).resolve().parents[1]
src = root / "Transport"
mobile = root / "mobile" / "android" / "assets"
sys.path.insert(0, str(src))
from prepare import prepare  # noqa: E402


def read(file):
    return file.read_text(encoding="utf-8")


def assemble():
    with tempfile.TemporaryDirectory() as work:
        core = Path(work) / "core"
        prepare(core)
        html = read(core / "index.html")
        for stem in ["call", "files", "bridge"]:
            for extension in ["js", "css"]:
                name = stem + "." + extension
                html = html.replace("/*inline:" + name + "*/", read(core / name))
        return html


# Mirror the defaults in MobileAppearance. No user preferences are read.
palette = """
:root[data-orbit] {
  --bg:#102127; --surface:#172B34; --inset:#12242A; --text:#E5F4F4; --muted:#96B2B9;
  --control:#243E43; --accent:#99EBCB; --ink:#0E1E24; --edge:#96B2B9; --danger:#FFA0AA;
}
"""
stub = """
window.OrbitExport = {};
window.eventsForTest = [];
window.OrbitMobileDirectory = {
  session: id => eventsForTest.push(['session',id]),
  unread: (id,n) => eventsForTest.push(['unread',id,n]),
  receive: (id,data) => eventsForTest.push(['receive',id,data])
};
window.fetch=async (path,options) => {
  if (path === 'state') return new Response('{}');
  if (path === 'extensions') {
    if (options.method === 'POST') {
      eventsForTest.push(['send', JSON.parse(options.body).Data.payload]);
      return new Response('{}');
    }
    return new Promise(()=>{});
  }
  throw Error('Unexpected request');
};
void 0;
"""


def check_inline(browser, html, styles, errors, directory):
    # The mobile host starts with a tiny attached view. The page measures
    # only active content. Never request the real microphone or a file.
    page = browser.new_page(is_mobile=True, has_touch=True, viewport={"width": 360, "height": 80})
    page.set_default_timeout(3000)
    page.route("**/*", lambda route: route.abort())
    page.on("pageerror", lambda exc: errors.append(str(exc)))
    page.evaluate(stub)
    page.set_content(html)
    page.evaluate("""
    () => {
      Object.assign(document.documentElement.dataset, {orbit:'dark',orbitGroup:'true',orbitInline:'true'});
      window.fetch=()=>new Promise(()=>{});
      window.cards={heights:[],picks:[],accepted:[]};
      Object.assign(OrbitExport,{
        inlineHeight:px=>cards.heights.push(px),
        inlineCall:value=>cards.call=value,
        inlineBusy:value=>cards.busy=value,
        bulkChoose:id=>cards.picks.push(id),
        bulkAccept:(s,id)=>cards.accepted.push(id)
      });
      window.f=id=>document.getElementById(id);
    }
    """)
    page.add_style_tag(content=styles)
    for script in ["call-projection.js", "direct-mobile.js", "direct-photo.js"]:
        page.evaluate(read(mobile / script))
    page.evaluate("""
    () => {
      f('live').classList.add('active');
      for(const id of ['orbitTools','orbitCall','chatPanel','bulkPanel','orbitFiles'])
        f(id).classList.remove('hide');
      f('bulkPanel').dataset.phase='idle';
      const choose=f('bulkChoose');
      choose.disabled=false;
      choose.dataset.session='a'.repeat(24);
      window.act=name=>OrbitMobilePanel.openAction(name,5000);
      window.showPhase=phase=>{
        const chosen=phase==='chosen', incoming=phase==='incoming';
        f('bulkPanel').dataset.phase=phase;
        f('bulkName').textContent='photo.jpg · 162 КиБ';
        f('bulkStatus').textContent=incoming?'Выберите место сохранения.':'Отправка после согласия.';
        f('bulkActions').classList.toggle('hide',!chosen&&!incoming);
        f('bulkOffer').classList.toggle('hide',!chosen);
        f('bulkAccept').classList.toggle('hide',!incoming);
        f('bulkCancel').classList.remove('hide');
        Object.assign(f('bulkAccept').dataset,{session:choose.dataset.session,id:'b'.repeat(32)});
        f('bulkAccept').disabled=!incoming;
        choose.disabled=incoming||chosen;
      };
    }
    """)
    page.wait_for_function("cards.heights.at(-1)===0 && !cards.busy && !cards.call")
    assert page.evaluate("f('live').getBoundingClientRect().height === 0")
    assert not page.locator("#chatPanel").is_visible()
    assert not page.locator("#orbitCall").is_visible()
    assert not page.locator("#voiceNote").is_visible()
    page.evaluate("act('INBOX'); OrbitMobilePanel.openAction('FILE',0); act('FILE')")
    assert page.evaluate("cards.picks.length===1 && !cards.busy && !cards.accepted.length")
    page.evaluate("showPhase('chosen')")
    page.wait_for_function("cards.busy && cards.heights.at(-1)>0")
    assert page.locator("#bulkOffer").is_visible()
    assert not page.locator("#bulkChoose").is_visible()
    assert not page.locator("#orbitFiles").is_visible()
    assert not page.locator("#bulkAccept").is_visible()
    for width in [320, 420, 740]:
        page.set_viewport_size({"width":width,"height":80})
        page.wait_for_timeout(55)
        height = page.evaluate("cards.heights.at(-1)")
        assert 60 < height < 420, height
        page.set_viewport_size({"width":width,"height":height})
        page.wait_for_timeout(55)
        assert page.evaluate("cards.heights.at(-1)===innerHeight && document.documentElement.scrollWidth <= innerWidth")
        assert page.evaluate("f('live').getBoundingClientRect().top===0")
        if directory and width == 420:
            page.screenshot(path=directory / "mobile-inline-attachment.png")
    page.evaluate("showPhase('idle')")
    page.wait_for_function("!cards.busy && cards.heights.at(-1)===0")
    page.evaluate("act('FILE');showPhase('incoming');act('FILE')")
    page.locator("#bulkAccept").wait_for()
    assert page.evaluate("cards.picks.length===2 && !cards.accepted.length")
    page.locator("#bulkAccept").click()
    assert page.evaluate("cards.accepted.length===1")
    page.evaluate("""
    () => {
      showPhase('idle');
      f('voiceNote').disabled=f('voiceNote').hidden=false;
      window.OrbitStartVoice=()=>{f('voiceDraft').hidden=false;};
      act('VOICE');
    }
    """)
    page.locator("#voiceDraft").wait_for()
    assert page.evaluate("cards.busy && OrbitMobilePanel.consumeConsent(false) && !OrbitMobilePanel.consumeConsent(false)")
    assert not page.locator("#bulkPanel").is_visible()
    page.evaluate("f('voiceDraft').hidden=true")
    page.wait_for_function("!cards.busy && cards.heights.at(-1)===0")
    page.evaluate("""
    () => {
      f('acceptedMedia').hidden=false;
      f('acceptedMedia').innerHTML='<div class="orbitVoiceRow"><audio controls></audio><button>×</button></div>';
      f('callAudio').disabled=false;
      f('callAudio').onclick=()=>{ f('orbitCall').dataset.state='preparing'; f('orbitCall').dataset.media='audio'; };
      act('AUDIO');
    }
    """)
    page.wait_for_function("cards.call && cards.busy")
    assert page.evaluate("OrbitMobilePanel.consumeConsent(false) && !OrbitMobilePanel.consumeConsent(false)")
    assert page.locator("#acceptedMedia audio").is_visible()
    assert not page.locator("#chatPanel").is_visible()
    page.evaluate("f('callStatus').textContent='Звонок завершён.';f('orbitCall').dataset.state='idle';f('acceptedMedia').hidden=true")
    page.wait_for_function("!cards.call && !cards.busy && cards.heights.at(-1)===0")
    # No delayed permission, picker or call after the chat loses focus.
    page.evaluate("""
    () => {
      f('bulkChoose').disabled=true;
      act('FILE');
      document.dispatchEvent(new Event('visibilitychange'));
      f('live').classList.remove('active');
    }
    """)
    page.wait_for_timeout(40)
    page.evaluate("f('bulkChoose').disabled=false;f('live').classList.add('active')")
    page.wait_for_timeout(170)
    assert page.evaluate("cards.picks.length===2 && !OrbitMobilePanel.consumeConsent(false)")
    # A connection timeout has to stay visible even when the channel is not active.
    page.evaluate("f('live').classList.remove('active')")
    page.wait_for_timeout(30)
    page.evaluate("OrbitMobilePanel.openAction('FILE',20)")
    page.locator("#actionNotice").wait_for()
    assert page.evaluate("!cards.busy && cards.heights.at(-1)>0 && cards.picks.length===2")
    assert not errors, errors
    page.close()



def check(directory):
    if directory:
        directory.mkdir(parents=True, exist_ok=True)
    html = assemble()
    theme, marker, _ = read(src / "desktop-theme.css").partition("/* A confirmed session lives")
    assert marker
    styles = theme + read(mobile / "direct-mobile.css") + palette
    with sync_playwright() as pw:
        browser = pw.chromium.launch(headless=True, args=["--disable-background-networking"])
        page = browser.new_page(is_mobile=True, has_touch=True, viewport={"width": 360, "height": 574})
        page.set_default_timeout(5000)
        page.route("**/*", lambda route: route.abort())
        errors = []
        page.on("pageerror", lambda exc: errors.append(str(exc)))
        page.evaluate(stub)
        page.set_content(html)
        page.evaluate("document.documentElement.dataset.orbit = 'dark'")
        page.add_style_tag(content=styles)
        for script in ["direct-mobile.js", "direct-photo.js"]:
            page.evaluate(read(mobile / script))
        assert not errors, errors
        page.locator("#invite").wait_for()
        assert page.locator("#beginText").inner_text() == "Подготовить ответ"
        assert not page.locator("#routeButtons").is_visible()
        assert page.locator("#connectionModes").is_visible()
        assert page.locator("#chatMode").inner_text().strip() == "Orbit Network"
        assert page.locator("#networkMode").inner_text().strip() == "Полноценный VPN"
        assert page.locator("#chatMode").get_attribute("aria-pressed") == "true"
        for width, height in [(320, 480), (360, 574), (420, 810), (740, 300), (940, 490)]:
            page.set_viewport_size({"width": width, "height": height})
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), width
            if directory:
                page.screenshot(path=directory / f"mobile-direct-{width}.png", full_page=True)
        page.locator("#invite").fill("OG3.testOnly")
        assert page.evaluate("OrbitMobilePanel.route()") == "OG3.testOnly"
        page.locator("#create").click()
        assert page.locator("#beginText").inner_text() == "Получить код"
        assert not page.locator("#useStun").is_checked()
        page.locator("#internetSwitch").click()
        assert page.locator("#useStun").is_checked()
        assert "STUN" in page.locator("#routeHint").inner_text()
        assert page.locator("#stun").input_value().startswith("stun:")
        page.locator("#directOptions summary").click()
        assert page.locator("#connectionModes").is_visible()
        # The real extension bridge still enforces peer checks on native sends.
        observed = page.evaluate("""
        () => {
          const session='a'.repeat(24), stale='b'.repeat(24);
          function bind(confirmed, paused=false) {
            orbitBridge({Online:true,Verify:'test',Paused:paused},{Ext:{
              Session:session,Verify:'test',Capable:true,LocalOK:true,RemoteOK:confirmed
            }});
          }
          bind(false);
          orbitNetworkReceive(session,'ignored');
          bind(true);
          orbitNetworkReceive(stale,'ignored');
          orbitNetworkReceive(session,'bad value');
          orbitNetworkReceive(session,'x'.repeat(43001));
          orbitNetworkReceive(session,'ok');
          OrbitMobilePanel.send(stale,'ignored');
          OrbitMobilePanel.send(session,'ok');
          bind(true,true);
          orbitNetworkReceive(session,'ignored');
          bind(true);
          orbitBridge({},{});
          return eventsForTest;
        }
        """)
        token = "a" * 24
        assert observed == [["session", token], ["receive", token, "ok"], ["send", "ok"],
                            ["session", ""], ["session", token], ["session", ""]]
        assert not errors, errors
        # Repeated snapshots and sent messages must not inflate the inbox.
        observed = page.evaluate("""
        () => {
          window.eventsForTest.length = 0;
          const session='a'.repeat(24);
          const packet={Ext:{Session:session,Verify:'test',Capable:true,LocalOK:true,RemoteOK:true}};
          Object.defineProperty(document,'hidden',{value:true,configurable:true});
          function update(chat) { orbitBridge({Online:true,Verify:'test',Device:'mine',Chat:chat},packet); }
          update([]);
          const data=[{From:'peer',ID:'1'},{From:'peer',ID:'1'},{From:'mine',ID:'2'}];
          update(data);
          update(data);
          Reflect.deleteProperty(document, "hidden");
          OrbitMobilePanel.seen();
          orbitBridge({},{});
          return eventsForTest;
        }
        """)
        assert observed == [["session", token], ["unread", token, 1], ["unread", token, 0], ["session", ""]]
        # Exercise the verified mobile composition. Incoming offers must remain
        # visible without opening attachments or starting a transfer.
        page.evaluate("""
        () => {
          window.fetch=()=>new Promise(()=>{});
          document.getElementById('home').classList.add('hide');
          document.getElementById('live').classList.add('active');
          for (const id of ['orbitTools','orbitCall','chatPanel','bulkPanel'])
              document.getElementById(id).classList.remove('hide');
          document.getElementById('bulkPanel').dataset.phase='idle';
        }
        """)
        page.locator('#mobileAttach').wait_for()
        assert not page.locator('#bulkPanel').is_visible()
        page.locator('#mobileAttach').click()
        assert page.locator('#bulkPanel').is_visible()
        page.locator('#mobileAttach').click()
        page.evaluate("document.getElementById('bulkPanel').dataset.phase='incoming'")
        assert page.locator('#bulkPanel').is_visible()
        for width, height in [(320,480), (420,810), (740,300)]:
            page.set_viewport_size({"width":width,"height":height})
            assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), width
        assert not errors, errors
        # Simulate the layout change after explicit acceptance and opening.
        # The former button sits at the viewport edge. The replacement photo
        # must retain its own aspect ratio and be fully visible after decode.
        page.evaluate("""
        () => {
          window.fetch=()=>new Promise(()=>{});
          const panel=document.querySelector('#acceptedMedia');
          document.body.replaceChildren(panel);
          panel.hidden=false;
          panel.style.marginTop='94vh';
          panel.style.marginBottom='120vh';
        }
        """)
        for width, height in [(480, 724), (740, 300)]:
            page.set_viewport_size({"width":width,"height":height})
            bounds = page.evaluate("""
            async () => {
              const panel=document.querySelector('#acceptedMedia');
              window.scrollTo(0,0);
              const img=new Image();
              const data=document.createElement('canvas');
              data.width=192; data.height=96;
              img.src=data.toDataURL();
              panel.replaceChildren(img);
              await img.decode();
              // Allow WebView's load listener to finish after the viewport change.
              await new Promise(resolve=>setTimeout(resolve,100));
              await new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));
              const {left,top,right,bottom}=img.getBoundingClientRect();
              return [left,top,right,bottom];
            }
            """)
            left, top, right, bottom = bounds
            assert 0 <= top < bottom <= height and 0 <= left < right <= width, bounds
            assert bottom - top >= 80 and abs((right-left) - 2*(bottom-top)) <= 1, bounds
        # Reproduce GroupConversationActivity. Only the native text chat is hidden.
        # Its media controls and single-use actions belong to the bottom sheet.
        group = browser.new_page(is_mobile=True, has_touch=True, viewport={"width": 360, "height": 510})
        group.route("**/*", lambda route: route.abort())
        group.set_default_timeout(3000)
        group.on("pageerror", lambda exc: errors.append(str(exc)))
        group.evaluate(stub)
        group.evaluate("window.OrbitProjection={request:id=>eventsForTest.push(['screen',id]),stop:()=>{}}")
        group.set_content(html)
        group.evaluate("document.documentElement.dataset.orbit='dark';document.documentElement.dataset.orbitGroup='true'")
        group.add_style_tag(content=styles)
        group.evaluate(read(mobile / "call-projection.js") + "\n" + read(mobile / "direct-mobile.js"))
        group.evaluate("""
        () => {
          window.fetch=()=>new Promise(()=>{});
          const field=id=>document.getElementById(id);
          field('home').classList.add('hide');
          field('live').classList.add('active');
          for (const id of ['orbitTools','orbitCall','chatPanel','bulkPanel'])
              field(id).classList.remove('hide');
          field('bulkPanel').dataset.phase='idle';
          field('acceptedMedia').hidden=false;
          field('acceptedMedia').innerHTML='<button id="sampleVoice">Слушать</button>';
          field('voiceDraft').hidden=false;
          field('voiceDraft').innerHTML='<audio controls></audio>';
          OrbitMobilePanel.openAction('AUDIO',10000);
        }
        """)
        group.locator('#sampleVoice').wait_for()
        assert not group.locator('#chatPanel').is_visible()
        assert group.locator('#voiceDraft audio').is_visible()
        assert not group.locator('#bulkPanel').is_visible()
        assert group.evaluate("typeof OrbitStartVoice === 'function' && typeof OrbitStartScreenCall === 'function'")
        assert group.evaluate("document.querySelector('#live').dataset.action === 'INBOX'")
        assert not group.evaluate("OrbitMobilePanel.consumeConsent(false)")
        assert not group.evaluate("OrbitMobilePanel.awaitingProjection('missing')")
        assert not errors, errors
        check_inline(browser, html, styles, errors, directory)
        browser.close()
        print("Android Direct UI: five widths, explicit route, group code, sender, verification, pause, image preview and inline media passed.")


if __name__ == "__main__":
    cli = argparse.ArgumentParser()
    cli.add_argument("--screenshots", type=Path)
    check(cli.parse_args().screenshots)
