;(() => {
  'use strict';
  const MAX = 16 * 1024 * 1024, PART = 16 * 1024, WINDOW = 8;
  const IDLE = 45000, DECISION = 120000;
  const hashPattern = /^[0-9a-f]{64}$/;
  let ui, current = null, session = '', blocked = 'Подготовка канала…', note = '', warning = false;
  let pickerSession = '';
  const hex = bytes => Array.from(bytes, n => n.toString(16).padStart(2, '0')).join('');
  const digest = async data => hex(new Uint8Array(await window.crypto.subtle.digest('SHA-256', data)));
  const sizeText = n => n < 1024 ? n + ' Б' :
    (n < 1048576 ? (n / 1024).toFixed(1) + ' КиБ' : (n / 1048576).toFixed(2) + ' МиБ');
  const validSize = n => Number.isSafeInteger(n) && n >= 0 && n <= MAX;

  // A suggested basename only. Never pass a path, MIME type or URL from a peer.
  function safeName(input) {
    let name = input.normalize('NFKC').split(/[\\/]/).pop()
      .replace(/[\x00-\x1f\x7f-\x9f<>:"|?*\u061c\u200b-\u200f\u2028-\u202e\u2060-\u206f\ufeff]/g, '_')
      .replace(/^[.\s]+|[.\s]+$/g, '');
    if (!name || /[\ud800-\udfff]/u.test(name)) return 'orbit-file.bin';
    if (/^(con|prn|aux|nul|com[0-9]|lpt[0-9]|conin\$|conout\$|clock\$)\s*(\.|$)/i.test(name)) name = '_' + name;
    const points = Array.from(name);
    if (points.length > 60) {
      const ext = name.match(/\.[a-z0-9]{1,10}$/i);
      const suffix = ext ? ext[0] : '.bin';
      name = points.slice(0, 60 - suffix.length).join('') + suffix;
    }
    return name;
  }

  function mount() {
    if (ui) return true;
    const root = document.getElementById('orbitFiles');
    if (!root) return false;
    root.innerHTML =
      '<div class="ofHead"><h3>Файл</h3><span>до 16 МиБ</span></div>' +
      '<div id="ofMeta" hidden><bdi id="ofName"></bdi><span id="ofSize"></span></div>' +
      '<div id="ofStatus" role="status" aria-live="polite"></div>' +
      '<div id="ofTrack" hidden><progress id="ofProgress" max="1" value="0" aria-label="Передано"></progress><span id="ofPercent"></span></div>' +
      '<details id="ofCheck" hidden><summary>SHA-256 файла</summary><code id="ofDigest"></code></details>' +
      '<input id="ofInput" type="file" hidden>' +
      '<div class="ofActions">' +
        '<button type="button" id="ofChoose" disabled>Выбрать файл</button>' +
        '<button type="button" id="ofSend" class="primary" hidden>Предложить</button>' +
        '<button type="button" id="ofAccept" class="primary" hidden>Принять</button>' +
        '<button type="button" id="ofDecline" hidden>Отклонить</button>' +
        '<button type="button" id="ofCancel" class="danger" hidden>Отменить</button>' +
        '<button type="button" id="ofSave" class="primary" hidden>Сохранить</button>' +
        '<button type="button" id="ofClear" hidden>Убрать из памяти</button>' +
      '</div>';
    ui = {root};
    for (const el of root.querySelectorAll('[id]')) ui[el.id.slice(2)] = el;
    ui.Choose.onclick = () => {
      if (blocked || current) return;
      pickerSession = session;
      ui.Input.value = '';
      ui.Input.click();
    };
    ui.Input.onchange = () => {
      const file = ui.Input.files && ui.Input.files[0];
      ui.Input.value = '';
      if (!file || current || blocked || pickerSession !== session) return;
      if (!validSize(file.size)) return show('Файл больше 16 МиБ. Выберите другой.', true);
      current = {
        stage: 'chosen', file, bytes: file.size, count: Math.ceil(file.size / PART),
        name: safeName(file.name), sent: 0, ack: 0
      };
      show('После вашего предложения получатель увидит имя, размер и SHA-256.');
    };
    ui.Send.onclick = offer;
    ui.Accept.onclick = accept;
    ui.Decline.onclick = () => {
      if (current && current.stage === 'incoming') end(current, 'Предложение отклонено.', 'decline');
    };
    ui.Cancel.onclick = () => {
      if (current && !current.blob) end(current, 'Передача отменена.', 'cancel');
    };
    ui.Clear.onclick = () => {
      if (current && current.stage === 'received') end(current, 'Файл убран из памяти.');
    };
    ui.Save.onclick = save;
    return true;
  }

  function show(text, warn = false) {
    note = text;
    warning = warn;
    render();
  }

  function render() {
    if (!ui) return;
    const t = current, stage = t && t.stage;
    const stored = !!(t && t.blob);
    ui.root.classList.toggle('ofVoice', !!t?.voice && t.received!==undefined && !stored);
    ui.root.classList.toggle('ofWarn', warning);
    ui.root.classList.toggle('ofReady', stored || stage === 'incoming');
    ui.Status.textContent = note || blocked || 'Выберите файл, чтобы предложить его собеседнику.';
    ui.Choose.hidden = !!t;
    ui.Choose.disabled = !!blocked;
    ui.Send.hidden = stage !== 'chosen';
    ui.Accept.hidden = ui.Decline.hidden = stage !== 'incoming';
    ui.Cancel.hidden = !t || stored || stage === 'incoming';
    ui.Save.hidden = ui.Clear.hidden = !stored;
    ui.Save.dataset.retain = stored ? 'yes' : 'no';
    ui.Clear.disabled = stage === 'saving';
    ui.Save.disabled = stage !== 'received' || typeof window.orbitSaveFile !== 'function';
    ui.Meta.hidden = !t;
    ui.Name.textContent = t ? t.name : '';
    ui.Size.textContent = t ? sizeText(t.bytes) : '';
    ui.Check.hidden = !(t && t.sha);
    if (ui.Check.hidden) ui.Check.open = false;
    ui.Digest.textContent = ui.Check.hidden ? '' : t.sha;
    ui.Track.hidden = !stored && !['sending', 'receiving', 'checking'].includes(stage);
    if (!ui.Track.hidden) progress(t);
    orbitNotes?.draw();
  }

  function progress(t) {
    const n = t.received === undefined ? t.ack : t.received;
    const bytes = Math.min(t.bytes, PART * n);
    ui.Progress.max = Math.max(1, t.bytes);
    ui.Progress.value = t.bytes ? bytes : 1;
    ui.Percent.textContent = (t.bytes ? Math.floor(100 * bytes / t.bytes) : 100) + ' %';
  }

  function frame(id, op, fields) {
    return window.orbitFileSend({of: 1, id, op, ...fields});
  }

  function signal(id, op, reason) {
    if (blocked) return;
    try { Promise.resolve(frame(id, op, {reason})).catch(() => {}); } catch (_) {}
  }

  function end(t, text, notify, reason, warn = false) {
    if (current !== t) return;
    current = null;
    clearTimeout(t.timer);
    t.file = t.data = t.blob = null;
    if (notify && t.id && t.stage !== 'hashing') signal(t.id, notify, reason);
    show(text, warn);
  }

  function fail(t, text = 'Канал недоступен. Предложите файл заново.', reason = 'error') {
    end(t, text, 'cancel', reason, true);
  }

  function arm(t, delay = IDLE) {
    clearTimeout(t.timer);
    t.deadline = Date.now() + delay;
    t.timer = setTimeout(() => expire(t), delay);
  }

  function expire(t) {
    if (t !== current || !t.deadline || t.blob) return;
    const remaining = t.deadline - Date.now();
    if (remaining > 0) {
      clearTimeout(t.timer);
      t.timer = setTimeout(() => expire(t), remaining);
    } else {
      fail(t, 'Время ожидания истекло. Предложите файл заново.', 'timeout');
    }
  }

  function active(t) {
    if (t !== current || blocked || !session) return false;
    if (t.deadline && Date.now() >= t.deadline) expire(t);
    return current === t;
  }

  function readFile(file) {
    if (file.arrayBuffer) return file.arrayBuffer();
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => resolve(reader.result);
      reader.onerror = reader.onabort = () => reject(new Error('read'));
      reader.readAsArrayBuffer(file);
    });
  }

  async function offer() {
    const t = current;
    if (!t || t.stage !== 'chosen' || !active(t)) return;
    t.stage = 'hashing';
    arm(t);
    show('Читаем файл и вычисляем SHA-256…');
    try {
      const content = await readFile(t.file);
      if (!active(t)) return;
      t.file = null;
      if (content.byteLength !== t.bytes) throw new Error('size');
      t.data = new Uint8Array(content);
      const sha = await digest(content);
      if (!active(t)) return;
      t.sha = sha;
      t.id = hex(window.crypto.getRandomValues(new Uint8Array(16)));
      t.stage = 'offered';
      arm(t, DECISION);
      show(t.voice?'Голосовое отправлено. Ждём решения получателя.':'Предложение отправлено. Ждём решения получателя.');
      await frame(t.id, 'offer', {name:t.name, bytes:t.bytes, sha});
    } catch (_) {
      if (t.stage === 'hashing') fail(t, 'Не удалось прочитать файл или вычислить SHA-256.');
      else fail(t);
    }
  }

  // At most WINDOW chunks may have been submitted without a receiver ACK.
  // Never run two writers for the same transfer, even on a synchronous ACK.
  async function pump(t) {
    if (t.writing) return;
    t.writing = true;
    try {
      while (active(t) && t.sent < t.count && t.sent - t.ack < WINDOW) {
        const n = t.sent++;
        const bytes = t.data.subarray(n * PART, (n + 1) * PART);
        const data = btoa(String.fromCharCode.apply(null, bytes));
        await frame(t.id, 'chunk', {n, data});
        if ((n + 1) % 4 === 0) await new Promise(resolve => setTimeout(resolve, 0));
      }
    } catch (_) {
      fail(t);
    } finally {
      t.writing = false;
    }
  }

  function incoming(obj) {
    if (current) {
      if (current.id !== obj.id) signal(obj.id, 'decline', 'busy');
      return;
    }
    if (typeof obj.name !== 'string' || obj.name.length > 256 || !validSize(obj.bytes) ||
        typeof obj.sha !== 'string' || !hashPattern.test(obj.sha)) {
      signal(obj.id, 'decline', 'invalid');
      return;
    }
    current = {
      voice: !!orbitNotes && obj.name==='Orbit-voice.webm' && obj.bytes>=4 && obj.bytes<=8*1024*1024,
      stage: 'incoming', name: safeName(obj.name), bytes: obj.bytes, id: obj.id, sha: obj.sha,
      count: Math.ceil(obj.bytes / PART), received: 0, ackSent: 0
    };
    arm(current, DECISION);
    show('Входящий файл. Принимайте только ожидаемые файлы. Сохранение выполняется отдельно.');
  }

  function accept() {
    const t = current;
    if (!t || t.stage !== 'incoming' || !active(t)) return;
    try {
      t.data = new Uint8Array(t.bytes);
    } catch (_) {
      return fail(t, 'Не хватает памяти для приёма файла.');
    }
    t.stage = 'receiving';
    arm(t);
    show('Принимаем файл…');
    // Serialize the ACKs independently of the sender. A slow sink can
    // accumulate at most WINDOW queued acknowledgements plus one in flight.
    t.tail = Promise.resolve().then(() => active(t) && frame(t.id, 'accept')).catch(() => fail(t));
    if (!t.count) t.tail.then(() => checkFile(t));
  }

  function chunk(t, obj) {
    const length = Math.min(PART, t.bytes - t.received * PART);
    if (t.stage !== 'receiving' || obj.n !== t.received || length <= 0 ||
        t.received - t.ackSent >= WINDOW || typeof obj.data !== 'string' ||
        obj.data.length !== 4 * Math.ceil(length / 3) ||
        !/^[A-Za-z0-9+/]+={0,2}$/.test(obj.data)) throw new Error('chunk');
    const decoded = atob(obj.data);
    if (decoded.length !== length) throw new Error('size');
    const start = t.received * PART;
    for (let i = 0; i < length; i++) t.data[start + i] = decoded.charCodeAt(i);
    const next = ++t.received;
    progress(t);
    if(t.voice) orbitNotes?.voiceOffer(t);
    arm(t);
    t.tail = t.tail.then(async () => {
      if (!active(t)) return;
      t.ackSent = next;
      await frame(t.id, 'ack', {next});
      if (next === t.count) await checkFile(t);
    }).catch(() => fail(t));
  }

  async function checkFile(t) {
    if (!active(t)) return;
    t.stage = 'checking';
    arm(t);
    show('Все части приняты. Проверяем SHA-256…');
    try {
      const sha = await digest(t.data);
      if (!active(t)) return;
      if (sha !== t.sha) return fail(t, 'SHA-256 не совпал. Файл отклонён.', 'integrity');
      if (t.voice && new DataView(t.data.buffer).getUint32(0)!==0x1a45dfa3)
        return fail(t, 'Не удалось прочитать голосовое сообщение.', 'invalid');
      t.blob = new Blob([t.data], {type:'application/octet-stream'});
      t.data = null;
      clearTimeout(t.timer);
      t.deadline = 0;
      t.stage = 'received';
      if (t.voice && orbitNotes?.playClip(t)) {
        // Release the transfer slot before the next offer arrives.
        end(t,'');
        try { await frame(t.id,'done',{sha}); } catch (_) {}
        return;
      }
      show('SHA-256 совпал. Файл в памяти. Сохраните его перед закрытием.');
      try {
        await frame(t.id, 'done', {sha});
      } catch (_) {
        if (t === current && t.stage === 'received')
          show('SHA-256 совпал. Подтверждение не отправлено. Файл можно сохранить.', true);
      }
    } catch (_) {
      fail(t, 'Не удалось проверить файл или подготовить его к сохранению.');
    }
  }

  async function save() {
    const t = current;
    if (!t || t.stage !== 'received' || !t.blob || typeof window.orbitSaveFile !== 'function') return;
    t.stage = 'saving';
    show('Выберите место сохранения…');
    try {
      const result = await window.orbitSaveFile(t.blob, t.name);
      if (current !== t) return;
      t.stage = 'received';
      show(result === false ? 'Сохранение отменено. Файл остаётся в памяти.' :
        result === true ? 'Файл сохранён. Можно убрать копию из памяти.' :
        'Файл передан системе для сохранения. Проверьте результат перед удалением из памяти.');
    } catch (_) {
      if (current !== t) return;
      t.stage = 'received';
      show('Не удалось сохранить файл. Повторите попытку.', true);
    }
  }

  function receive(obj) {
    if (!mount() || blocked || !session || !obj || obj.of !== 1 ||
        typeof obj.id !== 'string' || !/^[0-9a-f]{32}$/.test(obj.id)) return;
    if (obj.op === 'offer') return incoming(obj);
    const t = current;
    if (!t || t.id !== obj.id || t.blob) return;
    try {
      if (obj.op === 'cancel') {
        const text = obj.reason === 'integrity' ? 'Проверка SHA-256 у получателя не пройдена.' :
          obj.reason === 'timeout' ? 'Время ожидания на другой стороне истекло.' :
          'Собеседник прервал передачу.';
        return end(t, text, null, null, true);
      }
      if (obj.op === 'decline' && t.stage === 'offered')
        return end(t, obj.reason === 'busy' ? 'Панель файлов у собеседника занята.' : 'Собеседник отклонил файл.');
      if (!active(t)) return;
      if (obj.op === 'accept' && t.stage === 'offered') {
        t.stage = 'sending';
        arm(t);
        show(t.count ? 'Отправляем файл. Прогресс учитывает ответы получателя.' : 'Ждём проверки SHA-256.');
        return void pump(t);
      }
      if (obj.op === 'chunk') return chunk(t, obj);
      if (obj.op === 'ack' && t.stage === 'sending' && obj.next === t.ack + 1 && obj.next <= t.sent) {
        t.ack = obj.next;
        arm(t);
        progress(t);
        if (t.ack === t.count) {
          t.data = null;
          show('Все части приняты. Ждём проверки SHA-256.');
        } else void pump(t);
        return;
      }
      if (obj.op === 'done' && t.stage === 'sending' && t.ack === t.count && obj.sha === t.sha)
        return end(t, t.voice?'Голосовое доставлено.':'Получатель подтвердил SHA-256 файла «' + t.name + '».');
      throw new Error('unexpected');
    } catch (_) {
      fail(t, 'Неверный формат или порядок частей. Передача остановлена.', 'invalid');
    }
  }

  function update(ctx) {
    if (!mount()) return;
    ui.Save.dataset.retain = current && current.blob ? 'yes' : 'no';
    const previous = blocked, oldSession = session;
    session = typeof ctx.session === 'string' ? ctx.session : '';
    blocked = !ctx.online || !session ? 'Соедините устройства, чтобы передавать файлы.' :
      !ctx.ready ? 'Ждём готовности канала файлов.' :
      !ctx.verified ? 'Сверьте код пары и подтвердите его.' :
      !window.crypto || !window.crypto.subtle || typeof window.orbitFileSend !== 'function' ?
        'Канал файлов или SHA-256 недоступен в этом браузере.' : '';
    orbitNotes?.refresh(ctx);
    if (current && !current.blob && (blocked || session !== oldSession)) {
      end(current, 'Передача прервана. После соединения предложите файл заново.', null, null, true);
      return;
    }
    if (current && current.deadline && Date.now() >= current.deadline) expire(current);
    if (oldSession !== session || previous !== blocked) {
      pickerSession = '';
      if (!current) show('');
      else render();
    }
  }

/* orbit:notes */
  window.OrbitFiles = {update, receive};
})();
