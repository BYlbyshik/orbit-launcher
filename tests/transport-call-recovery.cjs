// Exercise the real call controller with two isolated WebView-shaped peers.
// No network, local hardware, timers or third-party packages are used.
const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const source = name => readFileSync(join(__dirname, '../Transport/core', name + '.js'), 'utf8');
const callScript = new vm.Script(source('call'));
const settle = () => new Promise(resolve => setImmediate(resolve));
const session = { online:true, verified:true, ready:true, session:'one' };

function client(name) {
  const nodes = new Map(), events = [], timers = new Map();
  const element = key => {
    if (!nodes.has(key)) nodes.set(key, { dataset:{}, pause(){}, play:async()=>{}, setAttribute(){} });
    return nodes.get(key);
  };
  const root = { dataset:{}, querySelector:element };
  let now = 0, index = 0, pc, captures = 0;
  const audio = { kind:'audio', readyState:'live', enabled:true, stop(){this.readyState='ended';} };
  const stream = { getTracks:()=>[audio] };
  const description = (type,n) => ({ type, sdp:[
    'v=0', 'm=audio 9 UDP/TLS/RTP/SAVPF 111', 'a=mid:0', 'a=fingerprint:sha-256 ' + name,
    'a=ice-ufrag:session' + n, 'a=ice-pwd:fake' + n,
    'a=candidate:1 1 udp 100 192.0.2.' + n + ' 6000 typ host', ''
  ].join('\r\n') });
  class Peer {
    constructor(config) {
      assert.equal(pc, undefined);
      assert.equal(config.iceServers.length, 0);
      pc = this;
      this.iceGatheringState = 'complete';
      this.signalingState = 'stable';
      this.connectionState = this.iceConnectionState = 'new';
      this.restarts = this.offers = this.answers = 0;
      this.listeners = {};
    }
    addEventListener(name,fn){ this.listeners[name]=fn; }
    removeEventListener(name){ delete this.listeners[name]; }
    addTrack(t){ assert.equal(t, audio); }
    async createOffer(opts) {
      if (opts?.iceRestart) this.restarts++;
      return description('offer', ++this.offers);
    }
    async createAnswer(){ return description('answer', ++this.answers); }
    async setLocalDescription(desc) {
      this.localDescription = desc;
      this.signalingState = desc.type === 'offer' ? 'have-local-offer' : 'stable';
      if (this.delay) {
        this.delayed = desc;
        this.localDescription = { ...desc, sdp:desc.sdp.replace(/^a=candidate:.*$/m,'') };
      }
    }
    async setRemoteDescription(desc) {
      this.remoteDescription = desc;
      this.signalingState = desc.type === 'offer' ? 'have-remote-offer' : 'stable';
    }
    async getStats(){return new Map();}
    report(state) {
      this.connectionState = this.iceConnectionState = state;
      this.onconnectionstatechange?.();
      this.oniceconnectionstatechange?.();
    }
    close(){this.signalingState='closed';}
  }
  const window = {
    addEventListener(){}, isSecureContext:true, crypto:{getRandomValues: data=>data.fill(7)},
    RTCPeerConnection:Peer, orbitSignal: obj => events.push(structuredClone(obj))
  };
  callScript.runInNewContext({
    window, RTCPeerConnection:Peer, MediaStream:class { getTracks(){return [];} },
    document:{getElementById:()=>root}, TextEncoder,
    navigator:{mediaDevices:{getUserMedia:async()=>{ ++captures; return stream; }}},
    orbitScreen:{draw(){}, retire(){}}, orbitPhone:null,
    setTimeout(fn,delay){timers.set(++index,{fn,at:now+delay});return index;},
    clearTimeout(id){timers.delete(id);}, setInterval(){return 1;}, clearInterval(){},
    performance:{ now:()=>now }
  });
  const call = window.OrbitCall;
  call.update(session);
  return {
    call, events, root, audio, window, get pc(){return pc;}, get captures(){return captures;},
    click:key=>element('#call'+key).onclick(),
    async tick(ms) {
      const end=now+ms;
      for (;;) {
        const [id,t] = [...timers].sort((a,b)=>a[1].at-b[1].at)[0] || [];
        if (!t || t.at>end) break;
        now=t.at;
        timers.delete(id);
        t.fn();
        await settle();
      }
      now=end;
      await settle();
    }
  };
}

