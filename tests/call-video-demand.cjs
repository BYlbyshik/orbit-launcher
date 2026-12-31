'use strict';
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

class Element extends EventTarget {
  constructor() {
    super();
    this.dataset = {};
    this.classList = { add() {}, toggle() {} };
    this.paused = true;
    this.attributes = new Map();
    this.children = [];
  }
  click() { this.dispatchEvent(new Event('click')); }
  append(...nodes) { this.children.push(...nodes); }
  replaceChildren(...nodes) { this.children = nodes; }
  remove() {}
  focus() {}
  toggleAttribute(name, on) { if (on) this.setAttribute(name, ''); else this.attributes.delete(name); }
  setAttribute(name, value) { this.attributes.set(name, value); }
  getAttribute(name) { return this.attributes.get(name); }
  querySelector(selector) { return this.children.find(node => node.className?.includes(selector.slice(1))); }
  async play() { this.paused = false; }
  pause() { this.paused = true; }
}

function stream(...ids) {
  const tracks = ids.map(id => ({
    id, kind: id.includes('audio') ? 'audio' : 'video', enabled: true, readyState: 'live',
    getSettings: () => ({ width: 2560, height: 1440 }), applyConstraints: async () => {}
  }));
  return {
    getTracks: () => tracks,
    getAudioTracks: () => tracks.filter(track => track.kind === 'audio'),
    getVideoTracks: () => tracks.filter(track => track.kind === 'video')
  };
}

function sender(track = null) {
  return {
    track, async replaceTrack(next) { this.track = next; },
    getParameters: () => ({ encodings: [{}] }),
    async setParameters(value) { this.parameters = value; }
  };
}

// Run the real WebView handlers and CallPeer state machine without browser devices or sockets.
function fixture() {
  const nodes = new Map(), webview = new EventTarget(), document = new EventTarget();
  const events = [];
  webview.postMessage = data => events.push(data);
  document.hidden = false;
  document.body = new Element();
  document.createElement = () => new Element();
  const byId = document.getElementById = id => {
    if (!nodes.has(id)) nodes.set(id, new Element());
    return nodes.get(id);
  };
  byId('callQuality').hidden = true;
  const timeouts = new Set();
  const sandbox = vm.createContext({
    document, navigator: {}, chrome: { webview }, window: new EventTarget(), Event,
    CallActions: class { updateDeviceNotice() {} }, callLayoutDefaults: {}, performance,
    setTimeout: fn => { timeouts.add(fn); return fn; }, clearTimeout: fn => timeouts.delete(fn),
    CallOutput: class {}, RTCPeerConnection: class {}, screenAudioLevel: .2,
    playCallScreenAudio: audio => audio.play(), stopCallScreenAudio: audio => audio.pause(),
    setInterval: () => 1, clearInterval() {}
  });
  const run = script => vm.runInContext(script, sandbox);
  run('(() => {' + readFileSync(path.join(__dirname, '../Assets/LocalCall/call-output.js'), 'utf8') +
    '\nObject.assign(globalThis, {syncCallVideo, observeCallCamera, fitCallCamera})})()');
  for (const file of ['call-screen', 'call-phone-voice', 'call-quality', 'call'])
    run(readFileSync(path.join(__dirname, '../Assets/LocalCall/' + file + '.js'), 'utf8'));
  const api = run(`
    context = { createAnalyser: () => ({}) };
    prefs.overlay = false;
    ({ peers, CallPeer, phoneVoice, screenChoices, refreshStage, videoForPhone })
  `);
  function add(id, camera = true, screen = true) {
    const peer = new api.CallPeer(id, id, 1);
    api.peers.set(id, peer);
    peer.connected = true;
    peer.cameraSlot.stream = stream(id + '-camera');
    peer.screenSlot.stream = stream(id + '-screen');
    peer.screenAudio.srcObject = stream(id + '-screen-audio');
    peer.audioSender = sender(stream(id + '-voice-audio').getAudioTracks()[0]);
    peer.cameraSender = sender();
    peer.screenSender = sender();
    peer.screenAudioSender = sender();
    const packets = [];
    peer.setControl({ readyState: 'open', packets, send: data => packets.push(data) });
    peer.receive = data => peer.control.onmessage({ data: JSON.stringify({ muted: false, camera, screen, ...data }) });
    peer.receive();
    return peer;
  }
  function visible(value) {
    webview.dispatchEvent(Object.assign(new Event('message'), { data: { type: 'call-visibility', visible: value } }));
  }
  function hidden(value) {
    document.hidden = value;
    document.dispatchEvent(new Event('visibilitychange'));
  }
  async function settle() {
    await run('Promise.all(videoCommits.values())');
    await run('Promise.all([...peers.values()].map(peer => peer.screenAudioChanges))');
    await run('screenUpdate');
  }
  function monitor(revision, enabled) {
    webview.dispatchEvent(Object.assign(new Event('message'), { data: { type: 'voice-monitor', enabled, revision } }));
  }
  return { ...api, add, run, visible, hidden, byId, settle, timeouts, events, monitor };
}

