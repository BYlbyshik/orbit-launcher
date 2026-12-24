'use strict';

const host = chrome.webview;
const byId = id => document.getElementById(id);
const send = (type, detail = {}) => host.postMessage({ type, ...detail });
const defaults = {
  input: '', output: '', videoInput: '', noise: '1', gain: 100, pitch: 0, wet: 65,
  talkKey: 0, muteKey: 0, quality: '720', echo: true, overlay: true
};
let prefs = { ...defaults };
let context, audioSetup, microphone, micSource, micFilter, micOut, micMeter, localCam, localDisplay;
let muted = false, talking = false, disposed = false, localMicFailed = false;
let captureTask;
let screenUpdate = Promise.resolve();
const screenModes = { '720': { width: 1280, height: 720, fps: 30, bitrate: 3000000 },
  '1080': { width: 1920, height: 1080, fps: 60, bitrate: 7000000 } };
let personal = false, helpState = 'idle';
const peers = new Map();
const operations = new Map();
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
  personal = message.personal === true;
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
  const track = localTrack();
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
    select.disabled = id === 'output' && typeof HTMLMediaElement.prototype.setSinkId !== 'function';
  }
}

async function useOutput(audio) {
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
    const track = localTrack();
    await Promise.allSettled(Array.from(peers.values(), peer => peer.attachAudio(track)));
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

function localTrack() {
  return micOut?.stream.getAudioTracks()[0] || microphone?.getAudioTracks()[0];
}

function readyMedia() {
  audioSetup ??= setupAudio();
  return audioSetup;
}

class CallPeer {
  constructor(id, name) {
    this.id = id;
    this.name = name;
    this.remote = { muted: true, camera: false, screen: false };
    this.revision = 0;
    this.recovering = false;
    this.repairDescriptionReady = true;
    this.reportedOnline = false;
    this.connection = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle' });
    this.connection.onconnectionstatechange = () => this.connectionChanged();
    this.connection.oniceconnectionstatechange = () => this.connectionChanged();
    this.connection.ontrack = event => this.receiveTrack(event);
    this.connection.ondatachannel = event => {
      if (event.channel.label === 'orbit-media-state') this.setControl(event.channel);
      else event.channel.close();
    };
    this.audio = document.createElement('audio');
    this.audio.autoplay = true;
    document.body.append(this.audio);
    this.tile = document.createElement('figure');
    this.tile.className = 'remote';
    this.tile.dataset.peer = id;
    this.camera = this.video('camera', 'Камера');
    this.screen = this.video('screen', 'Экран');
    this.caption = document.createElement('figcaption');
    this.caption.textContent = name;
    this.tile.append(this.screen, this.camera, this.caption);
    byId('remoteVideos').append(this.tile);
    this.badge = document.createElement('span');
    byId('participants').append(this.badge);
    this.meter = context.createAnalyser();
    this.meter.fftSize = 512;
    this.refresh();
  }

  video(kind, label) {
    const video = document.createElement('video');
    video.dataset.kind = kind;
    video.autoplay = video.playsInline = video.muted = true;
    video.setAttribute('aria-label', label + ' · ' + this.name);
    return video;
  }

  connectionChanged() {
    const transport = this.connection.connectionState;
    const ice = this.connection.iceConnectionState;
    this.connected = transport === 'connected' && (ice === 'connected' || ice === 'completed') &&
      this.repairDescriptionReady;
    if (this.connected) {
      this.recovering = false;
      if (!this.reportedOnline) {
        this.reportedOnline = true;
        send('connected', { peer: this.id, revision: this.revision });
        void useOutput(this.audio);
        this.playAudio();
        this.publish();
      }
    } else {
      this.reportedOnline = false;
      if (transport === 'failed' || ice === 'failed') send('failed', { peer: this.id, revision: this.revision });
      else if (transport === 'disconnected' || ice === 'disconnected') send('disconnected', { peer: this.id, revision: this.revision });
    }
    refreshStage();
  }

  markRecovering() {
    this.recovering = true;
    this.reportedOnline = false;
    refreshStage();
  }

  receiveTrack(event) {
    const index = this.connection.getTransceivers().indexOf(event.transceiver);
    const stream = new MediaStream([event.track]);
    if (event.track.kind === 'audio') {
      this.audio.srcObject = stream;
      this.meterSource?.disconnect();
      this.meterSource = context.createMediaStreamSource(stream);
      this.meterSource.connect(this.meter);
      this.playAudio();
    } else if (index === 1) this.camera.srcObject = stream;
    else if (index === 2) this.screen.srcObject = stream;
    refreshStage();
  }

  playAudio() {
    if (!this.audio.srcObject) return;
    void this.audio.play().then(() => {
      if (context.state === 'running') byId('enableAudio').hidden = true;
    }).catch(() => { if (!disposed) byId('enableAudio').hidden = false; });
  }

  setControl(channel) {
    this.control = channel;
    channel.onopen = () => this.publish();
    channel.onmessage = event => {
      if (typeof event.data !== 'string' || event.data.length > 150) return;
      try {
        const state = JSON.parse(event.data);
        if (typeof state?.muted !== 'boolean' || typeof state.camera !== 'boolean' || typeof state.screen !== 'boolean') return;
        this.remote = state;
        refreshStage();
      } catch { }
    };
  }

  publish(off = !localTrack()?.enabled || localMicFailed) {
    if (this.control?.readyState === 'open')
      this.control.send(JSON.stringify({ muted: off, camera: !!localCam, screen: !!localDisplay }));
  }

  async attachAudio(track) {
    if (this.audioSender && track && this.audioSender.track !== track) await this.audioSender.replaceTrack(track);
  }

  async attachVideo(kind, track) {
    const sender = kind === 'screen' ? this.screenSender : this.cameraSender;
    if (!sender) return;
    if (sender.track !== track) await sender.replaceTrack(track);
    if (kind === 'screen' && track) await this.configureScreen(screenModes[prefs.quality]);
  }

  async configureScreen(mode) {
    const sender = this.screenSender;
    if (!sender?.track) return;
    const parameters = sender.getParameters();
    if (!parameters.encodings?.length) return;
    const resolution = sender.track.getSettings();
    parameters.encodings[0].maxBitrate = peers.size > 2 ? Math.min(mode.bitrate, 2000000) : mode.bitrate;
    parameters.encodings[0].maxFramerate = mode.fps;
    parameters.encodings[0].scaleResolutionDownBy = Math.max(1,
      (resolution.width || 0) / mode.width, (resolution.height || 0) / mode.height);
    await sender.setParameters(parameters).catch(() => {});
  }

  refresh() {
    this.camera.hidden = !this.remote.camera || !this.camera.srcObject;
    this.screen.hidden = !this.remote.screen || !this.screen.srcObject;
    this.tile.hidden = this.camera.hidden && this.screen.hidden;
    this.badge.textContent = this.name + (this.recovering ? ' · переподключение' : this.remote.muted ? ' · микрофон выкл.' : '');
  }

  close() {
    this.connection.onconnectionstatechange = null;
    this.connection.oniceconnectionstatechange = null;
    this.connection.close();
    this.meterSource?.disconnect();
    this.audio.srcObject = null;
    this.audio.remove();
    this.tile.remove();
    this.badge.remove();
  }
}

function publishState(off) {
  for (const peer of peers.values()) peer.publish(off);
}

function refreshStage() {
  const members = Array.from(peers.values());
  for (const peer of members) peer.refresh();
  const remoteVisible = members.some(peer => !peer.tile.hidden);
  byId('participants').hidden = members.length === 0;
  byId('remoteVideos').hidden = !remoteVisible;
  byId('localCamera').hidden = !localCam;
  byId('localScreen').hidden = !localDisplay;
  byId('voiceOnly').hidden = !!localCam || !!localDisplay || remoteVisible;
  const connected = members.filter(peer => peer.connected && !peer.recovering).length;
  const recovering = members.some(peer => peer.recovering);
  description(connected ? 'На связи · ' + (connected + 1)
    : recovering ? 'Восстанавливаем связь…' : 'Ожидаем подключения…');
  byId('askHelp').hidden = !personal || !connected || helpState !== 'idle';
}

function waitForCandidates(pc) {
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

function directHostCandidates(sdp, address) {
  // A VPN may carry the authenticated IPv4 route without carrying local-name multicast.
  // Keep the advertised candidates and also give ICE the known address of the same peer.
  if (!/^(?:\d{1,3}\.){3}\d{1,3}$/.test(address || '') || address.split('.').some(part => Number(part) > 255))
    return sdp;
  let added = 0;
  return sdp.split('\r\n').flatMap(line => {
    if (!line.startsWith('a=candidate:') || added >= 8) return [line];
    const fields = line.split(' ');
    if (fields[1] !== '1' || fields[2]?.toLowerCase() !== 'udp' ||
        !fields[4]?.endsWith('.local') || fields[6] !== 'typ' || fields[7] !== 'host') return [line];
    fields[0] = 'a=candidate:orbit' + (++added);
    fields[3] = String(Math.max(1, Number(fields[3]) - 1));
    fields[4] = address;
    return [line, fields.join(' ')];
  }).join('\r\n');
}

async function negotiate(command) {
  if (command.type === 'connect') {
    await peers.get(command.peer)?.connection.setRemoteDescription({ type: 'answer', sdp: directHostCandidates(command.sdp, command.address) });
    return;
  }
  if (peers.has(command.peer) || peers.size >= 7) return;
  await readyMedia();
  if (disposed || peers.size >= 7) return;
  const peer = new CallPeer(command.peer, command.name);
  peers.set(command.peer, peer);
  const pc = peer.connection;
  if (command.type === 'offer') {
    for (const kind of ['audio', 'video', 'video']) pc.addTransceiver(kind, { direction: 'sendrecv' });
    peer.setControl(pc.createDataChannel('orbit-media-state'));
  } else {
    await pc.setRemoteDescription({ type: 'offer', sdp: directHostCandidates(command.sdp, command.address) });
    const tracks = pc.getTransceivers();
    if (tracks.length !== 3 || tracks[0].receiver.track.kind !== 'audio' ||
        tracks[1].receiver.track.kind !== 'video' || tracks[2].receiver.track.kind !== 'video')
      throw new Error('Unsupported media session');
    for (const track of tracks) track.direction = 'sendrecv';
  }
  [peer.audioSender, peer.cameraSender, peer.screenSender] = pc.getTransceivers().map(track => track.sender);
  updateKeys();
  captureTask ??= openMicrophone();
  await Promise.race([captureTask, new Promise(resolve => setTimeout(resolve, 850))]);
  if (disposed) return;
  await Promise.allSettled([peer.attachAudio(localTrack()), peer.attachVideo('camera', localCam?.getVideoTracks()[0] ?? null),
    peer.attachVideo('screen', localDisplay?.getVideoTracks()[0] ?? null)]);
  const local = command.type === 'offer' ? await pc.createOffer() : await pc.createAnswer();
  await pc.setLocalDescription(local);
  await waitForCandidates(pc);
  if (!disposed && peers.get(command.peer) === peer) send(local.type, { peer: command.peer, sdp: pc.localDescription.sdp });
}

async function repair(command) {
  const peer = peers.get(command.peer);
  const revision = command.revision;
  if (!peer || !Number.isSafeInteger(revision) || revision <= 0) return;
  const pc = peer.connection;
  if (command.type === 'repair-connect') {
    if (revision !== peer.revision || pc.signalingState !== 'have-local-offer') return;
    await pc.setRemoteDescription({ type: 'answer', sdp: directHostCandidates(command.sdp, command.address) });
    peer.repairDescriptionReady = true;
    peer.connectionChanged();
    return;
  }

  if (revision <= peer.revision) return;
  peer.revision = revision;
  peer.repairDescriptionReady = false;
  peer.markRecovering();
  let local;
  if (command.type === 'repair-offer') {
    if (pc.signalingState === 'have-local-offer') await pc.setLocalDescription({ type: 'rollback' });
    local = await pc.createOffer({ iceRestart: true });
  } else {
    await pc.setRemoteDescription({ type: 'offer', sdp: directHostCandidates(command.sdp, command.address) });
    local = await pc.createAnswer();
  }
  await pc.setLocalDescription(local);
  await waitForCandidates(pc);
  if (!disposed && peers.get(command.peer) === peer) {
    send('repair-' + local.type, { peer: command.peer, revision, sdp: pc.localDescription.sdp });
    if (local.type === 'answer') {
      peer.repairDescriptionReady = true;
      peer.connectionChanged();
    }
  }
}

function dropPeer(id) {
  const peer = peers.get(id);
  if (!peer) return;
  peers.delete(id);
  peer.close();
  refreshStage();
}

function assistanceStatus(message) {
  helpState = message.state;
  const launch = helpState === 'host' || helpState === 'helper';
  byId('assistanceStatus').textContent = message.caption;
  byId('assistance').hidden = helpState === 'idle' && !message.caption;
  byId('assistanceNotice').hidden = !launch;
  byId('acceptHelp').hidden = helpState !== 'invited';
  byId('launchHelp').hidden = !launch;
  byId('closeHelp').textContent = helpState === 'idle' ? 'Готово' : 'Отозвать запрос';
  refreshStage();
}

function stop(stream) {
  for (const track of stream?.getTracks() || []) track.stop();
}

function applyScreenMode(track, mode) {
  return track.applyConstraints({ width: { ideal: mode.width, max: mode.width },
    height: { ideal: mode.height, max: mode.height }, frameRate: { ideal: mode.fps, max: mode.fps } }).catch(() => {});
}

async function changeScreenMode() {
  const track = localDisplay?.getVideoTracks()[0];
  if (!track || track.readyState !== 'live') return;
  const mode = screenModes[prefs.quality];
  await applyScreenMode(track, mode);
  if (!disposed && localDisplay?.getVideoTracks()[0] === track)
    await Promise.allSettled(Array.from(peers.values(), peer => peer.configureScreen(mode)));
}

async function setVideo(kind) {
  const isScreen = kind === 'screen';
  if (!peers.size || disposed) return;
  const button = byId(kind);
  const old = isScreen ? localDisplay : localCam;
  if (old) { await clearVideo(kind, old); return; }
  button.disabled = true;
  let stream;
  try {
    showProblem('');
    if (isScreen) {
      const mode = screenModes[prefs.quality];
      stream = await navigator.mediaDevices.getDisplayMedia({
        video: { width: { ideal: mode.width }, height: { ideal: mode.height },
          frameRate: { ideal: mode.fps, max: mode.fps } }, audio: false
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
      await applyScreenMode(track, screenModes[prefs.quality]);
      if (disposed || track.readyState !== 'live') { stop(stream); return; }
      localDisplay = stream;
    } else localCam = stream;
    await Promise.allSettled(Array.from(peers.values(), peer => peer.attachVideo(kind, track)));
    track.addEventListener('ended', () => void clearVideo(kind, stream), { once: true });
    byId(isScreen ? 'localScreen' : 'localCamera').srcObject = stream;
    button.setAttribute('aria-pressed', 'true');
    refreshStage();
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
  refreshStage();
  publishState();
  await Promise.allSettled(Array.from(peers.values(), peer => peer.attachVideo(kind, null)));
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
  if (!peers.size || disposed) return;
  const localMuted = !localTrack()?.enabled || localMicFailed;
  const local = localMuted ? 0 : measure(micMeter, samples);
  const localSpeaking = local > .025;
  const statuses = [];
  for (const peer of peers.values()) {
    const speaking = !peer.remote.muted && measure(peer.meter, samples) > .025;
    peer.badge.classList.toggle('speaking', speaking);
    if (peer.connected) statuses.push({ id: peer.id, muted: peer.remote.muted, speaking });
  }
  byId('voiceMeter').value = Math.min(1, local * 4);
  byId('voiceOnly').classList.toggle('speaking', localSpeaking || statuses.some(peer => peer.speaking));
  const state = { show: prefs.overlay, localSpeaking, localMuted, peers: statuses };
  const encoded = JSON.stringify(state);
  if (lastOverlay !== encoded || prefs.overlay && performance.now() - overlaySent > 650) {
    send('overlay', state);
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
    if (id === 'output') for (const peer of peers.values()) void useOutput(peer.audio);
    if (id === 'quality') screenUpdate = screenUpdate.then(changeScreenMode);
    if (peers.size && ['echo', 'noise', 'input'].includes(id)) captureTask = (captureTask || Promise.resolve()).then(openMicrophone);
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
byId('askHelp').addEventListener('click', () => send('ask-help'));
byId('acceptHelp').addEventListener('click', () => send('accept-help'));
byId('launchHelp').addEventListener('click', () => send('launch-help'));
byId('closeHelp').addEventListener('click', () => {
  if (helpState === 'idle') byId('assistance').hidden = true;
  else send('close-help');
});
byId('enableAudio').addEventListener('click', () => {
  if (context) void context.resume().catch(() => {});
  for (const peer of peers.values()) peer.playAudio();
});
document.addEventListener('click', () => {
  if (context?.state === 'suspended') void context.resume().catch(() => {});
  for (const peer of peers.values()) if (peer.audio.paused) peer.playAudio();
});
window.addEventListener('pagehide', () => {
  disposed = true;
  stop(localCam);
  stop(localDisplay);
  stop(microphone);
  stop(micOut?.stream);
  for (const peer of peers.values()) peer.close();
  if (context) void context.close().catch(() => {});
});

host.addEventListener('message', event => {
  const command = event.data;
  if (command?.type === 'init') configurePreferences(command);
  else if (command?.type === 'assistance' && personal) assistanceStatus(command);
  else if (command?.type === 'key-state') {
    talking = command.talk;
    if (command.toggle) muted = !muted;
    updateMic();
  } else if (typeof command?.peer === 'string') {
    const id = command.peer;
    const previous = operations.get(id) || Promise.resolve();
    const next = previous.then(() => {
      if (command.type === 'drop') dropPeer(id);
      else if (command.type === 'reconnecting') peers.get(id)?.markRecovering();
      else if (['offer', 'answer', 'connect'].includes(command.type)) return negotiate(command);
      else if (['repair-offer', 'repair-answer', 'repair-connect'].includes(command.type)) return repair(command);
    }).catch(() => send('failed', { peer: id, revision: command.revision || 0 }));
    operations.set(id, next);
    void next.then(() => { if (operations.get(id) === next) operations.delete(id); });
  }
});
send('ready');
