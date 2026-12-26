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
window.checkViewerSource = (screen, enabled) => {
  const change = screen ? usePhoneScreen : usePhoneCamera;
  if (!enabled) { change(null); return; }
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
  if (screen) {
    const source = context.createOscillator(), gain = context.createGain();
    const destination = context.createMediaStreamDestination();
    gain.gain.value = .02;
    source.connect(gain).connect(destination);
    source.start();
    stream.addTrack(destination.stream.getAudioTracks()[0]);
  }
  stream.getVideoTracks()[0].addEventListener('ended', () => clearInterval(timer));
  change(stream);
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
