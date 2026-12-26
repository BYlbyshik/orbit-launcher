'use strict';

const channel = window.OrbitPhoneVoice;
let peer, microphone, disconnect, videoEnabled, screenEnabled, cameraSender, cameraStream, cameraRevision = 0;
let screenSender, screenAudioSender, screenAudioEnabled, screenDemandEnabled;
let viewing = false, firstFrame = null;
let sharingScreen = false, sharingAudio = false, screenDemand = 'off';
const projection = new CallProjection(track => replaceProjectedTrack(screenSender, track), () => report('screen-error'),
  track => screenAudioSender?.replaceTrack(track));
const report = (kind, data = '') => channel.send(kind, data);
const audio = document.getElementById('incoming');
const returned = document.getElementById('returnVideo');
const selfView = document.getElementById('selfView');

async function startOrbitVoice(video, screen, screenAudio, demand) {
  if (peer) return;
  videoEnabled = video === true;
  screenEnabled = videoEnabled && screen === true;
  screenAudioEnabled = screenEnabled && screenAudio === true;
  screenDemandEnabled = screenEnabled && demand === true;
  try {
    microphone = await navigator.mediaDevices.getUserMedia({
      audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, channelCount: 1 }
    });
  } catch {
    report('capture-denied');
    return;
  }
  try {
    const track = microphone.getAudioTracks()[0];
    track.enabled = false;
    track.addEventListener('ended', () => report('failed'), { once: true });
    const connection = peer = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle' });
    connection.addTransceiver(track, { direction: 'sendrecv', streams: [microphone] });
    if (videoEnabled) cameraSender = connection.addTransceiver('video', { direction: 'sendrecv' }).sender;
    if (screenEnabled) screenSender = connection.addTransceiver('video', { direction: 'sendonly' }).sender;
    if (screenAudioEnabled) screenAudioSender = connection.addTransceiver('audio', { direction: 'sendonly' }).sender;
    if (screenDemandEnabled) {
      const control = connection.createDataChannel('orbit-bridge-screen');
      control.onmessage = ({ data }) => {
        if (data !== 'off' && data !== 'video' && data !== 'audio-video') return;
        screenDemand = data;
        syncOrbitScreen();
      };
      control.onclose = () => {
        screenDemand = 'off';
        syncOrbitScreen();
      };
    }
    connection.ontrack = event => {
      if (event.track.kind === 'video' && videoEnabled) {
        const refresh = () => watchOrbitVideo(viewing);
        for (const kind of ['mute', 'unmute', 'ended']) event.track.addEventListener(kind, refresh);
        returned.srcObject = new MediaStream([event.track]);
        void returned.play().catch(() => {});
        refresh();
        return;
      }
      if (event.track.kind !== 'audio') return;
      audio.srcObject = new MediaStream([event.track]);
      void audio.play().catch(() => report('failed'));
    };
    connection.onconnectionstatechange = () => {
      syncOrbitScreen();
      // ICE may go disconnected → connecting without ever recovering. Keep the original deadline.
      if (connection.connectionState === 'connected' || connection.connectionState === 'failed' ||
          connection.connectionState === 'closed') {
        clearTimeout(disconnect);
        disconnect = undefined;
        report(connection.connectionState === 'connected' ? 'connected' : 'failed');
      } else if (connection.connectionState === 'disconnected' && disconnect === undefined) {
        report('interrupted');
        disconnect = setTimeout(() => report('failed'), 4300);
      }
    };
    await connection.setLocalDescription(await connection.createOffer());
    await gatherVoiceIce(connection);
    report('offer', connection.localDescription.sdp);
  } catch { report('failed'); }
}

async function answerOrbitVoice(sdp, address) {
  try { await peer.setRemoteDescription({ type: 'answer', sdp: audioPeerSdp(sdp, address, videoEnabled, screenEnabled, screenAudioEnabled, screenDemandEnabled) }); }
  catch { report('failed'); }
}

function watchOrbitVideo(show) {
  viewing = show === true;
  if (firstFrame !== null) returned.cancelVideoFrameCallback(firstFrame);
  firstFrame = null;
  returned.removeAttribute('data-live');
  const source = returned.srcObject?.getVideoTracks()[0];
  if (!viewing || source?.readyState !== 'live' || source.muted) return;
  if (!returned.requestVideoFrameCallback) {
    returned.toggleAttribute('data-live', true);
    return;
  }
  // The bridge reuses the same receiver on source changes. The previous frame
  // can remain in the video element even after the sender has changed tracks.
  const after = performance.now();
  function reveal(_, frame) {
    if (frame.receiveTime != null && frame.receiveTime < after) {
      firstFrame = returned.requestVideoFrameCallback(reveal);
      return;
    }
    firstFrame = null;
    returned.toggleAttribute('data-live', true);
  }
  firstFrame = returned.requestVideoFrameCallback(reveal);
}

function muteOrbitVoice(muted) {
  for (const track of microphone?.getAudioTracks() ?? []) track.enabled = !muted;
}

async function cameraOrbitVoice(on, rear = false) {
  if (!cameraSender) return;
  const revision = ++cameraRevision;
  if (!on) {
    for (const track of cameraStream?.getTracks() ?? []) track.stop();
    cameraStream = null;
    selfView.srcObject = null;
    selfView.removeAttribute('data-live');
    await cameraSender.replaceTrack(null).catch(() => {});
    return;
  }
  let stream;
  try {
    stream = await navigator.mediaDevices.getUserMedia({
      audio: false, video: { facingMode: { exact: rear ? 'environment' : 'user' }, width: { ideal: 1280, max: 1280 },
        height: { ideal: 720, max: 720 }, frameRate: { ideal: 24, max: 30 } }
    });
    if (revision !== cameraRevision) {
      for (const track of stream.getTracks()) track.stop();
      return;
    }
    const track = stream.getVideoTracks()[0];
    if (!track) throw new Error('Missing camera');
    cameraStream = stream;
    await cameraSender.replaceTrack(track);
    if (revision !== cameraRevision) return;
    track.addEventListener('ended', () => { if (revision === cameraRevision) report('camera-error'); }, { once: true });
    selfView.style.transform = rear ? 'none' : '';
    selfView.srcObject = stream;
    selfView.toggleAttribute('data-live', true);
    void selfView.play().catch(() => {});
  } catch {
    for (const track of stream?.getTracks() ?? []) track.stop();
    if (revision === cameraRevision) report('camera-error');
  }
}

function screenOrbitVoice(on, withAudio) {
  sharingScreen = on;
  sharingAudio = on && withAudio === true;
  syncOrbitScreen();
}

function syncOrbitScreen() {
  if (!screenSender) return;
  const connected = peer?.connectionState === 'connected';
  const picture = sharingScreen && (!screenDemandEnabled || connected && screenDemand !== 'off');
  const sound = picture && !!screenAudioSender && sharingAudio &&
    (!screenDemandEnabled || screenDemand === 'audio-video');
  projection.update(picture, sound);
}

report('ready');
