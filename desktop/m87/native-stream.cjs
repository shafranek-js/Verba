'use strict';
// Private stdin only. Never load external code or write a transcript file.
const {Worker}=require('node:worker_threads');
const {createInterface}=require('node:readline');
const path=require('node:path');

const SAMPLE_RATE_HZ=16000;
const MIN_SUPPORTED_DEVICE_RATE_HZ=8000;
const MAX_SUPPORTED_DEVICE_RATE_HZ=384000;
const QPC_UNITS_PER_SECOND=10000000n;
const UNITS_PER_SAMPLE=625n;
const MAX_PACKET_SAMPLES=1600;
const MAX_SAFE_INT=BigInt(Number.MAX_SAFE_INTEGER);
const KNOWN_FLAGS_MASK=0x7;
const NORMAL_STEP_TOL_100NS=200000n;
const MAX_TIMING_WARNING_STEP_100NS=500000n;
const MAX_UNVERIFIED_STEP_100NS=500000n;
const REANCHOR_THRESHOLD_100NS=500000n;
const MAX_SINGLE_GAP_SAMPLES=800n;
const GAP_CORROB_TOL_100NS=200000n;
const MAX_RESIDUAL_100NS=1000000n;
const ROLLING_WINDOW_100NS=600000000n;
const MAX_GAP_SAMPLES_ROLLING_60S=1600n;
const MAX_UNVERIFIED_100NS_ROLLING_60S=1000000n;
const MAX_GAP_EVENTS_ROLLING_60S=3;
const REANCHOR_BURST_WINDOW_100NS=100000000n;
const MAX_REANCHOR_BURST_100NS=5500000n;
const MAX_REANCHOR_BURST_EVENTS=9;
const MAX_REANCHOR_SUSTAINED_EVENTS_60S=55;
const WARMUP_FLOOR_60S_100NS=3600000n;
const MAX_STEADY_RATE_PPM=50000n;
const MAX_INTERVAL_RATE_PPM=80000n;
const MAX_LOCAL_BURST_RATE_PPM=60000n;
const MAX_RATE_STEP_CHANGE_PPM=20000n;
const MAX_EXCESS_BURST_100NS=1800000n;
const MAX_EXCESS_SUSTAINED_60S_100NS=3600000n;
const MAX_INITIAL_SKEW_100NS=20000000n;
const STARTUP_PROBE_PACKETS=3;
const MAX_DETAILED_INTERVALS_PER_CHANNEL=128;

function absBig(x){return x<0n?-x:x;}
function minBig(a,b){return a<b?a:b;}
function maxBig(a,b){return a>b?a:b;}
function toMsBig(t100ns){return Number((t100ns+5000n)/10000n);}
function isSupportedDeviceRate(r){
  return Number.isSafeInteger(r) && r>=MIN_SUPPORTED_DEVICE_RATE_HZ && r<=MAX_SUPPORTED_DEVICE_RATE_HZ;
}
function parseUint(v){
  if(typeof v==='bigint') return v>=0n?v:null;
  if(typeof v==='number') return Number.isSafeInteger(v) && v>=0 ? BigInt(v) : null;
  if(typeof v==='string' && /^\d+$/.test(v)) return BigInt(v);
  return null;
}
function roundDivBig(num,denom){
  const adj=num>=0n ? num+denom/2n : num-denom/2n;
  return adj/denom;
}
function nativeFramesTo100ns(relNativeFrames,rateHzBig){
  return (relNativeFrames*QPC_UNITS_PER_SECOND+rateHzBig/2n)/rateHzBig;
}
function delivered16kToNativeFrames(samples16kBig,rateHzBig){
  return (samples16kBig*rateHzBig+8000n)/16000n;
}

function isGapCorroborated(stepErr,expectedGap100ns){
  if(expectedGap100ns<=0n || stepErr<=0n) return false;
  const maxDiscrepancy=minBig(GAP_CORROB_TOL_100NS,expectedGap100ns/2n);
  return absBig(stepErr-expectedGap100ns)<=maxDiscrepancy;
}

function createClock(channel,sampleRateHz=SAMPLE_RATE_HZ,devicePositionRateHz=SAMPLE_RATE_HZ,mixSampleRateHz=null){
  return {
    channel,sampleRateHz,devicePositionRateHz,mixSampleRateHz,mode:'device-qpc',initialized:false,
    d0:0n,dPrev:0n,segStartPos:0n,t0:0n,tPrev:0n,nPrev:0n,
    expectedSeq:0,totalSamples:0n,segDeliveredSamples:0n,
    recentGaps:[],gapCount:0,timingWarningCount:0,totalAcceptedGapSamples:0n
  };
}

function createQpcOnlyClock(channel,sampleRateHz=SAMPLE_RATE_HZ){
  return {
    channel,sampleRateHz,devicePositionRateHz:0,mixSampleRateHz:null,mode:'qpc-only',initialized:false,
    t0:0n,tPrev:0n,nPrev:0n,
    expectedSeq:0,totalSamples:0n,epochBase100ns:0n,epochSamples:0n,lastReanchorSample100ns:0n,
    totalUnverifiedJump100ns:0n,totalReanchor100ns:0n,totalExcessReanchor100ns:0n,
    rateLocked:false,learnedRatePpm:0n,warmupRate1:0n,warmupRate2:0n,maxIntervalRatePpm:0n,
    recentJumps:[],recentReanchors:[],uncertainCount:0,reanchorCount:0
  };
}

function failOutcome(clock,code,seq,n,flags,tsValid,stepErr=null,qpcDrift=null,dGap=null,residual=null,priorGaps=null,totalAcceptedGapSamples=null,priorReanchors=null,totalReanchorMs=null){
  return {
    kind:'FAULT',
    relativeDevicePos:0,
    deviceTimeline100ns:0,
    stepError100ns:stepErr===null?null:Number(stepErr),
    qpcDrift100ns:qpcDrift===null?null:Number(qpcDrift),
    residual100ns:residual===null?null:Number(residual),
    deviceGapSamples:dGap===null?0:Number(dGap),
    gapStartFrame:null,
    gapEndFrame:null,
    gapStart100ns:null,
    gapEnd100ns:null,
    uncertainStart100ns:null,
    uncertainEnd100ns:null,
    uncertainKind:null,
    uncertainReason:null,
    fault:{
      channel:clock.channel,code,sequence:seq,samples:n,flags,
      timestampValid:tsValid,
      stepError100ns:stepErr===null?null:Number(stepErr),
      drift100ns:qpcDrift===null?null:Number(qpcDrift),
      deviceGapSamples:dGap===null?null:Number(dGap),
      residual100ns:residual===null?null:Number(residual),
      priorGaps,
      totalAcceptedGapSamples:totalAcceptedGapSamples===null?null:Number(totalAcceptedGapSamples),
      clockMode:clock.mode,
      devicePositionRateHz:clock.devicePositionRateHz,
      mixSampleRateHz:clock.mixSampleRateHz,
      priorReanchors,
      totalReanchorMs
    }
  };
}

