// Orbit 3.0 • Media is carried by native WebRTC. Orbit only transports signaling.
(() => {
  'use strict';
  const root = document.getElementById('orbitCall');
  if (!root) return;

  root.innerHTML = '<div class="ocHead">' +
    '<span class="ocTitle"><i></i><strong id="callTitle">Звонок</strong></span>' +
    '<div class="ocButtons"><button type="button" id="callAudio">Аудио</button>' +
    '<button type="button" id="callVideo">Видео</button></div></div>' +
    '<div id="callStatus" role="status" aria-live="polite"></div>' +
    '<div class="ocButtons" id="callConsent" hidden>' +
    '<button type="button" id="callAccept" class="primary">Принять</button>' +
    '<button type="button" id="callDecline" class="danger">Отклонить</button></div>' +
    '<div id="callStage" hidden>' +
    '<video id="callRemote" autoplay playsinline disablepictureinpicture aria-label="Собеседник"></video>' +
    '<video id="callLocal" autoplay muted playsinline disablepictureinpicture aria-label="Вы"></video></div>' +
    '<div class="ocButtons" id="callTools" hidden>' +
    '<button type="button" id="callPlay" hidden>Включить воспроизведение</button>' +
    '<button type="button" id="callMic">Микрофон</button>' +
    '<button type="button" id="callCamera">Камера</button>' +
    '<button type="button" id="callEnd" class="danger">Завершить</button></div>' +
    '<div id="callStats" hidden>' +
    '<div class="ocReport"><span>RTP</span><span>Звук, Б</span><span>Видео, Б</span><span>Кадры</span>' +
    '<span>Приём</span><span id="callInAudio"></span><span id="callInVideo"></span><span id="callInFrames"></span>' +
    '<span>Отправка</span><span id="callOutAudio"></span><span id="callOutVideo"></span><span id="callOutFrames"></span></div>' +
    '<small id="callStatNote"></small></div>';

  const el = key => root.querySelector('#call' + key);
  const local = el('Local'), remote = el('Remote'), stats = el('Stats');
  local.muted = true;
  const supported = !!(window.isSecureContext && window.crypto && window.crypto.getRandomValues &&
    window.RTCPeerConnection && navigator.mediaDevices && navigator.mediaDevices.getUserMedia);
  let ctx = {}, active = null, message = '';
  const seen = new Set();
  const canSignal = () => ctx.online === true && !!ctx.session && ctx.verified === true &&
    ctx.ready === true && typeof window.orbitSignal === 'function';
  // Only an established call can survive an explicit transport pause. Losing
  // verification, capability or the original session still closes capture.
  const current = c => active === c && c.session === ctx.session && (canSignal() ||
    (ctx.paused && ctx.online && ctx.verified && c.established && c.canRepair));
  const video = c => c.media === 'video';
  const track = (c, kind) => c && c.stream && c.stream.getTracks().find(t => t.kind === kind);
  const stopped = stream => { if (stream) stream.getTracks().forEach(t => t.stop()); };
  const problem = text => Object.assign(new Error(text), { orbitCallError: true });

  function availability() {
    if (!ctx.online || !ctx.session) return 'Подключитесь к собеседнику, чтобы позвонить.';
    if (!ctx.verified) return 'Для звонка сверьте отпечаток с собеседником и подтвердите совпадение.';
    if (!supported) return 'В этом окне недоступны камера, микрофон или WebRTC. Нужен защищённый контекст.';
    if (!canSignal()) return 'Ожидаем подтверждения поддержки звонков от второй стороны.';
    return '';
  }

  function show(c, text) {
    if (active !== c) return;
    message = text;
    paint();
  }

  function paint() {
    const c = active, state = c ? c.state : 'idle', incoming = state === 'ringing';
    root.dataset.state = state;
    root.dataset.media = c ? c.media : '';
    el('Title').textContent = c ? (video(c) ? 'Видеозвонок' : 'Аудиозвонок') : 'Звонок';
    el('Status').textContent = message || availability() || 'Аудио использует микрофон. Видео также включает камеру.';
    for (const k of ['Audio','Video']) {
      el(k).hidden = !!c;
      el(k).disabled = !!c || !canSignal() || !supported;
    }
    el('Consent').hidden = !incoming;
    el('Accept').disabled = !incoming || !canSignal() || !supported;
    el('Decline').disabled = !incoming;
    el('Tools').hidden = !c || incoming;
    el('End').textContent = state === 'calling' ? 'Отменить' : 'Завершить';
    el('Stage').hidden = !(c && video(c) && c.stream);
    el('Play').hidden = !(c && c.blocked);
    for (const [k, kind, name] of [['Mic','audio','Микрофон'],['Camera','video','Камера']]) {
      const t = track(c, kind);
      el(k).hidden = !t;
      el(k).disabled = !t || t.readyState === 'ended';
      if (t) {
        el(k).setAttribute('aria-pressed', String(t.enabled));
        el(k).textContent = name + (t.enabled ? ' вкл.' : ' выкл.');
      }
    }
orbitScreen.draw(); orbitPhone?.draw();
  }

  function showStats(report, note) {
    const counters = {};
    if (report) report.forEach(r => {
      if (r.type !== 'inbound-rtp' && r.type !== 'outbound-rtp') return;
      const inbound = r.type === 'inbound-rtp', dir = inbound ? 'in' : 'out';
      const kind = r.kind || r.mediaType;
      if (kind !== 'audio' && kind !== 'video') return;
      const add = (name, value) => {
        if (Number.isFinite(value) && value >= 0)
          counters[dir + name] = (counters[dir + name] || 0) + value;
      };
      const bytes = inbound ? r.bytesReceived : r.bytesSent;
      add('Bytes', bytes);
      add(kind === 'audio' ? 'Audio' : 'Video', bytes);
      if (kind === 'video') add('Frames', inbound ? r.framesDecoded : r.framesEncoded);
    });
    for (const dir of ['in', 'out']) {
      for (const field of ['Audio','Video','Frames','Bytes']) {
        const value = counters[dir + field];
        stats.dataset[dir + field] = value === undefined ? '' : String(value);
        if (field !== 'Bytes') {
          const label = (dir === 'in' ? 'In' : 'Out') + field;
          el(label).textContent = value === undefined ? '—' : value.toLocaleString('ru-RU');
        }
      }
    }
    el('StatNote').textContent = note || 'Кадры приёма декодированы, отправки закодированы. Прочерк означает отсутствие данных.';
  }

  async function sample(c) {
    if (!current(c) || c.sampling || !c.pc) return;
    c.sampling = true;
    const sharing = c.orbitSharing;
    try {
      const report = await c.pc.getStats();
      if (current(c)) {
        showStats(report);
        if (sharing && sharing===c.orbitSharing) orbitScreen.sample(c, report);
      }
    } catch (_) {
      if (current(c)) showStats(null, 'Браузер не вернул статистику WebRTC.');
    } finally { c.sampling = false; }
  }

  function update(next) {
    const old = ctx;
    ctx = {
      online: next && next.online === true,
      ready: next && next.ready === true,
      paused: next?.paused === true && !next.ready,
      verified: next && next.verified === true,
      session: next && typeof next.session === 'string' ? next.session : '',
      stun: next && typeof next.stun === 'string' ? next.stun.trim() : ''
    };
    const changed = ctx.session !== old.session;
    if (changed) {
      seen.clear();
      message = '';
    }
    if (active && !current(active)) finish(active, 'Звонок остановлен. Сеанс Orbit изменился или связь потеряна.', false);
    if (active && ctx.paused !== old.paused) {
      if (ctx.paused) reconnect(active);
      else if (active.repair?.resume) active.repair.resume();
      else progress(active);
    }
    if ((!ctx.online && old.online) || changed) {
      stats.hidden = true;
      showStats(null);
    }
    if (!active && (old.online !== ctx.online || !ctx.verified || !ctx.ready)) message = '';
    if (changed || old.online !== ctx.online || old.verified !== ctx.verified || old.ready !== ctx.ready)
      paint();
  }

  function remember(id) {
    seen.add(id);
    if (seen.size > 128) seen.delete(seen.values().next().value);
  }
  function randomID() {
    const bytes = window.crypto.getRandomValues(new Uint8Array(16));
    return Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
  }

  async function signal(id, type, fields = {}) {
    const obj = { v: 1, id, type, ...fields };
    if (!canSignal() || new TextEncoder().encode(JSON.stringify(obj)).byteLength > 48 * 1024)
      throw problem('Сигнал недоступен или превышает ограничение Orbit в 48 КиБ.');
    try { await window.orbitSignal(obj); }
    catch (_) { throw problem('Не удалось передать сигнал звонка через Orbit. Проверьте соединение.'); }
  }

  function begin(id, media, caller) {
    remember(id);
    stats.hidden = true;
    showStats(null);
    const c = active = { id, media, caller, session: ctx.session, stun: ctx.stun,
      state: caller ? 'calling' : 'ringing', blocked: false, pc: null, stream: null,
      round: 0, repair: null, established: false, canRepair: false };
    deadline(c, 45000, 'Время ожидания ответа истекло.');
    return c;
  }

  function deadline(c, ms, reason) {
    clearTimeout(c.timer);
    c.timer = setTimeout(() => finish(c, reason), ms);
  }

  function finish(c, text, notify = true) {
    if (active !== c) return;
    const tell = notify && current(c);
orbitPhone?.retire(c,true); orbitScreen.retire(c);
    active = null;
    clearTimeout(c.timer);
    clearTimeout(c.repairTimer);
    clearTimeout(c.repair?.resend);
    c.repair = null;
    clearInterval(c.poll);
    if (c.cancelGather) c.cancelGather();
    if (c.pc) {
      c.pc.ontrack = c.pc.onconnectionstatechange = c.pc.oniceconnectionstatechange = null;
      c.pc.close();
    }
    for (const stream of [c.stream, c.remote]) {
      if (stream) for (const t of stream.getTracks()) t.onended = null;
      stopped(stream);
    }
    for (const tag of [local,remote]) {
      tag.pause();
      tag.srcObject = null;
    }
    // Permission prompts and pending picker promises can outlive the call.
    // They must not retain its video decoder, tracks or frame buffers.
    c.stream = c.remote = c.pc = null;
    if (!stats.hidden) el('StatNote').textContent = 'Последний снимок WebRTC. Прочерк означает отсутствие данных.';
    message = text;
    paint();
    if (tell) signal(c.id, notify === true ? 'end' : notify).catch(() => {});
  }

  function fail(c, error) {
    if (active !== c) return;
    const reason = {
      NotAllowedError: 'Нет разрешения на микрофон или камеру. Проверьте настройки приложения и системы.',
      NotFoundError: 'Не найден микрофон или камера для выбранного звонка.',
      NotReadableError: 'Устройство занято или недоступно.',
      OverconstrainedError: 'Устройство не поддерживает запрошенный формат.',
      SecurityError: 'Доступ к устройству заблокирован в этом окне.',
      AbortError: 'Запуск устройства прерван.'
    };
    finish(c, error && error.orbitCallError ? error.message :
      reason[error && error.name] || 'Не удалось установить медиасоединение WebRTC.');
  }

  function start(media) {
    if (active || !supported || !canSignal()) return;
    const c = begin(randomID(), media, true);
    show(c, 'Ждём ответа. После принятия звонка потребуется ' +
      (video(c) ? 'доступ к микрофону и камере.' : 'доступ к микрофону.'));
    signal(c.id, 'invite', {media}).catch(e => fail(c, e));
  }

  function serverOptions(uri) {
    if (!uri) return [];
    const m = /^stun:(?:[a-zA-Z0-9.-]{1,253}|\[[0-9a-fA-F:.]+\]):([1-9][0-9]{0,4})$/.exec(uri);
    if (!m || Number(m[1]) > 65535) throw problem('Проверьте адрес STUN, выбранный для этой сессии.');
    return [{ urls: uri }];
  }

  // Never apply peer-supplied ICE server settings. Accept one agreed media profile.
  function validate(sdp, c) {
    const bad = problem('Описание WebRTC не соответствует выбранному типу звонка.');
    if (typeof sdp !== 'string' || sdp.length > 49152 || sdp.includes('\0')) throw bad;
    const lines = sdp.split(/\r?\n/);
    const media = lines.filter(l => l.startsWith('m='));
    const sections = sdp.split(/(?:^|\r?\n)m=/).slice(1);
    if (sections.some(s => /^\S+ 0 /.test(s) && !/^a=bundle-only\r?$/m.test(s))) throw bad;
    if (media.length !== (video(c) ? 2 : 1) ||
        !media.some(l => l.startsWith('m=audio ')) ||
        (video(c) && !media.some(l => l.startsWith('m=video '))) ||
        !media.every(l => /^m=(?:audio|video) \d+ UDP\/TLS\/RTP\/SAVPF /.test(l)) ||
        !lines.some(l => l.startsWith('a=fingerprint:')) ||
        !lines.some(l => l.startsWith('a=ice-ufrag:')) ||
        !lines.some(l => l.startsWith('a=ice-pwd:'))) throw bad;
    const candidates = lines.filter(l => l.startsWith('a=candidate:'));
    if (!candidates.length) throw problem('Браузер не собрал адреса для прямого медиаканала.');
    for (const l of candidates) {
      const fields = l.trim().split(/\s+/);
      if (fields[6] !== 'typ' || !['host','srflx'].includes(fields[7])) throw bad;
    }
  }

  // One non-trickle SDP per direction. Cancel the gather listener on every exit.
  async function localDescription(c, type, repair = null) {
    const pc = c.pc;
    const desc = type === 'offer'
      ? await (repair ? pc.createOffer({iceRestart:true}) : pc.createOffer())
      : await pc.createAnswer();
    if (!current(c)) return;
    await pc.setLocalDescription(desc);
    if (!current(c)) return;
    // At restart Chromium may still report "complete" from the previous
    // generation before adding candidates to the new local description.
    const gathered = () => pc.iceGatheringState === 'complete' &&
      /^a=candidate:/m.test(pc.localDescription?.sdp || '');
    if (!gathered()) {
      await new Promise(resolve => {
        const done = () => {
          clearTimeout(timer);
          pc.removeEventListener('icegatheringstatechange', change);
          pc.removeEventListener('icecandidate', change);
          c.cancelGather = null;
          resolve();
        };
        const change = () => { if (gathered()) done(); };
        const timer = setTimeout(done, 10000);
        c.cancelGather = done;
        pc.addEventListener('icegatheringstatechange', change);
        pc.addEventListener('icecandidate', change);
        change();
      });
    }
    if (!current(c)) return;
    const sdp = pc.localDescription && pc.localDescription.sdp;
    validate(sdp, c);
    if (repair) {
      sendRepair(c, repair, type, sdp);
      return;
    }
    if (type === 'offer') c.expect = 'answer';
    await signal(c.id, type, {sdp, iceRestart:1});
  }

  async function remoteDescription(c, obj) {
    validate(obj.sdp, c);
    c.expect = null;
    await c.pc.setRemoteDescription({type: obj.type, sdp: obj.sdp});
    c.canRepair = obj.iceRestart === 1;
if (current(c) && obj.type==='offer' && c.orbitNoCamera) {
                      const link=c.pc.getTransceivers().find(t=>t.receiver.track.kind==='video');
                      if(link) link.direction='sendrecv';
                    }
    if (current(c) && obj.type === 'offer') await localDescription(c, 'answer');
  }

  async function play(c) {
    if (!current(c) || !remote.srcObject) return;
    const attempt = c.playAttempt = (c.playAttempt || 0) + 1;
    let blocked = false;
    try { await remote.play(); }
    catch (_) { blocked = true; }
    if (!current(c) || attempt !== c.playAttempt) return;
    c.blocked = blocked;
    paint();
  }

  // Recover the existing peer connection, never place or answer another
  // call. Only the original caller makes offers, including simultaneous loss.
  function reconnect(c) {
    if (c.state !== 'reconnecting') {
      c.state = 'reconnecting';
      c.attempts = 0;
      orbitPhone?.retire(c);
      if (c.orbitSharing || c.orbitPending) void orbitScreen.end(c);
      deadline(c, c.established && c.canRepair ? 27000 : 12000,
        'Медиасвязь не восстановилась. Проверьте подключение к собеседнику.');
    }
    if (ctx.paused) {
      show(c, 'Звонок активен. Ждём восстановления сети Orbit…');
      return;
    }
    if (c.repair || c.repairTimer) return;
    show(c, 'Медиасвязь прервалась. Ждём восстановления…');
    if (!c.established || !c.canRepair || c.attempts >= 2) return;
    // Let brief handovers heal without negotiation. A second attempt can
    // pick up an address assigned after the first network change.
    c.repairTimer = setTimeout(() => {
      c.repairTimer = null;
      if (!current(c) || !canSignal() || c.state !== 'reconnecting' || c.repair) return;
      if (c.caller) startRepair(c);
      else {
        ++c.attempts;
        signal(c.id, 'ice-request', {round:c.round + 1}).catch(() => {});
        reconnect(c);
      }
    }, c.attempts ? 5200 : 900);
  }

  function startRepair(c, offer = null) {
    if (c.repair || c.pc.signalingState !== 'stable' || !canSignal()) return;
    if (!offer && c.state === 'connected' && performance.now() - c.lastRepair < 3000) return;
    reconnect(c);
    clearTimeout(c.repairTimer);
    c.repairTimer = null;
    if (c.caller) ++c.attempts;
    c.lastRepair = performance.now();
    const repair = c.repair = {round:++c.round};
    show(c, 'Ищем новый прямой маршрут для звонка…');
    const task = offer ? answerRepair(c, repair, offer) : localDescription(c, 'offer', repair);
    task.catch(() => repairFailed(c, repair));
  }

  function repairFailed(c, repair) {
    if (current(c) && c.repair === repair)
      finish(c, 'Не удалось восстановить медиаканал текущего звонка.');
  }

  function completeRepair(c, repair) {
    if (!current(c) || c.repair !== repair) return;
    clearTimeout(repair.resend);
    c.repair = null;
    progress(c);
  }

  function sendRepair(c, repair, type, sdp) {
    let remaining = 2;
    const send = async () => {
      if (!current(c) || c.repair !== repair || repair.sending || repair.applying) return;
      if (!canSignal()) { repair.resume = send; return; }
      repair.resume = null;
      repair.sending = true;
      repair.awaiting = type === 'offer';
      try {
        await signal(c.id, 'ice-' + type, {round:repair.round, sdp});
        if (type === 'answer') completeRepair(c, repair);
      } catch {
        if (!current(c) || c.repair !== repair || repair.applying) return;
        if (ctx.paused) repair.resume = send;
        else if (remaining-- > 0) repair.resend = setTimeout(send, 1200);
        else repairFailed(c, repair);
      } finally { repair.sending = false; }
    };
    void send();
  }

  async function answerRepair(c, repair, sdp) {
    await c.pc.setRemoteDescription({type:'offer', sdp});
    if (current(c) && c.repair === repair) await localDescription(c, 'answer', repair);
  }

  function receiveRepair(c, obj) {
    if (!c.established || !c.canRepair || !Number.isSafeInteger(obj.round) ||
        !['connected','reconnecting'].includes(c.state)) return;
    const next = obj.round === c.round + 1 && !c.repair;
    if (obj.type === 'ice-request') {
      if (next && c.caller && !(c.state === 'reconnecting' && c.attempts >= 2)) startRepair(c);
      return;
    }
    const repair = c.repair;
    if (obj.type === 'ice-offer') {
      if (c.caller || !next) return;
    } else if (obj.type !== 'ice-answer' || !c.caller || !repair?.awaiting ||
               repair.applying || repair.round !== obj.round) return;
    // A restart may change ICE credentials and addresses, not the DTLS
    // endpoint or agreed media sections. Never install peer-supplied servers.
    try { validate(obj.sdp, c); } catch { return; }
    const previous = c.pc.remoteDescription?.sdp;
    const identity = sdp => sdp.split(/\r?\n/).filter(line =>
      /^a=(fingerprint|mid):/.test(line) || line.startsWith('m=')).map(line =>
        line.startsWith('m=') ? line.split(' ')[0] : line).join('\n');
    const ufrag = sdp => /^a=ice-ufrag:([^\r\n]+)/m.exec(sdp)?.[1];
    if (!previous || identity(previous) !== identity(obj.sdp) || !ufrag(obj.sdp) ||
        ufrag(previous) === ufrag(obj.sdp)) return;
    if (obj.type === 'ice-offer') startRepair(c, obj.sdp);
    else {
      repair.applying = true;
      c.pc.setRemoteDescription({type:'answer', sdp:obj.sdp})
        .then(() => completeRepair(c, repair), () => repairFailed(c, repair));
    }
  }

  function progress(c) {
    if (!current(c)) return;
    const pc = c.pc, state = pc.connectionState, ice = pc.iceConnectionState;
    const failed = state === 'failed' || ice === 'failed';
    if (state === 'closed' || ice === 'closed' || (failed && !(c.canRepair && c.established))) {
      finish(c, 'Не удалось сохранить прямой медиаканал. Проверьте сеть и повторите звонок.');
    } else if (ctx.paused || failed || state === 'disconnected' || ice === 'disconnected') {
      reconnect(c);
    } else if (c.repair || (c.state === 'reconnecting' && ice === 'checking')) {
      return;
    } else if (state === 'connected' || (!state && (ice === 'connected' || ice === 'completed'))) {
      clearTimeout(c.timer);
      clearTimeout(c.repairTimer);
      c.repairTimer = null;
      c.established = true;
      c.state = 'connected';
      show(c, 'Медиаканал подключён');
      sample(c);
    }
  }

  async function prepare(c) {
    if (!current(c)) return;
    c.state = 'preparing';
    deadline(c, 45000, 'Истекло время доступа к микрофону или камере.');
    show(c, (video(c) && !c.orbitNoCamera) ? 'Разрешите доступ к микрофону и камере.' : 'Разрешите доступ к микрофону.');
    const iceServers = serverOptions(c.stun);
    const stream = await navigator.mediaDevices.getUserMedia({
      audio: true,
      video: (video(c) && !c.orbitNoCamera) ? {facingMode: {ideal: 'user'}, width: {ideal: 640}, height: {ideal: 480},
        frameRate: {ideal: 24, max: 30}} : false
    });
    // Permission prompts cannot be revoked while open. Retire a late stream immediately.
    if (!current(c)) { stopped(stream); return; }
    c.stream = stream;
    if (!track(c, 'audio') || ((video(c) && !c.orbitNoCamera) && !track(c, 'video')))
      throw problem('Браузер не предоставил все устройства для звонка.');
    const pc = c.pc = new RTCPeerConnection({iceServers, bundlePolicy: 'max-bundle'});
    c.remote = new MediaStream();
    pc.onconnectionstatechange = pc.oniceconnectionstatechange = () => progress(c);
    pc.ontrack = ev => {
      if (!current(c)) return;
      c.remote.addTrack(ev.track);
      ev.track.onended = () => finish(c, 'Собеседник остановил передачу.');
      if (remote.srcObject !== c.remote) remote.srcObject = c.remote;
      play(c);
    };
    stream.getTracks().forEach(t => {
      if (t.readyState !== 'live') throw problem('Источник звука или видео остановлен.');
      t.onended = () => finish(c, 'Микрофон или камера отключены системой.');
      pc.addTrack(t, stream);
    });
if(c.orbitNoCamera && c.caller) pc.addTransceiver('video',{direction:'sendrecv'});
    if (video(c) && !c.orbitNoCamera) {
      local.srcObject = stream;
      local.play().catch(() => {});
    }
    c.state = 'connecting';
    deadline(c, c.caller ? 45000 : 90000, 'Не удалось открыть прямой медиаканал за отведённое время.');
    show(c, 'Устанавливаем прямое соединение WebRTC…');
    stats.hidden = false;
    c.poll = setInterval(() => sample(c), 1000);
    if (c.caller) await localDescription(c, 'offer');
    else {
      c.expect = 'offer';
      await signal(c.id, 'accept');
    }
  }

  function receive(obj) {
    if (!canSignal() || !obj || obj.v !== 1 || typeof obj.id !== 'string' ||
        !/^[0-9a-f]{32}$/.test(obj.id) || typeof obj.type !== 'string') return;
    const c = active;
    if (obj.type === 'invite') {
      if (!['audio','video'].includes(obj.media) || seen.has(obj.id) || (c && c.id === obj.id)) return;
      if (!supported) {
        remember(obj.id);
        // A missing media engine is not an explicit decline. Older clients
        // understand "end" even when they cannot display the reason.
        signal(obj.id, 'end', {reason: 'unsupported'}).catch(() => {});
        return;
      }
      // Glare: keep the lower ID. Yielding never accepts the peer's invitation.
      if (c && (c.state !== 'calling' || c.id < obj.id)) {
        remember(obj.id);
        signal(obj.id, 'busy').catch(() => {});
        return;
      }
      if (c) finish(c, '', false);
      const incoming = begin(obj.id, obj.media, false);
      const prompt = video(incoming) ? 'Входящий видеозвонок. Нужны камера и микрофон.' :
        'Входящий аудиозвонок. Нужен микрофон.';
      show(incoming, (c ? 'Встречный вызов. ' : '') + prompt);
      return;
    }
    if (!c || !current(c) || c.id !== obj.id) return;
    if (obj.type === 'end') {
      finish(c, c.caller && c.state === 'calling' && obj.reason === 'unsupported'
        ? 'У собеседника недоступен WebRTC. Проверьте поддержку звонков на его устройстве.'
        : 'Собеседник завершил звонок.', false);
    } else if (c.state === 'calling' && c.caller) {
      if (obj.type === 'accept') prepare(c).catch(e => fail(c, e));
      if (obj.type === 'busy') finish(c, 'Собеседник занят.', false);
      if (obj.type === 'decline') finish(c, 'Собеседник отклонил звонок.', false);
    } else if (obj.type.startsWith('ice-')) {
      receiveRepair(c, obj);
    } else if (c.expect && obj.type === c.expect) {
      remoteDescription(c, obj).catch(e => fail(c, e));
    }
  }

  el('Audio').onclick = () => start('audio');
  el('Video').onclick = () => start('video');
  el('Accept').onclick = () => {
    const c = active;
    if (c && c.state === 'ringing' && current(c) && supported)
      prepare(c).catch(e => fail(c, e));
  };
  el('Decline').onclick = () => {
    if (active && active.state === 'ringing') finish(active, 'Звонок отклонён.', 'decline');
  };
  el('End').onclick = () => { if (active) finish(active, 'Звонок завершён.'); };
  el('Play').onclick = () => { if (active) play(active); };
  for (const [key, kind] of [['Mic','audio'],['Camera','video']]) {
    el(key).onclick = () => {
if(kind==='audio' && orbitPhone?.toggle()) return;
      const t = track(active, kind);
      if (t) {
        t.enabled = !t.enabled;
        if (kind==='video') orbitScreen.camera(active);
        paint();
      }
    };
  }
  window.addEventListener('pagehide', () => { if (active) finish(active, 'Окно закрыто.'); });
  showStats(null);
/* orbit:screen */
/* orbit:phone */
  paint();
  window.OrbitCall = {update, receive, background() { if (active) finish(active, 'Звонок завершён при сворачивании приложения.'); }};
})();
