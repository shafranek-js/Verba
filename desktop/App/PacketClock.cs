using System.Diagnostics;
using System.Text.Json.Serialization;

namespace Verba;

// First rejected native packet only. No absolute clocks, endpoint IDs or content.
public sealed record PacketFault(string Channel,string Code,long Sequence,int Samples,uint Flags,
    bool TimestampValid,long? StepError100ns,long? Drift100ns,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] long? DeviceGapSamples=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] long? Residual100ns=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? PriorGaps=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] long? TotalAcceptedGapSamples=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? ClockMode=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? DevicePositionRateHz=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? MixSampleRateHz=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? PriorReanchors=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] long? TotalReanchorMs=null);

// Bounded O(1) per-channel clock telemetry (relative/derived only; no absolute clocks or positions).
public sealed record ClockDiagnostics(
    int ReanchorCount,
    long TotalReanchorMs,
    int UnverifiedJumpCount,
    long TotalUnverifiedJumpMs,
    long MinStepError100ns,
    long MaxStepError100ns,
    long MaxRawDrift100ns,
    long FinalRawDrift100ns,
    int DetailedIntervalsTruncated,
    long LearnedRatePpm=0,
    long MaxIntervalRatePpm=0,
    long TotalExcessReanchorMs=0);

// Legacy M5.7 QPC-only checker preserved for M5.7 regression tests.
internal sealed class PacketClock(string channel)
{
    internal const int ExpectedSampleRateHz=16000;
    internal const int MinSupportedDeviceRateHz=8000;
    internal const int MaxSupportedDeviceRateHz=384000;
    internal const long QpcUnitsPerSecond=10_000_000L;
    internal const long UnitsPerSample=QpcUnitsPerSecond/ExpectedSampleRateHz; // 625
    internal const int MaxPacketSamples=1600;
    internal const ulong MaxSafeInt=9007199254740991UL;
    internal const uint KnownFlagsMask=0x7u;

    internal static bool IsSupportedDeviceRate(int rateHz)=>
        rateHz>=MinSupportedDeviceRateHz && rateHz<=MaxSupportedDeviceRateHz;

    long first,last,next,total;
    // Match the M5.7 contract for mono 16 kHz. One sample = 625 QPC units.
    internal PacketFault? Check(long seq,int n,uint flags,ulong stamp)
    {
        bool valid=stamp is >0 and <=MaxSafeInt && (flags&4)==0;
        long at=valid?(long)stamp:0;
        long? step=valid && seq!=0?at-next:null;
        long? drift=valid && seq!=0?at-first-total*UnitsPerSample:null;
        string? code=n<=0?"PACKET_EMPTY":n>MaxPacketSamples?"PACKET_OVERSIZE":
            (flags&4)!=0?"TIMESTAMP_ERROR":stamp==0?"TIMESTAMP_ZERO":
            !valid?"TIMESTAMP_RANGE":seq!=0 && (flags&1)!=0?"DATA_DISCONTINUITY":
            seq!=0 && at<=last?"TIMESTAMP_NONMONOTONIC":
            step is >200000 or < -200000?"QPC_STEP":
            drift is >1000000 or < -1000000?"QPC_DRIFT":null;
        if(code!=null) return new(channel,code,seq,n,flags,valid,step,drift);
        if(seq==0) first=at;
        last=at;
        next=at+n*UnitsPerSample;
        total+=n;
        return null;
    }
}

public enum ClockKind { Continue, ContinueWithTimingWarning, ContinueWithGap, ContinueWithUncertainInterval, Fault }

public sealed record ChannelClockMode(string Mode,bool DeviceClockAvailable,bool TimingUncertain,string Reason,
    int DevicePositionRateHz=PacketClock.ExpectedSampleRateHz,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? MixSampleRateHz=null);

public sealed record ClockOutcome(
    ClockKind Kind,
    long RelativeDevicePos,
    long DeviceTimeline100ns,
    long? StepError100ns,
    long? QpcDrift100ns,
    long? Residual100ns,
    long DeviceGapSamples,
    long? GapStartFrame,
    long? GapEndFrame,
    PacketFault? Fault,
    long? UncertainStart100ns=null,
    long? UncertainEnd100ns=null,
    string? UncertainKind=null,
    string? UncertainReason=null,
    long? GapStart100ns=null,
    long? GapEnd100ns=null)
{
    internal ReanchorEvidence? Evidence {get;init;}
}

internal sealed record ReanchorEvidence(long Shift100ns,long Interval100ns,long? IntervalPpm,
    long? LocalPpm,string? Rejection){
    public bool RejectedBeforeAsr=>Rejection!=null;
    public decimal? IntervalPercent=>IntervalPpm/10000m;
    public decimal? LocalPercent=>LocalPpm/10000m;
}

