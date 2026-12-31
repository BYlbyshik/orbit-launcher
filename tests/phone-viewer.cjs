const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

function fixture() {
  const mutedPlayer = () => ({ play: async () => {}, pause() {}, remove() {} });
  const CallPhoneVoice = vm.runInNewContext(
    readFileSync(path.join(__dirname, '../Assets/LocalCall/call-phone-voice.js'), 'utf8') + '\nCallPhoneVoice;',
    { document: { createElement: mutedPlayer, body: { append() {} } }, screenAudioLevel: .2 });
  const members = ['first', 'second'].map(id => {
    const screen = { id: id + '-screen' }, audio = { id, readyState: 'live', muted: false };
    return { id, connected: true, remote: { screen: true, camera: true },
      screenSlot: { stream: { getVideoTracks: () => [screen] } },
      screenAudio: { srcObject: { getAudioTracks: () => [audio] } }, camera: { id: id + '-camera' } };
  });
  const find = id => members.find(m => m.id === (id ?? 'first'));
  const reports = [];
  const phone = new CallPhoneVoice((kind, data) => reports.push([kind, data]),
    () => members.values(), () => {}, () => {}, (id, showScreen) => {
      const m = find(id);
      if (!m?.connected || m.recovering) return null;
      return !id || showScreen ? m.remote.screen ? m.screenSlot.stream.getVideoTracks()[0] : null : m.camera;
    }, () => {}, find);
  const node = () => ({ gain: { setTargetAtTime() {} }, connect: next => next, disconnect() {} });
  const commits = [];
  phone.current = { active: true, viewing: false, video: true, returnPending: Promise.resolve(), id: 'current',
    context: { createGain: node, createMediaStreamSource: node },
    returnSender: { replaceTrack: async track => commits.push(track?.id ?? null), getParameters: () => ({}) } };
  return { phone, reports, commits, members };
}

test('a pinned camera never includes sound from the screen selected on Windows', async () => {
  const { phone, members, commits } = fixture();
  phone.setVideo(false, true, false, 'second', true);
  await phone.current.returnPending;
  assert.equal(phone.screenViewer, members[1]);
  assert.equal(phone.current.demoStream, members[1].screenAudio.srcObject);
  phone.setVideo(true, true, false, 'second', false);
  await phone.current.returnPending;
  assert.equal(phone.screenViewer, null);
  assert.equal(phone.current.demoStream, null);
  phone.disableCamera();
  assert.equal(phone.current.viewPeer, 'second');
  assert.equal(phone.screenViewer, null);
  phone.setVideo(false, false);
  await phone.current.returnPending;
  assert.deepEqual(commits, ['second-screen', 'second-camera', null]);
});

test('legacy viewing follows the PC, but explicit source loss never falls through to another person', async () => {
  const { phone, members, commits, reports } = fixture();
  phone.setVideo(false, true);
  await phone.current.returnPending;
  assert.equal(phone.screenViewer, members[0]);
  phone.setVideo(false, true, false, 'second', true);
  await phone.current.returnPending;
  members[1].recovering = true;
  phone.syncVideo();
  phone.syncVideo();
  await phone.current.returnPending;
  assert.equal(phone.current.demoStream, null);
  assert.deepEqual(commits, ['first-screen', 'second-screen', null]);
  assert.equal(reports.length, 2);
  assert.equal(reports[1][1].peers.length, 1);
});

test('rapid choices followed by hiding do not commit an older queued video', async () => {
  const { phone, commits } = fixture();
  phone.setVideo(false, true, false, 'second', true);
  phone.setVideo(false, true, false, 'first', false);
  phone.setVideo(false, false);
  await phone.current.returnPending;
  assert.deepEqual(commits, [null]);
  assert.equal(phone.current.demoStream, null);
});

test('the mobile viewer ignores buffered frames during a switch and cancels pending reveals on close', () => {
  let visible = false, callback;
  const track = { readyState: 'live', muted: false };
  const video = {
    srcObject: { getVideoTracks: () => [track] },
    removeAttribute() { visible = false; },
    toggleAttribute(_, active) { visible = active; },
    requestVideoFrameCallback(next) { callback = next; return 0; },
    cancelVideoFrameCallback(id) { assert.equal(id, 0); callback = undefined; }
  };
  const watch = vm.runInNewContext(
    readFileSync(path.join(__dirname, '../mobile/android/assets/orbit-voice.js'), 'utf8') + '\nwatchOrbitVideo;',
    { document: { getElementById: () => video }, performance: { now: () => 200 },
      window: { OrbitPhoneVoice: { send() {} } }, CallProjection: class {} });
  watch(true);
  callback(201, { receiveTime: 180 });
  assert.equal(visible, false);
  callback(202, { receiveTime: 201 });
  assert.equal(visible, true);
  watch(false);
  assert.equal(visible, false);
  watch(true);
  watch(false);
  assert.equal(callback, undefined);
  track.muted = true;
  watch(true);
  assert.equal(visible, false);
  assert.equal(callback, undefined);
});

test('a brief interruption recovers, but repeated ICE attempts cannot extend the phone audio deadline', async () => {
  const events = [], timers = new Map();
  const track = { enabled: true, addEventListener() {} };
  let connection, serial = 0;
  const start = vm.runInNewContext(
    readFileSync(path.join(__dirname, '../mobile/android/assets/orbit-voice.js'), 'utf8') + '\nstartOrbitVoice;',
    {
      document: { getElementById() {} }, CallProjection: class {},
      navigator: { mediaDevices: { getUserMedia: async () => ({ getAudioTracks: () => [track] }) } },
      window: { OrbitPhoneVoice: { send(kind) { events.push(kind); } } },
      RTCPeerConnection: class {
        constructor() { connection = this; }
        addTransceiver() {}
        createOffer() { return { sdp: 'fixture' }; }
        setLocalDescription(offer) { this.localDescription = offer; }
      },
      gatherVoiceIce() {},
      setTimeout(next, ms) { assert.equal(ms, 4300); timers.set(++serial, next); return serial; },
      clearTimeout(id) { timers.delete(id); }
    });
  await start(false, false, false, false);
  const state = value => { connection.connectionState = value; connection.onconnectionstatechange(); };
  state('connected');
  state('disconnected');
  state('connecting');
  state('connected');
  assert.equal(timers.size, 0);
  assert.equal(track.enabled, false);
  assert.deepEqual(events, ['ready', 'offer', 'connected', 'interrupted', 'connected']);
  state('disconnected');
  const deadline = serial;
  state('connecting');
  state('disconnected');
  state('connecting');
  assert.deepEqual([...timers.keys()], [deadline]);
  timers.get(deadline)();
  assert.deepEqual(events.slice(-2), ['interrupted', 'failed']);
});
