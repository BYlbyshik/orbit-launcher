// Installed by the desktop host in its single, navigation-locked top-level document.
// No protocol tokens, message bodies, identities or signal payloads cross WebView2.
(() => {
  'use strict';
  if (window !== window.top || !/^http:\/\/127\.0\.0\.1:\d+\/[0-9a-f]{48}\/$/i.test(location.href)) return;
  const host = window.chrome?.webview;
  if (!host) return;

  document.addEventListener('DOMContentLoaded', () => {
    const card = document.getElementById('orbitCall');
    const bridge = window.orbitBridge;
    if (!card || typeof bridge !== 'function') return;
    const button = name => card.querySelector('#call' + name);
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
    let last = '', foreground = false, mediaAvailable = false;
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
        (muted ? 4 : 0) | (canMute ? 8 : 0) | (current && card.dataset.media === 'video' ? 16 : 0);
      const packet = ['direct1',link,generation,phase,flags,received].join('|');
      if (packet !== last) { last = packet; host.postMessage(packet); }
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
      const result = bridge.apply(this, arguments);
      snapshot();
      return result;
    };

    // Accepting calls or switching on local capture needs a real interaction
    // inside the visible document. The control channel cannot request either.
    card.addEventListener('click', event => {
      const id = event.target.closest('button')?.id;
      if (!['callAccept','callAudio','callVideo','callCamera'].includes(id)) return;
      if (!mediaAvailable || !foreground || document.hidden || !event.isTrusted) {
        event.preventDefault();
        event.stopImmediatePropagation();
      }
    }, true);

    host.addEventListener('message', event => {
      const command = event.data;
      if (typeof command !== 'string' || command.length > 64) return;
      if (command === 'direct1|sync') { last = ''; snapshot(); return; }
      if (command === 'direct1|foreground') { foreground = true; return; }
      if (command === 'direct1|background') { foreground = false; return; }
      if (command === 'direct1|available' || command === 'direct1|busy') {
        mediaAvailable = command === 'direct1|available';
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
