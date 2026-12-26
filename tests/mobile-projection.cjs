'use strict';
// node tests/mobile-projection.cjs
// No capture APIs, timers, audio devices or network. A held request models a static screen.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../mobile/android/assets/call-projection.js'), 'utf8');
const settle = () => new Promise(resolve => setImmediate(resolve));
function fixture() {
  const timers = new Map(), pending = { audio: [], frame: [] };
  const state = { now: 0, failed: 0, rendered: 0, ended: 0, timers, pending };
  const canvas = {
    getContext: () => ({ drawImage() {} }),
    captureStream: () => ({ getVideoTracks: () => [{
      stop() { state.ended++; }, requestFrame() { state.rendered++; }
    }] })
  };
  const CallProjection = vm.runInNewContext(source + '\nCallProjection;', {
    document: { createElement: () => canvas }, performance: { now: () => state.now },
    createImageBitmap: async item => ({ ...item, close() {} }), AbortController,
    setTimeout(fn) { timers.set(fn, fn); return fn; }, clearTimeout: id => timers.delete(id),
    fetch(url) {
      const match = /^\/projection\/(audio|frame)\?after=(\d+)$/.exec(url);
      assert(match, 'unexpected endpoint');
      return new Promise((resolve, reject) => pending[match[1]].push({ resolve, reject, after: match[2] }));
    }
  });
  const control = new CallProjection(track => { state.track = track; }, () => { state.failed++; });
  async function frame(index = null, waiting = false) {
    const next = pending.frame.shift();
    next.resolve({
      status: index === null ? 204 : 200, ok: true, blob: async () => ({ width: 720, height: 1280 }),
      headers: { get: key => key === 'X-Orbit-Waiting' ? (waiting ? '1' : null) : String(index) }
    });
    await settle();
  }
  return { control, state, frame };
}

(async () => {
  {
    const { control, state, frame } = fixture();
    control.update(true);
    await frame(7);
    assert.equal(state.rendered, 1);
    state.now = 70000;
    await frame(); // No change on screen. Previous frame still valid.
    assert.equal(state.failed, 0);
    assert.equal(state.pending.frame[0].after, '7');
    assert.equal(state.rendered, 2, 'late viewers must receive a static screen');
    await frame(null, true); // A resize invalidates that image.
    state.now += 2800;
    await frame(null, true);
    assert.equal(state.rendered, 2, 'never republish the old orientation during a resize');
    await frame(8);
    assert.equal(state.rendered, 3);
    assert.equal(state.pending.frame[0].after, '8');
    state.now += 20000;
    await frame();
    assert.equal(state.failed, 0);
    await frame(null, true);
    state.now += 6600;
    await frame(null, true);
    assert.equal(state.failed, 1, 'a dead replacement surface must not display the old frame forever');
    assert.equal(state.ended, 1);
    assert.equal(state.track, null);
  }
  {
    const { control, state, frame } = fixture();
    control.update(true, true);
    await frame(1);
    state.pending.audio.shift().reject(new Error('interrupted WebView response'));
    await settle();
    assert.equal(state.timers.size, 1);
    const stale = [...state.timers.values()][0];
    control.update(true, false);
    assert.equal(state.timers.size, 0);
    control.update(true, true);
    stale();
    assert.equal(state.pending.audio.length, 1, 'stale audio retry after reopening');
    state.pending.audio.shift().reject(new Error('second interruption'));
    await settle();
    const [retry] = state.timers.values();
    state.timers.delete(retry);
    retry();
    assert.equal(state.pending.audio.length, 1);
    state.pending.audio.shift().resolve({ status: 503, ok: false });
    await settle();
    control.update(true, true);
    assert.equal(state.timers.size, 0);
    assert.equal(state.pending.audio.length, 0, 'terminal failure is not retried on every stage paint');
    await frame(2);
    assert.equal(state.rendered, 2);
    assert.equal(state.failed, 0);
    control.update(false);
  }
  console.log('Mobile projection: static, recovered and failed rotation, stale audio retries and silent video passed.');
})().catch(error => { console.error(error); process.exitCode = 1; });