function validateCommonHeader(clock,pkt,relativeQpc){
  const seq=pkt.seq, n=pkt.n, flags=pkt.flags;
  const rate=pkt.rate??clock.sampleRateHz;
  if(rate!==SAMPLE_RATE_HZ || clock.sampleRateHz!==SAMPLE_RATE_HZ ||
     QPC_UNITS_PER_SECOND%BigInt(rate)!==0n || QPC_UNITS_PER_SECOND/BigInt(rate)!==UNITS_PER_SAMPLE)
    return {fault:failOutcome(clock,'UNSUPPORTED_RATE',seq,n,flags,false)};

  if(!Number.isInteger(n)||n<=0) return {fault:failOutcome(clock,'PACKET_EMPTY',seq,n,flags,false)};
  if(n>MAX_PACKET_SAMPLES) return {fault:failOutcome(clock,'PACKET_OVERSIZE',seq,n,flags,false)};

  if(!Number.isInteger(flags)||flags<0||(flags & ~KNOWN_FLAGS_MASK)!==0)
    return {fault:failOutcome(clock,'FLAGS_UNKNOWN',seq,n,flags,false)};
  if((flags & 4)!==0)
    return {fault:failOutcome(clock,'TIMESTAMP_ERROR',seq,n,flags,false)};

  const rawQpc=pkt.qpc100ns;
  if(typeof rawQpc!=='number' && typeof rawQpc!=='bigint')
    return {fault:failOutcome(clock,'TIMESTAMP_RANGE',seq,n,flags,false)};
  let at;
  if(typeof rawQpc==='bigint'){
    if(!relativeQpc && rawQpc===0n) return {fault:failOutcome(clock,'TIMESTAMP_ZERO',seq,n,flags,false)};
    if(rawQpc<0n) return {fault:failOutcome(clock,relativeQpc?'ANCHOR_INVALID':'TIMESTAMP_RANGE',seq,n,flags,false)};
    if(rawQpc>MAX_SAFE_INT) return {fault:failOutcome(clock,'TIMESTAMP_RANGE',seq,n,flags,false)};
    at=rawQpc;
  }else{
    if(!Number.isFinite(rawQpc) || !Number.isInteger(rawQpc))
      return {fault:failOutcome(clock,'TIMESTAMP_RANGE',seq,n,flags,false)};
    if(!relativeQpc && rawQpc===0) return {fault:failOutcome(clock,'TIMESTAMP_ZERO',seq,n,flags,false)};
    if(rawQpc<0) return {fault:failOutcome(clock,relativeQpc?'ANCHOR_INVALID':'TIMESTAMP_RANGE',seq,n,flags,false)};
    if(!Number.isSafeInteger(rawQpc)) return {fault:failOutcome(clock,'TIMESTAMP_RANGE',seq,n,flags,false)};
    at=BigInt(rawQpc);
  }

  if(!Number.isSafeInteger(seq) || seq!==clock.expectedSeq)
    return {fault:failOutcome(clock,'SEQUENCE_MISMATCH',seq,n,flags,true)};

  if(seq>0 && (flags & 1)!==0)
    return {fault:failOutcome(clock,'DATA_DISCONTINUITY',seq,n,flags,true)};

  return {seq,n,bn:BigInt(n),flags,at};
}

