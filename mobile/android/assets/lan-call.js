'use strict';

const byId = id => document.getElementById(id);
const send = (kind, data = '') => window.OrbitLanCall.send(kind, typeof data === 'string' ? data : JSON.stringify(data));
const links = new Map();
let microphone = null, microphoneRevision = 0, camera, cameraRevision = 0, audioContext;
let panel = false, watching = null, muted = true, sharing = false, sharingAudio = false;
let screenTrack = null, screenAudioTrack = null;
let focusCamera = null, grid = true;
let monitorEnabled = false, meterTimer;
const samples = new Float32Array(512);
const bindingRetryMs = [350, 1300];
const syncProjection = () => Promise.all(Array.from(links.values(), link => link.syncScreen()));
const projection = new CallProjection(track => {
  screenTrack = track;
  return syncProjection();
}, () => send('screen-error'), track => {
  screenAudioTrack = track;
  return syncProjection();
});

function localDescription(sdp, addresses) {
  const paths = [...new Set(Array.isArray(addresses) ? addresses : [addresses])].filter(address =>
    typeof address === 'string' && /^(?:\d{1,3}\.){3}\d{1,3}$/.test(address) &&
    address.split('.').every(part => Number(part) <= 255)).slice(0, 4);
  if (!paths.length || typeof sdp !== 'string' || sdp.length > 24576 || !sdp.startsWith('v=0\r\n'))
    throw new Error('Invalid media description');
  const sections = sdp.split('\r\nm=');
  const media = sections.slice(1).map(section => section.split(' ', 1)[0]).join(',');
  if (media !== 'audio,video,video,application' && media !== 'audio,video,video,audio,application')
    throw new Error('Unsupported media description');
  let candidates = 0;
  const result = sections.map(section => {
    const ports = new Set();
    return section.split('\r\n').flatMap(line => {
      if (line.startsWith('a=remote-candidates:')) return [];
      if (!line.startsWith('a=candidate:')) return [line];
      const fields = line.split(' ');
      const port = Number(fields[5]), priority = Number(fields[3]);
      if (fields[1] !== '1' || fields[2]?.toLowerCase() !== 'udp' || fields[6] !== 'typ' || fields[7] !== 'host' ||
        !Number.isInteger(port) || port < 1024 || port > 65535 || !Number.isInteger(priority) ||
        priority < 1 || priority > 2147483647 || ports.has(port) || candidates >= 24) return [];
      ports.add(port);
      return paths.slice(0, 24 - candidates).map((address, rank) =>
        'a=candidate:orbit' + (++candidates) + ' 1 udp ' + Math.max(1, priority - rank) + ' ' + address + ' ' + port + ' typ host');
    }).join('\r\n');
  });
  if (!candidates) throw new Error('No local media candidates');
  return result.join('\r\nm=');
}

function element(type, className) {
  const media = document.createElement(type);
  media.className = className;
  media.autoplay = type === 'video' || className === 'voice';
  if (type === 'video') media.playsInline = media.muted = true;
  media.hidden = type === 'video';
  byId(type === 'video' ? 'videos' : 'players').append(media);
  return media;
}

function releaseMicrophone() {
  const previous = microphone;
  microphone = null;
  muted = true;
  previous?.stop();
  for (const link of links.values()) {
    link.publish();
    void link.syncVoice();
  }
}

function microphoneLost(revision, track) {
  if (revision !== microphoneRevision || track !== microphone) return;
  releaseMicrophone();
  send('mic-lost', { revision });
}

function cancelBindingRetry(binding) {
  if (binding?.timer !== undefined) {
    clearTimeout(binding.timer);
    binding.timer = undefined;
  }
}