async function connected(legacy=false) {
  const a=client('AA'), b=client('BB');
  a.click('Audio');
  const invitation = a.events.shift();
  b.call.receive(invitation);
  b.click('Accept');
  await settle();
  a.call.receive(b.events.shift());
  await settle();
  const offer=a.events.shift();
  if(legacy) delete offer.iceRestart;
  b.call.receive(offer);
  await settle();
  const answer=b.events.shift();
  if(legacy) delete answer.iceRestart;
  a.call.receive(answer);
  await settle();
  for (const peer of [a,b]) peer.pc.report('connected');
  return {a,b,id:invitation.id};
}

test('either peer can recover without a new invitation, capture, or losing mute',async()=>{
  const {a,b,id}=await connected();
  a.click('Mic');
  b.pc.report('failed');
  await b.tick(1000);
  assert.equal(b.events[0].type,'ice-request');
  a.call.receive(b.events[0]);
  a.call.receive(b.events[0]);
  await settle();
  assert.equal(a.pc.restarts,1);
  const offer=a.events[0];
  assert.equal(offer.id,id);
  assert.equal(offer.type,'ice-offer');
  b.call.receive(offer);
  b.call.receive(offer);
  await settle();
  const answer=b.events[1];
  assert.equal(answer.type,'ice-answer');
  assert.equal(answer.id,id);
  a.call.receive(answer);
  a.call.receive(answer);
  await settle();
  b.pc.report('connected');
  b.call.receive(offer);
  for (const peer of [a,b]) {
    await peer.tick(30000);
    assert.equal(peer.captures,1);
    assert.equal(peer.root.dataset.state,'connected');
    assert.ok(peer.events.every(v=>v.type.startsWith('ice-')));
  }
  assert.equal(a.audio.enabled,false);
  assert.equal(b.pc.answers,2);
});

test('brief interruption self-heals, simultaneous failure produces one offer',async()=>{
  const {a,b}=await connected();
  a.pc.report('disconnected');
  await a.tick(500);
  a.pc.report('connected');
  await a.tick(500);
  assert.equal(a.pc.restarts,0);
  for (const peer of [a,b]) { peer.pc.report('disconnected'); await peer.tick(920); }
  a.call.receive(b.events.shift());
  await settle();
  assert.equal(a.pc.restarts,1);
  assert.equal(b.pc.restarts,0);
  assert.equal(a.events.length,1);
  await a.tick(28000);
  assert.equal(a.root.dataset.state,'idle');
  assert.equal(a.audio.readyState,'ended');
});

test('reject stale, wrong-role, new endpoint, relay and foreign-call repairs',async()=>{
  const {a,b}=await connected();
  a.pc.report('failed');
  await a.tick(1000);
  const offer=a.events.shift();
  for(const change of [{id:'f'.repeat(32)}, {round:2}, {round:0}, {type:'ice-answer'},
    {sdp:offer.sdp.replace('AA','CC')}, {sdp:offer.sdp.replace('typ host','typ relay')},
    {sdp:b.pc.remoteDescription.sdp}, {sdp:offer.sdp.replace('m=audio','m=video')}]) {
    b.call.receive({...offer,...change});
    await settle();
    assert.equal(b.events.length,0,JSON.stringify(change));
  }
  await settle();
  assert.equal(b.events.length,0);
  assert.equal(b.pc.answers,1);
  b.call.receive(offer);
  await settle();
  const answer=b.events.shift();
  a.call.receive({...answer,round:0});
  a.call.receive({...answer,sdp:answer.sdp.replace('BB','CC')});
  await settle();
  assert.equal(a.pc.signalingState,'have-local-offer');
  a.call.receive(answer);
  await settle();
  assert.equal(a.pc.signalingState,'stable');
});

