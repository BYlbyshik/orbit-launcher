const test = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const source = readFileSync(join(__dirname, '../Transport/core/call.js'), 'utf8');

function client(supported) {
  const events = [], nodes = new Map();
  const element = key => {
    if (!nodes.has(key)) nodes.set(key, { dataset: {}, pause() {}, setAttribute() {} });
    return nodes.get(key);
  };
  const root = { dataset: {}, querySelector: element };
  const window = {
    addEventListener() {}, isSecureContext: true, crypto: { getRandomValues: data => data.fill(7) },
    RTCPeerConnection: supported ? class {} : undefined, orbitSignal: event => events.push(event)
  };
  vm.runInNewContext(source, {
    window, document: { getElementById: () => root }, navigator: { mediaDevices: { getUserMedia() { throw Error('capture'); } } },
    orbitScreen: { draw() {}, retire() {} }, orbitPhone: null, TextEncoder,
    setTimeout() { return 1; }, clearTimeout() {}, clearInterval() {}
  });
  const call = window.OrbitCall;
  call.update({ online: true, ready: true, verified: true, session: 'fixture' });
  return { events, call, element, root };
}

test('an unavailable WebRTC stack is reported separately from a user declining', () => {
  const a = client(true), b = client(false);
  a.element('#callAudio').onclick();
  b.call.receive(a.events[0]);
  assert.equal(b.events.length, 1);
  assert.equal(b.events[0].type, 'end');
  assert.equal(b.events[0].reason, 'unsupported');
  a.call.receive(b.events[0]);
  assert.match(a.element('#callStatus').textContent, /WebRTC/);
  assert.equal(a.root.dataset.state, 'idle');
});

test('a supported recipient keeps ringing until an explicit decline', () => {
  const a = client(true), b = client(true);
  a.element('#callVideo').onclick();
  b.call.receive(a.events[0]);
  b.call.receive(a.events[0]);
  assert.equal(b.root.dataset.state, 'ringing');
  assert.equal(b.events.length, 0);
  b.element('#callDecline').onclick();
  assert.equal(b.events[0].type, 'decline');
  a.call.receive(b.events[0]);
  assert.match(a.element('#callStatus').textContent, /отклонил/);
});