function classifyPacket(clock,pkt,options={}){
  if(!isSupportedDeviceRate(clock.devicePositionRateHz))
    return failOutcome(clock,'UNSUPPORTED_RATE',pkt.seq,pkt.n,pkt.flags,false);

  const relativeQpc=!!options.relativeQpc;
  const h=validateCommonHeader(clock,pkt,relativeQpc);
  if(h.fault) return h.fault;
  const {seq,n,bn,flags,at}=h;

  const devicePos=parseUint(pkt.devicePosition);
  if(devicePos===null)
    return failOutcome(clock,'DEVICE_POSITION_RANGE',seq,n,flags,true);

  const devRate=BigInt(clock.devicePositionRateHz);

  if(!clock.initialized){
    if(relativeQpc && devicePos!==0n)
      return failOutcome(clock,'DEVICE_POSITION_RANGE',seq,n,flags,true);
    clock.initialized=true;
    clock.d0=devicePos;
    clock.dPrev=devicePos;
    clock.segStartPos=devicePos;
    clock.nPrev=bn;
    clock.t0=at;
    clock.tPrev=at;
    clock.totalSamples=bn;
    clock.segDeliveredSamples=bn;
    clock.expectedSeq=1;
    return {
      kind:'CONTINUE',relativeDevicePos:0,deviceTimeline100ns:0,
      stepError100ns:null,qpcDrift100ns:null,residual100ns:0,
      deviceGapSamples:0,gapStartFrame:null,gapEndFrame:null,gapStart100ns:null,gapEnd100ns:null,
      uncertainStart100ns:null,uncertainEnd100ns:null,uncertainKind:null,uncertainReason:null,fault:null
    };
  }

  const stepErr=(at-clock.tPrev)-clock.nPrev*UNITS_PER_SAMPLE;
  const qpcDrift=(at-clock.t0)-clock.totalSamples*UNITS_PER_SAMPLE;

  if(at<=clock.tPrev)
    return failOutcome(clock,'TIMESTAMP_NONMONOTONIC',seq,n,flags,true,stepErr,qpcDrift);

  if(devicePos===clock.dPrev)
    return failOutcome(clock,'DEVICE_POSITION_STALLED',seq,n,flags,true,stepErr,qpcDrift,-clock.nPrev);
  if(devicePos<clock.dPrev){
    const segExp=clock.segStartPos+delivered16kToNativeFrames(clock.segDeliveredSamples,devRate);
    const back16k=roundDivBig(-((segExp-devicePos)*16000n),devRate);
    return failOutcome(clock,'DEVICE_POSITION_BACKWARD',seq,n,flags,true,stepErr,qpcDrift,back16k);
  }

  const uRelPos=devicePos-clock.d0;
  if(uRelPos>MAX_SAFE_INT)
    return failOutcome(clock,'DEVICE_POSITION_RANGE',seq,n,flags,true,stepErr,qpcDrift);

  const uSegRelPos=devicePos-clock.segStartPos;
  const cumDiffNum=uSegRelPos*16000n-clock.segDeliveredSamples*devRate;
  const roundTol=(devRate%16000n===0n) ? 0n : devRate;

  if(cumDiffNum<-roundTol){
    const overlap16k=roundDivBig(cumDiffNum,devRate);
    return failOutcome(clock,'DEVICE_POSITION_OVERLAP',seq,n,flags,true,stepErr,qpcDrift,overlap16k);
  }

  const deviceTimeline100ns=nativeFramesTo100ns(uRelPos,devRate);
  if(deviceTimeline100ns>MAX_SAFE_INT)
    return failOutcome(clock,'CLOCK_OVERFLOW',seq,n,flags,true,stepErr,qpcDrift);
  const residual=(at-clock.t0)-deviceTimeline100ns;

  if(cumDiffNum<=roundTol){
    if(absBig(residual)>MAX_RESIDUAL_100NS)
      return failOutcome(clock,'QPC_RESIDUAL',seq,n,flags,true,stepErr,qpcDrift,0n,residual);
    if(stepErr>=-NORMAL_STEP_TOL_100NS && stepErr<=NORMAL_STEP_TOL_100NS){
      commitContiguous(clock,devicePos,bn,at);
      return {
        kind:'CONTINUE',relativeDevicePos:Number(uRelPos),deviceTimeline100ns:Number(deviceTimeline100ns),
        stepError100ns:Number(stepErr),qpcDrift100ns:Number(qpcDrift),residual100ns:Number(residual),
        deviceGapSamples:0,gapStartFrame:null,gapEndFrame:null,gapStart100ns:null,gapEnd100ns:null,
        uncertainStart100ns:null,uncertainEnd100ns:null,uncertainKind:null,uncertainReason:null,fault:null
      };
    }
    if(stepErr>NORMAL_STEP_TOL_100NS && stepErr<=MAX_TIMING_WARNING_STEP_100NS){
      clock.timingWarningCount++;
      commitContiguous(clock,devicePos,bn,at);
      return {
        kind:'CONTINUE_WITH_TIMING_WARNING',relativeDevicePos:Number(uRelPos),deviceTimeline100ns:Number(deviceTimeline100ns),
        stepError100ns:Number(stepErr),qpcDrift100ns:Number(qpcDrift),residual100ns:Number(residual),
        deviceGapSamples:0,gapStartFrame:null,gapEndFrame:null,gapStart100ns:null,gapEnd100ns:null,
        uncertainStart100ns:null,uncertainEnd100ns:null,uncertainKind:null,uncertainReason:null,fault:null
      };
    }
    return failOutcome(clock,'QPC_STEP',seq,n,flags,true,stepErr,qpcDrift,0n,residual);
  }

  let dGap16k=roundDivBig(cumDiffNum,devRate);
  if(dGap16k<=0n) dGap16k=1n;
  if(dGap16k>MAX_SAFE_INT)
    return failOutcome(clock,'GAP_TOO_LARGE',seq,n,flags,true,stepErr,qpcDrift);
  const expectedGap100ns=roundDivBig(cumDiffNum*UNITS_PER_SAMPLE,devRate);

  if(!isGapCorroborated(stepErr,expectedGap100ns))
    return failOutcome(clock,'GAP_INCOHERENT',seq,n,flags,true,stepErr,qpcDrift,dGap16k,residual);
  if(dGap16k>MAX_SINGLE_GAP_SAMPLES)
    return failOutcome(clock,'GAP_TOO_LARGE',seq,n,flags,true,stepErr,qpcDrift,dGap16k,residual);
  if(absBig(residual)>MAX_RESIDUAL_100NS)
    return failOutcome(clock,'QPC_RESIDUAL',seq,n,flags,true,stepErr,qpcDrift,dGap16k,residual);

  const segStartRel=clock.segStartPos-clock.d0;
  const gapStart100ns=nativeFramesTo100ns(segStartRel,devRate)+clock.segDeliveredSamples*UNITS_PER_SAMPLE;
  let gapEnd100ns=deviceTimeline100ns;
  if(gapEnd100ns<=gapStart100ns) gapEnd100ns=gapStart100ns+expectedGap100ns;

  const expectedNativeRel=segStartRel+delivered16kToNativeFrames(clock.segDeliveredSamples,devRate);
  const gapEndNativeRel=uRelPos;

  const cutoff=gapEnd100ns-ROLLING_WINDOW_100NS;
  clock.recentGaps=clock.recentGaps.filter(g=>g.end100ns>cutoff);
  let windowSamples=0n;
  for(const g of clock.recentGaps) windowSamples+=g.samples16k;
  if(clock.recentGaps.length+1>MAX_GAP_EVENTS_ROLLING_60S || windowSamples+dGap16k>MAX_GAP_SAMPLES_ROLLING_60S)
    return failOutcome(clock,'GAP_BUDGET_EXCEEDED',seq,n,flags,true,stepErr,qpcDrift,dGap16k,residual,
      clock.gapCount,clock.totalAcceptedGapSamples);

  clock.recentGaps.push({end100ns:gapEnd100ns,samples16k:dGap16k});
  clock.gapCount++;
  clock.totalAcceptedGapSamples+=dGap16k;
  commitAfterGap(clock,devicePos,bn,at);
  return {
    kind:'CONTINUE_WITH_GAP',relativeDevicePos:Number(uRelPos),deviceTimeline100ns:Number(deviceTimeline100ns),
    stepError100ns:Number(stepErr),qpcDrift100ns:Number(qpcDrift),residual100ns:Number(residual),
    deviceGapSamples:Number(dGap16k),gapStartFrame:Number(expectedNativeRel),gapEndFrame:Number(gapEndNativeRel),
    gapStart100ns:Number(gapStart100ns),gapEnd100ns:Number(gapEnd100ns),
    uncertainStart100ns:null,uncertainEnd100ns:null,uncertainKind:null,uncertainReason:null,fault:null
  };
}