function demand(peer) {
  const { receivingCamera, receivingScreen, watchingScreen } = JSON.parse(peer.publishedMedia);
  assert.ok(peer.publishedMedia.length <= 150);
  return (receivingCamera ? 'C' : '-') + (receivingScreen ? 'S' : '-') + (watchingScreen ? 'A' : '-');
}

test('hidden and covered video sinks detach without stopping forwarding or losing the source', () => {
  const call = fixture(), a = call.add('a'), b = call.add('b');
  const original = a.screenSlot.stream;
  assert.equal(a.screen.srcObject, original);
  assert.equal(b.screen.srcObject ?? null, null);
  a.screen.click();
  assert.equal(a.camera.srcObject, null);
  assert.equal(b.camera.srcObject, null);
  assert.equal(a.screen.srcObject, original);
  call.visible(false);
  assert.equal(a.screen.srcObject, null);
  assert.equal(a.screen.paused, true);
  assert.equal(a.screenSlot.stream, original);
  call.phoneVoice.current = { active: true, video: true, hasScreen: false };
  call.phoneVoice.setVideo(false, true, false, a.id, true);
  assert.equal(call.videoForPhone(), original.getVideoTracks()[0]);
  assert.equal(a.screen.srcObject, null);
  call.visible(true);
  assert.equal(a.screen.srcObject, original);
  a.screen.click();
  assert.equal(a.camera.srcObject, a.cameraSlot.stream);
  assert.equal(b.camera.srcObject, b.cameraSlot.stream);
});

test('camera thumbnail requests affect only one encoder and restore the original size', async () => {
  const call = fixture(), a = call.add('a'), b = call.add('b');
  call.run('phoneCamera = peers.get("b").cameraSlot.stream');
  a.receive({ receivingCamera: true, thumb: 1 });
  b.receive({ receivingCamera: false });
  await call.settle();
  b.receive({ receivingCamera: true });
  await call.settle();
  assert.equal(a.cameraSender.track, b.cameraSender.track);
  assert.equal(a.cameraSender.parameters.encodings[0].scaleResolutionDownBy, 4);
  assert.equal(b.cameraSender.parameters, undefined);
  assert.equal(a.screenSender.parameters, undefined);
  a.receive({ receivingCamera: true });
  await call.settle();
  assert.equal(a.cameraSender.parameters.encodings[0].scaleResolutionDownBy, 1);
  a.smallTile = true;
  call.refreshStage();
  assert.equal(JSON.parse(a.publishedMedia).thumb, 1);
  assert.ok(a.publishedMedia.length <= 150);
});

test('the grid requests every camera but only the selected share, and keeps explicit opt-outs', () => {
  const call = fixture(), a = call.add('a'), b = call.add('b');
  assert.deepEqual([demand(a), demand(b)], ['CS-', 'C--']);
  call.screenChoices.get('b').click();
  assert.deepEqual([demand(a), demand(b)], ['C--', 'CS-']);
  b.screen.click();
  assert.deepEqual([demand(a), demand(b)], ['---', '-SA']);
  assert.equal(b.screenAudio.paused, false);
  call.visible(false);
  assert.deepEqual([demand(a), demand(b)], ['---', '---']);
  assert.equal(b.screenAudio.paused, true);
  assert.equal(call.run('voiceTimer'), undefined);
  call.hidden(true);
  call.visible(true);
  assert.equal(demand(b), '---');
  call.hidden(false);
  assert.deepEqual([demand(a), demand(b)], ['---', '-SA']);
  b.screenSlot.subscription.click();
  assert.deepEqual([demand(a), demand(b)], ['C--', 'C--']);
  assert.equal(b.screenAudio.paused, true);
  call.visible(false);
  call.visible(true);
  assert.equal(demand(b), 'C--');
  b.screenSlot.subscription.click();
  assert.equal(demand(b), 'CS-');
  b.receive({ screen: false });
  assert.equal(demand(a), 'CS-');
  const sent = a.control.packets.length;
  call.refreshStage();
  assert.equal(a.control.packets.length, sent);
});

