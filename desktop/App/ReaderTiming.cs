using System.Diagnostics;

namespace Verba;

// One writer per session. Only relative times and packet metadata cross the IPC boundary.
internal sealed class ReaderTiming
{
    readonly object gate=new();
    long origin=Stopwatch.GetTimestamp();
    internal void Begin()=>origin=Stopwatch.GetTimestamp();
    internal long Us=>Stopwatch.GetElapsedTime(origin).Ticks/10;
    internal readonly record struct Check(string Stage,long StartUs,long EndUs,bool Passed);
    internal readonly record struct Sample(long Seq,long AtUs,long? IntervalUs,long? Step100ns,
        long? VerifyStartUs,long? VerifyEndUs,bool? CrossedPeriodic,uint NextFrames,int Frames,
        int NativeQueueDepth);
    Check? last;
    int failures;
    readonly Distribution startup=new(),periodic=new();
    sealed class Distribution {
        int count;
        long max,total;
        readonly int[] bins=new int[8];
        internal void Add(long us){
            count++;total+=us;max=Math.Max(max,us);
            bins[us<=1000?0:us<=5000?1:us<=10000?2:us<=20000?3:us<=30000?4:us<=45000?5:us<=65000?6:7]++;
        }
        internal object Copy()=>new{count,maxUs=max,totalUs=total,bins=(int[])bins.Clone()};
    }
    internal void Verify(string stage,Action action){
        long start=Us;bool passed=false;
        try{action();passed=true;}
        finally{Checked(stage,start,Us,passed);}
    }
    internal void Checked(string stage,long start,long end,bool passed){
        lock(gate){
            last=new(stage,start,end,passed);
            (stage=="periodic"?periodic:startup).Add(end-start);
            if(!passed)failures++;
        }
    }
    sealed class Side {
        internal int? hr;
        internal uint? buffer;
        internal readonly Distribution across=new(),other=new();
        internal long? previousUs;
        internal ulong? stamp;
        internal int n,empty,reads,steps,acrossSteps,invalid;
        internal Sample? firstStep,lastStep,longest,fault,lastRead;
        internal readonly Sample[] ring=new Sample[6];
        internal object Copy(){
            int count=Math.Min(steps,ring.Length);
            var recent=new Sample[count];
            for(int i=0;i<count;i++)recent[i]=ring[(steps-count+i)%ring.Length];
            return new{bufferHr=hr,bufferFrames=buffer,emptyPolls=empty,reads,
                acrossVerify=across.Copy(),otherIntervals=other.Copy(),steps,acrossSteps,invalid,
                firstStep,lastStep,longest,fault,lastRead,recent,omitted=steps-count};
        }
    }
    readonly Side remote=new(),mic=new();
    Side For(string ch)=>ch=="mic"?mic:remote;
    internal void Buffer(string ch,int hr,uint frames){
        lock(gate){var s=For(ch);s.hr=hr;s.buffer=hr>=0?frames:null;}
    }
    internal void Empty(string ch){lock(gate)For(ch).empty++;}
    internal void Read(string ch,long seq,long at,uint available,int frames,uint flags,ulong stamp,int depth){
        lock(gate){
            var s=For(ch);
            var gap=at-s.previousUs;
            bool? crossed=gap==null?null:last is {Stage:"periodic"} v && v.StartUs>=s.previousUs && v.EndUs<=at;
            if(gap is long us)(crossed==true?s.across:s.other).Add(us);
            bool valid=(flags&4)==0 && stamp>0 && stamp<=PacketClock.MaxSafeInt;
            long? step=valid && s.stamp is ulong prev?(long)stamp-(long)prev-s.n*625L:null;
            if(!valid)s.invalid++;
            var item=new Sample(seq,at,gap,step,last?.StartUs,last?.EndUs,crossed,available,frames,depth);
            s.lastRead=item;s.reads++;
            if(gap!=null && (s.longest==null || gap>s.longest?.IntervalUs))s.longest=item;
            if(step is >50000 or < -50000){
                s.firstStep??=item;s.lastStep=item;
                s.ring[s.steps++%s.ring.Length]=item;
                if(crossed==true)s.acrossSteps++;
            }
            s.previousUs=at;s.stamp=valid?stamp:null;s.n=frames;
        }
    }
    internal void Fault(string ch){lock(gate){var s=For(ch);s.fault??=s.lastRead;}}
    internal object Snapshot(){
        lock(gate)return new{version=1,origin="traceBeginStopwatch",unit="us",
            upperUs=new[]{1000,5000,10000,20000,30000,45000,65000},
            startup=startup.Copy(),periodic=periodic.Copy(),failures,last,remote=remote.Copy(),mic=mic.Copy()};
    }
}
