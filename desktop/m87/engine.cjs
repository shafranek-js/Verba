'use strict';
const {parentPort:port,workerData:mode,Worker}=require('node:worker_threads');
const os=require('node:os'), vm=require('node:vm'), fs=require('node:fs'), path=require('node:path'), z=require('node:zlib');
const hash=require('node:crypto').createHash;
const catalog=require('./catalog.cjs');

function checked(p,expected){
  const b=fs.readFileSync(p);
  if(hash('sha256').update(b).digest('hex').toUpperCase()!==expected) throw Error('asset mismatch');
  return b;
}

const html=checked('index.html','143891207117BDB6078F7EB5966818D5E8E4EB0F9C4638B2A7BF5C7684CBDF2B').toString();
const src=id=>html.split('<script id="'+id+'"')[1].split('>').slice(1).join('>').split('</script>')[0];
const model=(name,id)=>{
  let bytes;
  try{bytes=checked('models/'+name+'.gz',id);}
  catch(err){
    if(!files.includes(name))throw err;
    const envCache=process.env.VERBA_MODEL_CACHE;
    if(typeof envCache==='string' && envCache.length>0 && path.isAbsolute(envCache)){
      const cached=path.join(envCache,name+'.gz');
      if(fs.existsSync(cached)){
        bytes=checked(catalog.assertNoSymlinkInChain(envCache,cached),id);
        return z.gunzipSync(bytes,{maxOutputLength:catalog.MAX_UNPACKED_BYTES});
      }
    }
    bytes=checked('desktop/.local/models/'+name+'.gz',id);
  }
  return z.gunzipSync(bytes,{maxOutputLength:catalog.MAX_UNPACKED_BYTES});
};

function pickWasm(relaxedPath,relaxedHash,basePath,baseHash){
  const relaxed=checked(relaxedPath,relaxedHash);
  if(WebAssembly.validate(relaxed)) return relaxed;
  return checked(basePath,baseHash);
}

const wasm=pickWasm(
  'web/tinyasr-relaxed.wasm','02F5B68C069A71596817992ADFDFEB1657E979B39FDB9463C48ECBEF7ACF1E1D',
  'web/tinyasr.wasm','FEAF674F85B66FF80243397F3C10F103D5EEF92FFAE277490601EA45AF2EB0E7'
);
// Bound total threads across remote + mic workers (<= 4 per channel, <= CPU count / 2 per channel).
const cpuCount=Math.max(1,(os.cpus()||[]).length);
const asrThreads=typeof SharedArrayBuffer==='function'
  ? Math.min(4,Math.max(1,Math.floor(cpuCount/2)))
  : 1;
const mtWasm=asrThreads>1
  ? pickWasm(
      'web/tinyasr-mt-relaxed.wasm','A129BB4E1EB5BEABD3BDF544FC0491C7D3231D2F01AAD5D1273EEB960DC4923F',
      'web/tinyasr-mt.wasm','80207FEE72BEF4B7302531F47707C33529E33C2D49F2E6CB9B9F227E8C91676E'
    )
  : null;

// Bounded Node worker_threads helper executing pinned WASM tasks with shutdown (ctl[6]) and fault (ctl[7]) sentinels.
const NODE_HELPER_CODE=`
'use strict';
const {parentPort}=require('node:worker_threads');
parentPort.on('message',w=>{
  try {
    const e=new WebAssembly.Instance(w.mod,{env:{
      memory:w.memory,
      now:()=>performance.now()/1000,
      parallel_for:()=>{throw new Error('nested parallel step');}
    }}).exports;
    e.__stack_pointer.value=w.top;
    e.__wasm_init_tls(w.tls);
    parentPort.postMessage('up');
    const ctl=w.ctl, runTask=e[w.name+'_web_task'];
    let seen=0;
    for(;;){
      for(let k=0;Atomics.load(ctl,0)===seen;k++) if(k>w.spin) Atomics.wait(ctl,0,seen);
      if(Atomics.load(ctl,6)!==0) break;
      seen=Atomics.load(ctl,0);
      const n=ctl[1], task=ctl[4], ctx=ctl[5];
      for(;;){ const i=Atomics.add(ctl,2,1); if(i>=n) break; runTask(task,ctx,i); }
      Atomics.add(ctl,3,1); Atomics.notify(ctl,3);
    }
  } catch(err){
    if(w && w.ctl){ Atomics.store(w.ctl,7,1); Atomics.notify(w.ctl,3); }
    throw err;
  }
});
`;

