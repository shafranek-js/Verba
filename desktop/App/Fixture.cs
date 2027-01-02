using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

[assembly:System.Runtime.CompilerServices.InternalsVisibleTo("Tests")]
namespace Verba;

public record Track(string Ch,long Frames,long Samples,bool Alive,int Dropped,int Discontinuities,
    int PeakQueue,int PositionMismatch,double DriftMs,double Ratio,bool Silent,
    int Gaps=0,int TimingWarnings=0,long TimelineMs=0,int UncertainIntervals=0,
    string ClockMode="device-qpc",bool DeviceClockAvailable=true,bool TimingUncertain=false,
    int DevicePositionRateHz=PacketClock.ExpectedSampleRateHz,
    int Reanchors=0,long ReanchorMs=0,double RawDriftMs=0);

// One engine session. A native selection can only come from the reviewed desktop.
public sealed class Fixture
{
    internal const int MaxGapEventsPerChannel=128;
    internal const int MaxTimingWarningsPerChannel=64;
    internal const string PinnedNodeHash="63C259C81E5D472B5F11C8D506070130CB04A1ECF84B80377A34ED6EC9048088";
    internal const string PinnedPythonHash="467014615A5255ACA450AE88100DD2CAF887DA87657F00E3C2171EC44A685AEC";
    internal const string PinnedNativeStreamHash="E312EDC6416F41BFB5BE8C4C5B36C9A740FC6A4E4890BB683B3639469AB1B8B7";
    internal const string PinnedEngineHash="3272036EC5B59C28037EFA6CD3C004218A6DCEACC787BD337838FCA061DAE6D9";
    internal const string PinnedCatalogHash="F179613F045D9992DBF5C241CAFFCB4C83DD3AD8B66F0687A57E8BE4B79BB2C9";
    internal const string PinnedProbeHash="E913174EFB5E5012F75AC18A29D1FF6A5C33D45F83ED3592076E2D6D6B26233C";

