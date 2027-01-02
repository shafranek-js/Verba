using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;

namespace Verba;

internal record MicChoice(string Id,string Label)
{
    public override string ToString()=>Label+" | "+Id;
}
internal record TrialChoice(SelectedSource Root,MicChoice[] Mics,string? DefaultId=null)
{
    internal MicChoice[] Outputs {get;init;}=[];
    internal string? DefaultRender {get;init;}
    internal bool Allows(MicChoice mic,MicChoice? output)=>Mics.Contains(mic) &&
        (Root.App=="system"?output!=null && Outputs.Contains(output) && output.Id!=mic.Id:output==null);
    internal SelectedSource Bind(MicChoice mic,MicChoice? output){
        if(!Allows(mic,output))throw new InvalidOperationException("SOURCE_LOST");
        return output==null?Select(mic):Root with{Endpoint=mic.Id,Pair=new(output.Id,mic.Id,DefaultRender,DefaultId,Root.Session)};
    }
    internal SelectedSource Select(MicChoice mic)=>Mics.Contains(mic)
        ?Root with {Endpoint=mic.Id}:throw new InvalidOperationException("SOURCE_LOST");
}

internal static class Discovery
{
    internal const string Full="OpenAI.Codex_26.1215.8310.0_x64__2p2nqsd0c76g0";
    internal const string App="OpenAI.Codex_2p2nqsd0c76g0!App";
    internal const string Publisher="CN=50BDFD77-8903-4850-9FFE-6E8522F64D5B";
    internal const string Hash="E71E4988A625308CE6DCCEA7C1B0CBF5124FDEC08AD6D79E2A63638C180BADBE";
    static readonly string Folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"WindowsApps",Full);
    static readonly string Image=Path.Combine(Folder,"app","ChatGPT.exe");

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetApplicationUserModelId(SafeProcessHandle process,ref int size,StringBuilder value);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetPackageFullName(SafeProcessHandle process,ref int size,StringBuilder value);
    [DllImport("kernel32.dll")] static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)]static extern bool Process32FirstW(SafeFileHandle snapshot,ref Entry entry);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool Process32NextW(SafeFileHandle snapshot,ref Entry entry);
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Entry {
        public uint Size,Usage;public int Pid;public nuint Heap;
        public int Module,Threads,Parent,Priority,Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] public string Name;
    }
    internal static int[] Roots(Dictionary<int,int> parents)=>parents.Keys.Where(id=>!parents.ContainsKey(parents[id])).ToArray();
    internal static bool Matches(string package,string app,string image,string publisher)=>
        package==Full && app==App && String.Equals(image,Image,StringComparison.OrdinalIgnoreCase) && publisher==Publisher;
    internal static void VerifyPackage(Process process,SourceProfile profile)
    {
        var name=new StringBuilder(512);var app=new StringBuilder(512);
        int n=512,m=512;
        int code=GetPackageFullName(process.SafeHandle,ref n,name);
        if(!profile.Image.Equals(process.MainModule!.FileName,StringComparison.OrdinalIgnoreCase) ||
           (profile.FullName=="" ? code!=15700 :
           code!=0 || name.ToString()!=profile.FullName ||
           GetApplicationUserModelId(process.SafeHandle,ref m,app)!=0 || app.ToString()!=profile.AppId))
            throw new InvalidOperationException("UNVERIFIED_CLIENT");
    }
    internal static (int pid,long createdAt) UniqueRoot(SourceProfile profile)
    {
        using var snapshot=CreateToolhelp32Snapshot(2,0);
        var e=new Entry{Size=(uint)Marshal.SizeOf<Entry>(),Name=""};
        if(snapshot.IsInvalid||!Process32FirstW(snapshot,ref e)) throw new InvalidOperationException("SOURCE_NOT_FOUND");
        using var self=Process.GetCurrentProcess();
        var parents=new Dictionary<int,int>();
        var created=new Dictionary<int,long>();
        do {
            if(!e.Name.Equals(Path.GetFileName(profile.Image),StringComparison.OrdinalIgnoreCase)) continue;
            using var candidate=Process.GetProcessById(e.Pid);
            if(candidate.SessionId!=self.SessionId) continue;
            parents.Add(e.Pid,e.Parent);
            created.Add(e.Pid,candidate.StartTime.ToUniversalTime().Ticks);
        }while(Process32NextW(snapshot,ref e));
        if(Marshal.GetLastWin32Error()!=18) throw new InvalidOperationException("UNVERIFIED_CLIENT"); // ERROR_NO_MORE_FILES
        var roots=Roots(parents);
        if(roots.Length!=1) throw new InvalidOperationException(roots.Length==0?"SOURCE_NOT_FOUND":"SOURCE_AMBIGUOUS");
        if(created.Any(c=>created.TryGetValue(parents[c.Key],out var parent) && parent>=c.Value))
            throw new InvalidOperationException("SOURCE_AMBIGUOUS");
        return (roots[0],created[roots[0]]);
    }
    internal static SelectedSource Identify(SourceProfile profile)
    {
        var (pid,createdAt)=UniqueRoot(profile);
        using var self=Process.GetCurrentProcess();
        using var root=Process.GetProcessById(pid);
        SourceLease.CheckOwner(root);
        var name=new StringBuilder(512);
        var app=new StringBuilder(512);
        int n=512,m=512;
        int result=GetPackageFullName(root.SafeHandle,ref n,name);
        string publisher="";
        if(profile.FullName==""){
            if(result!=15700) throw new InvalidOperationException("UNVERIFIED_CLIENT"); // APPMODEL_ERROR_NO_PACKAGE
        }else{
            if(result!=0 || name.ToString()!=profile.FullName ||
               GetApplicationUserModelId(root.SafeHandle,ref m,app)!=0 || app.ToString()!=profile.AppId)
                throw new InvalidOperationException("UNVERIFIED_CLIENT");
            var manifest=XDocument.Load(Path.Combine(profile.Folder,"AppxManifest.xml"));
            var identity=manifest.Root!.Elements().Single(x=>x.Name.LocalName=="Identity");
            publisher=(string?)identity.Attribute("Publisher")??"";
            if((string?)identity.Attribute("Name")!=profile.FullName.Split('_')[0] ||
               !manifest.Descendants().Any(x=>x.Name.LocalName=="Application" &&
                (string?)x.Attribute("Id")==profile.AppId.Split('!')[1] &&
                ((string?)x.Attribute("Executable"))?.Replace('/',Path.DirectorySeparatorChar)==profile.RelativeImage))
                throw new InvalidOperationException("UNVERIFIED_CLIENT");
        }
        if(!profile.Image.Equals(root.MainModule!.FileName,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("UNVERIFIED_CLIENT");
        if(profile.FullName=="") PrivateFiles.NoLinks(profile.Image);
        using var file=File.OpenRead(profile.Image);
        var digest=Convert.ToHexString(SHA256.HashData(file));
        // Read the embedded PE signer offline. X509CertificateLoader only loads standalone certificates.
        // The SHA-256 pin binds these bytes to the separately validated Authenticode signature.
#pragma warning disable SYSLIB0057
        using var cert=System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(profile.Image);
#pragma warning restore SYSLIB0057
        var stamp=root.StartTime.ToUniversalTime().Ticks;
        if(!profile.Accepts(new(name.ToString(),app.ToString(),publisher,root.MainModule.FileName,digest,
            cert.GetCertHashString(),true,root.SessionId,self.SessionId,stamp,createdAt)) || root.HasExited)
            throw new InvalidOperationException("UNVERIFIED_CLIENT");
        return new(root.Id,stamp,profile.Image,self.SessionId,"",profile.Key);
    }
    internal static string Metadata(SourceProfile profile)
    {
        try { Identify(profile); return "VERIFIED_METADATA"; }
        catch(InvalidOperationException ex) when(ex.Message is "SOURCE_NOT_FOUND" or "SOURCE_AMBIGUOUS" or "UNVERIFIED_CLIENT")
        { return ex.Message; }
        catch { return "PREFLIGHT_UNAVAILABLE"; }
    }
    internal static bool PermissionDenied()
    {
        const string key=@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        return new[]{@"HKEY_CURRENT_USER\",@"HKEY_LOCAL_MACHINE\"}.Any(hive=>
            new[]{key,key+@"\NonPackaged"}.Any(k=>string.Equals(Registry.GetValue(hive+k,"Value",null) as string,"Deny",StringComparison.OrdinalIgnoreCase)));
    }
    internal static TrialChoice? Scan(out string status,SourceProfile? profile=null)
    {
        try {
            if(profile==SourceProfile.Output){
                if(PermissionDenied()){status="MIC_PERMISSION_DENIED";return null;}
                var outputs=Microphones(0);
                var inputs=Microphones();
                if(outputs.Length==0 || inputs.Length==0){status="ENDPOINT_UNAVAILABLE";return null;}
                using var self=Process.GetCurrentProcess();
                string? defaultOut=DefaultDevice(0,1),defaultIn=DefaultInput();
                if(defaultOut==null || defaultIn==null){status="ENDPOINT_DEFAULT_UNAVAILABLE";return null;}
                status="ENDPOINT_METADATA";
                return new TrialChoice(new(0,0,"",self.SessionId,"","system"),inputs,defaultIn){
                    Outputs=outputs,DefaultRender=defaultOut};
            }
            var root=Identify(profile??SourceProfile.Chat);
            if(PermissionDenied()){status="MIC_PERMISSION_DENIED";return null;}
            var devices=Microphones();
            if(devices.Length==0){status="NO_ACTIVE_MIC";return null;}
            status="VERIFIED_METADATA";
            return new(root,devices,DefaultInput());
        } catch(InvalidOperationException ex) when(ex.Message is "SOURCE_NOT_FOUND" or "SOURCE_AMBIGUOUS" or "UNVERIFIED_CLIENT"){
            status=ex.Message;return null;
        } catch {status="PREFLIGHT_UNAVAILABLE"; return null;}
    }
    internal static string? DefaultInput()=>DefaultDevice(1,2);
    internal static string? DefaultDevice(int flow,int role)
    {
        try {
            var devices=(IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),true)!)!;
            try {
                devices.GetDefaultAudioEndpoint(flow,role,out var input);
                try { input.GetId(out string id); return id; }
                finally { Marshal.ReleaseComObject(input); }
            } finally { Marshal.ReleaseComObject(devices); }
        } catch { return null; }
    }
    // Metadata-only GetMixFormat query for the default communications capture input.
    // Never calls Initialize/Start/capture and never exposes endpoint ID or device name.
    internal static (int? MixRateHz,string Status) DefaultInputMixRate()
    {
        if(PermissionDenied()) return (null,"MIC_PERMISSION_DENIED");
        try {
            var devices=(IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),true)!)!;
            try {
                devices.GetDefaultAudioEndpoint(1,2,out var input);
                try {
                    int? rate=SelectedWasapi.QueryMixRateForDevice(input);
                    if(rate==null) return (null,"MIX_FORMAT_UNAVAILABLE");
                    return PacketClock.IsSupportedDeviceRate(rate.Value)
                        ? (rate,"VERIFIED_MIX_RATE")
                        : (rate,"UNSUPPORTED_MIX_RATE");
                } finally { Marshal.ReleaseComObject(input); }
            } finally { Marshal.ReleaseComObject(devices); }
        } catch { return (null,"NO_ACTIVE_MIC"); }
    }
    static MicChoice[] Microphones(int flow=1)
    {
        var devices=(IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),true)!)!;
        var result=new List<MicChoice>();
        try {
            devices.EnumAudioEndpoints(flow,1,out var list);
            try {
                list.GetCount(out int count);
                for(int i=0;i<count;i++){
                    list.Item(i,out var device);
                    try{
                        device.GetId(out string id);
                        device.OpenPropertyStore(0,out var store);
                        try {
                            var key=new PropertyKey{Fmt=new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),Id=14};
                            store.GetValue(ref key,out var value);
                            try{
                                if(value.Type==31 && Marshal.PtrToStringUni(value.Text) is string label)
                                    result.Add(new(id,label));
                            }finally{PropVariantClear(ref value);}
                        }finally{Marshal.ReleaseComObject(store);}
                    }finally{Marshal.ReleaseComObject(device);}
                }
            }finally{Marshal.ReleaseComObject(list);}
        }finally{Marshal.ReleaseComObject(devices);}
        return result.ToArray();
    }
    [DllImport("ole32.dll")]static extern int PropVariantClear(ref Variant value);
}
[StructLayout(LayoutKind.Sequential)]internal struct PropertyKey{public Guid Fmt;public int Id;}
[StructLayout(LayoutKind.Explicit,Size=24)]internal struct Variant{[FieldOffset(0)]public ushort Type;[FieldOffset(8)]public nint Text;}
[ComImport,Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDeviceList {void GetCount(out int n);void Item(int i,out IDevice device);}
[ComImport,Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IProperties {void CountUnused();void AtUnused();void GetValue(ref PropertyKey key,out Variant value);}