// Hardened Node runtime equivalent of index.html's threads-src:
// adds helper crash/exit fault signaling, 5s deadlock watchdog, and guaranteed clean shutdown.
const NODE_THREADS_RUNTIME=`
let MEM, H = 0, ctl, runTask;
const _helpers = [];
const mem = () => new Uint8Array(MEM.buffer);
function str(p) { if (!p) return null; const m = mem(); let e = p; while (m[e]) e++; return new TextDecoder().decode(m.slice(p, e)); }
const SPIN = 2000;
function parallel_for(n, task, ctx) {
  if (Atomics.load(ctl, 7) !== 0) throw new Error("ASR_HELPER_FAULT");
  ctl[1] = n; ctl[4] = task; ctl[5] = ctx; Atomics.store(ctl, 2, 0); Atomics.store(ctl, 3, 0);
  Atomics.add(ctl, 0, 1); Atomics.notify(ctl, 0);
  for (;;) { const i = Atomics.add(ctl, 2, 1); if (i >= n) break; runTask(task, ctx, i); }
  const deadline = performance.now() + 5000;
  for (let k = 0, done; (done = Atomics.load(ctl, 3)) < H; k++) {
    if (Atomics.load(ctl, 7) !== 0) throw new Error("ASR_HELPER_FAULT");
    if (k > SPIN) {
      if (performance.now() > deadline) {
        Atomics.store(ctl, 7, 1);
        throw new Error("ASR_HELPER_TIMEOUT");
      }
      Atomics.wait(ctl, 3, done, 5);
    }
  }
}
async function _shutdownHelpers() {
  if (ctl) {
    Atomics.store(ctl, 6, 1);
    Atomics.add(ctl, 0, 1);
    Atomics.notify(ctl, 0);
  }
  const list = _helpers.splice(0);
  H = 0;
  runTask = null;
  await Promise.allSettled(list.map(w => w.terminate()));
}
async function instantiate(m, name) {
  const now = () => performance.now() / 1000;
  if (m.mt && m.threads > 1 && typeof SharedArrayBuffer === "function" && typeof _spawnHelper === "function") {
    let timeout;
    try {
      MEM = new WebAssembly.Memory({ initial: 1024, maximum: 16384, shared: true });
      ctl = new Int32Array(new SharedArrayBuffer(64));
      const mod = new WebAssembly.Module(m.mt);
      const ex = new WebAssembly.Instance(mod, { env: { memory: MEM, now, parallel_for } }).exports;
      runTask = ex[name + "_web_task"];
      if (!runTask) throw new Error("not a threaded build");
      const STACK = 1 << 20, alloc = ex[name + "_alloc"];
      await new Promise((resolve, reject) => {
        let up = 0, settled = false;
        const fail = err => { if (!settled) { settled = true; reject(err); } };
        timeout = setTimeout(() => fail(new Error("helper startup timed out")), 10000);
        for (let k = 1; k < m.threads; k++) {
          const w = _spawnHelper();
          _helpers.push(w);
          w.on("error", err => {
            Atomics.store(ctl, 7, 1); Atomics.notify(ctl, 3);
            fail(err);
          });
          w.on("exit", code => {
            if (Atomics.load(ctl, 6) === 0) {
              Atomics.store(ctl, 7, 1); Atomics.notify(ctl, 3);
              fail(new Error("helper exited " + code));
            }
          });
          w.once("message", () => {
            if (++up === m.threads - 1 && !settled) { settled = true; resolve(); }
          });
          w.postMessage({ mod, name, memory: MEM, ctl, top: alloc(STACK) + STACK, tls: alloc(ex.__tls_size.value), spin: SPIN });
        }
      });
      H = _helpers.length;
      return ex;
    } catch (err) {
      await _shutdownHelpers();
      ctl = null;
    } finally {
      clearTimeout(timeout);
    }
  }
  const ex = new WebAssembly.Instance(new WebAssembly.Module(m.wasm), { env: { now } }).exports;
  MEM = ex.memory;
  return ex;
}
`;