// M5.8/M5.8c per-channel two-clock (device position + QPC 100 ns) reconciler with checked rational
// device-position rate normalization (e.g. 16 kHz, 48 kHz -> 16 kHz, 44.1 kHz -> 16 kHz).
// All arithmetic is checked; no absolute device positions or absolute QPC are exposed in outcomes/faults.
internal sealed class TwoClockReconciler(string channel,int sampleRateHz=PacketClock.ExpectedSampleRateHz,
    int devicePositionRateHz=PacketClock.ExpectedSampleRateHz,int? mixSampleRateHz=null)
{
    internal const long NormalStepTolerance100ns=200_000L;       // +/-20 ms
    internal const long MaxTimingWarningStep100ns=500_000L;      // +50 ms
    internal const long MaxSingleGapSamples=800L;                // 50 ms at 16 kHz
    internal const long GapCorroborationTolerance100ns=200_000L; // max +/-20 ms (bounded to <=50% of claimed gap)
    internal const long MaxResidual100ns=1_000_000L;             // +/-100 ms
    internal const long RollingWindow100ns=600_000_000L;         // 60 s
    internal const long MaxGapSamplesRolling60s=1600L;           // 100 ms at 16 kHz in rolling 60 s
    internal const int MaxGapEventsRolling60s=3;

    readonly List<(long End100ns,long Samples16k)> recentGaps=[];
    bool initialized;
    ulong d0,dPrev,segStartPos;
    long t0,tPrev,expectedSeq,totalSamples,segDeliveredSamples;
    int nPrev;

    internal string Channel=>channel;
    internal int SampleRateHz=>sampleRateHz;
    internal int DevicePositionRateHz=>devicePositionRateHz;
    internal int? MixSampleRateHz=>mixSampleRateHz;
    internal int GapCount {get;private set;}
    internal int TimingWarningCount {get;private set;}
    internal long TotalAcceptedGapSamples {get;private set;}

    internal static int ToMs(long t100ns)=>checked((int)((t100ns+5000L)/10000L));

    // Checked rational conversion from relative native device frames (at rateHz) to 100-ns timeline units.
    internal static long NativeFramesTo100ns(ulong relNativeFrames,int rateHz)
    {
        Int128 num=(Int128)relNativeFrames*PacketClock.QpcUnitsPerSecond+(rateHz/2);
        Int128 scaled=num/rateHz;
        if(scaled<0 || scaled>(Int128)PacketClock.MaxSafeInt) throw new OverflowException();
        return (long)scaled;
    }

    // Checked rational conversion from delivered 16 kHz samples to expected native device frames (rounded).
    internal static ulong Delivered16kToNativeFrames(long samples16k,int rateHz)
    {
        if(samples16k<0) throw new OverflowException();
        Int128 num=(Int128)samples16k*rateHz+(PacketClock.ExpectedSampleRateHz/2);
        Int128 scaled=num/PacketClock.ExpectedSampleRateHz;
        if(scaled<0 || scaled>(Int128)ulong.MaxValue) throw new OverflowException();
        return (ulong)scaled;
    }

    // Signed rational rounding (round half away from zero) of num / denom (denom > 0).
    static long RoundDiv(Int128 num,Int128 denom)
    {
        Int128 adj=num>=0 ? num+denom/2 : num-denom/2;
        Int128 q=adj/denom;
        if(q<long.MinValue || q>long.MaxValue) throw new OverflowException();
        return (long)q;
    }

    // True QPC corroboration requires strictly positive QPC step matching the claimed device gap
    // within min(20 ms, 50% of claimed gap), so a negligible QPC step never "corroborates" a <=20 ms device jump.
    internal static bool IsGapCorroborated(long stepErr100ns,long expectedGap100ns)
    {
        if(expectedGap100ns<=0 || stepErr100ns<=0) return false;
        long maxDiscrepancy=Math.Min(GapCorroborationTolerance100ns,expectedGap100ns/2);
        return Math.Abs(checked(stepErr100ns-expectedGap100ns))<=maxDiscrepancy;
    }

    internal ClockOutcome Check(long seq,int n,uint flags,ulong devicePos,ulong qpc100ns)
    {
        try {
            return CheckCore(seq,n,flags,devicePos,qpc100ns);
        } catch(OverflowException) {
            return Fail("CLOCK_OVERFLOW",seq,n,flags,false,null,null);
        }
    }

    ClockOutcome CheckCore(long seq,int n,uint flags,ulong devicePos,ulong qpc100ns)
    {
        if(sampleRateHz!=PacketClock.ExpectedSampleRateHz ||
           PacketClock.QpcUnitsPerSecond%sampleRateHz!=0 ||
           PacketClock.QpcUnitsPerSecond/sampleRateHz!=PacketClock.UnitsPerSample ||
           !PacketClock.IsSupportedDeviceRate(devicePositionRateHz))
            return Fail("UNSUPPORTED_RATE",seq,n,flags,false,null,null);

        if(n<=0) return Fail("PACKET_EMPTY",seq,n,flags,false,null,null);
        if(n>PacketClock.MaxPacketSamples) return Fail("PACKET_OVERSIZE",seq,n,flags,false,null,null);

        // Flags validation before timestamp or silence handling.
        // Never convert unknown flags or TIMESTAMP_ERROR into silence.
        if((flags & ~PacketClock.KnownFlagsMask)!=0)
            return Fail("FLAGS_UNKNOWN",seq,n,flags,false,null,null);
        if((flags & 4u)!=0)
            return Fail("TIMESTAMP_ERROR",seq,n,flags,false,null,null);

        if(qpc100ns==0) return Fail("TIMESTAMP_ZERO",seq,n,flags,false,null,null);
        if(qpc100ns>PacketClock.MaxSafeInt) return Fail("TIMESTAMP_RANGE",seq,n,flags,false,null,null);

        if(seq!=expectedSeq) return Fail("SEQUENCE_MISMATCH",seq,n,flags,true,null,null);

        // WASAPI commonly sets DATA_DISCONTINUITY on the very first buffer after Start(); allow bit 0 ONLY on seq == 0.
        if(seq>0 && (flags & 1u)!=0)
            return Fail("DATA_DISCONTINUITY",seq,n,flags,true,null,null);

        long at=checked((long)qpc100ns);
        if(!initialized){
            initialized=true;
            d0=devicePos;
            dPrev=devicePos;
            segStartPos=devicePos;
            nPrev=n;
            t0=at;
            tPrev=at;
            totalSamples=n;
            segDeliveredSamples=n;
            expectedSeq=1;
            return new(ClockKind.Continue,0,0,null,null,0,0,null,null,null);
        }

        long stepErr=checked(at-tPrev-(long)nPrev*PacketClock.UnitsPerSample);
        long qpcDrift=checked(at-t0-totalSamples*PacketClock.UnitsPerSample);

        if(at<=tPrev)
            return Fail("TIMESTAMP_NONMONOTONIC",seq,n,flags,true,stepErr,qpcDrift);

        // Check stalled and backward strictly in native frames first.
        if(devicePos==dPrev)
            return Fail("DEVICE_POSITION_STALLED",seq,n,flags,true,stepErr,qpcDrift,-(long)nPrev);
        if(devicePos<dPrev){
            ulong segExp=checked(segStartPos+Delivered16kToNativeFrames(segDeliveredSamples,devicePositionRateHz));
            Int128 backNum=-((Int128)(segExp-devicePos)*PacketClock.ExpectedSampleRateHz);
            long back16k=RoundDiv(backNum,devicePositionRateHz);
            return Fail("DEVICE_POSITION_BACKWARD",seq,n,flags,true,stepErr,qpcDrift,back16k);
        }

        ulong uRelPos=checked(devicePos-d0);
        if(uRelPos>PacketClock.MaxSafeInt)
            return Fail("DEVICE_POSITION_RANGE",seq,n,flags,true,stepErr,qpcDrift);
        long relPos=checked((long)uRelPos);

        ulong uSegRelPos=checked(devicePos-segStartPos);
        // Cumulative rational discrepancy in units of (nativeFrames * 16000) vs (delivered16k * devicePositionRateHz).
        // Exact integer multiple rates (16k, 32k, 48k, 96k...) have 0 tolerance; non-integer rational ratios
        // (e.g. 44.1 kHz -> 16 kHz) allow <= 1 normalized 16 kHz sample (<= 0.0625 ms) cumulative rounding only.
        Int128 cumDiffNum=(Int128)uSegRelPos*PacketClock.ExpectedSampleRateHz-(Int128)segDeliveredSamples*devicePositionRateHz;
        Int128 roundTol=(devicePositionRateHz%PacketClock.ExpectedSampleRateHz==0) ? 0 : (Int128)devicePositionRateHz;

        if(cumDiffNum<-roundTol){
            long overlap16k=RoundDiv(cumDiffNum,devicePositionRateHz);
            return Fail("DEVICE_POSITION_OVERLAP",seq,n,flags,true,stepErr,qpcDrift,overlap16k);
        }

        long deviceTimeline100ns=NativeFramesTo100ns(uRelPos,devicePositionRateHz);
        long residual=checked((at-t0)-deviceTimeline100ns);

        if(cumDiffNum<=roundTol){
            if(Math.Abs(residual)>MaxResidual100ns)
                return Fail("QPC_RESIDUAL",seq,n,flags,true,stepErr,qpcDrift,0,residual);
            if(stepErr>=-NormalStepTolerance100ns && stepErr<=NormalStepTolerance100ns){
                CommitContiguous(devicePos,n,at);
                return new(ClockKind.Continue,relPos,deviceTimeline100ns,stepErr,qpcDrift,residual,0,null,null,null);
            }
            if(stepErr>NormalStepTolerance100ns && stepErr<=MaxTimingWarningStep100ns){
                TimingWarningCount=checked(TimingWarningCount+1);
                CommitContiguous(devicePos,n,at);
                return new(ClockKind.ContinueWithTimingWarning,relPos,deviceTimeline100ns,stepErr,qpcDrift,residual,0,null,null,null);
            }
            return Fail("QPC_STEP",seq,n,flags,true,stepErr,qpcDrift,0,residual);
        }

        // Positive normalized device gap (Rule C): compute gap in normalized 16 kHz PCM samples and 100-ns units.
        long dGap16k=RoundDiv(cumDiffNum,devicePositionRateHz);
        if(dGap16k<=0) dGap16k=1;
        if((ulong)dGap16k>PacketClock.MaxSafeInt)
            return Fail("GAP_TOO_LARGE",seq,n,flags,true,stepErr,qpcDrift);
        long expectedGap100ns=RoundDiv(cumDiffNum*PacketClock.UnitsPerSample,devicePositionRateHz);

        if(!IsGapCorroborated(stepErr,expectedGap100ns))
            return Fail("GAP_INCOHERENT",seq,n,flags,true,stepErr,qpcDrift,dGap16k,residual);
        if(dGap16k>MaxSingleGapSamples)
            return Fail("GAP_TOO_LARGE",seq,n,flags,true,stepErr,qpcDrift,dGap16k,residual);
        if(Math.Abs(residual)>MaxResidual100ns)
            return Fail("QPC_RESIDUAL",seq,n,flags,true,stepErr,qpcDrift,dGap16k,residual);

        ulong segStartRel=checked(segStartPos-d0);
        long gapStart100ns=checked(NativeFramesTo100ns(segStartRel,devicePositionRateHz)+segDeliveredSamples*PacketClock.UnitsPerSample);
        long gapEnd100ns=deviceTimeline100ns;
        if(gapEnd100ns<=gapStart100ns) gapEnd100ns=checked(gapStart100ns+expectedGap100ns);

        long expectedNativeRel=checked((long)(segStartRel+Delivered16kToNativeFrames(segDeliveredSamples,devicePositionRateHz)));
        long gapEndNativeRel=relPos;

        long cutoff=gapEnd100ns-RollingWindow100ns;
        recentGaps.RemoveAll(g=>g.End100ns<=cutoff);
        long windowSamples=0;
        foreach(var g in recentGaps) windowSamples=checked(windowSamples+g.Samples16k);
        if(recentGaps.Count+1>MaxGapEventsRolling60s || checked(windowSamples+dGap16k)>MaxGapSamplesRolling60s)
            return Fail("GAP_BUDGET_EXCEEDED",seq,n,flags,true,stepErr,qpcDrift,dGap16k,residual,GapCount,TotalAcceptedGapSamples);

        recentGaps.Add((gapEnd100ns,dGap16k));
        GapCount=checked(GapCount+1);
        TotalAcceptedGapSamples=checked(TotalAcceptedGapSamples+dGap16k);
        CommitAfterGap(devicePos,n,at);
        return new(ClockKind.ContinueWithGap,relPos,deviceTimeline100ns,stepErr,qpcDrift,residual,
            dGap16k,expectedNativeRel,gapEndNativeRel,null,null,null,null,null,gapStart100ns,gapEnd100ns);
    }

    void CommitContiguous(ulong devicePos,int n,long at)
    {
        dPrev=devicePos;
        nPrev=n;
        tPrev=at;
        totalSamples=checked(totalSamples+n);
        segDeliveredSamples=checked(segDeliveredSamples+n);
        expectedSeq=checked(expectedSeq+1);
    }

    void CommitAfterGap(ulong devicePos,int n,long at)
    {
        dPrev=devicePos;
        segStartPos=devicePos;
        nPrev=n;
        tPrev=at;
        totalSamples=checked(totalSamples+n);
        segDeliveredSamples=n;
        expectedSeq=checked(expectedSeq+1);
    }

    ClockOutcome Fail(string code,long seq,int n,uint flags,bool tsValid,long? stepErr,long? qpcDrift,
        long? dGap=null,long? residual=null,int? priorGaps=null,long? totalAcceptedGapSamples=null)
        =>new(ClockKind.Fault,0,0,stepErr,qpcDrift,residual,dGap??0,null,null,
            new(channel,code,seq,n,flags,tsValid,stepErr,qpcDrift,dGap,residual,priorGaps,totalAcceptedGapSamples,
                "device-qpc",devicePositionRateHz,mixSampleRateHz));
}

