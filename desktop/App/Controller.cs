namespace Verba;

public record Command(string Verb, Guid Id = default, string App = "synthetic", string Lang = "auto", [property:System.Text.Json.Serialization.JsonRequired] int ProtocolVersion = 1,Guid ExportId=default,string? Format=null)
{
    public bool Valid => ProtocolVersion == 1 && (Verb switch {
        "export" => Id!=Guid.Empty && ExportId!=Guid.Empty && Format is "md" or "json" && App=="synthetic" && Lang=="auto",
        "cancel-export" => Id!=Guid.Empty && ExportId==Guid.Empty && Format==null && App=="synthetic" && Lang=="auto",
        "host-version" => Id==Guid.Empty && App=="synthetic" && Lang=="auto",
        "diagnostics" => App=="synthetic" && Lang=="auto",
        "status" => Id == Guid.Empty,
        "cancel" or "stop" => Id != Guid.Empty,
        "availability" => Id==Guid.Empty && SourceProfile.Review(App)!=null && Lang=="auto",
        "start" => Id != Guid.Empty && App is "synthetic" or "chatgpt" or "fixture" or "teams" or "telegram" or "system"
            && (Lang=="auto" || Catalog.IsKnownSpeechCode(Lang)),
        _ => false
    }) && (Verb=="export" || (ExportId==Guid.Empty && Format==null));
}

