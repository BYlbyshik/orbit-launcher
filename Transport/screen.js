// Installed inside the pinned C1 UI at build time. The existing peer connection
// carries one video stream. Switching the source does not open a second call.
const orbitScreen = (() => {
  const mobile = !!globalThis.OrbitProjection;
  const available = mobile || !!navigator.mediaDevices?.getDisplayMedia;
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
  if (mobile) profiles.length=1;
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
  function startScreenCall() {
    if (active || !available || !canSignal() || !supported) return;
    start('video');
    if (!active) return;
    active.orbitNoCamera=true;
    active.orbitNote='Камера выключена. После ответа нажмите «Показать экран» и выберите источник.';
    show(active,'Ждём ответа. Понадобится микрофон.');
  };
  startDesk.onclick = event => { if (event.isTrusted) startScreenCall(); };
  if (mobile) window.OrbitStartScreenCall=startScreenCall;
  listen.onclick = event => {
    const c=active;
    if (!event.isTrusted||!c||c.state!=='ringing'||!video(c)||!current(c)||!supported) return;
    c.orbitNoCamera=true;
    prepare(c).catch(e=>fail(c,e));
  };
  function retire(c) {
    if (mobile) window.OrbitMobilePanel?.stopProjection();
    ++seq;
    pressed=null;
    clearTimeout(c.orbitPause);
    c.orbitRate=c.orbitSender=null;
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
      if (current(c)) camera(c);
    } catch { if (current(c)) c.orbitNote='Показ завершён. Для видео перезапустите звонок.'; }
    finally { c.orbitPending=false; if (current(c)) paint(); }
  }
  // C1 has a single video sender. Reuse its existing peer report instead of
  // collecting a second RTCStatsReport on another timer every second.
  function sample(c,stats) {
    for (const r of stats.values()) {
      if (r.type!=='outbound-rtp'||(r.kind||r.mediaType)!=='video'||!r.frameHeight) continue;
      const {id,timestamp,framesEncoded,bytesSent}=r, previous=c.orbitRate;
      c.orbitRate={id,timestamp,framesEncoded,bytesSent};
      if (previous && previous.id===id && timestamp>previous.timestamp) {
        const fps=Math.max(0,Math.round((framesEncoded-previous.framesEncoded)*1000/(timestamp-previous.timestamp)));
        const speed=Math.max(0,(bytesSent-previous.bytesSent)*.008/(timestamp-previous.timestamp));
        if (Number.isFinite(fps)&&Number.isFinite(speed))
          reading.textContent='Отправка · '+r.frameWidth+' × '+r.frameHeight+' · '+fps+' кадр/с · '+speed.toFixed(1)+' Мбит/с';
      }
      break;
    }
  }
  // Serialize getParameters/setParameters transactions on this sender.
  // A paused camera must not leave the next desktop or phone source paused.
  function tune(c,sender,source,enabled,profile) {
    const revision=c.orbitTune=(c.orbitTune||0)+1;
    const valid=()=>current(c)&&revision===c.orbitTune&&sender.track===source;
    const apply=async()=>{
      if (!valid()) return;
      try {
        const params=sender.getParameters();
        if (!params.encodings?.length) return;
        const [,,fps,mbps]=profile||[];
        for (const enc of params.encodings) {
          enc.active=enabled;
          if (profile) {
            enc.maxBitrate=mbps*1000000;
            enc.maxFramerate=fps;
            enc.scaleResolutionDownBy=1;
          } else {
            // Screen caps belong to the display source, not a later camera.
            delete enc.maxBitrate;
            delete enc.maxFramerate;
          }
        }
        params.degradationPreference=fps===60?'maintain-framerate':'balanced';
        await sender.setParameters(params);
      } catch {
        if (!valid()||!enabled) return;
        // Some WebViews support encoding activation but not all constraints.
        try {
          const params=sender.getParameters();
          if (params.encodings?.some(e=>e.active===false)) {
            for (const e of params.encodings) e.active=true;
            await sender.setParameters(params);
          }
        } catch {}
        if (profile&&valid()) c.orbitNote='Показ включён. Качество подбирает WebRTC.';
      }
    };
    return c.orbitSettings=(c.orbitSettings||Promise.resolve()).then(apply,apply);
  }
  function camera(c) {
    clearTimeout(c.orbitPause);
    const t=track(c,'video');
    const sender=c.pc?.getTransceivers().find(s=>s.receiver.track.kind==='video')?.sender;
    if (!t||sender?.track!==t||c.orbitSharing||c.orbitPhoneBusy) return;
    // Drop the local preview while muted, and allow a black frame to replace
    // the last live image before suspending RTP. Audio remains independent.
    local.srcObject=t.enabled?c.stream:null;
    if (t.enabled) {
      local.play().catch(()=>{});
      void tune(c,sender,t,true);
    } else {
      c.orbitPause=setTimeout(()=>{
        if (current(c)&&!t.enabled&&!c.orbitSharing&&!c.orbitPhoneBusy&&sender.track===t)
          void tune(c,sender,t,false);
      },450);
    }
  }
  function phone(c,sender,t) {
    clearTimeout(c.orbitPause);
    if (t) return tune(c,sender,t,true);
    camera(c);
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
    const profile=profiles[mode.selectedIndex]||profiles[0];
    const [width,height,fps]=profile;
    const token=++seq;
    const owns=()=>token===seq&&current(c)&&c.pc.signalingState!=='closed'&&!c.orbitPhoneBusy;
    const valid=()=>owns()&&!c.orbitPickerBlocked&&c.state==='connected'&&!document.hidden;
    c.orbitPending=true;
    c.orbitPickerBlocked=false;
    c.orbitNote='Выберите окно или экран в системном диалоге.';
    draw();
    let stream,screen,previous;
    try {
      stream=mobile ? await window.OrbitMobilePanel.captureProjection() :
        await navigator.mediaDevices.getDisplayMedia({video:{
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
      clearTimeout(c.orbitPause);
      local.srcObject=null;
      c.orbitSharing=stream;
      screen.enabled=true;
      c.orbitSender=sender;
      screen.onended=()=>{if (c.orbitSharing===stream) end(c);};
      c.orbitNote='Виден выбранный источник. Звук идёт с микрофона. Цель '+height+'p при '+fps+' кадр/с.';
      draw();
      await tune(c,sender,screen,true,profile);
    } catch(e) {
      if (valid()) c.orbitNote=e?.name==='NotAllowedError'?'Показ отменён или нет разрешения.':'Не удалось начать показ. Попробуйте выбрать другое окно.';
    } finally {
      if (stream && stream!==c.orbitSharing) {
        if (mobile && token===seq) window.OrbitMobilePanel.stopProjection();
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
  return {draw,retire,sample,camera,phone,end};
})();