test('background sound follows only the selected share, keeps legacy fallback and honors explicit stop', () => {
  const call = fixture(), a = call.add('a'), b = call.add('b');
  a.receive({ listen: false });
  call.run('prefs.screenBackground = true; updateScreenMixer()');
  assert.deepEqual([demand(a), demand(b)], ['CSA', 'C--']);
  call.visible(false);
  assert.deepEqual([demand(a), demand(b)], ['--A', '---']);
  assert.equal(JSON.parse(a.publishedMedia).listen, true);
  assert.equal(a.screenAudio.paused, false);
  assert.equal(b.screenAudio.paused, true);
  call.screenChoices.get('b').click();
  assert.deepEqual([demand(a), demand(b)], ['---', '-SA']);
  assert.ok(a.screenAudio.paused && !b.screenAudio.paused);
  b.receive({ listen: false });
  assert.equal(demand(b), '--A');
  call.run('prefs.screenVolume = 0; updateScreenMixer()');
  assert.equal(demand(b), '---');
  assert.ok(b.screenAudio.paused);
  call.run('prefs.screenVolume = 53; updateScreenMixer()');
  assert.equal(demand(b), '--A');
  call.run('phoneMic = peers.get("a").screenAudio.srcObject');
  call.refreshStage();
  assert.equal(demand(b), '---');
  call.run('phoneMic = null');
  call.visible(true);
  b.screenSlot.subscription.click();
  call.hidden(true);
  assert.deepEqual([demand(a), demand(b)], ['---', '---']);
  assert.ok(a.screenAudio.paused && b.screenAudio.paused);
});

test('audio-only subscribers receive no screen frames and cannot resume after stop', async () => {
  const call = fixture(), peer = call.add('a', false, false);
  call.run('localDisplay = peers.get("a").screenSlot.stream; localDisplay.getTracks().push(peers.get("a").screenAudio.srcObject.getAudioTracks()[0])');
  const sound = { receivingScreen: false, watchingScreen: true };
  peer.receive(sound);
  await call.settle();
  assert.equal(peer.screenAudioSender.track, null);
  peer.receive({ ...sound, listen: true });
  await call.settle();
  assert.equal(peer.screenAudioSender.track.id, 'a-screen-audio');
  assert.equal(peer.screenSender.track, null);
  peer.receive({ ...sound, listen: true, watchingScreen: false });
  await call.settle();
  assert.equal(peer.screenAudioSender.track, null);
  call.run('localDisplay = null');
  peer.receive({ ...sound, listen: true });
  await call.settle();
  assert.equal(peer.screenAudioSender.track, null);
});

test('hidden PC requests only the phone viewer choice, even before a track has arrived', () => {
  const call = fixture(), a = call.add('a'), b = call.add('b');
  a.screenSlot.subscription.click();
  call.visible(false);
  call.phoneVoice.current = { active: true, video: true, hasScreen: false };
  const choose = (id, screen) => call.phoneVoice.setVideo(false, true, false, id, screen);
  choose(a.id, true);
  assert.deepEqual([demand(a), demand(b)], ['-SA', '---']);
  assert.equal(a.screenAudio.paused, true);
  assert.equal(a.receivingScreen, false);
  b.cameraSlot.stream = null;
  choose(b.id, false);
  assert.deepEqual([demand(a), demand(b)], ['---', 'C--']);
  assert.equal(call.videoForPhone(), null);
  b.cameraSlot.stream = stream('b-camera');
  assert.equal(call.videoForPhone().id, 'b-camera');
  b.receive({ camera: false });
  assert.deepEqual([demand(a), demand(b)], ['---', '---']);
  choose(null, false);
  assert.equal(call.videoForPhone().id, 'a-screen');
  a.receive({ screen: false });
  b.receive({ screen: false, camera: true });
  assert.deepEqual([demand(a), demand(b)], ['C--', '---']);
  assert.equal(call.videoForPhone().id, 'a-camera');
  call.phoneVoice.setVideo(false, false);
  assert.deepEqual([demand(a), demand(b)], ['---', '---']);
});

