'use strict';

function audioPeerSdp(sdp, address, video = false, screen = false, screenAudio = false, screenDemand = false) {
  if (typeof sdp !== 'string' || sdp.length > 12000 || !sdp.startsWith('v=0\r\n') ||
    typeof address !== 'string' || !/^(?:\d{1,3}\.){3}\d{1,3}$/.test(address) ||
    !address.split('.').every(part => Number(part) <= 255)) throw new Error('Invalid audio description');
  const sections = sdp.split('\r\nm=');
  const trackSections = screenAudio ? 5 : screen ? 4 : video ? 3 : 2;
  if ((screenAudio || screenDemand) && !screen || screen && !video ||
    sections.length !== trackSections + (screenDemand ? 1 : 0) ||
    !sections[1].startsWith('audio ') || video && !sections[2].startsWith('video ') ||
    screen && !sections[3].startsWith('video ') || screenAudio && !sections[4].startsWith('audio ') ||
    screenDemand && !sections[trackSections].startsWith('application '))
    throw new Error('Unexpected call media');

  // Offer only the address authenticated by the control connection, including when ICE advertises mDNS.
  const ports = new Set();
  const lines = sdp.split('\r\n').flatMap(line => {
    if (line.startsWith('a=remote-candidates:')) return [];
    if (!line.startsWith('a=candidate:')) return [line];
    const fields = line.split(' ');
    const port = Number(fields[5]);
    const priority = Number(fields[3]);
    if (fields[1] !== '1' || fields[2]?.toLowerCase() !== 'udp' ||
      fields[6] !== 'typ' || fields[7] !== 'host' || !Number.isInteger(port) || port < 1024 || port > 65535 ||
      !Number.isInteger(priority) || priority < 1 || priority > 2147483647 || ports.size >= 12 || ports.has(port)) return [];
    ports.add(port);
    return ['a=candidate:orbit' + ports.size + ' 1 udp ' + priority + ' ' + address + ' ' + port + ' typ host'];
  });
  if (!ports.size) throw new Error('No local audio route');
  return lines.join('\r\n');
}

// Only the desktop host can supply this peer's in-process Orbit gateway.
// Never read server URLs, passwords or allowed relay endpoints from SDP.
function orbitIceConfiguration(ice) {
  const endpoint = /^turn:127\.0\.0\.1:([1-9]\d{0,4})\?transport=udp$/.exec(ice.Url);
  const validIp = address => typeof address === 'string' && /^198\.(?:18|19)\.\d{1,3}\.\d{1,3}$/.test(address) &&
    address.split('.').every(part => Number(part) <= 255 && String(Number(part)) === part);
  const validSecret = value => typeof value === 'string' && value.length > 0 && value.length <= 512;
  if (!endpoint || Number(endpoint[1]) > 65535 || !validIp(ice.LocalIP) || !validIp(ice.PeerIP) ||
      ice.LocalIP === ice.PeerIP || !validSecret(ice.Username) || !validSecret(ice.Credential))
    throw new Error('Invalid Orbit media route');
  return {
    iceServers: [{ urls: ice.Url, username: ice.Username, credential: ice.Credential }],
    iceTransportPolicy: 'relay', bundlePolicy: 'max-bundle'
  };
}

function orbitCandidate(line, address) {
  const fields = line.split(' ');
  const port = Number(fields[5]);
  return /^a=candidate:[\w+/.-]+$/i.test(fields[0]) && fields[1] === '1' && fields[2]?.toLowerCase() === 'udp' &&
    /^\d{1,10}$/.test(fields[3]) && fields[4] === address && /^\d{5}$/.test(fields[5]) &&
    port >= 49152 && port <= 65535 && fields[6] === 'typ' && fields[7] === 'relay'
      ? fields.slice(0, 8).join(' ') : null;
}

function orbitRelaySdp(sdp, address) {
  // BUNDLE uses one UDP allocation. Drop host candidates, related addresses,
  // expired allocations from other routes and remote-candidates attributes.
  let routed = false;
  const lines = sdp.split(/\r\n|\r|\n/).flatMap(line => {
    if (/^a=remote-candidates:/i.test(line)) return [];
    if (!/^a=candidate:/i.test(line)) return [line];
    const candidate = orbitCandidate(line, address);
    if (!candidate) return [];
    routed = true;
    return [candidate];
  });
  if (!routed) throw new Error('No matching Orbit media route');
  return lines.join('\r\n');
}

function gatherVoiceIce(peer, timeout = 2000, relayIP = null) {
  // During an ICE restart Chromium can still report the previous generation as
  // complete while the new local description contains no candidates at all.
  const routed = () => {
    const sdp = peer.localDescription?.sdp || '';
    return relayIP ? sdp.split(/\r\n|\r|\n/).some(line => line.startsWith('a=candidate:') && orbitCandidate(line, relayIP))
      : /^a=candidate:\S+ 1 udp \d+ \S+ \d+ typ host\b/im.test(sdp);
  };
  const ready = () => (relayIP || peer.iceGatheringState === 'complete') && routed();
  if (ready()) return Promise.resolve();
  return new Promise((resolve, reject) => {
    const finish = () => {
      clearTimeout(timer);
      peer.removeEventListener('icegatheringstatechange', changed);
      peer.removeEventListener('icecandidate', changed);
      if (routed()) resolve();
      else reject(new Error('No local voice route'));
    };
    const changed = () => { if (ready()) finish(); };
    const timer = setTimeout(finish, timeout);
    peer.addEventListener('icegatheringstatechange', changed);
    peer.addEventListener('icecandidate', changed);
    changed();
  });
}

if (typeof module !== 'undefined') module.exports = { audioPeerSdp, gatherVoiceIce, orbitIceConfiguration, orbitRelaySdp };