function classifyQpcOnlyPacket(clock,pkt,options={}){
  const relativeQpc=!!options.relativeQpc;
  const h=validateCommonHeader(clock,pkt,relativeQpc);
  if(h.fault) return h.fault;
  const {seq,n,bn,flags,at}=h;

  const devicePos=parseUint(pkt.devicePosition);
  if(devicePos===null || devicePos!==0n)
    return failOutcome(clock,'DEVICE_POSITION_INCONSISTENT',seq,n,flags,true);

  if(!clock.initialized){
    clock.initialized=true;
    clock.t0=at;
    clock.tPrev=at;
    clock.nPrev=bn;
    clock.totalSamples=bn;
    clock.epochBase100ns=0n;
    clock.epochSamples=bn;
    clock.expectedSeq=1;
    return {
      kind:'CONTINUE',relativeDevicePos:0,deviceTimeline100ns:0,
      stepError100ns:null,qpcDrift100ns:null,residual100ns:0,
      deviceGapSamples:0,gapStartFrame:null,gapEndFrame:null,gapStart100ns:null,gapEnd100ns:null,
      uncertainStart100ns:null,uncertainEnd100ns:null,uncertainKind:null,uncertainReason:null,fault:null
    };
  }

  const stepErr=(at-clock.tPrev)-clock.nPrev*UNITS_PER_SAMPLE;
  const qpcDrift=(at-clock.t0)-clock.totalSamples*UNITS_PER_SAMPLE;
  if(at<=clock.tPrev)
    return failOutcome(clock,'TIMESTAMP_NONMONOTONIC',seq,n,flags,true,stepErr,qpcDrift);

  const prevTimelineEnd100ns=clock.epochBase100ns+clock.epochSamples*UNITS_PER_SAMPLE;
  const epochResidual=(at-clock.t0)-prevTimelineEnd100ns;

  if(stepErr>=-NORMAL_STEP_TOL_100NS && stepErr<=NORMAL_STEP_TOL_100NS){
    if(epochResidual<-MAX_RESIDUAL_100NS || epochResidual>MAX_RESIDUAL_100NS)
      return failOutcome(clock,'QPC_DRIFT',seq,n,flags,true,stepErr,qpcDrift,null,epochResidual);

    if(epochResidual>REANCHOR_THRESHOLD_100NS){
      const shift100ns=epochResidual;
      const newEpochBase=prevTimelineEnd100ns+shift100ns;
      const prevSampleElapsed100ns=clock.totalSamples*UNITS_PER_SAMPLE;
      const deltaSample100ns=prevSampleElapsed100ns-clock.lastReanchorSample100ns;
      if(deltaSample100ns<=0n)
        return failOutcome(clock,'QPC_REANCHOR_BUDGET_EXCEEDED',seq,n,flags,true,stepErr,qpcDrift,null,epochResidual,
          clock.uncertainCount,null,clock.reanchorCount,toMsBig(clock.totalReanchor100ns));

      const intervalRatePpm=(shift100ns*1000000n+deltaSample100ns/2n)/deltaSample100ns;
      if(intervalRatePpm>MAX_INTERVAL_RATE_PPM)
        return failOutcome(clock,'QPC_REANCHOR_BUDGET_EXCEEDED',seq,n,flags,true,stepErr,qpcDrift,null,epochResidual,
          clock.uncertainCount,null,clock.reanchorCount,toMsBig(clock.totalReanchor100ns));

      const refRatePpm=clock.rateLocked ? clock.learnedRatePpm : MAX_STEADY_RATE_PPM;
      const expectedShift100ns=(deltaSample100ns*refRatePpm+500000n)/1000000n;
      const excess100ns=shift100ns>expectedShift100ns ? (shift100ns-expectedShift100ns) : 0n;

      const burstCutoff=newEpochBase-REANCHOR_BURST_WINDOW_100NS;
      const sustainedCutoff=newEpochBase-ROLLING_WINDOW_100NS;
      clock.recentReanchors=clock.recentReanchors.filter(r=>r.end100ns>sustainedCutoff);

      let burstCount=0, sustainedCount=clock.recentReanchors.length;
      let burstSum=0n, sustainedSum=0n, burstExcessSum=0n, sustainedExcessSum=0n;
      let oldestBurstSampleEnd=-1n, oldestBurstShift=0n;
      for(const r of clock.recentReanchors){
        sustainedSum+=r.shift100ns;
        sustainedExcessSum+=r.excess100ns;
        if(r.end100ns>burstCutoff){
          if(burstCount===0){ oldestBurstSampleEnd=r.sampleEnd100ns; oldestBurstShift=r.shift100ns; }
          burstCount++;
          burstSum+=r.shift100ns;
          burstExcessSum+=r.excess100ns;
        }
      }

      if(burstCount>=3){
        const spanSample=prevSampleElapsed100ns-oldestBurstSampleEnd;
        const spanShift=burstSum+shift100ns-oldestBurstShift;
        if(spanSample<=0n || (spanShift*1000000n+spanSample/2n)/spanSample>MAX_LOCAL_BURST_RATE_PPM)
          return failOutcome(clock,'QPC_REANCHOR_BUDGET_EXCEEDED',seq,n,flags,true,stepErr,qpcDrift,null,epochResidual,
            clock.uncertainCount,null,clock.reanchorCount,toMsBig(clock.totalReanchor100ns));
      }

      const elapsedWindow=minBig(newEpochBase,ROLLING_WINDOW_100NS);
      const sustainedCap=maxBig(WARMUP_FLOOR_60S_100NS,elapsedWindow/20n);

      if(burstCount+1>MAX_REANCHOR_BURST_EVENTS ||
         burstSum+shift100ns>MAX_REANCHOR_BURST_100NS ||
         burstExcessSum+excess100ns>MAX_EXCESS_BURST_100NS ||
         sustainedCount+1>MAX_REANCHOR_SUSTAINED_EVENTS_60S ||
         sustainedSum+shift100ns>sustainedCap ||
         sustainedExcessSum+excess100ns>MAX_EXCESS_SUSTAINED_60S_100NS)
        return failOutcome(clock,'QPC_REANCHOR_BUDGET_EXCEEDED',seq,n,flags,true,stepErr,qpcDrift,null,epochResidual,
          clock.uncertainCount,null,clock.reanchorCount,toMsBig(clock.totalReanchor100ns));

      clock.recentReanchors.push({end100ns:newEpochBase,sampleEnd100ns:prevSampleElapsed100ns,shift100ns,excess100ns});
      clock.lastReanchorSample100ns=prevSampleElapsed100ns;
      clock.reanchorCount++;
      clock.totalReanchor100ns+=shift100ns;
      clock.totalExcessReanchor100ns+=excess100ns;
      if(intervalRatePpm>clock.maxIntervalRatePpm) clock.maxIntervalRatePpm=intervalRatePpm;

      const clampedRate=minBig(MAX_STEADY_RATE_PPM,intervalRatePpm);
      if(clock.reanchorCount===1){
        clock.warmupRate1=clampedRate;
        clock.learnedRatePpm=clampedRate;
      }else if(clock.reanchorCount===2){
        clock.warmupRate2=clampedRate;
        clock.learnedRatePpm=(clock.warmupRate1+clock.warmupRate2)/2n;
      }else if(clock.reanchorCount===3){
        clock.learnedRatePpm=(clock.warmupRate1<clock.warmupRate2/2n)
          ? (clock.warmupRate2+clampedRate)/2n
          : (clock.warmupRate1+clock.warmupRate2+clampedRate)/3n;
        clock.rateLocked=true;
      }else if(deltaSample100ns<=REANCHOR_BURST_WINDOW_100NS && intervalRatePpm<=clock.learnedRatePpm+MAX_RATE_STEP_CHANGE_PPM){
        clock.learnedRatePpm=(clock.learnedRatePpm*7n+clampedRate)/8n;
      }

      commitQpcNewEpoch(clock,newEpochBase,bn,at);
      return {
        kind:'CONTINUE_WITH_UNCERTAIN_INTERVAL',relativeDevicePos:0,deviceTimeline100ns:Number(newEpochBase),
        stepError100ns:Number(stepErr),qpcDrift100ns:Number(qpcDrift),residual100ns:0,
        deviceGapSamples:0,gapStartFrame:null,gapEndFrame:null,gapStart100ns:null,gapEnd100ns:null,
        uncertainStart100ns:Number(prevTimelineEnd100ns),uncertainEnd100ns:Number(newEpochBase),
        uncertainKind:'qpc_epoch_reanchor',uncertainReason:'QPC_DRIFT_REANCHOR',fault:null
      };
    }

    commitQpcSameEpoch(clock,bn,at);
    return {
      kind:'CONTINUE',relativeDevicePos:0,deviceTimeline100ns:Number(prevTimelineEnd100ns),
      stepError100ns:Number(stepErr),qpcDrift100ns:Number(qpcDrift),residual100ns:Number(epochResidual),
      deviceGapSamples:0,gapStartFrame:null,gapEndFrame:null,gapStart100ns:null,gapEnd100ns:null,
      uncertainStart100ns:null,uncertainEnd100ns:null,uncertainKind:null,uncertainReason:null,fault:null
    };
  }

  if(stepErr>NORMAL_STEP_TOL_100NS && stepErr<=MAX_UNVERIFIED_STEP_100NS){
    const newStart=prevTimelineEnd100ns+stepErr;
    const adjustedResidual=(at-clock.t0)-newStart;
    if(absBig(adjustedResidual)>MAX_RESIDUAL_100NS)
      return failOutcome(clock,'QPC_DRIFT',seq,n,flags,true,stepErr,qpcDrift,null,adjustedResidual);
    const cutoff=newStart-ROLLING_WINDOW_100NS;
    clock.recentJumps=clock.recentJumps.filter(j=>j.end100ns>cutoff);
    let win=0n;
    for(const j of clock.recentJumps) win+=j.step100ns;
    if(clock.recentJumps.length+1>MAX_GAP_EVENTS_ROLLING_60S || win+stepErr>MAX_UNVERIFIED_100NS_ROLLING_60S)
      return failOutcome(clock,'GAP_BUDGET_EXCEEDED',seq,n,flags,true,stepErr,qpcDrift,null,adjustedResidual,
        clock.uncertainCount,null,clock.reanchorCount,toMsBig(clock.totalReanchor100ns));
    clock.recentJumps.push({end100ns:newStart,step100ns:stepErr});
    clock.uncertainCount++;
    clock.totalUnverifiedJump100ns+=stepErr;
    commitQpcNewEpoch(clock,newStart,bn,at);
    return {
      kind:'CONTINUE_WITH_UNCERTAIN_INTERVAL',relativeDevicePos:0,deviceTimeline100ns:Number(newStart),
      stepError100ns:Number(stepErr),qpcDrift100ns:Number(qpcDrift),residual100ns:Number(adjustedResidual),
      deviceGapSamples:0,gapStartFrame:null,gapEndFrame:null,gapStart100ns:null,gapEnd100ns:null,
      uncertainStart100ns:Number(prevTimelineEnd100ns),uncertainEnd100ns:Number(newStart),
      uncertainKind:'unverified_qpc_step',uncertainReason:'QPC_STEP_UNVERIFIED',fault:null
    };
  }

  return failOutcome(clock,'QPC_STEP',seq,n,flags,true,stepErr,qpcDrift,null,epochResidual);
}