test('pause is bounded to the same verified session, even during gather',async()=>{
  const {a,b}=await connected();
  const pause={...session,paused:true,ready:false};
  a.pc.delay=true;
  a.pc.report('disconnected');
  await a.tick(1100);
  assert.equal(a.events.length,0);
  a.call.update(pause);
  a.pc.localDescription=a.pc.delayed;
  a.pc.listeners.icecandidate();
  await settle();
  assert.equal(a.events.length,0);
  a.call.update(session);
  await settle();
  assert.equal(a.events[0].type,'ice-offer');
  a.call.update({...pause,session:'two'});
  b.call.update({...pause,verified:false});
  for (const peer of [a,b]) {
    assert.equal(peer.audio.readyState,'ended');
    assert.equal(peer.root.dataset.state,'idle');
  }
});

test('ending during gather cancels every listener and ignores late signals',async()=>{
  const {a,id}=await connected();
  a.pc.delay=true;
  a.pc.report('failed');
  await a.tick(1100);
  const pending=a.pc.listeners.icecandidate;
  assert.equal(typeof pending,'function');
  a.click('End');
  assert.deepEqual(Object.keys(a.pc.listeners),[]);
  a.pc.localDescription=a.pc.delayed;
  pending();
  a.call.receive({v:1,type:'ice-request',id,round:2});
  await a.tick(40000);
  assert.equal(a.root.dataset.state,'idle');
  assert.equal(a.captures,1);
  assert.equal(a.audio.readyState,'ended');
  assert.deepEqual(a.events.map(item=>item.type),['end']);
});

test('a paused channel cannot keep capture open indefinitely',async()=>{
  const {a}=await connected();
  a.call.update({...session,paused:true,ready:false});
  await a.tick(18000);
  a.call.update({...session,paused:true,ready:false});
  await a.tick(10000);
  a.call.update(session);
  await a.tick(1000);
  assert.equal(a.root.dataset.state,'idle');
  assert.equal(a.audio.readyState,'ended');
  assert.equal(a.pc.restarts,0);
  assert.equal(a.events.length,0);
});

test('a failed signaling POST retries only the current repair',async()=>{
  const {a}=await connected();
  a.window.orbitSignal=event=>{
    a.events.push(structuredClone(event));
    if(a.events.length===1) throw Error('temporary pause');
  };
  a.pc.report('failed');
  await a.tick(3000);
  assert.equal(a.pc.restarts,1);
  assert.equal(a.events.length,2);
  assert.deepEqual(a.events[0],a.events[1]);
  assert.equal(a.events[0].type,'ice-offer');
});

test('legacy peers and unanswered calls do not opt in to restart',async()=>{
  const {a,b}=await connected(true);
  a.pc.report('disconnected');
  await a.tick(5000);
  assert.equal(a.events.length,0);
  b.call.update({...session,ready:false});
  assert.equal(b.root.dataset.state,'idle');
  const peer=client('AA'), id='a'.repeat(32);
  peer.call.receive({v:1,type:'invite',id,media:'audio'});
  peer.call.receive({v:1,type:'ice-request',id,round:1});
  await peer.tick(1000);
  assert.equal(peer.root.dataset.state,'ringing');
  assert.equal(peer.captures,0);
  assert.equal(peer.events.length,0);
});

test('only an explicit temporary bridge pause reports a recoverable session',()=>{
  const updates=[], bridge={addEventListener(){}, OrbitFiles:{update(){}}, OrbitCall:{update:v=>updates.push(v)}};
  vm.runInNewContext(source('bridge'), {
    window:bridge, document:{getElementById(){return {dataset:{}};}},
    put(){},show(){},err(){}, AbortController, fetch:()=>new Promise(()=>{})
  });
  const v={Online:true,Verify:'t',Paused:true};
  const x={Ext:{Session:'one',Verify:'t',LocalOK:true,RemoteOK:true,Capable:true}};
  bridge.orbitBridge(v,x);
  assert.equal(updates.at(-1).paused,true);
  for(const change of [{LocalOK:false},{RemoteOK:false},{Capable:false},{Verify:'changed'}]) {
    bridge.orbitBridge(v,{Ext:{...x.Ext,...change}});
    assert.equal(updates.at(-1).paused,false);
  }
});
