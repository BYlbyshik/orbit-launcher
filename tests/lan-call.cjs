const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const test = require('node:test');

const source = readFileSync(path.join(__dirname, '../mobile/android/assets/lan-call.js'), 'utf8');

function page() {
  const calls = [];
  const sound = id => ({ srcObject: {}, play: async () => calls.push([id, 'play']),
    pause: () => calls.push([id, 'pause']) });
  const projection = [];
  const document = {
    hidden: false,
    body: { dataset: {}, toggleAttribute() {} },
    getElementById: () => ({}),
    addEventListener() {}
  };
  const context = vm.createContext({ document, sound, replaceProjectedTrack: (sender, track) => sender.replaceTrack(track),
    playCallScreenAudio: player => player.play(), stopCallScreenAudio: player => player.pause(), window: { OrbitLanCall: { send() {} } },
    CallProjection: class { update(on) { projection.push(on); } } });
  vm.runInContext('(() => {' + readFileSync(path.join(__dirname, '../Assets/LocalCall/call-output.js'), 'utf8') +
    '\nObject.assign(globalThis, {syncCallVideo, observeCallCamera, fitCallCamera})})()', context);
  vm.runInContext(source, context);
  return { calls, projection, eval: expression => vm.runInContext(expression, context) };
}

test('direct calls use UDP candidates on the authenticated signaling route', () => {
  const sdp = [
    'v=0', 'm=audio 9 UDP/TLS/RTP/SAVPF 111',
    'a=candidate:1 1 udp 2101224321 rtc.local 52900 typ host',
    'a=candidate:2 1 udp 2101224320 10.1.1.12 52900 typ host',
    'a=candidate:3 1 udp 2101224320 192.0.2.1 52901 typ relay',
    'a=candidate:4 1 tcp 2101224319 rtc.local 9 typ host',
    'm=video 9 UDP/TLS/RTP/SAVPF 96', 'm=video 9 UDP/TLS/RTP/SAVPF 96',
    'm=application 9 UDP/DTLS/SCTP webrtc-datachannel', ''
  ].join('\r\n');
  const app = page();
  const expression = JSON.stringify(sdp);
  const fixed = app.eval('localDescription(' + expression + ', "192.168.10.24")');
  assert.match(fixed, /192\.168\.10\.24 52900 typ host/);
  assert.equal(fixed.match(/a=candidate:/g).length, 1);
  assert.doesNotMatch(fixed, /192\.0\.2\.1|10\.1\.1\.12/);
  const retry = app.eval('localDescription(' + expression + ', ["192.168.10.24","10.3.0.2","192.168.10.24","no-route"])');
  assert.match(retry, /192\.168\.10\.24 52900 typ host/);
  assert.match(retry, /10\.3\.0\.2 52900 typ host/);
  assert.equal(retry.match(/a=candidate:/g).length, 2);
  assert.throws(() => app.eval('localDescription(' + expression + ', "not-an-address")'), /Invalid media description/);
});

test('group screen audio and subscription follow the selected participant', () => {
  const app = page();
  app.eval(`
    for (let id = 1; id <= 2; id++) {
      const member = Object.assign(Object.create(CallLink.prototype), {
        id, remote:{ screen:true, receivingScreen:false }, transport:'connected',
        control:{ readyState:'open', send(){} }, screen:{}, camera:{}, screenSender:{},
        screenAudio:sound(id), syncScreen(){}
      });
      links.set(id, member);
    }
    sharing = true;
  `);
  app.eval('viewing(true, null)');
  assert.deepEqual(app.calls.slice(-2), [[1, 'pause'], [2, 'pause']]);
  assert.equal(app.projection.at(-1), false);
  app.eval('viewing(true, 1)');
  assert.deepEqual(app.calls.slice(-2), [[1, 'play'], [2, 'pause']]);
  app.eval('viewing(true, 2)');
  assert.deepEqual(app.calls.slice(-2), [[1, 'pause'], [2, 'play']]);
  app.eval('document.hidden = true; links.get(2).remote.receivingScreen = true; refresh()');
  assert.deepEqual(app.calls.slice(-2), [[1, 'pause'], [2, 'pause']]);
  assert.equal(app.projection.at(-1), true);
  app.eval('links.get(2).remote.receivingScreen = false; links.get(1).remote.receivingScreen = true; refresh()');
  assert.equal(app.projection.at(-1), true);
  app.eval('links.get(1).remote.receivingScreen = false; refresh()');
  assert.equal(app.projection.at(-1), false);
});

