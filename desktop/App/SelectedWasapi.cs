using System.Runtime.InteropServices;
using System.Windows;

namespace Verba;

// Only called by the supervised desktop after a session-bound native review.
internal static class SelectedWasapi
{
    internal abstract record StreamItem(Guid Session,string Channel,long Sequence);
    internal sealed record ModeNotice(Guid Session,string Channel,string Mode,bool DeviceClockAvailable,
        bool TimingUncertain,string Reason,int DevicePositionRateHz=PacketClock.ExpectedSampleRateHz,
        int? MixSampleRateHz=null) : StreamItem(Session,Channel,-1);
    internal sealed record Packet(Guid Session,string Channel,long Sequence,ulong Qpc,short[] Pcm,bool Silent,
        uint Flags=0,long RelativePos=0,long RelativeQpc100ns=0,bool PosZero=false) : StreamItem(Session,Channel,Sequence);
    internal sealed record GapNotice(Guid Session,string Channel,long Sequence,long FromPos,long ToPos,
        long GapSamples,int StartMs,int EndMs,long StepError100ns,long Residual100ns) : StreamItem(Session,Channel,Sequence);
    internal sealed record UncertainNotice(Guid Session,string Channel,long Sequence,int StartMs,int EndMs,
        string Kind,string Reason,long StepError100ns,long Residual100ns,
        long? FromPos=null,long? ToPos=null,long DeviceGapSamples=0) : StreamItem(Session,Channel,Sequence);
    internal sealed record TimingNotice(Guid Session,string Channel,long Sequence,int AtMs,
        long StepError100ns,long Residual100ns) : StreamItem(Session,Channel,Sequence);

