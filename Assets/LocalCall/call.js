'use strict';

const host = chrome.webview;
const byId = id => document.getElementById(id);
const send = (type, detail = {}) => host.postMessage({ type, ...detail });
const defaults = {
  input: '', output: '', videoInput: '', noise: '1', noiseThreshold: -38, gain: 100, pitch: 0, wet: 65,
  talkKey: 0, muteKey: 0, quality: '720', screenPriority: 'auto', screenPreview: true, echo: true,
  overlay: true, overlayMonitor: 'active', overlayCorner: 'top-right', overlayMode: 'all', overlayScale: 100, overlayOpacity: 95,
  screenVolume: 32, screenBackground: false, voiceVolumes: {},
  ...callLayoutDefaults
};
let prefs = { ...defaults };
let context, audioSetup, microphone, micSource, micFilter, micOut, micMeter, localCam, localDisplay;
let muted = false, disposed = false, capturingMic = false;
let talkUntil = 0;
const deviceProblems = new Map();
const videoRequests = new Map();
const videoCommits = new Map();
let captureTask, micRequest = 0, retryOnDeviceChange = false;
let deviceListRevision = 0, deviceChangeRevision = 0, deviceChangeTimer, checkedOutput;
let checkingOutput = false;
let screenUpdate = Promise.resolve();
let screenRevision = 0;
let screenSizeTimer;
let watchedScreenSize;
let settingsOnly = false, reportedMute = false;
let voiceTest, voiceTransmission, phoneMic, phoneCamera, phoneDisplay;
let editingShortcut = null;
const shortcutFields = ['talkKey', 'muteKey'];
const shortcutModifiers = { Control: 0x100, Alt: 0x200, Shift: 0x400 };
const peers = new Map();
const phoneVoice = new CallPhoneVoice(send, () => peers.values(), usePhoneVoice, usePhoneCamera, videoForPhone, usePhoneScreen,
  id => peers.get(id ?? presentingPeer), () => refreshStage());
const operations = new Map();
const screenChoices = new Map();
let presentingPeer = null, volumePeer = null;
const layoutControls = Object.keys(callLayoutDefaults);
const overlayControls = ['overlay', 'overlayMonitor', 'overlayCorner', 'overlayMode', 'overlayScale', 'overlayOpacity'];
const voiceRanges = ['gain', 'pitch', 'wet', 'noiseThreshold'];
const controls = ['input', 'output', 'videoInput', 'noise', ...voiceRanges, 'quality', 'screenPriority', 'screenPreview', 'echo',
  'screenVolume', 'screenBackground', ...overlayControls, ...layoutControls];
const callActions = new CallActions(byId, document, tab => {
  if (tab !== 'callTabVoice') voiceTest?.stop();
});

function avatarInitial(name) {
  return Array.from(name || '')[0]?.toLocaleUpperCase() || '●';
}

function description(text) {
  const status = byId('status');
  if (status.textContent !== text) status.textContent = text;
}

function showProblem(kind, text = '') {
  if ((deviceProblems.get(kind) || '') === text) return;
  if (text) deviceProblems.set(kind, text);
  else deviceProblems.delete(kind);
  const notices = byId('problem');
  notices.hidden = !deviceProblems.size;
  notices.replaceChildren(...Array.from(deviceProblems.values(), message => {
    const row = document.createElement('li');
    row.textContent = message;
    return row;
  }));
  updateMicRetry();
}

function updateMicRetry() {
  const retry = byId('retryMic');
  retry.hidden = settingsOnly || !deviceProblems.has('input');
  retry.disabled = capturingMic;
  callActions.updateDeviceNotice();
}

let audioHint, reportedPause = false;
function showAudioEnable(show) {
  byId('enableAudio').hidden = !show;
  callActions.updateDeviceNotice();
  if (settingsOnly || disposed) return;
  if (!show) {
    clearTimeout(audioHint);
    audioHint = undefined;
    if (reportedPause) send('audio-paused', { show: false });
    reportedPause = false;
  } else if (audioHint === undefined && !reportedPause) {
    // Ignore the short suspended state while the Web Audio graph is being built.
    audioHint = setTimeout(() => {
      audioHint = undefined;
      if (disposed || byId('enableAudio').hidden) return;
      reportedPause = true;
      send('audio-paused', { show: true });
    }, 1400);
  }
}

function readVoiceVolumes(stored) {
  return Object.fromEntries(Object.entries(stored ?? {}).filter(([id, value]) =>
    /^[0-9a-f]{64}$/i.test(id) && Number.isInteger(value) && value >= 0 && value <= 200).slice(-32));
}

function showParticipantVolume(peer, anchor) {
  const panel = byId('participantVolume');
  if (panel.matches(':popover-open') && volumePeer === peer) { panel.hidePopover(); return; }
  volumePeer = peer;
  byId('participantVolumeName').textContent = peer.name;
  byId('participantVolumeLevel').value = peer.voiceVolume;
  byId('participantVolumeValue').textContent = peer.voiceVolume + '%';
  if (!panel.matches(':popover-open')) panel.showPopover();

  const bounds = anchor.getBoundingClientRect();
  const left = Math.max(8, Math.min(bounds.right - panel.offsetWidth, innerWidth - panel.offsetWidth - 8));
  const bottom = innerHeight - panel.offsetHeight - 8;
  const top = bounds.bottom + 5 > bottom ? bounds.top - panel.offsetHeight - 5 : bounds.bottom + 5;
  panel.style.left = left + 'px';
  panel.style.top = Math.max(8, Math.min(top, bottom)) + 'px';
  byId('participantVolumeLevel').focus();
}

function saveParticipantVolume(peer) {
  const next = { ...prefs.voiceVolumes };
  delete next[peer.id];
  if (peer.voiceVolume !== 100) next[peer.id] = peer.voiceVolume;
  prefs.voiceVolumes = readVoiceVolumes(next);
  send('settings', { value: prefs });
}

function readPrefs(stored) {
  const match = (key, values) => values.includes(stored?.[key]) ? stored[key] : defaults[key];
  const bounded = (key, low, high) =>
    Number.isInteger(stored?.[key]) && stored[key] >= low && stored[key] <= high ? stored[key] : defaults[key];
  const device = key => typeof stored?.[key] === 'string' && stored[key].length <= 256 ? stored[key] : '';
  const flag = key => typeof stored?.[key] === 'boolean' ? stored[key] : defaults[key];
  return {
    input: device('input'), output: device('output'), videoInput: device('videoInput'),
    noise: match('noise', ['0', '1', '2', '3']), noiseThreshold: bounded('noiseThreshold', -60, -24),
    quality: match('quality', ['720', '1080']),
    screenPriority: match('screenPriority', ['auto', 'motion', 'detail']), screenPreview: flag('screenPreview'),
    screenVolume: bounded('screenVolume', 0, 100), screenBackground: flag('screenBackground'),
    gain: bounded('gain', 0, 200), pitch: bounded('pitch', -8, 8), wet: bounded('wet', 0, 100),
    talkKey: shortcutValue(stored?.talkKey),
    muteKey: shortcutValue(stored?.muteKey),
    echo: flag('echo'), overlay: flag('overlay'),
    overlayMonitor: match('overlayMonitor', ['active', 'call']),
    overlayCorner: match('overlayCorner', ['top-left', 'top-right', 'bottom-left', 'bottom-right']),
    overlayMode: match('overlayMode', ['all', 'speakers']),
    overlayScale: bounded('overlayScale', 75, 125),
    overlayOpacity: bounded('overlayOpacity', 55, 100),
    voiceVolumes: readVoiceVolumes(stored?.voiceVolumes),
    ...readCallLayout(stored)
  };
}

function configurePreferences(message) {
  prefs = readPrefs(message.settings);
  settingsOnly = message.settingsOnly === true;
  if (prefs.talkKey && prefs.talkKey === prefs.muteKey) prefs.muteKey = 0;
  document.documentElement.dataset.scheme = message.light ? 'light' : 'dark';
  document.querySelector('main').classList.toggle('settings-only', settingsOnly);
  for (const [key, color] of Object.entries(message.palette)) document.documentElement.style.setProperty('--' + key, color);
  byId('peer').textContent = message.remoteName;
  byId('avatar').textContent = avatarInitial(message.remoteName);
  byId('localParticipantName').textContent = message.localName || 'Вы';
  byId('localParticipantAvatar').textContent = avatarInitial(message.localName);
  updateShortcutFields();
  callActions.apply(prefs, settingsOnly);
  callActions.selectSettings(settingsOnly ? 'callTabVoice' : 'callTabToolbar');
  if (settingsOnly) {
    document.querySelector('.stage').hidden = true;
    byId('avatar').hidden = true;
    byId('options').hidden = true;
    byId('qualityToggle').hidden = true;
    byId('callControls').hidden = true;
    description('Эти настройки применяются при следующем звонке.');
    voiceTest ??= new VoiceTest(() => prefs);
    showOptions(true);
  }
  for (const id of controls) {
    const control = byId(id);
    if (control.type === 'checkbox') control.checked = prefs[id];
    else if (!['input', 'output', 'videoInput'].includes(id)) control.value = prefs[id];
    if (control.type === 'range') updateRange(control);
  }
  updateOverlayControls();
  updateScreenMixer();
  byId('noiseThresholdSetting').hidden = prefs.noise !== '2';
}

function updateRange(field) {
  const unit = field.id === 'noiseThreshold' ? ' дБ' : field.id === 'pitch' ? '' : '%';
  byId(field.id + 'Value').textContent = field.value + unit;
}

