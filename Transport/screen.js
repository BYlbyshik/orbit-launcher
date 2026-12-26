// Installed inside the pinned C1 UI at build time. The existing peer connection
// carries one video stream. Switching the source does not open a second call.
const orbitScreen = (() => {
  const available = !!navigator.mediaDevices?.getDisplayMedia;
  const control = (parent, tag, id, text) => {
    const node = document.createElement(tag);
    node.id = id;
    node.textContent = text;
    if (tag === 'button') node.type = 'button';
    parent.append(node);
    return node;
  };
  const host = el('Video').parentElement;
  const startDesk = control(host, 'button','callDesk', 'Экран');
  startDesk.title = 'Вызвать с микрофоном, без камеры. Выбрать экран после ответа';
  const listen = control(el('Consent'),'button','callListen','Принять без камеры');
  const bar = control(root,'div','shareBar','');
  const mode = control(bar,'select','shareMode','');
  mode.setAttribute('aria-label','Разрешение и частота демонстрации');
  const profiles = [[1280,720,30,4],[1920,1080,30,8],[1920,1080,60,15]];
  for (const [i,[,height,fps]] of profiles.entries()) {
    control(mode,'option','shareMode'+i,height+'p · '+fps+' кадр/с').value = String(i);
  }
  const share = control(bar,'button','callShare','Показать экран');
  share.className='primary';
  const zoom = control(bar,'button','shareZoom','Развернуть');
  const closeZoom = control(el('Stage'),'button','shareClose','Свернуть · Esc');
  const note = control(root,'div','desktopShareHint','');
  note.setAttribute('role','status');
  const reading = control(root,'div','shareReading','');
  const expand = on => {
    root.classList.toggle('viewing',on);
    closeZoom.hidden=!on;
    if (on) closeZoom.focus(); else if (!bar.hidden) zoom.focus();
  };
  document.addEventListener('keydown', e => {
    if (e.key==='Escape' && root.classList.contains('viewing')) {
      e.preventDefault(); expand(false);
    }
  });
  zoom.onclick = () => expand(true);
  closeZoom.onclick = () => expand(false);
  closeZoom.hidden=true;

  function draw() {
    const c=active, videoMode=!!c&&video(c);
    const connected=videoMode&&c.state==='connected';
    const sharing=!!c?.orbitSharing;
    startDesk.hidden=!!c||!available;
    startDesk.disabled=!canSignal()||!supported;
    listen.hidden=!videoMode||c.state!=='ringing';
    listen.disabled=el('Accept').disabled;
    bar.hidden=!connected&&!sharing;
    share.hidden=mode.hidden=!available;
    if (c?.orbitPending && c.orbitPhoneBusy && !sharing) c.orbitPickerBlocked=true;
    share.disabled=!!(c?.orbitPending||c?.orbitPhoneBusy) && !sharing;
    share.textContent=sharing?'Остановить показ':c?.orbitPending?'Выбор окна…':'Показать экран';
    share.className=sharing?'danger':'primary';
    mode.disabled=!!c?.orbitPending||!!c?.orbitPhoneBusy||sharing;
    if (sharing) el('Camera').hidden=true;
    local.hidden=!!c?.orbitNoCamera||sharing;
    if (bar.hidden && root.classList.contains('viewing')) expand(false);
    note.hidden=!videoMode || !c?.orbitNote;
    note.textContent=c?.orbitNote||'';
    reading.hidden=!sharing;
    if (!sharing) reading.textContent='';
  }
  startDesk.onclick = event => {
    if (!event.isTrusted || active || !available || !canSignal() || !supported) return;
    start('video');
    if (!active) return;
    active.orbitNoCamera=true;
    active.orbitNote='Камера выключена. После ответа нажмите «Показать экран» и выберите источник.';
    show(active,'Ждём ответа. Понадобится микрофон.');
  };
  listen.onclick = event => {
    const c=active;
    if (!event.isTrusted||!c||c.state!=='ringing'||!video(c)||!current(c)||!supported) return;
    c.orbitNoCamera=true;
    prepare(c).catch(e=>fail(c,e));
  };
  function retire(c) {
    ++seq;
    clearInterval(c.orbitRate);
    const stream=c.orbitSharing;
    c.orbitSharing=null;
    c.orbitPending=false;
    if (stream) {
      for (const t of stream.getTracks()) {t.onended=null;t.stop();}
    }
  }
  async function end(c) {
    const sender=c.orbitSender;
    retire(c);
    if (!current(c)) return;
    c.orbitNote='Показ остановлен. Камера выключена.';
    c.orbitPending=true;
    paint();
    try {
      if (sender) await sender.replaceTrack(track(c,'video')||null);
    } catch { if (current(c)) c.orbitNote='Показ завершён. Для видео перезапустите звонок.'; }
    finally { c.orbitPending=false; if (current(c)) paint(); }
  }
  function watchRate(c,sender,stream) {
    let previous, running=false;
    c.orbitRate=setInterval(async ()=>{
      if (running||!current(c)||stream!==c.orbitSharing) return;
      running=true;
      try {
        const stats=await sender.getStats();
        if (!current(c)||stream!==c.orbitSharing) return;
        for (const r of stats.values()) {
          if (r.type!=='outbound-rtp'||r.kind!=='video'||!r.frameHeight) continue;
          if (previous&&r.timestamp>previous.timestamp) {
            const fps=Math.max(0,Math.round((r.framesEncoded-previous.framesEncoded)*1000/(r.timestamp-previous.timestamp)));
            const speed=Math.max(0,(r.bytesSent-previous.bytesSent)*.008/(r.timestamp-previous.timestamp));
            if (Number.isFinite(fps)&&Number.isFinite(speed))
              reading.textContent='Отправка · '+r.frameWidth+' × '+r.frameHeight+' · '+fps+' кадр/с · '+speed.toFixed(1)+' Мбит/с';
          }
          previous=r;
        }
      } catch {} finally { running=false; }
    },1000);
  }
  let seq=0,pressed;
  share.onpointerdown=()=>{pressed=active;};
  share.onclick=async event=>{
    const c=active;
    const validPress=event.detail===0 || pressed===c;
    pressed=null;
    if (!event.isTrusted||!validPress||!c||!current(c)) return;
    if (c.orbitSharing) {await end(c);return;}
    if (!available||c.orbitPending||c.orbitPhoneBusy||c.state!=='connected'||!video(c)||document.hidden) return;
    const sender=c.pc.getTransceivers().find(t=>t.receiver.track.kind==='video')?.sender;
    if (!sender) return;
    const [width,height,fps,mbps]=profiles[mode.selectedIndex]||profiles[0];
    const token=++seq;
    const owns=()=>token===seq&&current(c)&&c.pc.signalingState!=='closed'&&!c.orbitPhoneBusy;
    const valid=()=>owns()&&!c.orbitPickerBlocked&&c.state==='connected'&&!document.hidden;
    c.orbitPending=true;
    c.orbitPickerBlocked=false;
    c.orbitNote='Выберите окно или экран в системном диалоге.';
    draw();
    let stream,screen,previous;
    try {
      stream=await navigator.mediaDevices.getDisplayMedia({video:{
        width:{ideal:width,max:width},height:{ideal:height,max:height},
        frameRate:{ideal:fps,max:fps}},audio:false});
      if (!valid()) return;
      screen=stream.getVideoTracks()[0];
      if (!screen||screen.readyState!=='live') return;
      try {screen.contentHint=fps===60?'motion':'detail';} catch {}
      // Keep the camera's live user setting intact until the swap commits.
      // A late chooser result must not publish the screen even briefly.
      previous=sender.track;
      screen.enabled=false;
      await sender.replaceTrack(screen);
      if (!valid()||screen.readyState!=='live') return;
      const camera=track(c,'video');
      if (camera) camera.enabled=false;
      c.orbitSharing=stream;
      screen.enabled=true;
      c.orbitSender=sender;
      screen.onended=()=>{if (c.orbitSharing===stream) end(c);};
      c.orbitNote='Виден выбранный источник. Звук идёт с микрофона. Цель '+height+'p при '+fps+' кадр/с.';
      draw();
      watchRate(c,sender,stream);
      try {
        const params=sender.getParameters();
        for (const enc of params.encodings||[]) {
          enc.maxBitrate=mbps*1000000;
          enc.maxFramerate=fps;
          enc.scaleResolutionDownBy=1;
        }
        params.degradationPreference=fps===60?'maintain-framerate':'balanced';
        if (params.encodings?.length) await sender.setParameters(params);
      } catch { if (valid()) c.orbitNote='Показ включён. Качество подбирает WebRTC.'; }
    } catch(e) {
      if (valid()) c.orbitNote=e?.name==='NotAllowedError'?'Показ отменён или нет разрешения.':'Не удалось начать показ. Попробуйте выбрать другое окно.';
    } finally {
      if (stream && stream!==c.orbitSharing) {
        stopped(stream);
        // Ending during replaceTrack can leave an ended track attached. Never
        // overwrite a phone source, a newer selection or a replacement call.
        if (screen && owns() && sender.track===screen) {
          const restore=previous?.readyState==='live' && previous===track(c,'video') ? previous : null;
          try { await sender.replaceTrack(restore); }
          catch { if (owns()) c.orbitNote='Показ остановлен. Не удалось вернуть видео.'; }
        }
      }
      if (token===seq&&current(c)) {
        c.orbitPending=false;
        if (!c.orbitSharing&&c.orbitNote.startsWith('Выберите окно')) c.orbitNote='Показ отменён.';
        paint();
      }
    }
  };
  return {draw,retire};
})();