test('a late viewer gets the live track and quality controls, hiding stops only that viewer', async () => {
  const call = fixture(), a = call.add('a', false, false), b = call.add('b', false, false);
  const voice = a.audioSender.track;
  const disabled = { receivingCamera: false, receivingScreen: false, watchingScreen: false };
  const watch = { receivingCamera: true, receivingScreen: true, watchingScreen: true };
  a.receive(disabled);
  b.receive(disabled);
  await call.settle();
  call.run('phoneDisplay = peers.get("a").screenSlot.stream; phoneCamera = peers.get("b").cameraSlot.stream');
  call.run('phoneDisplay.getTracks().push(peers.get("a").screenAudio.srcObject.getAudioTracks()[0])');
  call.refreshStage();
  assert.equal(JSON.parse(a.publishedMedia).camera, true);
  assert.equal(JSON.parse(a.publishedMedia).screen, true);
  a.receive(watch);
  b.receive(watch);
  await call.settle();
  assert.equal(a.screenSender.track.id, 'a-screen');
  assert.equal(a.screenAudioSender.track.id, 'a-screen-audio');
  assert.equal(a.cameraSender.track.id, 'b-camera');
  assert.equal(a.screenSender.parameters.encodings[0].scaleResolutionDownBy, 2);
  a.receive(disabled);
  await call.settle();
  assert.equal(a.screenSender.track, null);
  assert.equal(a.cameraSender.track, null);
  assert.equal(a.screenAudioSender.track, null);
  assert.equal(a.audioSender.track, voice);
  assert.equal(b.screenSender.track.id, 'a-screen');
  assert.equal(b.screenAudioSender.track.id, 'a-screen-audio');
  a.receive(); // Peers predating subscriptions can still see video, never unsolicited screen audio.
  await call.settle();
  assert.equal(a.screenSender.track.id, 'a-screen');
  assert.equal(a.cameraSender.track.id, 'b-camera');
  assert.equal(a.screenAudioSender.track, null);
  a.receive({ screen: true, camera: true });
  assert.equal(demand(a), 'CS-');
  call.byId('localScreen').click();
  assert.deepEqual([demand(a), demand(b)], ['---', '---']);
  call.visible(false);
  assert.equal(call.byId('localCamera').srcObject, null);
  assert.equal(call.byId('localScreen').srcObject, null);
  assert.equal(b.screenSender.track.id, 'a-screen');
  call.visible(true);
  assert.equal(call.byId('localCamera').srcObject, null);
  assert.ok(call.byId('localScreen').srcObject);
  call.byId('localScreen').click();
  assert.ok(call.byId('localCamera').srcObject);
  assert.ok(call.byId('localScreen').srcObject);
});

test('a phone audio handoff never mixes in the desktop-only screen', () => {
  const call = fixture(), a = call.add('a'), b = call.add('b');
  a.screen.click();
  assert.equal(demand(a), '-SA');
  call.run('phoneMic = peers.get("b").screenAudio.srcObject');
  call.phoneVoice.current = { active: true, video: true, hasScreen: false };
  call.phoneVoice.setVideo(false, true, false, 'b', true);
  assert.deepEqual([demand(a), demand(b)], ['-S-', '-SA']);
  assert.ok(a.screenAudio.paused && b.screenAudio.paused);
  call.phoneVoice.setVideo(false, true, false, 'b', false);
  assert.deepEqual([demand(a), demand(b)], ['-S-', 'C--']);
  call.phoneVoice.setVideo(false, false);
  assert.deepEqual([demand(a), demand(b)], ['-S-', '---']);
  call.run('phoneMic = null');
  call.refreshStage();
  assert.equal(demand(a), '-SA');
  assert.equal(a.screenAudio.paused, false);
});

