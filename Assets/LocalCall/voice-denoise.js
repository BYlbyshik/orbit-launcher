import createNoiseEngine from './rnnoise-sync.js';

const engine = {};
createNoiseEngine(engine);

class OrbitNoiseSuppressor {
  constructor() {
    this.state = engine._rnnoise_create(0);
    this.frame = engine._malloc(480 * Float32Array.BYTES_PER_ELEMENT) >> 2;
    this.samples = new Float32Array(480);
    this.index = 0;
  }

  reset() {
    engine._rnnoise_init(this.state, 0);
    this.samples.fill(0);
    this.index = 0;
  }

  process(sample) {
    const index = this.index;
    const denoised = this.samples[index] / 32768;
    this.samples[index] = sample * 32768;
    if (++this.index === 480) {
      engine.HEAPF32.set(this.samples, this.frame);
      const pointer = this.frame << 2;
      engine._rnnoise_process_frame(this.state, pointer, pointer);
      this.samples.set(engine.HEAPF32.subarray(this.frame, this.frame + 480));
      this.index = 0;
    }
    return denoised;
  }
}

// Each call or microphone test owns its own audio context and worklet.
globalThis.OrbitNoiseSuppressor = OrbitNoiseSuppressor;
