// Runs in the F1 closure. Recording and playback are local. Only the explicit
// send action offers a file. Its bytes still require the receiver's approval.
const orbitNotes = (()=>{
  const find=id=>document.getElementById(id);
  const compose=find('compose'), card=find('orbitCall');
  if (!compose || !card) return null;
  const panel=document.createElement('section');
  panel.className='orbitNote';
  panel.id='voiceDraft';
  panel.hidden=true;
  panel.innerHTML='<div class="row spread"><strong id="draftState" role="status"></strong>'+
    '<time id="draftTime"></time></div><div class="row" id="draftTools">'+
    '<button id="draftStop" type="button" class="danger">Остановить</button>'+
    '<button id="draftOffer" type="button" class="primary">Отправить</button>'+
    '<button id="draftDiscard" type="button">Отменить</button></div>';
  compose.before(panel);
  const attach=document.createElement('section');
  attach.className='orbitNote';
  attach.id='acceptedMedia';
  attach.hidden=true;
  compose.before(attach);
  const mediaSlot=document.createElement('div');
  mediaSlot.className='orbitMediaSlot';
  attach.append(mediaSlot);
  const record=document.createElement('button');
  record.type='button';
  record.id='voiceNote';
  record.hidden=true;
  record.title='Записать голосовое сообщение';
  record.setAttribute('aria-label',record.title);
  record.innerHTML='<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true"><rect x="9" y="2" width="6" height="13" rx="3"/><path d="M5 10a7 7 0 0 0 14 0M12 17v5m-4 0h8"/></svg>';
  find('send').before(record);
  const format=['audio/webm;codecs=opus','audio/webm'].find(t=>window.MediaRecorder?.isTypeSupported?.(t));
  const stop=find('draftStop'), offerDraft=find('draftOffer'), discard=find('draftDiscard');
  let ready=false, draft=null, preview=null, latest='', fileSession;
  const available=()=>card.dataset.state==='idle' && ready && !current && !blocked && !!session;
  const valid=d=>!!d && draft===d && d.session===session && available() && !document.hidden;
  function release(d) {
    clearInterval(d.timer);
    for(const t of d.stream?.getTracks()||[])t.stop();
    d.stream=null;
  }
  function forget(d) {
    if (!d || d!==draft) return;
    draft=null;
    if (d.recorder?.state==='recording') d.recorder.stop();
    release(d);
    if (d.audio) {
      d.audio.pause();
      d.audio.remove();
      URL.revokeObjectURL(d.url);
    }
    d.parts.length=0;
    panel.hidden=true;
    record.disabled=!available();
    window.orbitNoteHost?.done(d.token);
  }
  function fail(d,text) {
    if (d!==draft) return;
    forget(d);
    panel.hidden=false;
    find('draftState').textContent=text;
    find('draftTime').textContent='';
    stop.hidden=offerDraft.hidden=true;
    discard.textContent='Убрать';
  }
  function updateTime(d) {
    const n=Math.floor((performance.now()-d.start)/1000);
    find('draftTime').textContent=Math.floor(n/60)+':'+String(n%60).padStart(2,'0');
    if(n>=180 && d.recorder.state==='recording') finish(d);
  }
  function finish(d) {
    if (!d || d!==draft || d.recorder?.state!=='recording') return;
    d.recorder.stop();
    release(d);
    stop.hidden=true;
  }
  function begin(e) {
    if (e.isTrusted) return beginRecording();
  }
  async function beginRecording() {
    if (!available() || !format || draft || document.hidden) return;
    const d=draft={session,parts:[],bytes:0,token:hex(crypto.getRandomValues(new Uint8Array(12)))};
    panel.hidden=false;
    record.disabled=true;
    stop.hidden=offerDraft.hidden=true;
    discard.textContent='Отменить';
    find('draftState').textContent='Разрешите доступ к микрофону';
    find('draftTime').textContent='';
    try {
      if (window.chrome?.webview && !await window.orbitNoteHost?.request(d.token))
        throw new Error('host');
      if(!valid(d)) {forget(d);return;}
      const stream=await navigator.mediaDevices.getUserMedia({video:false,audio:{
        echoCancellation:true,noiseSuppression:true,autoGainControl:true,channelCount:1}});
      if(!valid(d)) {stream.getTracks().forEach(t=>t.stop());forget(d);return;}
      d.stream=stream;
      const r=d.recorder=new MediaRecorder(stream,{mimeType:format,audioBitsPerSecond:48000});
      r.ondataavailable=event=>{
        if (d!==draft || !event.data.size) return;
        d.bytes+=event.data.size;
        if (d.bytes>8*1024*1024) return fail(d,'Слишком большая запись. Повторите короче.');
        d.parts.push(event.data);
      };
      r.onerror=()=>fail(d,'Не удалось записать звук.');
      r.onstop=()=>{
        release(d);
        if (!valid(d)) {forget(d);return;}
        if (!d.bytes || performance.now()-d.start<350) return fail(d,'Слишком короткая запись.');
        d.file=new File(d.parts,'Orbit-voice.webm',{type:'audio/webm'});
        d.parts.length=0;
        d.audio=document.createElement('audio');
        d.audio.controls=true;
        d.audio.preload='metadata';
        d.audio.id='voicePreview';
        d.audio.src=d.url=URL.createObjectURL(d.file);
        find('draftTools').before(d.audio);
        find('draftState').textContent='Прослушайте перед отправкой';
        stop.hidden=true;
        offerDraft.hidden=false;
        window.orbitNoteHost?.done(d.token);
      };
      r.start(500);
      d.start=performance.now();
      find('draftState').textContent='Идёт запись · до 3 минут';
      stop.hidden=false;
      updateTime(d);
      d.timer=setInterval(()=>updateTime(d),250);
    } catch {fail(d,'Проверьте доступ к микрофону и попробуйте снова.');}
  }
  record.onclick=begin;
  if(window.OrbitMobileDirectory) window.OrbitStartVoice=()=>{
    if(document.documentElement.dataset.orbitGroup==='true' && window===window.top) return beginRecording();
  };
  stop.onclick=()=>finish(draft);
  discard.onclick=()=>{forget(draft);panel.hidden=true;};
  offerDraft.onclick=e=>{
    const d=draft;
    if (!e.isTrusted || !valid(d) || !d.file) return;
    const file=d.file;
    forget(d);
    current={stage:'chosen',voice:true,file,name:file.name,bytes:file.size,count:Math.ceil(file.size/PART),sent:0,ack:0};
    void offer();
  };
  // A voice offer only contains metadata. Fetch it on a real play tap.
  // Keep the accepted, verified audio separate from the single file slot.
  const clips=[];
  let pending=null;
  function refreshPanel() {
    attach.hidden=!preview && !pending && !clips.length;
  }
  function removeClip(clip) {
    clip.audio.pause();
    clip.audio.removeAttribute('src');
    clip.audio.load();
    URL.revokeObjectURL(clip.url);
    clip.row.remove();
    clips.splice(clips.indexOf(clip),1);
    refreshPanel();
  }
  function clearVoice() {
    pending?.row.remove();
    pending=null;
    for(const clip of [...clips]) removeClip(clip);
    refreshPanel();
  }
  function voiceOffer(t) {
    if (pending && (pending.item!==t || !ready)) {
      pending.row.remove();
      pending=null;
      refreshPanel();
    }
    if (!ready || !t?.voice || t.received===undefined || !['incoming','receiving','checking'].includes(t.stage)) return;
    if (!pending) {
      const row=document.createElement('div');
      row.className='orbitVoiceRow';
      row.innerHTML='<button type="button" class="primary" id="playVoice">▶ Слушать</button>'+
        '<span class="voiceStatus" role="status"></span>'+
        '<button type="button" class="voiceDismiss" aria-label="Отклонить голосовое">×</button>';
      const play=row.firstChild, label=play.nextSibling, close=row.lastChild;
      pending={item:t,row,play,label};
      attach.append(row);
      refreshPanel();
      play.onclick=e=>{
        if(!e.isTrusted || t!==current || !ready || document.hidden || !active(t) || t.stage!=='incoming') return;
        t.listen=true;
        accept();
      };
      close.onclick=()=>{
        if(t===current && !t.blob) end(t,'',t.stage==='incoming'?'decline':'cancel');
      };
    }
    pending.play.disabled=t.stage!=='incoming';
    pending.label.textContent=t.stage==='incoming'?'Голосовое · '+sizeText(t.bytes):
      t.stage==='checking'?'Проверяем запись…':'Загрузка · '+ui.Percent.textContent;
  }
  function playClip(t) {
    if (!ready || t!==current || !t.blob || fileSession!==session) return false;
    const audio=document.createElement('audio');
    audio.controls=true;
    audio.preload='metadata';
    audio.setAttribute('aria-label','Голосовое сообщение');
    const row=document.createElement('div');
    row.className='orbitVoiceRow';
    const close=document.createElement('button');
    close.className='voiceDismiss';
    close.type='button';
    close.textContent='×';
    close.setAttribute('aria-label','Убрать запись из памяти');
    const url=URL.createObjectURL(t.blob.slice(0,t.blob.size,'audio/webm'));
    const clip={audio,row,url,bytes:t.bytes};
    while(clips.length && (clips.length>=3 || clips.reduce((n,c)=>n+c.bytes,t.bytes)>8*1024*1024)) removeClip(clips[0]);
    clips.push(clip);
    audio.onplay=()=>{
      if(document.hidden || !ready || !clips.includes(clip)) {audio.pause();return;}
      for(const other of clips) if(other!==clip) other.audio.pause();
    };
    audio.onerror=()=>{
      if(clips.includes(clip)) audio.replaceWith(document.createTextNode('Не удалось воспроизвести запись.'));
    };
    close.onclick=()=>{if(clips.includes(clip))removeClip(clip);};
    row.append(audio,close);
    attach.append(row);
    audio.src=url;
    refreshPanel();
    if(t.listen && !document.hidden) void audio.play().catch(()=>{});
    return true;
  }
  function clearPreview() {
    if (!preview) return;
    preview.player?.pause?.();
    if (preview.url) URL.revokeObjectURL(preview.url);
    mediaSlot.replaceChildren();
    preview=null;
    refreshPanel();
  }
  function media(t) {
    if (!t?.blob || !ready || !session || fileSession!==session) {clearPreview();return;}
    if(preview?.item===t) return;
    clearPreview();
    const extension=t.name.split('.').pop().toLowerCase();
    const image={png:'image/png',jpg:'image/jpeg',jpeg:'image/jpeg',webp:'image/webp'};
    const sound={webm:'audio/webm',mp3:'audio/mpeg',ogg:'audio/ogg',wav:'audio/wav',m4a:'audio/mp4'};
    const photo=Object.prototype.hasOwnProperty.call(image,extension);
    if (!photo&&!Object.prototype.hasOwnProperty.call(sound,extension)) return;
    const p=preview={item:t};
    const name=document.createElement('bdi');
    name.textContent=t.name==='Orbit-voice.webm'?'Голосовое сообщение':t.name;
    const btn=document.createElement('button');
    btn.type='button';
    btn.id='previewAccepted';
    btn.textContent=photo?'Открыть фото':'Прослушать';
    attach.hidden=false;
    mediaSlot.append(name,btn);
    btn.onclick=e=>{
      if(!e.isTrusted || p!==preview || t!==current || !t.blob || !ready || document.hidden) return;
      const type=photo?image[extension]:sound[extension];
      const element=p.player=document.createElement(photo?'img':'audio');
      if (photo) {element.alt='Принятое фото';element.decoding='async';}
      else {element.controls=true;element.preload='none';}
      element.onerror=()=>{
        if (p!==preview) return;
        element.replaceWith(document.createTextNode('Не удалось открыть. Файл можно сохранить.'));
        URL.revokeObjectURL(p.url);
      };
      element.src=p.url=URL.createObjectURL(t.blob.slice(0,t.blob.size,type));
      btn.replaceWith(element);
      if(!photo) void element.play().catch(()=>{});
    };
  }
  function draw() {
    if (draft && !valid(draft)) forget(draft);
    record.hidden=!format || !ready || card.dataset.state!=='idle';
    record.disabled=!available()||!!draft;
    if (current && !current.blob) fileSession=session;
    voiceOffer(current);
    media(current?.voice?null:current);
  }
  function refresh(ctx) {
    if (latest!==session) {
      forget(draft);
      panel.hidden=true;
      clearPreview();
      clearVoice();
      fileSession=null;
      latest=session;
    }
    ready=!!(ctx.online && ctx.ready && ctx.verified && session && !blocked);
    if(!ready && (pending || clips.length)) suspend();
    draw();
  }
  function suspend() {
    if (draft && !draft.file) forget(draft);
    draft?.audio?.pause();
    preview?.player?.pause?.();
    if(pending) pending.item.listen=false;
    for (const clip of clips) clip.audio.pause();
  }
  window.OrbitNoteSuspend=suspend;
  new MutationObserver(draw).observe(card,{attributes:true,attributeFilter:['data-state']});
  document.addEventListener('visibilitychange',()=>{if(document.hidden)suspend();});
  window.addEventListener('pagehide',()=>{forget(draft);clearPreview();clearVoice();});
  return {draw,refresh,playClip,voiceOffer};
})();