const shutdownHooks=[];
function makeWorker(id,enableMt){
  let messages=[];
  const ctx={
    performance,TextEncoder,TextDecoder,SharedArrayBuffer,Atomics,WebAssembly,setTimeout,clearTimeout,
    _spawnHelper:enableMt ? ()=>new Worker(NODE_HELPER_CODE,{eval:true}) : null,
    postMessage:m=>messages.push(m)
  };
  vm.runInNewContext(NODE_THREADS_RUNTIME+'\n'+src(id),ctx);
  if(id==='worker-src'){
    vm.runInNewContext(`
      function _verbaContextStatus(){
        return { supported: !!(x && typeof x.tinyasr_session_set_context === "function") };
      }
    `,ctx);
  }
  shutdownHooks.push(()=>ctx._shutdownHelpers());
  const call=async data=>{
    messages=[];
    await ctx.onmessage({data});
    if(messages.some(m=>m.type==='error')) throw Error('ASR');
    return messages;
  };
  call.contextSupported=()=>typeof ctx._verbaContextStatus==='function' ? ctx._verbaContextStatus().supported : false;
  return call;
}
async function shutdownAll(){
  await Promise.allSettled(shutdownHooks.map(fn=>fn()));
}

const asr=makeWorker('worker-src',asrThreads>1);
const lid=mode==='auto' ? makeWorker('lid-src',false) : null;
const files=['en-ru-uk.tzf','pl-cs-sk.tzf'];
const modelHashes=['5215D4E6C90B9C119F1267862D83833BA5B6EA9C28C5DF4EBEFE4265E26F2F53','571550B959E5214DE3D8426DB75CF108EDA63BB532795200C32F0838FBB91849'];
const fixedRoute=mode==='auto' ? null : catalog.resolveFixed(mode);
if(mode!=='auto' && !fixedRoute) throw Error('UNSUPPORTED_LANGUAGE');

// M64 profiled optimum: 80 ms (1280 samples) with mt-relaxed cuts RTF to ~0.45 and max push stall 4.1x (290ms vs 1201ms),
// while always flushing any partial <1280 buffer on gap, uncertain, quiet (auto), or done so zero final words are lost.
const PUSH_BATCH_SAMPLES=1280;
let segment,turn=0,quiet=0,pre=[],preSamples=0,preReanchors=[],lastPartialKey='';

function active(x){
  let energy=0,xx=0,xy=0,yy=0;
  for(let i=1;i<x.length-1;i++){
    const a=x[i],b=x[i-1]+x[i+1];
    energy+=a*a; xx+=a*a; xy+=a*b; yy+=b*b;
  }
  return energy>x.length*0.000006 && xx*yy-xy*xy>0.000001*xx*yy;
}

function wordsToText(words){
  let out='';
  for(const w of words){
    if(!w || typeof w.text!=='string') continue;
    if(w.text==='\n' || w.text==='\n\n'){ out+=w.text; continue; }
    if(out && !w.join && !out.endsWith('\n') && !out.endsWith(' ')) out+=' ';
    out+=w.text;
  }
  return out.trim();
}
function mapSampleMs(s,samplePos,isEnd){
  const clamped=Math.max(0,Math.min(s.totalSamples,samplePos));
  const epochs=s.epochs;
  let e=epochs[0];
  for(let i=1;i<epochs.length;i++){
    const hit=isEnd ? (epochs[i].sampleOff<clamped) : (epochs[i].sampleOff<=clamped);
    if(hit) e=epochs[i];
    else break;
  }
  return e.baseMs+(clamped-e.sampleOff)/16;
}
function createSegment(ch,baseMs,limitMs,minMs){
  return {
    ch,turn:turn++,base:baseMs,minStartMs:minMs,limitMs,maxEndMs:Infinity,
    buf:mode==='auto'?new Float32Array(64000):null,used:0,
    totalSamples:0,
    epochs:[{sampleOff:0,baseMs}],
    reanchors:[],
    pending:[],pendingLen:0,
    lang:undefined,uncertain:false
  };
}
function pruneHistory(s,committedEndSample){
  const keepFrom=committedEndSample-160000;
  if(keepFrom<=0) return;
  if(s.epochs.length>512){
    let idx=0;
    while(idx+1<s.epochs.length && s.epochs[idx+1].sampleOff<=keepFrom) idx++;
    if(idx>0) s.epochs.splice(0,idx);
  }
  if(s.reanchors.length>512){
    let idx=0;
    while(idx<s.reanchors.length && s.reanchors[idx].sampleOff<keepFrom) idx++;
    if(idx>0) s.reanchors.splice(0,idx);
  }
}