public record Result(string State = "UNKNOWN", string? Error = null, Guid? RequestId = null,
    Guid? SessionId = null, string? Language = null, long ElapsedMs = 0, string? Reason = null,
    bool FixtureMode=false,string ModelStatus="FAKE",Track[]? Metrics=null,bool CaptureActive=false,Guid? ExportSessionId=null,ExportInfo? Export=null,Receipt? Receipt=null,bool Trial=false,bool TrialReady=false,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PacketFault? PacketFault=null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public object? Diagnostics {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public object? Tray {get;init;}
    public int ProtocolVersion => 1;
    public bool Ok => Error == null;
    public bool Synthetic => !Trial;
    public bool SimulationActive => !Trial && !FixtureMode && State == "RECORDING";
    public bool ExportAvailable => ExportSessionId!=null;
    internal string? App {get;init;}
    public string? Source {get;init;} = RequestId == null ? null : Trial ? "ChatGPT unified app tree + selected microphone" : FixtureMode ? "WASAPI synthetic pair" : "Synthetic pair";
    public object Channels => new { mic = Channel("mic"), remote = Channel("remote") };
    object Channel(string name) {
        var track=Metrics?.FirstOrDefault(t=>t.Ch==name);
        return new { enabled = CaptureActive || SimulationActive,
            alive = SimulationActive || (CaptureActive && track?.Alive==true),
            signal = CaptureActive && track?.Alive==true ? (track.Silent?"silent":Trial?"audio":"synthetic") : "none",
            droppedFrames = track?.Dropped??0,
            clockMode = track?.ClockMode??"device-qpc",
            devicePositionRateHz = track?.DevicePositionRateHz??PacketClock.ExpectedSampleRateHz,
            deviceClockAvailable = track?.DeviceClockAvailable??true,
            timingUncertain = track?.TimingUncertain??false,
            gaps = track?.Gaps??0,
            uncertainIntervals = track?.UncertainIntervals??0,
            reanchors = track?.Reanchors??0,
            reanchorMs = track?.ReanchorMs??0,
            rawDriftMs = track?.RawDriftMs??0,
            timingWarnings = track?.TimingWarnings??0 };
    }
}

public class FakeAdapters
{
    public bool Opened, Lost, Failed, Hung;
    public int Opens;
    public void Open() { Opened = true; Opens++; }
    public void Close() => Opened = false;
    public bool Drained(long ms) => !Hung && ms >= 400;
}

public sealed class Controller(Func<long> now, FakeAdapters io)
{
    internal bool Supervised {get;set;}
    readonly object gate = new();
    readonly Dictionary<Guid,(Command command, Result result)> history = new();
    Result current = new("IDLE");
    Fixture? fixture;
    readonly Dictionary<string,TrialChoice> choices=new();
    internal TrialChoice? Candidate=>current.App is {} key?choices.GetValueOrDefault(key):null;
    internal bool ReplaceOutput(TrialChoice? output){
        lock(gate){
            if(!Supervised || current.State!="IDLE" || locked || exports.Busy ||
               output!=null && output.Root.App!="system")return false;
            choices.Remove("system");
            if(output!=null)choices.Add("system",output);
            return true;
        }
    }
    internal void AllowOneTrial(TrialChoice verified) {lock(gate) choices.Add(verified.Root.App,verified);}
    bool Ready(string key)=>!booting && choices.ContainsKey(key) && !locked && !Pending && !Running &&
        current.State!="STOPPING" && !exports.Busy && AssetsReady;
    internal bool ApproveTrial(Guid id,MicChoice mic,int minutes=0,MicChoice? output=null,SanitizedContext? context=null,long? cardEpoch=null)
    {
        lock(gate){
            Tick();
            if(cardEpoch is long origin && (current.App!="system" || suggestionEpoch!=origin+1))return false;
            if(!Pending || current.RequestId!=id || !current.Trial || Candidate==null ||
               locked || minutes is not (0 or 1 or 5) || !Candidate.Allows(mic,output) || (current.App=="system" && !Supervised)) return false;
            var selection=Candidate.Bind(mic,output);
            choices.Clear();
            fixture!.SetContext(context);
            fixture!.Select(selection,current.SessionId!.Value,minutes>0?minutes:null);
            StartApproved(minutes);
            return true;
        }
    }
    internal bool? CurrentContextSupported { get { lock(gate) return fixture?.ContextSupported; } }
    internal bool CurrentContextApplied { get { lock(gate) return fixture?.ContextApplied==true; } }
    readonly ExportGate exports=new(now);
    internal Controller(Func<long> clock,FakeAdapters fake,Transcript seed):this(clock,fake)
    {
        current=new(seed.Status,SessionId:seed.SessionId,ElapsedMs:seed.DurationMs,Reason:seed.Reason);
        exports.Set(seed);
    }
    internal void ReviewExport(ExportInfo shown,bool allow,bool partial,DisplayNames? labels=null)
    {
        lock(gate){
            Tick();
            if(!locked && !Pending && !Running && current.State!="STOPPING")
                exports.Review(shown,allow,partial,(doc,info)=>PrivateFiles.Save(doc.WithNames(labels),info));
        }
    }
    internal string? SavedPath { get { lock(gate) return exports.FileReceipt?.Path; } }
    internal (TurnFeed? Feed,Transcript? Doc) Presentation(Guid? id){
        lock(gate) return id!=null && id==current.SessionId ?
            (fixture?.Feed,exports.Document?.SessionId==id ? exports.Document:null) : (null,null);
    }
    public string Display { get { lock(gate) {
        if(!Pending && exports.Document is {} doc)
            return string.Join("\n",doc.Segments.Select(s=>$"[{s.StartMs/1000.0:F2}s] {s.SpeakerLabel} ({s.Language}{(s.Uncertain?"?":"")}) {s.Text}"));
        return fixture?.Display??"";
    } } }
    long since, limit;
    bool locked;
    internal readonly UiHealth Ui=new();
    internal string? UiBlock {get{lock(gate)return fault??(booting?"HOST_STARTING":locked?"LOCKED":current.State!="IDLE"||exports.Busy?"BUSY":null);}}
    long suggestionEpoch,recordingEpoch;
    internal long RecordingEpoch {get{lock(gate)return recordingEpoch;}}
    internal long SuggestionEpoch {get{lock(gate)return booting || locked || fault!=null || current.State!="IDLE" || exports.Busy ? -1 : suggestionEpoch;}}
    string? fault;
    bool[]? verifiedPacks;
    internal bool[]? VerifiedPacks {
        get=>PackState?.BaselineFlags??verifiedPacks;
        set{verifiedPacks=value;if(value!=null) PackState=PackInventory.FromBaselineFlags(value);}
    }
    internal PackInventory? PackState;
    internal bool SupportsLanguage(string code)=>
        PackState!=null?Packs.Supports(code,PackState):
        verifiedPacks!=null?Packs.Supports(code,verifiedPacks):
        (code=="auto" || Packs.BaselineCodes.Contains(code));
    internal bool AssetsReady {get;set;}=Fixture.RuntimeAvailable;
    volatile bool booting;
    long bootAt;
    internal bool Booting=>booting;
    internal void BeginBoot(long origin){lock(gate){bootAt=origin;booting=true;}}
    internal bool BootExpired=>Environment.TickCount64-bootAt>=45000;
    internal void FailBoot(string reason){
        lock(gate){
            if(!booting)return;
            fault=reason;
            Interrupt(reason,true);
            current=current with {Reason=reason};
            booting=false;
        }
    }
    internal bool FinishBoot(){
        lock(gate){
            if(!booting || fault!=null)return false;
            if(BootExpired){FailBoot("UI_STARTUP_TIMEOUT");return false;}
            booting=false;
            return true;
        }
    }
    internal void Watch(bool serverEnded,long age){
        if(booting){
            if(serverEnded || BootExpired)FailBoot(serverEnded?"IPC_SERVER_STOPPED":"UI_STARTUP_TIMEOUT");
            return;
        }
        if(!serverEnded && age<=3000) return;
        lock(gate){
            if(fault!=null) return;
            if(!serverEnded)Ui.Timeout();
            fault=serverEnded?"IPC_SERVER_STOPPED":"UI_HEARTBEAT_TIMEOUT";
            Interrupt(fault,true);
            current=current with {Reason=fault};
        }
    }
    internal string? ResetBlock(Guid session){
        lock(gate){
            if(session!=current.SessionId) return "STALE_SESSION";
            if(fault!=null || locked) return fault??"SESSION_LOCKED";
            if(exports.Busy) return "EXPORT_BUSY";
            if(current.State is not ("COMPLETED" or "PARTIAL" or "FAILED") ||
                current.CaptureActive || io.Opened || fixture is {NativeActive:true} or {Live:true} ||
                (fixture is {Done:false} && current.State!="FAILED")) return "WAIT_FOR_STOP";
            return null;
        }
    }
    internal bool NewSession(Guid session,IEnumerable<TrialChoice> fresh){
        lock(gate){
            if(ResetBlock(session)!=null) return false;
            choices.Clear();
            foreach(var c in fresh) choices.Add(c.Root.App,c);
            fixture=null;
            exports.Set(null);
            current=new("IDLE");
            return true;
        }
    }
    bool Pending => current.State == "AWAITING_APPROVAL";
    bool Running => current.State is "STARTING" or "RECORDING";
    Result Snapshot()
    {
        if(fixture!=null)
            current=current with {ModelStatus=fixture.Model,Metrics=fixture.Tracks,PacketFault=fixture.Fault,CaptureActive=fixture.NativeActive||fixture.Live};
        if(fixture is {Done:true, Live:false} f && current.State is "COMPLETED" or "PARTIAL"
            && current.SessionId is Guid session && exports.Document==null
            && (f.Words.Count>0 || (current.State=="PARTIAL" && (f.HasGaps || f.Failure!="")))
            && (f.Started!=null || (current.State=="PARTIAL" && f.OpenedAt!=null && (f.Fault!=null || f.HasGaps)))){
            try {exports.Set(f.Freeze(session,current.State,current.Reason??"UNKNOWN"));}
            catch(ArgumentException){current=current with {State="PARTIAL",Reason="INVALID_TRANSCRIPT"};}
        }
        exports.Tick();
        current=current with {TrialReady=Ready("chatgpt"),ExportSessionId=Pending||Running||current.State=="STOPPING"?null:exports.Document?.SessionId,Export=exports.Info};
        if (current.RequestId is Guid id)
            history[id] = (history[id].command, current);
        return current;
    }
    void End(string reason)
    {
        if(Running) fixture?.Close();
        io.Close();
        if (Pending)
            current = current with {State="FAILED", Reason=reason};
        else if (Running)
            current = current with {State="STOPPING", Reason=reason, ElapsedMs=now()-since};
        else return;
        since=now();
    }
    void Tick()
    {
        long age=now()-since;
        if (Pending && age>=60000) End("REQUEST_EXPIRED");
        else if (Running)
        {
            current=current with {ElapsedMs=age};
            if(fixture is {} f){
                if(f.Failure!="") End(f.Failure);
                else if(f.Closing || f.Done) End(current.Trial?"SOURCE_LOST":"FIXTURE_END");
                else if(current.Trial && current.State=="STARTING" && age>=15000) End("START_TIMEOUT");
                else if(limit>0 && age>=limit) End("TIME_LIMIT");
                else if(f.Live) current=current with {State="RECORDING"};
            }
            else if (io.Lost) End("SOURCE_LOST");
            else if (io.Failed) End("ENGINE_FAILED");
            else if (limit>0 && age>=limit) End("TIME_LIMIT");
            else if (current.State=="STARTING" && io.Opened)
                current=current with {State="RECORDING"};
        }
        else if (current.State=="STOPPING")
        {
            if(fixture is {} f){
                if(f.Done){
                    bool partial=f.Failure!="" || f.HasGaps;
                    string? finalReason=f.Failure!=""?f.Failure:current.Reason;
                    current=current with {State=partial?"PARTIAL":"COMPLETED",Reason=finalReason};
                }
                else if(age>=10000){ f.Kill(); current=current with {State="PARTIAL",Reason="FINALIZE_TIMEOUT"}; }
            }
            else if (age>=10000 && !io.Drained(10000))
                current=current with {State="PARTIAL",Reason="FINALIZE_TIMEOUT"};
            else if (io.Drained(age))
                current=current with {State=current.Reason is "ENGINE_FAILED" or "SOURCE_LOST" ? "PARTIAL" : "COMPLETED"};
        }
        Snapshot();
    }
    internal Func<TrialChoice,bool>? Recheck {get;init;}
    public Result Execute(Command cmd)
    {
        if(cmd.Verb=="diagnostics"){
            lock(gate){
                if(!cmd.Valid) return new(Error:"INVALID_ARGUMENT");
                if(locked) return new(Error:"SESSION_LOCKED");
                if(cmd.Id!=Guid.Empty && cmd.Id!=current.SessionId) return new(Error:"STALE_SESSION");
                if(current.SessionId==null) return new(Error:"NO_SESSION");
                return new Result(current.State,SessionId:current.SessionId,Reason:current.Reason,
                    Trial:current.Trial,FixtureMode:current.FixtureMode,ModelStatus:fixture?.Model??current.ModelStatus,
                    CaptureActive:fixture is {NativeActive:true} or {Live:true},PacketFault:fixture?.Fault)
                    {Diagnostics=fixture?.Trace.Snapshot(fixture)??new {schemaVersion=1,stage="simulation"}};
            }
        }
        if(booting)return new("HOST_STARTING","HOST_STARTING",Reason:Launcher.Version);
        TrialChoice? snapshot=null;
        if(cmd.Valid && cmd.Verb is "availability" or "start" && Recheck!=null){
            lock(gate){
                if(Ready(cmd.App) && !history.ContainsKey(cmd.Id)) snapshot=choices[cmd.App];
            }
        }
        bool stale=snapshot!=null && !Recheck!(snapshot);
        lock(gate)
        {
            Tick();
            Result Reject(string code) => current with {Error=code};
            if (!cmd.Valid) return Reject("INVALID_ARGUMENT");
            // Read-only status is enriched only at the authenticated pipe boundary.
            switch(cmd.Verb)
            {
                case "host-version": return fault!=null?new(Error:"HOST_UNAVAILABLE",Reason:fault):locked?new(Error:"SESSION_LOCKED"):new("HOST_READY",Reason:Launcher.Version,Trial:Supervised);
                case "availability": return new("IDLE",TrialReady:!stale && Ready(cmd.App));
                case "export":
                    if(locked) return Reject("SESSION_LOCKED");
                    if(Pending||Running||current.State=="STOPPING") return Reject("NOT_FINALIZED");
                    if(cmd.Id!=current.SessionId && cmd.Id!=exports.Document?.SessionId) return Reject("STALE_SESSION");
                    var failure=exports.Request(cmd.Id,cmd.ExportId,cmd.Format!);
                    if(failure!=null) return Reject(failure);
                    return Snapshot() with {Receipt=exports.FileReceipt};
                case "cancel-export":
                    if(!exports.Busy || exports.Info?.RequestId!=cmd.Id) return Reject("STALE_EXPORT");
                    exports.Cancel("CANCELLED");
                    break;
                case "start":
                    if(exports.Busy) return Reject("EXPORT_BUSY");
                    if (history.TryGetValue(cmd.Id,out var old))
                        return old.command!=cmd ? Reject("ID_CONFLICT") : current.RequestId==cmd.Id ? current : old.result with {ExportSessionId=null,Export=null};
                    if((current.Trial || current.FixtureMode) && current.State is "COMPLETED" or "PARTIAL")
                        return Reject("NEW_SESSION_REQUIRED");
                    var profile=SourceProfile.Review(cmd.App);
                    if(cmd.App=="system" && !Supervised)return Reject("SOURCE_NOT_READY");
                    if (profile!=null && (stale || !choices.ContainsKey(cmd.App))) return Reject("SOURCE_NOT_READY");
                    if (locked) return Reject("SESSION_LOCKED");
                    if (Pending || Running || current.State=="STOPPING") return Reject("ALREADY_ACTIVE");
                    if (history.Count>=4096) return Reject("REQUEST_LIMIT");
                    if(fixture is {Done:false} && (current.FixtureMode||current.Trial) && current.State!="FAILED") return Reject("ALREADY_ACTIVE");
                    if((cmd.App=="fixture" || profile!=null) && (!AssetsReady || (cmd.Lang!="auto" && !Catalog.IsKnownSpeechCode(cmd.Lang)) || (PackState!=null || verifiedPacks!=null) && !SupportsLanguage(cmd.Lang)))
                        return Reject("MODEL_NOT_READY");
                    fixture=(cmd.App=="fixture" || profile!=null)?new Fixture():null;
                    suggestionEpoch++;
                    current=new("AWAITING_APPROVAL",null,cmd.Id,Guid.NewGuid(),cmd.Lang,FixtureMode:cmd.App=="fixture",Trial:profile!=null);
                    if(profile!=null) current=current with {App=profile.Key,Source=profile.Key=="system"?"All audio on selected output + microphone":profile.Label+" app tree + selected microphone"};
                    history.Add(cmd.Id,(cmd,current));
                    since=now();
                    break;
                case "cancel":
                    if (cmd.Id!=current.RequestId || !Pending) return Reject("STALE_REQUEST");
                    End("CANCELLED");
                    break;
                case "stop":
                    if (cmd.Id!=current.SessionId) return Reject("STALE_SESSION");
                    End(Pending ? "CANCELLED" : "USER_STOP");
                    break;
            }
            return Snapshot();
        }
    }
    public Result Status() => Execute(new("status"));
    public void Review(Guid id,bool consent,int minutes)
    {
        lock(gate)
        {
            Tick();
            if (!Pending || current.RequestId!=id || locked) return;
            if (!consent || minutes is <0 or >120) End("APPROVAL_DENIED");
            else if(!current.Trial) StartApproved(minutes);
            Snapshot();
        }
    }
    void StartApproved(int minutes)
    {
        since=now();
        limit=minutes>0?minutes*60000L:0L;
        exports.Set(null);
        recordingEpoch++; // Even a short approved session may fall between tray ticks.
        current=current with {State="STARTING"};
        if(fixture!=null) fixture.Open(current.Language!,current.SessionId);
        else io.Open();
    }
    public void Interrupt(string reason,bool block=false)
    {
        lock(gate) { suggestionEpoch++; locked |= block; exports.Cancel("CANCELLED"); End(reason); Snapshot(); }
    }
    public void Unlock() { lock(gate) locked=fault!=null; }
}

