const test = require('node:test');
const assert = require('node:assert/strict');
const { getEventListeners } = require('node:events');
const { gatherVoiceIce, orbitIceConfiguration, orbitRelaySdp } = require('../Assets/LocalCall/voice-ice.js');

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

const gateway = {
  Url: 'turn:127.0.0.1:56021?transport=udp', Username: 'test-user', Credential: 'test-password',
  LocalIP: '198.18.25.41', PeerIP: '198.19.87.67'
};
const relay = 'a=candidate:311 1 udp 12345 198.18.25.41 52300 typ relay raddr 127.0.0.1 rport 56110 generation 0\r\n';

test('Orbit binds a peer exclusively to its local UDP gateway', () => {
  const config = orbitIceConfiguration(gateway);
  assert.equal(config.iceTransportPolicy, 'relay');
  assert.equal(config.bundlePolicy, 'max-bundle');
  assert.deepEqual(config.iceServers, [{ urls: gateway.Url, username: gateway.Username, credential: gateway.Credential }]);
  for (const invalid of [{ Url: 'turn:example.invalid:56021?transport=udp' }, { Credential: '' }, { Username: '' },
    { Url: 'turn:127.0.0.1:56021?transport=tcp' }, { Url: 'turn:127.0.0.1:65536?transport=udp' },
    { LocalIP: '198.18.0.256' }, { PeerIP: '192.0.2.1' }, { LocalIP: gateway.PeerIP }])
    assert.throws(() => orbitIceConfiguration({ ...gateway, ...invalid }), /Invalid Orbit/);
});

test('Orbit only signals the authenticated virtual peer and drops related addresses', () => {
  const wrong = relay.replace(gateway.LocalIP, gateway.PeerIP);
  const rejected = route + wrong + relay.replace('udp', 'tcp') + relay.replace('52300', '80') +
    relay.replace('52300', '65536') + 'a=remote-candidates:1 192.0.2.10 12345\r\n';
  const head = 'v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=ice-ufrag:example\r\n';
  assert.throws(() => orbitRelaySdp(head + rejected, gateway.LocalIP), /No matching/);
  const result = orbitRelaySdp(head + rejected + relay, gateway.LocalIP);
  assert.equal(result, head + relay.split(' raddr')[0] + '\r\n');
  assert.throws(() => orbitRelaySdp(result, gateway.PeerIP), /No matching/);
});

test('relay gathering waits for the correct pair and can finish without host candidates', async () => {
  const pc = peer(route + relay.replace(gateway.LocalIP, gateway.PeerIP));
  await assert.rejects(gatherVoiceIce(pc, 5, gateway.LocalIP), /No local voice route/);
  detached(pc);
  pc.iceGatheringState = 'gathering';
  const wait = gatherVoiceIce(pc, 1000, gateway.LocalIP);
  pc.localDescription.sdp = relay;
  pc.dispatchEvent(new Event('icecandidate'));
  detached(pc);
  await wait;
});
