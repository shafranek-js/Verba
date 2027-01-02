using System.Runtime.InteropServices;
namespace Verba;
// Session-state reader ported from M88SystemProbe. Never serialize route keys.
internal static class SystemActivity {
    [ComImport,Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices {
        void SkipEnum();
        void GetDefaultAudioEndpoint(int flow,int role,out IDevice device);
    }
    [ComImport,Guid("D666063F-1587-4E43-81F1-B948E807363F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice {
        void Activate(ref Guid iid,uint context,nint args,[MarshalAs(UnmanagedType.IUnknown)]out object audio);
        void SkipProperties();
        void GetId([MarshalAs(UnmanagedType.LPWStr)]out string id);
        void GetState(out uint state);
    }
    [ComImport,Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IManager {
        void SkipControl();void SkipVolume();void GetSessionEnumerator(out ISessions sessions);
    }
    [ComImport,Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessions {
        void GetCount(out int n);
        void GetSession(int i,out IControl item);
    }
    [ComImport,Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IControl { void GetState(out int state); }

    internal enum Outcome { Unknown,Duplex,RenderOnly,CaptureOnly,Idle,NoAccess,NoEndpoint,ApiError }
    static bool? Active(int n,Func<int,int> state,CancellationToken token){
        if(n is <0 or >128)return null;
        bool active=false;
        for(int i=0;i<n;i++){
            token.ThrowIfCancellationRequested();
            int s=state(i);
            if(s is <0 or >2)return null;
            active|=s==1;
        }
        return active;
    }
    static bool? Sessions(IDevice device,CancellationToken token){
        token.ThrowIfCancellationRequested();
        var iid=typeof(IManager).GUID;
        device.Activate(ref iid,1,0,out var manager);
        try{
            ((IManager)manager).GetSessionEnumerator(out var list);
            try{
                list.GetCount(out var count);
                return Active(count,i=>{
                    list.GetSession(i,out var item);
                    try{item.GetState(out var state);return state;}
                    finally{Marshal.ReleaseComObject(item);}
                },token);
            }finally{Marshal.ReleaseComObject(list);}
        }finally{Marshal.ReleaseComObject(manager);}
    }
    static bool? Combine(string first,string second,Func<int,bool?> read){
        if(string.IsNullOrEmpty(first)||string.IsNullOrEmpty(second))return null;
        var a=read(1);
        if(first==second||a==null)return a;
        var b=read(2);
        return b==null?null:a.Value||b.Value;
    }
    static bool? Flow(IDevices devices,int flow,CancellationToken token,out (string,string) route){
        T With<T>(int role,Func<IDevice,string,T> inspect){
            token.ThrowIfCancellationRequested();
            devices.GetDefaultAudioEndpoint(flow,role,out var device);
            try{
                device.GetState(out var state);
                if(state!=1)throw new COMException("",unchecked((int)0x80070490));
                device.GetId(out var id);
                return inspect(device,id);
            }finally{Marshal.ReleaseComObject(device);}
        }
        string Key(int role)=>With(role,(_,id)=>id);
        string first=Key(1),second=Key(2);route=(first,second);
        var value=Combine(first,second,role=>With<bool?>(role,(device,id)=>
            id==(role==1?first:second)?Sessions(device,token):null));
        return first==Key(1)&&second==Key(2)?value:null;
    }
    static Outcome Classify(bool? input,bool? output)=>(input,output) switch{
        (true,true)=>Outcome.Duplex,(true,false)=>Outcome.CaptureOnly,
        (false,true)=>Outcome.RenderOnly,(false,false)=>Outcome.Idle,_=>Outcome.Unknown};
    static Outcome Error(Exception e)=>e.HResult switch{
        unchecked((int)0x80070005)=>Outcome.NoAccess,
        unchecked((int)0x80070490)=>Outcome.NoEndpoint,_=>Outcome.ApiError};
    internal readonly record struct Reading(Outcome State,(string,string) Input=default,(string,string) Output=default);
    internal static Reading Sample(CancellationToken token){
        try{
            token.ThrowIfCancellationRequested();
            var devices=(IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"),true)!)!;
            try{
                var input=Flow(devices,1,token,out var a);
                var output=Flow(devices,0,token,out var b);
                return new(Classify(input,output),a,b);
            }
            finally{Marshal.ReleaseComObject(devices);}
        }catch(Exception e) when(e is not OperationCanceledException){return new(Error(e));}
    }
}
