namespace Verba;

// Only for the two explicitly reviewed system endpoints. No worker, extra PCM queue or timer.
internal sealed class SystemDrain(long start, Func<long> tick, Action verify,
                                  Func<bool> remote, Func<bool> mic)
{
    internal const int Cap=4;
    long checkedAt=start,lastRemote=start,lastMic=start;

    // True requests an immediate new pass. Both endpoints must be empty to sleep.
    internal bool Pass(CancellationToken stop)
    {
        for(int round=0;round<Cap;round++){
            stop.ThrowIfCancellationRequested();
            long now=tick();
            if(now-checkedAt>=300){
                verify();
                checkedAt=now;
                stop.ThrowIfCancellationRequested();
            }
            bool r=remote();
            stop.ThrowIfCancellationRequested();
            bool m=mic();
            stop.ThrowIfCancellationRequested();
            if(r)lastRemote=now;
            if(m)lastMic=now;
            if(now-lastRemote>2000 || now-lastMic>2000)
                throw new InvalidOperationException("SOURCE_STALLED");
            if(!r && !m)return false;
        }
        return true;
    }
}
