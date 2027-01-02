namespace Verba;

// Single native writer. Readers copy eight value records under the gate, never serialize there.
internal sealed class PacketLedger
{
    internal readonly record struct Point(long Sequence,int Samples,uint Flags,bool TimestampValid,bool PositionZero,
        long? RelativeQpc100ns,long? RelativePosition,long? DeltaQpc100ns,long? DeltaPosition,
        long? ExpectedQpc100ns,long? ExpectedPositionNumerator,int? PositionRateHz,int? MixRateHz,
        string Mode,string Decision,string? Fault,long? Step100ns,long? Drift100ns,long ReadAtMs);
    readonly Point[] ring=new Point[8];
    long count, startupFlags, midFlags, timestampErrors, rejected, warnings;
    ulong? firstQ,firstP,prevQ,prevP;
    int prevN;
    long candidates;
    internal sealed record Attempt(long Sequence,long? RelativeQpc100ns,long ReadAtMs,ReanchorEvidence Evidence);
    readonly List<Attempt> firstFour=new(4);
    Attempt? rejectedAttempt;
    Point? first,last,fault,beforeFault;
    internal readonly record struct Boundary(long Sequence,int StartMs,int EndMs,long? LostSamples,string Kind);
    long hard, uncertain, reanchors;
    Boundary? firstHard,lastHard,firstUncertain,lastUncertain;
    static long? Diff(ulong x,ulong? y)=>y is ulong b && (x==0)==(b==0) && x<=9007199254740991UL && b<=9007199254740991UL?(long)x-(long)b:null;

    internal void Observe(long seq,int n,uint flags,ulong pos,ulong q,ClockOutcome result,ChannelClockMode? mode,int? mix,long ms)
    {
        lock(ring){
            bool valid=q>0 && q<=9007199254740991UL && (flags&4)==0;
            if(valid) firstQ??=q;
            firstP??=pos;
            int? hz=mode?.DeviceClockAvailable==true?mode.DevicePositionRateHz:null;
            var point=new Point(seq,n,flags,valid,pos==0,valid?Diff(q,firstQ):null,Diff(pos,firstP),
                valid?Diff(q,prevQ):null,Diff(pos,prevP),last==null?null:prevN*625L,
                last==null?null:(long)prevN*hz,hz,mix,mode?.Mode??"probe",result.Kind switch {
                    ClockKind.Fault=>"fault",ClockKind.ContinueWithGap=>"gap",ClockKind.ContinueWithUncertainInterval=>"uncertain",
                    ClockKind.ContinueWithTimingWarning=>"warning",_=>"continue"},result.Fault?.Code,
                result.StepError100ns,result.QpcDrift100ns,ms);
            if((flags&1)!=0){if(seq==0) startupFlags++;else midFlags++;}
            if(!valid) timestampErrors++;
            if(result.Kind==ClockKind.ContinueWithTimingWarning) warnings++;
            if(result.Kind==ClockKind.Fault){rejected++;if(fault==null){beforeFault=last;fault=point;}}
            if(result.Evidence is {} evidence){
                candidates++;
                if(candidates<=4 || evidence.RejectedBeforeAsr){
                    var a=new Attempt(seq,point.RelativeQpc100ns,ms,evidence);
                    if(candidates<=4) firstFour.Add(a);
                    if(evidence.RejectedBeforeAsr) rejectedAttempt=a;
                }
            }
            first??=point;
            last=point;
            ring[count++%ring.Length]=point;
            prevQ=valid?q:null;prevP=pos;prevN=n;
        }
    }
    internal void Notice(SelectedWasapi.StreamItem item)
    {
        lock(ring){
            if(item is SelectedWasapi.GapNotice g){
                hard++;
                lastHard=new(g.Sequence,g.StartMs,g.EndMs,g.GapSamples,"verified");
                firstHard??=lastHard;
            }else if(item is SelectedWasapi.UncertainNotice u){
                uncertain++;
                if(u.Kind=="qpc_epoch_reanchor") reanchors++;
                lastUncertain=new(u.Sequence,u.StartMs,u.EndMs,null,u.Kind);
                firstUncertain??=lastUncertain;
            }
        }
    }
    internal object Snapshot(){
        lock(ring){
            int size=(int)Math.Min(count,ring.Length);
            var recent=new Point[size];
            for(int i=0;i<size;i++) recent[i]=ring[(count-size+i)%ring.Length];
            return new {signal=new {status="unreported",count=(long?)null,firstSequence=(long?)null,lastSequence=(long?)null,
                    firstMs=(long?)null,lastMs=(long?)null},
                reanchorBudget=new {origin="native-validation",qpcOrigin="first-valid-channel-packet",
                    readOrigin="engine-open-monotonic",rateBase="delivered-samples",candidates,
                    omitted=candidates-firstFour.Count,firstFour=firstFour.ToArray(),rejectedAttempt},
                rejectedBeforeAsr=fault!=null,count,omitted=count-size,first,beforeFault,fault,last,recent,startupFlags,midFlags,
                timestampErrors,rejected,warnings,hard,firstHard,lastHard,hardOmitted=Math.Max(0,hard-2),
                uncertain,reanchors,firstUncertain,lastUncertain,uncertainOmitted=Math.Max(0,uncertain-2)};
        }
    }
}

internal sealed class SessionTrace
{
    readonly PacketLedger mic=new(),remote=new();
    internal PacketLedger For(string ch)=>ch=="mic"?mic:remote;
    internal readonly ReaderTiming Timing=new();
    long origin=Environment.TickCount64;
    internal long Ms=>Environment.TickCount64-origin;
    internal void Begin(){Timing.Begin();origin=Environment.TickCount64;Stage="initializing";}
    internal volatile string Stage="pending",Lease="notChecked";
    internal long Ready=-1,Verified=-1,Started=-1,Stopped=-1,Cancel=-1,Drain=-1,Done=-1;
    internal int? OutputMixHz,OutputInitHr,OutputPositionHz;
    internal volatile int Depth,Peak,Overflow;
    internal void Queue(int depth,bool accepted){
        Depth=depth;Peak=Math.Max(Peak,accepted?depth:200);
        if(!accepted) Overflow++;
    }
    internal object Snapshot(Fixture f)=>new {
        schemaVersion=1,endpointLoopback=OutputMixHz==null?null:new{mixHz=OutputMixHz,initializeHr=OutputInitHr,rawPositionHz=OutputPositionHz,normalizedHz=16000},readerTiming=Timing.Snapshot(),positionDenominator=16000,deliveredRateHz=16000,stage=Stage,lease=Lease,
        failure=f.Failure,model=f.Model,nativeActive=f.NativeActive,closing=f.Closing,done=f.Done,
        stagesMs=new {ready=Ready,verified=Verified,started=Started,cancel=Cancel,stopped=Stopped,drain=Drain,done=Done},
        engineTotals=f.Done && f.WallMs>0?new {f.FlushMs,f.WallMs,f.PeakMB,f.CpuMs}:null,
        queue=new {depth=Depth,peak=Peak,overflow=Overflow,limit=200,asrLimit=600},
        asr=f.Tracks.Select(t=>new {t.Ch,t.PeakQueue,t.Frames,t.Samples,t.Dropped,t.Discontinuities,
            backend="unreported",helpers=(int?)null,fallback=(bool?)null,pending=(int?)null}).ToArray(),
        mic=mic.Snapshot(),remote=remote.Snapshot()
    };
}