function shortcutValue(value) {
  if (!Number.isInteger(value) || value <= 0 || value > 0x7FF) return 0;
  const key = value & 0xFF;
  const allowed = key === 0x20 || key >= 0x30 && key <= 0x39 || key >= 0x41 && key <= 0x5A ||
    key >= 0x60 && key <= 0x69 || key >= 0x70 && key <= 0x87;
  return allowed && !(key === 0x73 && (value & shortcutModifiers.Alt)) ? value : 0;
}

function shortcutText(value) {
  if (!value) return 'Выкл.';
  const key = value & 0xFF;
  const label = key === 0x20 ? 'Пробел' : key >= 0x70 ? 'F' + (key - 0x6F)
    : key >= 0x60 ? 'Num ' + (key - 0x60) : String.fromCharCode(key);
  return [value & shortcutModifiers.Control ? 'Ctrl' : '', value & shortcutModifiers.Alt ? 'Alt' : '',
    value & shortcutModifiers.Shift ? 'Shift' : '', label].filter(Boolean).join(' + ');
}

function shortcutFromEvent(event) {
  let key = 0;
  if (/^Numpad[0-9]$/.test(event.code)) key = 0x60 + Number(event.code.at(-1));
  else if (/^Key[A-Z]$/.test(event.code)) key = /^[a-z]$/i.test(event.key)
    ? event.key.toUpperCase().charCodeAt(0) : event.code.charCodeAt(3);
  else if (/^Digit[0-9]$/.test(event.code)) key = event.code.charCodeAt(5);
  else if (/^F(?:[1-9]|1\d|2[0-4])$/.test(event.code)) key = 0x6F + Number(event.code.slice(1));
  else if (event.code === 'Space') key = 0x20;
  if (!key || event.metaKey) return 0;
  return shortcutValue(key | (event.ctrlKey ? shortcutModifiers.Control : 0) |
    (event.altKey ? shortcutModifiers.Alt : 0) | (event.shiftKey ? shortcutModifiers.Shift : 0));
}

function updateShortcutFields() {
  for (const id of shortcutFields) {
    const button = byId(id);
    const editing = editingShortcut === id;
    button.toggleAttribute('data-editing', editing);
    button.textContent = editing ? 'Нажмите сочетание' : shortcutText(prefs[id]);
  }
}

function editShortcut(id) {
  editingShortcut = id;
  talkUntil = 0;
  updateShortcutFields();
  updateKeys();
  updateMic();
}

function saveShortcut(id, value) {
  prefs[id] = value;
  const other = id === 'talkKey' ? 'muteKey' : 'talkKey';
  if (value && prefs[other] === value) prefs[other] = 0;
  editShortcut(null);
  send('settings', { value: prefs });
}

function updateKeys() {
  if (!settingsOnly) send('keys', { talk: prefs.talkKey, mute: prefs.muteKey, editing: editingShortcut !== null });
}

function updateMic() {
  const input = voiceInput();
  const available = !!input;
  const requiresKey = prefs.talkKey && !phoneMic;
  const wanted = peers.size > 0 && !muted && (!requiresKey || talkUntil > Date.now());
  const on = voiceTransmission?.update(input, localTrack(), wanted, requiresKey ? talkUntil : 0) ?? false;
  showProblem('ptt', prefs.talkKey && voiceTransmission && !voiceTransmission.port
    ? 'Говорить по кнопке недоступно. Голосовой фильтр не запустился.' : '');
  const button = byId('mute');
  button.setAttribute('aria-pressed', String(muted));
  const label = muted ? 'Микрофон выкл.' : 'Микрофон';
  const hint = !available && deviceProblems.has('input') ? 'Микрофон недоступен'
    : !muted && requiresKey ? 'Говорить по кнопке ' + shortcutText(prefs.talkKey) : label;
  button.setAttribute('aria-label', hint);
  button.title = hint;
  byId('muteIcon').textContent = muted || !available ? '\uEC54' : '\uE720';
  byId('muteLabel').textContent = label;
  if (!settingsOnly && muted !== reportedMute) {
    reportedMute = muted;
    send('mute-state', { localMuted: muted });
  }
  publishState(!on);
}

function toggleMute() {
  muted = !muted;
  updateMic();
}

async function setupAudio() {
  if (context) return;
  context = new AudioContext({ latencyHint: 'interactive', sampleRate: 48000 });
  const audioReady = () => { if (!disposed) showAudioEnable(context.state !== 'running'); };
  showAudioEnable(context.state !== 'running');
  context.addEventListener('statechange', audioReady);
  void context.resume().then(audioReady).catch(() => {});
  micMeter = context.createAnalyser();
  micMeter.fftSize = 512;

  try {
    micFilter = await createVoiceFilter(context, false);
    const destination = context.createMediaStreamDestination();
    destination.stream.getAudioTracks()[0].enabled = false;
    micFilter.connect(micMeter);
    micMeter.connect(destination);
    micOut = destination;
    applyFilter();
  } catch {
    showProblem('filter', 'Фильтр голоса недоступен. Можно использовать микрофон без эффекта.');
  }
  voiceTransmission = new VoiceTransmission(micOut ? micFilter.port : null, open => {
    if (!open) talkUntil = 0;
    publishState(!open);
  });
}

async function createVoiceFilter(audioContext, transmitting = true) {
  const denoise = audioContext.sampleRate === 48000 && await audioContext.audioWorklet.addModule('/voice-denoise.js')
    .then(() => true, () => false);
  await audioContext.audioWorklet.addModule('/voice-filter.js');
  const filter = new AudioWorkletNode(audioContext, 'orbit-voice-filter', {
    channelCount: 1, channelCountMode: 'explicit', numberOfOutputs: 1, outputChannelCount: [1],
    processorOptions: { transmitting }
  });
  filter.orbitDenoise = denoise;
  return filter;
}

function applyVoiceFilter(filter, values) {
  if (!filter) return;
  for (const [name, value] of Object.entries({
    pitch: values.pitch, wet: values.wet / 100, gain: values.gain / 100, gate: values.noise === '2' ? 1 : 0,
    denoise: values.noise === '3' && filter.orbitDenoise ? 1 : 0,
    threshold: Math.pow(10, values.noiseThreshold / 20)
  })) filter.parameters.get(name).value = value;
}

function applyFilter() {
  applyVoiceFilter(micFilter, prefs);
  if (context) showProblem('denoise', prefs.noise === '3' && !micFilter?.orbitDenoise
    ? 'RNNoise недоступен. Используется обычное шумоподавление.' : '');
  voiceTest?.updateFilter();
}

function browserNoise(values, filter) {
  return values.noise !== '0' && !(values.noise === '3' && filter?.orbitDenoise);
}

function microphoneConstraints(values, filter) {
  const constraints = {
    echoCancellation: values.echo, noiseSuppression: browserNoise(values, filter), autoGainControl: false, channelCount: 1
  };
  return values.input ? { ...constraints, deviceId: { exact: values.input } } : constraints;
}

async function refreshDevices() {
  const revision = ++deviceListRevision;
  const devices = await navigator.mediaDevices.enumerateDevices().catch(() => null);
  if (!devices || disposed || revision !== deviceListRevision) return devices;
  for (const [id, kind, title] of [
    ['input', 'audioinput', 'Микрофон'], ['output', 'audiooutput', 'Динамики'], ['videoInput', 'videoinput', 'Камера']
  ]) {
    const select = byId(id);
    select.replaceChildren(new Option('По умолчанию', ''));
    const matches = devices.filter(device => device.kind === kind && device.deviceId && device.deviceId !== 'default');
    for (const [i, device] of matches.entries()) select.add(new Option(device.label || title + ' ' + (i + 1), device.deviceId));
    if (prefs[id] && !matches.some(device => device.deviceId === prefs[id])) {
      const unavailable = new Option('Выбранное устройство недоступно', prefs[id]);
      unavailable.disabled = true;
      select.add(unavailable);
    }
    select.value = prefs[id];
    select.disabled = id === 'output' && typeof HTMLMediaElement.prototype.setSinkId !== 'function';
  }
  return devices;
}

function updateOutputProblem() {
  const unavailable = Array.from(peers.values()).some(peer => peer.output.unavailable || peer.screenOutput.unavailable);
  showProblem('output', unavailable ? 'Выбранное устройство вывода недоступно. Подключите его или выберите другое в настройках.' : '');
}

function selectCallOutput(peer) {
  const device = prefs.output;
  const outputs = [peer.output, peer.screenOutput];
  if (phoneMic || device && checkingOutput) {
    for (const output of outputs) output.pause();
    return;
  }
  for (const output of outputs) void output.select(device, device === checkedOutput?.device && checkedOutput.missing);
}

function devicesChanged() {
  if (disposed) return;
  const revision = ++deviceChangeRevision;
  clearTimeout(deviceChangeTimer);
  checkingOutput = true;
  if (prefs.output) for (const peer of peers.values()) {
    peer.output.pause();
    peer.screenOutput.pause();
  }
  deviceChangeTimer = setTimeout(async () => {
    const devices = await refreshDevices();
    if (disposed || revision !== deviceChangeRevision) return;
    checkingOutput = false;
    checkedOutput = devices && prefs.output ? {
      device: prefs.output,
      missing: !devices.some(device => device.kind === 'audiooutput' && device.deviceId === prefs.output)
    } : undefined;
    for (const peer of peers.values())
      if (prefs.output || peer.output.unavailable || peer.screenOutput.unavailable) selectCallOutput(peer);
    if (retryOnDeviceChange && !captureTask && devices?.some(device =>
      device.kind === 'audioinput' && (!prefs.input || device.deviceId === prefs.input)))
      void queueMicrophone();
  }, 250);
}

