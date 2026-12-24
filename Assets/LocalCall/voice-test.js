'use strict';

class VoiceTest {
  constructor(preferences) {
    this.preferences = preferences;
    this.toggle = byId('voiceTestToggle');
    this.listen = byId('voiceTestListen');
    this.audio = byId('voiceTestAudio');
    this.audio.volume = .35;
    this.status = byId('voiceTestStatus');
    this.clipping = byId('voiceTestClip');
    this.meters = [byId('voiceTestInput'), byId('voiceTestOutput')];
    this.samples = new Float32Array(512);
    this.outputChange = Promise.resolve();
    this.nextRequest = 0;
    this.toggle.addEventListener('click', event => {
      if (!event.isTrusted) return;
      if (this.session) this.stop();
      else void this.start();
    });
    this.listen.addEventListener('click', () => this.toggleMonitor());
    document.addEventListener('visibilitychange', () => { if (document.hidden) this.stop(); });
    byId('voiceTest').hidden = false;
  }

  async start() {
    this.stop();
    const settings = this.preferences();
    const session = {
      request: ++this.nextRequest, input: settings.input, echo: settings.echo,
      noise: browserNoise(settings), clipUntil: 0
    };
    this.session = session;
    this.toggle.textContent = 'Отменить';
    this.toggle.setAttribute('aria-pressed', 'true');
    this.status.textContent = 'Подключаем микрофон…';

    try {
      const context = session.context = new AudioContext({ latencyHint: 'interactive', sampleRate: 48000 });
      void context.resume().catch(() => {});
      if (settings.noise === '3') {
        session.filter = await createVoiceFilter(context).catch(() => null);
        if (this.session !== session) return;
        session.noise = browserNoise(settings, session.filter);
      }
      // WebView2 does not identify which getUserMedia call raised its permission event.
      if (this.captureInFlight) await this.captureInFlight.catch(() => {});
      if (this.session !== session) return;
      const allowed = await new Promise(resolve => {
        session.permissionResult = resolve;
        session.permissionTimer = setTimeout(() => resolve(false), 3000);
        send('voice-test-start', { request: session.request });
      });
      clearTimeout(session.permissionTimer);
      session.permissionResult = null;
      if (this.session !== session) return;
      if (!allowed) {
        this.stop('Не удалось начать проверку. Откройте настройки голоса и попробуйте ещё раз.');
        return;
      }
      const capture = navigator.mediaDevices.getUserMedia({ audio: microphoneConstraints(settings, session.filter) });
      this.captureInFlight = capture;
      let stream;
      try { stream = await capture; }
      finally { if (this.captureInFlight === capture) this.captureInFlight = null; }
      if (this.session !== session) { stop(stream); return; }
      session.stream = stream;
      const track = liveTrack(stream, 'audio');
      if (!track) throw new Error('No live microphone track');
      track.addEventListener('ended', () => {
        if (this.session === session) this.stop('Микрофон отключился. Подключите устройство и повторите проверку.');
      }, { once: true });

      if (settings.noise !== '3') session.filter = await createVoiceFilter(context).catch(() => null);
      if (this.session !== session) return;

      const source = context.createMediaStreamSource(stream);
      const input = context.createAnalyser();
      const output = context.createAnalyser();
      input.fftSize = output.fftSize = this.samples.length;
      const destination = session.destination = context.createMediaStreamDestination();
      source.connect(input);
      if (session.filter) {
        input.connect(session.filter);
        session.filter.connect(output);
        this.updateFilter();
      } else input.connect(output);
      output.connect(destination);
      this.audio.srcObject = destination.stream;
      this.toggle.textContent = 'Остановить';
      this.status.textContent = session.filter ? 'Микрофон включён. Сигнал остаётся на этом компьютере.'
        : 'Микрофон включён. Звуковые эффекты недоступны.';
      if (settings.noise === '3' && !session.filter?.orbitDenoise)
        this.status.textContent = 'RNNoise недоступен. Используется обычное шумоподавление.';
      byId('voiceTestMeters').hidden = false;
      byId('voiceTestMonitor').hidden = false;
      session.timer = setInterval(() => this.sample(session, input, output), 90);
      this.selectOutput();
      void refreshDevices();
    } catch (error) {
      if (this.session !== session) return;
      this.stop(error?.name === 'NotAllowedError' ? 'Проверьте доступ Orbit к микрофону в настройках Windows.'
        : 'Не удалось включить микрофон. Выберите устройство и повторите проверку.');
    }
  }

  receivePermission({ request, allowed }) {
    if (this.session?.request === request) this.session.permissionResult?.(allowed === true);
  }

  sample(session, input, output) {
    if (this.session !== session) return;
    [input, output].forEach((analyser, index) => {
      const rms = measure(analyser, this.samples);
      const db = 20 * Math.log10(Math.max(rms, .001));
      this.meters[index].value = Math.max(0, Math.min(1, (db + 60) / 60));
      if (this.samples.some(value => Math.abs(value) >= .985)) session.clipUntil = performance.now() + 700;
    });
    this.clipping.hidden = performance.now() >= session.clipUntil;
  }

  updateFilter() {
    applyVoiceFilter(this.session?.filter, this.preferences());
  }

  changeCapture() {
    const session = this.session;
    if (!session) return;
    const values = this.preferences();
    if (session.input !== values.input || session.echo !== values.echo || session.noise !== browserNoise(values, session.filter))
      void this.start();
  }

  selectOutput() {
    const session = this.session;
    if (!session?.destination) return;
    const output = this.preferences().output;
    const notice = byId('voiceTestOutputStatus');
    this.muteMonitor();
    this.listen.disabled = true;
    notice.hidden = true;
    this.outputChange = this.outputChange.then(async () => {
      if (this.session !== session || this.preferences().output !== output) return;
      try {
        if (typeof this.audio.setSinkId === 'function') await this.audio.setSinkId(output);
        else if (output) throw new Error('Output selection unavailable');
        if (this.session === session && this.preferences().output === output) this.listen.disabled = false;
      } catch {
        if (this.session === session && this.preferences().output === output) notice.hidden = false;
      }
    });
  }

  toggleMonitor() {
    const session = this.session;
    if (!session?.destination || this.listen.disabled) return;
    if (!this.audio.muted) { this.muteMonitor(); return; }
    this.audio.muted = false;
    this.listen.textContent = 'Выключить прослушивание';
    this.listen.setAttribute('aria-pressed', 'true');
    void this.audio.play().catch(() => {
      if (this.session === session && this.audio.paused) this.muteMonitor();
    });
  }

  muteMonitor() {
    this.audio.muted = true;
    this.audio.pause();
    this.listen.textContent = 'Прослушать себя';
    this.listen.setAttribute('aria-pressed', 'false');
  }

  stop(message = 'Микрофон выключен.') {
    const session = this.session;
    if (!session) return;
    this.session = null;
    clearTimeout(session.permissionTimer);
    session.permissionResult?.(false);
    clearInterval(session.timer);
    this.muteMonitor();
    this.audio.srcObject = null;
    stop(session.stream);
    stop(session.destination?.stream);
    if (session.context) void session.context.close().catch(() => {});
    this.toggle.textContent = 'Проверить';
    this.toggle.setAttribute('aria-pressed', 'false');
    this.status.textContent = message;
    this.clipping.hidden = true;
    this.meters.forEach(meter => { meter.value = 0; });
    byId('voiceTestMeters').hidden = true;
    byId('voiceTestMonitor').hidden = true;
    byId('voiceTestOutputStatus').hidden = true;
    if (!disposed) send('voice-test-stop', { request: session.request });
  }
}
