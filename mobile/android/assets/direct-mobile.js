// Android's only page is the foreground application's navigation-locked
// loopback document. A signal belongs to a verified pair, never to a tab.
(() => {
  'use strict';
  const client = window.OrbitMobileDirectory;
  if (!client || window !== window.top || window.OrbitMobilePanel ||
      typeof window.orbitBridge !== 'function') return;
  let pair = '';
  const valid = value => typeof value === 'string' && value.length > 0 &&
    value.length <= 43000 && !/[^0-9a-zA-Z_-]/.test(value);
  function bind(next) {
    if (next === pair) return;
    pair = next;
    client.session(pair);
  }
  const original = window.orbitBridge;
  window.orbitBridge = function(view, exchange) {
    const ext = exchange?.Ext;
    const verified = !!(view?.Online && !view.Paused && ext?.Session && ext.Verify &&
      ext.Verify === view.Verify && ext.Capable && ext.LocalOK && ext.RemoteOK);
    const result = original.apply(this, arguments);
    bind(verified && /^[0-9a-f]{24}$/.test(ext.Session) ? ext.Session : '');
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
  window.OrbitMobilePanel = {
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
