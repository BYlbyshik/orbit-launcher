const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const test = require('node:test');

const source = readFileSync(path.join(__dirname, '../Assets/LocalCall/call-output.js'), 'utf8');
const CallOutput = vm.runInNewContext(source + '\nCallOutput', {});

test('a later output selection stays muted until its own switch completes', async () => {
  const pending = new Map();
  const audio = { setSinkId: id => new Promise(resolve => pending.set(id, resolve)) };
  let updates = 0;
  const output = new CallOutput(audio, () => updates++);
  const first = output.select('headphones');
  await Promise.resolve();
  const second = output.select('desk');
  pending.get('headphones')();
  await first;
  assert.equal(audio.muted, true);
  assert.equal(updates, 0);
  pending.get('desk')();
  await second;
  assert.equal(audio.muted, false);
  assert.equal(updates, 1);
});

test('a missing explicit output stays silent and can recover or be changed to Windows default', async () => {
  const requested = [];
  let plug = true;
  const audio = { async setSinkId(device) {
    requested.push(device);
    if (!plug && device === 'headphones') throw new Error('device missing');
  } };
  const output = new CallOutput(audio, () => {});
  assert.equal(audio.muted, true);
  await output.select('headphones');
  assert.equal(audio.muted, false);

  plug = false;
  await output.select('headphones', true);
  assert.equal(audio.muted, true);
  assert.equal(output.unavailable, true);
  assert.deepEqual(requested, ['headphones']);
  await output.select('headphones');
  assert.equal(audio.muted, true);
  assert.deepEqual(requested, ['headphones', 'headphones']);

  plug = true;
  await output.select('headphones');
  assert.equal(audio.muted, false);
  assert.equal(output.unavailable, false);
  await output.select('');
  assert.equal(requested.at(-1), '');
  assert.equal(audio.muted, false);
});

test('closing a peer cancels a late output result', async () => {
  let switched;
  const audio = { setSinkId() { return new Promise(resolve => { switched = resolve; }); } };
  let updates = 0;
  const output = new CallOutput(audio, () => updates++);
  const pending = output.select('headphones');
  await Promise.resolve();
  output.close();
  switched();
  await pending;
  assert.equal(audio.muted, true);
  assert.equal(updates, 0);
});

test('phone volume changes apply to one voice without using the desktop playback gain', () => {
  const bridgeSource = readFileSync(path.join(__dirname, '../Assets/LocalCall/call-phone-voice.js'), 'utf8');
  function node() {
    return { connect: target => target, disconnect() {},
      gain: { value: 1, setTargetAtTime(value) { this.value = value; } },
      threshold: {}, knee: {}, ratio: {}, attack: {}, release: {} };
  }
  const created = [];
  const document = {
    createElement() { return { play: async () => {}, pause() {}, remove() {} }; },
    body: { append() {} }
  };
  const CallPhoneVoice = vm.runInNewContext(source + '\n' + bridgeSource + '\nCallPhoneVoice', { document });
  const bridge = new CallPhoneVoice(() => {}, () => [], () => {});
  bridge.current = {
    context: {
      createGain() { const gain = node(); created.push(gain.gain); return gain; },
      createDynamicsCompressor: node,
      createWaveShaper: node,
      createMediaStreamSource(stream) { assert.ok(stream.getAudioTracks().length); return node(); },
      currentTime: 0
    },
    voices: node(),
    volumes: { alice: 70 }
  };
  const alice = { id: 'alice', voiceInput: { getAudioTracks: () => [{}] }, audio: { volume: .2 } };
  const bob = { id: 'bob', voiceInput: { getAudioTracks: () => [{}] }, audio: { volume: .4 } };
  bridge.syncPeer(alice);
  bridge.syncPeer(bob);
  assert.deepEqual(created.map(gain => gain.value), [.7, 1]);
  bridge.setVolumes({ alice: 180 });
  assert.deepEqual(created.map(gain => gain.value), [1.8, 1]);
  assert.equal(alice.audio.volume, .2);
  assert.equal(bob.audio.volume, .4);
  bridge.setVolumes({ alice: 0, bob: 125 });
  bridge.syncPeer(alice);
  assert.deepEqual(created.map(gain => gain.value), [0, 1.25, 0]);
  bridge.setVolumes({});
  assert.deepEqual(created.map(gain => gain.value), [0, 1, 1]);
});

