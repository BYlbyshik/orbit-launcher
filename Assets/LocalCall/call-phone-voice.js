'use strict';

class CallPhoneVoice {
  constructor(report, peers, useInput, useCamera = () => {}, returnVideo = () => null, useScreen = () => {},
    returnScreenPeer = () => null, viewerChanged = () => {}) {
    this.report = report;
    this.peers = peers;
    this.useInput = useInput;
    this.useCamera = useCamera;
    this.returnVideo = returnVideo;
    this.useScreen = useScreen;
    this.returnScreenPeer = returnScreenPeer;
    this.viewerChanged = viewerChanged;
    this.sources = new Map();
    this.current = null;
  }

  get id() { return this.current?.id; }
  get cameraRequested() { return this.current?.camera === true; }
  get screenRequested() { return this.current?.screen === true; }
  get screenViewer() {
    const state = this.current;
    if (!state?.active || !state.viewing || state.viewPeer && !state.viewScreen) return null;
    return this.returnScreenPeer(state.viewPeer);
  }

  get cameraViewer() {
    const state = this.current;
    if (!state?.active || !state.viewing || state.viewPeer && state.viewScreen) return null;
    // Legacy viewers without an explicit peer follow the presentation, then one camera.
    const screen = this.screenViewer;
    if (screen?.connected && !screen.recovering && screen.remote.screen) return null;
    for (const peer of this.peers()) {
      if ((!state.viewPeer || peer.id === state.viewPeer) && peer.connected && !peer.recovering && peer.remote.camera)
        return peer;
    }
    return null;
  }

  async open(command, readyAudio) {
    if (this.current) return;
    const state = {
      id: command.peer, peer: null, input: null, active: false, disconnect: undefined,
      video: command.video === true, hasScreen: command.screen === true, hasScreenAudio: command.screenAudio === true,
      controlsScreenDemand: command.screenDemand === true,
      camera: false, viewing: false,
      screen: false, volumes: command.volumes ?? {}, returnPending: Promise.resolve()
    };
    this.current = state;
    try {
      const offer = audioPeerSdp(command.sdp, command.address, state.video, state.hasScreen, state.hasScreenAudio, state.controlsScreenDemand);
      state.context = await readyAudio();
      if (this.current !== state) return;
      const peer = state.peer = new RTCPeerConnection({ iceServers: [], bundlePolicy: 'max-bundle' });
      peer.ondatachannel = ({ channel }) => {
        if (this.current !== state || !state.controlsScreenDemand || state.demandChannel ||
            channel.label !== 'orbit-bridge-screen') {
          channel.close();
          return;
        }
        state.demandChannel = channel;
        channel.onopen = () => this.publishScreenDemand(state);
        if (channel.readyState === 'open') this.publishScreenDemand(state);
      };
      state.mix = state.context.createMediaStreamDestination();
      state.voices = state.context.createWaveShaper();
      state.voices.curve = voicePeakCurve;
      state.voices.connect(state.mix);
      for (const member of this.peers()) this.syncPeer(member);
      peer.ontrack = event => {
        if (this.current !== state) return;
        if (event.track.kind === 'video' && state.hasScreen && peer.getTransceivers()[2] === event.transceiver) {
          state.screenInput = new MediaStream([event.track]);
          for (const kind of ['mute', 'unmute', 'ended'])
            event.track.addEventListener(kind, () => { if (this.current === state) this.syncScreen(state); });
          this.syncScreen(state);
          return;
        }
        if (event.track.kind === 'video' && state.video) {
          state.cameraInput = new MediaStream([event.track]);
          for (const kind of ['mute', 'unmute', 'ended'])
            event.track.addEventListener(kind, () => { if (this.current === state) this.syncCamera(state); });
          this.syncCamera(state);
          return;
        }
        if (event.track.kind !== 'audio') return;
        if (state.hasScreenAudio && peer.getTransceivers()[3] === event.transceiver) {
          state.screenAudioInput = event.track;
          for (const kind of ['mute', 'unmute', 'ended'])
            event.track.addEventListener(kind, () => { if (this.current === state) this.syncScreen(state); });
          this.syncScreen(state);
          return;
        }
        state.input = new MediaStream([event.track]);
        // Chromium needs a media element pulling the received track even when Web Audio routes it elsewhere.
        const inputPlayer = state.inputPlayer = document.createElement('audio');
        inputPlayer.hidden = true;
        inputPlayer.muted = true;
        inputPlayer.srcObject = state.input;
        document.body.append(inputPlayer);
        void inputPlayer.play().catch(() => { if (this.current === state) this.close(); });
        this.activate(state);
        event.track.addEventListener('ended', () => { if (this.current === state) this.close(); }, { once: true });
      };
      peer.onconnectionstatechange = () => {
        if (this.current !== state) return;
        if (peer.connectionState === 'connected') {
          clearTimeout(state.disconnect);
          state.disconnect = undefined;
          this.activate(state);
        } else if (peer.connectionState === 'failed' || peer.connectionState === 'closed') this.close();
        else if (peer.connectionState === 'disconnected' && state.disconnect === undefined)
          state.disconnect = setTimeout(() => { if (this.current === state) this.close(); }, 4200);
      };

      await peer.setRemoteDescription({ type: 'offer', sdp: offer });
      const [audio, video, screen, screenAudio] = peer.getTransceivers();
      if (peer.getTransceivers().length !== (state.hasScreenAudio ? 4 : state.hasScreen ? 3 : state.video ? 2 : 1) ||
        audio.receiver.track.kind !== 'audio' || state.video && video.receiver.track.kind !== 'video' ||
        state.hasScreen && screen.receiver.track.kind !== 'video' ||
        state.hasScreenAudio && screenAudio.receiver.track.kind !== 'audio') throw new Error('Invalid call tracks');
      if (video) {
        video.direction = 'sendrecv';
        state.returnSender = video.sender;
      }
      if (screen) screen.direction = 'recvonly';
      if (screenAudio) screenAudio.direction = 'recvonly';
      audio.direction = 'sendrecv';
      await audio.sender.replaceTrack(state.mix.stream.getAudioTracks()[0]);
      await peer.setLocalDescription(await peer.createAnswer());
      await gatherVoiceIce(peer);
      if (this.current === state)
        this.report('voice-bridge-answer', { peer: state.id, sdp: peer.localDescription.sdp });
    } catch {
      if (this.current === state) this.close();
    }
  }