function queueMicrophone() {
  if (phoneMic) return Promise.resolve();
  const request = ++micRequest;
  const constraints = microphoneConstraints(prefs, micFilter);
  const current = (captureTask || Promise.resolve()).then(() => openMicrophone(request, constraints))
    .finally(() => { if (captureTask === current) captureTask = null; });
  captureTask = current;
  return current;
}

async function openMicrophone(request, constraints) {
  if (request !== micRequest || !navigator.mediaDevices?.getUserMedia || disposed || !context || !peers.size) return;
  let next;
  capturingMic = true;
  updateMicRetry();
  try {
    next = await navigator.mediaDevices.getUserMedia({ audio: constraints });
    if (request !== micRequest || disposed || !peers.size) { stop(next); return; }
    const input = liveTrack(next, 'audio');
    if (!input) throw new Error('No live microphone track');
    input.enabled = false;
    const source = context.createMediaStreamSource(next);
    if (micOut) source.connect(micFilter);
    else if (micMeter) source.connect(micMeter);
    const previous = microphone;
    micSource?.disconnect();
    micSource = source;
    microphone = next;
    input.addEventListener('ended', () => {
      if (microphone !== next || disposed) return;
      micSource?.disconnect();
      micSource = null;
      microphone = null;
      stop(next);
      retryOnDeviceChange = true;
      showProblem('input', 'Микрофон отключился. Подключите его снова или выберите другой в настройках.');
      updateMic();
      void refreshDevices();
    }, { once: true });
    stop(previous);
    retryOnDeviceChange = false;
    showProblem('input');
    updateMic();
    const track = localTrack();
    await Promise.allSettled(Array.from(peers.values(), peer => peer.attachAudio(track)));
    void refreshDevices();
  } catch (error) {
    stop(next);
    if (request !== micRequest || disposed || !peers.size) return;
    retryOnDeviceChange = error?.name === 'NotFoundError' || error?.name === 'NotReadableError';
    showProblem('input', liveTrack(microphone, 'audio')
      ? 'Выбранный микрофон недоступен. Используется предыдущее устройство.'
      : 'Микрофон недоступен. Проверьте устройство или выберите другое в настройках.');
    updateMic();
  } finally {
    capturingMic = false;
    updateMicRetry();
  }
}

function liveTrack(stream, kind) {
  return stream?.getTracks().find(track => track.kind === kind && track.readyState === 'live');
}

function voiceInput() {
  return liveTrack(phoneMic ?? microphone, 'audio');
}

function localTrack() {
  return micOut?.stream.getAudioTracks()[0] || voiceInput();
}

function usePhoneVoice(stream) {
  if (stream) {
    ++micRequest;
    micSource?.disconnect();
    stop(microphone);
    microphone = null;
    micSource = context.createMediaStreamSource(stream);
    micSource.connect(micOut ? micFilter : micMeter);
    retryOnDeviceChange = false;
    showProblem('input');
  } else {
    micSource?.disconnect();
    micSource = null;
  }

  phoneMic = stream;
  muted = true;
  talkUntil = 0;
  byId('returnPhoneAudio').hidden = !stream;
  for (const peer of peers.values()) {
    selectCallOutput(peer);
    if (peer.output.pending) void peer.output.pending.then(() => peer.playAudio());
    void peer.attachAudio(localTrack()).catch(() => {});
  }
  updateMic();
  if (!stream && !disposed && peers.size) void queueMicrophone();
}

function readyMedia() {
  audioSetup ??= setupAudio();
  return audioSetup;
}

let expandedScreen = null;
let windowVisible = true;

function callVisible() {
  // A minimized WPF composition control may still report a visible document.
  return windowVisible && !document.hidden;
}

function screenViewer(frame, video, changed = () => {}) {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'quiet screen-expand';
  const icon = document.createElement('span');
  icon.className = 'icon';
  icon.setAttribute('aria-hidden', 'true');
  button.append(icon);
  frame.append(button);

  function sync() {
    const active = expandedScreen === frame;
    const label = active ? 'Свернуть просмотр' : 'Открыть показ';
    button.hidden = video.hidden && !active;
    if (button.getAttribute('aria-label') === label) return;
    button.title = active ? label + ' (Esc)' : label;
    button.setAttribute('aria-label', label);
    icon.textContent = active ? '\uE73F' : '\uE740';
  }

  function setExpanded(active) {
    expandedScreen = active ? frame : null;
    frame.toggleAttribute('data-expanded', active);
    send('screen-view', { show: active });
    sync();
    // Expanding any screen covers all the other feeds, including remote cameras.
    refreshStage();
    changed();
    button.focus({ preventScroll: true });
  }

  function toggle() {
    if (expandedScreen === frame) setExpanded(false);
    else if (!video.hidden && !expandedScreen) setExpanded(true);
  }

  video.addEventListener('click', toggle);
  button.addEventListener('click', toggle);
  sync();
  return available => {
    if (!available && expandedScreen === frame) setExpanded(false);
    sync();
  };
}

document.addEventListener('keydown', event => {
  if (!expandedScreen || (event.key !== 'Escape' && event.key !== 'Tab')) return;
  event.preventDefault();
  const button = expandedScreen.querySelector('.screen-expand');
  if (event.key === 'Escape') button.click();
  else {
    const controls = Array.from(expandedScreen.querySelectorAll('button:not(:disabled), input:not(:disabled)')).filter(field => field.getClientRects().length);
    let index = controls.indexOf(document.activeElement);
    if (index < 0) index = event.shiftKey ? 0 : -1;
    controls[(index + (event.shiftKey ? -1 : 1) + controls.length) % controls.length]?.focus({ preventScroll: true });
  }
}, true);

const localScreenViewer = screenViewer(byId('localScreenFrame'), byId('localScreen'));

class CallPeer {
  constructor(id, name, generation, ice) {
    this.id = id;
    this.name = name;
    this.generation = generation;
    this.voiceVolume = prefs.voiceVolumes[id] ?? 100;
    this.remote = { muted: true, camera: false, screen: false, receivingScreen: true, watchingScreen: false };
    this.receivingScreen = true;
    this.revision = 0;
    this.recovering = false;
    this.repairDescriptionReady = true;
    this.connected = false;
    this.reportedOnline = false;
    this.openConnection(ice);
    this.audio = document.createElement('audio');
    this.audio.autoplay = true;
    this.output = new CallOutput(this.audio, () => {
      updateOutputProblem();
      this.playAudio();
    });
    this.screenAudio = document.createElement('audio');
    this.screenAudio.volume = screenAudioLevel;
    this.screenOutput = new CallOutput(this.screenAudio, () => {
      updateOutputProblem();
      this.playScreenAudio();
    });
    this.screenAudioChanges = Promise.resolve();
    document.body.append(this.audio, this.screenAudio);
    this.tile = document.createElement('figure');
    this.tile.className = 'remote';
    this.tile.dataset.peer = id;
    this.screenSlot = this.videoSlot('screen', 'Экран');
    this.cameraSlot = this.videoSlot('camera', 'Камера');
    this.cameraSize = observeCallCamera(this.cameraSlot.frame, small => {
      if (peers.get(this.id) !== this) return;
      this.smallTile = small;
      this.publish();
    });
    this.caption = document.createElement('figcaption');
    this.caption.textContent = name;
    this.tile.append(this.screenSlot.frame, this.cameraSlot.frame, this.caption);
    byId('remoteVideos').append(this.tile);
    this.badge = document.createElement('div');
    this.badge.className = 'participant';
    const avatar = document.createElement('span');
    avatar.className = 'participant-avatar';
    avatar.setAttribute('aria-hidden', 'true');
    avatar.textContent = avatarInitial(name);
    const details = document.createElement('div');
    details.className = 'participant-details';
    const participantName = document.createElement('strong');
    participantName.textContent = name;
    this.badgeState = document.createElement('span');
    this.badgeState.className = 'participant-state';
    details.append(participantName, this.badgeState);
    const volume = document.createElement('button');
    volume.type = 'button';
    volume.className = 'quiet participant-volume-action';
    volume.title = 'Громкость · ' + name;
    volume.setAttribute('aria-label', volume.title);
    const volumeIcon = document.createElement('span');
    volumeIcon.className = 'icon';
    volumeIcon.setAttribute('aria-hidden', 'true');
    volumeIcon.textContent = '\uE767';
    volume.append(volumeIcon);
    volume.addEventListener('click', () => showParticipantVolume(this, volume));
    this.badge.append(avatar, details, volume);
    byId('participants').append(this.badge);
    this.meter = context.createAnalyser();
    this.meter.fftSize = 512;
    this.refresh();
  }

  openConnection(ice) {
    const pc = new RTCPeerConnection(this.mediaRoute(ice));
    if (this.connection) {
      // ICE restart can keep sending on the previous host pair even after
      // switching to relay-only policy. Retire only this peer's transport.
      this.connected = this.reportedOnline = false;
      this.connection.onconnectionstatechange = this.connection.oniceconnectionstatechange = null;
      this.connection.ontrack = this.connection.ondatachannel = null;
      if (this.control) this.control.onmessage = this.control.onopen = this.control.onclose = null;
      this.control = null;
      this.connection.close();
    }
    this.connection = pc;
    pc.onconnectionstatechange = pc.oniceconnectionstatechange = () => this.connectionChanged();
    pc.ontrack = event => this.receiveTrack(event);
    pc.ondatachannel = event => {
      if (event.channel.label === 'orbit-media-state') this.setControl(event.channel);
      else event.channel.close();
    };
  }

