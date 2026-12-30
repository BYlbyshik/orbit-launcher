// Android's only page is the foreground application's navigation-locked
// loopback document. A signal belongs to a verified pair, never to a tab.
(() => {
  'use strict';
  const client = window.OrbitMobileDirectory;
  if (!client || window !== window.top || window.OrbitMobilePanel ||
      typeof window.orbitBridge !== 'function') return;
  const grouped = document.documentElement.dataset.orbitGroup === 'true';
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
    if (!(image instanceof HTMLImageElement)) return;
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
  window.OrbitMobilePanel = {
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
