'use strict';

const host = chrome.webview;
const byId = id => document.getElementById(id);
const send = (type, detail = {}) => host.postMessage({ type, ...detail });
const defaults = {
  input: '', output: '', videoInput: '', noise: '1', gain: 100, pitch: 0, wet: 65,
  talkKey: 0, muteKey: 0, quality: '720', echo: true, overlay: true
};
let prefs = { ...defaults };
let pc, control, context, microphone, micSource, micFilter, micOut, micMeter, peerMeter, peerSource;
let localCam, localDisplay, audioSender, cameraSender, screenSender;
let muted = false, talking = false, disposed = false, connected = false, localMicFailed = false;
let remoteState = { muted: true, camera: false, screen: false };
let active = Promise.resolve();
let captureTask = Promise.resolve();
const audio = byId('audio');
const remoteCamera = byId('remoteCamera');
const remoteScreen = byId('remoteScreen');
const controls = ['input', 'output', 'videoInput', 'noise', 'gain', 'pitch', 'wet',
  'talkKey', 'muteKey', 'quality', 'echo', 'overlay'];

function description(text) { byId('status').textContent = text; }

function showProblem(text) {
  byId('problem').hidden = !text;
  byId('problem').textContent = text;
}

function readPrefs(stored) {
  const match = (key, values) => values.includes(stored?.[key]) ? stored[key] : defaults[key];
  const bounded = (key, low, high) =>
    Number.isInteger(stored?.[key]) && stored[key] >= low && stored[key] <= high ? stored[key] : defaults[key];
  const device = key => typeof stored?.[key] === 'string' && stored[key].length <= 256 ? stored[key] : '';
  const flag = key => typeof stored?.[key] === 'boolean' ? stored[key] : defaults[key];
  return {
    input: device('input'), output: device('output'), videoInput: device('videoInput'),
    noise: match('noise', ['0', '1', '2']), quality: match('quality', ['720', '1080']),
    gain: bounded('gain', 0, 200), pitch: bounded('pitch', -8, 8), wet: bounded('wet', 0, 100),
    talkKey: match('talkKey', [0, 117, 118, 119, 120, 121, 122, 123]),
    muteKey: match('muteKey', [0, 117, 118, 119, 120, 121, 122, 123]),
    echo: flag('echo'), overlay: flag('overlay')
  };
}

function configurePreferences(message) {
  prefs = readPrefs(message.settings);
  for (const [key, color] of Object.entries(message.palette)) document.documentElement.style.setProperty('--' + key, color);
  byId('peer').textContent = message.remoteName;
  byId('avatar').textContent = Array.from(message.remoteName)[0]?.toLocaleUpperCase() || '●';
  for (const id of ['talkKey', 'muteKey']) {
    const select = byId(id);
    select.replaceChildren(new Option('Выкл.', '0'));
    for (let key = 117; key <= 123; key++) select.add(new Option('F' + (key - 111), String(key)));
  }
  for (const id of controls) {
    const control = byId(id);
    if (control.type === 'checkbox') control.checked = prefs[id];
    else if (!['input', 'output', 'videoInput'].includes(id)) control.value = prefs[id];
  }
}

function updateKeys() {
  const mute = prefs.muteKey !== prefs.talkKey ? prefs.muteKey : 0;
  send('keys', { talk: prefs.talkKey, mute });
}

function updateMic() {
  const track = micOut?.stream.getAudioTracks()[0] || microphone?.getAudioTracks()[0];
  const on = !muted && (!prefs.talkKey || talking) && !!track && !localMicFailed;
  if (track) track.enabled = on;
  byId('mute').setAttribute('aria-pressed', String(muted));
  byId('mute').textContent = muted ? 'Микрофон выкл.' : prefs.talkKey ? 'По кнопке F' + (prefs.talkKey - 111) : 'Микрофон';
  publishState(!on);
}

async function setupAudio() {
  if (context) return;
  context = new AudioContext({ latencyHint: 'interactive' });
  const enableAudio = byId('enableAudio');
  const audioReady = () => { if (context.state === 'running') enableAudio.hidden = true; };
  enableAudio.hidden = context.state === 'running';
  context.addEventListener('statechange', audioReady);
  void context.resume().then(audioReady).catch(() => {});
  micMeter = context.createAnalyser();
  micMeter.fftSize = 512;
  peerMeter = context.createAnalyser();
  peerMeter.fftSize = 512;
  try {
    await context.audioWorklet.addModule('/voice-filter.js');
    micOut = context.createMediaStreamDestination();
    micFilter = new AudioWorkletNode(context, 'orbit-voice-filter', {
      channelCount: 1, channelCountMode: 'explicit', numberOfOutputs: 1, outputChannelCount: [1]
    });
    micFilter.connect(micMeter);
    micMeter.connect(micOut);
    applyFilter();
  } catch {
    showProblem('Фильтр голоса недоступен. Можно использовать микрофон без эффекта.');
  }
}