  mediaRoute(ice) {
    const config = ice ? orbitIceConfiguration(ice)
      : { iceServers: [], iceTransportPolicy: 'all', bundlePolicy: 'max-bundle' };
    this.orbitLocalIP = ice?.LocalIP;
    this.orbitPeerIP = ice?.PeerIP;
    return config;
  }

  remoteSdp(command) {
    if (this.orbitPeerIP) return orbitRelaySdp(command.sdp, this.orbitPeerIP);
    if (/^a=candidate:.*\btyp relay\b/im.test(command.sdp)) throw new Error('Unexpected relay route');
    return directHostCandidates(command.sdp, command.addresses);
  }

  async localSdp() {
    await gatherVoiceIce(this.connection, 4500, this.orbitLocalIP);
    const sdp = this.connection.localDescription.sdp;
    return this.orbitLocalIP ? orbitRelaySdp(sdp, this.orbitLocalIP) : sdp;
  }

  videoSlot(kind, label) {
    const frame = document.createElement('div');
    frame.className = 'video-slot';
    const video = document.createElement('video');
    video.dataset.kind = kind;
    video.autoplay = video.playsInline = video.muted = true;
    video.setAttribute('aria-label', label + ' · ' + this.name);
    const notice = document.createElement('span');
    frame.append(video, notice);
    let viewer, subscription;
    if (kind === 'screen') {
      frame.classList.add('screen-video');
      viewer = screenViewer(frame, video, () => this.playScreenAudio());
      subscription = document.createElement('button');
      subscription.type = 'button';
      subscription.className = 'quiet screen-subscription';
      subscription.addEventListener('click', () => {
        this.receivingScreen = !this.receivingScreen;
        refreshStage();
        subscription.focus({ preventScroll: true });
      });
      frame.append(subscription);
    }
    this[kind] = video;
    return { kind, label, frame, video, notice, viewer, subscription };
  }

  updateVideoSlot(slot) {
    slot.frame.hidden = !this.remote[slot.kind] || slot.kind === 'screen' && presentingPeer !== this.id;
    const track = liveTrack(slot.stream, 'video');
    const interrupted = this.recovering || !this.connected;
    const paused = slot.kind === 'screen' && !this.receivingScreen;
    slot.video.hidden = slot.frame.hidden || paused || interrupted || !track || track.muted;
    slot.notice.hidden = !slot.video.hidden;
    slot.viewer?.(!slot.frame.hidden && !paused);
    if (slot.subscription) {
      slot.subscription.hidden = slot.frame.hidden;
      slot.subscription.textContent = paused ? 'Смотреть показ' : this.remote.supportsSubscription ? 'Скрыть показ' : 'Скрыть превью';
      slot.subscription.title = this.remote.supportsSubscription ? '' : 'Остановка потока доступна с обновлённым Orbit у отправителя';
      slot.frame.toggleAttribute('data-screen-paused', paused);
    }
    const visible = callVisible() && (!expandedScreen || expandedScreen === slot.frame);
    syncCallVideo(slot.video, visible && !slot.video.hidden ? slot.stream : null);
    const caption = paused ? 'Показ скрыт' : slot.label + (interrupted ? ' · восстанавливаем связь' : ' · ждём видео');
    if (slot.notice.textContent !== caption) slot.notice.textContent = caption;
  }

  connectionChanged() {
    if (peers.get(this.id) !== this) return;
    const wasSending = this.connected && !this.recovering;
    const transport = this.connection.connectionState;
    const ice = this.connection.iceConnectionState;
    this.connected = transport === 'connected' && (ice === 'connected' || ice === 'completed') &&
      this.repairDescriptionReady;
    if (this.connected) {
      this.recovering = false;
      if (!this.reportedOnline) {
        this.reportedOnline = true;
        send('connected', { peer: this.id, revision: this.revision, generation: this.generation });
        selectCallOutput(this);
        this.publish();
      }
    } else {
      this.reportedOnline = false;
      if (transport === 'failed' || ice === 'failed') send('failed', { peer: this.id, revision: this.revision, generation: this.generation });
      else if (transport === 'disconnected' || ice === 'disconnected') send('disconnected', { peer: this.id, revision: this.revision, generation: this.generation });
    }
    if (wasSending !== (this.connected && !this.recovering)) {
      scheduleScreenTuning();
      this.syncScreenAudio();
    }
    refreshStage();
  }

  markRecovering() {
    const wasSending = this.connected && !this.recovering;
    this.recovering = true;
    this.reportedOnline = false;
    if (wasSending) scheduleScreenTuning();
    this.syncScreenAudio();
    refreshStage();
  }

  receiveTrack(event) {
    const index = this.connection.getTransceivers().indexOf(event.transceiver);
    const stream = new MediaStream([event.track]);
    if (event.track.kind === 'audio' && index === 3) {
      this.screenAudio.srcObject = stream;
      for (const eventName of ['mute', 'unmute', 'ended'])
        event.track.addEventListener(eventName, () => {
          if (!disposed && peers.get(this.id) === this && this.screenAudio.srcObject === stream) refreshStage();
        });
      this.playScreenAudio();
    } else if (event.track.kind === 'audio' && index === 0) {
      this.incomingVoice?.close();
      this.voiceInput = stream;
      try {
        this.incomingVoice = incomingCallVoice(context, stream, this.meter, this.voiceVolume);
        this.audio.srcObject = this.incomingVoice.stream;
        this.audio.volume = 1;
      } catch {
        this.incomingVoice = null;
        this.audio.srcObject = stream;
        this.audio.volume = Math.min(.25, this.voiceVolume / 100);
        showProblem('limiter', 'Ограничитель голоса недоступен. Громкость участника снижена.');
      }
      phoneVoice.syncPeer(this);
      this.playAudio();
    } else if (index === 1 || index === 2) {
      const slot = index === 1 ? this.cameraSlot : this.screenSlot;
      slot.stream = stream;
      for (const type of ['mute', 'unmute', 'ended'])
        event.track.addEventListener(type, () => {
          if (!disposed && peers.get(this.id) === this && slot.stream === stream) refreshStage();
        });
    }
    refreshStage();
  }

  setVoiceVolume(value) {
    this.voiceVolume = Math.max(0, Math.min(200, value));
    if (this.incomingVoice) this.incomingVoice.setVolume(this.voiceVolume);
    else this.audio.volume = Math.min(.25, this.voiceVolume / 100);
  }

  playAudio() {
    if (!this.audio.srcObject || this.audio.muted) return;
    void this.audio.play().then(() => {
      if (context.state === 'running') showAudioEnable(false);
    }).catch(() => { if (!disposed) showAudioEnable(true); });
  }

  screenOpen() {
    return expandedScreen === this.screenSlot.frame && this.receivingScreen && callVisible() &&
      this.remote.screen && this.connected && !this.recovering;
  }

  wantsScreenSound() {
    return !disposed && !phoneMic && this.receivingScreen && presentingPeer === this.id &&
      this.remote.screen && this.connected && !this.recovering && prefs.screenVolume > 0 &&
      (prefs.screenBackground || this.screenOpen());
  }

  playScreenAudio() {
    if (this.wantsScreenSound() && this.screenAudio.srcObject && !this.screenAudio.muted) {
      playCallScreenAudio(this.screenAudio, () => {
        if (this.wantsScreenSound()) showAudioEnable(true);
      }, prefs.screenVolume / 100, !callVisible());
    } else stopCallScreenAudio(this.screenAudio);
  }

  syncScreenAudio() {
    if (!this.screenAudioSender) return;
    this.screenAudioChanges = this.screenAudioChanges.then(async () => {
      const subscribed = this.remote.receivingScreen ? this.screenSender?.track : this.remote.listen && outgoingScreen();
      const track = subscribed && this.remote.watchingScreen && this.connected && !this.recovering
        ? outgoingScreenAudio() : null;
      if (this.screenAudioSender.track !== track) await this.screenAudioSender.replaceTrack(track);
    }).catch(() => {});
  }

  setControl(channel) {
    this.control = channel;
    this.publishedMedia = null;
    channel.onopen = channel.onclose = () => {
      if (this.control === channel && peers.get(this.id) === this) refreshStage();
    };
    channel.onmessage = event => {
      if (typeof event.data !== 'string' || event.data.length > 150) return;
      try {
        const state = JSON.parse(event.data);
        if (typeof state?.muted !== 'boolean' || typeof state.camera !== 'boolean' || typeof state.screen !== 'boolean') return;
        const previous = this.remote.receivingScreen;
        const cameraRequested = this.remote.receivingCamera !== false;
        const compact = this.remote.thumb === 1;
        this.remote = { ...state, receivingScreen: state.receivingScreen !== false, watchingScreen: state.watchingScreen === true,
          supportsSubscription: typeof state.receivingScreen === 'boolean',
          supportsListen: typeof state.listen === 'boolean',
          listen: state.listen === true && state.receivingScreen === false && state.watchingScreen === true };
        if (cameraRequested !== (this.remote.receivingCamera !== false) || compact !== (this.remote.thumb === 1))
          void queueVideoCommit('camera', () => this.attachVideo('camera', outgoingCamera())).catch(() => {});
        if (previous !== this.remote.receivingScreen)
          void queueVideoCommit('screen', () => this.attachVideo('screen', outgoingScreen()))
            .then(() => {
              this.publish();
              this.syncScreenAudio();
              scheduleScreenTuning();
            }).catch(() => {});
        this.syncScreenAudio();
        refreshStage();
      } catch { }
    };
  }