// Explicit immutable QPC/sample-count reconciler ONLY for verified per-process loopback when
// startup device positions are demonstrably unavailable (consistently zero).
// Maintains two explicit timelines:
//   (1) exact received-sample count (totalSamples, never padded or silently dropped), and
//   (2) estimated QPC presentation timeline organized into monotonic epochs (epochBase100ns + epochSamples * 625).
// Separated rolling budgets (M63 bounded steady-cadence rate estimation + residual separation):
//   - Budget A (isolated +20..+50 ms QPC jumps -> hard ASR reset): <= 3 events and <= 100 ms per rolling 60 s.
//   - Budget B (steady-cadence positive qpc_epoch_reanchor when epochResidual > +50 ms):
//     hard single-interval ceiling 8.0% (80,000 ppm), learned steady rate capped at [0, 5.0%] (50,000 ppm)
//     after 3-event warm-up, local >=4-event 10 s span rate <= 6.0%, tight excess-above-learned-rate caps
//     (<= 180 ms / 10 s and <= 360 ms / 60 s), rolling absolute caps (<= 9 events / 550 ms per 10 s;
//     <= 55 events / max(360 ms, 5% of elapsed) per 60 s).
internal sealed class QpcOnlyReconciler(string channel,int sampleRateHz=PacketClock.ExpectedSampleRateHz)
{
    internal const long NormalStepTolerance100ns=200_000L;         // +/-20 ms
    internal const long MaxUnverifiedStep100ns=500_000L;           // +50 ms
    internal const long ReanchorThreshold100ns=500_000L;           // +50 ms local epoch residual triggers positive re-anchor
    internal const long MaxEpochResidual100ns=1_000_000L;          // +/-100 ms hard epoch residual cap
    internal const long RollingWindow100ns=600_000_000L;           // 60 s
    internal const long MaxUnverified100nsRolling60s=1_000_000L;   // 100 ms in rolling 60 s (Budget A)
    internal const int MaxUnverifiedEventsRolling60s=3;            // 3 events in rolling 60 s (Budget A)
    internal const long ReanchorBurstWindow100ns=100_000_000L;     // 10 s (Budget B short window)
    internal const long MaxReanchorBurst100ns=5_500_000L;          // 550 ms in rolling 10 s (5.0% steady + 50 ms slack)
    internal const int MaxReanchorBurstEvents=9;                   // 9 events in rolling 10 s
    internal const int MaxReanchorSustainedEvents60s=55;           // 55 events in rolling 60 s
    internal const long WarmupFloor60s100ns=3_600_000L;            // 360 ms floor for rolling 60 s cap
    internal const long MaxSteadyRatePpm=50_000L;                  // 5.0% maximum steady positive cadence
    internal const long MaxIntervalRatePpm=80_000L;                // 8.0% hard single-interval ceiling (rejects 10%/200% immediately)
    internal const long MaxLocalBurstRatePpm=60_000L;              // 6.0% max local multi-interval rate (>=4 events in 10 s)
    internal const long MaxRateStepChangePpm=20_000L;              // +2.0% max upward rate step for slow EWMA tracking
    internal const long MaxExcessBurst100ns=1_800_000L;            // 180 ms excess above learned steady rate in 10 s
    internal const long MaxExcessSustained60s100ns=3_600_000L;     // 360 ms excess above learned steady rate in 60 s

    readonly List<(long End100ns,long SampleEnd100ns,long Shift100ns,long Excess100ns)> recentReanchors=[];
    readonly List<(long End100ns,long Step100ns)> recentJumps=[];
    bool initialized,hasSteps,rateLocked;
    long t0,tPrev,expectedSeq,totalSamples,epochBase100ns,epochSamples,lastReanchorSample100ns;
    long totalUnverifiedJump100ns,totalReanchor100ns,totalExcessReanchor100ns;
    long learnedRatePpm,warmupRate1,warmupRate2,maxObservedIntervalRatePpm;
    long minStepErr,maxStepErr,maxRawDrift,finalRawDrift;
    int nPrev;

