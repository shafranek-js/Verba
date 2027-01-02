using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
namespace Verba;

// Native Windows notification area on one background STA, without WinForms.
// Never block, Invoke synchronously, or Join from the recording UI.
internal sealed class TrayAgent:IDisposable {
    internal sealed record View(string Label,bool PauseEnabled,bool Paused,bool ExitEnabled);
    View wanted=new("Verba - Idle",false,false,true);
    int visible,disposed,failed,finished,menuOpen;
    long beat;
    internal bool Visible=>Volatile.Read(ref disposed)==0 && Volatile.Read(ref visible)!=0 &&
        Environment.TickCount64-Interlocked.Read(ref beat)<(Volatile.Read(ref menuOpen)!=0?120000:3000);
    internal bool Failed=>Volatile.Read(ref failed)!=0;
    internal bool Finished=>Volatile.Read(ref finished)!=0;
    internal void Update(View next){if(Volatile.Read(ref wanted)!=next)Volatile.Write(ref wanted,next);}
    internal TrayAgent(Action open,Action pause,Action exit,Action? beforeNative=null,Action<string>? mark=null){
        var worker=new Thread(()=>Run(open,pause,exit,beforeNative,mark)){IsBackground=true,Name="Verba native tray STA"};
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    const uint Add=0,Modify=1,Delete=2,SetFocus=3,SetVersion=4;
    const uint Flags=0x1|0x2|0x4|0x80; // message, icon, tip, show standard tooltip for v4
    const int Callback=0x800A, ContextMenu=0x007B, LeftDoubleClick=0x0203, RightUp=0x0205,
        Select=0x0400,KeySelect=0x0401;
    const uint OpenId=100,PauseId=101,ExitId=102;
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    internal struct NotifyData {
        internal uint Size;
        internal nint Window;
        internal uint Id,Flags,Message;
        internal nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] internal string Tip;
        internal uint State,StateMask;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=256)] internal string Info;
        internal uint Version;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=64)] internal string InfoTitle;
        internal uint InfoFlags;
        internal Guid Guid;
        internal nint BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Point {internal int X,Y;}
    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)] static extern bool Shell_NotifyIconW(uint command,ref NotifyData data);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll",SetLastError=true)]
    static extern nint CreatePopupMenu();
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)] static extern bool AppendMenuW(nint menu,uint flags,nuint id,string text);
    [DllImport("user32.dll")]
    static extern uint TrackPopupMenuEx(nint menu,uint flags,int x,int y,nint owner,nint parameters);
    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)] static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)] static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)] static extern bool PostMessageW(nint window,uint message,nint wParam,nint lParam);
    [DllImport("user32.dll",SetLastError=true)]
    static extern nint CreateIconFromResourceEx(byte[] data,uint size,[MarshalAs(UnmanagedType.Bool)]bool icon,uint version,int width,int height,uint flags);
    [DllImport("user32.dll")]
    [return:MarshalAs(UnmanagedType.Bool)] static extern bool DestroyIcon(nint icon);

    // Embedded ICO only; select a 32px entry and bounds-check before native decoding.
    internal static byte[] SelectIconBits(byte[] ico){
        if(ico.Length<6 || BitConverter.ToUInt16(ico,0)!=0 || BitConverter.ToUInt16(ico,2)!=1)throw new InvalidDataException("Invalid tray icon");
        int count=BitConverter.ToUInt16(ico,4);
        if(count==0 || count>(ico.Length-6)/16)throw new InvalidDataException("Invalid tray icon directory");
        int best=-1,score=int.MaxValue,depth=-1;
        for(int i=0;i<count;i++){
            int p=6+16*i,w=ico[p]==0?256:ico[p],h=ico[p+1]==0?256:ico[p+1],bpp=BitConverter.ToUInt16(ico,p+6);
            uint bytes=BitConverter.ToUInt32(ico,p+8),offset=BitConverter.ToUInt32(ico,p+12);
            if(bytes==0 || offset<6+16*count || (ulong)offset+bytes>(ulong)ico.Length)continue;
            int distance=Math.Abs(w-32)+Math.Abs(h-32);
            if(distance<score || distance==score && bpp>depth){best=p;score=distance;depth=bpp;}
        }
        if(best<0)throw new InvalidDataException("Missing tray icon image");
        int len=checked((int)BitConverter.ToUInt32(ico,best+8)),start=checked((int)BitConverter.ToUInt32(ico,best+12));
        return ico.AsSpan(start,len).ToArray();
    }
    internal static string NativeTip(string value)=>value.Length<=127?value:value[..(char.IsHighSurrogate(value[126])?126:127)];

    void Run(Action open,Action pause,Action exit,Action? beforeNative,Action<string>? mark){
        nint image=0;HwndSource? window=null;DispatcherTimer? timer=null;
        NotifyData data=default;
        bool registered=false,version4=false;
        try {
            mark?.Invoke("THREAD_ENTER");beforeNative?.Invoke();
            if(Volatile.Read(ref disposed)!=0)return;
            mark?.Invoke("ICON_LOAD");
            using(var stream=typeof(Shell).Assembly.GetManifestResourceStream("Verba.Brand.ico")!){
                using var buffer=new MemoryStream();stream.CopyTo(buffer);
                byte[] bits=SelectIconBits(buffer.ToArray());
                image=CreateIconFromResourceEx(bits,(uint)bits.Length,true,0x00030000,32,32,0);
            }
            if(image==0)throw new InvalidOperationException("Native icon creation failed");
            mark?.Invoke("MESSAGE_WINDOW");
            var dispatcher=Dispatcher.CurrentDispatcher;
            // Hidden top-level tool window, NOT message-only: Explorer broadcasts TaskbarCreated to top-level windows.
            window=new HwndSource(new HwndSourceParameters("Verba tray agent"){Width=0,Height=0,WindowStyle=0,ExtendedWindowStyle=0x80});
            nint hwnd=window.Handle;
            uint taskbarCreated=RegisterWindowMessageW("TaskbarCreated");
            if(hwnd==0 || taskbarCreated==0)throw new InvalidOperationException("Native tray window unavailable");
            data=new(){Size=(uint)Marshal.SizeOf<NotifyData>(),Window=hwnd,Id=1,Flags=Flags,Message=Callback,Icon=image,
                Tip="Verba - Idle",Info="",InfoTitle=""};
            View? applied=null;
            long lastAttempt=-1000;
            void Invalidate(){registered=false;version4=false;applied=null;Volatile.Write(ref visible,0);}
            void Invoke(Action action){if(Visible)action();}
            void Popup(nint wParam){
                if(!Visible)return;
                nint menu=CreatePopupMenu();if(menu==0)return;
                uint selection=0;
                try{
                    var view=Volatile.Read(ref wanted);
                    if(!AppendMenuW(menu,0,OpenId,"Open Verba") ||
                       !AppendMenuW(menu,view.PauseEnabled?0u:3u,PauseId,view.Paused?"Resume suggestions":"Pause suggestions") ||
                       !AppendMenuW(menu,view.ExitEnabled?0u:3u,ExitId,"Exit"))return;
                    Point point;
                    if(version4){
                        long raw=wParam.ToInt64();
                        point=new(){X=unchecked((short)(raw&0xffff)),Y=unchecked((short)((raw>>16)&0xffff))};
                        if(point.X==-1 && point.Y==-1 && !GetCursorPos(out point))return;
                    }else if(!GetCursorPos(out point))return;
                    SetForegroundWindow(hwnd);
                    Interlocked.Exchange(ref beat,Environment.TickCount64);
                    Volatile.Write(ref menuOpen,1);
                    selection=TrackPopupMenuEx(menu,0x100|0x80|0x2,point.X,point.Y,hwnd,0);
                }finally{
                    Volatile.Write(ref menuOpen,0);
                    Interlocked.Exchange(ref beat,Environment.TickCount64);
                    DestroyMenu(menu);
                    PostMessageW(hwnd,0,0,0); // required for repeat popup dismissal behavior
                    if(registered)Shell_NotifyIconW(SetFocus,ref data);
                }
                var current=Volatile.Read(ref wanted);
                if(selection==OpenId)Invoke(open);
                else if(selection==PauseId && current.PauseEnabled)Invoke(pause);
                else if(selection==ExitId && current.ExitEnabled)Invoke(exit);
            }
            nint Hook(nint handle,int msg,nint wp,nint lp,ref bool handled){
                if((uint)msg==taskbarCreated){
                    Invalidate();lastAttempt=-1000;mark?.Invoke("EXPLORER_RESTART");return 0;
                }
                if(msg!=Callback)return 0;
                handled=true;
                long raw=lp.ToInt64();
                if(version4 && ((raw>>16)&0xffff)!=1 || !version4 && wp.ToInt64()!=1)return 0;
                int action=version4?(int)(raw&0xffff):(int)raw;
                if(action==ContextMenu && version4 || action==RightUp && !version4)Popup(wp);
                else if(action==LeftDoubleClick || version4 && (action==Select || action==KeySelect))Invoke(open);
                return 0;
            }
            window.AddHook(Hook);
            void Tick(){
                if(Volatile.Read(ref disposed)!=0){timer?.Stop();dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);return;}
                if(Volatile.Read(ref menuOpen)!=0)return;
                long now=Environment.TickCount64;
                View next=Volatile.Read(ref wanted);
                data.Tip=NativeTip(next.Label);
                if(!registered){
                    if(now-lastAttempt<1000)return;
                    lastAttempt=now;
                    mark?.Invoke("SHELL_REGISTER");
                    data.Version=0;
                    if(!Shell_NotifyIconW(Add,ref data)){mark?.Invoke("SHELL_RETRY");return;}
                    registered=true;data.Version=4;
                    version4=Shell_NotifyIconW(SetVersion,ref data);
                    applied=next;
                    mark?.Invoke("PUMP_READY");
                }else if(applied?.Label!=next.Label){
                    if(!Shell_NotifyIconW(Modify,ref data)){
                        Shell_NotifyIconW(Delete,ref data);Invalidate();return;
                    }
                    applied=next;
                }else applied=next;
                Interlocked.Exchange(ref beat,Environment.TickCount64);
                Volatile.Write(ref visible,1);
            }
            timer=new DispatcherTimer(DispatcherPriority.Background,dispatcher){Interval=TimeSpan.FromMilliseconds(200)};
            timer.Tick+=(_,_)=>{try{Tick();}catch{Volatile.Write(ref failed,1);Volatile.Write(ref visible,0);timer.Stop();dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);}};
            Tick();
            if(Volatile.Read(ref disposed)!=0)return;
            timer.Start();Dispatcher.Run();
        }catch {
            Volatile.Write(ref failed,1);mark?.Invoke("FAILED");
        }finally{
            Volatile.Write(ref visible,0);
            try{timer?.Stop();}catch{}
            try{if(registered)Shell_NotifyIconW(Delete,ref data);}catch{}
            try{window?.Dispose();}catch{}
            if(image!=0)DestroyIcon(image);
            Volatile.Write(ref finished,1);
        }
    }
    public void Dispose(){
        Interlocked.Exchange(ref disposed,1);
        Volatile.Write(ref visible,0); // never wait for an unresponsive Explorer or native menu
    }
}
