const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

function load(file, context, result = '') {
  return vm.runInNewContext(readFileSync(path.join(__dirname, '../Assets/LocalCall', file), 'utf8') + '\n' + result, context);
}

function worklet(transmitting = false) {
  const events = [];
  let Processor;
  let frame = 0, milliseconds = 10000;
  load('voice-filter.js', {
    sampleRate: 48000,
    get currentFrame() { return frame; },
    Date: { now: () => milliseconds },
    AudioWorkletProcessor: class {
      constructor() { this.port = { postMessage: message => events.push(message) }; }
    },
    registerProcessor: (_, type) => { Processor = type; }
  });
  const filter = new Processor({ processorOptions: { transmitting } });
  const send = (type, request, until) => filter.port.onmessage({ data: { type, request, until } });
  function render(level, options = {}, blocks = 1) {
    const input = new Float32Array(128).fill(level);
    const output = new Float32Array(128);
    const parameters = Object.fromEntries(Object.entries({ pitch: 0, wet: 1, gain: 1, gate: 0, threshold: .0126, ...options })
      .map(([name, value]) => [name, [value]]));
    for (let block = 0; block < blocks; block++) {
      filter.process([[input]], [[output]], parameters);
      frame += output.length;
    }
    return output;
  }
  return { send, render, events, time: value => { milliseconds = value; } };
}

test('releasing push-to-talk invalidates an outstanding worklet reply', () => {
  const VoiceTransmission = load('voice-transmission.js', {}, 'VoiceTransmission');
  const sent = [];
  const port = { postMessage: message => sent.push(message) };
  let opens = 0;
  const control = new VoiceTransmission(port, () => opens++);
  const input = { enabled: true, readyState: 'live' };
  const output = { enabled: true, readyState: 'live' };
  assert.equal(control.update(input, output, true), false);
  assert.equal(input.enabled, false);
  assert.equal(output.enabled, false);
  const old = sent.at(-1).request;
  control.update(input, output, false);
  port.onmessage({ data: { type: 'voice-ready', request: old } });
  assert.equal(opens, 0);
  assert.equal(output.enabled, false);

  control.update(input, output, true);
  port.onmessage({ data: { type: 'voice-ready', request: sent.at(-1).request } });
  assert.equal(opens, 1);
  assert.equal(input.enabled, true);
  assert.equal(output.enabled, true);
  const next = { enabled: true, readyState: 'live' };
  control.update(next, output, true);
  assert.equal(input.enabled, false);
  assert.equal(next.enabled, false);
  assert.equal(output.enabled, false);
});

test('a fresh transmission starts without samples from the muted interval or the previous burst', () => {
  const { send, render, events } = worklet();
  send('prepare-voice', 1);
  assert.equal(events.length, 0);
  assert.ok(render(.25, { pitch: -6 }).every(sample => sample === 0));
  assert.equal(events.at(-1).request, 1);
  send('start-voice', 1);
  assert.ok(render(.25, { pitch: -6 }, 32).some(sample => sample > .1));

  send('prepare-voice', 2);
  assert.ok(render(-.5, { pitch: -6 }, 30).every(sample => sample === 0));
  send('start-voice', 1);
  assert.ok(render(-.5, { pitch: -6 }).every(sample => sample === 0));
  send('start-voice', 2);
  assert.ok(render(0, { pitch: -6 }, 24).every(sample => sample === 0));
});

test('push-to-talk renews while held and silences audio if no fresh key state arrives', () => {
  const { send, render, events, time } = worklet();
  send('prepare-voice', 1);
  render(0);
  send('start-voice', 1, 10400);
  assert.ok(render(.25, {}, 4).some(value => value > .12));
  time(10200);
  send('renew-voice', 1, 10600);
  time(10420);
  assert.ok(render(.25, {}, 4).some(value => value > .12));
  time(10601);
  assert.ok(render(.25).every(value => value === 0));
  assert.equal(events.at(-1).type, 'voice-expired');
  send('renew-voice', 1, 11000);
  assert.ok(render(.25).every(value => value === 0));
});

test('push-to-talk expires by rendered frames even if the wall clock goes backwards', () => {
  const { send, render, events, time } = worklet();
  send('prepare-voice', 1);
  render(0);
  send('start-voice', 1, 10400);
  assert.ok(render(.25, {}, 4).some(value => value > .12));
  time(9700);
  assert.ok(render(.25, {}, 151).every(value => value === 0));
  assert.equal(events.at(-1).type, 'voice-expired');
});

test('expired permission and missing processing both keep the raw microphone off', () => {
  let now = 10000;
  const VoiceTransmission = load('voice-transmission.js', { Date: { now: () => now } }, 'VoiceTransmission');
  const input = { enabled: true, readyState: 'live' };
  const output = { enabled: true, readyState: 'live' };
  const raw = new VoiceTransmission(null, () => {});
  assert.equal(raw.update(input, output, true, 10400), false);
  assert.equal(input.enabled, false);
  assert.equal(output.enabled, false);
  assert.equal(raw.update(input, output, true), true);

  const sent = [];
  const changed = [];
  const port = { postMessage: message => sent.push(message) };
  const guarded = new VoiceTransmission(port, open => changed.push(open));
  guarded.update(input, output, true, 10400);
  const old = sent.at(-1).request;
  now = 10401;
  port.onmessage({ data: { type: 'voice-ready', request: old } });
  assert.equal(input.enabled, false);
  assert.deepEqual(changed, [false]);

  guarded.update(input, output, true, 10800);
  const next = sent.at(-1).request;
  port.onmessage({ data: { type: 'voice-ready', request: next } });
  assert.equal(input.enabled, true);
  guarded.renew(10900);
  assert.equal(sent.at(-1).type, 'renew-voice');
  assert.equal(sent.at(-1).until, 10900);
  port.onmessage({ data: { type: 'voice-expired', request: next } });
  assert.equal(input.enabled, false);
  assert.equal(output.enabled, false);
  assert.deepEqual(changed, [false, true, false]);
});

test('the strong noise gate holds through short pauses and follows its configured threshold', () => {
  const { render } = worklet(true);
  const gate = { gate: 1, threshold: .02 };
  assert.ok(render(.009, gate, 70).every(sample => sample < .002));
  assert.ok(render(.06, gate, 8).some(sample => sample > .055));
  assert.ok(render(.009, gate, 18).some(sample => sample > .008));
  assert.ok(render(.009, gate, 90).every(sample => sample < .002));
  assert.ok(render(.009, { gate: 1, threshold: .004 }, 8).some(sample => sample > .008));
});