    internal string Channel=>channel;
    internal int UncertainCount {get;private set;}
    internal int ReanchorCount {get;private set;}
    internal long TotalUnverified100ns=>totalUnverifiedJump100ns;
    internal long TotalReanchor100ns=>totalReanchor100ns;
    internal long LearnedRatePpm=>learnedRatePpm;
    internal long MaxObservedIntervalRatePpm=>maxObservedIntervalRatePpm;
    internal long TotalExcessReanchor100ns=>totalExcessReanchor100ns;
    internal ClockDiagnostics Snapshot(int truncated=0)=>new(
        ReanchorCount,TwoClockReconciler.ToMs(totalReanchor100ns),
        UncertainCount,TwoClockReconciler.ToMs(totalUnverifiedJump100ns),
        hasSteps?minStepErr:0,hasSteps?maxStepErr:0,maxRawDrift,finalRawDrift,truncated,
        learnedRatePpm,maxObservedIntervalRatePpm,TwoClockReconciler.ToMs(totalExcessReanchor100ns));

    static long RoundDivPos(Int128 num,Int128 denom)
    {
        Int128 q=(num+denom/2)/denom;
        if(q<0 || q>long.MaxValue) throw new OverflowException();
        return (long)q;
    }

    internal ClockOutcome Check(long seq,int n,uint flags,ulong devicePos,ulong qpc100ns)
    {
        try {
            return CheckCore(seq,n,flags,devicePos,qpc100ns);
        } catch(OverflowException) {
            return Fail("CLOCK_OVERFLOW",seq,n,flags,false,null,null);
        }
    }

    ClockOutcome CheckCore(long seq,int n,uint flags,ulong devicePos,ulong qpc100ns)
    {
        if(sampleRateHz!=PacketClock.ExpectedSampleRateHz ||
           PacketClock.QpcUnitsPerSecond%sampleRateHz!=0 ||
           PacketClock.QpcUnitsPerSecond/sampleRateHz!=PacketClock.UnitsPerSample)
            return Fail("UNSUPPORTED_RATE",seq,n,flags,false,null,null);

        if(n<=0) return Fail("PACKET_EMPTY",seq,n,flags,false,null,null);
        if(n>PacketClock.MaxPacketSamples) return Fail("PACKET_OVERSIZE",seq,n,flags,false,null,null);

        if((flags & ~PacketClock.KnownFlagsMask)!=0)
            return Fail("FLAGS_UNKNOWN",seq,n,flags,false,null,null);
        if((flags & 4u)!=0)
            return Fail("TIMESTAMP_ERROR",seq,n,flags,false,null,null);

        if(qpc100ns==0) return Fail("TIMESTAMP_ZERO",seq,n,flags,false,null,null);
        if(qpc100ns>PacketClock.MaxSafeInt) return Fail("TIMESTAMP_RANGE",seq,n,flags,false,null,null);

        if(seq!=expectedSeq) return Fail("SEQUENCE_MISMATCH",seq,n,flags,true,null,null);
        if(seq>0 && (flags & 1u)!=0)
            return Fail("DATA_DISCONTINUITY",seq,n,flags,true,null,null);

        // Once locked to QPC_ONLY (device position unavailable), device position must remain 0.
        if(devicePos!=0)
            return Fail("DEVICE_POSITION_INCONSISTENT",seq,n,flags,true,null,null);

        long at=checked((long)qpc100ns);
        if(!initialized){
            initialized=true;
            t0=at;
            tPrev=at;
            nPrev=n;
            totalSamples=n;
            epochBase100ns=0;
            epochSamples=n;
            expectedSeq=1;
            return new(ClockKind.Continue,0,0,null,null,0,0,null,null,null);
        }

        long stepErr=checked(at-tPrev-(long)nPrev*PacketClock.UnitsPerSample);
        long qpcDrift=checked(at-t0-totalSamples*PacketClock.UnitsPerSample);

        if(at<=tPrev)
            return Fail("TIMESTAMP_NONMONOTONIC",seq,n,flags,true,stepErr,qpcDrift);

        long prevTimelineEnd100ns=checked(epochBase100ns+epochSamples*PacketClock.UnitsPerSample);
        long epochResidual=checked((at-t0)-prevTimelineEnd100ns);

        // Normal small step (+/-20 ms).
        if(stepErr>=-NormalStepTolerance100ns && stepErr<=NormalStepTolerance100ns){
            if(epochResidual<-MaxEpochResidual100ns || epochResidual>MaxEpochResidual100ns)
                return Fail("QPC_DRIFT",seq,n,flags,true,stepErr,qpcDrift,epochResidual);

            // Accumulated small positive QPC shifts exceed local epoch threshold (+50 ms):
            // perform an explicit monotonic positive epoch re-anchor under bounded steady-cadence Budget B.
            if(epochResidual>ReanchorThreshold100ns){
                long shift100ns=epochResidual;
                long newEpochBase=checked(prevTimelineEnd100ns+shift100ns); // == at - t0
                long prevSampleElapsed100ns=checked(totalSamples*PacketClock.UnitsPerSample);
                long deltaSample100ns=checked(prevSampleElapsed100ns-lastReanchorSample100ns);
                long? localPpm=null;
                if(deltaSample100ns<=0)
                    return Fail("QPC_REANCHOR_BUDGET_EXCEEDED",seq,n,flags,true,stepErr,qpcDrift,epochResidual,
                        UncertainCount,ReanchorCount,TwoClockReconciler.ToMs(totalReanchor100ns)) with {Evidence=new(shift100ns,deltaSample100ns,null,null,"NONPOSITIVE_INTERVAL")};

                long intervalRatePpm=RoundDivPos((Int128)shift100ns*1_000_000L,deltaSample100ns);
                if(intervalRatePpm>MaxIntervalRatePpm)
                    return Fail("QPC_REANCHOR_BUDGET_EXCEEDED",seq,n,flags,true,stepErr,qpcDrift,epochResidual,
                        UncertainCount,ReanchorCount,TwoClockReconciler.ToMs(totalReanchor100ns)) with {Evidence=new(shift100ns,deltaSample100ns,intervalRatePpm,null,"INTERVAL_RATE")};

                long refRatePpm=rateLocked ? learnedRatePpm : MaxSteadyRatePpm;
                long expectedShift100ns=RoundDivPos((Int128)deltaSample100ns*refRatePpm,1_000_000L);
                long excess100ns=shift100ns>expectedShift100ns ? checked(shift100ns-expectedShift100ns) : 0L;

                long burstCutoff=newEpochBase-ReanchorBurstWindow100ns;
                long sustainedCutoff=newEpochBase-RollingWindow100ns;
                recentReanchors.RemoveAll(r=>r.End100ns<=sustainedCutoff);

                int burstCount=0, sustainedCount=recentReanchors.Count;
                long burstSum=0, sustainedSum=0, burstExcessSum=0, sustainedExcessSum=0;
                long oldestBurstSampleEnd=-1, oldestBurstShift=0;
                foreach(var r in recentReanchors){
                    sustainedSum=checked(sustainedSum+r.Shift100ns);
                    sustainedExcessSum=checked(sustainedExcessSum+r.Excess100ns);
                    if(r.End100ns>burstCutoff){
                        if(burstCount==0){ oldestBurstSampleEnd=r.SampleEnd100ns; oldestBurstShift=r.Shift100ns; }
                        burstCount++;
                        burstSum=checked(burstSum+r.Shift100ns);
                        burstExcessSum=checked(burstExcessSum+r.Excess100ns);
                    }
                }

                if(burstCount>=3){
                    long spanSample=checked(prevSampleElapsed100ns-oldestBurstSampleEnd);
                    long spanShift=checked(burstSum+shift100ns-oldestBurstShift);
                    if(spanSample>0) localPpm=RoundDivPos((Int128)spanShift*1_000_000L,spanSample);
                    if(spanSample<=0 || localPpm>MaxLocalBurstRatePpm)
                        return Fail("QPC_REANCHOR_BUDGET_EXCEEDED",seq,n,flags,true,stepErr,qpcDrift,epochResidual,
                            UncertainCount,ReanchorCount,TwoClockReconciler.ToMs(totalReanchor100ns)) with {Evidence=new(shift100ns,deltaSample100ns,intervalRatePpm,localPpm,spanSample<=0?"NONPOSITIVE_SPAN":"LOCAL_BURST_RATE")};
                }

                long elapsedWindow=Math.Min(newEpochBase,RollingWindow100ns);
                long sustainedCap=Math.Max(WarmupFloor60s100ns,elapsedWindow/20); // max(360 ms, 5% of rolling 60 s)

                if(burstCount+1>MaxReanchorBurstEvents ||
                   checked(burstSum+shift100ns)>MaxReanchorBurst100ns ||
                   checked(burstExcessSum+excess100ns)>MaxExcessBurst100ns ||
                   sustainedCount+1>MaxReanchorSustainedEvents60s ||
                   checked(sustainedSum+shift100ns)>sustainedCap ||
                   checked(sustainedExcessSum+excess100ns)>MaxExcessSustained60s100ns)
                    return Fail("QPC_REANCHOR_BUDGET_EXCEEDED",seq,n,flags,true,stepErr,qpcDrift,epochResidual,
                        UncertainCount,ReanchorCount,TwoClockReconciler.ToMs(totalReanchor100ns)) with {
                        Evidence=new(shift100ns,deltaSample100ns,intervalRatePpm,localPpm,
                            burstCount+1>MaxReanchorBurstEvents?"BURST_COUNT":
                            burstSum+shift100ns>MaxReanchorBurst100ns?"BURST_SHIFT":
                            burstExcessSum+excess100ns>MaxExcessBurst100ns?"BURST_EXCESS":
                            sustainedCount+1>MaxReanchorSustainedEvents60s?"SUSTAINED_COUNT":
                            sustainedSum+shift100ns>sustainedCap?"SUSTAINED_SHIFT":"SUSTAINED_EXCESS")};

                recentReanchors.Add((newEpochBase,prevSampleElapsed100ns,shift100ns,excess100ns));
                lastReanchorSample100ns=prevSampleElapsed100ns;
                ReanchorCount=checked(ReanchorCount+1);
                totalReanchor100ns=checked(totalReanchor100ns+shift100ns);
                totalExcessReanchor100ns=checked(totalExcessReanchor100ns+excess100ns);
                if(intervalRatePpm>maxObservedIntervalRatePpm) maxObservedIntervalRatePpm=intervalRatePpm;

                long clampedRate=Math.Min(MaxSteadyRatePpm,intervalRatePpm);
                if(ReanchorCount==1){
                    warmupRate1=clampedRate;
                    learnedRatePpm=clampedRate;
                }else if(ReanchorCount==2){
                    warmupRate2=clampedRate;
                    learnedRatePpm=(warmupRate1+warmupRate2)/2;
                }else if(ReanchorCount==3){
                    learnedRatePpm=(warmupRate1<warmupRate2/2)
                        ? (warmupRate2+clampedRate)/2
                        : (warmupRate1+warmupRate2+clampedRate)/3;
                    rateLocked=true;
                }else if(deltaSample100ns<=ReanchorBurstWindow100ns && intervalRatePpm<=learnedRatePpm+MaxRateStepChangePpm){
                    learnedRatePpm=(learnedRatePpm*7+clampedRate)/8;
                }

                RecordTelemetry(stepErr,qpcDrift);
                CommitNewEpoch(newEpochBase,n,at);
                return new(ClockKind.ContinueWithUncertainInterval,0,newEpochBase,stepErr,qpcDrift,0,
                    0,null,null,null,prevTimelineEnd100ns,newEpochBase,"qpc_epoch_reanchor","QPC_DRIFT_REANCHOR") {Evidence=new(shift100ns,deltaSample100ns,intervalRatePpm,localPpm,null)};
            }

            RecordTelemetry(stepErr,qpcDrift);
            CommitSameEpoch(n,at);
            return new(ClockKind.Continue,0,prevTimelineEnd100ns,stepErr,qpcDrift,epochResidual,0,null,null,null);
        }

        // Isolated bounded positive QPC jump (+20..+50 ms) under strict Budget A.
        if(stepErr>NormalStepTolerance100ns && stepErr<=MaxUnverifiedStep100ns){
            long newTimelineStart100ns=checked(prevTimelineEnd100ns+stepErr);
            long adjustedResidual=checked((at-t0)-newTimelineStart100ns);
            if(Math.Abs(adjustedResidual)>MaxEpochResidual100ns)
                return Fail("QPC_DRIFT",seq,n,flags,true,stepErr,qpcDrift,adjustedResidual);

            long cutoff=newTimelineStart100ns-RollingWindow100ns;
            recentJumps.RemoveAll(j=>j.End100ns<=cutoff);
            long window100ns=0;
            foreach(var j in recentJumps) window100ns=checked(window100ns+j.Step100ns);
            if(recentJumps.Count+1>MaxUnverifiedEventsRolling60s || checked(window100ns+stepErr)>MaxUnverified100nsRolling60s)
                return Fail("GAP_BUDGET_EXCEEDED",seq,n,flags,true,stepErr,qpcDrift,adjustedResidual,
                    UncertainCount,ReanchorCount,TwoClockReconciler.ToMs(totalReanchor100ns));

            recentJumps.Add((newTimelineStart100ns,stepErr));
            UncertainCount=checked(UncertainCount+1);
            totalUnverifiedJump100ns=checked(totalUnverifiedJump100ns+stepErr);
            RecordTelemetry(stepErr,qpcDrift);
            CommitNewEpoch(newTimelineStart100ns,n,at);
            return new(ClockKind.ContinueWithUncertainInterval,0,newTimelineStart100ns,stepErr,qpcDrift,adjustedResidual,
                0,null,null,null,prevTimelineEnd100ns,newTimelineStart100ns,"unverified_qpc_step","QPC_STEP_UNVERIFIED");
        }

        return Fail("QPC_STEP",seq,n,flags,true,stepErr,qpcDrift,epochResidual);
    }

