'use strict';
// This file is prepended only to the temporary copy created by Check-GameConsole.ps1.
navigator.mediaDevices.enumerateDevices = async () => [
  { kind: 'audioinput', deviceId: 'default', label: 'Synthetic input' }
];
navigator.mediaDevices.getDisplayMedia = async () => { throw new Error('No desktop capture in the local test'); };
navigator.mediaDevices.getUserMedia = async constraints => {
  if (!constraints.audio || constraints.video) throw new Error('Only synthetic audio');
  const source = context.createOscillator(), gain = context.createGain();
  const destination = context.createMediaStreamDestination();
  gain.gain.value = 0.05;
  source.connect(gain).connect(destination);
  source.start();
  return destination.stream;
};
// Synthetic streams only. No desktop, microphone or camera is read.
const fixtureVideoSources = new Map();
window.checkViewerSource = (screen, enabled) => {
  const change = screen ? usePhoneScreen : usePhoneCamera;
  if (!enabled || fixtureVideoSources.has(screen)) {
    change(null);
    fixtureVideoSources.get(screen)?.();
    fixtureVideoSources.delete(screen);
    if (!enabled) return;
  }
  const canvas = document.createElement('canvas');
  canvas.width = 640;
  canvas.height = 360;
  const g = canvas.getContext('2d');
  const paint = () => {
    const time = performance.now() / 1000;
    const bg = g.createLinearGradient(0, 0, 640, 360);
    bg.addColorStop(0, screen ? '#064451' : '#461277');
    bg.addColorStop(1, screen ? '#06ad99' : '#cc5293');
    g.fillStyle = bg;
    g.fillRect(0, 0, 640, 360);
    g.strokeStyle = '#ffffff35';
    g.lineWidth = 2;
    for (let i = 0; i < 6; i++) {
      g.beginPath();
      g.ellipse(530 + 15 * Math.cos(time + i / 2), 198, 85 + i * 18, 194 + i * 10, .45, 0, Math.PI * 2);
      g.stroke();
    }
    g.fillStyle = 'white';
    g.font = '22px Segoe UI';
    g.fillText('ORBIT   /   LIVE', 52, 127);
    g.font = 'bold 38px Segoe UI';
    g.fillText(screen ? 'Экран Миры' : 'Камера Никиты', 50, 183);
    g.fillRect(52, 212, 90 + Math.sin(time) * 55, 4);
  };
  paint();
  const stream = canvas.captureStream(10);
  const timer = setInterval(paint, 100);
  let tone;
  if (screen) {
    const source = context.createOscillator(), gain = context.createGain();
    tone = source;
    const destination = context.createMediaStreamDestination();
    gain.gain.value = .02;
    source.connect(gain).connect(destination);
    source.start();
    stream.addTrack(destination.stream.getAudioTracks()[0]);
  }
  fixtureVideoSources.set(screen, () => {
    clearInterval(timer);
    tone?.stop();
    for (const track of stream.getTracks()) track.stop();
  });
  stream.getVideoTracks()[0].addEventListener('ended', () => clearInterval(timer));
  change(stream);
};
// Read the actual RTCRtpSenders on the other two clients, including the dedicated
// screen-audio transceiver. A local hidden <video> element alone cannot pass.
window.fixtureRoute = id => {
  const peer = peers.get(id);
  if (!peer?.connected || peer.recovering || peer.control?.readyState !== 'open') return 'connecting';
  const parts = [];
  for (const [kind, requested, sender, source] of [
    ['screen', peer.remote.receivingScreen, peer.screenSender, outgoingScreen()],
    ['camera', peer.remote.receivingCamera, peer.cameraSender, outgoingCamera()],
    ['sound', peer.remote.watchingScreen, peer.screenAudioSender, outgoingScreenAudio()]
  ]) {
    if (typeof requested !== 'boolean' || !sender || sender.track !== (requested ? source : null) ||
        (requested && source?.readyState !== 'live'))
      return kind + ': requested=' + requested + ', sender=' + sender?.track?.readyState;
    if (requested) parts.push(kind);
  }
  return parts.join('+') || 'off';
};

// Model only the assistant's selection. The actual Android transport is exercised
// separately by -PhoneViewer. Subscription logic and all desktop RTP are real.
window.fixturePhoneView = (peer, screen) => {
  if (phoneVoice.current && !phoneVoice.current.fixture) throw new Error('Unexpected real assistant');
  if (peer) phoneVoice.current ??= { fixture: true, active: true, video: true, hasScreen: false };
  phoneVoice.setVideo(false, !!peer, false, peer ?? null, !!screen);
  if (!peer) phoneVoice.current = null;
};

// Only the first transceiver carries speech. Screen sound must not be counted.
window.sampleFixtureSpeech = () => {
  window.fixtureSpeech = null;
  const ordered = [...peers.values()].sort((a, b) => a.id.localeCompare(b.id));
  Promise.all(ordered.map(async peer => {
    const voice = peer.connection.getTransceivers()[0].receiver;
    const stats = await voice.getStats();
    let packets = 0;
    stats.forEach(r => {
      if (r.type === 'inbound-rtp' && r.kind === 'audio') packets += r.packetsReceived || 0;
    });
    return packets;
  })).then(samples => { window.fixtureSpeech = samples; }, () => { window.fixtureSpeech = []; });
};
window.checkOrbitPackets = () => {
  window.orbitPackets = null;
  Promise.all(Array.from(peers.values(), async peer => {
    const reports = await peer.connection.getStats();
    let packets = 0;
    reports.forEach(report => {
      if (report.type === 'inbound-rtp' && report.kind === 'audio') packets += report.packetsReceived || 0;
    });
    return packets;
  })).then(samples => { window.orbitDetail = samples; window.orbitPackets = samples.length ? Math.min(...samples) : 0; });
};
