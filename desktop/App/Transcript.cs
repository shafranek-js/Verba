using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Verba;

internal sealed record Segment(Guid Id,int StartMs,int EndMs,string Channel,string Language,string Text,bool Uncertain,
    [property:JsonIgnore] bool Native=false,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? SpannedReanchors=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] int? TimingShiftMs=null)
{
    public int Revision=>1;
    public bool Final=>true;
    public string SpeakerLabel=>Native?(Channel=="mic"?"You":"Remote"):Channel=="mic"?"You (synthetic)":"Remote (synthetic)";
}
internal sealed record Gap(int? StartMs,int? EndMs,string Reason,string? Channel=null,int? DurationMs=null,
    bool Verified=false,string Kind="unknown_loss");
internal sealed record TimingWarning(string Channel,int AtMs,long StepError100ns,long Residual100ns,string Reason);

internal sealed record ModelProvenance(string PackFile,string PackSha256,string? Format,int EngineAbi,bool CompatibilityVerified,string QualityNote);
internal sealed record DisplayNames(Guid? Session, Dictionary<string,string> Names,Dictionary<Guid,string> Groups);
internal sealed record Transcript(Guid SessionId,DateTimeOffset StartedAtUtc,long DurationMs,string Status,
    string Reason,ImmutableArray<Segment> Segments,ImmutableArray<Gap> Gaps,bool Native,
    ImmutableArray<TimingWarning> TimingWarnings=default,
    ImmutableDictionary<string,ChannelClockMode>? ClockModes=null,
    ImmutableDictionary<string,ClockDiagnostics>? ClockDiagnostics=null,
    ModelProvenance? ModelProvenance=null)
{
    internal const int MaxSegments=4096;
    internal const long MaxTranscriptChars=1_000_000;
    internal string? App {get;init;}
    internal ImmutableArray<BoundaryCount> BoundaryCounts {get;init;}=[];
    string Title=>Native?SourceProfile.Review(App??"chatgpt")!.Label:"Synthetic fixture";
    internal ImmutableArray<TimingWarning> Warnings=>TimingWarnings.IsDefault?[]:TimingWarnings;
    bool HasNonDefaultClockMode=>ClockModes!=null && ClockModes.Values.Any(m=>
        m.Mode!="device-qpc" || !m.DeviceClockAvailable || m.TimingUncertain ||
        m.DevicePositionRateHz!=PacketClock.ExpectedSampleRateHz);
    bool HasNonZeroDiagnostics=>ClockDiagnostics!=null && ClockDiagnostics.Values.Any(d=>
        d.ReanchorCount>0 || d.UnverifiedJumpCount>0 || d.DetailedIntervalsTruncated>0);
    // Schema v5: optional catalog languages outside the 6 baseline fixed codes (or explicit catalog provenance).
    // Schema v4: baseline fixed uk/pl/sk.
    // Schema v1/v2: baseline en/ru/cs (preserving backwards compatibility).
    internal int SchemaVersion=>
        Segments.Any(s=>!Packs.BaselineCodes.Contains(s.Language)) || ModelProvenance!=null ? 5 :
        Segments.Any(s=>s.Language is "uk" or "pl" or "sk") ? 4 :
        Warnings.Length==0 && Segments.Length>0 && !HasNonDefaultClockMode && !HasNonZeroDiagnostics &&
        Segments.All(s=>s.SpannedReanchors==null && s.TimingShiftMs==null) &&
        Gaps.All(g=>g.Channel==null && g.StartMs==null && g.EndMs==null && g.DurationMs==null && !g.Verified && g.Kind=="unknown_loss") ? 1 : 2;

    internal static Transcript Freeze(Guid id,DateTimeOffset start,long duration,string status,string reason,
        IEnumerable<Segment> items,bool native=false,IEnumerable<Gap>? gaps=null,IEnumerable<TimingWarning>? timingWarnings=null,
        IReadOnlyDictionary<string,ChannelClockMode>? clockModes=null,
        IReadOnlyDictionary<string,ClockDiagnostics>? clockDiagnostics=null,
        ModelProvenance? provenance=null)
    {
        var rows=items.OrderBy(x=>x.StartMs).ThenBy(x=>x.Channel,StringComparer.Ordinal).ToImmutableArray();
        var rawGaps=gaps?.ToList() ?? (status=="PARTIAL"?[new Gap(null,null,reason)]:[]);
        if(status=="PARTIAL" && rawGaps.Count==0) rawGaps.Add(new Gap(null,null,reason));
        var orderedGaps=rawGaps
            .OrderBy(g=>g.StartMs ?? int.MaxValue)
            .ThenBy(g=>g.Channel ?? "",StringComparer.Ordinal)
            .ToImmutableArray();
        var orderedWarnings=(timingWarnings??[])
            .OrderBy(w=>w.AtMs)
            .ThenBy(w=>w.Channel,StringComparer.Ordinal)
            .ToImmutableArray();
        ImmutableDictionary<string,ChannelClockMode>? modes=clockModes==null?null:clockModes.ToImmutableDictionary();
        ImmutableDictionary<string,ClockDiagnostics>? diags=clockDiagnostics==null?null:clockDiagnostics.ToImmutableDictionary();

        if(id==Guid.Empty || duration<0 || string.IsNullOrWhiteSpace(reason) ||
           status is not ("COMPLETED" or "PARTIAL") ||
           rows.Length>MaxSegments ||
           (status=="COMPLETED" && (rows.Length==0 || orderedGaps.Length>0)) ||
           (status=="PARTIAL" && orderedGaps.Length==0) ||
           orderedGaps.Length>257 || orderedWarnings.Length>128 ||
           rows.Sum(x=>(long)x.Text.Length)>MaxTranscriptChars || rows.Select(x=>x.Id).Distinct().Count()!=rows.Length ||
           rows.Any(x=>x.Native!=native || x.Id==Guid.Empty || x.Channel is not ("mic" or "remote") || x.StartMs<0 ||
               x.EndMs<x.StartMs || x.EndMs>duration || !Catalog.IsKnownSpeechCode(x.Language) ||
               string.IsNullOrWhiteSpace(x.Text) ||
               (x.SpannedReanchors.HasValue!=x.TimingShiftMs.HasValue) ||
               (x.SpannedReanchors.HasValue && (x.SpannedReanchors.Value<1 || x.TimingShiftMs!.Value<1 || !x.Uncertain))))
            throw new ArgumentException("INVALID_TRANSCRIPT");

        if(modes!=null){
            foreach(var (ch,m) in modes){
                if(ch is not ("mic" or "remote") || m.Mode is not ("device-qpc" or "qpc-only") || string.IsNullOrWhiteSpace(m.Reason))
                    throw new ArgumentException("INVALID_TRANSCRIPT");
                if(m.MixSampleRateHz is int mr && !PacketClock.IsSupportedDeviceRate(mr))
                    throw new ArgumentException("INVALID_TRANSCRIPT");
                if(ch=="mic" && (m.Mode!="device-qpc" || !m.DeviceClockAvailable || m.TimingUncertain ||
                   !PacketClock.IsSupportedDeviceRate(m.DevicePositionRateHz)))
                    throw new ArgumentException("INVALID_TRANSCRIPT");
                if(m.Mode=="qpc-only" && (m.DeviceClockAvailable || !m.TimingUncertain || m.DevicePositionRateHz!=0))
                    throw new ArgumentException("INVALID_TRANSCRIPT");
                if(m.Mode=="device-qpc" && (!m.DeviceClockAvailable || m.TimingUncertain ||
                   !PacketClock.IsSupportedDeviceRate(m.DevicePositionRateHz)))
                    throw new ArgumentException("INVALID_TRANSCRIPT");
            }
        }

        foreach(var g in orderedGaps){
            if(string.IsNullOrWhiteSpace(g.Reason) || g.Channel is not (null or "mic" or "remote") ||
               g.Kind is not ("verified_device_gap" or "unverified_qpc_step" or "unverified_startup_position" or "qpc_epoch_reanchor" or "unknown_loss"))
                throw new ArgumentException("INVALID_TRANSCRIPT");
            bool hasStart=g.StartMs.HasValue, hasEnd=g.EndMs.HasValue;
            if(hasStart!=hasEnd) throw new ArgumentException("INVALID_TRANSCRIPT");
            if(hasStart){
                int gs=g.StartMs!.Value, ge=g.EndMs!.Value;
                if(g.Channel==null || gs<0 || ge<=gs || ge>duration || g.DurationMs!=ge-gs ||
                   g.Kind=="unknown_loss" || g.Verified!=(g.Kind=="verified_device_gap"))
                    throw new ArgumentException("INVALID_TRANSCRIPT");
            }else if(g.DurationMs.HasValue || g.Verified || g.Kind!="unknown_loss"){
                throw new ArgumentException("INVALID_TRANSCRIPT");
            }
        }

        // Bounded gaps and uncertain intervals per channel must be strictly non-overlapping and chronological.
        foreach(var ch in new[]{"mic","remote"}){
            int prevEnd=-1;
            foreach(var g in orderedGaps.Where(x=>x.Channel==ch && x.StartMs.HasValue)){
                if(g.StartMs!.Value<prevEnd) throw new ArgumentException("INVALID_TRANSCRIPT");
                prevEnd=g.EndMs!.Value;
            }
        }

        // No segment may overlap any verified gap or unverified QPC jump/startup interval on the same channel.
        // A continuous segment may span a qpc_epoch_reanchor interval ONLY if explicitly marked uncertain=true.
        foreach(var seg in rows){
            foreach(var g in orderedGaps){
                if(g.Channel!=seg.Channel || !g.StartMs.HasValue) continue;
                int gs=g.StartMs.Value, ge=g.EndMs!.Value;
                if(!(seg.EndMs<=gs || seg.StartMs>=ge)){
                    if(g.Kind!="qpc_epoch_reanchor" || !seg.Uncertain)
                        throw new ArgumentException("INVALID_TRANSCRIPT");
                }
            }
        }

        foreach(var w in orderedWarnings){
            if(w.Channel is not ("mic" or "remote") || w.AtMs<0 || w.AtMs>duration || string.IsNullOrWhiteSpace(w.Reason))
                throw new ArgumentException("INVALID_TRANSCRIPT");
        }

        return new(id,start.ToUniversalTime(),duration,status,reason,rows,orderedGaps,native,orderedWarnings,modes,diags,provenance);
    }
    internal static string Stamp(long ms){
        var t=TimeSpan.FromMilliseconds(Math.Max(0,ms));
        return string.Create(CultureInfo.InvariantCulture,$"{(long)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}");
    }
    static string Literal(string text)
    {
        var b=new StringBuilder();
        foreach(char c in text){
            if(char.IsControl(c)||c is '\u2028' or '\u2029') b.Append(' ');
            else if(char.IsAscii(c) && !char.IsLetterOrDigit(c) && c!=' ') b.Append("&#").Append((int)c).Append(';');
            else b.Append(c);
        }
        return b.ToString();
    }
    ChannelClockMode ModeFor(string ch)=>
        ClockModes!=null && ClockModes.TryGetValue(ch,out var m)
            ? m
            : new("device-qpc",true,false,"DEVICE_POSITION_ADVANCING");

    DisplayNames? labels {get;init;}
    internal Transcript WithNames(DisplayNames? value){
        if(value==null || value.Names.Count==0)return this;
        if(SessionId!=value.Session)throw new ArgumentException();
        return this with {labels=new(SessionId,new(value.Names),new(value.Groups))};
    }
    internal byte[] Render(string format,DateTimeOffset exported)
    {
        const string warning="Automatic transcript; verify names, numbers and decisions";
        int version=SchemaVersion;
        string Key(Segment s)=>labels?.Groups.GetValueOrDefault(s.Id)??s.Channel;
        if(labels!=null && format=="json"){
            var original=(this with {labels=null}).Render(format,exported);
            return JsonSerializer.SerializeToUtf8Bytes(new {
                schemaVersion=3,SessionId,document=JsonSerializer.Deserialize<JsonElement>(original),
                assignments=Segments.Where(s=>labels.Names.ContainsKey(Key(s))).Select(s=>new {
                    segmentId=s.Id,source=s.Channel,speakerId=Key(s),displayName=labels.Names[Key(s)],attribution="manual"
                })
            },Pipe.Json);
        }
        if(format=="json"){
            if(version==1) return JsonSerializer.SerializeToUtf8Bytes(new {
                schemaVersion=1,revision=1,source=Title,SessionId,StartedAtUtc,
                exportedAtUtc=exported.ToUniversalTime(),DurationMs,Status,complete=Status=="COMPLETED",
                Reason,Segments,
                gaps=Gaps.Select(g=>new {g.StartMs,g.EndMs,g.Reason}).ToArray(),
                warning
            },Pipe.Json);
            if(version==5) return JsonSerializer.SerializeToUtf8Bytes(new {
                schemaVersion=5,revision=1,source=Title,SessionId,StartedAtUtc,
                exportedAtUtc=exported.ToUniversalTime(),DurationMs,Status,complete=Status=="COMPLETED",
                Reason,
                modelProvenance=ModelProvenance,
                clockModes=new {remote=ModeFor("remote"),mic=ModeFor("mic")},
                boundaryCounts=BoundaryCounts,
                clockDiagnostics=ClockDiagnostics==null?null:new {
                    remote=ClockDiagnostics.GetValueOrDefault("remote"),
                    mic=ClockDiagnostics.GetValueOrDefault("mic")
                },
                Segments,
                gaps=Gaps.Select(g=>new {channel=g.Channel,startMs=g.StartMs,endMs=g.EndMs,durationMs=g.DurationMs,
                    verified=g.Verified,kind=g.Kind,reason=g.Reason}).ToArray(),
                timingWarnings=Warnings,
                warning
            },Pipe.Json);
            return JsonSerializer.SerializeToUtf8Bytes(new {
                schemaVersion=version,revision=1,source=Title,SessionId,StartedAtUtc,
                exportedAtUtc=exported.ToUniversalTime(),DurationMs,Status,complete=Status=="COMPLETED",
                Reason,
                clockModes=new {remote=ModeFor("remote"),mic=ModeFor("mic")},
                boundaryCounts=BoundaryCounts,
                clockDiagnostics=ClockDiagnostics==null?null:new {
                    remote=ClockDiagnostics.GetValueOrDefault("remote"),
                    mic=ClockDiagnostics.GetValueOrDefault("mic")
                },
                Segments,
                gaps=Gaps.Select(g=>new {channel=g.Channel,startMs=g.StartMs,endMs=g.EndMs,durationMs=g.DurationMs,
                    verified=g.Verified,kind=g.Kind,reason=g.Reason}).ToArray(),
                timingWarnings=Warnings,
                warning
            },Pipe.Json);
        }
        if(format!="md") throw new ArgumentException();
        var b=new StringBuilder("# "+Title+"\n\n").AppendLine(warning).AppendLine();
        b.AppendLine($"Session {SessionId:D} | schema {version} | revision 1  ");
        b.AppendLine($"Started {StartedAtUtc:O} | duration {DurationMs} ms  ");
        b.AppendLine($"Exported {exported.ToUniversalTime():O}  ");
        if(ModelProvenance!=null){
            string safePack=Catalog.IsSafePackFile(ModelProvenance.PackFile)?ModelProvenance.PackFile:Literal(ModelProvenance.PackFile);
            b.AppendLine($"Model pack: {safePack} (ABI {ModelProvenance.EngineAbi} compatible; {Literal(ModelProvenance.QualityNote)})  ");
        }
        if(version!=1){
            var rm=ModeFor("remote");
            var mm=ModeFor("mic");
            string Fmt(ChannelClockMode m)=>m.DeviceClockAvailable
                ? (m.DevicePositionRateHz!=PacketClock.ExpectedSampleRateHz
                    ? $"{m.Mode} (device clock available; position rate {m.DevicePositionRateHz} Hz normalized to 16000 Hz)"
                    : $"{m.Mode} (device clock available; position rate {m.DevicePositionRateHz} Hz)")
                : $"{m.Mode} (device clock unavailable; timing uncertain; {Literal(m.Reason)})";
            b.AppendLine($"Clock modes: remote={Fmt(rm)} | mic={Fmt(mm)}  ");
        }
        foreach(var c in BoundaryCounts)
            b.AppendLine($"Native boundaries {c.Channel} — verified gaps={c.HardCount} omitted={c.HardOmitted}, unverified jumps={c.JumpCount} omitted={c.JumpOmitted}, reanchors={c.ReanchorCount} omitted={c.ReanchorOmitted}  ");
        if(version!=1 && ClockDiagnostics!=null && HasNonZeroDiagnostics){
            var parts=new List<string>();
            foreach(var ch in new[]{"remote","mic"}){
                if(ClockDiagnostics.TryGetValue(ch,out var d) && (d.ReanchorCount>0 || d.UnverifiedJumpCount>0 || d.DetailedIntervalsTruncated>0))
                    parts.Add($"{ch}: reanchors={d.ReanchorCount} (+{d.TotalReanchorMs} ms, learnedRate={(d.LearnedRatePpm/10000.0).ToString("F2",CultureInfo.InvariantCulture)}%, maxIntervalRate={(d.MaxIntervalRatePpm/10000.0).ToString("F2",CultureInfo.InvariantCulture)}%, excess={d.TotalExcessReanchorMs} ms), unverifiedJumps={d.UnverifiedJumpCount} (+{d.TotalUnverifiedJumpMs} ms), maxRawDrift={(d.MaxRawDrift100ns/10000.0).ToString("F2",CultureInfo.InvariantCulture)} ms"+
                        (d.DetailedIntervalsTruncated>0?$", truncated={d.DetailedIntervalsTruncated}":""));
            }
            if(parts.Count>0) b.AppendLine($"Clock diagnostics: {string.Join(" | ",parts)}  ");
        }
        b.AppendLine($"**{Status}** ({Literal(Reason)})");
        foreach(var tw in Warnings){
            string stepMs=(tw.StepError100ns/10000.0).ToString("F2",CultureInfo.InvariantCulture);
            string resMs=(tw.Residual100ns/10000.0).ToString("F2",CultureInfo.InvariantCulture);
            string note=tw.Reason=="DEVICE_CLOCK_UNAVAILABLE"
                ? "device position unavailable; QPC/sample timing uncorroborated"
                : $"step {stepMs} ms, residual {resMs} ms; device position contiguous, no missing frames proven";
            b.AppendLine($"\n**Timing warning** — {tw.Channel} at {Stamp(tw.AtMs)} ({note}; {Literal(tw.Reason)})");
        }
        foreach(var gap in Gaps){
            if(gap.StartMs is int gs && gap.EndMs is int ge){
                int dur=gap.DurationMs??(ge-gs);
                if(gap.Verified)
                    b.AppendLine($"\n**Gap (verified)** — {gap.Channel} missing audio [{Stamp(gs)}–{Stamp(ge)}] ({dur} ms; {Literal(gap.Reason)})");
                else if(gap.Kind=="qpc_epoch_reanchor")
                    b.AppendLine($"\n**QPC epoch re-anchor (unverified)** — {gap.Channel} presentation shift [{Stamp(gs)}–{Stamp(ge)}] (+{dur} ms; {Literal(gap.Reason)}; accumulated small positive QPC steps without device clock; missing audio neither confirmed nor excluded)");
                else
                    b.AppendLine($"\n**Uncertain interval (unverified)** — {gap.Channel} estimated [{Stamp(gs)}–{Stamp(ge)}] ({dur} ms; {Literal(gap.Reason)}; missing audio neither confirmed nor excluded)");
            }else{
                string chPrefix=gap.Channel!=null?gap.Channel+" ":"";
                b.AppendLine($"\n**Incomplete** — {chPrefix}possible gap, bounds unknown ({Literal(gap.Reason)})");
            }
        }
        if(Segments.Length==0)
            b.AppendLine("\nNo finalized speech segments.");
        foreach(var row in Segments){
            string display=labels?.Names.GetValueOrDefault(Key(row)) is string alias
                ? Literal(alias)+" (manual, "+Literal(Key(row))+")" : row.SpeakerLabel;
            string spanNote=row.SpannedReanchors is int sr && row.TimingShiftMs is int ts
                ? $" [spans {sr} QPC re-anchor{(sr==1?"":"s")}, +{ts} ms estimated shift]"
                : "";
            b.AppendLine().Append($"[{Stamp(row.StartMs)}–{Stamp(row.EndMs)}] {display} / {row.Channel} ({row.Language.ToUpperInvariant()}{(row.Uncertain?"?":"")}){spanNote} ")
                .AppendLine(Literal(row.Text));
        }
        return Encoding.UTF8.GetBytes(b.ToString());
    }
}
public sealed record Receipt(Guid SessionId,Guid RequestId,string Format,string Path,string Sha256,long Size);
public sealed record ExportInfo(Guid RequestId,Guid SessionId,string Format,string State,bool Partial);
internal sealed class ExportGate(Func<long> now)
{
    readonly HashSet<Guid> used=[];
    internal Transcript? Document {get;private set;}
    internal ExportInfo? Info {get;private set;}
    internal Receipt? FileReceipt {get;private set;}
    long expires;
    internal bool Busy=>Info?.State=="AWAITING_EXPORT_APPROVAL";
    internal void Set(Transcript? doc){ Document=doc; Info=null; FileReceipt=null; }
    internal void Tick(){if(Busy && now()>=expires) Cancel("REQUEST_EXPIRED");}
    internal void Cancel(string reason){if(Busy) Info=Info! with {State=reason};}
    internal string? Request(Guid session,Guid request,string format)
    {
        Tick();
        if(request==Guid.Empty || format is not ("json" or "md")) return "INVALID_ARGUMENT";
        if(Document==null) return "NOT_FINALIZED";
        if(Document.SessionId!=session) return "STALE_SESSION";
        if(Info?.RequestId==request){
            if(Info.Format!=format) return "ID_CONFLICT";
            return Info.State is "AWAITING_EXPORT_APPROVAL" or "EXPORTED"?null:Info.State;
        }
        if(used.Contains(request)) return "STALE_EXPORT";
        if(Busy) return "EXPORT_BUSY";
        if(used.Count>=4096) return "REQUEST_LIMIT";
        used.Add(request);
        Info=new(request,session,format,"AWAITING_EXPORT_APPROVAL",Document.Status=="PARTIAL");
        expires=now()+60000;
        FileReceipt=null;
        return null;
    }
    internal bool Review(ExportInfo shown,bool allow,bool acknowledgePartial,Func<Transcript,ExportInfo,Receipt> write)
    {
        Tick();
        if(!Busy || Info!=shown || Document?.SessionId!=shown.SessionId) return false;
        if(!allow){Cancel("APPROVAL_DENIED");return false;}
        if(shown.Partial && !acknowledgePartial) return false;
        Info=shown with {State="WRITING"};
        try {
            FileReceipt=write(Document,shown);
            Info=shown with {State="EXPORTED"};
            return true;
        } catch { Info=shown with {State="EXPORT_FAILED"}; return false; }
    }
}