function applyFilter() {
  if (!micFilter) return;
  for (const [name, value] of Object.entries({
    pitch: prefs.pitch, wet: prefs.wet / 100, gain: prefs.gain / 100, gate: prefs.noise === '2' ? 1 : 0
  })) micFilter.parameters.get(name).value = value;
}

async function refreshDevices() {
  const devices = await navigator.mediaDevices.enumerateDevices().catch(() => []);
  for (const [id, kind, title] of [
    ['input', 'audioinput', 'Микрофон'], ['output', 'audiooutput', 'Динамики'], ['videoInput', 'videoinput', 'Камера']
  ]) {
    const select = byId(id);
    select.replaceChildren(new Option('По умолчанию', ''));
    const matches = devices.filter(device => device.kind === kind && device.deviceId && device.deviceId !== 'default');
    for (const [i, device] of matches.entries()) select.add(new Option(device.label || title + ' ' + (i + 1), device.deviceId));
    select.value = matches.some(device => device.deviceId === prefs[id]) ? prefs[id] : '';
    select.disabled = id === 'output' && typeof audio.setSinkId !== 'function';
  }
}

async function useOutput() {
  if (typeof audio.setSinkId !== 'function') return;
  try { await audio.setSinkId(prefs.output); }
  catch {
    await audio.setSinkId('').catch(() => {});
    if (prefs.output) showProblem('Выбранные динамики недоступны. Используется устройство Windows по умолчанию.');
  }
}

async function openMicrophone() {
  if (!navigator.mediaDevices?.getUserMedia || disposed || !context) return;
  let next;
  const previous = microphone;
  try {
    const constraints = {
      echoCancellation: prefs.echo, noiseSuppression: prefs.noise !== '0', autoGainControl: false, channelCount: 1
    };
    next = await navigator.mediaDevices.getUserMedia({
      audio: prefs.input ? { ...constraints, deviceId: { exact: prefs.input } } : constraints
    });
    if (disposed) { stop(next); return; }
    microphone = next;
    micSource?.disconnect();
    micSource = context.createMediaStreamSource(next);
    if (micFilter) micSource.connect(micFilter);
    else if (micMeter) micSource.connect(micMeter);
    localMicFailed = false;
    updateMic();
    const track = micOut?.stream.getAudioTracks()[0] || microphone.getAudioTracks()[0];
    if (audioSender.track !== track) await audioSender.replaceTrack(track);
    stop(previous);
    void refreshDevices();
  } catch {
    stop(next);
    microphone = previous;
    localMicFailed = !previous;
    updateMic();
    showProblem(previous ? 'Выбранный микрофон недоступен. Используется предыдущее устройство.'
      : 'Микрофон недоступен. Вы можете слушать собеседника и выбрать другое устройство в настройках.');
  }
}

function makeConnection() {
  pc = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle' });
  pc.onconnectionstatechange = () => {
    connected = pc.connectionState === 'connected';
    if (connected) {
      description('На связи');
      send('connected');
      void useOutput();
      playRemoteAudio();
      publishState();
    } else if (pc.connectionState === 'disconnected') {
      description('Восстанавливаем связь…');
      send('disconnected');
    } else if (pc.connectionState === 'failed') send('failed');
  };
  pc.ontrack = event => {
    const index = pc.getTransceivers().indexOf(event.transceiver);
    const stream = new MediaStream([event.track]);
    if (event.track.kind === 'audio') {
      audio.srcObject = stream;
      if (context && peerMeter) {
        peerSource?.disconnect();
        peerSource = context.createMediaStreamSource(stream);
        peerSource.connect(peerMeter);
      }
      playRemoteAudio();
    } else if (index === 1) remoteCamera.srcObject = stream;
    else if (index === 2) remoteScreen.srcObject = stream;
    updateStage();
  };
  pc.ondatachannel = event => {
    if (event.channel.label === 'orbit-media-state') setControl(event.channel);
    else event.channel.close();
  };
}

function playRemoteAudio() {
  if (!audio.srcObject) return;
  void audio.play().then(() => { if (context?.state === 'running') byId('enableAudio').hidden = true; }).catch(() => {
    if (!disposed) byId('enableAudio').hidden = false;
  });
}

function setControl(channel) {
  control = channel;
  channel.onopen = () => publishState();
  channel.onmessage = event => {
    if (typeof event.data !== 'string' || event.data.length > 150) return;
    try {
      const state = JSON.parse(event.data);
      if (typeof state?.muted !== 'boolean' || typeof state.camera !== 'boolean' || typeof state.screen !== 'boolean') return;
      remoteState = state;
      updateStage();
    } catch { }
  };
}