    void RecordTelemetry(long stepErr,long qpcDrift)
    {
        if(!hasSteps){ hasSteps=true; minStepErr=stepErr; maxStepErr=stepErr; }
        else { if(stepErr<minStepErr) minStepErr=stepErr; if(stepErr>maxStepErr) maxStepErr=stepErr; }
        if(Math.Abs(qpcDrift)>Math.Abs(maxRawDrift)) maxRawDrift=qpcDrift;
        finalRawDrift=qpcDrift;
    }

    void CommitSameEpoch(int n,long at)
    {
        tPrev=at;
        nPrev=n;
        totalSamples=checked(totalSamples+n);
        epochSamples=checked(epochSamples+n);
        expectedSeq=checked(expectedSeq+1);
    }

    void CommitNewEpoch(long newEpochBase100ns,int n,long at)
    {
        tPrev=at;
        nPrev=n;
        totalSamples=checked(totalSamples+n);
        epochBase100ns=newEpochBase100ns;
        epochSamples=n;
        expectedSeq=checked(expectedSeq+1);
    }

    ClockOutcome Fail(string code,long seq,int n,uint flags,bool tsValid,long? stepErr,long? qpcDrift,
        long? residual=null,int? priorEvents=null,int? priorReanchors=null,long? totalReanchorMs=null)
        =>new(ClockKind.Fault,0,0,stepErr,qpcDrift,residual,0,null,null,
            new(channel,code,seq,n,flags,tsValid,stepErr,qpcDrift,null,residual,priorEvents,null,"qpc-only",0,null,
                priorReanchors,totalReanchorMs));
}

