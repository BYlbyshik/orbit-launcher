const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const source = readFileSync(path.join(__dirname, '../Assets/LocalCall/voice-test.js'), 'utf8');
const script = new vm.Script(source + '\nVoiceTest', { filename: 'voice-test.js' });

function deferred() {
  let resolve;
  const promise = new Promise(complete => { resolve = complete; });
  return { promise, resolve };
}

function stream() {
  const track = Object.assign(new EventTarget(), {
    readyState: 'live', stop() { this.readyState = 'ended'; }
  });
  return { track, getTracks: () => [track] };
}

function setup() {
  const messages = [], contexts = [], elements = new Map(), applied = [];
  const capture = deferred();
  let requested = 0, now = 0;
  const preferences = { input: '', output: '', noise: '1', echo: true, gain: 100 };
  const document = Object.assign(new EventTarget(), { hidden: false });
  const byId = id => {
    if (!elements.has(id)) elements.set(id, Object.assign(new EventTarget(), {
      hidden: true, muted: true, paused: true, value: 0,
      setAttribute() {},
      pause() { this.paused = true; },
      async play() { this.paused = false; },
      async setSinkId(output) { if (output === 'missing') throw new Error('test output unavailable'); }
    }));
    return elements.get(id);
  };
  const makeNode = () => ({ connect() {} });
  class AudioContext {
    constructor() { contexts.push(this); }
    async resume() {}
    async close() { this.closed = true; }
    createMediaStreamSource() { return makeNode(); }
    createAnalyser() { return makeNode(); }
    createMediaStreamDestination() { return { stream: stream() }; }
  }
  const VoiceTest = script.runInNewContext({
    byId, document, AudioContext, disposed: false,
    performance: { now: () => now },
    setTimeout: () => 1, clearTimeout() {}, setInterval: () => 1, clearInterval() {},
    send(type, data) { messages.push({ type, ...data }); },
    navigator: { mediaDevices: { getUserMedia() { requested++; return capture.promise; } } },
    liveTrack: media => media.track,
    stop: media => media?.track.stop(),
    microphoneConstraints: values => values,
    browserNoise: (values, filter) => values.noise !== '0' && !(values.noise === '3' && filter?.orbitDenoise),
    async createVoiceFilter() { return makeNode(); },
    applyVoiceFilter(filter, values) { if (filter) applied.push(values.gain); },
    measure(analyser, samples) { samples.fill(analyser.peak || 0); return analyser.rms; },
    async refreshDevices() {}
  });
  return { voice: new VoiceTest(() => preferences), byId, capture, messages, contexts, applied,
    requested: () => requested, setTime: value => { now = value; }, values: preferences, document };
}

async function open(fixture) {
  const { voice, capture } = fixture;
  const input = stream();
  const start = voice.start();
  voice.receivePermission({ request: voice.session.request, allowed: true });
  capture.resolve(input);
  await start;
  await voice.outputChange;
  return input;
}

test('capture requires the matching permit and monitoring starts muted', async () => {
  const fixture = setup();
  const { voice, byId, messages, requested } = fixture;
  byId('voiceTestToggle').dispatchEvent(new Event('click'));
  assert.equal(voice.session, undefined);
  const start = voice.start();
  const id = voice.session.request;
  voice.receivePermission({ request: id + 1, allowed: true });
  await Promise.resolve();
  assert.equal(requested(), 0);
  voice.receivePermission({ request: id, allowed: true });
  const input = stream();
  fixture.capture.resolve(input);
  await start;
  await voice.outputChange;
  const output = voice.session.destination.stream;
  assert.equal(requested(), 1);
  assert.equal(voice.audio.muted, true);
  assert.equal(voice.audio.paused, true);
  voice.toggleMonitor();
  assert.equal(voice.audio.paused, false);
  fixture.document.hidden = true;
  fixture.document.dispatchEvent(new Event('visibilitychange'));
  assert.equal(input.track.readyState, 'ended');
  assert.equal(output.track.readyState, 'ended');
  assert.equal(voice.audio.srcObject, null);
  assert.equal(voice.audio.muted, true);
  assert.equal(fixture.contexts[0].closed, true);
  assert.equal(messages.at(-1).type, 'voice-test-stop');
});

test('a late permission or late stream does not restart a stopped test', async () => {
  const pending = setup();
  const awaitingPermit = pending.voice.start();
  const id = pending.voice.session.request;
  pending.voice.stop();
  pending.voice.receivePermission({ request: id, allowed: true });
  await awaitingPermit;
  assert.equal(pending.requested(), 0);

  const { voice, capture, requested } = setup();
  const awaitingStream = voice.start();
  voice.receivePermission({ request: voice.session.request, allowed: true });
  await Promise.resolve();
  assert.equal(requested(), 1);
  voice.stop();
  const late = stream();
  capture.resolve(late);
  await awaitingStream;
  assert.equal(late.track.readyState, 'ended');
  assert.equal(voice.audio.srcObject, null);
});

test('changing the capture waits for the earlier request to finish', async () => {
  const { voice, capture, messages, requested } = setup();
  const first = voice.start();
  voice.receivePermission({ request: voice.session.request, allowed: true });
  await Promise.resolve();
  assert.equal(requested(), 1);

  const second = voice.start();
  const replacementId = voice.session.request;
  assert.equal(messages.at(-1).type, 'voice-test-stop');
  const discarded = stream();
  capture.resolve(discarded);
  await first;
  await Promise.resolve();
  assert.equal(discarded.track.readyState, 'ended');
  assert.equal(messages.at(-1).request, replacementId);
  assert.equal(messages.at(-1).type, 'voice-test-start');
  voice.stop();
  await second;
  assert.equal(requested(), 1);
});

test('meters are independent, filter changes are live, and unavailable speakers stay muted', async () => {
  const fixture = setup();
  const { voice, byId, applied, requested, values, setTime } = fixture;
  await open(fixture);
  values.gain = 0;
  voice.updateFilter();
  assert.deepEqual(applied, [100, 0]);
  assert.equal(requested(), 1);
  voice.sample(voice.session, { rms: .22, peak: 1 }, { rms: 0 });
  assert(byId('voiceTestInput').value > 0);
  assert.equal(byId('voiceTestOutput').value, 0);
  assert.equal(byId('voiceTestClip').hidden, false);
  setTime(720);
  voice.sample(voice.session, { rms: .15 }, { rms: 0 });
  assert.equal(byId('voiceTestClip').hidden, true);
  values.output = 'missing';
  voice.selectOutput();
  await voice.outputChange;
  voice.toggleMonitor();
  assert.equal(voice.audio.muted, true);
  assert.equal(voice.listen.disabled, true);
  assert.equal(byId('voiceTestOutputStatus').hidden, false);
  voice.stop();
});
