// node tests/direct-photo.cjs — exercise the Android staging boundary without files or a camera.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../mobile/android/assets/direct-photo.js'), 'utf8');
const listeners = {};
const listen = (name, action) => { listeners[name] = action; };
const window = { addEventListener: listen };
const elements = { ofChoose: { hidden: false, disabled: false }, ofSend: { hidden: true } };
const document = { getElementById: name => elements[name], addEventListener: listen, hidden: false };
let sameSession = true;
const selected = [];
const input = elements.ofInput = {
  type: 'file',
  dispatchEvent(event) {
    assert.equal(event.type, 'change');
    assert.equal(event.bubbles, true);
    if (!sameSession) return;
    selected.push(this.files[0]);
    elements.ofSend.hidden = false;
    elements.ofChoose.hidden = true;
  }
};
class DataTransfer {
  constructor() { this.files = []; this.items = { add: file => this.files.push(file) }; }
}
class File {
  constructor([data], name, {type}) { this.body = Buffer.from(data); this.name = name; this.type = type; }
}
vm.runInNewContext(source, { window, document, DataTransfer, File, Event, atob });
const bridge = window.OrbitDirectPhoto;
const bytes = Buffer.from([255, 216, 1, 2, 0, 3, 255, 217]);
const blob = bytes.toString('base64');
const stage = id => {
  assert.ok(bridge.begin(id, bytes.length));
  assert.ok(bridge.append(id, 0, blob));
};

for (const size of [0, -1, 0.1, 16 * 1024 * 1024 + 1]) assert.equal(bridge.begin(1, size), false);
assert.ok(bridge.begin(1, 16 * 1024 * 1024));
bridge.cancel(1);
elements.ofChoose.disabled = true;
assert.equal(bridge.begin(1, bytes.length), false);
elements.ofChoose.disabled = false;
stage(2);
bridge.cancel(2);
assert.equal(bridge.finish(2), false);
stage(3);
listeners.pagehide();
assert.equal(bridge.finish(3), false);
stage(4);
document.hidden = true;
listeners.visibilitychange();
document.hidden = false;
assert.equal(bridge.finish(4), false);
stage(5);
elements.ofChoose.hidden = true;
assert.equal(bridge.finish(5), false);
elements.ofChoose.hidden = false;
stage(6);
elements.ofInput = {type: 'file'};
assert.equal(bridge.finish(6), false);
elements.ofInput = input;
stage(7);
sameSession = false;
assert.equal(bridge.finish(7), false);
sameSession = true;
assert.ok(bridge.begin(8, bytes.length));
assert.equal(bridge.append(8, 1, blob), false);
assert.equal(bridge.append(8, 0, 'a'.repeat(65537)), false);
assert.equal(bridge.finish(8), false);
assert.equal(selected.length, 0);
stage(9);
assert.ok(bridge.begin(10, bytes.length));
bridge.cancel(9);
assert.equal(bridge.append(9, 0, blob), false);
assert.ok(bridge.append(10, 0, bytes.subarray(0, 3).toString('base64')));
assert.ok(bridge.append(10, 3, bytes.subarray(3).toString('base64')));
assert.equal(selected.length, 0);
assert.ok(bridge.finish(10));
assert.equal(bridge.finish(10), false);
assert.equal(selected.length, 1);
assert.deepEqual(selected[0].body, bytes);
assert.equal(selected[0].type, 'image/jpeg');
assert.equal(selected[0].name, 'Orbit-photo.jpg');
console.log('Android photo staging passed: limits, busy, cancellation, hidden UI, changed peer, exact single selection.');

const native = [];
window.OrbitExport = {
  bulkChoose: session => native.push(['choose', session]),
  bulkAccept: (session, id) => native.push(['accept', session, id])
};
const action = { id: 'bulkChoose', dataset: {session: 'session', id: '', name: '../untrusted'} };
const click = isTrusted => listeners.click({isTrusted, target: {closest: () => action}});
click(false);
document.hidden = true;
click(true);
document.hidden = false;
action.disabled = true;
click(true);
action.disabled = false;
click(true);
action.id = 'bulkAccept';
click(true);
action.dataset.id = '../bad-name';
click(true);
action.dataset.id = 'a'.repeat(32);
action.hidden = true;
click(true);
action.hidden = false;
click(true);
assert.deepEqual(native, [['choose', 'session'], ['accept', 'session', 'a'.repeat(32)]]);
console.log('Android bulk picker passed: trusted buttons only, no filename or path forwarded.');