// Only the Android call controls can open the input. Joining or repairing a link
// must never prompt for permission or turn a listen-only call back into a live mic.
async function connectMicrophone(revision, startMuted) {
  if (revision <= microphoneRevision) return;
  microphoneRevision = revision;
  if (microphone) releaseMicrophone();
  let stream;
  try {
    stream = await navigator.mediaDevices.getUserMedia({
      audio: { echoCancellation:true, noiseSuppression:true, autoGainControl:true, channelCount:1 }
    });
    if (revision !== microphoneRevision) { stream.getTracks().forEach(track => track.stop()); return; }
    const track = stream.getAudioTracks()[0];
    if (!track || track.readyState !== 'live') throw new Error('No live microphone');
    track.enabled = !startMuted;
    track.addEventListener('ended', () => microphoneLost(revision, track), { once:true });
    microphone = track;
    muted = startMuted;
    await Promise.all(Array.from(links.values(), link => link.syncVoice()));
    if (revision !== microphoneRevision || microphone !== track) return;
    send('mic-ready', { revision });
    for (const link of links.values()) link.publish();
  } catch {
    stream?.getTracks().forEach(track => track.stop());
    if (revision === microphoneRevision) microphoneLost(revision, microphone);
  }
}

class CallLink {
  constructor(command) {
    this.id = command.link;
    this.gain = command.volume ?? 100;
    this.connection = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle' });
    this.connection.ontrack = event => this.track(event);
    this.connection.ondatachannel = event => {
      if (event.channel.label === 'orbit-media-state') this.bindControl(event.channel);
    };
    this.connection.onconnectionstatechange = this.connection.oniceconnectionstatechange = () => this.updateTransport();
    this.camera = element('video', 'camera');
    this.cameraSize = observeCallCamera(this.camera, small => {
      if (this.closed) return;
      this.smallTile = small;
      this.publish();
    });
    this.screen = element('video', 'screen');
    this.audio = element('audio', 'voice');
    this.screenAudio = element('audio', 'screen-audio');
    this.remote = {};
    this.published = '';
    this.transport = '';
    this.revision = 0;
    this.readyDescription = false;
    this.queue = Promise.resolve();
    this.screenChanges = Promise.resolve();
    this.voiceChanges = Promise.resolve();
    this.cameraChanges = Promise.resolve();
    this.closed = false;
  }

  report(kind, data = {}) { if (!this.closed) send(kind, { ...data, link: this.id }); }

  bindControl(channel) {
    this.control = channel;
    channel.onopen = () => this.publish();
    channel.onclose = () => refresh();
    channel.onmessage = event => {
      if (this.closed || typeof event.data !== 'string' || event.data.length > 150) return;
      try {
        const state = JSON.parse(event.data);
        if (typeof state?.muted !== 'boolean' || typeof state.camera !== 'boolean' || typeof state.screen !== 'boolean') return;
        const before = this.remote.receivingCamera !== false;
        const compact = this.remote.thumb === 1;
        this.remote = state;
        if (before !== (state.receivingCamera !== false) || compact !== (state.thumb === 1)) void this.syncCamera();
        this.report('remote', state);
        refresh();
      } catch { }
    };
  }

  publish() {
    if (this.closed || this.control?.readyState !== 'open') return;
    const viewed = panel && watching === this.id && this.transport === 'connected' &&
      this.remote.screen === true && !document.hidden;
    const message = JSON.stringify({
      muted: muted || !microphone || this.voiceSender?.track !== microphone,
      camera: !!camera && !this.cameraBinding?.failed, screen: sharing,
      thumb: this.smallTile && grid && this.cameraVisible() ? 1 : undefined,
      receivingScreen: viewed, watchingScreen: viewed, receivingCamera: this.cameraVisible() });
    if (message !== this.published) {
      this.control.send(message);
      this.published = message;
    }
  }

  updateTransport() {
    if (this.closed) return;
    const pc = this.connection;
    const ice = pc.iceConnectionState;
    const state = this.readyDescription && pc.connectionState === 'connected' &&
      (ice === 'connected' || ice === 'completed') ? 'connected' :
      ['disconnected', 'failed'].includes(pc.connectionState) || ['disconnected', 'failed'].includes(ice) ? 'lost' : '';
    if (state && state !== this.transport) {
      this.transport = state;
      if (state === 'lost') this.pauseCamera();
      else if (this.cameraPaused) {
        this.cameraPaused = false;
        this.published = '';
        void this.syncCamera();
      }
      this.report(state, { revision: this.revision });
      refresh();
    }
  }

