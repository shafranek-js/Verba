using System.Runtime.InteropServices;
using System.Text.Json;
namespace Verba;

static class Program
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if(args.Length==0) return Shell.Run(true); // Direct WinExe shortcut, never attach a console.
            if(args is ["--tray"]) return Shell.Run(true,startInTray:true);
            if(args is ["desktop"]) return Shell.Run();
            if(args is ["desktop","--supervised"]) return Shell.Run(true);
            if(args is ["desktop","--supervised","--tray"]) return Shell.Run(true,startInTray:true);
            if(args.Length>0 && !Console.IsOutputRedirected) AttachConsole(-1);
            var a=args.LastOrDefault()=="--json" ? args[..^1] : args;
            if(a is ["preflight","--app","system"]){
                var c=Discovery.Scan(out var state,SourceProfile.Output);
                return Print(new {protocolVersion=1,ok=c!=null,status=state,metadataOnly=true,
                    activeOutputs=c?.Outputs.Length??0,activeInputs=c?.Mics.Length??0,
                    captureActive=false,compatibilityVerified=false},c==null?5:0);
            }
            if(a is ["preflight","--mic-rate"]){
                var (mixRate,status)=Discovery.DefaultInputMixRate();
                bool ok=status=="VERIFIED_MIX_RATE";
                return Print(new {protocolVersion=1,ok,status,metadataOnly=true,captureActive=false,
                    deliveredSampleRateHz=PacketClock.ExpectedSampleRateHz,
                    mixSampleRateHz=mixRate,
                    mixRateSupported=mixRate is int r && PacketClock.IsSupportedDeviceRate(r)},ok?0:5);
            }
            if(a is ["preflight","--app",var key] && SourceProfile.Find(key) is {} profile){
                var verdict=Discovery.Metadata(profile);
                bool verified=verdict=="VERIFIED_METADATA";
                return Print(new {protocolVersion=1,ok=verified,app=key,profileRevision=profile.Revision,
                    status=verdict,metadataOnly=true,compatibilityVerified=false},verified?0:5);
            }
            if(a is ["preflight"]){
                var trial=Discovery.Scan(out var status);
                return Print(new {protocolVersion=1,ok=trial!=null,status,rootPid=trial?.Root.Pid,
                    package=trial==null?null:Discovery.Full,appId=trial==null?null:Discovery.App,
                    activeInputs=trial?.Mics.Length??0,scope="unified-app-process-tree",captureActive=false,
                    compatibilityVerified=false},trial==null?5:0);
            }
            if(a is ["host-version"]) return Report(Launcher.Probe());
            if(a is ["launch"] or ["launch","--supervised"]) return Report(Launcher.Launch(a.Length==2));
            if(a is ["version"]) return Print(new {protocolVersion=1,ok=true,version=Launcher.Version,runtime=Environment.Version.ToString()});
            if(a is ["doctor"]){
                var inv=Packs.ScanState();
                return Print(new {protocolVersion=1,ok=true,os=Environment.OSVersion.Version.ToString(),
                runtime=Environment.Version.ToString(), portable=Fixture.IsPortable,
                processLoopbackOs=OperatingSystem.IsWindowsVersionAtLeast(10,0,20348),
                restrictedToken=Pipe.Restricted(), syntheticReady=true, captureReady=false, supervisedTrial=true,
                runtimeReady=Fixture.RuntimeAvailable, fixtureFiles=Fixture.Available,
                languagePacks=inv.BaselineFlags,installedOptionalPacks=inv.InstalledPackFiles.Where(f=>!Packs.All.Any(b=>b.File.Equals(f,StringComparison.OrdinalIgnoreCase))).Order().ToArray(),
                selectableLanguages=Packs.SelectableLanguages(inv),modelStatus="VERIFIED_AGAIN_ON_START", webViewReady=false});
            }
            if(a is ["sources"]){
                bool Ready(string key)=>Pipe.Send(new("availability",App:key)).GetAwaiter().GetResult().TrialReady;
                return Print(new {protocolVersion=1,ok=true,sources=new[]{
                new {app="synthetic",label="Synthetic pair",available=true,isolation="fake"},
                new {app="fixture",label="WASAPI synthetic pair",available=Fixture.Available,isolation="self-only"},
                new {app="chatgpt",label="ChatGPT Desktop",available=Ready("chatgpt"),isolation="requires-supervised-host-and-local-review"},
                new {app="teams",label="Microsoft Teams",available=Ready("teams"),isolation="requires-supervised-host-and-local-review"},
                new {app="system",label="System audio + microphone",available=Ready("system"),isolation="all-audio-on-one-locally-selected-output"},
                new {app="telegram",label="Telegram Desktop",available=Ready("telegram"),isolation="requires-supervised-host-and-local-review"}}});
            }
            var cmd=Parse(a);
            if(cmd is null || !cmd.Valid) return Report(new(Error:"INVALID_ARGUMENT"));
            if(cmd.Verb=="start"){
                var host=Launcher.Probe();
                if(!host.Ok) return Report(host);
            }
            var response=Pipe.Send(cmd).GetAwaiter().GetResult();
            if(cmd.Verb=="diagnostics" && response.Ok){
                if(response.Diagnostics==null) return Report(new(Error:"HOST_VERSION_MISMATCH"));
                return Print(new {response.ProtocolVersion,response.Ok,response.SessionId,response.State,
                    response.Reason,response.CaptureActive,response.PacketFault,response.Diagnostics});
            }
            return Report(response);
        }
        catch {return Report(new(Error:"INTERNAL_ERROR"));}
    }
    static Command? Parse(string[] a)
    {
        if(a is ["cancel-export","--request-id",var exportKey] && Guid.TryParseExact(exportKey,"D",out var key)) return new("cancel-export",key);
        if(a.Length is 5 or 7 && a[0]=="export"){
            var fields=new Dictionary<string,string>();
            for(int i=1;i<a.Length;i+=2)
                if(a[i] is not ("--session" or "--format" or "--request-id") || !fields.TryAdd(a[i],a[i+1])) return null;
            var request=Guid.NewGuid();
            if(fields.TryGetValue("--request-id",out var raw) && !Guid.TryParseExact(raw,"D",out request)) return null;
            if(!Guid.TryParseExact(fields.GetValueOrDefault("--session"),"D",out var target)) return null;
            return new("export",target,ExportId:request,Format:fields.GetValueOrDefault("--format"));
        }
        if(a is ["diagnostics"]) return new("diagnostics");
        if(a is ["diagnostics","--session",var diagKey] && Guid.TryParseExact(diagKey,"D",out var diag) && diag!=Guid.Empty)
            return new("diagnostics",diag);
        if(a is ["status"]) return new("status");
        if(a is ["stop","--session",var s] && Guid.TryParseExact(s,"D",out var session)) return new("stop",session);
        if(a is ["cancel","--request-id",var r] && Guid.TryParseExact(r,"D",out var req)) return new("cancel",req);
        if(a.Length<5 || a[0] is not ("start" or "request") || a.Length%2==0) return null;
        var opts=new Dictionary<string,string>();
        for(int i=1;i<a.Length;i+=2)
            if(a[i] is not ("--app" or "--request-id" or "--lang") || !opts.TryAdd(a[i],a[i+1])) return null;
        if(!opts.TryGetValue("--app",out var app) || !Guid.TryParseExact(opts.GetValueOrDefault("--request-id"),"D",out req)) return null;
        return new("start",req,app,opts.GetValueOrDefault("--lang","auto"));
    }
    static int Report(Result r) => Print(r,r.Error switch {
        null=>0, "INVALID_ARGUMENT"=>2, "APP_NOT_RUNNING"=>3, "IPC_DENIED"=>4,
        "IPC_TIMEOUT" or "IPC_ERROR" or "INTERNAL_ERROR"=>6, _=>5});
    static int Print(object value,int exit=0)
    {
        Console.WriteLine(JsonSerializer.Serialize(value,Pipe.Json));
        return exit;
    }
}