let langs,session,channel,seq=0,minStartMs=0,ctxTitle='',ctxTerms='',ctxTermCount=0,ctxSet=false,ctxAppliedSessions=0,ctxSupported=false;
async function send(s,data){
  for(const m of await asr({...data,ch:s.ch})){
    for(const e of m.ev||[]){
      if(e.type!=='commit' && e.type!=='partial') continue;
      const words=e.words||[...(e.open||[]),...(e.tail||[])];
      if(!words.length) continue;
      const text=wordsToText(words);
      if(!text) continue;
      const rawStartSample=Math.max(0,(words[0].start||0)*16000);
      const rawEndSample=Math.max(rawStartSample,(words.at(-1).end||0)*16000);
      let start=Math.max(s.minStartMs||0,Math.round(mapSampleMs(s,rawStartSample,false)));
      let end=Math.max(start,Math.round(mapSampleMs(s,rawEndSample,true)));
      let uncertain=!!s.uncertain;
      if(Number.isFinite(s.maxEndMs)){
        if(start>=s.maxEndMs) continue;
        if(end>s.maxEndMs){
          end=Math.max(start,Math.floor(s.maxEndMs));
          uncertain=true;
        }
      }
      let spannedReanchors=0,timingShiftMs=0;
      for(const r of s.reanchors){
        const spansSample=rawStartSample<r.sampleOff && rawEndSample>r.sampleOff;
        const overlapsMs=!(end<=r.startMs || start>=r.endMs);
        if(spansSample || overlapsMs){
          spannedReanchors++;
          timingShiftMs+=r.shiftMs;
          uncertain=true;
        }
      }
      if(e.type==='partial'){
        const key=`${s.turn}|${start}|${end}|${uncertain?1:0}|${text}`;
        if(key===lastPartialKey) continue;
        lastPartialKey=key;
      }else{
        lastPartialKey='';
      }
      const msg={event:e.type,ch:s.ch,turn:s.turn,lang:s.lang,uncertain,start,end,text};
      if(spannedReanchors>0){
        msg.spannedReanchors=spannedReanchors;
        msg.timingShiftMs=timingShiftMs;
      }
      port.postMessage(msg);
      if(e.type==='commit'){
        s.turn=turn++;
        pruneHistory(s,rawEndSample);
      }
    }
  }
}
async function flushPending(s){
  if(!s.pendingLen) return;
  let chunk;
  if(s.pending.length===1){
    chunk=s.pending[0];
  }else{
    chunk=new Float32Array(s.pendingLen);
    let off=0;
    for(const p of s.pending){ chunk.set(p,off); off+=p.length; }
  }
  const toClear=s.pending;
  s.pending=[];
  s.pendingLen=0;
  await send(s,{type:'audio',x:chunk});
  for(const p of toClear) p.fill(0);
  chunk.fill(0);
}
async function pushAudio(s,x){
  s.pending.push(x);
  s.pendingLen+=x.length;
  if(s.pendingLen>=PUSH_BATCH_SAMPLES) await flushPending(s);
}
async function start(s){
  let lang=mode;
  let file;
  let initial=null;
  if(mode==='auto'){
    initial=s.buf.slice(0,s.used);
    const [{probs}]=await lid({type:'predict',x:initial});
    if(!probs && s.used<=8000){initial.fill(0);return;} // no language guess for unsupported short input
    if(!probs) throw Error('LID');
    const ranked=['en','cs','ru'].map(l=>({lang:l,p:probs[langs.indexOf(l)]})).sort((a,b)=>b.p-a.p);
    lang=ranked[0].lang;
    s.uncertain=s.used<24000 || ranked[0].p<.60 || ranked[0].p-ranked[1].p<.20;
    s.buf.fill(0);
    file=files[['pl','cs','sk'].includes(lang)?1:0];
  }else{
    lang=fixedRoute.canonicalCode;
    file=fixedRoute.pack.modelName;
  }
  s.lang=lang;
  const useCtx=ctxSupported && (ctxTitle.length>0 || ctxTerms.length>0);
  await send(s,useCtx?{type:'start',lang,file,ctxTitle,ctxTerms}:{type:'start',lang,file});
  if(useCtx) ctxAppliedSessions++;
  if(initial){
    await send(s,{type:'audio',x:initial});
    initial.fill(0);
  }
}
async function finish(s){
  if(!s.lang && mode==='auto' && s.used>=4800) await start(s);
  if(s.lang){
    await flushPending(s);
    await send(s,{type:'stop'});
  }
  for(const p of s.pending) p.fill(0);
  s.pending=[]; s.pendingLen=0; lastPartialKey='';
  if(s.buf) s.buf.fill(0);
}
async function consume(m){
  if(m.done){
    if(segment) await finish(segment);
    segment=undefined;
    for(const p of pre) p.x.fill(0);
    pre=[]; preSamples=0; preReanchors=[]; quiet=0; lastPartialKey='';
    if(!(await asr({type:'stop'})).some(m=>m.type==='stopped')) throw Error('drain');
    const appliedCount=ctxAppliedSessions;
    ctxTitle=''; ctxTerms=''; ctxTermCount=0; ctxSet=false; ctxAppliedSessions=0;
    await shutdownAll();
    port.postMessage({event:'done',contextSupported:ctxSupported,contextAppliedSessions:appliedCount});
    return;
  }
  if(m.type==='context'){
    if(ctxSet || seq>0 || segment || pre.length>0) throw Error('Context contract');
    if(typeof m.title!=='string' || typeof m.terms!=='string') throw Error('Context contract');
    if(Buffer.byteLength(m.title,'utf8')>256 || Buffer.byteLength(m.terms,'utf8')>2048) throw Error('Context bounds');
    if(/[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]/.test(m.title) || /[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]/.test(m.terms)) throw Error('Context control');
    ctxTitle=m.title;
    ctxTerms=m.terms;
    ctxTermCount=Number.isInteger(m.termCount)?m.termCount:0;
    ctxSet=true;
    port.postMessage({
      event:'context-ack',
      ch:m.ch,
      supported:ctxSupported,
      applied:ctxSupported && (ctxTitle.length>0 || ctxTerms.length>0),
      termCount:ctxTermCount,
      reason:ctxSupported?null:'CONTEXT_API_UNAVAILABLE'
    });
    return;
  }
  if(m.type==='reanchor'){
    if(!session||session!==m.session||channel!==m.ch||typeof m.startMs!=='number'||typeof m.endMs!=='number'||
       m.endMs<=m.startMs||typeof m.start100ns!=='number'||typeof m.end100ns!=='number'||m.end100ns<=m.start100ns)
      throw Error('Reanchor contract');
    const nextBaseMs=m.end100ns/10000;
    const shiftMs=m.endMs-m.startMs;
    if(segment){
      segment.epochs.push({sampleOff:segment.totalSamples,baseMs:nextBaseMs});
      segment.reanchors.push({sampleOff:segment.totalSamples,startMs:m.startMs,endMs:m.endMs,shiftMs});
    }else if(pre.length>0){
      preReanchors.push({sampleOff:preSamples,baseMs:nextBaseMs,startMs:m.startMs,endMs:m.endMs,shiftMs});
    }
    port.postMessage({event:'reanchor-ack',ch:m.ch});
    return;
  }
  if(m.type==='gap' || m.type==='uncertain'){
    if(!session||session!==m.session||channel!==m.ch||typeof m.startMs!=='number'||typeof m.endMs!=='number'||m.endMs<=m.startMs)
      throw Error('Gap contract');
    if(segment){
      segment.maxEndMs=Math.min(segment.limitMs,m.startMs);
      await finish(segment);
      segment=undefined;
    }
    for(const p of pre) p.x.fill(0);
    pre=[]; preSamples=0; preReanchors=[]; quiet=0; lastPartialKey='';
    minStartMs=Math.max(minStartMs,Math.ceil(m.endMs));
    port.postMessage({event:'gap-flushed',ch:m.ch});
    return;
  }
  session??=m.session;
  channel??=m.ch;
  if(!session||session!==m.session||channel!==m.ch||m.seq!==seq++||m.n!==m.x.length||
     m.endQpc-m.startQpc!==m.n*625) throw Error('Frame contract');
  const pktEndMs=typeof m.endMs==='number'?m.endMs:(m.ms+m.n/16);
  if(mode!=='auto'){
    if(!segment){
      segment=createSegment(m.ch,m.ms,pktEndMs,minStartMs);
      await start(segment);
    }
    segment.limitMs=pktEndMs;
    segment.totalSamples+=m.n;
    await pushAudio(segment,m.x);
    port.postMessage({event:'ack',ch:m.ch});
    return;
  }
  const speech=active(m.x);
  if(!segment){
    pre.push(m); preSamples+=m.n;
    while(preSamples>3200 && pre.length>1){
      const dropped=pre.shift();
      preSamples-=dropped.n;
      dropped.x.fill(0);
      for(const r of preReanchors) r.sampleOff-=dropped.n;
      preReanchors=preReanchors.filter(r=>r.sampleOff>0);
    }
    if(speech){
      segment=createSegment(m.ch,pre[0].ms,pktEndMs,minStartMs);
      for(const r of preReanchors){
        segment.epochs.push({sampleOff:r.sampleOff,baseMs:r.baseMs});
        segment.reanchors.push({sampleOff:r.sampleOff,startMs:r.startMs,endMs:r.endMs,shiftMs:r.shiftMs});
      }
      for(const packet of pre){
        segment.buf.set(packet.x,segment.used);
        segment.used+=packet.n;
        segment.totalSamples+=packet.n;
        packet.x.fill(0);
      }
      pre=[]; preSamples=0; preReanchors=[]; quiet=0;
    }
  }else{
    const s=segment;
    s.limitMs=pktEndMs;
    s.totalSamples+=m.n;
    quiet=speech?0:quiet+m.n;
    if(!s.lang){
      s.buf.set(m.x,s.used); s.used+=m.n;
      m.x.fill(0);
      if(s.used>=44800) await start(s);
    }else await pushAudio(s,m.x);
    if(quiet>=16000){
      await finish(s); segment=undefined;
    }
  }
  port.postMessage({event:'ack',ch:m.ch});
}

