// Installed inside the direct call closure on desktop. No additional device
// capture is requested here. Local mic/camera access is controlled by C1,
// and the separate Orbit assistant owns its own Android permission prompts.
const orbitPhone = (() => {
  if (!window.chrome?.webview) return null;
  /* shared assistant media */
  let binding;
  const live = t => t?.readyState==='live';
  const allowed = c => !!c && current(c) && c.state==='connected' &&
    c.pc?.connectionState==='connected' && live(track(c,'audio')) && live(c.remote?.getAudioTracks()[0]);
  const button = document.createElement('button');
  button.type='button';
  button.id='phoneReturn';
  button.hidden=true;
  button.textContent='Вернуть звук на ПК';
  el('Tools').append(button);
  const hint = document.createElement('div');
  hint.hidden=true;
  hint.setAttribute('role','status');
  hint.id='phoneHint';
  root.append(hint);
  const display = text => {hint.textContent=text;hint.hidden=!text;};
  const notify = (b,type,data={}) => b.send({type,peer:b.id,...data});

  function retire(c, ending=false) {
    const b=binding;
    if (!b || b.call!==c) { if (ending) display(''); return; }
    binding=null;
    button.hidden=true;
    if (b.input) b.input.enabled=false;
    b.events?.abort();
    b.outgoing?.stop();
    c.orbitPhoneBusy=false;
    b.voice.close(false);
    if (b.context) void b.context.close().catch(()=>{});
    if (b.switched) {
      // Returning to PC speakers must never unexpectedly unmute the room.
      b.mic.enabled=false;
      remote.muted=b.previousMute;
      if (!ending && c.pc.signalingState!=='closed') {
        void b.audio.replaceTrack(b.mic).catch(()=>{
          if (current(c)) finish(c,'Не удалось восстановить микрофон. Повторите звонок.');
        });
      }
    }
    if (b.hadPicture && !ending) {
      if (b.camera) b.camera.enabled=false;
      local.srcObject=null;
      if (b.picture && c.pc.signalingState!=='closed')
        void b.picture.replaceTrack(b.camera||null).then(()=>{
          if (current(c)&&!binding) orbitScreen.camera(c);
        }).catch(()=>{});
    }
    notify(b,'closed');
    display(ending?'':b.switched?'Звук на ПК. Микрофон выключен.':'Перенос звука отменён.');
    if (!ending && active===c) paint();
  }
  button.onclick=e=>{if(e.isTrusted && binding) retire(binding.call);};
  function draw() {
    const b=binding;
    if (!b || active!==b.call) return;
    if (b.switched) {
      const t=b.input;
      el('Mic').setAttribute('aria-pressed',String(t.enabled));
      el('Mic').textContent=t.enabled?'Микрофон телефона вкл.':'Микрофон телефона выкл.';
      if (b.call.orbitPhoneBusy) {
        el('Camera').hidden=true;
        local.hidden=!b.outgoing;
      }
    }
  }
  function toggle() {
    const b=binding;
    if (!b?.switched || b.call!==active) return false;
    b.input.enabled=!b.input.enabled;
    paint();
    return true;
  }
  function refreshSource(b) {
    if (binding!==b) return;
    const t=b.call.remote?.getVideoTracks()[0];
    const visible=!!(video(b.call) && live(t) && !t.muted);
    if (b.visible!==visible) {
      b.visible=visible;
      b.member.remote.camera=visible;
      notify(b,'source',{live:visible});
      b.voice.syncVideo();
    }
  }
  function sendPicture(b) {
    if (binding!==b) return;
    const c=b.call;
    const wanted=b.screen||b.cameraFeed;
    if (!b.picture || !video(c) || c.orbitPending || c.orbitSharing) {
      if (b.voice.screenRequested) b.voice.disableScreen();
      if (b.voice.cameraRequested) b.voice.disableCamera();
      return;
    }
    c.orbitPhoneBusy=b.voice.cameraRequested||b.voice.screenRequested;
    if (!b.switched) return;
    const input=wanted?.getVideoTracks()[0];
    if (input===b.videoInput) {draw();return;}
    b.videoInput=input;
    if (!input&&!b.hadPicture) {paint();return;}
    b.hadPicture=true;
    const previous=b.outgoing;
    if (b.camera) b.camera.enabled=false;
    if (previous) {previous.enabled=false;previous.stop();}
    const next=b.outgoing=live(input)?input.clone():null;
    local.srcObject=next?new MediaStream([next]):null;
    if (next) void local.play().catch(()=>{});
    paint();
    void b.picture.replaceTrack(next||b.camera||null).then(()=>{
      if (binding===b && next===b.outgoing) orbitScreen.phone(c,b.picture,next);
    }).catch(()=>{
      if (binding!==b || next!==b.outgoing) return;
      if (b.voice.screenRequested) b.voice.disableScreen();
      else b.voice.disableCamera();
    });
  }
  async function activate(b,input) {
    if (!input || binding!==b) return;
    const c=b.call;
    if (!allowed(c)) {retire(c);return;}
    b.input=input.getAudioTracks()[0];
    b.input.enabled=b.mic.enabled;
    b.mic.enabled=false;
    remote.muted=true;
    b.switched=true;
    paint();
    try {
      await b.audio.replaceTrack(b.input);
      if (binding!==b) return;
      if (!allowed(c)) {retire(c);return;}
      sendPicture(b);
      display('Звук на телефоне. При возврате на ПК микрофон останется выключенным.');
      button.hidden=false;
      notify(b,'connected');
    } catch { if (binding===b) retire(c); }
  }
  function open(c,cmd,send) {
    const mic=track(c,'audio');
    const audio=c.pc.getSenders().find(s=>s.track===mic);
    if (!audio || binding) {send({type:'closed',peer:cmd.peer});return;}
    const member={id:'direct',connected:true,recovering:false,remote:{camera:false},
      voiceInput:new MediaStream(c.remote.getAudioTracks())};
    const b=binding={call:c,id:cmd.peer,send,member,mic,audio,previousMute:remote.muted,
      camera:track(c,'video'),picture:c.pc.getTransceivers().find(t=>t.receiver.track.kind==='video')?.sender};
    const report=(type,data)=>{
      if (binding!==b) return;
      if (type==='voice-bridge-answer') notify(b,'answer',{sdp:data.sdp});
      if (type==='voice-bridge-closed') retire(c);
      if (type==='voice-bridge-camera-off') notify(b,'camera-off');
      if (type==='voice-bridge-screen-off') notify(b,'screen-off');
    };
    b.voice=new CallPhoneVoice(report,()=>[member],stream=>void activate(b,stream),
      stream=>{b.cameraFeed=stream;sendPicture(b);},
      ()=>b.visible?c.remote.getVideoTracks()[0]:null,
      stream=>{b.screen=stream;sendPicture(b);});
    const v=c.remote.getVideoTracks()[0];
    if (v) {
      b.events=new AbortController();
      for (const k of ['mute','unmute','ended'])
        v.addEventListener(k,()=>refreshSource(b),{signal:b.events.signal});
    }
    refreshSource(b);
    display('Подключаем телефон…');
    void b.voice.open(cmd,async ()=>{
      b.context=new AudioContext();
      await b.context.resume();
      return b.context;
    });
  }
  function receive(cmd,send) {
    const c=active;
    if (!cmd || typeof cmd.peer!=='string' || !/^[0-9a-f-]{36}$/i.test(cmd.peer)) return;
    if (cmd.type==='open') {
      if (!allowed(c)) {send({type:'closed',peer:cmd.peer});return;}
      open(c,cmd,send);
      return;
    }
    const b=binding;
    if (!b || b.id!==cmd.peer || b.call!==c) return;
    if (cmd.type==='close' || !allowed(c)) {retire(c);return;}
    if (cmd.type==='video' && video(c)) {
      const free=!!b.picture && !c.orbitPending && !c.orbitSharing;
      const camera=cmd.camera===true && free, screen=cmd.screen===true && free;
      if (cmd.camera&&!camera) notify(b,'camera-off');
      if (cmd.screen&&!screen) notify(b,'screen-off');
      b.voice.setVideo(camera,cmd.viewing===true&&b.visible,screen);
      b.voice.setScreenDemand(screen,false);
      sendPicture(b);
      paint();
    }
  }
  const port=Object.freeze({ready:()=>allowed(active),receive,detach:()=>{if(binding)retire(binding.call);}});
  Object.defineProperty(window,'orbitPhonePort',{value:port});
  return {draw,retire,toggle};
})();
