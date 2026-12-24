const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const scope = vm.createContext({});
for (const file of ['call-screen.js', 'call-quality.js']) {
  vm.runInContext(readFileSync(path.join(__dirname, '../Assets/LocalCall', file), 'utf8'), scope);
}
const { screenProfile, applyScreenCapture, configureScreenSender, screenCaptureCaption, screenStats,
  selectedMediaRoute, peerCallQuality, qualityReportText } = scope;

test('quality reports keep measured values and leave out participant and route identity', () => {
  const report = qualityReportText('Захват экрана 1920 × 1080 · 59 кадр/с', [
    { name: 'Private display name', local: '192.0.2.10', remote: '198.51.100.2',
      measurements: 'Прямое соединение · UDP · Задержка 12 мс\nМой экран 1920 × 1080 · 58 кадр/с',
      routeLabel: 'Интерфейс медиа · Tailscale' },
    { name: 'Waiting participant', measurements: '', routeLabel: '' },
    { measurements: 'Потери 0,2 %', routeLabel: '' }
  ]);
  assert.match(report, /Захват экрана 1920 × 1080 · 59 кадр\/с/);
  assert.match(report, /Участник 1\nПрямое соединение · UDP · Задержка 12 мс/);
  assert.match(report, /Интерфейс медиа · Tailscale/);
  assert.match(report, /Участник 2\nПотери 0,2 %/);
  assert.doesNotMatch(report, /Private display name|Waiting participant|192\.0\.2\.10|198\.51\.100\.2/);
  assert.equal(qualityReportText('', []), '');
});

test('motion and detail priorities change without restarting capture', async () => {
  assert.equal(screenProfile('720', 'auto').hint, 'detail');
  const requests = [];
  const track = { contentHint: '', async applyConstraints(value) { requests.push(value); } };
  await applyScreenCapture(track, screenProfile('1080', 'auto'));
  assert.equal(track.contentHint, 'motion');
  assert.equal(requests[0].frameRate.max, 60);
  await applyScreenCapture(track, screenProfile('1080', 'detail'));
  assert.equal(track.contentHint, 'detail');
  assert.equal(requests.length, 1);
  await applyScreenCapture(track, screenProfile('720', 'motion'));
  assert.equal(track.contentHint, 'motion');
  assert.equal(requests[1].width.max, 1280);
  assert.equal(requests[1].frameRate.max, 30);
});

test('a capture source can keep its native size and still accept the frame rate cap', async () => {
  const requests = [];
  const track = {
    readyState: 'live',
    async applyConstraints(value) {
      requests.push(value);
      if (value.width) throw Object.assign(new Error('Geometry unavailable'), { name: 'OverconstrainedError' });
    }
  };
  await applyScreenCapture(track, screenProfile('1080', 'motion'));
  assert.equal(requests.length, 2);
  assert.equal(requests[0].width.max, 1920);
  assert.equal(requests[1].width, undefined);
  assert.equal(requests[1].frameRate.max, 60);
  await applyScreenCapture(track, screenProfile('1080', 'detail'));
  assert.equal(requests.length, 2);
});

test('a failed attempt does not prevent applying the same capture preset later', async () => {
  let attempts = 0;
  const track = {
    readyState: 'live',
    async applyConstraints() {
      if (++attempts === 1) throw Object.assign(new Error('Source is busy'), { name: 'NotReadableError' });
    }
  };
  const profile = screenProfile('720', 'motion');
  await applyScreenCapture(track, profile);
  await applyScreenCapture(track, profile);
  await applyScreenCapture(track, profile);
  assert.equal(attempts, 2);
});