// Shared two-channel session anchor & startup mode/rate probe coordinator.
// Buffers early packets (bounded) until ALL THREE hold:
//   (1) both channels deliver a valid seq 0 (shared originQpc = min(T0_remote, T0_mic)),
//   (2) remote's bounded 3-packet startup probe locks an immutable mode (device-qpc@16k or qpc-only), AND
//   (3) mic's bounded 3-packet startup probe proves an immutable device-position rate (delivered 16 kHz OR verified mix rate).
// Mic is ALWAYS device-qpc and never silently downgraded.
internal sealed class SessionClock
{
    internal const long MaxInitialSkew100ns=20_000_000L;       // 2000 ms
    internal const long LiveStartPastSlack100ns=5_000_000L;    // -500 ms before Start()
    internal const long LiveStartFutureSlack100ns=20_000_000L; // +2000 ms after Start()
    internal const int StartupProbePackets=3;                  // seq 0, 1, 2
    internal const int MaxStartupBufferItems=64;

    readonly int sampleRateHz;
    readonly int? micMixRateHz;
    readonly bool allowRemoteQpcFallback;
    readonly bool allowMicRateProbe;
    readonly ulong? liveStartQpc100ns;
    readonly List<BufferedRaw> startupBuffer=[];
    readonly List<(long Seq,int N,uint Flags,ulong Pos,ulong Qpc)> remoteProbe=[];
    readonly List<(long Seq,int N,uint Flags,ulong Pos,ulong Qpc)> micProbe=[];

    TwoClockReconciler? remoteDevice;
    QpcOnlyReconciler? remoteQpcOnly;
    TwoClockReconciler? micDevice;
    ChannelClockMode? remoteMode;
    ChannelClockMode? micMode;

    ulong? t0Remote,t0Mic,originQpc;
    long offsetRemote,offsetMic;
    bool modesEmitted;

    sealed record BufferedRaw(Guid Session,string Channel,long Sequence,uint Flags,ulong DevicePos,ulong Qpc100ns,
        ClockOutcome? Outcome,short[] Pcm,bool Silent);

    internal SessionClock(ulong? liveStartQpc100ns=null,int sampleRateHz=PacketClock.ExpectedSampleRateHz,
        bool allowRemoteQpcFallback=false,bool allowMicRateProbe=false,int? micMixRateHz=null)
    {
        this.liveStartQpc100ns=liveStartQpc100ns;
        this.sampleRateHz=sampleRateHz;
        this.allowRemoteQpcFallback=allowRemoteQpcFallback;
        this.allowMicRateProbe=allowMicRateProbe;
        this.micMixRateHz=micMixRateHz;
        if(!allowRemoteQpcFallback){
            remoteDevice=new("remote",sampleRateHz,sampleRateHz,null);
            remoteMode=new("device-qpc",true,false,"DEVICE_POSITION_REQUIRED",sampleRateHz,null);
        }
        if(!allowMicRateProbe){
            micDevice=new("mic",sampleRateHz,sampleRateHz,micMixRateHz);
            micMode=new("device-qpc",true,false,"DEVICE_POSITION_ADVANCING",sampleRateHz,micMixRateHz);
        }
    }

    internal bool Anchored=>originQpc.HasValue && remoteMode!=null && micMode!=null;
    internal long RemoteOffset100ns=>offsetRemote;
    internal long MicOffset100ns=>offsetMic;
    internal ChannelClockMode? RemoteMode=>remoteMode;
    internal ChannelClockMode? MicMode=>micMode;

    internal static ulong QueryQpc100ns()
    {
        long count=Stopwatch.GetTimestamp();
        long freq=Stopwatch.Frequency;
        if(count<=0 || freq<=0) throw new InvalidOperationException("CLOCK_INVALID");
        Int128 scaled=((Int128)count*PacketClock.QpcUnitsPerSecond)/freq;
        if(scaled<=0 || scaled>(Int128)PacketClock.MaxSafeInt)
            throw new InvalidOperationException("CLOCK_INVALID");
        return (ulong)scaled;
    }

    // Validate packet metadata BEFORE allocating or copying PCM.
    internal ClockOutcome Validate(string channel,long seq,int n,uint flags,ulong devicePos,ulong qpc100ns)
    {
        if(channel=="remote"){
            if(remoteMode!=null)
                return remoteQpcOnly!=null
                    ? remoteQpcOnly.Check(seq,n,flags,devicePos,qpc100ns)
                    : remoteDevice!.Check(seq,n,flags,devicePos,qpc100ns);
            return ValidateRemoteProbe(seq,n,flags,devicePos,qpc100ns);
        }
        if(channel=="mic"){
            if(micMode!=null)
                return micDevice!.Check(seq,n,flags,devicePos,qpc100ns);
            return ValidateMicProbe(seq,n,flags,devicePos,qpc100ns);
        }
        throw new ArgumentException("Invalid channel",nameof(channel));
    }

    ClockOutcome ValidateRemoteProbe(long seq,int n,uint flags,ulong devicePos,ulong qpc100ns)
    {
        try {
            if(CheckProbeCommon("remote",remoteProbe,seq,n,flags,devicePos,qpc100ns,null) is {} err) return err;
            if(remoteProbe.Count>0){
                var prev=remoteProbe[^1];
                long at=checked((long)qpc100ns), tPrev=checked((long)prev.Qpc), t0=checked((long)remoteProbe[0].Qpc);
                long prevSamples=0;
                foreach(var p in remoteProbe) prevSamples=checked(prevSamples+p.N);
                long stepErr=checked(at-tPrev-(long)prev.N*PacketClock.UnitsPerSample);
                long qpcDrift=checked(at-t0-prevSamples*PacketClock.UnitsPerSample);

                ulong dExpected=checked(prev.Pos+(ulong)prev.N);
                if(devicePos<prev.Pos) return ProbeFail("remote","DEVICE_POSITION_BACKWARD",seq,n,flags,true,stepErr,qpcDrift);
                if(devicePos==prev.Pos && prev.Pos!=0)
                    return ProbeFail("remote","DEVICE_POSITION_STALLED",seq,n,flags,true,stepErr,qpcDrift,-(long)prev.N);
                if(devicePos>prev.Pos && devicePos<dExpected)
                    return ProbeFail("remote","DEVICE_POSITION_OVERLAP",seq,n,flags,true,stepErr,qpcDrift);

                if(remoteProbe[0].Pos==0 && remoteProbe.Count==2){
                    bool prevWasZero=remoteProbe[1].Pos==0;
                    bool curIsZero=devicePos==0;
                    if(prevWasZero && !curIsZero)
                        return ProbeFail("remote","DEVICE_POSITION_INCONSISTENT",seq,n,flags,true,stepErr,qpcDrift);
                    if(!prevWasZero && devicePos==prev.Pos)
                        return ProbeFail("remote","DEVICE_POSITION_STALLED",seq,n,flags,true,stepErr,qpcDrift,-(long)prev.N);
                }

                if(devicePos==0 && (Math.Abs(stepErr)>TwoClockReconciler.NormalStepTolerance100ns ||
                    Math.Abs(qpcDrift)>TwoClockReconciler.MaxResidual100ns))
                    return ProbeFail("remote",Math.Abs(stepErr)>TwoClockReconciler.NormalStepTolerance100ns?"QPC_STEP":"QPC_DRIFT",
                        seq,n,flags,true,stepErr,qpcDrift);
            }
            remoteProbe.Add((seq,n,flags,devicePos,qpc100ns));
            return new(ClockKind.Continue,0,0,null,null,0,0,null,null,null);
        } catch(OverflowException) {
            return ProbeFail("remote","CLOCK_OVERFLOW",seq,n,flags,false);
        }
    }

