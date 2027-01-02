using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Verba;

// Keep WASAPI shutdown independent of pipe writes and worker inference.
internal sealed class TrialPump(Guid session,Fixture target,Action<Guid,Func<SelectedWasapi.StreamItem,bool>,CancellationToken> produce)
{
    readonly Channel<SelectedWasapi.StreamItem> queue=NewQueue();
    internal static Channel<SelectedWasapi.StreamItem> NewQueue()=>Channel.CreateBounded<SelectedWasapi.StreamItem>(
        new BoundedChannelOptions(200){SingleReader=true,SingleWriter=true});
    readonly CancellationTokenSource cancel=new();
    readonly TaskCompletionSource stopped=new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly object admission=new();
    bool closed;
    internal long MicFrames,RemoteFrames;
    int started;
    public volatile bool Active;
    public Task Stopped=>stopped.Task;
    public void Stop()
    {
        lock(admission){if(closed) return;closed=true;cancel.Cancel();}
        if(Interlocked.CompareExchange(ref started,1,0)==0) stopped.TrySetResult();
        _=Task.Run(async()=>{
            if(await Task.WhenAny(stopped.Task,Task.Delay(2500))!=stopped.Task && Active)
                Environment.Exit(7); // terminate only this supervised host if COM never releases
        });
    }
    internal static string Serialize(SelectedWasapi.StreamItem item)=>item switch {
        SelectedWasapi.ModeNotice m=>JsonSerializer.Serialize(new {
            v=2,type="mode",rate=PacketClock.ExpectedSampleRateHz,ch=m.Channel,mode=m.Mode,
            devicePositionRateHz=m.DevicePositionRateHz,mixRateHz=m.MixSampleRateHz,
            deviceClockAvailable=m.DeviceClockAvailable,timingUncertain=m.TimingUncertain,reason=m.Reason
        }),
        SelectedWasapi.GapNotice g=>JsonSerializer.Serialize(new {
            v=2,type="gap",rate=PacketClock.ExpectedSampleRateHz,ch=g.Channel,seq=g.Sequence,
            fromPos=g.FromPos,toPos=g.ToPos,gapSamples=g.GapSamples,
            startMs=g.StartMs,endMs=g.EndMs,stepErr=g.StepError100ns,residual=g.Residual100ns
        }),
        SelectedWasapi.UncertainNotice u=>JsonSerializer.Serialize(new {
            v=2,type="uncertain",rate=PacketClock.ExpectedSampleRateHz,ch=u.Channel,seq=u.Sequence,
            startMs=u.StartMs,endMs=u.EndMs,kind=u.Kind,reason=u.Reason,
            stepErr=u.StepError100ns,residual=u.Residual100ns,
            fromPos=u.FromPos,toPos=u.ToPos,deviceGapSamples=u.DeviceGapSamples
        }),
        SelectedWasapi.TimingNotice t=>JsonSerializer.Serialize(new {
            v=2,type="timing",rate=PacketClock.ExpectedSampleRateHz,ch=t.Channel,seq=t.Sequence,
            atMs=t.AtMs,stepErr=t.StepError100ns,residual=t.Residual100ns
        }),
        SelectedWasapi.Packet p=>JsonSerializer.Serialize(new {
            v=2,type="pkt",rate=PacketClock.ExpectedSampleRateHz,ch=p.Channel,seq=p.Sequence,
            n=p.Pcm.Length,flags=p.Flags,relPos=p.RelativePos,relQpc=p.RelativeQpc100ns,posZero=p.PosZero,
            pcm=Convert.ToBase64String(MemoryMarshal.AsBytes(p.Pcm.AsSpan()))
        }),
        _=>throw new InvalidOperationException("FRAME_INVALID")
    };
    internal bool TryEnqueue(SelectedWasapi.StreamItem p)
    {
        lock(admission){
        if(closed) return false;
        if(p is SelectedWasapi.GapNotice or SelectedWasapi.UncertainNotice){
            target.Trace.For(p.Channel).Notice(p);
            target.Boundaries.Add(p);
        }
        bool ok=queue.Writer.TryWrite(p);
        if(ok && p is SelectedWasapi.Packet){
            if(p.Channel=="mic") MicFrames++; else RemoteFrames++;
        }
        target.Trace.Queue(queue.Reader.Count,ok);
        return ok;
        }
    }
    public void Begin(Process engine)
    {
        if(Interlocked.CompareExchange(ref started,1,0)!=0){engine.StandardInput.Close();return;}
        _=Task.Run(()=>{
            try{
                if(cancel.IsCancellationRequested) return;
                Active=true;
                produce(session,TryEnqueue,cancel.Token);
            }
            catch(OperationCanceledException) when(cancel.IsCancellationRequested || Volatile.Read(ref closed)){}
            catch(OperationCanceledException){target.Failure="TIME_LIMIT";}
            catch(UnauthorizedAccessException){target.Failure="PERMISSION_LOST";}
            catch(InvalidOperationException ex) when(ex.Message is "SOURCE_STALLED" or "SOURCE_GAP" or "BACKPRESSURE" or "CLOCK_INVALID" or "UNSUPPORTED_RATE" or "OUTPUT_FORMAT_UNAVAILABLE")
                {target.Failure=ex.Message=="UNSUPPORTED_RATE"?"SOURCE_GAP":ex.Message;}
            catch {target.Failure="SOURCE_LOST";}
            finally{
                target.Trace.Stopped=target.Trace.Ms;
                target.Trace.Lease=target.Failure=="SOURCE_LOST"?"lost":target.Trace.Lease=="verified"?"released":target.Trace.Lease;
                Active=false;
                target.Live=false;
                target.Closing=true;
                stopped.TrySetResult();
                queue.Writer.TryComplete();
            }
        });
        _=Task.Run(async()=>{
            try {
                var ctx=target.ConsumeContext();
                if(ctx!=null && !ctx.IsEmpty){
                    var ctxLine=JsonSerializer.Serialize(new {
                        v=2,type="context",rate=PacketClock.ExpectedSampleRateHz,
                        title=ctx.Title,terms=ctx.JoinedTerms
                    });
                    await engine.StandardInput.WriteLineAsync(ctxLine);
                }
                await foreach(var item in queue.Reader.ReadAllAsync()){
                    try {
                        target.Trace.Depth=queue.Reader.Count;
                        if(item is SelectedWasapi.Packet sample) target.Feed.Peak(sample.Channel,sample.Pcm);
                        var line=Serialize(item);
                        await engine.StandardInput.WriteLineAsync(line);
                    } finally {
                        if(item is SelectedWasapi.Packet p) Array.Clear(p.Pcm);
                    }
                }
                engine.StandardInput.Close();
            } catch {
                target.Failure="ENGINE_FAILED";
                Stop();
                while(queue.Reader.TryRead(out var item))
                    if(item is SelectedWasapi.Packet p) Array.Clear(p.Pcm);
            }
        });
    }
}
