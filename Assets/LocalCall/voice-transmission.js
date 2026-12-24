'use strict';

class VoiceTransmission {
  constructor(port, started) {
    this.port = port;
    this.started = started;
    this.request = 0;
    this.open = false;
    this.wanted = false;
    if (port) port.onmessage = ({ data }) => this.ready(data);
  }

  update(input, output, wanted) {
    const next = !!input && !!output && wanted;
    if (input === this.input && output === this.output && next === this.wanted) return this.open;

    if (this.output) this.output.enabled = false;
    if (this.input) this.input.enabled = false;
    this.input = input;
    this.output = output;
    if (output) output.enabled = false;
    if (input) input.enabled = false;
    this.open = false;
    this.wanted = next;
    const request = ++this.request;
    if (this.port) this.port.postMessage({ type: 'prepare-voice', request });
    else if (next) this.enable();
    return this.open;
  }

  ready(message) {
    if (message?.type !== 'voice-ready' || message.request !== this.request ||
        !this.wanted || this.open || this.input.readyState !== 'live') return;
    this.port.postMessage({ type: 'start-voice', request: this.request });
    this.enable();
    this.started();
  }

  enable() {
    this.input.enabled = true;
    this.output.enabled = true;
    this.open = true;
  }
}
