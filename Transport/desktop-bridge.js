// Installed by the desktop host in its single, navigation-locked top-level document.
// The status channel has no personal data. Native F2 choices carry session and
// transfer IDs for validation. No file paths or file bytes are passed to this page.
(() => {
  'use strict';
  if (window !== window.top || !/^http:\/\/127\.0\.0\.1:\d+\/[0-9a-f]{48}\/$/i.test(location.href)) return;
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

  document.addEventListener('DOMContentLoaded', () => {
    const sheet = document.createElement('style');
    sheet.textContent = /*orbit-theme*/"";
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
        pair = next; link++; generation++; current = false;
        received = 0; ids.clear(); previousRevision = undefined;
      }
      verified = !!(next && ext.Capable && ext.LocalOK && ext.RemoteOK);
      paused = !!v?.Paused;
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
          button.closest('[inert]') || !button.getClientRects().length) return;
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
      if (command === 'direct1|foreground') { foreground = true; return; }
      if (command === 'direct1|background') { foreground = false; return; }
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
        if (verified) card.scrollIntoView({block:'nearest'});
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
