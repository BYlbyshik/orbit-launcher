// Run with node tests/transport-ui.cjs. No adapters, WebView, external packages or network.
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const vm = require('node:vm');

const html = fs.readFileSync(path.join(__dirname, '../Transport/index.html'), 'utf8');
const scripts = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)].map(m=>m[1]);
for (const name of ['bridge','call','files']) {
  for (const ext of ['css','js']) assert.equal(html.split('/*inline:'+name+'.'+ext+'*/').length,2);
}
assert.doesNotMatch(html, /<(?:script|img|link)\b[^>]*(?:src|href)\s*=/i);
assert.doesNotMatch(scripts.join('\n'), /\.innerHTML|document\.write|localStorage|sessionStorage/);

class Element {
  value=''; checked=false; disabled=false; dataset={}; children=[]; style={};
  textContent=''; className=''; parent=null;
  classList={
    toggle:(name,on)=>{
      const s=new Set(this.className.split(/\s+/).filter(Boolean));
      if(on) s.add(name); else s.delete(name);
      this.className=[...s].join(' ');
    },
    contains:name=>this.className.split(' ').includes(name)
  };
  get firstChild(){return this.children[0]}
  get lastChild(){return this.children.at(-1)}
  appendChild(node){node.parent=this; this.children.push(node)}
  append(...children){for(const node of children) this.appendChild(node)}
  remove(){this.parent.children.splice(this.parent.children.indexOf(this),1)}
  setAttribute(name,s){this[name]=s}
  querySelector(name){assert.equal(name,'details');return {}}
  scrollIntoView(){}
  click(){if(!this.disabled) return this.onclick()}
}