function publishState(off = muted || !!prefs.talkKey && !talking || localMicFailed) {
  if (control?.readyState === 'open')
    control.send(JSON.stringify({ muted: off, camera: !!localCam, screen: !!localDisplay }));
}

function updateStage() {
  remoteCamera.hidden = !remoteState.camera || !remoteCamera.srcObject;
  remoteScreen.hidden = !remoteState.screen || !remoteScreen.srcObject;
  byId('localCamera').hidden = !localCam;
  byId('localScreen').hidden = !localDisplay;
  byId('voiceOnly').hidden = !!localCam || !!localDisplay || !remoteCamera.hidden || !remoteScreen.hidden;
}

function waitForCandidates() {
  if (pc.iceGatheringState === 'complete') return Promise.resolve();
  return new Promise(resolve => {
    const finish = () => {
      clearTimeout(timeout);
      pc.removeEventListener('icegatheringstatechange', changed);
      resolve();
    };
    const changed = () => { if (pc.iceGatheringState === 'complete') finish(); };
    const timeout = setTimeout(finish, 4500);
    pc.addEventListener('icegatheringstatechange', changed);
  });
}

async function negotiate(command) {
  if (command.type === 'connect') {
    await pc.setRemoteDescription({ type: 'answer', sdp: command.sdp });
    return;
  }

  await setupAudio();
  if (disposed) return;
  makeConnection();
  if (command.type === 'offer') {
    for (const kind of ['audio', 'video', 'video']) pc.addTransceiver(kind, { direction: 'sendrecv' });
    setControl(pc.createDataChannel('orbit-media-state'));
  } else {
    await pc.setRemoteDescription({ type: 'offer', sdp: command.sdp });
    const tracks = pc.getTransceivers();
    if (tracks.length !== 3 || tracks[0].receiver.track.kind !== 'audio' ||
        tracks[1].receiver.track.kind !== 'video' || tracks[2].receiver.track.kind !== 'video')
      throw new Error('Unsupported media session');
    for (const track of tracks) track.direction = 'sendrecv';
  }
  [audioSender, cameraSender, screenSender] = pc.getTransceivers().map(track => track.sender);
  updateKeys();
  captureTask = openMicrophone();
  await Promise.race([captureTask, new Promise(resolve => setTimeout(resolve, 850))]);
  if (disposed) return;
  const local = command.type === 'offer' ? await pc.createOffer() : await pc.createAnswer();
  await pc.setLocalDescription(local);
  await waitForCandidates();
  if (!disposed) send(local.type, { sdp: pc.localDescription.sdp });
}

function stop(stream) {
  for (const track of stream?.getTracks() || []) track.stop();
}

async function setVideo(kind) {
  const isScreen = kind === 'screen';
  const sender = isScreen ? screenSender : cameraSender;
  if (!sender || disposed) return;
  const button = byId(kind);
  const old = isScreen ? localDisplay : localCam;
  if (old) { await clearVideo(kind, old); return; }
  button.disabled = true;
  let stream;
  try {
    showProblem('');
    if (isScreen) {
      const full = prefs.quality === '1080';
      stream = await navigator.mediaDevices.getDisplayMedia({
        video: { width: { ideal: full ? 1920 : 1280 }, height: { ideal: full ? 1080 : 720 },
          frameRate: { ideal: full ? 60 : 30, max: full ? 60 : 30 } }, audio: false
      });
    } else {
      const constraints = { width: { ideal: 1280 }, height: { ideal: 720 }, frameRate: { ideal: 30, max: 30 } };
      stream = await navigator.mediaDevices.getUserMedia({
        video: prefs.videoInput ? { ...constraints, deviceId: { exact: prefs.videoInput } } : constraints
      });
    }
    if (disposed) { stop(stream); return; }
    const track = stream.getVideoTracks()[0];
    if (isScreen) track.contentHint = 'detail';
    if (isScreen) {
      const full = prefs.quality === '1080';
      const size = track.getSettings();
      await track.applyConstraints({ width: { max: full ? 1920 : 1280 },
        height: { max: full ? 1080 : 720 }, frameRate: { max: full ? 60 : 30 } }).catch(() => {});
      await sender.replaceTrack(track);
      const parameters = sender.getParameters();
      if (parameters.encodings?.length) {
        parameters.encodings[0].maxBitrate = full ? 7000000 : 3000000;
        parameters.encodings[0].maxFramerate = full ? 60 : 30;
        const resolution = track.getSettings();
        const scale = Math.max(1, (resolution.width || size.width || 0) / (full ? 1920 : 1280),
          (resolution.height || size.height || 0) / (full ? 1080 : 720));
        parameters.encodings[0].scaleResolutionDownBy = scale;
        await sender.setParameters(parameters).catch(() => {});
      }
      localDisplay = stream;
    } else {
      await sender.replaceTrack(track);
      localCam = stream;
    }
    track.addEventListener('ended', () => void clearVideo(kind, stream), { once: true });
    byId(isScreen ? 'localScreen' : 'localCamera').srcObject = stream;
    button.setAttribute('aria-pressed', 'true');
    updateStage();
    publishState();
    void refreshDevices();
  } catch (error) {
    stop(stream);
    if (error?.name !== 'AbortError' && !(isScreen && error?.name === 'NotAllowedError'))
      showProblem(isScreen ? 'Показ экрана недоступен.' : 'Камера недоступна.');
  } finally { button.disabled = false; }
}