test('phone screen audio stays with the screen in the PC relay', () => {
  const bridgeSource = readFileSync(path.join(__dirname, '../Assets/LocalCall/call-phone-voice.js'), 'utf8');
  const CallPhoneVoice = vm.runInNewContext(bridgeSource + '\nCallPhoneVoice', {
    MediaStream: class { constructor(tracks) { this.tracks = tracks; } }
  });
  const displays = [];
  const voiceInput = { tracks: [{ kind: 'audio' }] };
  const display = { kind: 'video', readyState: 'live', muted: false };
  const deviceAudio = { kind: 'audio', readyState: 'live', muted: false };
  const screenInput = { getVideoTracks: () => [display] };
  const bridge = new CallPhoneVoice(() => {}, () => [], () => {}, () => {}, () => null, stream => displays.push(stream));
  const state = { input: voiceInput, active: true, screen: true, screenInput, screenAudioInput: deviceAudio };
  bridge.syncScreen(state);
  assert.equal(displays.at(-1).tracks[0], display);
  assert.equal(displays.at(-1).tracks[1], deviceAudio);
  deviceAudio.muted = true;
  bridge.syncScreen(state);
  assert.equal(displays.at(-1), screenInput);
  state.screen = false;
  bridge.syncScreen(state);
  assert.equal(displays.at(-1), null);
  assert.equal(state.input, voiceInput);
});

test('voice limiter softens sharp peaks without altering quiet samples', () => {
  const curve = vm.runInNewContext(source + '\nvoicePeakCurve', {});
  assert.equal(curve[640], .25);
  assert.ok(curve[1024] > .5 && curve[1024] <= .61);
  assert.equal(curve[0], -curve[1024]);
});

test('screen audio fades in and hiding stops it immediately', async () => {
  const events = new Map();
  let nextFrame = 0;
  const scope = vm.createContext({
    performance: { now: () => 10 },
    requestAnimationFrame: callback => { events.set(++nextFrame, callback); return nextFrame; },
    cancelAnimationFrame: id => events.delete(id)
  });
  const control = vm.runInContext(source + '\n({ playCallScreenAudio, stopCallScreenAudio })', scope);
  const player = {
    paused: true, volume: 1,
    async play() { this.paused = false; },
    pause() { this.paused = true; }
  };
  control.playCallScreenAudio(player);
  await Promise.resolve();
  assert.equal(player.volume, 0);
  events.get(1)(100);
  assert.ok(player.volume > 0 && player.volume < .32);
  control.stopCallScreenAudio(player);
  assert.equal(player.paused, true);
  assert.equal(events.has(2), false);
});

test('screen volume follows the slider through a fade and background audio needs no animation frames', async () => {
  const frames = new Map();
  const scope = vm.createContext({
    performance: { now: () => 10 },
    requestAnimationFrame: callback => { frames.set(1, callback); return 1; },
    cancelAnimationFrame: id => frames.delete(id)
  });
  const control = vm.runInContext(source + '\n({ playCallScreenAudio, stopCallScreenAudio })', scope);
  const player = { paused: true, volume: 1, plays: 0,
    async play() { this.paused = false; this.plays++; }, pause() { this.paused = true; } };
  control.playCallScreenAudio(player, undefined, .76);
  await Promise.resolve();
  control.playCallScreenAudio(player, undefined, .24);
  frames.get(1)(135);
  assert.equal(player.volume, .12);
  control.playCallScreenAudio(player, undefined, .47, true);
  assert.equal(player.volume, .47);
  assert.equal(frames.size, 0);
  control.playCallScreenAudio(player, undefined, .72);
  assert.equal(player.volume, .72);
  assert.equal(player.plays, 1);
  control.stopCallScreenAudio(player);
  control.playCallScreenAudio(player, undefined, .56, true);
  await Promise.resolve();
  assert.equal(player.volume, .56);
  assert.equal(frames.size, 0);
});

