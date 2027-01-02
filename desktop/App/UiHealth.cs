using System.Windows.Threading;
namespace Verba;

// Only completed UI work can acknowledge a pulse. One queued or executing
// callback at a time, including nested dispatcher loops.
internal sealed class TrayPump(Dispatcher dispatcher,Action tick) {
    int queued;
    internal bool Waiting=>Volatile.Read(ref queued)!=0;
    internal void Request(){
        if(dispatcher.HasShutdownStarted || Interlocked.CompareExchange(ref queued,1,0)!=0)return;
        dispatcher.InvokeAsync(()=>{
            try{dispatcher.VerifyAccess();tick();}
            finally{Volatile.Write(ref queued,0);}
        },DispatcherPriority.Normal);
    }
}

internal sealed class UiHealth {
    long beat=Environment.TickCount64;
    internal volatile string Stage="STARTUP";
    readonly long bootOrigin=Environment.TickCount64;
    readonly System.Collections.Concurrent.ConcurrentQueue<string> bootPhases=new();
    internal volatile string BootStage="CONSTRUCT";
    internal void BootMark(string phase){BootStage=phase;bootPhases.Enqueue($"{phase}:{Environment.TickCount64-bootOrigin}ms");while(bootPhases.Count>32)bootPhases.TryDequeue(out _);}
    internal string BootSummary=>string.Join(", ",bootPhases.ToArray());
    readonly System.Collections.Concurrent.ConcurrentQueue<string> nativeTrayPhases=new();
    internal volatile string NativeTrayStage="OFF";
    internal void NativeTrayMark(string phase){NativeTrayStage=phase;nativeTrayPhases.Enqueue($"{phase}:{Environment.TickCount64-bootOrigin}ms");while(nativeTrayPhases.Count>32)nativeTrayPhases.TryDequeue(out _);}
    internal volatile bool Parked;
    internal volatile string Episode="ARMED";
    internal volatile string Mode="OFF";
    internal volatile string Armed="DISARMED";
    internal volatile string Outcome="NONE";
    internal long LastSample=-1;
    internal int ParkTicks,Stale,Attempts,Shown,Polls,WindowTicks,FallbackTicks;
    internal volatile bool PendingPulse;
    internal bool Due=>Age>=(Parked?200:500);
    string? firstTimeout;
    internal long Age=>Environment.TickCount64-Interlocked.Read(ref beat);
    internal void Complete(bool parked){
        if(parked)ParkTicks++;else WindowTicks++;
        Interlocked.Exchange(ref beat,Environment.TickCount64);
        Stage=parked?"PARKED_WAIT":"WINDOW_WAIT";
    }
    internal void Timeout()=>Interlocked.CompareExchange(ref firstTimeout,Stage,null);
    static string Bucket(long ms)=>ms switch{<0=>"NONE",<500=>"LT_500MS",<=1500=>"LE_1500MS",<=3000=>"LE_3S",_=>"GT_3S"};
    internal object Snapshot(string? blocked){
        var sample=Interlocked.Read(ref LastSample);
        return new { schemaVersion=1,parked=Parked,stage=Stage,bootStage=BootStage,bootPhases=bootPhases.ToArray(),nativeTrayStage=NativeTrayStage,nativeTrayPhases=nativeTrayPhases.ToArray(),firstTimeoutStage=Volatile.Read(ref firstTimeout),
            windowTicks=WindowTicks,fallbackTicks=FallbackTicks,pendingPulse=PendingPulse,
            uiAge=Bucket(Age),mode=blocked??Mode,armed=Armed,episode=Episode,parkTicks=ParkTicks,provider=Outcome,
            sampleAge=Bucket(sample<0?-1:Environment.TickCount64-sample),polls=Polls,
            stale=Stale,cardAttempts=Attempts,cardShown=Shown };
    }
}