  publish(off = !voiceInput() || !localTrack()?.enabled) {
    if (this.control?.readyState !== 'open') return;
    const camera = outgoingCamera();
    const screen = outgoingScreen();
    // Subscribe from advertised availability, never from an already received frame.
    // Keep the user's choice independent of temporary visibility and the phone.
    const grid = callVisible() && !expandedScreen;
    const selected = this.receivingScreen && presentingPeer === this.id;
    const phoneWatching = phoneVoice.screenViewer === this && this.remote.screen && this.connected && !this.recovering;
    const wantsPicture = phoneWatching || this.screenOpen() || (grid && selected && this.remote.screen);
    const wantsSound = phoneWatching || this.wantsScreenSound();
    // Older senders require a video subscription for audio. New peers advertise
    // support with listen:false and request just the audio track with listen:true.
    const listen = wantsSound && !wantsPicture && this.remote.supportsListen === true;
    const next = JSON.stringify({
      muted: off,
      // Advertise the feed even after a mobile viewer has detached its track.
      camera: !!camera && !!this.cameraSender,
      screen: !!screen || phoneVoice.screenRequested,
      receivingCamera: this.remote.camera && (grid || phoneVoice.cameraViewer === this),
      receivingScreen: wantsPicture || (wantsSound && !listen),
      watchingScreen: wantsSound, listen,
      thumb: this.smallTile && grid && this.remote.camera && phoneVoice.cameraViewer !== this ? 1 : undefined
    });
    if (next === this.publishedMedia) return;
    this.control.send(next);
    this.publishedMedia = next;
  }

  async attachAudio(track) {
    if (this.audioSender && track && this.audioSender.track !== track) await this.audioSender.replaceTrack(track);
  }

  async attachVideo(kind, track) {
    const sender = kind === 'screen' ? this.screenSender : this.cameraSender;
    const requested = kind === 'screen' ? this.remote.receivingScreen : this.remote.receivingCamera !== false;
    const outgoing = requested ? track : null;
    if (sender && sender.track !== outgoing) await sender.replaceTrack(outgoing);
    if (kind === 'camera' && outgoing) await fitCallCamera(sender, this.remote.thumb === 1);
  }

  refresh() {
    this.updateVideoSlot(this.cameraSlot);
    this.updateVideoSlot(this.screenSlot);
    this.tile.hidden = this.cameraSlot.frame.hidden && this.screenSlot.frame.hidden;
    this.tile.toggleAttribute('data-presenting', !this.screenSlot.frame.hidden);
    const status = this.recovering ? 'Переподключение' : !this.connected ? 'Подключение'
      : this.remote.muted ? 'Микрофон выкл.' : 'На связи';
    if (this.badgeState.textContent !== status) this.badgeState.textContent = status;
  }

  close() {
    this.cameraSize?.disconnect();
    for (const slot of [this.cameraSlot, this.screenSlot]) {
      slot.stream = null;
      syncCallVideo(slot.video, null);
    }
    this.connection.onconnectionstatechange = null;
    this.connection.oniceconnectionstatechange = null;
    this.connection.close();
    this.incomingVoice?.close();
    phoneVoice.removePeer(this);
    this.output.close();
    this.screenOutput.close();
    stopCallScreenAudio(this.screenAudio);
    this.screenAudio.srcObject = null;
    this.screenAudio.remove();
    this.audio.srcObject = null;
    this.audio.remove();
    this.screenSlot.viewer(false);
    if (volumePeer === this) {
      if (byId('participantVolume').matches(':popover-open')) byId('participantVolume').hidePopover();
      volumePeer = null;
    }
    this.tile.remove();
    this.badge.remove();
  }
}

function publishState(off) {
  for (const peer of peers.values()) peer.publish(off);
}

function refreshScreenPreview() {
  const video = byId('localScreen');
  const showScreen = !!outgoingScreen() && prefs.screenPreview;
  const stream = showScreen && callVisible() && (!expandedScreen || expandedScreen === byId('localScreenFrame'))
    ? phoneDisplay ?? localDisplay : null;
  if (video.srcObject !== stream) video.srcObject = stream;
  video.hidden = byId('localScreenTile').hidden = !showScreen;
  localScreenViewer(showScreen);
  byId('localPreviews').hidden = !outgoingCamera() && !showScreen;
  byId('toggleScreenPreview').hidden = !outgoingScreen();
  byId('screenPreviewAction').textContent = prefs.screenPreview ? 'Скрыть предпросмотр' : 'Показать предпросмотр';
}

function refreshSharedScreens(members) {
  const sharing = members.filter(peer => peer.remote.screen);
  if (!sharing.some(peer => peer.id === presentingPeer)) presentingPeer = sharing[0]?.id ?? null;

  const picker = byId('sharedScreens');
  for (const [id, button] of screenChoices) {
    if (sharing.some(peer => peer.id === id)) continue;
    button.remove();
    screenChoices.delete(id);
  }
  for (const peer of sharing) {
    let button = screenChoices.get(peer.id);
    if (!button) {
      button = document.createElement('button');
      button.type = 'button';
      button.className = 'quiet';
      button.textContent = peer.name;
      button.title = 'Демонстрация · ' + peer.name;
      button.addEventListener('click', () => {
        presentingPeer = peer.id;
        refreshStage();
      });
      picker.append(button);
      screenChoices.set(peer.id, button);
    }
    const selected = String(peer.id === presentingPeer);
    if (button.getAttribute('aria-pressed') !== selected) button.setAttribute('aria-pressed', selected);
  }
  picker.hidden = sharing.length < 2;
}

function refreshStage() {
  const members = Array.from(peers.values());
  const viewers = members.filter(peer => peer.connected && !peer.recovering &&
    peer.control?.readyState === 'open' && (peer.remote.receivingScreen || peer.remote.listen));
  phoneVoice.setScreenDemand(viewers.length > 0, viewers.some(peer => peer.remote.watchingScreen && peer.screenAudioSender));
  refreshSharedScreens(members);
  const selected = peers.get(presentingPeer);
  const mixerHost = selected?.screenSlot.frame ?? byId('callStage');
  if (screenMixer.parentElement !== mixerHost) mixerHost.append(screenMixer);
  screenMixer.hidden = !selected?.receivingScreen || !!phoneMic;
  for (const peer of members) {
    peer.refresh();
    peer.publish();
    peer.playScreenAudio();
  }
  const remoteVisible = members.some(peer => !peer.tile.hidden);
  for (const kind of ['camera', 'screen'])
    byId(kind).disabled = !members.length || videoRequests.has(kind) && !videoStream(kind);
  byId('participants').hidden = members.length === 0;
  const screenPressed = String(!!outgoingScreen() || phoneVoice.screenRequested);
  const screenButton = byId('screen');
  if (screenButton.getAttribute('aria-pressed') !== screenPressed) screenButton.setAttribute('aria-pressed', screenPressed);
  byId('remoteVideos').hidden = !remoteVisible;
  byId('remoteVideos').toggleAttribute('data-presentation', presentingPeer !== null);
  const camera = byId('localCamera');
  const preview = callVisible() && !expandedScreen ? phoneCamera ?? localCam ?? null : null;
  if (camera.srcObject !== preview) camera.srcObject = preview;
  camera.hidden = byId('localCameraTile').hidden = !outgoingCamera();
  refreshScreenPreview();
  byId('callStage').dataset.layout = remoteVisible || !byId('localPreviews').hidden ? 'media' : 'voice';
  const screenLabel = phoneVoice.screenRequested ? 'Остановить показ телефона' : localDisplay ? 'Остановить показ' : 'Показ экрана';
  byId('screen').title = screenLabel;
  byId('screen').setAttribute('aria-label', screenLabel);
  byId('screenLabel').textContent = screenLabel;
  byId('switchScreen').hidden = !localDisplay;
  byId('switchScreen').disabled = !members.length || videoRequests.has('screen');
  byId('voiceOnly').hidden = members.length !== 0 || !byId('localPreviews').hidden;
  const connected = members.filter(peer => peer.connected && !peer.recovering).length;
  const recovering = members.filter(peer => peer.recovering).length;
  byId('status').dataset.phase = recovering ? 'recovering' : connected ? 'connected' : 'waiting';
  description(connected ? 'На связи · ' + (connected + 1) + (recovering ? ' · переподключаем: ' + recovering : '')
    : recovering ? 'Восстанавливаем связь…' : 'Ожидаем подключения…');
  callActions.updateDeviceNotice();
  syncVoiceMeter();
  phoneVoice.syncVideo();
}

function directHostCandidates(sdp, addresses = []) {
  // A VPN can carry direct packets even if the peer's mDNS name is unavailable.
  const paths = [...new Set(addresses)].filter(address => typeof address === 'string' &&
    /^(?:\d{1,3}\.){3}\d{1,3}$/.test(address) && address.split('.').every(part => Number(part) <= 255)).slice(0, 4);
  if (!paths.length) return sdp;

  function udpHostCandidate(line) {
    if (!line.startsWith('a=candidate:')) return null;
    const fields = line.split(' ');
    const priority = Number(fields[3]), port = Number(fields[5]);
    return fields[1] === '1' && fields[2]?.toLowerCase() === 'udp' && fields[6] === 'typ' && fields[7] === 'host' &&
      Number.isInteger(priority) && priority >= 1 && priority <= 2147483647 &&
      Number.isInteger(port) && port > 0 && port <= 65535 ? fields : null;
  }

  let remaining = 24;
  return sdp.split('\r\nm=').map((section, index) => {
    if (!index || !remaining) return section;
    const lines = section.split('\r\n');
    const originals = lines.map(udpHostCandidate);
    const endpoints = new Set(originals.filter(Boolean).map(fields => fields[4] + ':' + fields[5]));
    return lines.flatMap((line, lineIndex) => {
      const fields = originals[lineIndex];
      if (!fields || !/\.local\.?$/i.test(fields[4])) return [line];
      const result = [line];
      for (const [rank, address] of paths.entries()) {
        const endpoint = address + ':' + fields[5];
        if (!remaining || endpoints.has(endpoint)) continue;
        endpoints.add(endpoint);
        remaining--;
        const priority = Math.max(1, Number(fields[3]) - rank - 1);
        result.push(['a=candidate:orbit' + rank, '1', 'udp', priority, address, fields[5], 'typ', 'host'].join(' '));
      }
      return result;
    }).join('\r\n');
  }).join('\r\nm=');
}

