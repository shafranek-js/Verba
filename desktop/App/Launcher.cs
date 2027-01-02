using System.Diagnostics;
namespace Verba;

internal static class Launcher
{
    internal const string Version="0.8.17";
    internal static Result Probe(){
        var r=Pipe.Send(new("host-version")).GetAwaiter().GetResult();
        return Validate(r);
    }
    internal static Result Validate(Result r){
        if(r.Error=="INVALID_ARGUMENT" || (r.Ok && r.Reason!=Version))
            return new(Error:"HOST_VERSION_MISMATCH");
        return r;
    }
    internal static Result Launch(bool supervised)=>Ensure(supervised,Probe,Start);
    internal static Result Ensure(bool supervised,Func<Result> probe,Action<bool> start,int timeoutMs=60000){
        var timer=Stopwatch.StartNew();
        var r=probe();
        if(r.Error=="APP_NOT_RUNNING") start(supervised);
        while(r.Error is "HOST_STARTING" or "APP_NOT_RUNNING" or "IPC_TIMEOUT" or "IPC_ERROR"){
            if(timer.ElapsedMilliseconds>=timeoutMs)
                return new(Error:"HOST_START_TIMEOUT",Reason:r.Error);
            Thread.Sleep(150);
            r=probe();
        }
        if(r.Ok && r.Trial!=supervised) return new(Error:"HOST_MODE_MISMATCH");
        return r;
    }
    static void Start(bool supervised){
            // Only the winning FirstPipeInstance may construct the WPF window.
            string exe=Environment.ProcessPath!;
            var info=new ProcessStartInfo(exe){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
            if(System.IO.Path.GetFileName(exe).Equals("dotnet.exe",StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(typeof(Launcher).Assembly.Location);
            info.ArgumentList.Add("desktop");
            if(supervised) info.ArgumentList.Add("--supervised");
            using var child=Process.Start(info)!;
    }
}
