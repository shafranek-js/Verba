using System.Runtime.InteropServices;
namespace Verba;

// Unwired validation candidate. Only the default communications pair, on MTA.
// The callback must re-identify a pinned native root before and after each snapshot.
internal static class MeetingMetadata {
    internal static ActivityPair Match(int input,int output,SelectedSource? before,SelectedSource? after){
        if(input==0 && output==0)return default;
        if(input<=0 || input!=output || before==null || before!=after || input!=before.Pid)
            return new(0,0,true);
        var app=before.App switch{"teams"=>NativeMeeting.Teams,"telegram"=>NativeMeeting.Telegram,_=>NativeMeeting.None};
        return new(app,app,app==0);
    }
    internal static ActivityPair Snapshot(string key,CancellationToken token){
        if(key is not ("teams" or "telegram") || Thread.CurrentThread.GetApartmentState()!=ApartmentState.MTA)return new(0,0,true);
        try{
            token.ThrowIfCancellationRequested();
            var profile=SourceProfile.Review(key)??throw new InvalidOperationException();
            var root=Discovery.Identify(profile);
            token.ThrowIfCancellationRequested();
            var devices=(IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),true)!)!;
            try{
                int input=Active(devices,1,token),output=Active(devices,0,token);
                token.ThrowIfCancellationRequested();
                var after=Discovery.Identify(profile);
                token.ThrowIfCancellationRequested();
                return Match(input,output,root,after);
            }finally{Marshal.ReleaseComObject(devices);}
        }catch{return new(0,0,true);}
    }
    static int Active(IDevices devices,int flow,CancellationToken token){
        token.ThrowIfCancellationRequested();
        devices.GetDefaultAudioEndpoint(flow,2,out var endpoint);
        try{
            var iid=typeof(IManager).GUID;
            endpoint.Activate(ref iid,1,0,out var manager);
            try{
                ((IManager)manager).GetSessionEnumerator(out var sessions);
                try{
                    sessions.GetCount(out var count);
                    if(count is <0 or >128)return -1;
                    int pid=0;
                    for(int i=0;i<count;i++){
                        token.ThrowIfCancellationRequested();
                        sessions.GetSession(i,out var item);
                        try{
                            var ctl=(IControl)item;
                            ctl.GetState(out var state);
                            if(state!=1)continue;
                            if(ctl.GetProcessId(out var id)!=0 || id<=0 || pid!=0 && pid!=id)return -1;
                            pid=id;
                        }finally{Marshal.ReleaseComObject(item);}
                    }
                    return pid;
                }finally{Marshal.ReleaseComObject(sessions);}
            }finally{Marshal.ReleaseComObject(manager);}
        }finally{Marshal.ReleaseComObject(endpoint);}
    }
    [ComImport,Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IManager {
        void SkipControl();void SkipVolume();void GetSessionEnumerator(out ISessions sessions);
    }
    [ComImport,Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessions {
        void GetCount(out int count);
        void GetSession(int i,[MarshalAs(UnmanagedType.IUnknown)]out object item);
    }
    [ComImport,Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IControl {
        void GetState(out int state);
        void Skip1();void Skip2();void Skip3();void Skip4();void Skip5();void Skip6();
        void Skip7();void Skip8();void Skip9();void Skip10();
        [PreserveSig]int GetProcessId(out int pid);
    }
}