test('screen audio attaches only to a participant watching the current share', async () => {
  const app = page();
  app.eval(`
    const sent = [];
    const projectedVideo = { id: 'display' };
    const projectedAudio = { id: 'device' };
    const sender = () => ({ track: null, async replaceTrack(track) { this.track = track; sent.push(track?.id ?? null); } });
    screenTrack = projectedVideo;
    screenAudioTrack = projectedAudio;
    sharing = sharingAudio = true;
    const link = Object.assign(Object.create(CallLink.prototype), {
      remote: { screen:false, receivingScreen:true, watchingScreen:false },
      transport: 'connected', control: { readyState:'open' }, screenSender: sender(),
      screenAudioSender: sender(), screenChanges: Promise.resolve()
    });
  `);
  await app.eval('link.syncScreen()');
  assert.equal(app.eval('link.screenSender.track.id'), 'display');
  assert.equal(app.eval('link.screenAudioSender.track'), null);
  await app.eval('link.remote.watchingScreen = true; link.syncScreen()');
  assert.equal(app.eval('link.screenAudioSender.track.id'), 'device');
  await app.eval('link.remote.receivingScreen = false; link.syncScreen()');
  assert.equal(app.eval('link.screenSender.track'), null);
  assert.equal(app.eval('link.screenAudioSender.track'), null);
  await app.eval('link.remote.receivingScreen = true; link.remote.watchingScreen = false; link.syncScreen()');
  assert.equal(app.eval('link.screenAudioSender.track'), null);
});

test('phone releases hidden camera and presentation sinks and restores them on demand', () => {
  const app = page();
  app.eval(`
    const source = () => ({ getVideoTracks: () => [{ readyState: 'live', muted: false }] });
    const member = Object.assign(Object.create(CallLink.prototype), {
      id:1, remote:{ screen:true, camera:true }, transport:'connected', smallTile:true,
      control:{ readyState:'open', send(data){ this.latest = JSON.parse(data); } },
      cameraStream:source(), screenStream:source(),
      screen:sound('video'), camera:sound('camera'), screenAudio:sound(1), syncScreen(){}
    });
    links.set(1,member);
    viewing(true,null,null,true);
  `);
  assert.equal(app.eval('member.camera.srcObject === member.cameraStream && !member.screen.srcObject'), true);
  assert.equal(app.eval('member.control.latest.thumb'), 1);
  assert.equal(app.eval('viewing(true,null,1,false); member.control.latest.thumb'), undefined);
  assert.equal(app.eval('viewing(true,1); member.screen.srcObject === member.screenStream && !member.camera.srcObject'), true);
  assert.equal(app.eval('document.hidden = true; refresh(); !member.screen.srcObject && !member.camera.srcObject'), true);
  assert.equal(app.eval('document.hidden = false; refresh(); member.screen.srcObject === member.screenStream'), true);
  assert.equal(app.eval('viewing(false,null); !member.screen.srcObject && !member.camera.srcObject'), true);
});

test('direct camera focus, grid and hidden video change the subscriptions of only the relevant peers', () => {
  const app = page();
  app.eval(`
    for (let id = 1; id <= 3; id++) {
      const member = Object.assign(Object.create(CallLink.prototype), {
        id, remote:{ screen:true, camera:true }, transport:'connected',
        control:{ readyState:'open', send(data){ this.latest = JSON.parse(data); } },
        screen:{}, camera:{}, screenAudio:sound(id), syncScreen(){}
      });
      links.set(id, member);
    }
    function routes() {
      return Array.from(links.values(), member => {
        const { receivingCamera, receivingScreen, watchingScreen } = member.control.latest;
        if (receivingScreen !== watchingScreen || receivingCamera !== !member.camera.hidden ||
            receivingScreen !== !member.screen.hidden) throw new Error('inconsistent visibility');
        return receivingCamera ? 'C' : receivingScreen ? 'S' : '-';
      }).join('');
    }
  `);
  assert.equal(app.eval('viewing(true, null, null, true); routes()'), 'CCC');
  assert.equal(app.eval('viewing(true, 1, null, false); routes()'), 'S--');
  assert.equal(app.eval('viewing(true, null, 2, false); routes()'), '-C-');
  assert.deepEqual(app.calls.slice(-3), [[1, 'pause'], [2, 'pause'], [3, 'pause']]);
  assert.equal(app.eval('links.get(2).remote.camera=false; refresh(); routes()'), '---');
  assert.equal(app.eval('viewing(true, null, null, true); routes()'), 'C-C');
  assert.equal(app.eval('document.hidden = true; refresh(); routes()'), '---');
  assert.equal(app.eval('document.hidden = false; viewing(true, null, null, false); routes()'), '---');
  assert.equal(app.eval('viewing(false, null); routes()'), '---');
});