async function negotiate(command) {
  const generation = command.generation ?? 0;
  if (command.type === 'connect') {
    const peer = peers.get(command.peer);
    if (peer?.generation === generation)
      await peer.connection.setRemoteDescription({ type: 'answer', sdp: peer.remoteSdp(command) });
    return;
  }
  if (peers.has(command.peer) || peers.size >= 7) return;
  await readyMedia();
  if (disposed || peers.size >= 7) return;
  const peer = new CallPeer(command.peer, command.name, generation, command.ice);
  peers.set(command.peer, peer);
  refreshStage();
  await configureTracks(peer, command, command.type === 'offer', true);
  if (disposed || peers.get(command.peer) !== peer) return;
  const pc = peer.connection;
  const local = command.type === 'offer' ? await pc.createOffer() : await pc.createAnswer();
  await pc.setLocalDescription(local);
  const sdp = await peer.localSdp();
  if (!disposed && peers.get(command.peer) === peer) send(local.type, { peer: command.peer, sdp, generation });
}

async function configureTracks(peer, command, offer, initial) {
  const pc = peer.connection;
  if (offer) {
    const media = command.screenAudio === true ? ['audio', 'video', 'video', 'audio'] : ['audio', 'video', 'video'];
    for (const kind of media) pc.addTransceiver(kind, { direction: 'sendrecv' });
    peer.setControl(pc.createDataChannel('orbit-media-state'));
  } else {
    await pc.setRemoteDescription({ type: 'offer', sdp: peer.remoteSdp(command) });
    const tracks = pc.getTransceivers();
    const media = tracks.map(track => track.receiver.track.kind).join(',');
    if (media !== 'audio,video,video' && !(command.screenAudio === true && media === 'audio,video,video,audio'))
      throw new Error('Unsupported media session');
    for (const track of tracks) track.direction = 'sendrecv';
  }
  [peer.audioSender, peer.cameraSender, peer.screenSender, peer.screenAudioSender] = pc.getTransceivers().map(track => track.sender);
  updateKeys();
  // A path change cannot request fresh capture or change mute state.
  if (initial && !captureTask && !liveTrack(microphone, 'audio')) queueMicrophone();
  if (captureTask) await Promise.race([captureTask, new Promise(resolve => setTimeout(resolve, 850))]);
  if (disposed) return;
  await Promise.allSettled([
    peer.attachAudio(localTrack()),
    queueVideoCommit('camera', () => peer.attachVideo('camera', outgoingCamera())),
    queueVideoCommit('screen', () => peer.attachVideo('screen', outgoingScreen()))
  ]);
}

