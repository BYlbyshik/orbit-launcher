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

function playCallScreenAudio(player, failed = () => {}) {
  if (!player.paused || screenAudioFade.has(player)) return;
  const fade = {};
  screenAudioFade.set(player, fade);
  player.volume = 0;
  void player.play().then(() => {
    const start = performance.now();
    const update = now => {
      if (screenAudioFade.get(player) !== fade) return;
      if (player.paused) { screenAudioFade.delete(player); return; }
      const progress = Math.max(0, Math.min(1, (now - start) / screenFadeMs));
      player.volume = screenAudioLevel * progress * progress * (3 - 2 * progress);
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