test('direct camera publishing survives opt-out and resumes for the same viewer only', async () => {
  const app = page();
  app.eval(`
    const source = { kind:'video' };
    camera = { getVideoTracks: () => [source] };
    const peer = () => Object.assign(Object.create(CallLink.prototype), {
      remote:{}, cameraChanges:Promise.resolve(), control:{ readyState:'open', send(data){ this.last = JSON.parse(data); } },
      cameraSender:{ track:null, async replaceTrack(track){this.track=track;} }
    });
    const old = peer(), active = peer();
  `);
  await app.eval('Promise.all([old.syncCamera(), active.syncCamera()])');
  await app.eval('active.remote.receivingCamera=false; active.syncCamera()');
  assert.equal(app.eval('active.cameraSender.track'), null);
  assert.equal(app.eval('active.publish(); active.control.last.camera'), true);
  assert.equal(app.eval('old.cameraSender.track === source'), true);
  await app.eval('active.remote.receivingCamera=true; active.syncCamera()');
  assert.equal(app.eval('active.cameraSender.track === source'), true);
  await app.eval('active.remote.receivingCamera=false; active.syncCamera(); camera=null; active.syncCamera()');
  assert.equal(app.eval('active.cameraSender.track'), null);
});

function capturePage() {
  const app = page();
  app.eval(`
    panel = true;
    const self = { style:{}, play:async()=>{} };
    document.getElementById = () => self;
    const grants = [], events = [];
    window.OrbitLanCall.send = (name, data) => events.push(name + ':' + JSON.parse(data).revision);
    const navigator = { mediaDevices:{ getUserMedia: () => new Promise((resolve, reject) => grants.push({resolve, reject})) } };
    function grant(i) {
      const track = {
        readyState:'live', enabled:true, stop(){this.readyState='ended';},
        addEventListener(name, callback){if(name==='ended') this.ended = callback;},
        end(){this.stop(); this.ended();}
      };
      grants[i].resolve({getAudioTracks:()=>[track], getVideoTracks:()=>[track], getTracks:()=>[track]});
      return track;
    }
    async function join(id) {
      const tracks = [], control = { readyState:'open', send(data){ this.last = JSON.parse(data); } };
      const link = Object.assign(Object.create(CallLink.prototype), {
        id, remote:{}, transport:'connected', screen:{}, camera:{}, screenAudio:sound(id),
        voiceChanges:Promise.resolve(), cameraChanges:Promise.resolve(), screenChanges:Promise.resolve(),
        connection: {
          createDataChannel:()=>control, getTransceivers:()=>tracks,
          addTransceiver(){tracks.push({sender:{track:null, async replaceTrack(track){this.track=track;}}});}
        },
        async describe(){ this.negotiated = true; this.publish(); }
      });
      links.set(id, link);
      await link.setup({type:'offer',screenAudio:true});
    }
    const all = predicate => Array.from(links.values()).every(predicate);
    const settled = () => Promise.all(Array.from(links.values(), link =>
      Promise.all([link.voiceChanges, link.cameraChanges, link.screenChanges])));
    const silent = () => all(link => link.negotiated && link.voiceSender.track === null && link.control.last.muted);
  `);
  return app;
}

async function groupCapturePage() {
  const app = capturePage();
  await app.eval('Promise.all([join(1),join(2)])');
  app.eval(`
    const healthy = links.get(1), peer = links.get(2);
    const timers = new Map(), delays = [];
    function setTimeout(fn, delay) {
      delays.push(delay);
      timers.set(delays.length, fn);
      return delays.length;
    }
    function clearTimeout(id) { timers.delete(id); }
    function retry() {
      const callbacks = Array.from(timers.values());
      timers.clear();
      for (const fn of callbacks) fn();
      return settled();
    }
    function dropPeer(link) {
      link.connection.close = () => {};
      for (const player of [link.screen,link.camera,link.screenAudio,link.audio={}])
        Object.assign(player,{pause(){},remove(){}});
      drop(link.id);
    }
    function failBindings(sender, failures) {
      const original = sender.replaceTrack;
      sender.attempts = 0;
      sender.replaceTrack = async function(track) {
        if (track && ++sender.attempts <= failures) throw new Error('sender rejected an attachment');
        return original.call(this, track);
      };
    }
  `);
  return app;
}