async function repair(command) {
  const peer = peers.get(command.peer);
  const revision = command.revision;
  if (!peer || peer.generation !== (command.generation ?? 0) || !Number.isSafeInteger(revision) || revision <= 0) return;
  let pc = peer.connection;
  if (command.type === 'repair-connect') {
    if (revision !== peer.revision || pc.signalingState !== 'have-local-offer') return;
    await pc.setRemoteDescription({ type: 'answer', sdp: peer.remoteSdp(command) });
    peer.repairDescriptionReady = true;
    peer.connectionChanged();
    return;
  }

  if (revision <= peer.revision) return;
  peer.revision = revision;
  peer.repairDescriptionReady = false;
  peer.markRecovering();
  let local;
  if (command.resetMedia === true) {
    const offer = command.type === 'repair-offer';
    peer.openConnection(command.ice);
    pc = peer.connection;
    await configureTracks(peer, command, offer, false);
    if (disposed || peers.get(command.peer) !== peer) return;
    local = offer ? await pc.createOffer() : await pc.createAnswer();
  } else {
    if (pc.signalingState === 'have-local-offer') await pc.setLocalDescription({ type: 'rollback' });
    if (command.ice || peer.orbitPeerIP) pc.setConfiguration(peer.mediaRoute(command.ice));
    if (command.type === 'repair-offer') {
      local = await pc.createOffer({ iceRestart: true });
    } else {
      await pc.setRemoteDescription({ type: 'offer', sdp: peer.remoteSdp(command) });
      local = await pc.createAnswer();
    }
  }
  await pc.setLocalDescription(local);
  const sdp = await peer.localSdp();
  if (!disposed && peers.get(command.peer) === peer) {
    send('repair-' + local.type, { peer: command.peer, revision, sdp, generation: peer.generation });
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
  updateOutputProblem();
  if (!peers.size) updateMic();
  scheduleScreenTuning();
  refreshStage();
}

function stop(stream) {
  for (const track of stream?.getTracks() || []) track.stop();
}

function scheduleScreenTuning() {
  const track = outgoingScreen();
  if (!track) return;
  const revision = ++screenRevision;
  const current = () => !disposed && revision === screenRevision && outgoingScreen() === track;
  screenUpdate = screenUpdate.then(async () => {
    if (!current()) return;
    const profile = screenProfile(prefs.quality, prefs.screenPriority);
    if (!phoneDisplay) await applyScreenCapture(track, profile);
    if (!current()) return;
    const recipients = Array.from(peers.values()).filter(peer =>
      peer.connected && !peer.recovering && peer.screenSender?.track === track);
    await Promise.allSettled(recipients.map(peer => configureScreenSender(peer.screenSender, profile, recipients.length)));
  }).catch(() => {});
}

function syncScreenSize() {
  const track = outgoingScreen();
  if (!track) return;
  const { width, height } = track.getSettings();
  if (watchedScreenSize?.track === track && watchedScreenSize.width === width && watchedScreenSize.height === height) return;
  watchedScreenSize = { track, width, height };
  scheduleScreenTuning();
}

function outgoingScreen() {
  return liveTrack(phoneDisplay ?? localDisplay, 'video') ?? null;
}

function outgoingScreenAudio() {
  return liveTrack(phoneDisplay ?? localDisplay, 'audio') ?? null;
}

function syncScreenAudio() {
  for (const peer of peers.values()) peer.syncScreenAudio();
}

function usePhoneScreen(stream) {
  if ((phoneDisplay ?? null) === stream) return;
  if (stream) {
    const staged = videoRequests.get('screen')?.stream;
    videoRequests.delete('screen');
    if (staged !== localDisplay) stop(staged);
    stop(localDisplay);
    localDisplay = null;
  }
  phoneDisplay = stream;
  byId('screen').setAttribute('aria-pressed', String(!!stream || phoneVoice.screenRequested));
  if (stream) screenSizeTimer ??= setInterval(syncScreenSize, 750);
  else {
    clearInterval(screenSizeTimer);
    screenSizeTimer = undefined;
    watchedScreenSize = undefined;
  }
  refreshStage();
  void queueVideoCommit('screen', async () => {
    await applyVideoToPeers('screen', outgoingScreen());
    syncScreenAudio();
    scheduleScreenTuning();
    publishState();
  });
}

function outgoingCamera() {
  return liveTrack(phoneCamera ?? localCam, 'video') ?? null;
}

function videoForPhone() {
  const camera = phoneVoice.cameraViewer;
  const peer = camera ?? phoneVoice.screenViewer;
  const slot = camera ? 'camera' : 'screen';
  if (!peer?.connected || peer.recovering || !peer.remote[slot]) return null;
  return liveTrack(peer[slot + 'Slot'].stream, 'video') ?? null;
}

function usePhoneCamera(stream) {
  if ((phoneCamera ?? null) === stream) return;
  if (stream) {
    const staged = videoRequests.get('camera')?.stream;
    videoRequests.delete('camera');
    if (staged !== localCam) stop(staged);
    stop(localCam);
    localCam = null;
  }
  phoneCamera = stream;
  const button = byId('camera');
  button.setAttribute('aria-pressed', String(!!stream));
  button.title = stream ? 'Выключить камеру телефона' : 'Камера';
  button.setAttribute('aria-label', button.title);
  refreshStage();
  void queueVideoCommit('camera', async () => {
    await applyVideoToPeers('camera', outgoingCamera());
    publishState();
  });
}

function videoStream(kind) {
  return kind === 'screen' ? localDisplay : localCam;
}

async function setVideo(kind) {
  if (!peers.size || disposed) return;
  if (kind === 'camera' && phoneVoice.cameraRequested) { phoneVoice.disableCamera(); return; }
  if (kind === 'screen' && phoneVoice.screenRequested) { phoneVoice.disableScreen(); return; }
  const previous = videoStream(kind);
  if (previous) await clearVideo(kind, previous);
  else if (!videoRequests.has(kind)) await openVideo(kind);
}

function queueVideoCommit(kind, commit) {
  const pending = (videoCommits.get(kind) || Promise.resolve()).then(commit);
  videoCommits.set(kind, pending.catch(() => {}));
  return pending;
}

function applyVideoToPeers(kind, track) {
  return Promise.allSettled(Array.from(peers.values(), peer => peer.attachVideo(kind, track)));
}

async function commitVideoSource(kind, stream, track, request) {
  const current = () => !disposed && peers.size > 0 && videoRequests.get(kind) === request;
  if (!current()) { stop(stream); return; }
  if (track.readyState !== 'live') throw new Error('Capture ended before switching');

  const isScreen = kind === 'screen';
  const previous = videoStream(kind);
  const transfers = await applyVideoToPeers(kind, track);
  const failed = transfers.some(transfer => transfer.status === 'rejected');
  if (!current() || track.readyState !== 'live' || failed && liveTrack(previous, 'video')) {
    stop(stream);
    await applyVideoToPeers(kind, liveTrack(videoStream(kind), 'video') ?? null);
    if (current()) {
      const retained = !!liveTrack(videoStream(kind), 'video');
      showProblem(kind, isScreen
        ? retained ? 'Источник не удалось сменить. Предыдущий показ продолжается.' : 'Новый источник показа недоступен.'
        : retained ? 'Камеру не удалось сменить. Используется предыдущее устройство.' : 'Новая камера недоступна.');
    }
    return;
  }

  track.addEventListener('ended', () => {
    if (videoStream(kind) !== stream || disposed) return;
    showProblem(kind, isScreen ? 'Демонстрация экрана завершилась.' : 'Камера отключилась. Выберите устройство и включите её снова.');
    void clearVideo(kind, stream);
    void refreshDevices();
  }, { once: true });
  if (isScreen) {
    localDisplay = stream;
    syncScreenAudio();
  } else localCam = stream;
  track.enabled = true;
  stop(previous);
  byId(kind).setAttribute('aria-pressed', 'true');
  if (failed)
    showProblem(kind, isScreen ? 'Экран не удалось передать всем участникам.' : 'Камеру не удалось передать всем участникам.');
  if (isScreen) {
    // Sender geometry must follow the source even with the preview detached.
    syncScreenSize();
    screenSizeTimer ??= setInterval(syncScreenSize, 750);
  }
  refreshStage();
  publishState();
  void refreshDevices();
}

async function openVideo(kind) {
  const isScreen = kind === 'screen';
  const staged = videoRequests.get(kind)?.stream;
  if (staged && staged !== videoStream(kind)) stop(staged);
  const request = { stream: null };
  videoRequests.set(kind, request);
  refreshStage();
  let stream;
  try {
    showProblem(kind);
    if (isScreen) {
      // Request a source that can support either preset, then apply the active limits before sending.
      const mode = screenModes['1080'];
      stream = await navigator.mediaDevices.getDisplayMedia({
        video: { width: { ideal: mode.width }, height: { ideal: mode.height },
          frameRate: { ideal: mode.fps, max: mode.fps } },
        audio: { restrictOwnAudio: true }, systemAudio: 'include', windowAudio: 'window', selfBrowserSurface: 'exclude'
      });
    } else {
      const constraints = { width: { ideal: 1280 }, height: { ideal: 720 }, frameRate: { ideal: 30, max: 30 } };
      stream = await navigator.mediaDevices.getUserMedia({
        video: prefs.videoInput ? { ...constraints, deviceId: { exact: prefs.videoInput } } : constraints
      });
    }

    if (disposed || !peers.size || videoRequests.get(kind) !== request) { stop(stream); return; }
    request.stream = stream;
    const track = liveTrack(stream, 'video');
    if (!track) throw new Error('No live video track');
    track.enabled = false;
    if (isScreen) await applyScreenCapture(track, screenProfile(prefs.quality, prefs.screenPriority));
    await queueVideoCommit(kind, () => commitVideoSource(kind, stream, track, request));
  } catch (error) {
    stop(stream);
    if (disposed || videoRequests.get(kind) !== request || error?.name === 'AbortError' ||
        isScreen && error?.name === 'NotAllowedError') return;
    showProblem(kind, isScreen
      ? liveTrack(localDisplay, 'video') ? 'Новый источник недоступен. Предыдущий показ продолжается.' : 'Показ экрана недоступен.'
      : liveTrack(localCam, 'video') ? 'Выбранная камера недоступна. Используется предыдущее устройство.'
      : 'Камера недоступна. Проверьте устройство или выберите другое в настройках.');
  } finally {
    if (videoRequests.get(kind) === request) {
      videoRequests.delete(kind);
      refreshStage();
    }
  }
}

async function clearVideo(kind, stream) {
  if (videoStream(kind) !== stream) return;
  const staged = videoRequests.get(kind)?.stream;
  if (staged && staged !== stream) stop(staged);
  videoRequests.delete(kind);
  const isScreen = kind === 'screen';
  if (isScreen) {
    localDisplay = null;
    syncScreenAudio();
    clearInterval(screenSizeTimer);
    screenSizeTimer = undefined;
    watchedScreenSize = undefined;
  } else {
    localCam = null;
  }
  stop(stream);
  const button = byId(kind);
  button.disabled = false;
  button.setAttribute('aria-pressed', 'false');
  refreshStage();
  publishState();
  await queueVideoCommit(kind, () => applyVideoToPeers(kind, null));
}

function measure(analyser, buffer) {
  if (!analyser) return 0;
  analyser.getFloatTimeDomainData(buffer);
  let squares = 0;
  for (const value of buffer) squares += value * value;
  return Math.sqrt(squares / buffer.length);
}
const samples = new Float32Array(512);
let lastOverlay = '', localSpeakingUntil = 0, voiceTimer;
let phoneSpeakerRevision = 0, lastPhoneSpeaker;

function speakingUntil(level, silent, until, now) {
  if (silent) return 0;
  return level > .025 ? now + 420 : until;
}

function updateOverlayControls() {
  byId('overlay').checked = prefs.overlay;
  byId('overlayOptions').disabled = !prefs.overlay;
  byId('overlayAction').textContent = prefs.overlay ? 'Скрыть оверлей' : 'Показать оверлей';
}

function syncOverlay() {
  updateOverlayControls();
  if (!prefs.overlay) hideVoiceOverlay();
  syncVoiceMeter();
  if (voiceTimer !== undefined) sampleVoice();
}

byId('toggleOverlay').addEventListener('click', () => byId('overlay').click());

function hideVoiceOverlay() {
  if (!lastOverlay) return;
  lastOverlay = '';
  send('overlay', { show: false });
}

function syncVoiceMeter() {
  if (!disposed && peers.size && (callVisible() || prefs.overlay || phoneSpeakerRevision)) {
    if (voiceTimer === undefined) voiceTimer = setInterval(sampleVoice, 140);
    return;
  }
  clearInterval(voiceTimer);
  voiceTimer = undefined;
  localSpeakingUntil = 0;
  hideVoiceOverlay();
}

function sampleVoice() {
  const now = performance.now();
  const localMuted = !voiceInput() || !localTrack()?.enabled;
  const local = localMuted ? 0 : measure(micMeter, samples);
  localSpeakingUntil = speakingUntil(local, localMuted, localSpeakingUntil, now);
  const localSpeaking = localSpeakingUntil > now;
  const statuses = [];
  for (const peer of peers.values()) {
    const online = peer.connected && !peer.recovering;
    const silent = !online || peer.remote.muted;
    const level = silent ? 0 : measure(peer.meter, samples);
    peer.speakingUntil = speakingUntil(level, silent, peer.speakingUntil ?? 0, now);
    const speaking = peer.speakingUntil > now;
    if (callVisible()) peer.badge.classList.toggle('speaking', speaking);
    if (online) statuses.push({ id: peer.id, muted: peer.remote.muted, speaking });
  }
  if (callVisible()) {
    const meter = byId('voiceMeter');
    const signal = Math.min(1, local * 4);
    if (meter.value !== signal) meter.value = signal;
    byId('localParticipant').classList.toggle('speaking', localSpeaking);
    const localStatus = byId('localParticipantState');
    const state = localMuted ? 'Микрофон выкл.' : 'Микрофон вкл.';
    if (localStatus.textContent !== state) localStatus.textContent = state;
  }
  if (phoneSpeakerRevision) {
    // The assistant receives only the active identity, never levels or audio.
    const peer = statuses.find(status => status.speaking)?.id ?? null;
    const generation = peers.get(peer)?.generation ?? 0;
    const key = peer ? peer + '/' + generation : localSpeaking;
    if (lastPhoneSpeaker !== key) {
      lastPhoneSpeaker = key;
      send('voice-activity', { revision: phoneSpeakerRevision, peer, generation, localSpeaking, localMuted });
    }
  }
  if (!prefs.overlay || !statuses.length) { hideVoiceOverlay(); return; }
  const state = {
    show: true, localSpeaking, localMuted, peers: statuses, corner: prefs.overlayCorner,
    monitor: prefs.overlayMonitor, mode: prefs.overlayMode, scale: prefs.overlayScale, opacity: prefs.overlayOpacity
  };
  const encoded = JSON.stringify(state);
  if (lastOverlay !== encoded) {
    send('overlay', state);
    lastOverlay = encoded;
  }
}

document.addEventListener('visibilitychange', refreshStage);

// A single mixer follows the selected presentation, including its expanded view.
const screenMixer = byId('screenMixer');
function updateScreenMixer() {
  byId('quickScreenVolume').value = prefs.screenVolume;
  byId('quickScreenValue').textContent = prefs.screenVolume + '%';
  byId('quickScreenBackground').setAttribute('aria-pressed', String(prefs.screenBackground));
  for (const peer of peers.values()) {
    peer.publish();
    peer.playScreenAudio();
  }
}

for (const event of ['input', 'change']) {
  byId('quickScreenVolume').addEventListener(event, e => {
    const field = byId('screenVolume');
    field.value = e.target.value;
    field.dispatchEvent(new Event(event));
  });
}
byId('quickScreenBackground').addEventListener('click', () => byId('screenBackground').click());

for (const id of controls) {
  const field = byId(id);
  if (field.type === 'range') field.addEventListener('input', () => {
    updateRange(field);
    prefs[id] = Number(field.value);
    if (id === 'screenVolume') updateScreenMixer();
    if (voiceRanges.includes(id)) applyFilter();
  });
  field.addEventListener('change', () => {
    const hadNoiseReduction = browserNoise(prefs, micFilter);
    prefs[id] = field.type === 'checkbox' ? field.checked
      : typeof defaults[id] === 'number' ? Number(field.value) : field.value;

    if (id === 'screenVolume' || id === 'screenBackground') {
      if (id === 'screenVolume') updateRange(field);
      updateScreenMixer();
    } else if (overlayControls.includes(id)) {
      syncOverlay();
    } else applyFilter();
    if (layoutControls.includes(id)) callActions.apply(prefs, settingsOnly);
    if (id === 'output') for (const peer of peers.values()) selectCallOutput(peer);
    if (id === 'quality' || id === 'screenPriority') scheduleScreenTuning();
    if (id === 'screenPreview') refreshStage();
    if (id === 'noise') byId('noiseThresholdSetting').hidden = prefs.noise !== '2';
    const captureChanged = id === 'echo' || id === 'input' || id === 'noise' && hadNoiseReduction !== browserNoise(prefs, micFilter);
    if (peers.size && captureChanged) void queueMicrophone();
    if (id === 'output') voiceTest?.selectOutput();
    if (['echo', 'noise', 'input'].includes(id)) voiceTest?.changeCapture();
    if (id === 'videoInput' && localCam) void openVideo('camera');
    send('settings', { value: prefs });
  });
}
function revealPanel(panel) {
  if (panel.hidden) {
    document.querySelector('.call-content').scrollTo({ top: 0 });
  } else {
    requestAnimationFrame(() => panel.scrollIntoView({
      block: 'nearest', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth'
    }));
  }
}

function showOptions(show, scroll = false) {
  byId('settings').hidden = !show;
  byId('options').setAttribute('aria-expanded', String(show));
  if (show) void refreshDevices();
  else if (editingShortcut) editShortcut(null);
  if (scroll) revealPanel(byId('settings'));
}

for (const id of shortcutFields) {
  const button = byId(id);
  button.addEventListener('click', () => editShortcut(editingShortcut === id ? null : id));
  button.addEventListener('keydown', event => {
    if (editingShortcut !== id || event.code === 'Tab') return;
    event.preventDefault();
    event.stopPropagation();
    if (event.repeat) return;
    if (event.code === 'Escape') { editShortcut(null); return; }
    if (event.code === 'Backspace' || event.code === 'Delete') { saveShortcut(id, 0); return; }
    const value = shortcutFromEvent(event);
    if (value) saveShortcut(id, value);
  });
  button.addEventListener('blur', () => { if (editingShortcut === id) editShortcut(null); });
}
byId('options').addEventListener('click', () => showOptions(byId('settings').hidden, true));
const receiveCallQuality = bindCallQuality(byId('qualityToggle'), byId('callQuality'), byId('qualityMembers'),
  byId('qualityCapture'), byId('qualityEmpty'), byId('qualityCopy'), byId('qualityCopyStatus'),
  () => peers.values(), () => ({
    track: outgoingScreen(), mode: screenProfile(prefs.quality, prefs.screenPriority).mode
  }),
  request => send('media-route', request), request => send('copy-quality-report', request), callVisible);
byId('qualityToggle').addEventListener('click', () => revealPanel(byId('callQuality')));
byId('mute').addEventListener('click', toggleMute);
byId('retryMic').addEventListener('click', () => void queueMicrophone());
navigator.mediaDevices?.addEventListener('devicechange', devicesChanged);
byId('camera').addEventListener('click', () => void setVideo('camera'));
byId('screen').addEventListener('click', () => void setVideo('screen'));
byId('localScreen').addEventListener('resize', syncScreenSize);
byId('toggleScreenPreview').addEventListener('click', () => {
  const field = byId('screenPreview');
  field.checked = !prefs.screenPreview;
  field.dispatchEvent(new Event('change'));
});
byId('switchScreen').addEventListener('click', () => {
  if (localDisplay && peers.size && !disposed && !videoRequests.has('screen')) void openVideo('screen');
});
byId('participantVolumeLevel').addEventListener('input', event => {
  if (!volumePeer) return;
  volumePeer.setVoiceVolume(Number(event.target.value));
  byId('participantVolumeValue').textContent = volumePeer.voiceVolume + '%';
});
byId('participantVolumeLevel').addEventListener('change', () => { if (volumePeer) saveParticipantVolume(volumePeer); });
byId('resetParticipantVolume').addEventListener('click', () => {
  if (!volumePeer) return;
  volumePeer.setVoiceVolume(100);
  byId('participantVolumeLevel').value = '100';
  byId('participantVolumeValue').textContent = '100%';
  saveParticipantVolume(volumePeer);
});
byId('hangup').addEventListener('click', () => send('end'));
byId('returnPhoneAudio').addEventListener('click', () => phoneVoice.close());
byId('enableAudio').addEventListener('click', () => {
  if (context) void context.resume().catch(() => {});
  for (const peer of peers.values()) {
    peer.playAudio();
    peer.playScreenAudio();
  }
});
document.addEventListener('click', () => {
  if (context?.state === 'suspended') void context.resume().catch(() => {});
  for (const peer of peers.values()) if (peer.audio.paused) peer.playAudio();
});
window.addEventListener('pagehide', () => {
  disposed = true;
  clearInterval(voiceTimer);
  clearTimeout(audioHint);
  clearInterval(screenSizeTimer);
  clearTimeout(deviceChangeTimer);
  voiceTransmission?.update(undefined, undefined, false);
  voiceTest?.stop();
  for (const request of videoRequests.values()) stop(request.stream);
  videoRequests.clear();
  stop(localCam);
  stop(localDisplay);
  stop(microphone);
  stop(micOut?.stream);
  phoneVoice.close(false);
  for (const peer of peers.values()) peer.close();
  if (context) void context.close().catch(() => {});
});

host.addEventListener('message', event => {
  const command = event.data;
  if (command?.type === 'init') configurePreferences(command);
  else if (command?.type === 'set-overlay' && typeof command.enabled === 'boolean') {
    prefs.overlay = command.enabled;
    syncOverlay();
  }
  else if (command?.type === 'call-visibility' && typeof command.visible === 'boolean') {
    if (windowVisible === command.visible) return;
    windowVisible = command.visible;
    receiveCallQuality(command);
    refreshStage();
  }
  else if (command?.type === 'voice-monitor' && Number.isSafeInteger(command.revision) && command.revision > 0) {
    if (command.enabled === true) phoneSpeakerRevision = command.revision;
    else if (command.enabled === false && phoneSpeakerRevision === command.revision) phoneSpeakerRevision = 0;
    else return;
    lastPhoneSpeaker = undefined;
    syncVoiceMeter();
  }
  else if (command?.type === 'open-settings') {
    callActions.selectSettings('callTabVoice');
    showOptions(true, true);
  }
  else if (command?.type === 'media-route' || command?.type === 'quality-report-copied') receiveCallQuality(command);
  else if (command?.type === 'voice-test-permission') voiceTest?.receivePermission(command);
  else if (command?.type === 'stop-voice-test') voiceTest?.stop();
  else if (command?.type === 'voice-bridge-open' && !settingsOnly)
    void phoneVoice.open(command, async () => { await readyMedia(); return context; });
  else if (command?.type === 'voice-bridge-close' && command.peer === phoneVoice.id)
    phoneVoice.close(false);
  else if (command?.type === 'voice-bridge-volumes' && command.peer === phoneVoice.id)
    phoneVoice.setVolumes(command.volumes);
  else if (command?.type === 'voice-bridge-video' && command.peer === phoneVoice.id)
    phoneVoice.setVideo(command.camera === true, command.viewing === true, command.screen === true,
      command.viewPeer, command.viewScreen === true);
  else if (command?.type === 'toggle-mute' && !settingsOnly) toggleMute();
  else if (command?.type === 'set-mute' && !settingsOnly && typeof command.muted === 'boolean') {
    // The WebView can finish a handoff before the desktop receives the bridge event.
    if (command.input !== (phoneVoice.current?.active ? phoneVoice.id : 'pc')) return;
    muted = command.muted;
    updateMic();
  }
  else if (command?.type === 'key-state') {
    const now = Date.now();
    const until = command.talk && Number.isSafeInteger(command.until) ? command.until : 0;
    const renewing = talkUntil > now && until > now && !command.toggle;
    talkUntil = until;
    if (renewing) voiceTransmission?.renew(until);
    else {
      if (command.toggle) muted = !muted;
      updateMic();
    }
  } else if (typeof command?.peer === 'string') {
    const id = command.peer;
    const generation = command.generation ?? 0;
    const previous = operations.get(id) || Promise.resolve();
    const next = previous.then(() => {
      const current = peers.get(id);
      if (command.type === 'drop') {
        if (current?.generation === generation) dropPeer(id);
      } else if (command.type === 'reconnecting') {
        if (current?.generation === generation) current.markRecovering();
      } else if (['offer', 'answer', 'connect'].includes(command.type)) return negotiate(command);
      else if (['repair-offer', 'repair-answer', 'repair-connect'].includes(command.type)) return repair(command);
    }).catch(() => send('failed', { peer: id, revision: command.revision || 0, generation }));
    operations.set(id, next);
    void next.then(() => { if (operations.get(id) === next) operations.delete(id); });
  }
});
send('ready');