test('the assistant only transmits requested screen media after local consent', () => {
  const call = fixture(), a = call.add('a'), b = call.add('b');
  const sent = [];
  call.visible(false);
  call.phoneVoice.current = { active: true, video: true, hasScreen: true, hasScreenAudio: true,
    controlsScreenDemand: true, demandChannel: { readyState: 'open', send: value => sent.push(value) } };
  a.receive({ receivingScreen: false, watchingScreen: true });
  b.receive({ receivingScreen: false });
  call.phoneVoice.setVideo(false, false, true);
  assert.equal(JSON.parse(a.publishedMedia).screen, true);
  assert.deepEqual(sent, ['off']);
  b.receive({ receivingScreen: true });
  a.receive({ receivingScreen: true, watchingScreen: true });
  call.visible(true);
  call.visible(false);
  a.receive({ receivingScreen: false });
  b.receive({ receivingScreen: false });
  call.phoneVoice.setVideo(false, false, false);
  a.receive({ receivingScreen: true, watchingScreen: true });
  assert.deepEqual(sent, ['off', 'video', 'audio-video', 'video', 'off']);
});

test('minimization cancels pending statistics, while an enabled voice overlay keeps its meter', async () => {
  const call = fixture(), peer = call.add('a');
  let reads = 0;
  peer.connection.getStats = async () => { reads++; return new Map(); };
  call.run('prefs.overlay = true');
  call.byId('callQuality').hidden = false;
  call.refreshStage();
  call.hidden(true);
  call.hidden(false);
  assert.equal(reads, 1);
  call.visible(false);
  await call.settle();
  assert.equal(call.timeouts.size, 0);
  assert.ok(call.run('voiceTimer'));
  call.visible(true);
  await call.settle();
  assert.equal(reads, 2);
  assert.equal(call.timeouts.size, 1);
  call.visible(false);
  assert.equal(call.timeouts.size, 0);
});

test('a live phone sheet samples speech independently of the overlay and releases the hidden meter', () => {
  const call = fixture(), a = call.add('a'), b = call.add('b');
  const reports = () => call.events.filter(event => event.type === 'voice-activity');
  a.meter.getFloatTimeDomainData = samples => samples.fill(.1);
  b.meter.getFloatTimeDomainData = samples => samples.fill(.05);
  b.receive({ muted: true });
  call.run('sampleVoice()');
  assert.equal(reports().length, 0);
  call.visible(false);
  call.hidden(true);
  assert.equal(call.run('voiceTimer'), undefined);
  call.monitor(1, true);
  assert.ok(call.run('voiceTimer'));
  call.run('sampleVoice(); sampleVoice()');
  assert.equal(reports().length, 1);
  assert.equal(reports()[0].peer, 'a');
  assert.equal(reports()[0].generation, a.generation);
  assert.equal(reports()[0].revision, 1);
  assert.ok(!('peers' in reports()[0]) && !('level' in reports()[0]));
  a.receive({ muted: true });
  call.run('sampleVoice()');
  assert.equal(reports().at(-1).peer, null);
  b.receive({ muted: false });
  call.run('sampleVoice()');
  assert.equal(reports().at(-1).peer, 'b');
  b.recovering = true;
  call.run('sampleVoice()');
  assert.equal(reports().at(-1).peer, null);
  call.monitor(2, true);
  call.monitor(1, false);
  assert.ok(call.run('voiceTimer'));
  call.run('sampleVoice()');
  assert.equal(reports().at(-1).revision, 2);
  call.monitor(2, false);
  assert.equal(call.run('voiceTimer'), undefined);
  assert.ok(!call.events.some(event => event.type === 'overlay'));
  const count = reports().length;
  call.hidden(false);
  call.visible(true);
  a.receive({ muted: false });
  call.run('sampleVoice()');
  assert.equal(reports().length, count);
});

test('the phone cannot suppress a requested desktop overlay or expose a muted local speaker', () => {
  const call = fixture(), a = call.add('a');
  a.receive({ muted: true });
  call.visible(false);
  call.run('prefs.overlay = true; microphone = peers.get("a").screenAudio.srcObject; ' +
    'micMeter = {getFloatTimeDomainData: data => data.fill(.1)}');
  call.monitor(4, true);
  call.run('sampleVoice()');
  const latest = () => call.events.filter(e => e.type === 'voice-activity').at(-1);
  assert.equal(latest().peer, null);
  assert.equal(latest().localSpeaking, true);
  call.run('localTrack().enabled = false; sampleVoice()');
  assert.equal(latest().localSpeaking, false);
  call.monitor(4, false);
  assert.ok(call.run('voiceTimer'));
  assert.ok(call.events.some(e => e.type === 'overlay' && e.show));
});