  speaking(active) {
    if (!active) this.speakingUntil = 0;
    if (!!this.isSpeaking === active) return;
    this.isSpeaking = active;
    this.report('speaking', { active });
  }

  syncMeter() {
    const listen = monitorEnabled && !document.hidden && !this.closed && this.transport === 'connected' &&
      this.remote.muted === false && this.voiceTap && this.voiceTrack.readyState === 'live' && !this.voiceTrack.muted;
    if (!listen) {
      this.stopMeter();
    } else if (!this.meter) {
      // Only the unamplified voice track is metered. The separate screen audio never enters this tap.
      const meter = audioContext.createAnalyser();
      meter.fftSize = samples.length;
      this.voiceTap.connect(meter);
      this.meter = meter;
    }
  }

  stopMeter() {
    if (this.meter) this.voiceTap.disconnect();
    this.meter = null;
    this.speaking(false);
  }

  releaseVoice() {
    this.stopMeter();
    if (this.voiceTrack) this.voiceTrack.onmute = this.voiceTrack.onunmute = this.voiceTrack.onended = null;
    this.voiceTrack = this.voiceTap = null;
    this.voice?.close();
    this.voice = null;
  }

  track(event) {
    if (this.closed) return;
    const index = this.connection.getTransceivers().indexOf(event.transceiver);
    const stream = new MediaStream([event.track]);
    if (index === 0) {
      this.releaseVoice();
      try {
        const context = audioContext ??= new AudioContext();
        const tap = context.createGain();
        this.voice = incomingCallVoice(context, stream, tap, this.gain);
        this.voiceTap = tap;
        this.voiceTrack = event.track;
        event.track.onmute = event.track.onunmute = event.track.onended = syncMeters;
        this.audio.srcObject = this.voice.stream;
        this.audio.volume = 1;
        void context.resume().catch(() => {});
      } catch {
        this.releaseVoice();
        this.audio.srcObject = stream;
        this.audio.volume = Math.min(.35, this.gain / 100);
      }
      void this.audio.play().catch(() => this.report('playback-error'));
      syncMeters();
    } else if (index >= 1 && index <= 3) {
      if (index === 3) {
        this.screenAudio.srcObject = stream;
        this.screenAudio.volume = screenAudioLevel;
      } else {
        const field = index === 1 ? 'cameraStream' : 'screenStream';
        this[field] = stream;
        event.track.onmute = event.track.onunmute = event.track.onended = () => {
          if (!this.closed && this[field] === stream) refresh();
        };
      }
      refresh();
    }
  }

  wantsProjection() {
    return sharing && this.transport === 'connected' && this.control?.readyState === 'open' &&
      this.remote.receivingScreen !== false && typeof this.remote.screen === 'boolean' && !!this.screenSender;
  }

  wantsProjectionAudio() {
    return sharingAudio && this.wantsProjection() && !!this.screenAudioSender &&
      this.remote.receivingScreen === true && this.remote.watchingScreen === true;
  }

  syncScreen(retry) {
    if (this.closed || !this.screenSender) return Promise.resolve();
    const track = this.wantsProjection() && screenTrack?.readyState !== 'ended' ? screenTrack : null;
    const sound = track && this.wantsProjectionAudio() && screenAudioTrack?.readyState !== 'ended' ? screenAudioTrack : null;
    const video = this.screenSender, audio = this.screenAudioSender;
    let binding = this.screenBinding;
    if (!binding || binding.track !== track || binding.sound !== sound || binding.video !== video || binding.audio !== audio) {
      cancelBindingRetry(binding);
      binding = this.screenBinding = { track, sound, video, audio, retries:0 };
    } else if (retry !== binding) return this.screenChanges;

    // Keep retries local to this viewer. Hiding and reopening the same live
    // share must invalidate even an already queued callback for the old view.
    const current = () => !this.closed && this.screenBinding === binding;
    this.screenChanges = this.screenChanges.then(async () => {
      if (!current()) return;
      let failed = false;
      if (video.track !== track) {
        try {
          await replaceProjectedTrack(video, track);
          binding.retries = 0;
        } catch { failed = true; }
      }
      if (!current()) return;
      // Never send device sound without the requested picture. Even a failed
      // video detach must not prevent the viewer from unsubscribing from audio.
      const audible = failed ? null : sound;
      if (audio && audio.track !== audible) {
        try { await audio.replaceTrack(audible); }
        catch { failed = true; }
      }
      if (!failed || !current() || binding.retries >= bindingRetryMs.length) return;
      const timer = binding.timer = setTimeout(() => {
        if (!current() || binding.timer !== timer) return;
        binding.timer = undefined;
        void this.syncScreen(binding);
      }, bindingRetryMs[binding.retries++]);
    });
    return this.screenChanges;
  }