async function clearVideo(kind, stream) {
  const isScreen = kind === 'screen';
  if ((isScreen ? localDisplay : localCam) !== stream) return;
  if (isScreen) localDisplay = null; else localCam = null;
  stop(stream);
  byId(isScreen ? 'localScreen' : 'localCamera').srcObject = null;
  byId(kind).setAttribute('aria-pressed', 'false');
  updateStage();
  publishState();
  await (isScreen ? screenSender : cameraSender).replaceTrack(null).catch(() => {});
}

function measure(analyser, buffer) {
  if (!analyser) return 0;
  analyser.getFloatTimeDomainData(buffer);
  let squares = 0;
  for (const value of buffer) squares += value * value;
  return Math.sqrt(squares / buffer.length);
}
const samples = new Float32Array(512);
let lastOverlay = '', overlaySent = 0;
setInterval(() => {
  if (!audioSender || disposed) return;
  const localMuted = !audioSender.track?.enabled || localMicFailed;
  const local = localMuted ? 0 : measure(micMeter, samples);
  const remote = remoteState.muted ? 0 : measure(peerMeter, samples);
  const speaking = local > .025;
  byId('voiceMeter').value = Math.min(1, local * 4);
  byId('voiceOnly').classList.toggle('speaking', speaking || remote > .025);
  const state = { show: prefs.overlay, localSpeaking: speaking, remoteSpeaking: remote > .025,
    localMuted, remoteMuted: remoteState.muted };
  const encoded = JSON.stringify(state);
  if (connected && (lastOverlay !== encoded || performance.now() - overlaySent > 650)) {
    if (prefs.overlay || lastOverlay !== encoded) send('overlay', state);
    lastOverlay = encoded;
    overlaySent = performance.now();
  }
}, 140);

for (const id of controls) {
  const field = byId(id);
  field.addEventListener('change', () => {
    prefs[id] = field.type === 'checkbox' ? field.checked
      : typeof defaults[id] === 'number' ? Number(field.value) : field.value;
    if (id === 'talkKey' || id === 'muteKey') {
      if (prefs.talkKey && prefs.talkKey === prefs.muteKey) {
        const other = id === 'talkKey' ? 'muteKey' : 'talkKey';
        prefs[other] = 0;
        byId(other).value = '0';
      }
      talking = false;
      updateKeys();
      updateMic();
    }
    applyFilter();
    if (id === 'output') void useOutput();
    if (audioSender && ['echo', 'noise', 'input'].includes(id)) captureTask = captureTask.then(openMicrophone);
    send('settings', { value: prefs });
  });
}
byId('options').addEventListener('click', () => {
  const settings = byId('settings');
  settings.hidden = !settings.hidden;
  byId('options').setAttribute('aria-expanded', String(!settings.hidden));
  if (!settings.hidden) void refreshDevices();
});
byId('mute').addEventListener('click', () => { muted = !muted; updateMic(); });
byId('camera').addEventListener('click', () => void setVideo('camera'));
byId('screen').addEventListener('click', () => void setVideo('screen'));
byId('hangup').addEventListener('click', () => send('end'));
byId('enableAudio').addEventListener('click', () => {
  if (context) void context.resume().catch(() => {});
  playRemoteAudio();
});
document.addEventListener('click', () => {
  if (context?.state === 'suspended') void context.resume().catch(() => {});
  if (audio.paused) playRemoteAudio();
});
window.addEventListener('pagehide', () => {
  disposed = true;
  stop(localCam);
  stop(localDisplay);
  stop(microphone);
  stop(micOut?.stream);
  pc?.close();
  if (context) void context.close().catch(() => {});
});

host.addEventListener('message', event => {
  const command = event.data;
  if (command?.type === 'init') configurePreferences(command);
  else if (command?.type === 'key-state') {
    talking = command.talk;
    if (command.toggle) muted = !muted;
    updateMic();
  } else if (['offer', 'answer', 'connect'].includes(command?.type)) {
    active = active.then(() => negotiate(command)).catch(() => send('failed'));
  }
});
send('ready');