  activate(state) {
    if (!state.active && state.input && state.peer.connectionState === 'connected') {
      state.active = true;
      this.useInput(state.input);
      this.syncCamera(state);
      this.syncScreen(state);
      this.syncVideo();
      this.viewerChanged();
      void state.context.resume().catch(() => {});
      this.report('voice-bridge-connected', { peer: state.id });
    }
  }

  setVideo(camera, viewing, screen = false, viewPeer = null, viewScreen = false) {
    const state = this.current;
    if (!state?.video) return;
    const changed = state.viewing !== viewing || state.screen !== (state.hasScreen && screen) ||
      state.viewPeer !== viewPeer || state.viewScreen !== viewScreen;
    state.viewPeer = viewing ? viewPeer : null;
    state.viewScreen = viewing && viewScreen;
    state.camera = camera;
    state.viewing = viewing;
    state.screen = state.hasScreen && screen;
    this.syncCamera(state);
    this.syncScreen(state);
    this.syncVideo();
    if (changed) this.viewerChanged();
    this.publishScreenDemand(state);
  }

  setScreenDemand(picture, sound) {
    const state = this.current;
    if (!state?.controlsScreenDemand) return;
    state.screenDemand = picture ? sound && state.hasScreenAudio ? 'audio-video' : 'video' : 'off';
    this.publishScreenDemand(state);
  }

  publishScreenDemand(state) {
    if (this.current !== state || state.demandChannel?.readyState !== 'open') return;
    const demand = state.active && state.screen ? state.screenDemand ?? 'off' : 'off';
    if (state.sentDemand === demand) return;
    try {
      state.demandChannel.send(demand);
      state.sentDemand = demand;
    } catch { }
  }

  disableCamera() {
    const state = this.current;
    if (!state?.camera) return;
    this.setVideo(false, state.viewing, state.screen, state.viewPeer, state.viewScreen);
    this.report('voice-bridge-camera-off', { peer: state.id });
  }

  disableScreen() {
    const state = this.current;
    if (!state?.screen) return;
    this.setVideo(state.camera, state.viewing, false, state.viewPeer, state.viewScreen);
    this.report('voice-bridge-screen-off', { peer: state.id });
  }

  syncScreen(state) {
    const track = state.screenInput?.getVideoTracks()[0];
    const stream = state.active && state.screen && track?.readyState === 'live' && !track.muted
      ? state.screenInput : null;
    const audio = stream && state.screenAudioInput?.readyState === 'live' && !state.screenAudioInput.muted
      ? state.screenAudioInput : null;
    if (stream === (state.forwardedScreen ?? null) && audio === (state.forwardedScreenAudio ?? null)) return;
    state.forwardedScreen = stream;
    state.forwardedScreenAudio = audio;
    this.useScreen(audio ? new MediaStream([track, audio]) : stream);
  }

  syncCamera(state) {
    const track = state.cameraInput?.getVideoTracks()[0];
    const stream = state.active && state.camera && track?.readyState === 'live' && !track.muted
      ? state.cameraInput : null;
    if (stream === (state.forwardedCamera ?? null)) return;
    state.forwardedCamera = stream;
    this.useCamera(stream);
  }