  async setup(command) {
    const offer = command.type === 'offer';
    const pc = this.connection;
    if (offer) {
      const tracks = command.screenAudio ? ['audio', 'video', 'video', 'audio'] : ['audio', 'video', 'video'];
      for (const kind of tracks) pc.addTransceiver(kind, { direction: 'sendrecv' });
      this.bindControl(pc.createDataChannel('orbit-media-state'));
    } else {
      await pc.setRemoteDescription({ type:'offer', sdp:localDescription(command.sdp, command.addresses) });
      for (const transceiver of pc.getTransceivers()) transceiver.direction = 'sendrecv';
    }
    const [voiceSender, cam, screen, demoAudio] = pc.getTransceivers().map(transceiver => transceiver.sender);
    this.cameraSender = cam;
    this.screenSender = screen;
    this.screenAudioSender = demoAudio;
    this.voiceSender = voiceSender;
    await this.syncVoice();
    await this.syncCamera();
    await this.describe(offer ? 'offer' : 'answer', false);
  }

  syncVoice() {
    return this.syncInput(false);
  }

  // Capture is shared. A sender that cannot take a live track only affects this
  // peer. Serialize its changes, but never block signaling on retry delays.
  syncInput(video) {
    const sender = video ? this.cameraSender : this.voiceSender;
    if (this.closed || !sender) return Promise.resolve();
    const source = video ? camera : microphone;
    const revision = video ? cameraRevision : microphoneRevision;
    const key = video ? 'cameraBinding' : 'voiceBinding';
    const queue = video ? 'cameraChanges' : 'voiceChanges';
    let binding = this[key];
    if (!binding || binding.source !== source || binding.revision !== revision || binding.sender !== sender) {
      cancelBindingRetry(binding);
      binding = this[key] = { source, revision, sender, retries:0, failed:false };
    }
    const current = () => !this.closed && binding === this[key] && (video
      ? cameraRevision === revision && camera === source
      : microphoneRevision === revision && microphone === source);
    const wanted = () => !video ? source : this.cameraPaused || this.remote.receivingCamera === false ?
      null : source?.getVideoTracks()[0] ?? null;
    this[queue] = this[queue].then(async () => {
      if (!current()) return;
      const track = wanted();
      if (sender.track === track) {
        if (video && track) await fitCallCamera(sender, this.remote.thumb === 1);
        // A viewer may opt out while we report camera:false. Preserve the retry
        // budget until a real attachment succeeds, even if they toggle repeatedly.
        if (track) {
          cancelBindingRetry(binding);
          binding.failed = false;
          binding.retries = 0;
        }
        this.publish();
        return;
      }
      if (binding.timer !== undefined || binding.failed) return;
      try { await sender.replaceTrack(track); }
      catch {
        if (!current() || wanted() !== track) return;
        binding.failed = true;
        if (binding.retries < bindingRetryMs.length) {
          binding.timer = setTimeout(() => {
            if (!current()) return;
            binding.timer = undefined;
            binding.failed = false;
            // Re-evaluate the subscription: a hidden camera is only advertised.
            void this.syncInput(video);
          }, bindingRetryMs[binding.retries++]);
        }
        this.publish();
        return;
      }
      if (!current() || wanted() !== track) return;
      if (video && track) await fitCallCamera(sender, this.remote.thumb === 1);
      binding.retries = 0;
      this.publish();
    });
    return this[queue];
  }

