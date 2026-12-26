const test = require('node:test');
const assert = require('node:assert/strict');
const { getEventListeners } = require('node:events');
const { gatherVoiceIce } = require('../Assets/LocalCall/voice-ice.js');

const route = 'a=candidate:4 1 UDP 2122252543 rtc.local 52418 typ host generation 1\r\n';
function peer(sdp = '') {
  return Object.assign(new EventTarget(), { localDescription: { sdp }, iceGatheringState: 'complete' });
}

function detached(pc) {
  for (const kind of ['icegatheringstatechange', 'icecandidate']) {
    assert.equal(getEventListeners(pc, kind).length, 0);
  }
}

test('ICE restart waits for the current description when complete is stale', async () => {
  const pc = peer('v=0\r\n');
  let done = false;
  const wait = gatherVoiceIce(pc).then(() => { done = true; });
  await Promise.resolve();
  assert.equal(done, false);
  pc.iceGatheringState = 'gathering';
  pc.dispatchEvent(new Event('icegatheringstatechange'));
  pc.localDescription.sdp += route;
  pc.dispatchEvent(new Event('icecandidate'));
  await Promise.resolve();
  assert.equal(done, false);
  pc.iceGatheringState = 'complete';
  pc.dispatchEvent(new Event('icegatheringstatechange'));
  await wait;
  assert.equal(done, true);
  detached(pc);
});

test('a late UDP host candidate can finish gathering without a second state change', async () => {
  const pc = peer();
  const wait = gatherVoiceIce(pc);
  pc.localDescription.sdp = route;
  pc.dispatchEvent(new Event('icecandidate'));
  await wait;
  detached(pc);
  await gatherVoiceIce(pc);
  detached(pc);
});

test('deadline accepts partial local results and rejects a description with no usable host route', async () => {
  const pc = peer(route.replace('UDP', 'tcp') + route.replace('host', 'relay'));
  await assert.rejects(gatherVoiceIce(pc, 5), /No local voice route/);
  detached(pc);
  pc.localDescription.sdp = route;
  pc.iceGatheringState = 'gathering';
  await gatherVoiceIce(pc, 5);
  detached(pc);
});
