// Android's only page is the foreground application's navigation-locked
// loopback document. A signal belongs to a verified pair, never to a tab.
(() => {
  'use strict';
  const client = window.OrbitMobileDirectory;
  if (!client || window !== window.top || window.OrbitMobilePanel ||
      typeof window.orbitBridge !== 'function') return;
  const grouped = document.documentElement.dataset.orbitGroup === 'true';
  const inline = grouped && document.documentElement.dataset.orbitInline === 'true';
  let pair = '', unread = 0, ids = new Set(), revision;
  function seen() {
    if (!pair || !unread) return;
    unread = 0;
    client.unread?.(pair, 0);
  }
  document.addEventListener('visibilitychange', () => { if (!document.hidden) seen(); });
  const valid = value => typeof value === 'string' && value.length > 0 &&
    value.length <= 43000 && !/[^0-9a-zA-Z_-]/.test(value);
  function bind(next) {
    if (next === pair) return;
    pair = next;
    unread = 0;
    ids.clear();
    revision = undefined;
    client.session(pair);
  }
  const original = window.orbitBridge;
  window.orbitBridge = function(view, exchange) {
    const ext = exchange?.Ext;
    const verified = !!(view?.Online && !view.Paused && ext?.Session && ext.Verify &&
      ext.Verify === view.Verify && ext.Capable && ext.LocalOK && ext.RemoteOK);
    const result = original.apply(this, arguments);
    const next = !grouped && verified && /^[0-9a-f]{24}$/.test(ext.Session) ? ext.Session : '';
    const changed = next !== pair;
    bind(next);
    if (pair && Array.isArray(view.Chat) && (!view.ChatRevision || revision !== view.ChatRevision)) {
      revision = view.ChatRevision;
      const batch = new Set();
      let incoming = 0;
      for (const row of view.Chat) {
        if (!row?.ID || !row.From || row.From === view.Device || batch.has(row.ID)) continue;
        batch.add(row.ID);
        if (!changed && !ids.has(row.ID)) incoming++;
      }
      ids = batch;
      if (incoming && document.hidden) {
        unread = Math.min(100, unread + incoming);
        client.unread?.(pair, unread);
      }
    }
    return result;
  };
  window.orbitNetworkReceive = (sender, data) => {
    if (pair && pair === sender && valid(data)) client.receive(sender, data);
  };
  window.addEventListener('pagehide', () => bind(''));
  const field = name => document.getElementById(name);
  // The explicit preview button can be near the bottom of the viewport.
  // Reveal the replacement once, only after its intrinsic size is known.
  field('acceptedMedia')?.addEventListener('load', event => {
    const image = event.target;
    if (inline || !(image instanceof HTMLImageElement)) return;
    requestAnimationFrame(() => {
      if (!document.hidden && image.isConnected && image.getClientRects().length)
        image.scrollIntoView({block:'nearest',inline:'nearest'});
    });
  }, true);
  function networkCode() {
    if (!field('inviteBox')?.getClientRects().length) return '';
    const raw = field('invite').value;
    if (raw.length > 30000) return '';
    const code = raw.replace(/[\s\u200B\uFEFF]/g,'');
    return /^(OG3|GA3)\.[0-9a-zA-Z_-]{1,27996}$/.test(code) ? code : '';
  }
  if (!grouped) {
    // The two access modes are always visible in the network wizard.
    const options = field('directOptions'), modes = field('connectionModes');
    if (modes && options) options.before(modes);
  }
  // Keep the original file input, accept/decline and native picker buttons.
  // The attachment shortcut only reveals their controls, never clicks them.
  const composer = field('compose'), live = field('live');
  const attach = document.createElement('button');
  attach.id = 'mobileAttach';
  attach.type = 'button';
  attach.title = 'Прикрепить файл или фото';
  attach.setAttribute('aria-label', attach.title);
  attach.setAttribute('aria-controls', 'orbitFiles bulkPanel');
  attach.setAttribute('aria-expanded', 'false');
  attach.innerHTML = '<svg aria-hidden="true" viewBox="0 0 24 24"><path d="M7.5 12.5 14 6a3 3 0 0 1 4.2 4.2l-8 8a4.5 4.5 0 0 1-6.4-6.4l9-9"/></svg>';
  composer.prepend(attach);
  attach.addEventListener('click', event => {
    if (!event.isTrusted || !live.classList.contains('active')) return;
    const expanded = live.classList.toggle('showAttachments');
    attach.setAttribute('aria-expanded', String(expanded));
    if (expanded) {
      const first = [field('bulkPanel'),field('orbitFiles')].find(x => x.getClientRects().length);
      first?.scrollIntoView({block:'nearest'});
    }
  });
  const conversation = () => {
    const active = live.classList.contains('active');
    document.documentElement.classList.toggle('mobileConversation', active);
    if (grouped && active && !live.classList.contains('showAttachments')) live.classList.add('showAttachments');
    document.title = active ? (grouped ? 'Звонки и файлы · Orbit' : 'Чат · Orbit') : 'Сети · Orbit';
    if (!active && live.classList.contains('showAttachments')) {
      live.classList.remove('showAttachments');
      attach.setAttribute('aria-expanded', 'false');
    }
  };
  new MutationObserver(conversation).observe(live, {attributes:true,attributeFilter:['class']});
  conversation();
  // The host can place member media directly in the native conversation.
  let permission = null, delayed = 0, used = false;
  const call = field('orbitCall');
  const scope = (kind, camera) => {
    permission = {kind, camera, until:performance.now() + (kind === 'voice' ? 5000 : 65000)};
  };
  function resetGesture() {
    clearTimeout(delayed);
    permission = null;
  }
  if (grouped) {
    for (const id of ['acceptedMedia','voiceDraft','voiceNote']) {
      const element = field(id);
      if (element) live.append(element);
    }
    const record = field('voiceNote');
    if (record) record.append(document.createTextNode(' Записать голосовое'));
    const banner = document.createElement('p');
    banner.id = 'actionNotice';
    banner.setAttribute('role','status');
    banner.textContent = 'Подключаемся…';
    live.prepend(banner);
    const refresh = () => {
      if (call.dataset.state === 'idle' && permission && permission.kind !== 'voice') permission = null;
      if (call.dataset.state === 'ringing') {
        resetGesture();
        live.dataset.action = 'INBOX';
        banner.hidden = true;
      }
    };
    new MutationObserver(refresh).observe(call,{attributes:true,attributeFilter:['data-state']});
    document.addEventListener('click', event => {
      if (!event.isTrusted || document.hidden) return;
      const button = event.target.closest?.('button');
      if (!button || button.disabled || button.hidden || !button.getClientRects().length) return;
      resetGesture();
      switch (button.id) {
        case 'voiceNote': scope('voice',false); break;
        case 'callDesk': case 'callListen': scope('screen',false); break;
        case 'callAudio': scope('call',false); break;
        case 'callVideo': scope('call',true); break;
        case 'callAccept': scope('call',call.dataset.media === 'video'); break;
      }
    }, true);
    document.addEventListener('visibilitychange', () => { if (document.hidden) resetGesture(); });
    window.addEventListener('pagehide',resetGesture);
  }
  function consumeConsent(camera) {
    const gesture = permission;
    permission = null;
    if (!grouped || !gesture || document.hidden || gesture.until < performance.now() ||
        camera !== gesture.camera || !live.classList.contains('active')) return false;
    return gesture.kind === 'voice' ? field('voiceDraft')?.hidden === false :
      call.dataset.state === 'preparing' && (call.dataset.media === 'video') === (camera || gesture.kind === 'screen');
  }
  // An embedded WebView has no navigation, title or text composer of its own.
  // Its intrinsic content height must not depend on the Android viewport.
  let inlineStatus, legacyPicker = false;
  if (inline) {
    const host = window.OrbitExport;
    const abort = document.createElement('button');
    abort.type = 'button';
    abort.id = 'inlineCancelPick';
    abort.textContent = 'Отмена';
    abort.onclick = () => { delete live.dataset.action; legacyPicker = false; };
    field('ofChoose')?.after(abort);
    field('ofInput')?.addEventListener('cancel', abort.onclick);
    const banner = field('actionNotice'), bulk = field('bulkPanel'), files = field('orbitFiles');
    const accepted = field('acceptedMedia'), draft = field('voiceDraft');
    let height = -1, busy, onCall, timer, lastPhase, lastError, wasConnected = false;
    banner.hidden = true;
    const labels = {draftOffer:'Отправить', bulkOffer:'Отправить', ofSend:'Отправить',
      bulkAccept:'Принять и сохранить', callListen:'Без камеры'};
    for (const [id,label] of Object.entries(labels)) {
      if (field(id)) field(id).textContent = label;
    }
    inlineStatus = (text='', timeout=0) => {
      clearTimeout(timer);
      banner.hidden = !text;
      banner.textContent = text;
      if (timeout) timer = setTimeout(() => inlineStatus(), timeout);
    };
    function measure() {
      const px = Math.ceil(live.getBoundingClientRect().height);
      if (px === height) return;
      height = px;
      host.inlineHeight(px);
    }
    function syncCards() {
      const connected = live.classList.contains('active') && !live.inert;
      const calling = connected && !!call.dataset.state && call.dataset.state !== 'idle';
      const phase = connected && !bulk.classList.contains('hide') ? bulk.dataset.phase : '';
      const transfer = ['chosen','incoming','offered','sending','receiving','saving'].includes(phase);
      const legacy = connected && !files.classList.contains('hide') && field('ofMeta')?.hidden === false;
      const sending = legacy && field('ofSave')?.hidden !== false;
      const recording = connected && draft?.hidden === false && field('draftDiscard')?.textContent !== 'Убрать';
      const working = !!(calling || transfer || sending || recording);
      if (working !== busy) host.inlineBusy(busy = working);
      if (calling !== onCall) {
        if (onCall && !calling && connected) {
          const message = field('callStatus').textContent;
          if (message && !message.startsWith('Аудио использует') &&
              !['Звонок завершён.','Звонок отклонён.'].includes(message)) inlineStatus(message, 4200);
        }
        host.inlineCall(onCall = calling);
      }
      if (wasConnected && !connected) {
        resetGesture();
        delete live.dataset.action;
        if (!banner.hidden) inlineStatus();
      }
      wasConnected = connected;
      if (lastPhase !== phase || lastError !== field('bulkError').textContent) {
        lastPhase = phase;
        lastError = field('bulkError').textContent;
        if (['sent','received','failed','cancelled'].includes(phase))
          inlineStatus(lastError || field('bulkStatus').textContent, lastError ? 7000 : 2800);
      }
      const showPicker = connected && live.dataset.action === 'FILE' && legacyPicker && !legacy && !transfer;
      if (legacy || transfer || calling) { delete live.dataset.action; legacyPicker = false; }
      if (abort.hidden === showPicker) abort.hidden = !showPicker;
      bulk.toggleAttribute('data-card',transfer);
      files.toggleAttribute('data-card',legacy || showPicker || connected && files.classList.contains('ofWarn'));
      if (accepted && !accepted.hidden && field('playVoice')) accepted.style.order = '-1';
      else if (accepted) accepted.style.removeProperty('order');
      measure();
    }
    new ResizeObserver(measure).observe(live);
    new MutationObserver(syncCards).observe(live,{subtree:true,childList:true,attributes:true,
      attributeFilter:['hidden','disabled','class','inert','data-state','data-phase','data-action']});
    syncCards();
  }

  // A fresh native chat tap may replace a waiting action. Incoming calls
  // and transfer offers still require the recipient's own visible button.
  function openAction(action, remaining) {
    if (!grouped || (!inline && used) || document.hidden || !Number.isFinite(remaining) || remaining <= 0 ||
        !['INBOX','AUDIO','VIDEO','SCREEN','VOICE','FILE'].includes(action)) return;
    if (inline) {
      if (action === 'INBOX') return;
      clearTimeout(delayed);
      const picking = action === 'FILE', recording = action === 'VOICE';
      if (field('voiceDraft')?.hidden === false && !picking) {
        inlineStatus('Сначала отправьте или отмените запись.', 3500);
        return;
      }
      if ((call.dataset.state && call.dataset.state !== 'idle') && !picking) return;
      if (picking && ['chosen','incoming','offered','sending','receiving','saving'].includes(field('bulkPanel').dataset.phase)) {
        inlineStatus('Сначала завершите текущую передачу.', 3500);
        return;
      }
      if (recording && field('ofMeta')?.hidden === false) {
        inlineStatus('Сначала завершите передачу вложения.', 3500);
        return;
      }
      legacyPicker = false;
      inlineStatus();
    }
    used = true;
    const banner = field('actionNotice');
    live.dataset.action = action;
    const until = performance.now() + Math.min(12000,remaining);
    function run() {
      if (document.hidden) return;
      if (performance.now() >= until) {
        if (inline) inlineStatus('Связь изменилась. Попробуйте ещё раз.', 4500);
        else {
          banner.hidden = false;
          banner.textContent = 'Связь изменилась. Вернитесь в чат и повторите действие.';
        }
        return;
      }
      if (live.classList.contains('active') && !live.inert) {
        // Never answer or accept on behalf of the recipient, including when
        // a peer's incoming event raced a local tap.
        if (call.dataset.state === 'ringing' || field('bulkPanel')?.dataset.phase === 'incoming' ||
            field('ofAccept')?.hidden === false || (!inline && field('acceptedMedia')?.hidden === false)) {
          live.dataset.action = 'INBOX';
          banner.hidden = true;
          return;
        }
        if (action === 'SCREEN') {
          const button = field('callDesk');
          if (button && !button.hidden && !button.disabled && call.dataset.state === 'idle' && window.OrbitStartScreenCall) {
            banner.hidden = true;
            scope('screen',false);
            window.OrbitStartScreenCall();
            return;
          }
        } else if (action === 'AUDIO' || action === 'VIDEO') {
          const video = action === 'VIDEO';
          const button = field(video ? 'callVideo' : 'callAudio');
          if (button && !button.hidden && !button.disabled && call.dataset.state === 'idle') {
            banner.hidden = true;
            scope('call',video);
            button.click();
            return;
          }
        } else if (action === 'VOICE') {
          const button = field('voiceNote');
          if (button && !button.hidden && !button.disabled && window.OrbitStartVoice) {
            banner.hidden = true;
            scope('voice',false);
            void window.OrbitStartVoice();
            return;
          }
        } else if (action === 'FILE') {
          const button = field('bulkChoose');
          if (button && !button.disabled && button.dataset.session && !button.dataset.id) {
            banner.hidden = true;
            window.OrbitExport.bulkChoose(button.dataset.session);
            return;
          }
          if (inline && !field('bulkLegacy').classList.contains('hide') && field('bulkPanel').classList.contains('hide')) {
            const choose = field('ofChoose');
            if (choose && !choose.disabled && !choose.hidden) {
              legacyPicker = true;
              field('orbitFiles').toggleAttribute('data-card', true);
              choose.click();
              return;
            }
          }
          if (!inline && field('bulkLegacy')?.getClientRects().length) {banner.hidden = true; return;}
        }
      }
      delayed = setTimeout(run,120);
    }
    run();
  }

  let projection = null;
  function awaitingProjection(id) {
    return !!projection && projection.id === id && !document.hidden &&
      call.dataset.state === 'connected' && call.dataset.media === 'video';
  }
  function stopProjection() {
    const run = projection;
    if (!run) return;
    projection = null;
    clearTimeout(run.timeout);
    run.frames.update(false);
    run.reject(new DOMException('Projection stopped','NotAllowedError'));
    window.OrbitProjection.stop(run.id);
  }
  function projectionResult(id, approved) {
    const run = projection;
    if (!run || run.id !== id) return;
    if (!approved || !awaitingProjection(id)) {
      const track = run.track;
      stopProjection();
      track?.dispatchEvent(new Event('ended'));
      return;
    }
    clearTimeout(run.timeout);
    run.frames.update(true);
  }
  function captureProjection() {
    return new Promise((resolve,reject) => {
      if (!grouped || projection || !window.OrbitProjection || document.hidden ||
          call.dataset.state !== 'connected' || call.dataset.media !== 'video') {
        reject(new DOMException('Projection unavailable','NotAllowedError'));
        return;
      }
      const id = Array.from(crypto.getRandomValues(new Uint8Array(12)), b => b.toString(16).padStart(2,'0')).join('');
      const run = projection = {id, reject};
      run.frames = new CallProjection(track => {
        if (projection !== run || !track) return;
        run.track = track;
        resolve(new MediaStream([track]));
      }, () => projectionResult(id,false));
      run.timeout = setTimeout(() => projectionResult(id,false), 60000);
      window.OrbitProjection.request(id);
    });
  }
  if (grouped) window.addEventListener('pagehide',stopProjection);
  window.OrbitMobilePanel = {
    captureProjection,stopProjection,awaitingProjection,projectionResult,
    openAction,consumeConsent,
    seen,
    send(recipient, data) {
      if (!pair || pair !== recipient || !valid(data)) return;
      void window.orbitNetworkSend?.(pair,data);
    },
    // Checked only when the user explicitly presses Networks or Back.
    route() {
      const mode = field('orbitCall')?.dataset.state;
      if (mode && mode !== 'idle') return 'call';
      if (field('home')?.getClientRects().length && !field('home').inert) {
        return networkCode() || (field('invite').value.trim() ? 'draft' : 'home');
      }
      return 'active';
    }
  };
  window.OrbitTransport?.refresh?.();
})();
