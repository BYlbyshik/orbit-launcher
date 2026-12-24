class OrbitVoiceFilter extends AudioWorkletProcessor {
  static get parameterDescriptors() {
    return [
      { name: 'pitch', defaultValue: 0, minValue: -8, maxValue: 8, automationRate: 'k-rate' },
      { name: 'wet', defaultValue: 0.65, minValue: 0, maxValue: 1, automationRate: 'k-rate' },
      { name: 'gain', defaultValue: 1, minValue: 0, maxValue: 2, automationRate: 'k-rate' },
      { name: 'denoise', defaultValue: 0, minValue: 0, maxValue: 1, automationRate: 'k-rate' },
      { name: 'gate', defaultValue: 0, minValue: 0, maxValue: 1, automationRate: 'k-rate' },
      { name: 'threshold', defaultValue: .0126, minValue: .001, maxValue: .064, automationRate: 'k-rate' }
    ];
  }

  constructor(options) {
    super();
    this.span = Math.ceil(sampleRate * .046);
    this.delay = new Float32Array(this.span * 2 + 8);
    this.holdSamples = Math.round(sampleRate * .12);
    this.attack = 1 - Math.exp(-1 / (sampleRate * .001));
    this.release = 1 - Math.exp(-1 / (sampleRate * .024));
    this.transmitting = options?.processorOptions?.transmitting !== false;
    this.until = 0;
    if (sampleRate === 48000 && globalThis.OrbitNoiseSuppressor)
      this.denoiser = new globalThis.OrbitNoiseSuppressor();
    this.reset();
    this.port.onmessage = ({ data }) => {
      if (data?.type === 'prepare-voice') {
        this.transmitting = false;
        this.request = data.request;
        this.acknowledge = true;
        this.reset();
      } else if (data?.request === this.request && !this.acknowledge) {
        const start = data.type === 'start-voice' && !this.transmitting;
        const renew = data.type === 'renew-voice' && this.transmitting && this.until && data.until > this.until &&
          currentFrame < this.untilFrame && Date.now() < this.until;
        if (!start && !renew) return;
        if (start) {
          this.reset();
          this.transmitting = true;
        }
        // The frame bound also expires a burst if the system clock moves backwards.
        this.until = data.until || 0;
        if (this.until) this.untilFrame = currentFrame +
          Math.min(400, Math.max(0, this.until - Date.now())) * sampleRate / 1000;
      }
    };
  }

  reset() {
    this.delay.fill(0);
    this.index = 0;
    this.phase = 0;
    this.envelope = 0;
    this.level = 0;
    this.hold = 0;
    this.denoiser?.reset();
    this.denoiseActive = false;
  }

  read(delay) {
    const position = (this.index + this.delay.length - delay) % this.delay.length;
    const left = Math.floor(position);
    return this.delay[left] * (1 - (position - left)) +
      this.delay[(left + 1) % this.delay.length] * (position - left);
  }

  process(inputs, outputs, parameters) {
    const input = inputs[0]?.[0];
    const output = outputs[0]?.[0];
    if (!output) return true;
    if (this.transmitting && this.until && (currentFrame >= this.untilFrame || Date.now() >= this.until)) {
      this.transmitting = false;
      this.reset();
      this.port.postMessage({ type: 'voice-expired', request: this.request });
    }
    if (!this.transmitting || !input) {
      output.fill(0);
      if (this.acknowledge) {
        this.acknowledge = false;
        this.port.postMessage({ type: 'voice-ready', request: this.request });
      }
      return true;
    }
    const pitch = parameters.pitch[0];
    const wet = pitch ? parameters.wet[0] : 0;
    const speed = 1 - Math.pow(2, pitch / 12);
    const gate = parameters.gate[0];
    const denoise = this.denoiser && parameters.denoise?.[0] > 0;
    if (this.denoiseActive && !denoise) this.denoiser.reset();
    this.denoiseActive = denoise;
    const gain = parameters.gain[0];
    const threshold = parameters.threshold[0];
    for (let i = 0; i < output.length; i++) {
      const raw = input[i] || 0;
      const current = denoise ? this.denoiser.process(raw) : raw;
      this.delay[this.index] = current;
      const amplitude = Math.abs(current);
      this.envelope += (amplitude - this.envelope) * (amplitude > this.envelope ? this.attack : this.release);
      if (this.envelope >= threshold || this.hold > 0 && this.envelope >= threshold * .7)
        this.hold = this.holdSamples;
      else if (this.hold > 0) this.hold--;
      const target = gate && !this.hold ? .08 : 1;
      this.level += (target - this.level) * (target > this.level ? this.attack : this.release);
      let sample = current;
      if (wet) {
        this.phase = (this.phase + speed / this.span + 1) % 1;
        const second = (this.phase + .5) % 1;
        const blend = .5 - .5 * Math.cos(2 * Math.PI * this.phase);
        const shifted = this.read(2 + this.phase * this.span) * blend +
          this.read(2 + second * this.span) * (1 - blend);
        sample = sample * (1 - wet) + shifted * wet;
      }
      output[i] = Math.max(-1, Math.min(1, sample * gain * this.level));
      this.index = (this.index + 1) % this.delay.length;
    }
    return true;
  }
}

registerProcessor('orbit-voice-filter', OrbitVoiceFilter);