  async describe(type, repair) {
    if (this.closed) return;
    const pc = this.connection;
    const description = type === 'offer' ? await pc.createOffer({iceRestart: repair}) : await pc.createAnswer();
    await pc.setLocalDescription(description);
    await gatherVoiceIce(pc);
    if (type === 'answer') this.readyDescription = true;
    this.report(repair ? 'repair-' + type : type, { revision: this.revision, sdp: pc.localDescription?.sdp });
    this.updateTransport();
  }

  negotiate(command) {
    this.queue = this.queue.then(async () => {
      if (this.closed) return;
      const pc = this.connection;
      if (command.type === 'offer' || command.type === 'answer') await this.setup(command);
      else if (command.type === 'connect' || command.type === 'repair-connect') {
        if (command.revision !== this.revision || pc.signalingState !== 'have-local-offer') return;
        await pc.setRemoteDescription({type:'answer', sdp:localDescription(command.sdp, command.addresses)});
        this.readyDescription = true;
        this.updateTransport();
      } else if (command.revision > this.revision && command.type.startsWith('repair-')) {
        this.revision = command.revision;
        this.readyDescription = false;
        this.pauseCamera();
        this.transport = '';
        refresh();
        if (pc.signalingState === 'have-local-offer') await pc.setLocalDescription({type:'rollback'});
        if (command.type === 'repair-answer')
          await pc.setRemoteDescription({type:'offer', sdp:localDescription(command.sdp, command.addresses)});
        await this.describe(command.type === 'repair-answer' ? 'answer' : 'offer', true);
      }
    }).catch(() => this.report(this.revision > 0 ? 'lost' : 'link-error', { revision:this.revision }));
  }

  level(percent) {
    this.gain = Math.max(0, Math.min(200, percent));
    if (this.voice) this.voice.setVolume(this.gain);
    else this.audio.volume = Math.min(.35, this.gain / 100);
  }

  cameraVisible() {
    return panel && !document.hidden && watching === null && (grid || focusCamera === this.id) &&
      this.remote.camera === true && this.transport === 'connected';
  }

  pauseCamera() {
    if (this.closed || this.cameraPaused) return;
    this.cameraPaused = true;
    const sender = this.cameraSender;
    // Keep the preview and other recipients live. Queue the detach even on a
    // fast recovery so the old video encoder is not reused across a route loss.
    this.cameraChanges = this.cameraChanges.then(async () => {
      if (this.closed || !sender?.track || sender !== this.cameraSender) return;
      try { await sender.replaceTrack(null); } catch { }
    });
  }

  syncCamera() {
    return this.syncInput(true);
  }

  close() {
    this.releaseVoice();
    this.closed = true;
    this.cameraSize?.disconnect();
    this.screenStream = this.cameraStream = null;
    cancelBindingRetry(this.voiceBinding);
    cancelBindingRetry(this.cameraBinding);
    cancelBindingRetry(this.screenBinding);
    this.connection.close();
    stopCallScreenAudio(this.screenAudio);
    for (const player of [this.camera, this.screen, this.audio, this.screenAudio]) {
      player.pause();
      player.srcObject = null;
      player.remove();
    }
  }
}

function negotiate(command) {
  let link = links.get(command.link);
  if (!link) {
    if (links.size >= 7 || command.type !== 'offer' && command.type !== 'answer') return;
    link = new CallLink(command);
    links.set(command.link, link);
  }
  link.negotiate(command);
}

function drop(id) {
  const link = links.get(id);
  if (!link) return;
  links.delete(id);
  link.close();
  if (watching === id) watching = null;
  refresh();
}

function monitor(enabled) {
  monitorEnabled = enabled === true;
  syncMeters();
}

function syncMeters() {
  let needed = false;
  for (const link of links.values()) {
    link.syncMeter();
    if (link.meter) needed = true;
  }
  if (needed && meterTimer === undefined) meterTimer = setInterval(sampleVoice, 140);
  if (!needed && meterTimer !== undefined) {
    clearInterval(meterTimer);
    meterTimer = undefined;
  }
}

