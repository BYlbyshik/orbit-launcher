// Orbit desktop. Only an explicit paste into the composer can supply a file.
// Clipboard writes require a click on the message menu. No clipboard reads.
(() => {
  'use strict';
  if (window !== window.top || !/^http:\/\/127\.0\.0\.1:\d+\/[0-9a-f]{48}\/(?:peer\/[0-9a-f]{24}\/)?$/i.test(location.href)) return;
  document.addEventListener('DOMContentLoaded', () => {
    const get = id => document.getElementById(id);
    const composer = get('compose'), message = get('msg'), files = get('orbitFiles');
    if (!composer || !message || !files || get('directAttach')) return;

    const style = document.createElement('style');
    style.textContent = [
      '#directAttach{width:44px;height:46px;padding:0;flex:none;border-radius:16px}',
      '#directAttach svg{width:21px;height:21px}',
      '#directHint{font-size:13px;color:var(--amber);line-height:1.55}',
      '#directPreview{display:block;max-height:180px;max-width:100%;object-fit:contain;border-radius:12px}',
      '#directPreview[hidden],#directAttach[hidden],#directHint[hidden]{display:none}',
      '#copyMessage{position:fixed;z-index:10000;width:max-content;max-width:calc(100vw - 16px);min-height:40px;padding:10px 16px;',
      'background:var(--surface,#18232c);color:var(--text,#fff);border:1px solid var(--line,#ffffff30);border-radius:13px;',
      'box-shadow:0 10px 30px #0004;transform:none;font-size:14px;cursor:pointer}',
      '#copyMessage:hover,#copyMessage:focus-visible{background:var(--tint,#2b4149);color:var(--accent,#acf8dc)}',
      '#msg{min-width:0;flex:1}'
    ].join('\n');
    document.head.append(style);
    const attach = document.createElement('button');
    attach.type = 'button';
    attach.id = 'directAttach';
    attach.hidden = true;
    attach.title = 'Прикрепить файл · можно вставить скриншот в поле сообщения через Ctrl+V';
    attach.setAttribute('aria-label','Прикрепить файл');
    const ns = 'http://www.w3.org/2000/svg';
    const icon = document.createElementNS(ns,'svg'), path = document.createElementNS(ns,'path');
    icon.setAttribute('viewBox','0 0 24 24');
    icon.setAttribute('aria-hidden','true');
    path.setAttribute('d','M20.5 11 11 20.5a6 6 0 0 1-8.5-8.5l10-10a4 4 0 1 1 5.7 5.7l-10 10a2 2 0 0 1-2.8-2.8L15 5.3');
    path.setAttribute('fill','none');
    path.setAttribute('stroke','currentColor');
    path.setAttribute('stroke-linecap','round');
    path.setAttribute('stroke-width','1.8');
    icon.append(path);
    attach.append(icon);
    composer.prepend(attach);
    const hint = document.createElement('div');
    hint.id = 'directHint';
    hint.setAttribute('role','status');
    hint.hidden = true;
    composer.after(hint);
    const note = text => { hint.hidden = !text; hint.textContent = text; };
    message.addEventListener('input', () => note(''));
    const messages = get('messages');
    let copyButton;
    function dismissCopy() {
      const current = copyButton;
      copyButton = null;
      current?.remove(); // Removing a focused button also fires blur.
    }
    messages?.addEventListener('contextmenu', event => {
      const bubble = event.target.closest('.message');
      const body = bubble?.querySelector('bdi');
      if (!event.isTrusted || !body?.textContent || bubble.parentNode !== messages) return;
      event.preventDefault();
      dismissCopy();
      const text = body.textContent;
      const copy = document.createElement('button');
      copyButton = copy;
      copy.id = 'copyMessage';
      copy.type = 'button';
      copy.textContent = 'Копировать текст';
      document.body.append(copy);
      copy.style.left = Math.max(8, Math.min(event.clientX, innerWidth - copy.offsetWidth - 8)) + 'px';
      copy.style.top = Math.max(8, Math.min(event.clientY, innerHeight - copy.offsetHeight - 8)) + 'px';
      copy.addEventListener('click', async e => {
        if (!e.isTrusted || copy !== copyButton) return;
        dismissCopy();
        if (!body.isConnected || !body.getClientRects().length || body.textContent !== text) return;
        try { await navigator.clipboard.writeText(text); }
        catch { note('Буфер обмена недоступен. Попробуйте ещё раз.'); }
      });
      copy.addEventListener('blur', dismissCopy);
      copy.focus({preventScroll:true});
    });
    document.addEventListener('pointerdown', e => {
      if (copyButton && e.target !== copyButton) dismissCopy();
    }, true);
    document.addEventListener('keydown', e => {
      if (copyButton && e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        dismissCopy();
      }
    }, true);
    document.addEventListener('scroll', dismissCopy, true);
    window.addEventListener('blur', dismissCopy);
    window.addEventListener('resize', dismissCopy);
    document.addEventListener('visibilitychange', dismissCopy);
    let preview, previous;
    function clear() {
      if (preview) {
        URL.revokeObjectURL(preview.src);
        preview.remove();
        preview = null;
      }
    }
    const available = () => {
      const choose = get('ofChoose');
      return !files.classList.contains('hide') && !!choose && !choose.hidden && !choose.disabled;
    };
    function refresh() {
      attach.hidden = !get('ofChoose') || files.classList.contains('hide');
      attach.disabled = !available();
      if (previous !== attach.disabled || attach.hidden) note('');
      previous = attach.disabled;
      if (!get('ofSend') || get('ofSend').hidden || attach.hidden) clear();
    }
    const observer = new MutationObserver(refresh);
    observer.observe(files, {subtree:true, childList:true, attributes:true, attributeFilter:['class','hidden','disabled']});
    window.addEventListener('pagehide', () => { observer.disconnect(); clear(); });
    attach.addEventListener('click', () => { if (available()) get('ofChoose').click(); });
    // The pinned F1 control clears the native input on change. Hold a local
    // reference just through this event, then only keep the chosen thumbnail.
    const choices = new WeakMap();
    files.addEventListener('change', event => {
      if (event.target === get('ofInput') && available()) choices.set(event, event.target.files?.[0]);
    }, true);
    files.addEventListener('change', event => {
      const file = choices.get(event);
      choices.delete(event);
      if (!file) return;
      if (!get('ofSend') || get('ofSend').hidden) {
        if (file.size > 16 * 1024 * 1024) note('Выберите один файл до 16 МиБ.');
        return;
      }
      note('');
      clear();
      if (/^image\/(png|jpeg|webp)$/.test(file.type) && file.size <= 16 * 1024 * 1024) {
        const image = document.createElement('img');
        image.alt = 'Предпросмотр вложения';
        image.id = 'directPreview';
        image.decoding = 'async';
        image.onerror = () => { if (preview === image) clear(); };
        image.src = URL.createObjectURL(file);
        preview = image;
        get('ofSend').parentElement.before(image);
      }
      files.scrollIntoView({block:'nearest'});
    });
    message.addEventListener('paste', event => {
      const incoming = event.clipboardData?.files;
      if (!incoming?.length) return; // Normal text paste is unchanged.
      event.preventDefault();
      if (incoming.length !== 1) return note('Вставьте один файл за раз.');
      if (incoming[0].size > 16 * 1024 * 1024) {
        const original = get('bulkChoose');
        if (original && !original.disabled) {
          original.scrollIntoView({block:'nearest'});
          original.focus();
          return note('Для большого файла нажмите «Выбрать оригинал».');
        }
        return note('Для большого файла нужен свободный канал передачи на двух обновлённых устройствах.');
      }
      const input = get('ofInput');
      if (!available() || !input || document.hidden)
        return note('Дождитесь готовности канала или завершите текущую передачу.');
      try {
        const transfer = new DataTransfer();
        transfer.items.add(incoming[0]);
        // Use the ordinary session check. Suppress just the dialog opened
        // synchronously by Choose, then let its regular change handler run.
        const prevent = e => e.preventDefault();
        input.addEventListener('click', prevent, {once:true});
        try { get('ofChoose').click(); }
        finally { input.removeEventListener('click', prevent); }
        if (!available() || input !== get('ofInput')) return;
        input.files = transfer.files;
        input.dispatchEvent(new Event('change', {bubbles:true}));
        if (get('ofSend')?.hidden) note('Выберите файл с помощью скрепки.');
      } catch {
        note('Вставить файл не удалось. Выберите его с помощью скрепки.');
      } finally { input.value = ''; }
    });
    refresh();
  }, {once:true});
})();