function commitContiguous(clock,devicePos,bn,at){
  clock.dPrev=devicePos;
  clock.nPrev=bn;
  clock.tPrev=at;
  clock.totalSamples+=bn;
  clock.segDeliveredSamples+=bn;
  clock.expectedSeq++;
}

function commitAfterGap(clock,devicePos,bn,at){
  clock.dPrev=devicePos;
  clock.segStartPos=devicePos;
  clock.nPrev=bn;
  clock.tPrev=at;
  clock.totalSamples+=bn;
  clock.segDeliveredSamples=bn;
  clock.expectedSeq++;
}

function commitQpcSameEpoch(clock,bn,at){
  clock.tPrev=at;
  clock.nPrev=bn;
  clock.totalSamples+=bn;
  clock.epochSamples+=bn;
  clock.expectedSeq++;
}

function commitQpcNewEpoch(clock,newEpochBase,bn,at){
  clock.tPrev=at;
  clock.nPrev=bn;
  clock.totalSamples+=bn;
  clock.epochBase100ns=newEpochBase;
  clock.epochSamples=bn;
  clock.expectedSeq++;
}

if(require.main!==module){
  module.exports={
    SAMPLE_RATE_HZ,UNITS_PER_SAMPLE,MAX_INITIAL_SKEW_100NS,
    createClock,createQpcOnlyClock,classifyPacket,classifyQpcOnlyPacket,isGapCorroborated,
    nativeFramesTo100ns,delivered16kToNativeFrames,toMsBig
  };
  return;
}

const catalog=require('./catalog.cjs');
const mode=process.argv[2], session=process.env.VERBA_FIXTURE_SESSION;
if(!session || (mode!=='auto' && !catalog.resolveFixed(mode))) process.exit(2);
let packProvenance=null,contextSupported=false,contextAppliedTotal=0,contextReceived=false,contextAcked=0;
let ready=0,done=0,ending=false,announced=false,announcedTime=0,announcedUtc='',drain,peak=0,failed=false;
const created=performance.now();
const emit=m=>process.stdout.write(JSON.stringify(m)+'\n');
function fail(code){
  if(failed) return;
  failed=true;
  emit({event:'error',code});
  process.exit(1);
}
process.on('uncaughtException',()=>fail('ENGINE_FAILED'));

const states=['remote','mic'].map(ch=>({
  ch,worker:new Worker(path.join(__dirname,'engine.cjs'),{workerData:mode}),
  clock:null,modeInfo:null,
  frames:0,samples:0,pending:0,peakQueue:0,driftMs:0,rawDriftMs:0,silent:true,
  dropped:0,discontinuities:0,gaps:0,uncertainIntervals:0,reanchors:0,reanchorMs:0,
  timingWarnings:0,timelineMs:0,
  detailedEmitted:0,
  diag:{hasSteps:false,reanchorCount:0,totalReanchorMs:0,unverifiedJumpCount:0,totalUnverifiedJumpMs:0,
    minStepError100ns:0,maxStepError100ns:0,maxRawDrift100ns:0,finalRawDrift100ns:0,detailedIntervalsTruncated:0},
  firstRelQpc:null,pendingGap:null,pendingUncertain:null,pendingTiming:null
}));

function diagSummary(s){
  const isQpc=s.clock && s.clock.mode==='qpc-only';
  return {
    reanchorCount:s.diag.reanchorCount,
    totalReanchorMs:s.diag.totalReanchorMs,
    unverifiedJumpCount:s.diag.unverifiedJumpCount,
    totalUnverifiedJumpMs:s.diag.totalUnverifiedJumpMs,
    minStepError100ns:s.diag.hasSteps?s.diag.minStepError100ns:0,
    maxStepError100ns:s.diag.hasSteps?s.diag.maxStepError100ns:0,
    maxRawDrift100ns:s.diag.maxRawDrift100ns,
    finalRawDrift100ns:s.diag.finalRawDrift100ns,
    detailedIntervalsTruncated:s.diag.detailedIntervalsTruncated,
    learnedRatePpm:isQpc?Number(s.clock.learnedRatePpm):0,
    maxIntervalRatePpm:isQpc?Number(s.clock.maxIntervalRatePpm):0,
    totalExcessReanchorMs:isQpc?toMsBig(s.clock.totalExcessReanchor100ns):0
  };
}

