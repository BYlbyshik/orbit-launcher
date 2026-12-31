const test=require('node:test');
const assert=require('node:assert/strict');
const vm=require('node:vm');
const {readFileSync}=require('node:fs');
const {join}=require('node:path');
const source=readFileSync(join(__dirname,'../Transport/screen.js'),'utf8');

function fixture(android=false) {
  const nodes={};
  const node=()=>({append(child){nodes[child.id]=child},setAttribute(){},classList:{contains:()=>false}});
  const root=node(),camera={enabled:true},local={play:async()=>{}};
  const screen={readyState:'live',stop(){this.readyState='ended'}};
  const stream={getVideoTracks:()=>[screen],getTracks:()=>[screen]};
  let settings={encodings:[{}]},timeout;
  const sender={
    track:camera, replaceTrack:async next=>{sender.track=next},
    getParameters:()=>structuredClone(settings),
    setParameters:async next=>{settings=next}
  };
  const call={state:'connected',stream:{},pc:{signalingState:'stable',
    getTransceivers:()=>[{sender,receiver:{track:{kind:'video'}}}]}};
  const native={starts:0,stops:0};
  const ui=vm.runInNewContext(source+'\norbitScreen',{
    OrbitProjection:android?{}:null,
    window:{OrbitMobilePanel:{
      captureProjection:async()=>{native.starts++;return stream;},
      stopProjection:()=>{native.stops++;},
    }},
    local,root,active:call,current:c=>c===call,video:()=>true,track:()=>camera,paint:()=>{},
    canSignal:()=>true,supported:true,el:()=>({...node(),parentElement:root}),
    navigator:{mediaDevices:{getDisplayMedia:async()=>stream}},
    document:{createElement:node,addEventListener(){}},
    setTimeout:f=>{timeout=f;return 1},clearTimeout:()=>{timeout=null}
  });
  return {ui,call,camera,nodes,sender,local,native,params:()=>settings,tick:async()=>{timeout?.();await call.orbitSettings}};
}

test('Android projection uses a user gesture and retires capture with the call',async()=>{
  const {ui,call,nodes,native,params}=fixture(true);
  await nodes.callShare.onclick({isTrusted:false,detail:0});
  assert.equal(native.starts,0);
  await nodes.callShare.onclick({isTrusted:true,detail:0});
  assert.equal(native.starts,1);
  assert.equal(params().encodings[0].maxFramerate,30);
  const started=call.orbitSharing;
  assert.ok(started);
  ui.retire(call);
  assert.equal(native.stops,1);
  assert.equal(started.getVideoTracks()[0].readyState,'ended');
});

test('direct mute suspends only video, sharing restores full 1080/60, unmute restores camera',async()=>{
  const {ui,call,camera,nodes,sender,local,params,tick}=fixture();
  camera.enabled=false;
  ui.camera(call);
  await tick();
  assert.equal(params().encodings[0].active,false);
  assert.equal(local.srcObject,null);
  nodes.shareMode.selectedIndex=2;
  await nodes.callShare.onclick({isTrusted:true,detail:0});
  const enc=params().encodings[0];
  assert.equal(enc.active,true);
  assert.equal(enc.maxFramerate,60);
  assert.equal(enc.maxBitrate,15000000);
  assert.equal(enc.scaleResolutionDownBy,1);
  for (const n of [1,2]) ui.sample(call,[{id:'one',type:'outbound-rtp',kind:'video',frameWidth:1920,
    frameHeight:1080,timestamp:n*1000,framesEncoded:n*60,bytesSent:n*1000000}]);
  assert.match(nodes.shareReading.textContent,/1920 × 1080 · 60 .*8.0/);
  await ui.end(call);
  await tick();
  assert.equal(sender.track,camera);
  assert.equal(params().encodings[0].active,false);
  camera.enabled=true;
  ui.camera(call);
  await tick();
  assert.equal(params().encodings[0].active,true);
  assert.equal(params().encodings[0].maxBitrate,undefined);
  assert.equal(local.srcObject,call.stream);
});

test('rapid mute changes and phone handover do not suspend the replacement source',async()=>{
  const {ui,call,camera,sender,params,tick}=fixture();
  camera.enabled=false;ui.camera(call);
  camera.enabled=true;ui.camera(call);
  await tick();
  assert.equal(params().encodings[0].active,true);
  camera.enabled=false;ui.camera(call);
  const phone=sender.track={enabled:true};
  await ui.phone(call,sender,phone);
  await tick();
  assert.equal(params().encodings[0].active,true);
});