async function projectionPage() {
  const app = await groupCapturePage();
  app.eval(`
    const display = screenTrack = {id:'video'}, device = screenAudioTrack = {id:'sound'};
    for (const member of links.values())
      member.remote = {screen:false, receivingScreen:true, watchingScreen:true};
    const watchingBoth = link => link.screenSender.track === screenTrack && link.screenAudioSender.track === screenAudioTrack;
    const watchingNeither = link => !link.screenSender.track && !link.screenAudioSender.track;
  `);
  return app;
}

test('screen and device audio recover independently on the failing link without reopening the viewer', async () => {
  const app = await projectionPage();
  await app.eval(`
    failBindings(peer.screenSender, 1);
    failBindings(peer.screenAudioSender, 1);
    failBindings(healthy.screenSender, 0);
    failBindings(healthy.screenAudioSender, 0);
    shareScreen(true,true); settled();
  `);
  assert.equal(app.eval('watchingBoth(healthy) && watchingNeither(peer) && timers.size === 1'), true);
  assert.equal(app.eval('peer.screenAudioSender.attempts'), 0);
  await app.eval('const oldTimer = [...timers.values()][0]; refresh(); retry()');
  assert.equal(app.eval('peer.screenSender.track === display && !peer.screenAudioSender.track && timers.size === 1'), true);
  await app.eval('oldTimer(); refresh(); settled()');
  assert.equal(app.eval('peer.screenAudioSender.attempts'), 1);
  await app.eval('retry()');
  assert.equal(app.eval('all(watchingBoth) && !timers.size && !events.length'), true);
  assert.equal(app.eval('peer.screenSender.attempts === 2 && peer.screenAudioSender.attempts === 2'), true);
  assert.equal(app.eval('healthy.screenSender.attempts === 1 && healthy.screenAudioSender.attempts === 1'), true);
});

test('persistent screen failures are bounded and a new view gets a fresh budget', async () => {
  const app = await projectionPage();
  await app.eval('failBindings(peer.screenSender, 3); shareScreen(true,true); settled()');
  await app.eval('retry()');
  await app.eval('retry()');
  await app.eval('refresh(); refresh(); retry()');
  assert.equal(app.eval('peer.screenSender.attempts === 3 && !timers.size && watchingNeither(peer) && watchingBoth(healthy)'), true);
  assert.equal(app.eval('delays.join()'), '350,1300');
  await app.eval('peer.remote.receivingScreen = false; refresh(); peer.remote.receivingScreen = true; refresh(); settled()');
  assert.equal(app.eval('all(watchingBoth) && !timers.size'), true);
});

test('a failed screen detach still silences device audio and a stopped share cancels the retry', async () => {
  const app = await projectionPage();
  await app.eval('shareScreen(true,true); settled()');
  await app.eval(`
    let detaches = 0;
    peer.screenSender.replaceTrack = async function(track) {
      if (!track && ++detaches === 1) throw new Error('one failed detach');
      this.track = track;
    };
    peer.remote.receivingScreen = false;
    refresh(); settled();
  `);
  assert.equal(app.eval('!peer.screenAudioSender.track && timers.size === 1 && watchingBoth(healthy)'), true);
  await app.eval('retry()');
  assert.equal(app.eval('detaches === 2 && watchingNeither(peer) && !timers.size'), true);
  await app.eval('failBindings(peer.screenAudioSender,1); peer.remote.receivingScreen = true; refresh(); settled()');
  assert.equal(app.eval('timers.size'), 1);
  await app.eval('const late = [...timers.values()][0]; shareScreen(false,false); late(); settled()');
  assert.equal(app.eval('all(watchingNeither) && !timers.size && peer.screenAudioSender.attempts === 1'), true);
});