function status(){
  return states.map(s=>({
    ch:s.ch,frames:s.frames,samples:s.samples,alive:!ending && s.frames>0,
    dropped:s.dropped,discontinuities:s.discontinuities,peakQueue:s.peakQueue,
    positionMismatch:0,driftMs:s.driftMs,ratio:0,silent:s.silent,
    gaps:s.gaps,uncertainIntervals:s.uncertainIntervals,timingWarnings:s.timingWarnings,
    timelineMs:s.timelineMs,
    clockMode:s.modeInfo?s.modeInfo.mode:'device-qpc',
    devicePositionRateHz:s.modeInfo?s.modeInfo.devicePositionRateHz:SAMPLE_RATE_HZ,
    deviceClockAvailable:s.modeInfo?s.modeInfo.deviceClockAvailable:true,
    timingUncertain:s.modeInfo?s.modeInfo.timingUncertain:false,
    reanchors:s.reanchors,reanchorMs:s.reanchorMs,rawDriftMs:s.rawDriftMs
  }));
}

for(const s of states){
  s.worker.on('error',()=>fail('ENGINE_FAILED'));
  s.worker.on('message',m=>{
    if(m.event==='ready'){
      if(m.pack) packProvenance=m.pack;
      if(m.contextSupported===true) contextSupported=true;
      if(++ready===2) emit(packProvenance?{event:'ready',pack:packProvenance,contextSupported}:{event:'ready',contextSupported});
    }else if(m.event==='context-ack'){
      if(++contextAcked===2) emit({event:'context',supported:!!m.supported,applied:!!m.applied,termCount:m.termCount||0,reason:m.reason||null});
    }else if(m.event==='ack' || m.event==='gap-flushed' || m.event==='reanchor-ack'){
      s.pending--;
    }else if(m.event==='done'){
      if(Number.isInteger(m.contextAppliedSessions)) contextAppliedTotal+=m.contextAppliedSessions;
      if(++done===2){
        if(states.some(t=>t.pending)) fail('INCOMPLETE');
        const cpu=process.cpuUsage();
        emit({event:'done',contextSupported,contextAppliedSessions:contextAppliedTotal,channels:status(),
          diagnostics:{remote:diagSummary(states[0]),mic:diagSummary(states[1])},
          peakMB:Math.round(peak/1048576),
          cpuMs:Math.round((cpu.user+cpu.system)/1000),wallMs:Math.round(performance.now()-created),
          flushMs:Math.round(performance.now()-drain)});
        for(const t of states) t.worker.terminate();
      }
    }else if(m.event==='commit'||m.event==='partial')
      emit({...m,lagMs:Math.round(performance.now()-announcedTime-m.end)});
    else fail('ENGINE_FAILED');
  });
}

