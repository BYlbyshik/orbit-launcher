// Android-only adapter for the existing F1 file input. Never clicks Send.
(() => {
  'use strict';
  let pending;
  function reset() {
    if (pending) pending.data.fill(0);
    pending = null;
  }
  function available(input) {
    const choose = document.getElementById('ofChoose');
    return !document.hidden && input && input.type === 'file' &&
      input === document.getElementById('ofInput') && choose && !choose.hidden && !choose.disabled;
  }
  window.OrbitDirectPhoto = {
    begin(id, size) {
      reset();
      const input = document.getElementById('ofInput');
      if (!available(input) || !Number.isInteger(size) || size <= 0 || size > 16 * 1024 * 1024) return false;
      pending = { id, input, data: new Uint8Array(size), next: 0 };
      return true;
    },
    append(id, offset, part) {
      const t = pending;
      if (!t || t.id !== id || !available(t.input) || t.next !== offset || part.length > 65536) return false;
      const bytes = atob(part);
      if (offset + bytes.length > t.data.length) return false;
      for (let i = 0; i < bytes.length; i++) t.data[t.next++] = bytes.charCodeAt(i);
      return true;
    },
    finish(id) {
      const t = pending;
      if (!t || t.id !== id) return false;
      try {
        if (!available(t.input) || t.next !== t.data.length) return false;
        const transfer = new DataTransfer();
        transfer.items.add(new File([t.data], 'Orbit-photo.jpg', {type: 'image/jpeg'}));
        t.input.files = transfer.files;
        // The F1 handler independently checks the session captured by Choose.
        t.input.dispatchEvent(new Event('change', {bubbles: true}));
        const offer = document.getElementById('ofSend');
        return !!offer && !offer.hidden;
      } finally {
        t.input.value = '';
        reset();
      }
    },
    cancel(id) { if (pending?.id === id) reset(); }
  };
  // Only actual clicks on the two native streaming actions may open Android's
  // document picker. Names, file sizes and session state come from the core.
  document.addEventListener('click', event => {
    if (!event.isTrusted || document.hidden || !window.OrbitExport) return;
    const button = event.target.closest?.('button');
    if (!button || button.disabled || button.hidden) return;
    const {session, id} = button.dataset;
    if (!session || session.length > 256) return;
    if (button.id === 'bulkChoose' && !id) window.OrbitExport.bulkChoose(session);
    if (button.id === 'bulkAccept' && /^[a-f0-9]{32}$/.test(id)) window.OrbitExport.bulkAccept(session, id);
  });
  window.addEventListener('pagehide', reset);
  document.addEventListener('visibilitychange', () => { if (document.hidden) reset(); });
})();