test('phone bridge advertises only the requested screen media', () => {
  const bridgeSource = readFileSync(path.join(__dirname, '../Assets/LocalCall/call-phone-voice.js'), 'utf8');
  const CallPhoneVoice = vm.runInNewContext(bridgeSource + '\nCallPhoneVoice', {});
  const sent = [];
  const bridge = new CallPhoneVoice(() => {}, () => [], () => {});
  bridge.current = { active: true, video: true, hasScreen: true, hasScreenAudio: true,
    controlsScreenDemand: true, demandChannel: { readyState: 'open', send: value => sent.push(value) } };
  bridge.setScreenDemand(true, true);
  bridge.setVideo(false, false, true);
  bridge.setScreenDemand(true, true);
  bridge.setScreenDemand(true, false);
  bridge.setScreenDemand(false, true);
  bridge.setScreenDemand(true, false);
  bridge.setVideo(false, false, false);
  assert.deepEqual(sent, ['off', 'audio-video', 'video', 'off', 'video', 'off']);
});

test('phone starts or stops capture from relay demand while preserving local consent', () => {
  const phoneSource = readFileSync(path.join(__dirname, '../mobile/android/assets/orbit-voice.js'), 'utf8');
  const updates = [];
  const scope = vm.createContext({
    window: { OrbitPhoneVoice: { send() {} } },
    document: { getElementById: () => ({}) },
    CallProjection: class { update(video, audio) { updates.push([video, audio]); } }
  });
  vm.runInContext(phoneSource + `
    peer = { connectionState: 'connected' };
    screenSender = screenAudioSender = {};
    screenDemandEnabled = true;
    screenOrbitVoice(true, true);
    screenDemand = 'video'; syncOrbitScreen();
    screenDemand = 'audio-video'; syncOrbitScreen();
    peer.connectionState = 'disconnected'; syncOrbitScreen();
    peer.connectionState = 'connected'; screenOrbitVoice(false);
    screenOrbitVoice(true, false);
  `, scope);
  assert.deepEqual(updates, [[false, false], [true, false], [true, true], [false, false], [false, false], [true, false]]);
});

test('screen demand SDP preserves the bridge layout used by older previews', () => {
  const { audioPeerSdp } = require('../Assets/LocalCall/voice-ice.js');
  const media = [
    'v=0', 'm=audio 9 UDP/TLS/RTP/SAVPF 111', 'a=candidate:1 1 udp 2101224321 rtc.local 52900 typ host',
    'm=video 9 UDP/TLS/RTP/SAVPF 96', 'm=video 9 UDP/TLS/RTP/SAVPF 96',
    'm=audio 9 UDP/TLS/RTP/SAVPF 111'
  ];
  const render = lines => lines.concat('').join('\r\n');
  const extended = [...media, 'm=application 9 UDP/DTLS/SCTP webrtc-datachannel'];
  assert.match(audioPeerSdp(render(media), '192.0.2.1', true, true, true), /192\.0\.2\.1 52900/);
  assert.match(audioPeerSdp(render(extended), '192.0.2.1', true, true, true, true), /m=application /);
  assert.throws(() => audioPeerSdp(render(extended), '192.0.2.1', true, true, true), /Unexpected call media/);
  assert.throws(() => audioPeerSdp(render(media), '192.0.2.1', true, true, true, true), /Unexpected call media/);
  assert.throws(() => audioPeerSdp(render([media[0], media[1], media[2], extended.at(-1)]),
    '192.0.2.1', false, false, false, true), /Unexpected call media/);
});