  syncVideo() {
    const state = this.current;
    if (!state?.returnSender) return;
    // Availability comes from the control channel. A hidden screen has no incoming frames yet.
    if (state.active) {
      const peers = [];
      for (const peer of this.peers()) {
        if (!peer.connected || peer.recovering || !(peer.remote?.screen || peer.remote?.camera)) continue;
        peers.push({ id: peer.id, screen: !!peer.remote.screen, camera: !!peer.remote.camera });
      }
      const signature = JSON.stringify(peers);
      if (state.sourceList !== signature) {
        state.sourceList = signature;
        this.report('voice-bridge-sources', { peer: state.id, peers });
      }
    }
    const track = state.active && state.viewing ? this.returnVideo(state.viewPeer, state.viewScreen) : null;
    this.syncDemoAudio(state, track);
    if (track === (state.returnTrack ?? null)) return;
    state.returnTrack = track;
    state.returnPending = state.returnPending.then(async () => {
      if (this.current !== state || track !== state.returnTrack) return;
      await state.returnSender.replaceTrack(track);
      if (!track) return;
      const parameters = state.returnSender.getParameters();
      if (parameters.encodings?.length) {
        parameters.encodings[0].maxBitrate = 1250000;
        parameters.encodings[0].maxFramerate = 30;
        await state.returnSender.setParameters(parameters);
      }
    }).catch(() => {});
  }

  syncDemoAudio(state, trackShown) {
    const peer = this.screenViewer;
    if (!trackShown || !peer || peer.screenSlot?.stream?.getVideoTracks()[0] !== trackShown) {
      if (state.demoStream) this.removeDemoAudio(state);
      return;
    }
    const stream = peer?.connected && !peer.recovering && peer.remote.screen ? peer.screenAudio.srcObject : null;
    const track = stream?.getAudioTracks()[0];
    const current = track?.readyState === 'live' && !track.muted ? stream : null;
    if (current === (state.demoStream ?? null)) return;
    this.removeDemoAudio(state);
    if (!current) return;
    state.demoStream = current;
    // Keep Chromium pulling the incoming track without sending it to the PC speakers.
    const element = state.demoElement = document.createElement('audio');
    element.hidden = element.muted = true;
    element.srcObject = current;
    document.body.append(element);
    void element.play().catch(() => {});
    state.demoSource = state.context.createMediaStreamSource(current);
    const level = state.demoLevel = state.context.createGain();
    level.gain.value = 0;
    level.gain.setTargetAtTime(screenAudioLevel, state.context.currentTime, .055);
    state.demoSource.connect(level).connect(state.mix);
  }

  removeDemoAudio(state) {
    state.demoSource?.disconnect();
    state.demoLevel?.disconnect();
    if (state.demoElement) {
      state.demoElement.pause();
      state.demoElement.srcObject = null;
      state.demoElement.remove();
    }
    state.demoStream = state.demoSource = state.demoLevel = state.demoElement = null;
  }

  syncPeer(peer) {
    this.removePeer(peer);
    const state = this.current;
    const stream = peer.voiceInput;
    if (!state?.voices || !stream?.getAudioTracks().length) return;
    const element = document.createElement('audio');
    element.hidden = element.muted = true;
    element.srcObject = stream;
    document.body.append(element);
    void element.play().catch(() => {});
    const source = state.context.createMediaStreamSource(stream);
    const limiter = createVoicePeakLimiter(state.context, state.volumes[peer.id] ?? 100);
    source.connect(limiter.input);
    limiter.output.connect(state.voices);
    this.sources.set(peer, { source, limiter, element });
  }

  setVolumes(volumes) {
    const state = this.current;
    if (!state) return;
    state.volumes = volumes ?? {};
    for (const [peer, { limiter }] of this.sources) {
      const percent = state.volumes[peer.id] ?? 100;
      limiter.level.gain.setTargetAtTime(percent / 100, state.context.currentTime, .02);
    }
  }

  removePeer(peer) {
    const input = this.sources.get(peer);
    if (!input) return;
    this.sources.delete(peer);
    input.source.disconnect();
    input.limiter.input.disconnect();
    input.limiter.level.disconnect();
    input.limiter.output.disconnect();
    input.element.pause();
    input.element.srcObject = null;
    input.element.remove();
  }

  close(report = true) {
    const state = this.current;
    if (!state) return;
    this.current = null;
    clearTimeout(state.disconnect);
    if (state.peer) {
      state.peer.onconnectionstatechange = null;
      state.peer.ontrack = null;
      state.peer.ondatachannel = null;
      state.peer.close();
    }
    if (state.inputPlayer) {
      state.inputPlayer.pause();
      state.inputPlayer.srcObject = null;
      state.inputPlayer.remove();
    }
    for (const peer of this.sources.keys()) this.removePeer(peer);
    this.removeDemoAudio(state);
    state.voices?.disconnect();
    for (const track of state.mix?.stream.getTracks() ?? []) track.stop();
    if (state.forwardedCamera) this.useCamera(null);
    if (state.forwardedScreen) this.useScreen(null);
    if (state.active) this.useInput(null);
    if (state.viewing || state.screen) this.viewerChanged();
    if (report) this.report('voice-bridge-closed', { peer: state.id });
  }
}

if (typeof module !== 'undefined') module.exports = { CallPhoneVoice };