test('hidden, ended and dropped screen subscriptions reject stale retries, even for the same viewer ID', async () => {
  const app = await projectionPage();
  await app.eval('failBindings(peer.screenSender, 10); shareScreen(true,true); settled()');
  await app.eval('const stale = [...timers.values()][0]; peer.remote.receivingScreen=false; refresh(); settled()');
  assert.equal(app.eval('!timers.size && watchingNeither(peer)'), true);
  await app.eval('peer.remote.receivingScreen=true; refresh(); settled()');
  await app.eval('stale(); settled()');
  assert.equal(app.eval('peer.screenSender.attempts === 2 && timers.size === 1'), true);
  await app.eval('display.readyState="ended"; retry()');
  assert.equal(app.eval('!timers.size && peer.screenSender.attempts === 2'), true);
  await app.eval('screenTrack = {id:"next"}; refresh(); settled()');
  await app.eval('const staleDrop = [...timers.values()][0]; dropPeer(peer); join(2)');
  await app.eval('staleDrop(); settled()');
  assert.equal(app.eval('!timers.size && peer.closed && peer.screenSender.attempts === 3'), true);
  assert.equal(app.eval('watchingBoth(healthy) && watchingNeither(links.get(2))'), true);
});

test('late screen success and failure cannot attach stale audio or retry over a newer share', async () => {
  for (const success of [true,false]) {
    const app = await projectionPage();
    await app.eval(`
      let release, entered;
      const started = new Promise(resolve => entered = resolve);
      peer.screenSender.replaceTrack = function(track) {
        return new Promise((resolve,reject) => {
          entered();
          release = ok => { if (ok) { this.track = track; resolve(); } else reject(new Error('late')); };
        });
      };
      shareScreen(true,true); started;
    `);
    await app.eval(`
      const sounds = [];
      peer.screenSender.replaceTrack = async function(track){ this.track = track; };
      peer.screenAudioSender.replaceTrack = async function(track){ sounds.push(track?.id); this.track = track; };
      screenTrack = {id:'replacement'}; screenAudioTrack = {id:'replacement sound'};
      refresh(); release(${success}); settled();
    `);
    assert.equal(app.eval('all(watchingBoth) && !timers.size && !events.length'), true);
    assert.equal(app.eval('sounds.join()'), 'replacement sound');
  }
});

test('only the reconnected participant gets a fresh camera track, including a fast route change', async () => {
  const app = await groupCapturePage();
  await app.eval(`
    const voice = connectMicrophone(1, true), mic = grant(0);
    const video = useCamera(true, false, 1), front = grant(1);
    Promise.all([voice, video]);
  `);
  await app.eval(`
    const changes = [];
    peer.readyDescription = true;
    function connection(online) {
      peer.connection.iceConnectionState = peer.connection.connectionState = online ? 'connected' : 'disconnected';
      peer.updateTransport();
    }
    peer.cameraSender.replaceTrack = async function(track) { changes.push(track === front ? 'front' : 'off'); this.track = track; };
    failBindings(healthy.cameraSender, 0);
    connection(false);
    connection(true);
    settled();
  `);
  assert.equal(app.eval('changes.join()'), 'off,front');
  assert.equal(app.eval('mic.enabled === false && peer.voiceSender.track === mic && healthy.voiceSender.track === mic'), true);
  assert.equal(app.eval('!healthy.cameraSender.attempts && healthy.cameraSender.track === front'), true);
  await app.eval('connection(false); settled()');
  assert.equal(app.eval('peer.cameraSender.track === null && healthy.cameraSender.track === front'), true);
  await app.eval('peer.remote.receivingCamera = false; connection(true); settled()');
  assert.equal(app.eval('peer.cameraSender.track === null && peer.control.last.camera'), true);
  assert.equal(app.eval('changes.join()'), 'off,front,off');
  await app.eval('peer.remote.receivingCamera = true; peer.syncCamera()');
  assert.equal(app.eval('peer.cameraSender.track === front && grants.length === 2'), true);
});

test('closing the camera while offline cannot reopen capture when the route returns', async () => {
  const app = await groupCapturePage();
  await app.eval('const starting = useCamera(true, false, 1), front = grant(0); starting');
  await app.eval(`
    peer.readyDescription = true;
    peer.pauseCamera();
    peer.transport = '';
    useCamera(false, false, 2);
  `);
  await app.eval(`
    peer.connection.iceConnectionState = peer.connection.connectionState = 'connected';
    peer.updateTransport();
    settled();
  `);
  assert.equal(app.eval("front.readyState === 'ended' && !camera && grants.length === 1"), true);
  assert.equal(app.eval('all(link => !link.cameraSender.track && !link.control.last.camera)'), true);
});

