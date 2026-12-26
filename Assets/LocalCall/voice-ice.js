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

function gatherVoiceIce(peer, timeout = 2000) {
  // During an ICE restart Chromium can still report the previous generation as
  // complete while the new local description contains no candidates at all.
  const routed = () => /^a=candidate:\S+ 1 udp \d+ \S+ \d+ typ host\b/im.test(peer.localDescription?.sdp || '');
  const ready = () => peer.iceGatheringState === 'complete' && routed();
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

if (typeof module !== 'undefined') module.exports = { audioPeerSdp, gatherVoiceIce };
