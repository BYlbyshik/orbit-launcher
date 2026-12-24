'use strict';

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