const lines=createInterface({input:process.stdin});
lines.on('line',line=>{
  if(failed) return;
  if(ready!==2 || line.length>8192) return fail('FRAME_INVALID');
  let msg;
  try { msg=JSON.parse(line); } catch { return fail('FRAME_INVALID'); }
  if(!msg || typeof msg!=='object' || msg.v!==2 || msg.rate!==SAMPLE_RATE_HZ) return fail('FRAME_INVALID');
  if(msg.type==='context'){
    if(contextReceived || states.some(t=>t.modeInfo || t.frames>0)) return fail('FRAME_INVALID');
    if(typeof msg.title!=='string' || typeof msg.terms!=='string') return fail('FRAME_INVALID');
    const title=msg.title, terms=msg.terms;
    if(title.length>120 || terms.length>1024 || Buffer.byteLength(title,'utf8')>256 || Buffer.byteLength(terms,'utf8')>2048)
      return fail('FRAME_INVALID');
    if(/[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]/.test(title) || /[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]/.test(terms))
      return fail('FRAME_INVALID');
    const termList=terms.length?terms.split(',').map(x=>x.trim()).filter(Boolean):[];
    if(termList.length>64) return fail('FRAME_INVALID');
    contextReceived=true;
    for(const t of states) t.worker.postMessage({type:'context',ch:t.ch,title,terms,termCount:termList.length});
    return;
  }
  const s=states.find(t=>t.ch===msg.ch);
  if(!s) return fail('FRAME_INVALID');

  if(msg.type==='mode'){
    if(s.modeInfo || s.frames>0) return fail('SOURCE_GAP');
    if(msg.mode!=='device-qpc' && msg.mode!=='qpc-only') return fail('FRAME_INVALID');
    if(typeof msg.deviceClockAvailable!=='boolean' || typeof msg.timingUncertain!=='boolean' ||
       typeof msg.reason!=='string' || !msg.reason.length ||
       !Number.isSafeInteger(msg.devicePositionRateHz)) return fail('FRAME_INVALID');
    const mixRate=msg.mixRateHz===undefined?null:msg.mixRateHz;
    if(mixRate!==null && !isSupportedDeviceRate(mixRate)) return fail('FRAME_INVALID');

    if(s.ch==='mic'){
      if(msg.mode!=='device-qpc' || !msg.deviceClockAvailable || msg.timingUncertain) return fail('SOURCE_GAP');
      if(!isSupportedDeviceRate(msg.devicePositionRateHz)) return fail('SOURCE_GAP');
      if(msg.devicePositionRateHz!==SAMPLE_RATE_HZ &&
         (mixRate!==msg.devicePositionRateHz || msg.reason!=='DEVICE_POSITION_MIX_RATE'))
        return fail('SOURCE_GAP');
    }else{
      if(msg.mode==='qpc-only'){
        if(msg.deviceClockAvailable || !msg.timingUncertain || msg.devicePositionRateHz!==0 ||
           msg.reason!=='DEVICE_POSITION_UNAVAILABLE')
          return fail('SOURCE_GAP');
      }else{
        if(!msg.deviceClockAvailable || msg.timingUncertain || msg.devicePositionRateHz!==SAMPLE_RATE_HZ)
          return fail('SOURCE_GAP');
      }
    }
    s.modeInfo={mode:msg.mode,devicePositionRateHz:msg.devicePositionRateHz,mixSampleRateHz:mixRate,
      deviceClockAvailable:msg.deviceClockAvailable,timingUncertain:msg.timingUncertain,reason:msg.reason};
    s.clock=msg.mode==='qpc-only'
      ? createQpcOnlyClock(s.ch,SAMPLE_RATE_HZ)
      : createClock(s.ch,SAMPLE_RATE_HZ,msg.devicePositionRateHz,mixRate);
    emit({event:'mode',ch:s.ch,mode:msg.mode,devicePositionRateHz:msg.devicePositionRateHz,
      mixSampleRateHz:mixRate,deviceClockAvailable:msg.deviceClockAvailable,
      timingUncertain:msg.timingUncertain,reason:msg.reason});
    return;
  }

  if(!s.modeInfo) return fail('FRAME_INVALID');

  if(msg.type==='gap'){
    if(s.modeInfo.mode!=='device-qpc') return fail('SOURCE_GAP');
    if(s.pendingGap || s.pendingUncertain || s.pendingTiming || s.frames===0) return fail('SOURCE_GAP');
    if(!Number.isSafeInteger(msg.seq) || msg.seq!==s.frames ||
       !Number.isSafeInteger(msg.fromPos) || !Number.isSafeInteger(msg.toPos) ||
       !Number.isSafeInteger(msg.gapSamples) || !Number.isSafeInteger(msg.startMs) ||
       !Number.isSafeInteger(msg.endMs) || !Number.isSafeInteger(msg.stepErr) ||
       !Number.isSafeInteger(msg.residual) ||
       msg.toPos<=msg.fromPos || msg.gapSamples<=0 ||
       msg.startMs<0 || msg.endMs<=msg.startMs)
      return fail('FRAME_INVALID');
    s.pendingGap=msg;
    return;
  }

  if(msg.type==='uncertain'){
    if(s.modeInfo.mode!=='qpc-only') return fail('SOURCE_GAP');
    if(s.pendingGap || s.pendingUncertain || s.pendingTiming || s.frames===0) return fail('SOURCE_GAP');
    if(!Number.isSafeInteger(msg.seq) || msg.seq!==s.frames ||
       !Number.isSafeInteger(msg.startMs) || !Number.isSafeInteger(msg.endMs) ||
       msg.startMs<0 || msg.endMs<=msg.startMs ||
       !['unverified_qpc_step','qpc_epoch_reanchor'].includes(msg.kind) ||
       typeof msg.reason!=='string' || !msg.reason.length ||
       !Number.isSafeInteger(msg.stepErr) || !Number.isSafeInteger(msg.residual))
      return fail('FRAME_INVALID');
    s.pendingUncertain=msg;
    return;
  }

  if(msg.type==='timing'){
    if(s.modeInfo.mode!=='device-qpc') return fail('SOURCE_GAP');
    if(s.pendingGap || s.pendingUncertain || s.pendingTiming || s.frames===0) return fail('SOURCE_GAP');
    if(!Number.isSafeInteger(msg.seq) || msg.seq!==s.frames ||
       !Number.isSafeInteger(msg.atMs) || msg.atMs<0 ||
       !Number.isSafeInteger(msg.stepErr) || !Number.isSafeInteger(msg.residual))
      return fail('FRAME_INVALID');
    s.pendingTiming=msg;
    return;
  }

  if(msg.type!=='pkt') return fail('FRAME_INVALID');
  const {seq,n,flags,relPos,relQpc,posZero,pcm}=msg;
  if(typeof pcm!=='string' || typeof posZero!=='boolean') return fail('FRAME_INVALID');
  const bytes=Buffer.from(pcm,'base64');
  if(!Number.isInteger(n) || n<1 || n>MAX_PACKET_SAMPLES || bytes.length!==n*2){
    bytes.fill(0);
    return fail('FRAME_INVALID');
  }

  let outcome;
  if(s.modeInfo.mode==='qpc-only'){
    if(relPos!==0 || !posZero){ bytes.fill(0); return fail('SOURCE_GAP'); }
    outcome=classifyQpcOnlyPacket(s.clock,{seq,n,flags,devicePosition:0,qpc100ns:relQpc,rate:msg.rate},{relativeQpc:true});
    if(seq<STARTUP_PROBE_PACKETS && outcome.kind!=='CONTINUE'){ bytes.fill(0); return fail('SOURCE_GAP'); }
  }else{
    outcome=classifyPacket(s.clock,{seq,n,flags,devicePosition:relPos,qpc100ns:relQpc,rate:msg.rate},{relativeQpc:true});
    if(s.modeInfo.devicePositionRateHz!==SAMPLE_RATE_HZ && seq<STARTUP_PROBE_PACKETS &&
       (outcome.kind!=='CONTINUE' || Math.abs(outcome.residual100ns||0)>Number(NORMAL_STEP_TOL_100NS))){
      bytes.fill(0);
      return fail('SOURCE_GAP');
    }
  }

  if(outcome.kind==='FAULT'){
    bytes.fill(0);
    return fail('SOURCE_GAP');
  }

  if(seq===0){
    const fq=BigInt(relQpc);
    if(fq<0n || fq>MAX_INITIAL_SKEW_100NS){ bytes.fill(0); return fail('SOURCE_GAP'); }
    s.firstRelQpc=fq;
    if(s.modeInfo.mode==='qpc-only'){
      s.timingWarnings++;
      emit({event:'timing',ch:s.ch,atMs:toMsBig(fq),stepError100ns:0,residual100ns:0,reason:'DEVICE_CLOCK_UNAVAILABLE'});
    }
    if(states.every(t=>t.firstRelQpc!==null)){
      const r0=states[0].firstRelQpc, m0=states[1].firstRelQpc;
      const min0=r0<m0?r0:m0;
      const diff=absBig(r0-m0);
      if(min0!==0n || diff>MAX_INITIAL_SKEW_100NS){ bytes.fill(0); return fail('SOURCE_GAP'); }
    }
  }

  if(outcome.stepError100ns!==null){
    if(!s.diag.hasSteps){
      s.diag.hasSteps=true;
      s.diag.minStepError100ns=outcome.stepError100ns;
      s.diag.maxStepError100ns=outcome.stepError100ns;
    }else{
      if(outcome.stepError100ns<s.diag.minStepError100ns) s.diag.minStepError100ns=outcome.stepError100ns;
      if(outcome.stepError100ns>s.diag.maxStepError100ns) s.diag.maxStepError100ns=outcome.stepError100ns;
    }
  }
  if(outcome.qpcDrift100ns!==null){
    if(Math.abs(outcome.qpcDrift100ns)>Math.abs(s.diag.maxRawDrift100ns))
      s.diag.maxRawDrift100ns=outcome.qpcDrift100ns;
    s.diag.finalRawDrift100ns=outcome.qpcDrift100ns;
    s.rawDriftMs=Math.round(outcome.qpcDrift100ns/100)/100;
  }

  const sessionStart100ns=s.firstRelQpc+BigInt(outcome.deviceTimeline100ns);
  const sessionEnd100ns=sessionStart100ns+BigInt(n)*UNITS_PER_SAMPLE;

  if(outcome.kind==='CONTINUE_WITH_GAP'){
    const g=s.pendingGap;
    s.pendingGap=null;
    if(!g || s.pendingUncertain || s.pendingTiming){ bytes.fill(0); return fail('SOURCE_GAP'); }
    const expectedStartMs=toMsBig(s.firstRelQpc+BigInt(outcome.gapStart100ns));
    const expectedEndMs=toMsBig(s.firstRelQpc+BigInt(outcome.gapEnd100ns));
    if(g.seq!==seq || g.fromPos!==outcome.gapStartFrame || g.toPos!==outcome.gapEndFrame ||
       g.gapSamples!==outcome.deviceGapSamples || g.startMs!==expectedStartMs ||
       g.endMs!==expectedEndMs || g.stepErr!==outcome.stepError100ns ||
       g.residual!==outcome.residual100ns){
      bytes.fill(0);
      return fail('SOURCE_GAP');
    }
    s.gaps++;
    s.dropped+=outcome.deviceGapSamples;
    if(++s.pending>600){ bytes.fill(0); return fail('BACKPRESSURE'); }
    s.peakQueue=Math.max(s.pending,s.peakQueue);
    s.worker.postMessage({type:'gap',session,ch:s.ch,startMs:expectedStartMs,endMs:expectedEndMs,gapSamples:outcome.deviceGapSamples});
    if(s.detailedEmitted<MAX_DETAILED_INTERVALS_PER_CHANNEL){
      s.detailedEmitted++;
      emit({event:'gap',ch:s.ch,startMs:expectedStartMs,endMs:expectedEndMs,
        durationMs:expectedEndMs-expectedStartMs,gapSamples:outcome.deviceGapSamples,
        verified:true,kind:'verified_device_gap',reason:'DEVICE_GAP'});
    }else s.diag.detailedIntervalsTruncated++;
  }else if(outcome.kind==='CONTINUE_WITH_UNCERTAIN_INTERVAL'){
    const u=s.pendingUncertain;
    s.pendingUncertain=null;
    if(!u || s.pendingGap || s.pendingTiming){ bytes.fill(0); return fail('SOURCE_GAP'); }
    const expectedStartMs=toMsBig(s.firstRelQpc+BigInt(outcome.uncertainStart100ns));
    const expectedEndMs=toMsBig(s.firstRelQpc+BigInt(outcome.uncertainEnd100ns));
    if(u.seq!==seq || u.startMs!==expectedStartMs || u.endMs!==expectedEndMs ||
       u.kind!==outcome.uncertainKind || u.reason!==outcome.uncertainReason ||
       u.stepErr!==outcome.stepError100ns || u.residual!==outcome.residual100ns){
      bytes.fill(0);
      return fail('SOURCE_GAP');
    }
    const durMs=expectedEndMs-expectedStartMs;
    if(outcome.uncertainKind==='qpc_epoch_reanchor'){
      s.reanchors++;
      s.reanchorMs+=durMs;
      s.diag.reanchorCount++;
      s.diag.totalReanchorMs+=durMs;
    }else{
      s.uncertainIntervals++;
      s.diag.unverifiedJumpCount++;
      s.diag.totalUnverifiedJumpMs+=durMs;
    }
    if(++s.pending>600){ bytes.fill(0); return fail('BACKPRESSURE'); }
    s.peakQueue=Math.max(s.pending,s.peakQueue);
    if(outcome.uncertainKind==='qpc_epoch_reanchor'){
      const start100ns=Number(s.firstRelQpc+BigInt(outcome.uncertainStart100ns));
      const end100ns=Number(s.firstRelQpc+BigInt(outcome.uncertainEnd100ns));
      s.worker.postMessage({type:'reanchor',session,ch:s.ch,startMs:expectedStartMs,endMs:expectedEndMs,
        start100ns,end100ns,reason:outcome.uncertainReason});
    }else{
      s.worker.postMessage({type:'uncertain',session,ch:s.ch,startMs:expectedStartMs,endMs:expectedEndMs,reason:outcome.uncertainReason});
    }
    if(s.detailedEmitted<MAX_DETAILED_INTERVALS_PER_CHANNEL){
      s.detailedEmitted++;
      emit({event:'uncertain',ch:s.ch,startMs:expectedStartMs,endMs:expectedEndMs,
        durationMs:durMs,verified:false,kind:outcome.uncertainKind,
        reason:outcome.uncertainReason,stepError100ns:outcome.stepError100ns,residual100ns:outcome.residual100ns});
    }else s.diag.detailedIntervalsTruncated++;
  }else if(outcome.kind==='CONTINUE_WITH_TIMING_WARNING'){
    const t=s.pendingTiming;
    s.pendingTiming=null;
    if(!t || s.pendingGap || s.pendingUncertain){ bytes.fill(0); return fail('SOURCE_GAP'); }
    const expectedAtMs=toMsBig(sessionStart100ns);
    if(t.seq!==seq || t.atMs!==expectedAtMs ||
       t.stepErr!==outcome.stepError100ns || t.residual!==outcome.residual100ns){
      bytes.fill(0);
      return fail('SOURCE_GAP');
    }
    s.timingWarnings++;
    emit({event:'timing',ch:s.ch,atMs:expectedAtMs,
      stepError100ns:outcome.stepError100ns,residual100ns:outcome.residual100ns,reason:'QPC_STEP_WARNING'});
  }else{
    if(s.pendingGap || s.pendingUncertain || s.pendingTiming){ bytes.fill(0); return fail('SOURCE_GAP'); }
  }

  if(++s.pending>600){ bytes.fill(0); return fail('BACKPRESSURE'); }
  s.peakQueue=Math.max(s.pending,s.peakQueue);
  s.frames++;
  s.samples+=n;
  s.driftMs=Math.round((outcome.residual100ns||0)/100)/100;
  s.timelineMs=toMsBig(sessionEnd100ns);

  const x=new Float32Array(n);
  let energy=0;
  for(let i=0;i<n;i++){ x[i]=bytes.readInt16LE(i*2)/32768; energy+=x[i]*x[i]; }
  bytes.fill(0);
  s.silent=(flags & 2)!==0 || energy/n<.00001;

  const startMs=Number(sessionStart100ns)/10000;
  const endMs=Number(sessionEnd100ns)/10000;
  s.worker.postMessage({session,ch:s.ch,seq,n,startQpc:Number(sessionStart100ns),
    endQpc:Number(sessionEnd100ns),ms:startMs,endMs,x},[x.buffer]);

  if(!announced && states.every(t=>t.frames>0)){
    announced=true;
    announcedTime=performance.now();
    announcedUtc=new Date().toISOString();
    emit({event:'recording',utc:announcedUtc,channels:status()});
  }
});

const timer=setInterval(()=>{
  peak=Math.max(peak,process.memoryUsage().rss);
  if(announced) emit({event:'progress',channels:status()});
},250);

lines.on('close',()=>{
  ending=true;clearInterval(timer);
  if(failed) return;
  if(states.some(t=>t.pendingGap || t.pendingUncertain || t.pendingTiming)) return fail('SOURCE_GAP');
  if(!announced) return fail('STOPPED_EARLY');
  if(states.some(t=>t.modeInfo && (t.modeInfo.mode==='qpc-only' || t.modeInfo.devicePositionRateHz!==SAMPLE_RATE_HZ) && t.frames<STARTUP_PROBE_PACKETS))
    return fail('STOPPED_EARLY');
  drain=performance.now();
  emit({event:'draining',channels:status()});
  for(const t of states) t.worker.postMessage({done:true});
  setTimeout(()=>fail('FINALIZE_TIMEOUT'),9500).unref();
});
