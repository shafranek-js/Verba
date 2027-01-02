using System.Diagnostics;
using System.Runtime.InteropServices;
using static Verba.SelectedWasapi;

namespace Verba;

// These immutable IDs are local to the review and never accepted over IPC.
internal sealed record EndpointPair(string Output,string Input,string? DefaultRender,string? DefaultCapture,int Session)
{
    internal void Check(EndpointPair now,bool renderActive,bool inputActive,int outputFlow,int inputFlow){
        if(this!=now || Session<=0 || DefaultRender==null || DefaultCapture==null || string.IsNullOrWhiteSpace(Output) || string.IsNullOrWhiteSpace(Input) ||
           Input==Output || !renderActive || !inputActive || outputFlow!=0 || inputFlow!=1)
            throw new InvalidOperationException("SOURCE_LOST");
    }
}

internal sealed class EndpointLease : IDisposable
{
    readonly EndpointPair pair;
    readonly IDevice output;
    internal readonly IDevice Mic;
    readonly IDevices devices;
    internal EndpointLease(SelectedSource source){
        pair=source.Pair??throw new InvalidOperationException("SOURCE_LOST");
        if(source.App!="system" || source.Endpoint!=pair.Input || source.Session!=pair.Session || source.Pid!=0)
            throw new InvalidOperationException("SOURCE_LOST");
        devices=(IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),true)!)!;
        try{
            devices.GetDevice(pair.Output,out output);
            try{devices.GetDevice(pair.Input,out Mic);}
            catch{Marshal.ReleaseComObject(output);throw;}
        }catch{Marshal.ReleaseComObject(devices);throw;}
    }
    public void Dispose(){
        Marshal.ReleaseComObject(Mic);Marshal.ReleaseComObject(output);Marshal.ReleaseComObject(devices);
    }
    internal void Verify(){
        if(Discovery.PermissionDenied())throw new UnauthorizedAccessException();
        using var self=Process.GetCurrentProcess();
        output.GetId(out string render);Mic.GetId(out string input);
        output.GetState(out uint rs);Mic.GetState(out uint ms);
        ((IEndpoint)output).GetDataFlow(out int rf);((IEndpoint)Mic).GetDataFlow(out int mf);
        pair.Check(new(render,input,Discovery.DefaultDevice(0,1),Discovery.DefaultInput(),self.SessionId),rs==1,ms==1,rf,mf);
    }
    internal IAudio Activate(){
        var iid=typeof(IAudio).GUID;
        output.Activate(ref iid,23,0,out object audio);
        return (IAudio)audio;
    }
    // AUDCLNT_STREAMFLAGS_LOOPBACK | AUTOCONVERTPCM | SRC_DEFAULT_QUALITY.
    // No fallback to another endpoint or to an unconverted stream.
    internal const uint Flags=0x88020000;
    internal static EndpointClock PrepareOutput(IAudio audio,SessionTrace trace){
        int mix=TryQueryMixRate(audio)??throw new InvalidOperationException("UNSUPPORTED_RATE");
        var clock=new EndpointClock(mix);
        trace.OutputMixHz=mix;
        var fmt=ExpectedFormat();
        if(!IsExpected16kMono(fmt))throw new InvalidOperationException("UNSUPPORTED_RATE");
        try{audio.Initialize(0,Flags,1000000,0,ref fmt,0);}
        catch(COMException e){trace.OutputInitHr=e.HResult;throw new InvalidOperationException("OUTPUT_FORMAT_UNAVAILABLE",e);}
        trace.OutputInitHr=0;
        return clock;
    }
}

// Preserve exact integer deltas. Never round a missing fraction into a verified gap.
// The existing remote reconciler still proves the first three packets before delivery.
internal sealed class EndpointClock {
    readonly int mix;
    ulong origin,previous;
    int priorFrames;
    internal int? Rate {get;private set;}
    internal EndpointClock(int mixHz){
        if(!PacketClock.IsSupportedDeviceRate(mixHz))throw new InvalidOperationException("UNSUPPORTED_RATE");
        mix=mixHz;
    }
    internal ulong Normalize(long seq,int n,ulong pos){
        if(seq==0){origin=previous=pos;priorFrames=n;return 0;}
        if(pos<previous)throw new InvalidOperationException("DEVICE_POSITION_BACKWARD");
        UInt128 delta=(UInt128)(pos-previous)*16000;
        if(seq==1){
            if(pos==0 && previous==0)Rate=0;
            else if(delta==(UInt128)priorFrames*16000)Rate=16000;
            else if(delta==(UInt128)priorFrames*(uint)mix)Rate=mix;
            else throw new InvalidOperationException("DEVICE_RATE_UNVERIFIED");
        }
        if(Rate==0){
            if(pos!=0)throw new InvalidOperationException("DEVICE_POSITION_INCONSISTENT");
            return 0;
        }
        uint rate=(uint)(Rate??throw new InvalidOperationException("DEVICE_RATE_UNVERIFIED"));
        if(seq==2 && delta!=(UInt128)priorFrames*rate)throw new InvalidOperationException("DEVICE_RATE_UNVERIFIED");
        UInt128 scaled=(UInt128)(pos-origin)*16000;
        if(scaled%rate!=0 || scaled/rate>PacketClock.MaxSafeInt)
            throw new InvalidOperationException("DEVICE_POSITION_INEXACT");
        previous=pos;priorFrames=n;
        return (ulong)(scaled/rate);
    }
}