function sampleVoice() {
  const now = performance.now();
  for (const link of links.values()) {
    if (!link.meter) continue;
    if (audioContext.state !== 'running') { link.speaking(false); continue; }
    link.meter.getFloatTimeDomainData(samples);
    let squares = 0;
    for (const value of samples) squares += value * value;
    // Match the desktop threshold and hold the indicator over pauses between syllables.
    if (squares > .025 * .025 * samples.length) link.speakingUntil = now + 420;
    link.speaking(link.speakingUntil > now);
  }
}

function renderRemote(player, stream) {
  const track = stream?.getVideoTracks()[0];
  syncCallVideo(player, !player.hidden && track && !track.muted && track.readyState !== 'ended' ? stream : null);
}

function refresh() {
  syncMeters();
  const selected = panel ? links.get(watching) : null;
  const screenOpen = selected?.remote.screen === true && selected.transport === 'connected' && !document.hidden;
  document.body.toggleAttribute('data-screen', screenOpen);
  const preview = panel && !!camera && !screenOpen && !document.hidden;
  document.body.toggleAttribute('data-self', preview);
  syncCallVideo(byId('self'), preview ? camera : null);
  let count = 0;
  for (const link of links.values()) {
    const show = screenOpen && selected === link;
    link.screen.hidden = !show;
    link.camera.hidden = !link.cameraVisible();
    renderRemote(link.camera, link.cameraStream);
    renderRemote(link.screen, link.screenStream);
    if (!link.camera.hidden) count++;
    if (show && link.screenAudio.srcObject) playCallScreenAudio(link.screenAudio);
    else stopCallScreenAudio(link.screenAudio);
    link.publish();
  }
  if (document.body.dataset.cameras !== String(count)) document.body.dataset.cameras = String(count);
  const viewers = Array.from(links.values());
  projection.update(viewers.some(link => link.wantsProjection()), viewers.some(link => link.wantsProjectionAudio()));
  for (const link of viewers) void link.syncScreen();
}
document.addEventListener('visibilitychange', refresh);

function mute(value) {
  muted = !microphone || value;
  if (microphone) microphone.enabled = !value;
  for (const link of links.values()) link.publish();
}

function level(id, percent) { links.get(id)?.level(percent); }

function viewing(shown, screen, focus = null, showGrid = screen == null && focus == null) {
  panel = shown;
  watching = screen;
  focusCamera = focus;
  grid = showGrid;
  refresh();
}

function shareScreen(on, audio) {
  sharing = on;
  sharingAudio = on && audio === true;
  refresh();
}

function clearCamera() {
  const previous = camera;
  camera = null;
  byId('self').srcObject = null;
  previous?.getTracks().forEach(track => track.stop());
}

function cameraLost(revision, stream) {
  if (revision !== cameraRevision || stream !== camera) return;
  clearCamera();
  for (const link of links.values()) void link.syncCamera();
  refresh();
  send('camera-error', { revision });
}

async function useCamera(on, rear = false, attempt = cameraRevision + 1) {
  if (attempt <= cameraRevision) return;
  cameraRevision = attempt;
  clearCamera();
  if (on) {
    let stream;
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio:false, video:{ facingMode:{ exact: rear ? 'environment' : 'user' },
        width:{ideal:960,max:1280}, height:{ideal:540,max:720}, frameRate:{ideal:24,max:30} } });
      if (attempt !== cameraRevision) { stream.getTracks().forEach(track => track.stop()); return; }
      const track = stream.getVideoTracks()[0];
      if (!track || track.readyState === 'ended') throw new Error('No live camera');
      track.addEventListener('ended', () => cameraLost(attempt, stream), { once:true });
      camera = stream;
      byId('self').style.transform = rear ? 'none' : '';
      refresh();
    } catch {
      if (stream !== camera) stream?.getTracks().forEach(track => track.stop());
      if (attempt === cameraRevision) cameraLost(attempt, camera);
      return;
    }
  }
  await Promise.all(Array.from(links.values(), link => link.syncCamera()));
  if (attempt === cameraRevision) refresh();
}

send('ready');
