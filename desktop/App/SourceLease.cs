using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Verba;

// Local UI only. Never deserialize a selection from a pipe command.
internal record SelectedSource(int Pid,long CreatedUtc,string Image,int Session,string Endpoint,string App="chatgpt")
{
    internal EndpointPair? Pair {get;init;}
    public string? Check(SelectedSource actual,bool sameOwner,bool activeCapture)
    {
        if(Pid<=0 || CreatedUtc<=0 || Session<=0 || String.IsNullOrWhiteSpace(Endpoint)
            || !System.IO.Path.IsPathFullyQualified(Image) ||
            SourceProfile.Find(App) is not {} profile || !String.Equals(System.IO.Path.GetFileName(Image),System.IO.Path.GetFileName(profile.Image),StringComparison.OrdinalIgnoreCase))
            return "SOURCE_NOT_READY";
        if(!sameOwner || actual.Session!=Session) return "IPC_DENIED";
        if(actual!=this || !activeCapture) return "SOURCE_LOST";
        return null;
    }
}

internal sealed class SourceLease : IDisposable
{
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    readonly Process process;
    readonly SelectedSource expected;
    internal readonly IDevice Mic;
    internal int Pid=>expected.Pid;
    internal bool Exited=>process.HasExited;
    SourceLease(Process p,SelectedSource e,IDevice mic) { process=p; expected=e; Mic=mic; }
    internal static SourceLease Preflight(SelectedSource expected,ReaderTiming? timing=null)
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,20348))
            throw new PlatformNotSupportedException("UNSUPPORTED_OS");
        var error=expected.Check(expected,true,true);
        if(error!=null) throw new InvalidOperationException(error);
        var p=Process.GetProcessById(expected.Pid);
        IDevice? mic=null;
        try {
            var type=Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),true)!;
            var devices=(IDevices)Activator.CreateInstance(type)!;
            try { devices.GetDevice(expected.Endpoint,out mic); }
            finally { Marshal.ReleaseComObject(devices); }
            var lease=new SourceLease(p,expected,mic);
            if(timing==null)lease.Verify();else timing.Verify("preflight",lease.Verify);
            return lease;
        } catch {
            p.Dispose();
            if(mic!=null) Marshal.ReleaseComObject(mic);
            throw;
        }
    }
    internal static void CheckOwner(Process process)
    {
        using var self=Process.GetCurrentProcess();
        if(process.SessionId!=self.SessionId || !OpenProcessToken(process.SafeHandle,8,out var handle))
            throw new UnauthorizedAccessException();
        using(handle)
        using(var identity=new WindowsIdentity(handle.DangerousGetHandle()))
        using(var owner=WindowsIdentity.GetCurrent())
            if(owner.User==null || owner.User!=identity.User) throw new UnauthorizedAccessException();
    }
    internal void Verify()
    {
        var profile=SourceProfile.Find(expected.App)??throw new InvalidOperationException("SOURCE_LOST");
        Discovery.VerifyPackage(process,profile);
        if(Discovery.UniqueRoot(profile)!=(expected.Pid,expected.CreatedUtc))
            throw new InvalidOperationException("SOURCE_LOST");
        if(Discovery.PermissionDenied()) throw new UnauthorizedAccessException();
        using var self=Process.GetCurrentProcess();
        if(process.HasExited || process.SessionId!=self.SessionId ||
            !OpenProcessToken(process.SafeHandle,8,out var handle))
            throw new InvalidOperationException("SOURCE_LOST");
        using(handle)
        using(var identity=new WindowsIdentity(handle.DangerousGetHandle()))
        using(var owner=WindowsIdentity.GetCurrent()){
            Mic.GetId(out string endpoint);
            Mic.GetState(out uint state);
            ((IEndpoint)Mic).GetDataFlow(out int flow);
            var current=new SelectedSource(process.Id,process.StartTime.ToUniversalTime().Ticks,
                process.MainModule!.FileName,process.SessionId,endpoint,expected.App);
            var error=expected.Check(current,owner.User!=null && owner.User==identity.User,state==1 && flow==1);
            if(error!=null) throw new InvalidOperationException(error);
        }
    }
    public void Dispose(){process.Dispose(); Marshal.ReleaseComObject(Mic);}
}

[ComImport,Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDevices {
    void EnumAudioEndpoints(int flow,int state,out IDeviceList list);
    void GetDefaultAudioEndpoint(int flow,int role,out IDevice device);
    void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id,out IDevice device);
}
[ComImport,Guid("D666063F-1587-4E43-81F1-B948E807363F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDevice {
    void Activate(ref Guid iid,uint context,nint args,[MarshalAs(UnmanagedType.IUnknown)]out object audio);
    void OpenPropertyStore(int mode,out IProperties properties);
    void GetId([MarshalAs(UnmanagedType.LPWStr)]out string id);
    void GetState(out uint state);
}
[ComImport,Guid("1BE09788-6894-4089-8586-9A2A6C265AC5"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEndpoint {void GetDataFlow(out int flow);}

