'use strict';

class CallProjection {
  constructor(replace, fail, replaceAudio = () => {}) {
    this.replace = replace;
    this.fail = fail;
    this.replaceAudio = replaceAudio;
    this.pending = Promise.resolve();
    this.audioPending = Promise.resolve();
  }

  update(on, withAudio = false) {
    if (!on) {
      const current = this.current;
      if (!current) return;
      this.current = null;
      this.stopAudio(current);
      current.abort.abort();
      current.track?.stop();
      void this.attach(null, null).catch(() => {});
      return;
    }
    if (!this.current) void this.capture(this.current = { abort: new AbortController() });
    const run = this.current;
    if (withAudio && !run.audio)
      void this.captureAudio(run, run.audio = { abort: new AbortController() });
    else if (!withAudio) this.stopAudio(run);
  }

  stopAudio(run) {
    const sound = run.audio;
    if (!sound) return;
    run.audio = null;
    sound.abort.abort();
    sound.track?.stop();
    void sound.context?.close().catch(() => {});
    void this.attachAudio(null).catch(() => {});
  }

  attachAudio(track, run, sound) {
    this.audioPending = this.audioPending.catch(() => {}).then(async () => {
      if (run && (this.current !== run || run.audio !== sound)) return;
      await this.replaceAudio(track);
    });
    return this.audioPending;
  }

  async captureAudio(run, sound) {
    const rate = 48000, frames = 1920;
    let number = '0', next = 0;
    const active = () => this.current === run && run.audio === sound;
    try {
      while (active()) {
        const response = await fetch('/projection/audio?after=' + number, { cache: 'no-store', signal: sound.abort.signal });
        if (!active()) return;
        if (response.status === 204) {
          await new Promise(resolve => setTimeout(resolve, 30));
          continue;
        }
        if (!response.ok) break;
        number = response.headers.get('X-Orbit-Audio') ?? number;
        const pcm = new DataView(await response.arrayBuffer());
        if (!active()) return;
        if (pcm.byteLength !== frames * 4) break;
        if (!sound.context) {
          sound.context = new AudioContext({ sampleRate: rate });
          sound.destination = sound.context.createMediaStreamDestination();
          sound.track = sound.destination.stream.getAudioTracks()[0];
          await sound.context.resume();
          await this.attachAudio(sound.track, run, sound);
          if (!active()) return;
        }

        const context = sound.context;
        const time = context.currentTime;
        if (next - time > .18) continue;
        if (next < time + .008) next = time + .055;
        const buffer = context.createBuffer(2, frames, rate);
        const left = buffer.getChannelData(0), right = buffer.getChannelData(1);
        for (let frame = 0; frame < frames; frame++) {
          left[frame] = pcm.getInt16(frame * 4, true) / 32768;
          right[frame] = pcm.getInt16(frame * 4 + 2, true) / 32768;
        }
        const source = context.createBufferSource();
        source.buffer = buffer;
        source.connect(sound.destination);
        source.onended = () => source.disconnect();
        source.start(next);
        next += buffer.duration;
      }
    } catch { }
    if (active()) {
      // Keep video running if the device or the playing app cannot share audio.
      sound.abort.abort();
      sound.track?.stop();
      void sound.context?.close().catch(() => {});
      sound.context = sound.track = null;
      void this.attachAudio(null).catch(() => {});
    }
  }

  attach(track, run) {
    this.pending = this.pending.catch(() => {}).then(async () => {
      if (run && this.current !== run) return;
      await this.replace(track);
    });
    return this.pending;
  }

  async capture(run) {
    const canvas = document.createElement('canvas');
    const drawing = canvas.getContext('2d', { alpha: false });
    let number = '0';
    let lastFrame = performance.now();

    try {
      while (this.current === run) {
        const response = await fetch('/projection/frame?after=' + number, { cache: 'no-store', signal: run.abort.signal });
        if (this.current !== run) break;
        if (response.status === 204) {
          if (!run.track && performance.now() - lastFrame > 6500) throw new Error('No screen frames');
          continue;
        }
        if (!response.ok) throw new Error('Screen capture ended');
        const bitmap = await createImageBitmap(await response.blob());
        try {
          if (this.current !== run) break;
          if (canvas.width !== bitmap.width || canvas.height !== bitmap.height) {
            canvas.width = bitmap.width;
            canvas.height = bitmap.height;
          }
          drawing.drawImage(bitmap, 0, 0);
          if (!run.track) {
            run.track = canvas.captureStream(0).getVideoTracks()[0];
            if (typeof run.track.requestFrame !== 'function') {
              run.track.stop();
              run.track = canvas.captureStream(30).getVideoTracks()[0];
            }
            if ('contentHint' in run.track) run.track.contentHint = 'detail';
            await this.attach(run.track, run);
            if (this.current !== run) break;
          }
          run.track.requestFrame?.();
          lastFrame = performance.now();
          number = response.headers.get('X-Orbit-Frame') ?? number;
        } finally { bitmap.close(); }
      }
    } catch {
      if (this.current === run) {
        this.update(false);
        this.fail();
      }
    }
  }
}

async function replaceProjectedTrack(sender, track) {
  await sender.replaceTrack(track);
  if (!track) return;
  const parameters = sender.getParameters();
  if (parameters.encodings?.length) {
    parameters.encodings[0].maxBitrate = 2500000;
    parameters.encodings[0].maxFramerate = 30;
    await sender.setParameters(parameters).catch(() => {});
  }
}