    internal static bool IsPortableLayout(string dir)=>
        File.Exists(Path.Combine(dir,"index.html")) &&
        File.Exists(Path.Combine(dir,"web","tinyasr.wasm")) &&
        File.Exists(Path.Combine(dir,"releases","m79","stable.json"));
    internal static readonly bool IsPortable=IsPortableLayout(AppContext.BaseDirectory);
    internal static readonly string Root=IsPortable
        ? Path.GetFullPath(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar))
        : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            new DirectoryInfo(AppContext.BaseDirectory).Parent?.Parent?.Name is "M52" or "M53" or "M54" or "M55" or "M56" or "M57" or "M58" or "M59" or "M60" or "M61" or "M62" or "M63" or "M64" or "M64p1" or "M65" or "M66" or "M67" or "M68" or "M69" or "M72" or "M73" or "M74" or "M75" or "M78" or "M80" or "M81" or "M82" or "M83" or "M84" or "M85" or "M86" or "M87" or "M88" or "M89" or "M90" or "M91" or "M92" or "M93" or "M94" or "M95" or "M96" or "M97"
                ? @"..\..\..\..\..\.." : @"..\..\..\..\.."));
    internal static string NodePath(string root){
        string portable=Path.Combine(root,"node","node.exe");
        return File.Exists(portable)?portable:Path.Combine(root,@"desktop\.local\node\node.exe");
    }
    static readonly string Node=NodePath(Root);
    internal static bool VerifyPinnedFile(string path,string hash){
        try {
            var info=new FileInfo(path);
            if(!info.Exists || info.LinkTarget!=null) return false;
            using var stream=File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))==hash;
        } catch(IOException) { return false; }
    }
    static bool Pinned(string path,string hash)=>VerifyPinnedFile(path,hash);
    public static bool RuntimeAvailable {
        get {
            string rt=Path.Combine(AppContext.BaseDirectory,"runtime");
            return OperatingSystem.IsWindowsVersionAtLeast(10,0,20348)
                && File.Exists(Node)
                && new[]{
                    Path.Combine(rt,"native-stream.cjs"),
                    Path.Combine(rt,"engine.cjs"),
                    Path.Combine(rt,"catalog.cjs"),
                    Path.Combine(rt,"probe.cjs"),
                    Path.Combine(Root,"index.html"),
                    Path.Combine(Root,"web","tinyasr.wasm"),
                    Path.Combine(Root,"web","tinyasr-relaxed.wasm"),
                    Path.Combine(Root,"web","tinyasr-mt.wasm"),
                    Path.Combine(Root,"web","tinyasr-mt-relaxed.wasm"),
                    Path.Combine(Root,"models","silero_vad.onnx.gz"),
                    Path.Combine(Root,"models","tinylid.bin.gz"),
                    Path.Combine(Root,"releases","m79","stable.json")
                }.All(File.Exists);
        }
    }
    public static bool Available => RuntimeAvailable
        && File.Exists(@"C:\Python314\python.exe")
        && new[]{"desktop/m2/bridge.cjs","desktop/m2/engine.cjs","desktop/m2/source.py","desktop/m2/speech.ps1"}
            .All(p=>File.Exists(Path.Combine(Root,p)));
    internal readonly SessionTrace Trace=new();
    TrialPump? pump;
    internal volatile PacketFault? Fault;
    bool real;
    string? app;
    internal bool NativeActive=>pump?.Active==true;
    internal void Select(SelectedSource selection,Guid session,int? limitMinutes=null){
        real=true;
        app=selection.App;
        pump=new(session,this,(id,enqueue,token)=>SelectedWasapi.Pump(selection,id,enqueue,token,fault=>Fault=fault,Trace,limitMinutes));
    }
    internal static bool ExceedsTranscriptCapacity(int existingCount,long existingTextChars,int existingDisplayChars,int nextTextLen,int nextRowLen,long endMs)=>
        existingCount>=Transcript.MaxSegments ||
        existingTextChars+nextTextLen>Transcript.MaxTranscriptChars ||
        existingDisplayChars+nextRowLen>Transcript.MaxTranscriptChars ||
        endMs>int.MaxValue;
    internal void SupplyTestItems(Guid session,Action<Guid,Func<SelectedWasapi.StreamItem,bool>,CancellationToken> generate)
        =>pump=new(session,this,generate);
    internal void SupplyTestPackets(Guid session,Action<Guid,Func<SelectedWasapi.Packet,bool>,CancellationToken> generate)
        =>pump=new(session,this,(id,enqueue,stop)=>generate(id,p=>enqueue(p),stop));
    SanitizedContext? pendingContext;
    internal void SetContext(SanitizedContext? ctx)=>Interlocked.Exchange(ref pendingContext,ctx is {IsEmpty:false}?ctx:null);
    internal SanitizedContext? ConsumeContext()=>Interlocked.Exchange(ref pendingContext,null);
    public volatile bool ContextSupported=true, ContextApplied;
    internal volatile int ContextAppliedSessions;
    internal volatile string ContextReason="";
    public volatile string Model="PENDING", Failure="", Display="";
    public volatile bool Live, Closing, Done;
    public volatile Track[] Tracks=[];
    internal DateTimeOffset? Started, OpenedAt;
    internal readonly List<Gap> Gaps=[];
    internal readonly List<TimingWarning> TimingWarnings=[];
    internal readonly Dictionary<string,ChannelClockMode> ClockModes=[];
    internal readonly Dictionary<string,ClockDiagnostics> Diagnostics=[];
    internal readonly BoundaryLedger Boundaries=new();
    internal bool HasGaps=>Gaps.Count>0 || Boundaries.Any;
    internal ModelProvenance? Provenance;
    internal Transcript Freeze(Guid session,string status,string reason)
    {
        var start=Started??OpenedAt;
        if(!Done || Live || start==null) throw new InvalidOperationException();
        long duration=Tracks.Select(t=>Math.Max((long)t.Samples/16,t.TimelineMs)).DefaultIfEmpty().Max();
        // Last progress may precede a source failure. Preserve known final time.
        duration=Math.Max(duration,Words.Select(w=>(long)w.End).DefaultIfEmpty().Max());
        duration=Math.Max(duration,Gaps.Select(g=>(long)(g.EndMs??0)).DefaultIfEmpty().Max());
        duration=Math.Max(duration,TimingWarnings.Select(w=>(long)w.AtMs).DefaultIfEmpty().Max());
        var allGaps=Boundaries.Any?Boundaries.Rows():new List<Gap>(Gaps);
        duration=Math.Max(duration,allGaps.Select(g=>(long)(g.EndMs??0)).DefaultIfEmpty().Max());
        if(status=="PARTIAL" && (Failure!="" || reason=="FINALIZE_TIMEOUT" || allGaps.Count==0)){
            // Preserve explicit unknown-bounds trailing loss if a fatal failure stopped capture
            // (never hide a fatal stop behind earlier recovered gaps/uncertain intervals).
            allGaps.Add(new Gap(null,null,Failure!=""?Failure:reason,Fault?.Channel,null,false,"unknown_loss"));
        }
        return Transcript.Freeze(session,start.Value,duration,status,reason,
            Words.Select(w=>new Segment(Guid.NewGuid(),w.Start,w.End,w.Ch,w.Lang,w.Text,w.Uncertain,real,w.SpannedReanchors,w.TimingShiftMs)),
            real,allGaps,TimingWarnings,ClockModes.Count>0?ClockModes:null,
            Diagnostics.Count>0?Diagnostics:null,Provenance) with {App=app,BoundaryCounts=Boundaries.Counts()};
    }
    internal readonly TurnFeed Feed=new();
    public int Commits;
    internal readonly List<(string Ch,int Turn,string Lang,int Start,int End,string Text,int Lag,bool Uncertain,int? SpannedReanchors,int? TimingShiftMs)> Words=[];
    internal readonly Dictionary<string,int[][]> Bounds=[];
    internal int PeakMB, CpuMs, FlushMs, WallMs;
    readonly Process process=new();
    int requested;
    public void Open(string lang,Guid? session=null)
    {
        OpenedAt=DateTimeOffset.UtcNow;
        Trace.Begin();
        bool langReady=lang=="auto"?Packs.Scan().All(x=>x):Packs.ResolveInstalledFixed(Root,lang,out _)!=null;
        bool assetsOk=pump!=null?RuntimeAvailable:Available;
        if(!assetsOk || !langReady) {Failure="MODEL_NOT_READY"; Trace.Done=Trace.Ms;Done=true; return;}
        if(!Pinned(Node,PinnedNodeHash) ||
           (pump==null && !Pinned(@"C:\Python314\python.exe",PinnedPythonHash))){
            Failure="RUNTIME_MISMATCH"; Trace.Done=Trace.Ms;Done=true; return;
        }
        Model="LOADING";
        var info=new ProcessStartInfo(Node){
            WorkingDirectory=Root, CreateNoWindow=true,UseShellExecute=false,
            RedirectStandardInput=true,RedirectStandardOutput=true,StandardOutputEncoding=Encoding.UTF8
        };
        info.Environment["VERBA_FIXTURE_SESSION"]=(session??Guid.NewGuid()).ToString("D");
        info.Environment.Remove("NODE_OPTIONS");
        info.Environment.Remove("NODE_PATH");
        var runtime=Path.Combine(AppContext.BaseDirectory,"runtime");
        if(pump!=null){
            if(!Pinned(Path.Combine(runtime,"native-stream.cjs"),PinnedNativeStreamHash) ||
               !Pinned(Path.Combine(runtime,"engine.cjs"),PinnedEngineHash) ||
               !Pinned(Path.Combine(runtime,"catalog.cjs"),PinnedCatalogHash) ||
               !Pinned(Path.Combine(runtime,"probe.cjs"),PinnedProbeHash)){
                Failure="RUNTIME_MISMATCH";Trace.Done=Trace.Ms;Done=true;return;
            }
            string modelCache=Packs.Cache(Root);
            info.Environment["VERBA_MODEL_CACHE"]=modelCache;
            info.Environment.Remove("NODE_COMPILE_CACHE");
            info.Environment.Remove("NODE_V8_COVERAGE");
            info.Environment.Remove("NODE_REDIRECT_WARNINGS");
            info.ArgumentList.Add("--permission");
            info.ArgumentList.Add("--allow-worker");
            info.ArgumentList.Add("--allow-fs-read="+Root);
            if(!Path.GetFullPath(runtime).StartsWith(Root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add("--allow-fs-read="+Path.GetFullPath(runtime));
            if(!Path.GetFullPath(modelCache).StartsWith(Root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add("--allow-fs-read="+Path.GetFullPath(modelCache));
            info.ArgumentList.Add(Path.Combine(runtime,"native-stream.cjs"));
        }else info.ArgumentList.Add(Path.Combine(runtime,"bridge.cjs"));
        info.ArgumentList.Add(lang);
        process.StartInfo=info;
        try {
            process.Start();
            _=Task.Run(Read);
        } catch {Failure="ENGINE_FAILED";Trace.Done=Trace.Ms;Done=true;}
    }
    async Task Read()
    {
        bool complete=false;
        var finals=new StringBuilder();
        long totalSegmentTextChars=0;
        var drafts=new Dictionary<string,string>();
        var gapCounts=new Dictionary<string,int>{["remote"]=0,["mic"]=0};
        var timingCounts=new Dictionary<string,int>{["remote"]=0,["mic"]=0};
        try {
            while(await process.StandardOutput.ReadLineAsync() is string line){
                if(line.Length>16384) throw new InvalidDataException();
                using var doc=JsonDocument.Parse(line);
                var m=doc.RootElement;
                if(m.TryGetProperty("channels",out var channels))
                    Tracks=channels.Deserialize<Track[]>(Pipe.Json)??[];
                var kind=m.GetProperty("event").GetString();
                switch(kind){
                    case "reference":
                        Bounds.Add(m.GetProperty("ch").GetString()!,m.GetProperty("bounds").Deserialize<int[][]>()!);
                        break;
                    case "progress": break;
                    case "ready":
                        if(m.TryGetProperty("contextSupported",out var csEl) && csEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            ContextSupported=csEl.GetBoolean();
                        if(m.TryGetProperty("pack",out var pk) && pk.ValueKind==JsonValueKind.Object){
                            bool isBase=pk.TryGetProperty("isBaseline",out var ib) && ib.GetBoolean();
                            if(!isBase){
                                Provenance=new(
                                    pk.GetProperty("file").GetString()!,
                                    pk.GetProperty("sha256").GetString()!,
                                    pk.TryGetProperty("format",out var fm)?fm.GetString():null,
                                    pk.GetProperty("engineAbi").GetInt32(),
                                    true,
                                    "upstream TinyASR");
                            }
                        }
                        Trace.Ready=Trace.Ms;Trace.Stage="ready";Model="READY";pump?.Begin(process);break;
                    case "context":
                        ContextSupported=m.TryGetProperty("supported",out var csup) && csup.GetBoolean();
                        ContextApplied=m.TryGetProperty("applied",out var capp) && capp.GetBoolean();
                        ContextReason=m.TryGetProperty("reason",out var creas) && creas.ValueKind==JsonValueKind.String?creas.GetString()!:"";
                        break;
                    case "recording": Started=m.GetProperty("utc").GetDateTimeOffset(); Live=pump==null||pump.Active;break;
                    case "draining": Trace.Drain=Trace.Ms;if(!Trace.Stage.EndsWith("Fault")) Trace.Stage="draining";Live=false;Closing=true;break;
                    case "mode":{
                        var mch=m.GetProperty("ch").GetString()!;
                        if(mch is not ("remote" or "mic") || ClockModes.ContainsKey(mch))
                            throw new InvalidDataException();
                        var mmode=m.GetProperty("mode").GetString()!;
                        int devRate=m.GetProperty("devicePositionRateHz").GetInt32();
                        int? mixRate=m.TryGetProperty("mixSampleRateHz",out var mr) && mr.ValueKind==JsonValueKind.Number
                            ? mr.GetInt32() : null;
                        bool devAvail=m.GetProperty("deviceClockAvailable").GetBoolean();
                        bool timingUncertain=m.GetProperty("timingUncertain").GetBoolean();
                        var mreason=m.GetProperty("reason").GetString()!;
                        if(mmode is not ("device-qpc" or "qpc-only") || string.IsNullOrWhiteSpace(mreason))
                            throw new InvalidDataException();
                        if(mch=="mic" && (mmode!="device-qpc" || !PacketClock.IsSupportedDeviceRate(devRate)))
                            throw new InvalidDataException();
                        if(mmode=="qpc-only" && devRate!=0) throw new InvalidDataException();
                        ClockModes[mch]=new(mmode,devAvail,timingUncertain,mreason,devRate,mixRate);
                        break;
                    }
                    case "gap":{
                        var gch=m.GetProperty("ch").GetString()!;
                        if(gch is not ("remote" or "mic")) throw new InvalidDataException();
                        if(++gapCounts[gch]>MaxGapEventsPerChannel) throw new InvalidDataException();
                        int gs=m.GetProperty("startMs").GetInt32();
                        int ge=m.GetProperty("endMs").GetInt32();
                        int gd=m.GetProperty("durationMs").GetInt32();
                        var greason=m.GetProperty("reason").GetString()!;
                        bool verified=m.GetProperty("verified").GetBoolean();
                        var gkind=m.GetProperty("kind").GetString()!;
                        if(!verified || gkind!="verified_device_gap" || gs<0 || ge<=gs || gd!=ge-gs || string.IsNullOrWhiteSpace(greason))
                            throw new InvalidDataException();
                        Gaps.Add(new Gap(gs,ge,greason,gch,gd,true,gkind));
                        drafts.Remove(gch); Feed.ClearDraft(gch);
                        Display=finals.ToString()+string.Join("\n",drafts.Values);
                        break;
                    }
                    case "uncertain":{
                        var uch=m.GetProperty("ch").GetString()!;
                        if(uch is not ("remote" or "mic")) throw new InvalidDataException();
                        if(++gapCounts[uch]>MaxGapEventsPerChannel) throw new InvalidDataException();
                        int us=m.GetProperty("startMs").GetInt32();
                        int ue=m.GetProperty("endMs").GetInt32();
                        int ud=m.GetProperty("durationMs").GetInt32();
                        var ureason=m.GetProperty("reason").GetString()!;
                        bool verified=m.GetProperty("verified").GetBoolean();
                        var ukind=m.GetProperty("kind").GetString()!;
                        if(verified || ukind is not ("unverified_qpc_step" or "unverified_startup_position" or "qpc_epoch_reanchor") ||
                           us<0 || ue<=us || ud!=ue-us || string.IsNullOrWhiteSpace(ureason))
                            throw new InvalidDataException();
                        Gaps.Add(new Gap(us,ue,ureason,uch,ud,false,ukind));
                        if(ukind!="qpc_epoch_reanchor"){
                            drafts.Remove(uch); Feed.ClearDraft(uch);
                            Display=finals.ToString()+string.Join("\n",drafts.Values);
                        }
                        break;
                    }
                    case "timing":{
                        var tch=m.GetProperty("ch").GetString()!;
                        if(tch is not ("remote" or "mic")) throw new InvalidDataException();
                        if(++timingCounts[tch]>MaxTimingWarningsPerChannel) throw new InvalidDataException();
                        int atMs=m.GetProperty("atMs").GetInt32();
                        long stepErr=m.GetProperty("stepError100ns").GetInt64();
                        long residual=m.GetProperty("residual100ns").GetInt64();
                        var treason=m.GetProperty("reason").GetString()!;
                        if(atMs<0 || string.IsNullOrWhiteSpace(treason)) throw new InvalidDataException();
                        TimingWarnings.Add(new TimingWarning(tch,atMs,stepErr,residual,treason));
                        break;
                    }
                    case "done":
                        if(m.TryGetProperty("contextSupported",out var dcs) && dcs.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            ContextSupported=dcs.GetBoolean();
                        if(m.TryGetProperty("contextAppliedSessions",out var dca) && dca.ValueKind==JsonValueKind.Number)
                            ContextAppliedSessions=dca.GetInt32();
                        PeakMB=m.GetProperty("peakMB").GetInt32();
                        CpuMs=m.GetProperty("cpuMs").GetInt32();
                        FlushMs=m.GetProperty("flushMs").GetInt32();
                        WallMs=m.GetProperty("wallMs").GetInt32();
                        if(m.TryGetProperty("diagnostics",out var diagEl) && diagEl.ValueKind==JsonValueKind.Object){
                            foreach(var dch in new[]{"remote","mic"})
                                if(diagEl.TryGetProperty(dch,out var d) && d.Deserialize<ClockDiagnostics>(Pipe.Json) is {} parsed)
                                    Diagnostics[dch]=parsed;
                        }
                        complete=true;break;
                    case "error":
                        pump?.Stop();
                        if(Failure=="") Failure=m.GetProperty("code").GetString() switch {
                            "SOURCE_LOST"=>"SOURCE_LOST","SOURCE_GAP"=>"SOURCE_GAP",
                            "BACKPRESSURE"=>"BACKPRESSURE","FINALIZE_TIMEOUT"=>"FINALIZE_TIMEOUT",
                            "ISOLATION_FAILED"=>"ISOLATION_FAILED","CLOCK_INVALID"=>"CLOCK_INVALID",
                            "STOPPED_EARLY"=>"STOPPED_EARLY",_=>"ENGINE_FAILED"};
                        break;
                    case "commit": case "partial":
                        var ch=m.GetProperty("ch").GetString()!;
                        var text=m.GetProperty("text").GetString()??"";
                        long rawStart=m.GetProperty("start").GetInt64();
                        long rawEnd=m.GetProperty("end").GetInt64();
                        if(rawStart<0 || rawEnd<rawStart) throw new InvalidDataException();
                        var label=real?(ch=="mic"?"You":"Remote"):ch=="mic"?"You (synthetic)":"Remote (synthetic)";
                        var uncertain=m.GetProperty("uncertain").GetBoolean();
                        var row=$"[{rawStart/1000.0:F2}s] {label} ({m.GetProperty("lang").GetString()}{(uncertain?"?":"")}) {text}";
                        if(kind=="commit"){
                            if(ExceedsTranscriptCapacity(Words.Count,totalSegmentTextChars,finals.Length,text.Length,row.Length,rawEnd)){
                                if(Failure=="") Failure="TRANSCRIPT_CAPACITY_LIMIT";
                                pump?.Stop();
                                if(pump==null) Close();
                                break;
                            }
                            int ms=(int)rawStart, endMs=(int)rawEnd;
                            int? spannedReanchors=m.TryGetProperty("spannedReanchors",out var srEl) && srEl.ValueKind==JsonValueKind.Number ? srEl.GetInt32() : null;
                            int? timingShiftMs=m.TryGetProperty("timingShiftMs",out var tsEl) && tsEl.ValueKind==JsonValueKind.Number ? tsEl.GetInt32() : null;
                            finals.AppendLine(row);
                            totalSegmentTextChars+=text.Length;
                            drafts.Remove(ch);
                            Words.Add((ch,m.GetProperty("turn").GetInt32(),m.GetProperty("lang").GetString()!,
                                ms,endMs,text,m.GetProperty("lagMs").GetInt32(),uncertain,
                                spannedReanchors,timingShiftMs));
                            Commits++;
                            Feed.Put(new(Guid.NewGuid(),ms,ch,m.GetProperty("lang").GetString()!,text,uncertain,false));
                        }else{
                            if(rawStart>int.MaxValue) break;
                            drafts[ch]="Draft "+row;
                            Feed.Put(new(Guid.NewGuid(),(int)rawStart,ch,m.GetProperty("lang").GetString()!,text,uncertain,true));
                        }
                        Display=finals.ToString()+string.Join("\n",drafts.Values);
                        break;
                    default: throw new InvalidDataException();
                }
            }
            await process.WaitForExitAsync();
            if((!complete || process.ExitCode!=0) && Failure=="") Failure="ENGINE_FAILED";
        } catch { Failure="ENGINE_FAILED"; Kill(); }
        finally { ConsumeContext(); if(pump!=null){pump.Stop();await pump.Stopped;
            if(Failure=="" && (Tracks.FirstOrDefault(t=>t.Ch=="mic")?.Frames!=pump.MicFrames ||
                Tracks.FirstOrDefault(t=>t.Ch=="remote")?.Frames!=pump.RemoteFrames)) Failure="INCOMPLETE";
        } Tracks=Tracks.Select(t=>t with {Alive=false}).ToArray(); Live=false; Trace.Done=Trace.Ms;Done=true; process.Dispose(); }
    }
    public void Close()
    {
        ConsumeContext();
        if(Trace.Cancel<0) Trace.Cancel=Trace.Ms;
        if(pump!=null){pump.Stop();return;}
        if(Done || Closing || Interlocked.Exchange(ref requested,1)!=0) return;
        try {process.StandardInput.Close();} catch {Kill();}
    }
    public void Kill()
    {
        ConsumeContext();
        pump?.Stop();
        try {if(!process.HasExited) process.Kill(true);} catch(InvalidOperationException) {}
        catch(System.ComponentModel.Win32Exception) {Failure="STOP_UNVERIFIED";}
    }
}