test('group voice retries only the failing sender and publishes per-peer mute until it attaches', async () => {
  const app = await groupCapturePage();
  await app.eval(`
    failBindings(peer.voiceSender, 2);
    failBindings(healthy.voiceSender, 0);
    const opening = connectMicrophone(1, false), mic = grant(0);
    opening;
  `);
  assert.equal(app.eval('mic.enabled && healthy.voiceSender.track === mic && !healthy.control.last.muted'), true);
  assert.equal(app.eval('peer.control.last.muted && peer.voiceSender.track === null && timers.size === 1'), true);
  await app.eval('mute(true); mute(false); peer.syncVoice()');
  assert.equal(app.eval('peer.control.last.muted && peer.voiceSender.attempts === 1'), true);
  await app.eval('retry()');
  assert.equal(app.eval('peer.control.last.muted && peer.voiceSender.attempts === 2'), true);
  await app.eval('retry()');
  assert.equal(app.eval('all(link => !link.control.last.muted && link.voiceSender.track === mic)'), true);
  assert.equal(app.eval('healthy.voiceSender.attempts === 1 && peer.voiceSender.attempts === 3 && !timers.size'), true);
  assert.equal(app.eval('delays.join()'), '350,1300');
  assert.equal(app.eval('events.join()'), 'mic-ready:1');
});

test('group camera retries are bounded, respect hidden video and reset on a new source', async () => {
  const app = await groupCapturePage();
  await app.eval('const audio = connectMicrophone(1,false), mic = grant(0); audio');
  await app.eval(`
    failBindings(peer.cameraSender, 3);
    const opening = useCamera(true, false, 1), front = grant(1);
    opening;
  `);
  assert.equal(app.eval('healthy.cameraSender.track === front && healthy.control.last.camera && !peer.control.last.camera'), true);
  await app.eval('peer.remote.receivingCamera = false; peer.syncCamera()');
  await app.eval('retry()');
  assert.equal(app.eval('peer.control.last.camera && !peer.cameraSender.track && peer.cameraSender.attempts === 1'), true);
  await app.eval('peer.remote.receivingCamera = true; peer.syncCamera()');
  await app.eval('retry()');
  await app.eval('peer.syncCamera(); retry()');
  assert.equal(app.eval('!peer.control.last.camera && !timers.size && peer.cameraSender.attempts === 3'), true);
  assert.equal(app.eval("self.srcObject === camera && front.readyState === 'live' && healthy.cameraSender.track === front"), true);
  assert.equal(app.eval('all(link => link.voiceSender.track === mic && !link.control.last.muted)'), true);
  await app.eval('const change = useCamera(true, true, 2), rear = grant(2); change');
  assert.equal(app.eval('all(link => link.cameraSender.track === rear && link.control.last.camera)'), true);
  assert.equal(app.eval('events.join()'), 'mic-ready:1');
});

test('group binding timers cannot revive ended tracks or a dropped participant', async () => {
  const app = await groupCapturePage();
  await app.eval(`
    failBindings(peer.voiceSender, 1);
    failBindings(peer.cameraSender, 1);
    const audio = connectMicrophone(1,false), oldMic = grant(0);
    const video = useCamera(true,false,1), oldCamera = grant(1);
    Promise.all([audio,video]);
  `);
  assert.equal(app.eval('timers.size'), 2);
  await app.eval('const stale = Array.from(timers.values()); oldMic.end(); oldCamera.end(); settled()');
  assert.equal(app.eval('timers.size === 0 && silent() && !self.srcObject'), true);
  await app.eval(`
    const newAudio = connectMicrophone(2,true), mic = grant(2);
    const newVideo = useCamera(true,true,2), rear = grant(3);
    Promise.all([newAudio,newVideo]);
  `);
  await app.eval('for (const fn of stale) fn(); settled()');
  assert.equal(app.eval('!mic.enabled && all(link => link.voiceSender.track === mic && link.cameraSender.track === rear)'), true);
  await app.eval(`
    failBindings(peer.cameraSender, 2);
    const reopening = useCamera(true,false,3), front = grant(4);
    reopening;
  `);
  assert.equal(app.eval('timers.size'), 1);
  await app.eval(`
    const afterDrop = Array.from(timers.values())[0];
    dropPeer(peer);
    join(2);
  `);
  await app.eval('afterDrop(); settled()');
  assert.equal(app.eval('!timers.size && peer.cameraSender.attempts === 1 && links.get(2) !== peer'), true);
  assert.equal(app.eval('all(link => link.cameraSender.track === front && link.voiceSender.track === mic)'), true);
  assert.equal(app.eval('events.join()'), 'mic-ready:1,mic-lost:1,camera-error:1,mic-ready:2');
});

