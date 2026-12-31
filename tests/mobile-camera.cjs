const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const test = require('node:test');

for (const [file, command] of [['lan-call.js', 'useCamera'], ['orbit-voice.js', 'cameraOrbitVoice']]) {
  test(file + ' captures only the selected facing, releases on stop and drops late camera grants', async () => {
    const captures = [];
    const self = { style: {}, play: async () => {}, toggleAttribute() {}, removeAttribute() {} };
    let grant;
    const context = vm.createContext({
      window: { OrbitPhoneVoice: { send() {} }, OrbitLanCall: { send() {} } },
      document: { hidden: false, body: { dataset: {}, toggleAttribute() {} },
        getElementById: () => self, addEventListener() {} },
      CallProjection: class { update() {} },
      navigator: { mediaDevices: { getUserMedia: options => {
        captures.push(options);
        return new Promise(resolve => { grant = resolve; });
      } } }
    });
    const run = script => vm.runInContext(script, context);
    if (command === 'useCamera') run(readFileSync(path.join(__dirname, '../Assets/LocalCall/call-output.js'), 'utf8'));
    run(readFileSync(path.join(__dirname, '../mobile/android/assets', file), 'utf8'));
    if (command === 'useCamera') run('viewing(true, null)');
    if (command === 'cameraOrbitVoice') run('cameraSender = { replaceTrack: async () => {} }');
    assert.equal(captures.length, 0);
    for (const rear of [true, false]) {
      let stopped = 0;
      const track = { stop() { stopped++; }, addEventListener() {} };
      const stream = { getTracks: () => [track], getVideoTracks: () => [track] };
      const starting = run(command + '(true,' + rear + ')');
      assert.equal(captures.at(-1).video.facingMode.exact, rear ? 'environment' : 'user');
      assert.equal(captures.at(-1).audio, false);
      grant(stream);
      await starting;
      assert.equal(self.srcObject, stream);
      assert.equal(self.style.transform, rear ? 'none' : '');
      await run(command + '(false)');
      assert.equal(stopped, 1);
      const late = run(command + '(true,' + rear + ')');
      await run(command + '(false)');
      grant(stream);
      await late;
      assert.equal(stopped, 2);
      assert.equal(self.srcObject, null);
    }
  });
}