    ClockOutcome ValidateMicProbe(long seq,int n,uint flags,ulong devicePos,ulong qpc100ns)
    {
        try {
            if(micMixRateHz is int mr && !PacketClock.IsSupportedDeviceRate(mr))
                return ProbeFail("mic","UNSUPPORTED_MIX_RATE",seq,n,flags,false,mixRateHz:mr);
            if(CheckProbeCommon("mic",micProbe,seq,n,flags,devicePos,qpc100ns,micMixRateHz) is {} err) return err;
            if(micProbe.Count>0){
                var prev=micProbe[^1];
                long at=checked((long)qpc100ns), tPrev=checked((long)prev.Qpc), t0=checked((long)micProbe[0].Qpc);
                long prevSamples=0;
                foreach(var p in micProbe) prevSamples=checked(prevSamples+p.N);
                long stepErr=checked(at-tPrev-(long)prev.N*PacketClock.UnitsPerSample);
                long qpcDrift=checked(at-t0-prevSamples*PacketClock.UnitsPerSample);

                if(devicePos==prev.Pos)
                    return ProbeFail("mic","DEVICE_POSITION_STALLED",seq,n,flags,true,stepErr,qpcDrift,-(long)prev.N,micMixRateHz);
                if(devicePos<prev.Pos)
                    return ProbeFail("mic","DEVICE_POSITION_BACKWARD",seq,n,flags,true,stepErr,qpcDrift,null,micMixRateHz);
                if(Math.Abs(stepErr)>TwoClockReconciler.NormalStepTolerance100ns)
                    return ProbeFail("mic","QPC_STEP",seq,n,flags,true,stepErr,qpcDrift,null,micMixRateHz);
                if(Math.Abs(qpcDrift)>TwoClockReconciler.MaxResidual100ns)
                    return ProbeFail("mic","QPC_RESIDUAL",seq,n,flags,true,stepErr,qpcDrift,null,micMixRateHz);
            }
            micProbe.Add((seq,n,flags,devicePos,qpc100ns));
            return new(ClockKind.Continue,0,0,null,null,0,0,null,null,null);
        } catch(OverflowException) {
            return ProbeFail("mic","CLOCK_OVERFLOW",seq,n,flags,false,mixRateHz:micMixRateHz);
        }
    }

    ClockOutcome? CheckProbeCommon(string ch,List<(long Seq,int N,uint Flags,ulong Pos,ulong Qpc)> probe,
        long seq,int n,uint flags,ulong devicePos,ulong qpc100ns,int? mixRate)
    {
        if(sampleRateHz!=PacketClock.ExpectedSampleRateHz)
            return ProbeFail(ch,"UNSUPPORTED_RATE",seq,n,flags,false,mixRateHz:mixRate);
        if(n<=0) return ProbeFail(ch,"PACKET_EMPTY",seq,n,flags,false,mixRateHz:mixRate);
        if(n>PacketClock.MaxPacketSamples) return ProbeFail(ch,"PACKET_OVERSIZE",seq,n,flags,false,mixRateHz:mixRate);
        if((flags & ~PacketClock.KnownFlagsMask)!=0) return ProbeFail(ch,"FLAGS_UNKNOWN",seq,n,flags,false,mixRateHz:mixRate);
        if((flags & 4u)!=0) return ProbeFail(ch,"TIMESTAMP_ERROR",seq,n,flags,false,mixRateHz:mixRate);
        if(qpc100ns==0) return ProbeFail(ch,"TIMESTAMP_ZERO",seq,n,flags,false,mixRateHz:mixRate);
        if(qpc100ns>PacketClock.MaxSafeInt) return ProbeFail(ch,"TIMESTAMP_RANGE",seq,n,flags,false,mixRateHz:mixRate);
        if(seq!=probe.Count) return ProbeFail(ch,"SEQUENCE_MISMATCH",seq,n,flags,true,mixRateHz:mixRate);
        if(seq>0 && (flags & 1u)!=0) return ProbeFail(ch,"DATA_DISCONTINUITY",seq,n,flags,true,mixRateHz:mixRate);
        if(probe.Count>0 && (long)qpc100ns<=(long)probe[^1].Qpc){
            var prev=probe[^1];
            long stepErr=checked((long)qpc100ns-(long)prev.Qpc-(long)prev.N*PacketClock.UnitsPerSample);
            long prevSamples=0;
            foreach(var p in probe) prevSamples=checked(prevSamples+p.N);
            long qpcDrift=checked((long)qpc100ns-(long)probe[0].Qpc-prevSamples*PacketClock.UnitsPerSample);
            return ProbeFail(ch,"TIMESTAMP_NONMONOTONIC",seq,n,flags,true,stepErr,qpcDrift,null,mixRate);
        }
        return null;
    }

    // Prove mic's device-position clock rate strictly from the candidate set {16000} U ({micMixRateHz} if valid).
    // Requires EXACTLY ONE candidate to match all startup intervals cleanly against both delivered PCM and QPC.
    (int? ProvenRate,string? FailCode) ResolveMicRate()
    {
        var candidates=new List<int>{PacketClock.ExpectedSampleRateHz};
        if(micMixRateHz is int mr && mr!=PacketClock.ExpectedSampleRateHz && PacketClock.IsSupportedDeviceRate(mr))
            candidates.Add(mr);

        var matched=new List<int>();
        foreach(int cand in candidates){
            var test=new TwoClockReconciler("mic",sampleRateHz,cand,micMixRateHz);
            bool ok=true;
            foreach(var p in micProbe){
                var o=test.Check(p.Seq,p.N,p.Flags,p.Pos,p.Qpc);
                if(o.Kind!=ClockKind.Continue || (o.Residual100ns is long r && Math.Abs(r)>TwoClockReconciler.NormalStepTolerance100ns)){
                    ok=false;
                    break;
                }
            }
            if(ok) matched.Add(cand);
        }
        if(matched.Count==1) return (matched[0],null);
        return (null,matched.Count==0?"DEVICE_RATE_UNPROVEN":"DEVICE_RATE_AMBIGUOUS");
    }

    static ClockOutcome ProbeFail(string ch,string code,long seq,int n,uint flags,bool tsValid,
        long? stepErr=null,long? qpcDrift=null,long? dGap=null,int? mixRateHz=null)
        =>new(ClockKind.Fault,0,0,stepErr,qpcDrift,null,dGap??0,null,null,
            new(ch,code,seq,n,flags,tsValid,stepErr,qpcDrift,dGap,null,null,null,"probe",null,mixRateHz));