test('listen-only negotiation and microphone loss keep all peers, retry starts muted and ignores old events', async () => {
  const app = capturePage();
  await app.eval('Promise.all([join(1),join(2)])');
  assert.equal(app.eval('silent() && grants.length===0'), true);
  await app.eval('const first=connectMicrophone(1,false), old=grant(0); first');
  assert.equal(app.eval('all(link=>link.voiceSender.track===old && !link.control.last.muted)'), true);
  await app.eval('old.end(); settled()');
  assert.equal(app.eval('silent()'), true);
  await app.eval('mute(false); join(3)');
  assert.equal(app.eval('grants.length===1 && silent()'), true);
  await app.eval('const retry=connectMicrophone(2,true), fresh=grant(1); retry');
  await app.eval('old.ended(); settled()');
  assert.equal(app.eval('!fresh.enabled && all(link=>link.voiceSender.track===fresh && link.control.last.muted)'), true);
  app.eval('mute(false)');
  assert.equal(app.eval('fresh.enabled && all(link=>!link.control.last.muted)'), true);
  assert.equal(app.eval('events.join()'), 'mic-ready:1,mic-lost:1,mic-ready:2');
});

test('denied input, delayed grants and stale sender failures never enable or detach a replacement mic', async () => {
  const app = capturePage();
  await app.eval('const denied=connectMicrophone(1,false); grants[0].reject(new Error()); denied');
  await app.eval('join(1)');
  assert.equal(app.eval('silent() && grants.length===1'), true);
  await app.eval('const late=connectMicrophone(2,true), retry=connectMicrophone(3,true), live=grant(2); retry');
  await app.eval('const obsolete=grant(1); late');
  assert.equal(app.eval("obsolete.readyState==='ended' && !live.enabled && microphone===live"), true);
  app.eval(`
    let rejectOld;
    const sender=links.get(1).voiceSender;
    sender.replaceTrack = function(track) {
      if (track) return new Promise((_,reject)=>{rejectOld=reject;});
      this.track=null;
    };
    live.end();
    const pending=connectMicrophone(4,true), interrupted=grant(3);
  `);
  await new Promise(resolve => setImmediate(resolve));
  await app.eval(`
    interrupted.end();
    sender.replaceTrack = async function(track){this.track=track;};
    const replacement=connectMicrophone(5,true), current=grant(4);
    rejectOld(new Error());
    Promise.all([pending,replacement]);
  `);
  assert.equal(app.eval('!current.enabled && sender.track===current && microphone===current'), true);
  assert.equal(app.eval('events.join()'), 'mic-lost:1,mic-ready:3,mic-lost:3,mic-lost:4,mic-ready:5');
});

test('camera ended clears preview and publication, no late event can disable a new camera or affect voice', async () => {
  const app = capturePage();
  await app.eval('join(1)');
  await app.eval('const input=connectMicrophone(1,false), voice=grant(0); input');
  await app.eval('const opening=useCamera(true,false,1), first=grant(1); opening');
  assert.equal(app.eval('!!self.srcObject && all(link=>link.control.last.camera && link.cameraSender.track===first)'), true);
  await app.eval('first.end(); settled()');
  assert.equal(app.eval('self.srcObject===null && all(link=>!link.control.last.camera && link.cameraSender.track===null)'), true);
  await app.eval('const reopening=useCamera(true,true,2), second=grant(2); reopening');
  await app.eval('first.ended(); useCamera(false,false,1); settled()');
  assert.equal(app.eval('!!self.srcObject && all(link=>link.control.last.camera && link.cameraSender.track===second)'), true);
  assert.equal(app.eval('voice.enabled && links.get(1).voiceSender.track===voice'), true);
  assert.equal(app.eval('events.join()'), 'mic-ready:1,camera-error:1');
});

