// Installed by the desktop host in its single, navigation-locked top-level document.
// The status channel has no personal data. Native F2 choices carry session and
// transfer IDs for validation. No file paths or file bytes are passed to this page.
(() => {
  'use strict';
  if (window !== window.top || !/^http:\/\/127\.0\.0\.1:\d+\/[0-9a-f]{48}\/(?:peer\/[0-9a-f]{24}\/)?$/i.test(location.href)) return;
  const host = window.chrome?.webview;
  if (!host) return;
  const send = host.postMessage.bind(host);

  function palette(raw) {
    const [mode, motion, ...colors] = raw.split('|');
    const names = ['bg','surface','control','inset','text','muted','accent','ink','edge','danger'];
    if (!['light','dark'].includes(mode) || !['0','1'].includes(motion) ||
        colors.length !== names.length || !colors.every(c => /^#[0-9a-f]{6}$/i.test(c))) return;
    const root = document.documentElement;
    root.dataset.orbit = mode;
    root.dataset.motion = motion;
    root.style.colorScheme = mode;
    colors.forEach((value,i) => root.style.setProperty('--'+names[i], value));
  }
  function fillDraft(command) {
    const parts = command.split('|');
    if (parts.length !== 4 || !/^\d{1,10}$/.test(parts[2])) return;
    const code = parts[3];
    if (code.length > 15000 || !/^(?:ORB|ANS)[23]\.[a-zA-Z0-9_-]+$/.test(code)) return;
    const reply = state => send('draft1|'+parts[2]+'|'+state);
    const get = id => document.getElementById(id);
    const visible = id => get(id) && !get(id).classList.contains('hide');
    const answer = code.startsWith('ANS');
    if (answer && (!visible('exchange') || !visible('finishBox'))) return reply('answer');
    if (!answer && (!visible('home') || get('home').inert)) return reply('busy');
    const input = get(answer ? 'back' : 'invite');
    if (!input || input.disabled) return reply('busy');
    if (input.value.trim() && input.value.trim() !== code) return reply('occupied');
    // Change the visible role only. Never submit the field, opt into IP access
    // or approve any network or media action on the user's behalf.
    if (!answer) get('accept').click();
    input.value = code;
    input.dispatchEvent(new Event('input',{bubbles:true}));
    input.scrollIntoView({block:'nearest'});
    reply('ok');
  }

  // Match LocalChatAppearance.Hue, including UTF-16 names and the final fold.
  function avatar(initial, name) {
    const swatches = [['#628DF9','#3635A5'],['#F78854','#AF2C61'],['#18B099','#14557E'],['#F15A93','#93275E'],
      ['#9672F6','#4734A0'],['#3DACE9','#284095'],['#C578EE','#71329D'],['#6FAE62','#196446']];
    let hash = 2166136261;
    for (let i=0; i<name.length; ++i) hash = Math.imul(hash ^ name.charCodeAt(i), 16777619);
    const shade = Math.imul(hash ^ (hash >>> 16), 16777619) >>> 29;
    initial.style.setProperty('--top',swatches[shade][0]);
    initial.style.setProperty('--bottom',swatches[shade][1]);
    initial.textContent = Array.from(name.trim())[0]?.toUpperCase() || 'О';
  }

  // Local UI only. Keep the original text nodes and their order: the transport
  // updates each row in place, and the copy command reads its unmodified bdi.
  function threadTools(chat, menu) {
    const get = id => document.getElementById(id);
    const messages = get('messages'), input = get('msg'), compose = get('compose');
    if (!messages || !input || !compose || !menu.parentNode) return;
    function control(id, label, icon) {
      const button = document.createElement('button');
      button.type = 'button';
      button.id = id;
      button.title = label;
      button.setAttribute('aria-label',label);
      button.innerHTML = '<svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor">' + icon + '</svg>';
      return button;
    }
    const search = control('threadSearch','Поиск в беседе · Ctrl+Shift+F',
      '<circle cx="10" cy="10" r="7"/><path d="M15 15l6 6"/>');
    menu.before(search);
    const bar = document.createElement('div');
    bar.id = 'threadFind';
    search.setAttribute('aria-controls',bar.id);
    search.setAttribute('aria-expanded','false');
    bar.hidden = true;
    bar.setAttribute('role','search');
    bar.innerHTML = '<input type="search" placeholder="Поиск в беседе" aria-label="Поиск в беседе" autocomplete="off">' +
      '<span role="status"></span>';
    const query = bar.querySelector('input'), count = bar.querySelector('span');
    const prev = control('threadPrev','Предыдущее','<path d="M5 15l7-7 7 7"/>');
    const next = control('threadNext','Следующее','<path d="M5 9l7 7 7-7"/>');
    const close = control('threadClose','Закрыть поиск','<path d="M6 6l12 12M6 18L18 6"/>');
    bar.append(prev,next,close);
    messages.before(bar);
    let match;
    function find(step=0, follow=true) {
      const term = query.value.trim().toLowerCase();
      const hits = term ? Array.from(messages.children).filter(row =>
        row.querySelector('bdi')?.textContent.toLowerCase().includes(term)) : [];
      const index = hits.indexOf(match);
      match?.removeAttribute('data-found');
      const current = index < 0 ? hits.length-1 : (index + step + hits.length) % hits.length;
      match = hits[current];
      count.textContent = term ? (current+1) + ' / ' + hits.length : '';
      prev.disabled = next.disabled = hits.length < 2;
      if (match) {
        match.setAttribute('data-found','');
        if (follow) match.scrollIntoView({block:'center'});
      }
    }
    function searching(open) {
      bar.hidden = !open;
      search.setAttribute('aria-expanded',String(open));
      if (!open) query.value = '';
      find();
      if (open) { query.focus(); query.select(); }
    }
    search.onclick = () => searching(bar.hidden);
    next.onclick = () => find(1);
    prev.onclick = () => find(-1);
    query.oninput = () => find();
    close.onclick = () => { searching(false); input.focus(); };
    query.onkeydown = e => {
      if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); find(e.shiftKey ? -1 : 1); }
    };

    const face = control('threadFace','Эмодзи',
      '<circle cx="12" cy="12" r="9.5"/><path d="M8 9v1M16 9v1M7 14q5 7 10 0"/>');
    (get('voiceNote') || get('send')).before(face);
    const picker = document.createElement('div');
    picker.id = 'threadEmoji';
    face.setAttribute('aria-controls',picker.id);
    face.setAttribute('aria-expanded','false');
    picker.setAttribute('aria-label','Эмодзи');
    picker.setAttribute('role','group');
    picker.hidden = true;
    compose.append(picker);
    function emojis(open) {
      picker.hidden = !open;
      face.setAttribute('aria-expanded',String(open));
      if (open) picker.firstChild.focus({preventScroll:true});
    }
    for (const value of '😀 😁 😂 🥲 😊 😍 😎 🥳 🤩 🤔 😅 😭 😮 🤯 😴 😤 😌 😐 🤝 👍 👎 👏 🙌 👋 💪 🙏 ❤️ 💜 🔥 ✨ 🎉 🚀 🎮 🎧 💬'.split(' ')) {
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = value;
      button.onclick = () => {
        if (!input.disabled && !input.readOnly) {
          input.setRangeText(value,input.selectionStart,input.selectionEnd,'end');
          input.dispatchEvent(new Event('input',{bubbles:true}));
        }
        emojis(false);
        input.focus();
      };
      picker.append(button);
    }
    face.onclick = () => emojis(picker.hidden);
    document.addEventListener('pointerdown', e => {
      if (!picker.hidden && !picker.contains(e.target) && !face.contains(e.target)) emojis(false);
    },true);
    document.addEventListener('keydown', e => {
      if (chat.classList.contains('hide') || e.isComposing) return;
      if (e.ctrlKey && e.shiftKey && !e.altKey && e.code === 'KeyF') {
        e.preventDefault(); searching(true);
      } else if (e.key === 'Escape' && (!picker.hidden || !bar.hidden)) {
        e.preventDefault();
        if (!picker.hidden) emojis(false); else searching(false);
        input.focus();
      }
    });
    new MutationObserver(() => {
      if (chat.classList.contains('hide')) { searching(false); emojis(false); }
    }).observe(chat,{attributes:true,attributeFilter:['class']});
    const delivery = get('delivery');
    function foot() { get('chatFoot').toggleAttribute('data-notice',delivery.textContent !== 'Доставка по подтверждению'); }
    new MutationObserver(foot).observe(delivery,{childList:true});
    foot();
    new MutationObserver(() => { if (!bar.hidden) find(0,false); }).observe(messages,{childList:true,subtree:true});
    return () => { searching(false); emojis(false); };
  }

  // Keep the original media elements, consent buttons and input handlers in
  // place. Switching between chat and the stage never reopens a device.
  function callPresentation(card, header, title) {
    const toggle = document.createElement('button');
    toggle.type = 'button';
    toggle.id = 'threadCallSwitch';
    toggle.setAttribute('aria-controls','orbitCall');
    toggle.hidden = true;
    header.append(toggle);
    const center = document.createElement('div');
    center.id = 'threadVoice';
    center.innerHTML = '<div aria-hidden="true"><i></i></div><b></b><time></time>';
    center.hidden = true;
    card.querySelector('#callStatus').after(center);
    const duration = center.querySelector('time'), sub = title.querySelector('small');
    let activeEpoch, start, timer, lastState;
    function tick() {
      if (start === undefined) return;
      const sec = Math.max(0, Math.floor((performance.now() - start) / 1000));
      const fmt = n => String(n).padStart(2,'0');
      const value = (sec >= 3600 ? Math.floor(sec / 3600) + ':' : '') + fmt(Math.floor(sec / 60) % 60) + ':' + fmt(sec % 60);
      if (duration.textContent !== value) duration.textContent = value;
      if (lastState === 'connected') sub.textContent = 'В разговоре · ' + value;
    }
    function switchView(open) {
      card.dataset.callView = open ? 'stage' : 'chat';
      toggle.textContent = open ? 'К чату' : 'К звонку';
      toggle.setAttribute('aria-expanded', String(open));
      if (open) card.parentElement.scrollTop = 0;
    }
    toggle.onclick = () => switchView(card.dataset.callView !== 'stage');
    document.addEventListener('keydown', e => {
      if (e.key !== 'Escape' || e.defaultPrevented || e.isComposing || card.dataset.callView !== 'stage' ||
          card.classList.contains('viewing') || e.target.tagName === 'SELECT') return;
      e.preventDefault();
      switchView(false);
    }, true);
    function draw(state, epoch, paused) {
      const open = state !== 'idle';
      if (!open && activeEpoch === undefined) return;
      if (activeEpoch !== epoch || !open) {
        clearInterval(timer);
        timer = start = undefined;
        duration.textContent = '';
        activeEpoch = open ? epoch : undefined;
        toggle.hidden = center.hidden = !open;
        if (open) switchView(true);
        else {
          delete card.dataset.callView;
          sub.textContent = paused ? 'Переподключение…' : 'На связи';
        }
      }
      if (!open) return;
      const name = title.querySelector('b').textContent;
      if (center.querySelector('b').textContent !== name) center.querySelector('b').textContent = name;
      center.querySelector('i').textContent = card.dataset.media === 'video' ? '\uE714' : '\uE717';
      lastState = paused ? 'reconnecting' : state;
      if (state === 'connected' && start === undefined) {
        start = performance.now();
        timer = setInterval(tick, 1000);
      }
      if (lastState === 'connected') tick();
      else sub.textContent = ({ringing:'Входящий звонок', calling:'Вызываем…', preparing:'Подготовка звонка',
        connecting:'Подключение…', reconnecting:'Восстанавливаем связь…'})[lastState] || 'Звонок';
    }
    return {draw, show() { if (activeEpoch !== undefined) switchView(true); }};
  }

  document.addEventListener('DOMContentLoaded', () => {
    const sheet = document.createElement('style');
    sheet.textContent = /*orbit-theme*/"";
    if (/\/peer\/[0-9a-f]{24}\/$/.test(location.pathname))
      sheet.textContent += '#hangup,#openNetwork,#network,#clear,#home,#exchange,#report,#reset{display:none!important}';
    document.head.append(sheet);
    palette('__ORBIT_COLORS__');
    host.addEventListener('message', e => {
      if (!['direct1|prepare|chat','direct1|prepare|ip'].includes(e.data)) return;
      const get = id=>document.getElementById(id);
      if (!get('home')?.offsetWidth || get('home').inert) return;
      get('create').click();
      get(e.data.endsWith('|ip')?'networkMode':'chatMode').click();
      get('localRoute')?.focus({preventScroll:true});
      get('begin').scrollIntoView({block:'nearest'});
    });
    const card = document.getElementById('orbitCall');
    const bridge = window.orbitBridge;
    if (!card || typeof bridge !== 'function') return;
    const chat = document.getElementById('chatPanel');
    const info = chat?.querySelector('details');
    const header = card.querySelector('.ocHead');
    const title = document.createElement('div');
    title.id = 'threadPeer';
    title.innerHTML = '<i aria-hidden="true"></i><span><b></b><small>На связи</small></span>';
    function peerName(name) {
      title.querySelector('b').textContent = name;
      avatar(title.querySelector('i'),name);
    }
    let clearThreadTools, callView;
    peerName('Друг в Orbit');
    if (header && info) {
      header.prepend(title);
      const menu = document.createElement('button');
      menu.id = 'threadOptions';
      menu.type = 'button';
      menu.textContent = '···';
      menu.title = 'Сведения о беседе';
      menu.setAttribute('aria-label',menu.title);
      menu.setAttribute('aria-expanded','false');
      menu.onclick = () => { info.open = !info.open; };
      info.addEventListener('toggle', () => menu.setAttribute('aria-expanded',String(info.open)));
      header.querySelector('.ocButtons')?.append(menu);
      if (!location.pathname.includes('/peer/')) {
        const exit = document.createElement('button');
        exit.id = 'threadExit';
        exit.textContent = 'Отключить друга';
        exit.addEventListener('click', e => { if (e.isTrusted) document.getElementById('hangup')?.click(); });
        info.querySelector('.stack')?.append(exit);
      }
      const actions = [
        ['callAudio','Позвонить','M6 3H4a2 2 0 0 0-2 2c1 9 8 16 17 17a2 2 0 0 0 2-2v-3l-5-2-2 2a15 15 0 0 1-7-7l2-2-2-5Z'],
        ['callVideo','Видеозвонок','M5 5h9a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2ZM16 10l5-3v10l-5-3'],
        ['callDesk','Показать экран','M4 4h16a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2ZM8 21h8M12 18v3M9 10l3-3 3 3M12 7v7']
      ];
      for (const [id,label,path] of actions) {
        const key = document.getElementById(id);
        if (!key) continue;
        key.title = label;
        key.setAttribute('aria-label',label);
        key.innerHTML = '<svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="'+path+'"/></svg>';
      }
      if (document.documentElement.dataset.orbit) {
        clearThreadTools = threadTools(chat, menu);
        callView = callPresentation(card, header, title);
      }
      const status = document.getElementById('callStatus');
      const update = () => status.toggleAttribute('data-alert',!!status.textContent && !status.textContent.startsWith('Аудио использует'));
      if (status) { new MutationObserver(update).observe(status,{childList:true,subtree:true,characterData:true}); update(); }
    }
    host.addEventListener('message', e => {
      if (typeof e.data === 'string' && e.data.startsWith('direct1|avatar|') && location.pathname.includes('/peer/')) {
        const jpeg = e.data.slice('direct1|avatar|'.length);
        if (jpeg.length > 38232 || !/^[A-Za-z0-9+/]*={0,2}$/.test(jpeg)) return;
        const initial = title.querySelector('i');
        initial.style.backgroundImage = jpeg ? 'url("data:image/jpeg;base64,' + jpeg + '")' : '';
        initial.style.backgroundSize = jpeg ? 'cover' : '';
        initial.style.color = jpeg ? 'transparent' : '';
        return;
      }
      if (typeof e.data === 'string' && e.data.startsWith('direct1|peer|') && e.data.length <= 110) {
        peerName(e.data.slice('direct1|peer|'.length));
        snapshot();
      }
    });
    const button = name => card.querySelector('#call' + name);
    const style=document.createElement('style');
    style.textContent='#bulkPanel:not(.hide) ~ #orbitFiles:has(#ofChoose:not([hidden])){display:none!important}';
    document.head.append(style);
    const mic = button('Mic');
    const usable = b => !!b && !b.disabled && !b.hidden;
    const phaseOf = value => {
      switch (value) {
        case 'calling': return 'dialing';
        case 'ringing': case 'connecting': case 'connected': return value;
        case 'preparing': case 'reconnecting': return 'connecting';
        default: return 'idle';
      }
    };
    let pair = '', verified = false, paused = false, current = false;
    let link = 0, generation = 0, received = 0, ids = new Set(), previousRevision;
    // The pair is independent of call generation. A fresh verification or
    // re-pair invalidates both the native link and the local session handle.
    const validNetwork = data => typeof data === 'string' && data.length > 0 &&
      data.length <= 43000 && !/[^a-zA-Z0-9_-]/.test(data);
    window.orbitNetworkReceive = (session, data) => {
      if (verified && !paused && pair && session === pair && validNetwork(data))
        send('network1|' + link + '|' + data);
    };
    let last = '', foreground = false, mediaAvailable = false;
    let note=null;
    const mayRecord=()=>foreground && verified && !paused && !current && mediaAvailable && !document.hidden;
    window.orbitNoteHost={
      request(token) {
        if(note || !mayRecord() || !navigator.userActivation?.isActive || !document.hasFocus() ||
           !/^[a-f0-9]{24}$/.test(token)) return Promise.resolve(false);
        const tag=link+'|'+generation+'|'+token;
        return new Promise(resolve=>{
          note={tag,token,resolve};
          send('note1|begin|'+tag);
          setTimeout(()=>{
            if(note?.token===token && note.resolve) window.orbitNoteHost.done(token);
          },2500);
        });
      },
      done(token) {
        if(note?.token!==token)return;
        const previous=note;
        note=null;
        previous.resolve?.(false);
        send('note1|done|'+previous.tag);
      }
    };
    const busy = document.createElement('div');
    busy.hidden = true;
    busy.setAttribute('role','status');
    busy.textContent = 'Чтобы начать новый звонок, завершите разговор в локальном чате.';
    card.appendChild(busy);
    const mark = active => {
      if (current !== active) { current = active; generation++; }
    };
    function snapshot(records = observer.takeRecords()) {
      // A single extension batch may contain End followed by another Invite.
      // Keep every intermediate transition even when both calls look identical.
      for (const change of records) {
        if (change.target === card && change.attributeName === 'data-state')
          mark(verified && phaseOf(change.oldValue) !== 'idle');
      }
      const raw = card.dataset.state;
      const phase = verified ? phaseOf(raw) : 'idle';
      mark(phase !== 'idle');
      callView?.draw(current ? raw : 'idle', generation, paused);
      const canMute = current && phase !== 'ringing' && usable(mic) &&
        !button('Tools')?.hidden && /^(true|false)$/.test(mic.getAttribute('aria-pressed'));
      const muted = canMute && mic.getAttribute('aria-pressed') === 'false';
      const flags = (verified ? 1 : 0) | (verified && (paused || raw === 'reconnecting') ? 2 : 0) |
        (muted ? 4 : 0) | (canMute ? 8 : 0) | (current && card.dataset.media === 'video' ? 16 : 0) |
        (canMute && !paused && phase==='connected' && window.orbitPhonePort?.ready() ? 32 : 0);
      const packet = ['direct1',link,generation,phase,flags,received].join('|');
      if (packet !== last) { last = packet; send(packet); }
      return {phase,canMute,muted};
    }
    const observer = new MutationObserver(snapshot);
    observer.observe(card, {attributes:true, attributeOldValue:true, subtree:true,
      attributeFilter:['data-state','data-media','aria-pressed','hidden','disabled']});

    window.orbitBridge = function(v,x) {
      const ext = x?.Ext;
      const next = v?.Online && ext?.Session && ext.Verify && ext.Verify === v.Verify ? ext.Session : '';
      const changed = next !== pair;
      if (changed) {
        clearThreadTools?.();
        pair = next; link++; generation++; current = false;
        received = 0; ids.clear(); previousRevision = undefined;
      }
      verified = !!(next && ext.Capable && ext.LocalOK && ext.RemoteOK);
      paused = !!v?.Paused;
      const presence = paused ? 'Переподключение…' : 'На связи';
      if (!current && title.querySelector('small').textContent !== presence) title.querySelector('small').textContent = presence;
      // The host can omit unchanged chat history. Compare only message IDs,
      // including when a full, bounded history drops its oldest entry.
      if (next && Array.isArray(v.Chat) && (!v.ChatRevision || v.ChatRevision !== previousRevision)) {
        previousRevision = v.ChatRevision;
        const batch = new Set();
        for (const row of v.Chat) {
          if (!row?.ID || !row.From || row.From === v.Device || batch.has(row.ID)) continue;
          batch.add(row.ID);
          if (!changed && verified && !ids.has(row.ID)) received++;
        }
        ids = batch;
      }
      if (changed || paused || !verified) {
        window.orbitPhonePort?.detach();
        window.OrbitNoteSuspend?.();
      }
      const result = bridge.apply(this, arguments);
      snapshot();
      return result;
    };

    // Only the two native F2 pickers can request a file. The handler never
    // sees the path selected by the user. Programmatic clicks have no effect.
    document.addEventListener('click', event => {
      if (!event.isTrusted || event.button !== 0 || !foreground || !verified || paused ||
          document.hidden || !navigator.userActivation?.isActive || !document.hasFocus()) return;
      const target = event.target.closest?.('button');
      if (!target || target !== document.getElementById(target.id) || target.matches(':disabled') ||
          target.closest('[inert]') || !target.getClientRects().length) return;
      // The paperclip and old Choose button now open the same native picker
      // when the verified peer advertises streaming. Pasting an image still
      // uses the small in-memory preview and never opens a native dialog.
      const native = document.getElementById('bulkChoose');
      const shortcut = (target.id === 'directAttach' || target.id === 'ofChoose') &&
          native && !document.getElementById('bulkPanel')?.classList.contains('hide');
      const button = shortcut ? native : target;
      if (shortcut) {
        event.preventDefault();
        event.stopImmediatePropagation();
        if (native.disabled) {
          document.getElementById('bulkPanel')?.scrollIntoView({block:'nearest'});
          return;
        }
      }
      if (!button || (button.id !== 'bulkChoose' && button.id !== 'bulkAccept') ||
          button !== document.getElementById(button.id) || button.matches(':disabled') ||
          button.closest('[inert]') || !(shortcut ? target : button).getClientRects().length) return;
      const accept = button.id === 'bulkAccept';
      const {session,id = '',name = ''} = button.dataset;
      if (session !== pair || !/^[0-9a-f]{24}$/.test(session) ||
          (accept ? !/^[0-9a-f]{32}$/.test(id) : id !== '')) return;
      const leaf = accept && name.length <= 180 && !/[\\/:*?"<>|\u0000-\u001f]/.test(name) ? name : '';
      send('bulk1|__ORBIT_PICKER__|' + link + '|' + (accept ? 'accept' : 'choose') +
        '|' + session + '|' + id + '|' + leaf);
    }, true);

    // Accepting calls or switching on local capture needs a real interaction
    // inside the visible document. The control channel cannot request either.
    card.addEventListener('click', event => {
      const id = event.target.closest('button')?.id;
      if (!['callAccept','callAudio','callVideo','callCamera','callDesk','callListen','callShare'].includes(id)) return;
      if (!mediaAvailable || !foreground || document.hidden || !event.isTrusted) {
        event.preventDefault();
        event.stopImmediatePropagation();
      }
    }, true);

    host.addEventListener('message', event => {
      const command = event.data;
      if (typeof command === 'string' && command.startsWith('direct1|network|')) {
        const prefix = 'direct1|network|' + link + '|';
        if (!verified || !pair || paused || !command.startsWith(prefix) ||
            command.length > prefix.length + 43000) return;
        const data = command.slice(prefix.length);
        if (validNetwork(data)) void window.orbitNetworkSend?.(pair,data);
        return;
      }
      if (typeof command !== 'string' || command.length > 24650) return;
      if (command.startsWith('direct1|palette|')) { palette(command.slice('direct1|palette|'.length)); return; }
      if (command.startsWith('direct1|draft|')) { fillDraft(command); return; }
      if (command==='direct1|note-stop') { window.OrbitNoteSuspend?.();return; }
      if (note && command==='direct1|note-ok|'+note.tag) {
        const complete=note.resolve;
        note.resolve=null;
        complete?.(mayRecord());
        return;
      }
      if (command.startsWith('direct1|phone|')) {
        const state=snapshot();
        const epoch=link+'|'+generation+'|';
        const prefix='direct1|phone|'+epoch;
        if (!command.startsWith(prefix) || !current || !verified || !window.orbitPhonePort) return;
        try {
          const info=JSON.parse(command.slice(prefix.length));
          if (info.type!=='close' && (!mediaAvailable || paused || state.phase!=='connected')) return;
          window.orbitPhonePort.receive(info, packet=>{
            if (epoch===link+'|'+generation+'|') send('phone1|'+epoch+JSON.stringify(packet));
          });
        } catch { }
        return;
      }
      if (command.length>64) return;
      if (command === 'direct1|sync') { last = ''; snapshot(); return; }
      if (command === 'direct1|foreground') {
        if (window.orbitQuiet) window.OrbitTransport?.refresh();
        window.orbitQuiet = false;
        foreground = true;
        return;
      }
      if (command === 'direct1|background') { foreground = false; window.orbitQuiet = verified; return; }
      if (command === 'direct1|available' || command === 'direct1|busy') {
        mediaAvailable = command === 'direct1|available';
        if (!mediaAvailable) {
          window.orbitPhonePort?.detach();
          window.OrbitNoteSuspend?.();
        }
        busy.hidden = mediaAvailable;
        return;
      }
      if (command === 'direct1|show') {
        if (verified) { callView?.show(); card.scrollIntoView({block:'nearest'}); }
        return;
      }
      const state = snapshot();
      const prefix = 'direct1|' + link + '|' + generation + '|';
      if (!current || !command.startsWith(prefix)) return;
      const action = command.slice(prefix.length);
      const incoming = state.phase === 'ringing';
      if (action === 'decline' && incoming && usable(button('Decline'))) button('Decline').click();
      else if (action === 'end' && !incoming && usable(button('End'))) button('End').click();
      else if (state.canMute && ((action === 'mute' && !state.muted) || (action === 'unmute' && state.muted && mediaAvailable && !paused && card.dataset.state !== 'reconnecting')))
        mic.click();
    });
  }, {once:true});
})();