    internal static Format ExpectedFormat()=>new(){
        Tag=1,Channels=1,Rate=PacketClock.ExpectedSampleRateHz,
        Bytes=(uint)(PacketClock.ExpectedSampleRateHz*2),Align=2,Bits=16
    };
    internal static bool IsExpected16kMono(Format fmt)=>
        fmt.Tag==1 && fmt.Channels==1 && fmt.Rate==PacketClock.ExpectedSampleRateHz &&
        fmt.Bits==16 && fmt.Align==2 && fmt.Bytes==PacketClock.ExpectedSampleRateHz*2 &&
        PacketClock.QpcUnitsPerSecond/fmt.Rate==PacketClock.UnitsPerSample &&
        PacketClock.QpcUnitsPerSecond%fmt.Rate==0;
    [StructLayout(LayoutKind.Sequential,Pack=2)]
    internal struct Format {
        public ushort Tag,Channels;
        public uint Rate,Bytes;
        public ushort Align,Bits,Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Blob {public long Type;public int Size;public nint Data;}
    [DllImport("Mmdevapi.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int ActivateAudioInterfaceAsync(string path,ref Guid iid,ref Blob config,
        IActivationHandler callback,out IActivationOperation op);

    [ComVisible(true),ClassInterface(ClassInterfaceType.None)]
    sealed class Completion : IActivationHandler {
        internal readonly TaskCompletionSource<IAudio> Result=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ActivateCompleted(IActivationOperation op) {
            try {
                op.GetActivateResult(out int hr,out object audio);
                Marshal.ThrowExceptionForHR(hr);
                Result.TrySetResult((IAudio)audio);
            } catch(Exception ex){ Result.TrySetException(ex); }
            return 0;
        }
    }
    static async Task<IAudio> Remote(int pid,CancellationToken stop)
    {
        if(!Environment.Is64BitProcess || pid<=0) throw new PlatformNotSupportedException();
        var iid=typeof(IAudio).GUID;
        var callback=new Completion();
        var config=new Blob{Type=65,Size=12,Data=Marshal.AllocCoTaskMem(12)};
        try {
            // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK and INCLUDE_TARGET_PROCESS_TREE.
            Marshal.Copy(new[]{1,pid,0},0,config.Data,3);
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(@"VAD\Process_Loopback",ref iid,
                ref config,callback,out var operation));
            try {return await callback.Result.Task.WaitAsync(TimeSpan.FromSeconds(4),stop).ConfigureAwait(false);}
            finally {Marshal.ReleaseComObject(operation); GC.KeepAlive(callback);}
        } finally {Marshal.FreeCoTaskMem(config.Data);}
    }
    // Metadata-only GetMixFormat query on an activated IAudioClient. Never calls Initialize/Start/GetService.
    // Frees COM WAVEFORMATEX allocation with CoTaskMemFree and returns only sanitized sample rate (Hz).
    internal static int? TryQueryMixRate(IAudio audio)
    {
        nint ptr=0;
        try {
            audio.GetMixFormat(out ptr);
            if(ptr==0) return null;
            var fmt=Marshal.PtrToStructure<Format>(ptr);
            return fmt.Rate<=int.MaxValue?(int)fmt.Rate:null;
        } catch { return null; }
        finally { if(ptr!=0) Marshal.FreeCoTaskMem(ptr); }
    }
    internal static int? QueryMixRateForDevice(IDevice device)
    {
        var iid=typeof(IAudio).GUID;
        object? raw=null;
        try {
            device.Activate(ref iid,23,0,out raw);
            return TryQueryMixRate((IAudio)raw);
        } catch { return null; }
        finally { if(raw!=null) Marshal.ReleaseComObject(raw); }
    }
    static ICapture Prepare(IAudio audio,bool loopback)
    {
        var fmt=ExpectedFormat();
        if(!IsExpected16kMono(fmt)) throw new InvalidOperationException("UNSUPPORTED_RATE");
        // Shared capture endpoint uses the Windows continuous format converter to 16 kHz mono PCM16.
        audio.Initialize(0,loopback?0x20000u:0x88000000u,1000000,0,ref fmt,0);
        var id=typeof(ICapture).GUID;
        audio.GetService(ref id,out var output);
        return output;
    }
    internal static void Pump(SelectedSource selection,Guid session,Func<StreamItem,bool> enqueue,CancellationToken stop,Action<PacketFault> report,SessionTrace trace,int? limitMinutes=null)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(stop);
        if(limitMinutes is int mins && mins>0) limit.CancelAfter(TimeSpan.FromMinutes(mins));
        stop.ThrowIfCancellationRequested();
        bool system=selection.App=="system";
        trace.Stage="preflight";trace.Lease="checking";
        var profile=SourceProfile.Find(selection.App);
        if(!system && (profile==null || selection.Pair!=null))throw new InvalidOperationException("SOURCE_LOST");
        using var image=system?null:System.IO.File.OpenRead(profile!.Image);
        if(!system){
            var root=Discovery.Scan(out _,profile);
            if(root==null || root.Root!=selection with {Endpoint=""} || !root.Mics.Any(m=>m.Id==selection.Endpoint))
                throw new InvalidOperationException("SOURCE_LOST");
        }
        using var lease=system?null:SourceLease.Preflight(selection,trace.Timing);
        using var endpoint=system?new EndpointLease(selection):null;
        EndpointClock? outputClock=null;
        Action verify=system?endpoint!.Verify:lease!.Verify;
        if(system)trace.Timing.Verify("preflight",verify);
        trace.Lease="verified";trace.Verified=trace.Ms;trace.Stage="activating";
        var token=limit.Token;
        IAudio? remote=null,mic=null;
        ICapture? r=null,m=null;
        int? micMixRateHz=null;
        bool rs=false,ms=false;
        SessionClock? sessionClock=null;
        var ready=new List<StreamItem>(4);
        try {
            token.ThrowIfCancellationRequested();
            remote=system?endpoint!.Activate():Remote(lease!.Pid,token).GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            trace.Timing.Verify("activation",verify);
            var iid=typeof(IAudio).GUID;
            (system?endpoint!.Mic:lease!.Mic).Activate(ref iid,23,0,out object input);
            mic=(IAudio)input;
            micMixRateHz=TryQueryMixRate(mic);
            if(system){
                outputClock=EndpointLease.PrepareOutput(remote,trace);
                var captureId=typeof(ICapture).GUID;
                remote.GetService(ref captureId,out r);
            }else r=Prepare(remote,true);
            m=Prepare(mic,false);
            void Size(IAudio client,string channel){
                try{
                    int hr=client.GetBufferSize(out uint frames);
                    trace.Timing.Buffer(channel,hr,frames);
                }catch(COMException e){trace.Timing.Buffer(channel,e.HResult,0);}
            }
            Size(remote,"remote");Size(mic,"mic");
            trace.Timing.Verify("activation",verify);
            token.ThrowIfCancellationRequested();
            ulong startQpc=SessionClock.QueryQpc100ns();
            // Enable bounded startup mode probe for the reviewed remote,
            // and bounded device-position rate probe ONLY for resampled mic (delivered 16k vs GetMixFormat rate).
            sessionClock=new SessionClock(startQpc,PacketClock.ExpectedSampleRateHz,
                allowRemoteQpcFallback:true,allowMicRateProbe:true,micMixRateHz:micMixRateHz);
            remote.Start();rs=true;
            token.ThrowIfCancellationRequested();
            mic.Start();ms=true;trace.Started=trace.Ms;trace.Stage="reading";
            long left=0,right=0,lastRemote=Environment.TickCount64,lastMic=lastRemote,checkedAt=lastRemote;
            if(system){
                var drain=new SystemDrain(checkedAt,()=>Environment.TickCount64,
                    ()=>trace.Timing.Verify("periodic",verify),
                    ()=>Read(r,"remote",ref left),()=>Read(m,"mic",ref right));
                while(!token.IsCancellationRequested){
                    if(!drain.Pass(token))token.WaitHandle.WaitOne(3);
                }
            }else while(!token.IsCancellationRequested){
                if(lease?.Exited==true) throw new InvalidOperationException("SOURCE_LOST");
                long now=Environment.TickCount64;
                if(now-checkedAt>=300){trace.Timing.Verify("periodic",verify);checkedAt=now;}
                if(Read(r,"remote",ref left)) lastRemote=now;
                if(Read(m,"mic",ref right)) lastMic=now;
                if(now-lastRemote>2000||now-lastMic>2000) throw new InvalidOperationException("SOURCE_STALLED");
                token.WaitHandle.WaitOne(3);
            }
            token.ThrowIfCancellationRequested();
        } finally {
            sessionClock?.Clear();
            ClearItems(ready);
            try {if(rs) remote!.Stop();}
            finally {
                try {if(ms) mic!.Stop();}
                finally {
                    foreach(var obj in new object?[]{r,m,remote,mic})
                        if(obj!=null) Marshal.ReleaseComObject(obj);
                }
            }
        }
        static void ClearItems(List<StreamItem> items){
            foreach(var item in items) if(item is Packet p) Array.Clear(p.Pcm);
            items.Clear();
        }
        bool Read(ICapture capture,string ch,ref long seq){
            token.ThrowIfCancellationRequested();
            capture.GetNextPacketSize(out uint available);
            if(available==0){trace.Timing.Empty(ch);return false;}
            token.ThrowIfCancellationRequested();
            capture.GetBuffer(out var data,out int n,out uint flags,out ulong position,out ulong stamp);
            try {
                trace.Timing.Read(ch,seq,trace.Timing.Us,available,n,flags,stamp,trace.Depth);
                if(ch=="remote" && outputClock!=null && n is >0 and <=1600 && (flags&4)==0 && (seq==0 || (flags&1)==0) && stamp!=0){
                    try{
                        position=outputClock.Normalize(seq,n,position);
                        trace.OutputPositionHz=outputClock.Rate;
                    }catch(InvalidOperationException ex){
                        trace.Timing.Fault(ch);trace.Stage="endpointClockFault";
                        report(new PacketFault(ch,ex.Message,seq,n,flags,true,null,null));
                        throw new InvalidOperationException("SOURCE_GAP");
                    }
                }
                var outcome=sessionClock!.Validate(ch,seq,n,flags,position,stamp);
                trace.For(ch).Observe(seq,n,flags,position,stamp,outcome,
                    ch=="mic"?sessionClock.MicMode:sessionClock.RemoteMode,ch=="mic"?micMixRateHz:null,trace.Ms);
                if(outcome.Kind==ClockKind.Fault){
                    trace.Timing.Fault(ch);trace.Stage="validateFault";
                    report(outcome.Fault!);
                    throw new InvalidOperationException("SOURCE_GAP");
                }
                token.ThrowIfCancellationRequested();
                var pcm=new short[n];
                // Flags already verified known and without TIMESTAMP_ERROR before checking SILENT.
                bool silent=(flags&2)!=0;
                if(!silent) Marshal.Copy(data,pcm,0,n);
                ready.Clear();
                if(!sessionClock.Accept(session,ch,seq++,flags,stamp,outcome,pcm,silent,ready,out var fault,position)){
                    ClearItems(ready);
                    trace.Timing.Fault(ch);trace.Stage="acceptFault";report(fault!);
                    throw new InvalidOperationException("SOURCE_GAP");
                }
                for(int i=0;i<ready.Count;i++){
                    if((system && token.IsCancellationRequested) || !enqueue(ready[i])){
                        for(int j=i;j<ready.Count;j++)
                            if(ready[j] is Packet p) Array.Clear(p.Pcm);
                        ready.Clear();
                        token.ThrowIfCancellationRequested();
                        throw new InvalidOperationException("BACKPRESSURE");
                    }
                }
                ready.Clear();
                return true;
            } finally {capture.ReleaseBuffer(n);}
        }
    }
    [ComImport,Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudio {
        void Initialize(int mode,uint flags,long duration,long period,ref Format format,nint session);
        [PreserveSig] int GetBufferSize(out uint frames);void LatencyUnused();void PaddingUnused();void SupportedUnused();
        void GetMixFormat(out nint format);void PeriodUnused();void Start();void Stop();void ResetUnused();void EventUnused();
        void GetService(ref Guid iid,out ICapture reader);
    }
    [ComImport,Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ICapture {
        void GetBuffer(out nint data,out int n,out uint flags,out ulong position,out ulong qpc);
        void ReleaseBuffer(int n);
        void GetNextPacketSize(out uint n);
    }
}
[ComVisible(true),Guid("41D949AB-9862-444A-80F6-C261334DA5EB"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivationHandler {
    [PreserveSig] int ActivateCompleted(IActivationOperation operation);
}
[ComImport,Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivationOperation {
    void GetActivateResult(out int hr,[MarshalAs(UnmanagedType.IUnknown)]out object audio);
}