function speakingPage() {
  const app = page();
  app.eval(`
    let now = 0, timer, starts = 0, connections = 0, events = [];
    const performance = { now: () => now };
    function setInterval(callback, period) {
      if (timer || period !== 140) throw new Error('one shared timer expected');
      timer = callback;
      return ++starts;
    }
    function clearInterval(id) {
      if (!timer || starts !== id) throw new Error('wrong timer');
      timer = undefined;
    }
    function tick() { now += 140; timer(); }
    window.OrbitLanCall.send = (kind, body) => {
      if (kind !== 'speaking') return;
      const data = JSON.parse(body);
      if (Object.keys(data).sort().join() !== 'active,link') throw new Error('unexpected speaker data');
      events.push(data.link + (data.active ? '+' : '-'));
    };
    class MediaStream { constructor([track]) { this.track = track; } }
    class AudioContext {
      constructor() { this.state = 'running'; }
      async resume() {}
      createGain() {
        return {
          connect(meter) { connections++; meter.track = this.track; },
          disconnect() { connections--; }
        };
      }
      createAnalyser() {
        return { getFloatTimeDomainData(buffer) {
          if (buffer.length !== 512 || buffer.length !== this.fftSize) throw new Error('wrong size');
          buffer.fill(this.track.amplitude);
        } };
      }
    }
    function incomingCallVoice(context, stream, tap) {
      tap.track = stream.track;
      return { stream, close() {} };
    }
    const screenAudioLevel = .32;
    const player = () => ({ async play() {}, pause() {}, remove() {} });
    function member(id) {
      const link = Object.assign(Object.create(CallLink.prototype), {
        id, gain:100, transport:'connected', remote:{ muted:false }, connection:{
          getTransceivers: () => [0,1,2,3], close() {}
        }, camera:player(), screen:player(), screenAudio:player(), audio:player()
      });
      links.set(id, link);
      link.track({ transceiver:0, track:{ readyState:'live', amplitude:0 } });
      return link;
    }
    const first = member(1), second = member(2);
  `);
  return app;
}

test('speech activity is opt-in, per remote voice, transition-only and independent of screen sound', () => {
  const app = speakingPage();
  assert.equal(app.eval('starts + connections'), 0);
  app.eval(`
    first.track({ transceiver:3, track:{ readyState:'live', amplitude:1 } });
    first.voiceTrack.amplitude = .01;
    second.voiceTrack.amplitude = .04;
    monitor(true); monitor(true); tick(); tick();
  `);
  assert.equal(app.eval('starts'), 1);
  assert.equal(app.eval('connections'), 2);
  assert.equal(app.eval('events.join()'), '2+');
  app.eval('first.voiceTrack.amplitude = .04; second.voiceTrack.amplitude = 0; tick(); tick();');
  assert.equal(app.eval('events.join()'), '2+,1+');
  assert.equal(app.eval('tick(); events.join()'), '2+,1+,2-');
  assert.equal(app.eval('first.remote.muted = true; refresh(); events.join()'), '2+,1+,2-,1-');
  assert.equal(app.eval('second.transport = "lost"; refresh(); !!timer || connections !== 0'), false);
});

test('phone speaker monitoring stops on hide, track change, loss and drop without reopening stale badges', () => {
  const app = speakingPage();
  app.eval('first.voiceTrack.amplitude = .04; monitor(true); tick(); monitor(false);');
  assert.equal(app.eval('events.join()'), '1+,1-');
  assert.equal(app.eval('!!timer || connections !== 0'), false);
  app.eval('monitor(true); tick(); document.hidden = true; refresh();');
  assert.equal(app.eval('!!timer || connections !== 0'), false);
  app.eval('document.hidden = false; refresh(); tick(); first.voiceTrack.muted = true; first.voiceTrack.onmute();');
  assert.equal(app.eval('events.join()'), '1+,1-,1+,1-,1+,1-');
  app.eval(`
    const old = first.voiceTrack;
    old.muted = false; old.onunmute(); tick();
    first.track({ transceiver:0, track:{ readyState:'live', amplitude:0 } });
    tick();
  `);
  assert.equal(app.eval('old.onmute'), null);
  assert.equal(app.eval('events.slice(-2).join()'), '1+,1-');
  app.eval('second.voiceTrack.amplitude = .05; tick(); second.transport = "lost"; refresh();');
  assert.equal(app.eval('events.slice(-2).join()'), '2+,2-');
  assert.equal(app.eval('first.voiceTrack.amplitude = .04; tick(); drop(1); events.slice(-2).join()'), '1+,1-');
  assert.equal(app.eval('!!timer || connections !== 0'), false);
});
