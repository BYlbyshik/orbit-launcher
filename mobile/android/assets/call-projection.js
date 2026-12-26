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
    if (withAudio && !run.audio && !run.audioBlocked)
      void this.captureAudio(run, run.audio = { abort: new AbortController() });
    else if (!withAudio) {
      this.stopAudio(run);
      run.audioBlocked = false;
    }
  }

  stopAudio(run) {
    const sound = run.audio;
    if (!sound) return;
    run.audio = null;
    clearTimeout(sound.retry);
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

  async captureAudio(run, sound, retries = 0) {
    const rate = 48000, frames = 1920;
    let number = '0', next = 0;
    let unavailable = false, delivered = 0;
    const active = () => this.current === run && run.audio === sound;
    try {
      while (active()) {
        const response = await fetch('/projection/audio?after=' + number, { cache: 'no-store', signal: sound.abort.signal });
        if (!active()) return;
        if (response.status === 204) {
          await new Promise(resolve => setTimeout(resolve, 30));
          continue;
        }
        if (!response.ok) {
          // Native capture retries transient recorder failures itself, returning
          // 204 until it has a new packet. Never retry a revoked grant.
          unavailable = response.status === 403 || response.status === 503;
          break;
        }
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
        if (++delivered === 25) retries = 0;
      }
    } catch { }
    if (active()) {
      // A WebView stream read can also fail independently of AudioRecord.
      // Keep video running, and cancel any delayed restart on hide/stop.
      this.stopAudio(run);
      if (unavailable || retries >= 2) run.audioBlocked = true;
      else {
        const pending = run.audio = { abort: new AbortController() };
        pending.retry = setTimeout(() => {
          if (this.current === run && run.audio === pending) void this.captureAudio(run, pending, retries + 1);
        }, 350 * (retries + 1));
      }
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
    let waitingSince = performance.now(), lastSent = 0;

    try {
      while (this.current === run) {
        const response = await fetch('/projection/frame?after=' + number, { cache: 'no-store', signal: run.abort.signal });
        if (this.current !== run) break;
        if (response.status === 204) {
          // During a rotation we may already have a live canvas track showing
          // the previous orientation. A paused/static image is not a failure.
          if (!run.track || response.headers.get('X-Orbit-Waiting') === '1') {
            waitingSince ??= performance.now();
            if (performance.now() - waitingSince > 6500) throw new Error('No screen frames');
          } else {
            waitingSince = null;
            // A relay can attach the viewer only after it has seen our first
            // keyframe. Give late viewers a fresh frame on a static screen,
            // without re-encoding a JPEG or replaying a superseded surface.
            if (performance.now() - lastSent >= 1000) {
              drawing.drawImage(canvas, 0, 0, 1, 1, 0, 0, 1, 1);
              run.track.requestFrame?.();
              lastSent = performance.now();
            }
          }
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
          waitingSince = null;
          lastSent = performance.now();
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
