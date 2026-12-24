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