    internal bool Accept(Guid session,string channel,long seq,uint flags,ulong qpc100ns,ClockOutcome outcome,
        short[] pcm,bool silent,List<SelectedWasapi.StreamItem> ready,out PacketFault? fault,ulong devicePos=0)
    {
        fault=null;
        if(outcome.Kind==ClockKind.Fault){
            Array.Clear(pcm);
            Clear();
            fault=outcome.Fault;
            return false;
        }
        try {
            if(seq==0){
                if(liveStartQpc100ns is ulong startQpc){
                    long delta=checked((long)qpc100ns-(long)startQpc);
                    if(delta<-LiveStartPastSlack100ns || delta>LiveStartFutureSlack100ns){
                        Array.Clear(pcm);
                        Clear();
                        fault=new(channel,"ANCHOR_OUT_OF_RANGE",seq,pcm.Length,flags,true,null,null);
                        return false;
                    }
                }
                if(channel=="remote") t0Remote=qpc100ns;
                else t0Mic=qpc100ns;
            }

            bool justLockedRemote=false;
            if(channel=="remote" && remoteMode==null && remoteProbe.Count>=StartupProbePackets){
                bool allZero=remoteProbe.All(p=>p.Pos==0);
                if(allZero){
                    remoteQpcOnly=new("remote",sampleRateHz);
                    remoteMode=new("qpc-only",false,true,"DEVICE_POSITION_UNAVAILABLE",0,null);
                }else{
                    remoteDevice=new("remote",sampleRateHz,sampleRateHz,null);
                    remoteMode=new("device-qpc",true,false,"DEVICE_POSITION_ADVANCING",sampleRateHz,null);
                }
                justLockedRemote=true;
            }

            bool justLockedMic=false;
            if(channel=="mic" && micMode==null && micProbe.Count>=StartupProbePackets){
                var (proven,failCode)=ResolveMicRate();
                if(proven==null){
                    Array.Clear(pcm);
                    Clear();
                    var last=micProbe[^1];
                    fault=new("mic",failCode!,last.Seq,last.N,last.Flags,true,null,null,null,null,null,null,"probe",null,micMixRateHz);
                    return false;
                }
                int rateHz=proven.Value;
                micDevice=new("mic",sampleRateHz,rateHz,micMixRateHz);
                string reason=rateHz==sampleRateHz?"DEVICE_POSITION_ADVANCING":"DEVICE_POSITION_MIX_RATE";
                micMode=new("device-qpc",true,false,reason,rateHz,micMixRateHz);
                justLockedMic=true;
            }

            if(!modesEmitted){
                if(startupBuffer.Count>=MaxStartupBufferItems){
                    Array.Clear(pcm);
                    Clear();
                    fault=new(channel,"ANCHOR_INCOMPLETE",seq,pcm.Length,flags,true,null,null);
                    return false;
                }
                bool deferRemote=channel=="remote" && (remoteMode==null || justLockedRemote);
                bool deferMic=channel=="mic" && (micMode==null || justLockedMic);
                ulong storedPos=deferRemote ? remoteProbe[^1].Pos : deferMic ? micProbe[^1].Pos : devicePos;
                ClockOutcome? storedOutcome=(deferRemote || deferMic) ? null : outcome;
                startupBuffer.Add(new(session,channel,seq,flags,storedPos,qpc100ns,storedOutcome,pcm,silent));

                if(justLockedRemote && !ReplayBuffered("remote",out fault)) return false;
                if(justLockedMic && !ReplayBuffered("mic",out fault)) return false;

                if(t0Remote.HasValue && t0Mic.HasValue && remoteMode!=null && micMode!=null){
                    long skew=checked((long)t0Remote.Value-(long)t0Mic.Value);
                    if(Math.Abs(skew)>MaxInitialSkew100ns){
                        Clear();
                        fault=new(channel,"ANCHOR_SKEW_EXCEEDED",seq,pcm.Length,flags,true,null,null);
                        return false;
                    }
                    originQpc=Math.Min(t0Remote.Value,t0Mic.Value);
                    offsetRemote=checked((long)(t0Remote.Value-originQpc.Value));
                    offsetMic=checked((long)(t0Mic.Value-originQpc.Value));
                    modesEmitted=true;

                    ready.Add(new SelectedWasapi.ModeNotice(session,"remote",remoteMode.Mode,
                        remoteMode.DeviceClockAvailable,remoteMode.TimingUncertain,remoteMode.Reason,
                        remoteMode.DevicePositionRateHz,remoteMode.MixSampleRateHz));
                    ready.Add(new SelectedWasapi.ModeNotice(session,"mic",micMode.Mode,
                        micMode.DeviceClockAvailable,micMode.TimingUncertain,micMode.Reason,
                        micMode.DevicePositionRateHz,micMode.MixSampleRateHz));

                    foreach(var b in startupBuffer){
                        if(!Emit(b.Session,b.Channel,b.Sequence,b.Flags,b.DevicePos,b.Qpc100ns,b.Outcome!,b.Pcm,b.Silent,ready,out fault)){
                            Clear();
                            return false;
                        }
                    }
                    startupBuffer.Clear();
                }
                return true;
            }

            return Emit(session,channel,seq,flags,devicePos,qpc100ns,outcome,pcm,silent,ready,out fault);
        } catch(OverflowException) {
            Array.Clear(pcm);
            Clear();
            fault=new(channel,"CLOCK_OVERFLOW",seq,pcm.Length,flags,true,null,null);
            return false;
        }
    }

    bool ReplayBuffered(string ch,out PacketFault? fault)
    {
        fault=null;
        for(int i=0;i<startupBuffer.Count;i++){
            var b=startupBuffer[i];
            if(b.Channel!=ch || b.Outcome!=null) continue;
            var resolved=ch=="remote"
                ? (remoteQpcOnly!=null
                    ? remoteQpcOnly.Check(b.Sequence,b.Pcm.Length,b.Flags,b.DevicePos,b.Qpc100ns)
                    : remoteDevice!.Check(b.Sequence,b.Pcm.Length,b.Flags,b.DevicePos,b.Qpc100ns))
                : micDevice!.Check(b.Sequence,b.Pcm.Length,b.Flags,b.DevicePos,b.Qpc100ns);
            if(resolved.Kind==ClockKind.Fault){
                Clear();
                fault=resolved.Fault;
                return false;
            }
            startupBuffer[i]=b with {Outcome=resolved};
        }
        return true;
    }

    bool Emit(Guid session,string channel,long seq,uint flags,ulong devicePos,ulong qpc100ns,ClockOutcome outcome,
        short[] pcm,bool silent,List<SelectedWasapi.StreamItem> ready,out PacketFault? fault)
    {
        fault=null;
        long relQpc=checked((long)qpc100ns-(long)originQpc!.Value);
        if(relQpc<0 || (ulong)relQpc>PacketClock.MaxSafeInt){
            Array.Clear(pcm);
            fault=new(channel,"ANCHOR_INVALID",seq,pcm.Length,flags,true,outcome.StepError100ns,outcome.QpcDrift100ns,
                outcome.DeviceGapSamples,outcome.Residual100ns);
            return false;
        }
        long anchorOffset=channel=="remote"?offsetRemote:offsetMic;
        if(outcome.Kind==ClockKind.ContinueWithGap){
            long gapStart100ns=checked(anchorOffset+(outcome.GapStart100ns ?? outcome.GapStartFrame!.Value*PacketClock.UnitsPerSample));
            long gapEnd100ns=checked(anchorOffset+(outcome.GapEnd100ns ?? outcome.GapEndFrame!.Value*PacketClock.UnitsPerSample));
            int startMs=TwoClockReconciler.ToMs(gapStart100ns);
            int endMs=TwoClockReconciler.ToMs(gapEnd100ns);
            ready.Add(new SelectedWasapi.GapNotice(session,channel,seq,outcome.GapStartFrame!.Value,
                outcome.GapEndFrame!.Value,outcome.DeviceGapSamples,startMs,endMs,
                outcome.StepError100ns!.Value,outcome.Residual100ns!.Value));
        }else if(outcome.Kind==ClockKind.ContinueWithUncertainInterval){
            long uStart100ns=checked(anchorOffset+outcome.UncertainStart100ns!.Value);
            long uEnd100ns=checked(anchorOffset+outcome.UncertainEnd100ns!.Value);
            int startMs=TwoClockReconciler.ToMs(uStart100ns);
            int endMs=TwoClockReconciler.ToMs(uEnd100ns);
            ready.Add(new SelectedWasapi.UncertainNotice(session,channel,seq,startMs,endMs,
                outcome.UncertainKind!,outcome.UncertainReason!,
                outcome.StepError100ns!.Value,outcome.Residual100ns!.Value,
                outcome.GapStartFrame,outcome.GapEndFrame,outcome.DeviceGapSamples));
        }else if(outcome.Kind==ClockKind.ContinueWithTimingWarning){
            long at100ns=checked(anchorOffset+outcome.DeviceTimeline100ns);
            int atMs=TwoClockReconciler.ToMs(at100ns);
            ready.Add(new SelectedWasapi.TimingNotice(session,channel,seq,atMs,
                outcome.StepError100ns!.Value,outcome.Residual100ns!.Value));
        }
        bool posZero=devicePos==0;
        ready.Add(new SelectedWasapi.Packet(session,channel,seq,qpc100ns,pcm,silent,flags,
            outcome.RelativeDevicePos,relQpc,posZero));
        return true;
    }

    internal void Clear()
    {
        foreach(var item in startupBuffer) Array.Clear(item.Pcm);
        startupBuffer.Clear();
    }
}
