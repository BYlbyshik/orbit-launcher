'use strict';

const voicePeakCurve = Float32Array.from({ length: 1025 }, (_, i) => {
  const sample = i / 512 - 1;
  const amplitude = Math.abs(sample);
  return amplitude <= .5 ? sample : Math.sign(sample) * (.5 + .11 * Math.tanh((amplitude - .5) / .11));
});

function createVoicePeakLimiter(context, volume = 100) {
  const compressor = context.createDynamicsCompressor();
  compressor.threshold.value = -18;
  compressor.knee.value = 8;
  compressor.ratio.value = 12;
  compressor.attack.value = .003;
  compressor.release.value = .18;
  const level = context.createGain();
  level.gain.value = Math.max(0, Math.min(200, volume)) / 100;
  const ceiling = context.createWaveShaper();
  ceiling.curve = voicePeakCurve;
  compressor.connect(level).connect(ceiling);
  return { input: compressor, output: ceiling, level };
}

function incomingCallVoice(context, stream, meter, volume = 100) {
  const source = context.createMediaStreamSource(stream);
  const limiter = createVoicePeakLimiter(context, volume);
  const out = context.createMediaStreamDestination();
  source.connect(meter);
  source.connect(limiter.input);
  limiter.output.connect(out);
  return {
    stream: out.stream,
    setVolume(volume) {
      limiter.level.gain.setTargetAtTime(Math.max(0, Math.min(200, volume)) / 100, context.currentTime, .02);
    },
    close() {
      source.disconnect();
      limiter.input.disconnect();
      limiter.level.disconnect();
      limiter.output.disconnect();
      for (const track of out.stream.getTracks()) track.stop();
    }
  };
}

const screenAudioLevel = .32;
const screenFadeMs = 250;
const screenAudioFade = new WeakMap();

function playCallScreenAudio(player, failed = () => {}, level = screenAudioLevel, hidden = false) {
  level = Number.isFinite(level) ? Math.min(1, Math.max(0, level)) : screenAudioLevel;
  const active = screenAudioFade.get(player);
  if (active) {
    active.level = level;
    // A hidden WebView can suspend animation frames, even halfway through a fade.
    if (hidden) {
      active.instant = true;
      player.volume = level;
      if (active.frame != null) {
        cancelAnimationFrame(active.frame);
        screenAudioFade.delete(player);
      }
    }
    return;
  }
  if (!player.paused) {
    if (player.volume !== level) player.volume = level;
    return;
  }
  const fade = { level, instant: hidden };
  screenAudioFade.set(player, fade);
  player.volume = hidden ? level : 0;
  void player.play().then(() => {
    if (screenAudioFade.get(player) !== fade) return;
    if (fade.instant) {
      player.volume = fade.level;
      screenAudioFade.delete(player);
      return;
    }
    const start = performance.now();
    const update = now => {
      if (screenAudioFade.get(player) !== fade) return;
      if (player.paused) { screenAudioFade.delete(player); return; }
      const progress = Math.max(0, Math.min(1, (now - start) / screenFadeMs));
      player.volume = fade.level * progress * progress * (3 - 2 * progress);
      if (progress === 1) screenAudioFade.delete(player);
      else fade.frame = requestAnimationFrame(update);
    };
    if (screenAudioFade.get(player) === fade) fade.frame = requestAnimationFrame(update);
  }).catch(() => {
    if (screenAudioFade.get(player) !== fade) return;
    screenAudioFade.delete(player);
    failed();
  });
}

function stopCallScreenAudio(player) {
  const fade = screenAudioFade.get(player);
  if (fade?.frame != null) cancelAnimationFrame(fade.frame);
  screenAudioFade.delete(player);
  if (!player.paused) player.pause();
}

class CallOutput {
  constructor(audio, changed) {
    this.audio = audio;
    this.changed = changed;
    this.revision = 0;
    this.pending = Promise.resolve();
    this.unavailable = false;
    this.audio.muted = true;
  }

  pause() {
    this.revision++;
    this.audio.muted = true;
  }

  select(device, missing = false) {
    this.pause();
    const revision = this.revision;
    this.pending = this.pending.then(async () => {
      if (revision !== this.revision) return;
      let ready = false;
      if (!missing) {
        try {
          if (typeof this.audio.setSinkId === 'function') {
            await this.audio.setSinkId(device);
            ready = true;
          } else ready = !device;
        } catch { }
      }
      if (revision !== this.revision) return;
      this.unavailable = !ready;
      this.audio.muted = !ready;
      this.changed();
    });
    return this.pending;
  }

  close() {
    this.pause();
  }
}
