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