const wait=()=>new Promise(resolve=>setImmediate(resolve));
const mockCode=(prefix,version=3)=>prefix+version+'.'+'invalid';
const fingerprint=Array(3).fill('X'.repeat(4)).join(' ');
const pair=(n,flags={})=>({Session:'mock-'+n, Verify:fingerprint, Capable:true, ...flags});
const visible=el=>!el.classList.contains('hide');
async function page(phone=false) {
  const elements=new Map(), listeners={}, requests=[], calls=[];
  for(const [tag,id] of html.matchAll(/<[^<>]*\bid="([^"]+)"[^<>]*>/g)) {
    assert(!elements.has(id),'repeated id '+id);
    const e=new Element(); elements.set(id,e);
    e.className=tag.match(/class="([^"]*)"/)?.[1]||'';
    e.disabled=tag.includes(' disabled');
  }
  const el=id=>elements.get(id);
  el('groups').append(new Element(),new Element(),new Element());
  const api={state:{},exchange:{},network:{},fail:'',now:1};
  const globals={
    document:{getElementById:el,createElement:()=>new Element()},
    Date:{now:()=>api.now}, TextEncoder, setTimeout(){}, clearTimeout(){},
    MutationObserver:class {observe(){}},
    confirm:()=>true,
    addEventListener:(name,f)=>listeners[name]=f,
    OrbitExport:phone?{connectNetwork:key=>calls.push(key)}:undefined,
    OrbitCall:{background:()=>calls.push('background')},
    orbitLocalLost(){},
    async fetch(endpoint,config={}) {
      assert(['command','state','exchange','network','licenses'].includes(endpoint));
      const data=config.body?JSON.parse(config.body):null;
      requests.push({endpoint,data,headers:config.headers});
      if(endpoint===api.fail) throw new Error();
      return {ok:true,json:async()=>structuredClone(api[endpoint]),text:async()=>'<tag>'};
    }
  };
  globals.window=globals;
  // Stub the injected library at its documented boundary. Its event reader never runs here.
  globals.orbitBridge=(v,x)=>{
    const t=x.Ext;
    globals.show('orbitTools',!!t);
    globals.show('trustPair',t?.Capable&&!t.LocalOK&&!v.Paused);
  };
  vm.createContext(globals);
  for(const js of scripts) vm.runInContext(js,globals);
  const poll=async(ms=1500)=>{api.now+=ms;await globals.OrbitTransport.refresh();await wait()};
  const click=async id=>{await el(id).click();await wait()};
  const post=()=>requests.filter(r=>r.data);
  const online=async ext=>{
    api.state={Running:true,Online:true,Verify:fingerprint,Device:'own'};
    api.exchange={Ext:ext};
    api.network={Session:ext.Session,Supported:true};
    await poll();
  };
  await wait();
  return {api,el,listeners,globals,requests,post,calls,poll,click,online};
}
async function setup() {
  const {api,el,post,click,poll,requests}=await page();
  assert(visible(el('home')));
  assert(!requests.some(r=>r.endpoint==='licenses'));
  el('licenses').open=true;
  await el('licenses').ontoggle();
  assert.equal(el('licenseText').textContent,'<tag>');
  assert.equal(requests.filter(r=>r.endpoint==='licenses').length,1);
  const first=el('begin').click();
  el('begin').click();
  await first; await wait();
  assert.equal(post().length,1);
  assert.deepEqual(post()[0].data.Config,{Mode:'direct-rtc',Stun:'',Count:1,Compact:true,ExtendedICE:false});
  api.state={Running:true};
  api.exchange={Stage:'offer',Code:mockCode('ORB'),RemainingSeconds:88};
  await poll();
  assert(visible(el('finishBox')));
  assert.equal(el('limit').textContent,'1:28');
  el('back').value=mockCode('ANS');
  el('back').oninput();
  await click('finish');
  assert.equal(post().at(-1).data.Action,'finish');
  api.exchange={Stage:'checking'}; await poll();
  assert.equal(el('outCode').value,'');
  assert.equal(el('back').value,'');
  api.state={}; await poll();
  await click('accept');
  const picker=el('readInvite');
  await picker.onchange({target:{files:[{size:40,text:async()=>mockCode('ORB')}]}});
  assert.equal(el('invite').value,mockCode('ORB'));
  el('useStun').checked=true; el('useStun').onchange();
  await click('begin');
  assert.equal(post().length,2);
  el('stun').value='stun:mock.invalid:3478';
  await click('begin');
  assert.equal(post().at(-1).data.Action,'answer');
  assert.equal(post().at(-1).data.Config.Mode,'direct-rtc-stun');
  assert.equal(post().at(-1).data.Config.ExtendedICE,true);
}
async function session() {
  const {api,el,post,click,poll,online}=await page();
  await online(pair(1,{LocalOK:true}));
  assert(visible(el('verifyCard'))&&!visible(el('chatPanel')));
  el('msg').value='test'; el('msg').oninput();
  await click('send'); assert.equal(post().length,0);
  api.exchange.Ext.RemoteOK=true;
  assert.equal(el('groups')['aria-label'],'Код сверки '+fingerprint);
  api.state.Verify='mismatch'; await poll();
  assert.equal(el('groups')['aria-label'],'Код сверки');
  assert(!visible(el('chatPanel'))&&!visible(el('verifyCard')));
  api.state.Verify=fingerprint; await poll();
  for(const id of ['chatPanel','orbitCall','orbitFiles']) assert(visible(el(id)));
  el('msg').value='я'.repeat(361); el('msg').oninput();
  assert(el('send').disabled);
  el('msg').value='hello'; el('msg').oninput(); await click('send');
  assert.equal(post()[0].headers['X-Orbit-Session'],api.exchange.Ext.Session);
  assert.equal(post()[0].data.Action,'send');
  api.state.Chat=[{From:'own',Body:'<tag>',State:'отправка',ID:'a',Time:'t'}];
  await poll();
  assert.equal(el('messages').firstChild.firstChild.textContent,'<tag>');
  assert.doesNotMatch(el('messages').firstChild.lastChild.textContent,/Доставлено/);
  api.state.Chat[0].State='✓'; await poll();
  assert.match(el('messages').firstChild.lastChild.textContent,/Доставлено/);
  Object.assign(api.state,{Paused:true,Held:1,Queued:16});
  await poll();
  assert(visible(el('pause'))&&visible(el('heldArea')));
  el('msg').value='old'; el('msg').oninput();
  assert(el('send').disabled);
  await online(pair(2));
  assert.equal(el('msg').value,'');
  assert.equal(el('messages').children.length,0);
  assert(!visible(el('chatPanel')));
  api.fail='exchange'; await poll();
  assert(!visible(el('verifyCard'))&&visible(el('offline')));
}
async function legacy() {
  const {api,el,post,click,poll,online}=await page();
  await online(pair(3,{Capable:false}));
  await poll(2900);
  assert(!visible(el('trustLegacy')));
  await poll(1100);
  assert(!visible(el('trustLegacy')));
  api.network.LegacyAvailable=true;
  await poll();
  assert(visible(el('trustLegacy'))&&!visible(el('chatPanel')));
  await click('trustLegacy');
  assert.equal(post()[0].data.Action,'trust2');
  assert.equal(post()[0].headers['X-Orbit-Session'],api.exchange.Ext.Session);
  assert(!visible(el('chatPanel')));
  api.network.LegacyOK=true; await poll();
  assert(visible(el('chatPanel')));
  for(const id of ['orbitFiles','orbitCall','network','openNetwork']) assert(!visible(el(id)));
  api.exchange.Ext.Capable=true; await poll();
  assert(!visible(el('chatPanel')));
}
async function network(phone) {
  const {api,el,post,click,poll,online,calls,globals}=await page(phone);
  await click('networkMode');
  await online(pair(4,{LocalOK:true,RemoteOK:true}));
  assert(visible(el('network'))&&visible(el('netRequest'))&&!visible(el('netStart')));
  assert.equal(post().length,0);
  await click('netClose');
  api.network.Remote=true; await poll();
  assert(visible(el('network'))&&visible(el('netStop')));
  await click('netRequest');
  assert.equal(post()[0].data.Action,'request');
  api.network.Local=true; await poll();
  assert(!visible(el('netStart')));
  api.network.Ready=true; await poll();
  assert(visible(el('netStart')));
  assert.equal(post().length,1); assert.equal(calls.length,0);
  await click('netStart');
  if(phone) assert.deepEqual(calls,[api.exchange.Ext.Session]);
  else assert.equal(post().at(-1).data.Action,'start');
  api.network.Starting=true; await poll();
  assert(!visible(el('netStart')));
  Object.assign(api.network,{Starting:false,Active:true});
  api.network.PeerIP='<tag>';
  await poll();
  assert.equal(el('peerIP').textContent,'<tag>');
  await poll(); await click('netStop');
  assert.equal(post().at(-1).data.Action,'stop');
  for(const r of post()) assert.equal(r.headers['X-Orbit-Session'],api.exchange.Ext.Session);
  globals.OrbitTransport.background();
  assert.equal(calls.at(-1),'background');
}
async function report() {
  const {api,el,globals,poll,click}=await page();
  let saved;
  globals.orbitSaveFile=async(blob,name)=>{saved={content:JSON.parse(await blob.text()),name}};
  globals.Blob=Blob;
  api.state.Rows=[{Mode:'direct-rtc',Role:'peer',UpMS:65000,Tx:100,Rx:42,Ack:5,ID:'private',
    ManualWaitMS:'private',ExtTx:['private'],Peer:'private',Error:'private',Body:'private'}];
  await poll();
  assert.equal(saved,undefined);
  el('diagnostics').open=true; el('diagnostics').ontoggle();
  assert.equal(el('diagTime').textContent,'1:05');
  await click('saveReport');
  assert.deepEqual(saved,{name:'Orbit-connection.json',content:{Mode:'direct-rtc',Role:'peer',UpMS:65000,Tx:100,Rx:42,Ack:5}});
}
(async()=>{
  await setup();
  await session();
  await legacy();
  await network(false);
  await network(true);
  await report();
  console.log('Transport UI checks passed');
})().catch(err=>{console.error(err);process.exitCode=1});
