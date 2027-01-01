(()=>{
'use strict';
let current='',loop=null,ready=false,ctrl,offline=0;
const el=id=>document.getElementById(id);
async function post(Lane,Data={}) {
 const id=current;
 if(!id||(!ready&&(Lane==='call'||Lane==='file'||Lane==='network')))throw Error('Сначала подтвердите пару на обоих устройствах');
 const res=await fetch('extensions',{method:'POST',headers:{'Content-Type':'application/json','X-Orbit-Session':id},body:JSON.stringify({Lane,Data})});
 if(!res.ok||current!==id)throw Error('Не удалось передать данные текущей паре');
}
window.orbitSignal=o=>post('call',o);
window.orbitFileSend=o=>post('file',o);
window.orbitNetworkSend=async(session,payload)=>{
 if(!ready||!session||session!==current||typeof payload!=='string'||!payload.length||
    payload.length>43000||/[^a-zA-Z0-9_-]/.test(payload))return false;
 try{await post('network',{payload});return true}catch{return false}
};
el('trustPair').onclick=()=>post('confirm').catch(e=>err(e.message));
el('restoreQueue').onclick=()=>{if(confirm('Отправить сохранённые тексты повторно? Часть сообщений могла дойти без подтверждения. Возможны повторы.'))post('retry').catch(e=>err(e.message))};
el('forgetQueue').onclick=()=>post('forget').catch(e=>err(e.message));
let busy=false;
window.orbitSaveFile=async(blob,name)=>{
 if(busy)throw Error('Дождитесь сохранения предыдущего файла');
 const api=window.OrbitExport;
 if(!api){
  const a=document.createElement('a'),address=URL.createObjectURL(blob);
  a.href=address;a.download=name;a.click();setTimeout(()=>URL.revokeObjectURL(address),30000);return
 }
 if(blob.size>16777216)throw Error('Файл превышает лимит');
 busy=true;
 try{
  if(!api.beginFile(name,blob.size))throw Error('Нет места для буфера');
  for(let i=0;i<blob.size;i+=49152){
   const b=new Uint8Array(await blob.slice(i,i+49152).arrayBuffer());
   let s='';for(let j=0;j<b.length;j+=4096)s+=String.fromCharCode(...b.subarray(j,j+4096));
   if(!api.filePart(btoa(s)))throw Error('Не удалось подготовить файл')
  }
  if(!api.finishFile())throw Error('Ошибка сохранения')
 }finally{busy=false}
};
async function events(session,signal){
 while(!signal.aborted&&session===current){
  try{
   const r=await fetch('extensions',{signal,headers:{'X-Orbit-Session':session}});
   if(!r.ok)throw Error('Отчёт состояния недоступен');
   const batch=await r.json();if(signal.aborted||current!==session)return;
   for(const v of batch){
    try {
     if(v.Lane==='call')window.OrbitCall.receive(v.Data);
     if(v.Lane==='file')window.OrbitFiles.receive(v.Data);
     if(v.Lane==='network'&&ready&&current===session&&!signal.aborted)
       window.orbitNetworkReceive?.(session,v.Data?.payload);
    }catch{err('Некорректное событие расширения')}
   }
  }catch{if(signal.aborted)return;await new Promise(r=>setTimeout(r,350))}
 }
}
window.orbitBridge=(v,x)=>{
 offline=0;
 const t=x.Ext;
 const on=!!(v.Online&&t&&t.Session&&t.Verify&&v.Verify===t.Verify),session=on?t.Session:'';
 const verified=!!(on&&t.LocalOK&&t.RemoteOK);
 const ctx={online:on,session,ready:!!(on&&t.Capable&&!v.Paused),stun:t?.Stun||'',verified,
   paused:!!(verified&&t.Capable&&v.Paused)};
 current=session;ready=ctx.ready&&verified;
 if(loop!==session||!ready){ctrl?.abort();ctrl=null;loop=null}
 window.OrbitFiles.update(ctx);window.OrbitCall.update(ctx);
 if(ready&&!loop){loop=session;ctrl=new AbortController();events(session,ctrl.signal)}
 show('orbitTools',on||!!el('ofSave')&&el('ofSave').dataset.retain==='yes');
 show('trustPair',ctx.ready&&!t.LocalOK);
 el('forgetQueue').disabled=!!v.Paused;
 show('heldArea',on&&!!v.Held);
 if(on){
  put('trustLabel',v.Paused?'Нет входящих данных. В очереди '+v.Queued+' из 16. Ждём до 30 секунд с последнего кадра.':!t.Capable?'Ожидаем поддержку Orbit 3 у собеседника. Для чата достаточно текущей версии.':verified?'Оба участника подтвердили код · файлы и звонки доступны':t.LocalOK?'Ждём подтверждения кода на втором устройстве':'Сверьте все три группы по знакомому каналу. После подтверждения с двух сторон откроются файлы и звонки.');
  if(v.Held){put('heldText','Без подтверждения осталось текстов · '+v.Held);el('restoreQueue').disabled=!ready||v.Paused}
 }else{put('trustLabel','Сеанс завершён')}
};
window.orbitLocalLost=()=>{if(++offline===4)window.orbitBridge({},{})};
window.addEventListener('pagehide',()=>window.orbitBridge({},{}));
})();