test('fallback preserves frame rate, scaling and the aggregate group budget', async () => {
  const applied = [];
  const sender = {
    track: { readyState: 'live', getSettings: () => ({ width: 3840, height: 2160 }) },
    getParameters: () => ({ encodings: [{}] }),
    async setParameters(params) {
      applied.push(params);
      if (params.degradationPreference) throw new TypeError('unsupported option');
    }
  };
  await configureScreenSender(sender, screenProfile('1080', 'motion'), 4);
  assert.equal(applied.length, 2);
  assert.equal(applied[0].degradationPreference, 'maintain-framerate');
  assert.equal(applied[1].degradationPreference, undefined);
  assert.equal(applied[1].encodings[0].maxBitrate * 4, 14000000);
  assert.equal(applied[1].encodings[0].maxFramerate, 60);
  assert.equal(applied[1].encodings[0].scaleResolutionDownBy, 2);
});

test('capture stats distinguish measured frames and the configured cap', () => {
  const track = { getSettings: () => ({ width: 1920, height: 1080, frameRate: 60 }) };
  assert.equal(screenCaptureCaption(track, { width: 1920, height: 1080, fps: 57 }), 'Захват экрана 1920 × 1080 · 57 кадр/с');
  assert.equal(screenCaptureCaption(track), 'Захват экрана 1920 × 1080 · до 60 кадр/с');
});

test('route diagnostics follow the selected pair and preserve hidden addresses', () => {
  const report = new Map([
    ['transport', { type: 'transport', selectedCandidatePairId: 'chosen' }],
    ['other', { type: 'candidate-pair', id: 'other', state: 'succeeded', currentRoundTripTime: .001 }],
    ['chosen', { type: 'candidate-pair', id: 'chosen', localCandidateId: 'local', remoteCandidateId: 'remote',
      currentRoundTripTime: .027 }],
    ['local', { type: 'local-candidate', candidateType: 'host', protocol: 'udp', address: 'unresolved.local' }],
    ['remote', { type: 'remote-candidate', candidateType: 'prflx', address: '192.0.2.2' }]
  ]);
  assert.equal(selectedMediaRoute(report).id, 'chosen');
  assert.equal(selectedMediaRoute(report).rtt, 27);
  assert.equal(selectedMediaRoute(report).protocol, 'UDP');
  assert.equal(selectedMediaRoute(report).type, 'direct');
  assert.equal(selectedMediaRoute(report).local, null);
  assert.equal(selectedMediaRoute(report).remote, '192.0.2.2');
  report.get('remote').candidateType = 'relay';
  assert.equal(selectedMediaRoute(report).type, 'relay');
});

test('loss samples restart when the selected media pair changes', () => {
  const report = new Map([
    ['transport', { type: 'transport', selectedCandidatePairId: 'first' }],
    ['first', { type: 'candidate-pair', id: 'first' }],
    ['second', { type: 'candidate-pair', id: 'second' }],
    ['audio', { id: 'audio', type: 'inbound-rtp', timestamp: 1000, packetsReceived: 10, packetsLost: 10 }]
  ]);
  const peer = { connection: { getTransceivers: () => [] }, remote: {} };
  const initial = peerCallQuality(report, peer);
  report.get('audio').packetsReceived = 28;
  report.get('audio').packetsLost = 12;
  assert.equal(peerCallQuality(report, peer, initial).loss, 10);
  report.get('transport').selectedCandidatePairId = 'second';
  const after = peerCallQuality(report, peer, initial);
  assert.equal(after.loss, null);
  report.get('audio').packetsReceived = 37;
  report.get('audio').packetsLost = 13;
  assert.equal(peerCallQuality(report, peer, after).loss, 10);
});

test('a resolution change discards the frame and bitrate sample that spans both modes', () => {
  const first = { timestamp: 1000, framesDecoded: 55, frameWidth: 1920, frameHeight: 1080, bytesReceived: 22000 };
  const second = { timestamp: 2000, framesDecoded: 100, frameWidth: 1280, frameHeight: 720, bytesReceived: 44000 };
  const third = { ...second, timestamp: 3000, framesDecoded: 130, bytesReceived: 64000 };
  assert.equal(screenStats(second, first, false).fps, null);
  assert.equal(screenStats(second, first, false).kbps, null);
  assert.equal(screenStats(third, second, false).fps, 30);
  assert.equal(screenStats(third, second, false).kbps, 160);
});