(async()=>{
  try {
    if(mode==='auto'){
      const [ready]=await lid({type:'init',wasm,model:model('tinylid.bin','3C5A84E8EF21C8245F07A9FE1F3EA2C0BF1366B2A2DB7ECC26668D491ECF8E79')});
      langs=ready.langs;
      if(!['en','cs','ru'].every(x=>langs.includes(x))) throw Error('languages');
    }
    await asr({type:'init',wasm,mt:mtWasm,threads:asrThreads,vad:model('silero_vad.onnx','4F4FD094F7D05A852D037C5C190C91FD2C0B87047F4F788DA63AD7322E7FBC13')});
    let packProvenance=null;
    if(mode==='auto'){
      for(const i of [0,1]){
        const [reply]=await asr({type:'model',file:files[i],buf:model(files[i],modelHashes[i])});
        if(reply.type!=='loaded') throw Error('model');
      }
    }else{
      const verified=catalog.readAndVerifyPack(fixedRoute.pack);
      const [reply]=await asr({type:'model',file:fixedRoute.pack.modelName,buf:verified.raw});
      if(reply.type!=='loaded') throw Error('model');
      packProvenance={file:fixedRoute.pack.file,sha256:fixedRoute.pack.sha256,format:verified.format,engineAbi:catalog.ENGINE_ABI,isBaseline:fixedRoute.pack.isBaseline};
    }
    let chain=Promise.resolve();
    port.on('message',m=>{
      chain=chain.then(()=>consume(m)).catch(async err=>{
        await shutdownAll();
        throw err;
      });
    });
    ctxSupported=asr.contextSupported();
    port.postMessage({event:'ready',pack:packProvenance,contextSupported:ctxSupported});
  } catch(err){
    await shutdownAll();
    throw err;
  }
})();
