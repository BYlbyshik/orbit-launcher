'use strict';

class VoiceTransmission {
  constructor(port, changed) {
    this.port = port;
    this.changed = changed;
    this.request = 0;
    this.open = false;
    this.wanted = false;
    this.until = 0;
    if (port) port.onmessage = ({ data }) => this.ready(data);
  }

  update(input, output, wanted, until = 0) {
    const next = !!input && !!output && wanted && (!until || !!this.port && until > Date.now());
    const expiry = next ? until : 0;
    if (input === this.input && output === this.output && next === this.wanted && !!expiry === !!this.until) {
      this.renew(expiry);
      return this.open;
    }

    if (this.output) this.output.enabled = false;
    if (this.input) this.input.enabled = false;
    this.input = input;
    this.output = output;
    if (output) output.enabled = false;
    if (input) input.enabled = false;
    this.open = false;
    this.wanted = next;
    this.until = expiry;
    const request = ++this.request;
    if (this.port) this.port.postMessage({ type: 'prepare-voice', request });
    else if (next) this.enable();
    return this.open;
  }

  renew(until) {
    if (!this.until || until <= this.until) return;
    this.until = until;
    if (this.open) this.port.postMessage({ type: 'renew-voice', request: this.request, until });
  }

  ready(message) {
    if (message?.request !== this.request || !this.wanted) return;
    if (message.type === 'voice-expired' || message.type === 'voice-ready' && this.until && this.until <= Date.now()) {
      this.update(this.input, this.output, false);
      this.changed(false);
      return;
    }
    if (message.type !== 'voice-ready' || this.open ||
        this.input.readyState !== 'live' || this.output.readyState !== 'live') return;
    this.port.postMessage({ type: 'start-voice', request: this.request, until: this.until });
    this.enable();
    this.changed(true);
  }

  enable() {
    this.input.enabled = true;
    this.output.enabled = true;
    this.open = true;
  }
}
