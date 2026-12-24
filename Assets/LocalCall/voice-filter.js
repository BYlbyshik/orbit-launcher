class OrbitVoiceFilter extends AudioWorkletProcessor {
  static get parameterDescriptors() {
    return [
      { name: 'pitch', defaultValue: 0, minValue: -8, maxValue: 8, automationRate: 'k-rate' },
      { name: 'wet', defaultValue: 0.65, minValue: 0, maxValue: 1, automationRate: 'k-rate' },
      { name: 'gain', defaultValue: 1, minValue: 0, maxValue: 2, automationRate: 'k-rate' },
      { name: 'gate', defaultValue: 0, minValue: 0, maxValue: 1, automationRate: 'k-rate' }
    ];
  }

  constructor() {
    super();
    this.span = Math.ceil(sampleRate * .046);
    this.delay = new Float32Array(this.span * 2 + 8);
    this.index = 0;
    this.phase = 0;
    this.envelope = 0;
    this.level = 1;
  }

  read(delay) {
    const position = (this.index + this.delay.length - delay) % this.delay.length;
    const left = Math.floor(position);
    return this.delay[left] * (1 - (position - left)) +
      this.delay[(left + 1) % this.delay.length] * (position - left);
  }

  process(inputs, outputs, parameters) {
    const input = inputs[0][0];
    const output = outputs[0][0];
    if (!input || !output) return true;
    const pitch = parameters.pitch[0];
    const wet = pitch ? parameters.wet[0] : 0;
    const speed = 1 - Math.pow(2, pitch / 12);
    const gate = parameters.gate[0];
    const gain = parameters.gain[0];
    for (let i = 0; i < output.length; i++) {
      const current = input[i] || 0;
      this.delay[this.index] = current;
      this.envelope += (Math.abs(current) - this.envelope) * (Math.abs(current) > this.envelope ? .04 : .001);
      const target = gate && this.envelope < .013 ? .08 : 1;
      this.level += (target - this.level) * (target > this.level ? .025 : .0009);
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
