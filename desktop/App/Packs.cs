using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Verba;

internal record ExpandedSpec(long MaxBytes,long ExactBytes,string Sha256,string Header4);
internal record PackProgress(int Percent,string Stage);
internal record ProbeResult(bool Ok,string? Error,int EngineAbi,string? Format,long RawBytes,string? RawSha256,string[] Langs,string? Detail);
internal record CompatReceipt(string PackFile,string Sha256,long Bytes,int EngineAbi,string Format,long RawBytes,string RawSha256,string[] Langs);

internal sealed record PackInventory(
    bool[] BaselineFlags,
    HashSet<string> InstalledPackFiles,
    HashSet<string> SupportedFixedCodes,
    Dictionary<string,CompatReceipt> Receipts,
    Dictionary<string,string> Incompatibilities)
{
    internal static PackInventory FromBaselineFlags(bool[] flags){
        var files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codes=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<Packs.All.Length && i<flags.Length;i++){
            if(!flags[i]) continue;
            files.Add(Packs.All[i].File);
            foreach(var c in Packs.All[i].Codes) codes.Add(c);
        }
        return new(flags,files,codes,[],[]);
    }
}

internal record LanguagePack(string File,long Bytes,string Hash,string Title,string[] Codes,string? CustomUrl=null,bool IsBaseline=true){
    internal string Url=>CustomUrl??("https://raw.githubusercontent.com/shafranek-js/Verba/63d8270e3d8584940f930ce69010e07537b028c0/models/"+File);
}

internal static class Packs {
    internal const long MaxUnpackedBytes=96L*1024*1024;
    static readonly Regex TzfMagic=new(@"^TZF[0-9]$",RegexOptions.Compiled);

    internal static readonly string[] BaselineCodes=["cs","en","ru","uk","pl","sk"];
    internal static readonly LanguagePack[] All=[
        new("en-ru-uk.tzf.gz",33400935,"5215D4E6C90B9C119F1267862D83833BA5B6EA9C28C5DF4EBEFE4265E26F2F53","English · Русский · Українська",["en","ru","uk"],IsBaseline:true),
        new("pl-cs-sk.tzf.gz",31813790,"571550B959E5214DE3D8426DB75CF108EDA63BB532795200C32F0838FBB91849","Polski · Čeština · Slovenčina",["pl","cs","sk"],IsBaseline:true)];

    internal const string FrDeStagedRelPath="desktop/.local/M81/fr-de.tzf.gz";
    internal static readonly string[] HfAllowedHosts=["huggingface.co","us.aws.cdn.hf.co"];
    internal static readonly LanguagePack FrDeCandidate=new(
        "fr-de.tzf.gz",
        32274593,
        "BAD824503AE2250ABAB9004E36E863746E540209E01200A2294314E185A6B226",
        "Français · Deutsch",
        ["fr","de"],
        "https://huggingface.co/TelegramMessenger/TinyASR/resolve/688bb321efd4609a4ff1378647faba0a6ce4e48e/models/fr-de.tzf.gz",
        IsBaseline:false);
    internal static readonly ExpandedSpec FrDeExpanded=new(
        MaxBytes:64L*1024*1024,
        ExactBytes:37013290,
        Sha256:"18D414E8063FC51930FDE88790432D1072043F8A23962C494371471D3CDBB4DC",
        Header4:"TZF5");

    internal static readonly Dictionary<string,string> Names=new(){
        ["auto"]="Auto · CS / EN / RU",["cs"]="Čeština (CS)",["en"]="English (EN)",["ru"]="Русский (RU)",
        ["uk"]="Українська (UK)",["pl"]="Polski (PL)",["sk"]="Slovenčina (SK)"};

    internal static string Cache(string root){
        string fullRoot=Path.GetFullPath(root);
        if(fullRoot.Equals(Fixture.Root,StringComparison.OrdinalIgnoreCase)){
            string? env=Environment.GetEnvironmentVariable("VERBA_MODEL_CACHE");
            if(!string.IsNullOrWhiteSpace(env) && Path.IsPathFullyQualified(env))
                return Path.GetFullPath(env);
        }
        if(Fixture.IsPortableLayout(fullRoot)){
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify),"Verba","models");
        }
        return Path.Combine(root,"desktop",".local","models");
    }
    internal static string Target(string root,LanguagePack p)=>Path.Combine(Cache(root),p.File);
    internal static string ReceiptPath(string root,string packFile)=>Path.Combine(Cache(root),packFile+".compat.json");

    internal static bool Valid(string file,LanguagePack p){
        if(!Catalog.IsSafePackFile(p.File)) return false;
        try{
            var info=new FileInfo(file);
            if(!info.Exists || info.Length!=p.Bytes || info.LinkTarget!=null)return false;
            PrivateFiles.NoLinks(info.DirectoryName!);
            using var stream=File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream))==p.Hash;
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return false;}
    }

    internal static bool VerifyStreamingBounded(string gzFile,long maxBytes,out long rawBytes,out string rawSha256,out string header4,CancellationToken cancel=default){
        rawBytes=0;rawSha256="";header4="";
        if(maxBytes<=0) return false;
        try{
            var info=new FileInfo(gzFile);
            if(!info.Exists || info.LinkTarget!=null)return false;
            PrivateFiles.NoLinks(info.DirectoryName!);
            using var fs=File.OpenRead(gzFile);
            using var gz=new GZipStream(fs,CompressionMode.Decompress,leaveOpen:false);
            using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buf=new byte[65536];
            byte[] header=new byte[4];
            int headerFilled=0;
            long total=0;
            while(true){
                cancel.ThrowIfCancellationRequested();
                int read=gz.Read(buf,0,buf.Length);
                if(read==0)break;
                total+=read;
                if(total>maxBytes)return false;
                if(headerFilled<4){
                    int copy=Math.Min(4-headerFilled,read);
                    Buffer.BlockCopy(buf,0,header,headerFilled,copy);
                    headerFilled+=copy;
                }
                sha.AppendData(buf,0,read);
            }
            if(total<16 || headerFilled!=4)return false;
            string magic=Encoding.ASCII.GetString(header);
            if(!TzfMagic.IsMatch(magic))return false;
            rawBytes=total;
            header4=magic;
            rawSha256=Convert.ToHexString(sha.GetHashAndReset());
            return true;
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException){
            return false;
        }
    }

    internal static bool VerifyExpanded(string gzFile,ExpandedSpec spec,CancellationToken cancel=default){
        if(spec.MaxBytes<=0 || spec.ExactBytes<=0 || spec.ExactBytes>spec.MaxBytes || spec.Header4.Length!=4)
            return false;
        if(!VerifyStreamingBounded(gzFile,Math.Min(spec.MaxBytes,spec.ExactBytes),out long rawBytes,out string rawSha,out string header4,cancel))
            return false;
        return rawBytes==spec.ExactBytes && header4==spec.Header4 && rawSha==spec.Sha256;
    }

    internal static bool IsStagedValid(string root,LanguagePack p,string relPath){
        try{
            string full=Path.GetFullPath(Path.Combine(root,relPath));
            string fullRoot=Path.GetFullPath(root);
            if(!full.StartsWith(fullRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))return false;
            return Valid(full,p);
        }catch{return false;}
    }

    internal static bool Installed(string root,LanguagePack p)=>
        Catalog.IsSafePackFile(p.File) &&
        (Valid(Path.Combine(root,"models",p.File),p)||Valid(Target(root,p),p));

    internal static CompatReceipt? ReadReceipt(string root,LanguagePack p){
        if(!Catalog.IsSafePackFile(p.File)) return null;
        string path=ReceiptPath(root,p.File);
        try{
            var info=new FileInfo(path);
            if(!info.Exists || info.LinkTarget!=null || info.Length is <=0 or >16384) return null;
            PrivateFiles.NoLinks(info.DirectoryName!);
            var r=JsonSerializer.Deserialize<CompatReceipt>(File.ReadAllText(path,Encoding.UTF8),Pipe.Json);
            if(r==null || !r.PackFile.Equals(p.File,StringComparison.OrdinalIgnoreCase) ||
               !r.Sha256.Equals(p.Hash,StringComparison.OrdinalIgnoreCase) ||
               r.Bytes!=p.Bytes || r.EngineAbi!=Catalog.EngineAbi ||
               !TzfMagic.IsMatch(r.Format??"") || r.RawBytes is <=0 or >MaxUnpackedBytes ||
               r.Langs==null || !p.Codes.All(c=>r.Langs.Contains(c,StringComparer.Ordinal)))
                return null;
            return r;
        }catch{return null;}
    }

    static void EnsureSafeCache(string cache){
        string? probe=cache;
        while(probe!=null && !Directory.Exists(probe)) probe=Path.GetDirectoryName(probe);
        if(probe!=null) PrivateFiles.NoLinks(probe);
        Directory.CreateDirectory(cache);
        PrivateFiles.NoLinks(cache);
    }

    internal static void WriteReceipt(string root,CompatReceipt receipt){
        string cache=Cache(root);
        EnsureSafeCache(cache);
        string dest=ReceiptPath(root,receipt.PackFile);
        string temp=Path.Combine(cache,Guid.NewGuid().ToString("N")+".compat.part");
        bool own=false;
        try{
            File.WriteAllText(temp,JsonSerializer.Serialize(receipt,Pipe.Json),Encoding.UTF8);
            own=true;
            PrivateFiles.NoLinks(cache);
            File.Move(temp,dest,true);
            own=false;
        }finally{if(own && File.Exists(temp)) File.Delete(temp);}
    }

    internal static async Task<ProbeResult> ProbeWasm(string root,string candidateFile,LanguagePack pack,CancellationToken cancel){
        if(!Catalog.IsSafePackFile(pack.File))
            return new(false,"INVALID_PACK_NAME",Catalog.EngineAbi,null,0,null,[],"Unsafe pack filename.");
        string node=Fixture.NodePath(Fixture.Root);
        string runtime=Path.Combine(AppContext.BaseDirectory,"runtime");
        string probeScript=Path.Combine(runtime,"probe.cjs");
        string catalogScript=Path.Combine(runtime,"catalog.cjs");
        if(!Fixture.VerifyPinnedFile(node,Fixture.PinnedNodeHash) ||
           !Fixture.VerifyPinnedFile(probeScript,Fixture.PinnedProbeHash) ||
           !Fixture.VerifyPinnedFile(catalogScript,Fixture.PinnedCatalogHash))
            return new(false,"RUNTIME_MISMATCH",Catalog.EngineAbi,null,0,null,[],"Pinned local compatibility probe runtime mismatch.");

        string fullRoot=Path.GetFullPath(root);
        string fullCache=Path.GetFullPath(Cache(root));
        string fullCandidate=Path.GetFullPath(candidateFile);
        bool inRoot=fullCandidate.StartsWith(fullRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        bool inCache=fullCandidate.StartsWith(fullCache+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
        if(!inRoot && !inCache)
            return new(false,"PATH_OUTSIDE_ROOT",Catalog.EngineAbi,null,0,null,[],"Candidate file outside Verba root and model cache.");

        var psi=new ProcessStartInfo(node){
            WorkingDirectory=fullRoot,
            CreateNoWindow=true,
            UseShellExecute=false,
            RedirectStandardOutput=true,
            RedirectStandardError=true,
            StandardOutputEncoding=Encoding.UTF8
        };
        psi.Environment["VERBA_MODEL_CACHE"]=fullCache;
        psi.Environment.Remove("NODE_OPTIONS");
        psi.Environment.Remove("NODE_PATH");
        psi.Environment.Remove("NODE_COMPILE_CACHE");
        psi.Environment.Remove("NODE_V8_COVERAGE");
        psi.Environment.Remove("NODE_REDIRECT_WARNINGS");
        psi.ArgumentList.Add("--permission");
        psi.ArgumentList.Add("--allow-fs-read="+fullRoot);
        if(!Path.GetFullPath(runtime).StartsWith(fullRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add("--allow-fs-read="+Path.GetFullPath(runtime));
        if(!fullCache.StartsWith(fullRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add("--allow-fs-read="+fullCache);
        psi.ArgumentList.Add(probeScript);
        psi.ArgumentList.Add(fullCandidate);
        psi.ArgumentList.Add(pack.File);
        psi.ArgumentList.Add(pack.Hash);
        psi.ArgumentList.Add(pack.Bytes.ToString());
        psi.ArgumentList.Add(string.Join(",",pack.Codes));

        using var proc=Process.Start(psi)??throw new IOException("Could not start compatibility probe.");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var reg=deadline.Token.Register(()=>{try{if(!proc.HasExited) proc.Kill(true);}catch{}});
        string stdout=await proc.StandardOutput.ReadToEndAsync(deadline.Token);
        await proc.WaitForExitAsync(deadline.Token);
        string line=stdout.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries).LastOrDefault()??"";
        if(string.IsNullOrWhiteSpace(line))
            return new(false,"PROBE_FAILED",Catalog.EngineAbi,null,0,null,[],"Compatibility probe returned no output.");
        try{
            using var doc=JsonDocument.Parse(line);
            var el=doc.RootElement;
            bool ok=el.TryGetProperty("ok",out var okEl) && okEl.GetBoolean();
            string? err=el.TryGetProperty("error",out var errEl)?errEl.GetString():null;
            int abi=el.TryGetProperty("engineAbi",out var abiEl) && abiEl.ValueKind==JsonValueKind.Number?abiEl.GetInt32():Catalog.EngineAbi;
            string? fmt=el.TryGetProperty("format",out var fmtEl)?fmtEl.GetString():null;
            long rawBytes=el.TryGetProperty("rawBytes",out var rbEl) && rbEl.ValueKind==JsonValueKind.Number?rbEl.GetInt64():0;
            string? rawSha=el.TryGetProperty("rawSha256",out var rsEl)?rsEl.GetString():null;
            string[] langs=el.TryGetProperty("langs",out var lEl) && lEl.ValueKind==JsonValueKind.Array
                ?lEl.EnumerateArray().Select(x=>x.GetString()??"").Where(x=>x.Length>0).ToArray()
                :(el.TryGetProperty("actualLangs",out var alEl) && alEl.ValueKind==JsonValueKind.Array
                    ?alEl.EnumerateArray().Select(x=>x.GetString()??"").Where(x=>x.Length>0).ToArray():[]);
            string? detail=el.TryGetProperty("detail",out var dEl)?dEl.GetString():null;
            return new(ok,err,abi,fmt,rawBytes,rawSha,langs,detail);
        }catch{
            return new(false,"PROBE_PARSE_FAILED",Catalog.EngineAbi,null,0,null,[],"Malformed probe verdict.");
        }
    }

    internal static bool[] Scan()=>All.Select(p=>Installed(Fixture.Root,p)).ToArray();

    internal static PackInventory ScanState(string? root=null){
        string r=root??Fixture.Root;
        bool[] baseFlags=All.Select(p=>Installed(r,p)).ToArray();
        var files=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codes=new HashSet<string>(StringComparer.Ordinal);
        var receipts=new Dictionary<string,CompatReceipt>(StringComparer.OrdinalIgnoreCase);
        var incompat=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<All.Length;i++){
            if(!baseFlags[i]) continue;
            files.Add(All[i].File);
            foreach(var c in All[i].Codes) codes.Add(c);
        }
        var snap=Catalog.Load(r,PackInventory.FromBaselineFlags(baseFlags),null,out _);
        if(snap!=null){
            foreach(var e in snap.Entries){
                if(e.IsBaseline || e.MinAbi>Catalog.EngineAbi) continue;
                var pack=e.ToLanguagePack();
                if(!Installed(r,pack)) continue;
                var receipt=ReadReceipt(r,pack);
                if(receipt!=null){
                    files.Add(pack.File);
                    receipts[pack.File]=receipt;
                    foreach(var c in pack.Codes) codes.Add(c);
                }else{
                    // File exists with valid compressed SHA-256, but lacks compatibility receipt;
                    // do not silently enable until ABI/language-tag compatibility is verified.
                    incompat[pack.File]="Installed archive has not passed local ABI 10 compatibility probe yet. Click Check files or reinstall.";
                }
            }
        }
        return new(baseFlags,files,codes,receipts,incompat);
    }

    internal static async Task<PackInventory> ScanAndProbeUnverified(string? root=null,CancellationToken cancel=default){
        string r=root??Fixture.Root;
        var inv=ScanState(r);
        var snap=Catalog.Load(r,inv,null,out _);
        if(snap==null) return inv;
        foreach(var e in snap.Entries){
            if(e.IsBaseline || e.MinAbi>Catalog.EngineAbi) continue;
            if(inv.InstalledPackFiles.Contains(e.File)) continue;
            var pack=e.ToLanguagePack();
            string? path=File.Exists(Path.Combine(r,"models",pack.File)) && Valid(Path.Combine(r,"models",pack.File),pack)
                ?Path.Combine(r,"models",pack.File)
                :(Valid(Target(r,pack),pack)?Target(r,pack):null);
            if(path==null) continue;
            var verdict=await ProbeWasm(r,path,pack,cancel);
            if(verdict.Ok && verdict.EngineAbi==Catalog.EngineAbi && pack.Codes.All(c=>verdict.Langs.Contains(c,StringComparer.Ordinal))){
                var receipt=new CompatReceipt(pack.File,pack.Hash,pack.Bytes,verdict.EngineAbi,verdict.Format??"TZF0",verdict.RawBytes,verdict.RawSha256??"",verdict.Langs);
                WriteReceipt(r,receipt);
                inv.InstalledPackFiles.Add(pack.File);
                inv.Receipts[pack.File]=receipt;
                inv.Incompatibilities.Remove(pack.File);
                foreach(var c in pack.Codes) inv.SupportedFixedCodes.Add(c);
            }else{
                inv.Incompatibilities[pack.File]=verdict.Detail??verdict.Error??"ABI 10 compatibility probe failed.";
            }
        }
        return inv;
    }

    internal static string[] SelectableLanguages(PackInventory? inv){
        var list=new List<string>{"auto"};
        list.AddRange(BaselineCodes);
        if(inv!=null){
            var extra=inv.SupportedFixedCodes
                .Where(c=>!BaselineCodes.Contains(c,StringComparer.Ordinal))
                .OrderBy(c=>Catalog.DisplayName(c),StringComparer.OrdinalIgnoreCase)
                .ThenBy(c=>c,StringComparer.Ordinal);
            list.AddRange(extra);
        }
        return list.ToArray();
    }

    internal static bool Supports(string code,bool[] flags)=>code=="auto"?flags.All(x=>x):
        All.Where((p,i)=>flags[i]).Any(p=>p.Codes.Contains(code));

    internal static bool Supports(string code,PackInventory inv)=>
        code=="auto"?inv.BaselineFlags.All(x=>x):inv.SupportedFixedCodes.Contains(code);

    internal static CatalogEntry? ResolveInstalledFixed(string root,string code,out CompatReceipt? receipt){
        receipt=null;
        if(code=="auto" || !Catalog.IsKnownSpeechCode(code)) return null;
        var inv=ScanState(root);
        if(!Supports(code,inv)) return null;
        var snap=Catalog.Load(root,inv,null,out _);
        if(snap==null || !snap.RoutesByCode.TryGetValue(code,out var entry)) return null;
        var pack=entry.ToLanguagePack();
        if(!Installed(root,pack)) return null;
        if(!entry.IsBaseline){
            receipt=ReadReceipt(root,pack);
            if(receipt==null) return null;
        }
        return entry;
    }

    internal static async Task Download(LanguagePack p,IProgress<int> progress,CancellationToken token){
        if(!All.Any(pack=>ReferenceEquals(pack,p)))throw new ArgumentException();
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseDefaultCredentials=false,UseProxy=false};
        using var client=new HttpClient(handler);
        await Install(Fixture.Root,p,client,progress,token);
    }

    internal static async Task<ProbeResult> DownloadOrInstallCatalogPack(
        string root,
        CatalogEntry entry,
        IProgress<PackProgress>? progress,
        CancellationToken cancel,
        HttpClient? customClient=null,
        Func<string,LanguagePack,CancellationToken,Task<ProbeResult>>? customProbe=null)
    {
        if(!Catalog.IsSafePackFile(entry.File)) throw new InvalidDataException("Unsafe pack file.");
        if(entry.MinAbi>Catalog.EngineAbi)
            throw new InvalidDataException($"ABI incompatible: requires ABI {entry.MinAbi}, engine is ABI {Catalog.EngineAbi}.");
        var pack=entry.ToLanguagePack();
        var probe=customProbe??((f,p,t)=>ProbeWasm(root,f,p,t));
        if(entry.StagedLocalPath!=null && !entry.IsBaseline && Valid(entry.StagedLocalPath,pack)){
            progress?.Report(new(10,"Verifying local staged package…"));
            return await InstallFromVerifiedLocalAsync(root,pack,entry.StagedLocalPath,null,probe,progress,cancel);
        }
        HttpClient? ownedClient=null;
        try{
            var client=customClient;
            if(client==null){
                var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseDefaultCredentials=false,UseProxy=false};
                ownedClient=new HttpClient(handler);
                client=ownedClient;
            }
            string[] hosts=entry.IsBaseline?["raw.githubusercontent.com"]:HfAllowedHosts;
            int maxRedir=entry.IsBaseline?0:1;
            progress?.Report(new(0,entry.IsBaseline?"Connecting to GitHub…":"Connecting to HuggingFace…"));
            return await InstallWithRedirectsAndProbe(root,pack,client,hosts,maxRedir,null,probe,progress,cancel);
        }finally{ownedClient?.Dispose();}
    }

    internal static Task Install(string root,LanguagePack p,HttpClient client,IProgress<int>? progress,CancellationToken cancel)=>
        InstallWithRedirects(root,p,client,["raw.githubusercontent.com"],maxRedirects:0,expanded:null,progress,cancel);

    internal static void InstallFromVerifiedLocal(string root,LanguagePack p,string stagedFile,ExpandedSpec? expanded,CancellationToken cancel){
        InstallFromVerifiedLocalAsync(root,p,stagedFile,expanded,probe:null,progress:null,cancel).GetAwaiter().GetResult();
    }

    internal static async Task<ProbeResult> InstallFromVerifiedLocalAsync(
        string root,LanguagePack p,string stagedFile,ExpandedSpec? expanded,
        Func<string,LanguagePack,CancellationToken,Task<ProbeResult>>? probe,
        IProgress<PackProgress>? progress,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(!Catalog.IsSafePackFile(p.File)) throw new InvalidDataException("Unsafe pack file.");
        if(Installed(root,p) && (p.IsBaseline || ReadReceipt(root,p)!=null)){
            progress?.Report(new(100,"Already installed."));
            var existing=ReadReceipt(root,p);
            return new(true,null,Catalog.EngineAbi,existing?.Format??"TZF0",existing?.RawBytes??0,existing?.RawSha256,existing?.Langs??p.Codes,null);
        }
        if(!Valid(stagedFile,p))throw new InvalidDataException("Staged package hash or size mismatch.");
        if(expanded!=null && !VerifyExpanded(stagedFile,expanded,cancel))
            throw new InvalidDataException("Staged package expanded validation failed.");
        string cache=Cache(root),dest=Target(root,p);
        EnsureSafeCache(cache);
        bool destAlreadyValid=File.Exists(dest) && Valid(dest,p);
        if(File.Exists(dest) && !destAlreadyValid) throw new IOException("Invalid cache file");

        string temp=destAlreadyValid?dest:Path.Combine(cache,Guid.NewGuid().ToString("N")+".part");
        bool own=false;
        try{
            if(!destAlreadyValid){
                using(var src=new FileStream(stagedFile,FileMode.Open,FileAccess.Read,FileShare.Read))
                using(var dst=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536)){
                    own=true;
                    long total=0;byte[] buf=new byte[65536];
                    while(true){
                        cancel.ThrowIfCancellationRequested();
                        int read=src.Read(buf,0,buf.Length);
                        if(read==0)break;
                        total+=read;
                        if(total>p.Bytes)throw new InvalidDataException("Staged package size exceeded.");
                        dst.Write(buf,0,read);
                        progress?.Report(new((int)(60*total/p.Bytes),"Copying local package…"));
                    }
                    if(total!=p.Bytes)throw new InvalidDataException("Staged package truncated.");
                    dst.Flush(true);
                }
                if(!Valid(temp,p))throw new InvalidDataException("Published hash mismatch.");
            }
            return await FinalizePublishAsync(root,cache,temp,dest,destAlreadyValid,own,p,expanded,probe,progress,cancel,()=>own=false);
        }finally{if(own && File.Exists(temp))File.Delete(temp);}
    }

    internal static Task InstallWithRedirects(
        string root,LanguagePack p,HttpClient client,string[] allowedHosts,int maxRedirects,
        ExpandedSpec? expanded,IProgress<int>? progress,CancellationToken cancel)=>
        InstallWithRedirectsAndProbe(root,p,client,allowedHosts,maxRedirects,expanded,probe:null,
            progress==null?null:new Progress<PackProgress>(x=>progress.Report(x.Percent)),cancel);

    internal static async Task<ProbeResult> InstallWithRedirectsAndProbe(
        string root,LanguagePack p,HttpClient client,string[] allowedHosts,int maxRedirects,
        ExpandedSpec? expanded,
        Func<string,LanguagePack,CancellationToken,Task<ProbeResult>>? probe,
        IProgress<PackProgress>? progress,CancellationToken cancel)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(120));
        var token=deadline.Token;
        token.ThrowIfCancellationRequested();
        if(!Catalog.IsSafePackFile(p.File)) throw new InvalidDataException("Unsafe pack file.");
        if(Installed(root,p) && (p.IsBaseline || ReadReceipt(root,p)!=null)){
            progress?.Report(new(100,"Already installed."));
            var existing=ReadReceipt(root,p);
            return new(true,null,Catalog.EngineAbi,existing?.Format??"TZF0",existing?.RawBytes??0,existing?.RawSha256,existing?.Langs??p.Codes,null);
        }
        string cache=Cache(root),dest=Target(root,p);
        EnsureSafeCache(cache);
        if(File.Exists(dest))throw new IOException("Invalid cache file");

        Uri current=new(p.Url);
        static bool Allowed(Uri u,string[] hosts)=>
            u.Scheme.Equals(Uri.UriSchemeHttps,StringComparison.OrdinalIgnoreCase) &&
            hosts.Any(h=>u.Host.Equals(h,StringComparison.OrdinalIgnoreCase));
        if(!Allowed(current,allowedHosts))
            throw new InvalidDataException("Origin host not allowlisted.");

        HttpResponseMessage? response=null;
        try{
            for(int hop=0;;hop++){
                using var req=new HttpRequestMessage(HttpMethod.Get,current);
                response=await client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,token);
                if((int)response.StatusCode is 301 or 302 or 303 or 307 or 308){
                    if(hop>=maxRedirects || response.Headers.Location is not Uri loc)
                        throw new InvalidDataException("Disallowed redirect.");
                    Uri next=loc.IsAbsoluteUri?loc:new Uri(current,loc);
                    response.Dispose();response=null;
                    if(!Allowed(next,allowedHosts))
                        throw new InvalidDataException("Redirect host not allowlisted.");
                    current=next;
                    continue;
                }
                break;
            }
            if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentLength is long n && n!=p.Bytes)
                throw new InvalidDataException("Unexpected response status or content length.");
            await using var stream=await response.Content.ReadAsStreamAsync(token);
            string temp=Path.Combine(cache,Guid.NewGuid().ToString("N")+".part");
            bool own=false;
            try{
                await using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true)){
                    own=true;long total=0;var buf=new byte[65536];
                    while(true){
                        int read=await stream.ReadAsync(buf,token);if(read==0)break;
                        total+=read;if(total>p.Bytes)throw new InvalidDataException("Response exceeded expected size.");
                        await f.WriteAsync(buf.AsMemory(0,read),token);
                        int pct=(int)(85*total/p.Bytes);
                        progress?.Report(new(pct,$"Downloading {pct}%…"));
                    }
                    if(total!=p.Bytes)throw new InvalidDataException("Response truncated.");
                    await f.FlushAsync(token);
                }
                if(!Valid(temp,p))throw new InvalidDataException("Downloaded SHA-256 mismatch.");
                return await FinalizePublishAsync(root,cache,temp,dest,false,own,p,expanded,probe,progress,token,()=>own=false);
            }finally{if(own && File.Exists(temp))File.Delete(temp);}
        }finally{response?.Dispose();}
    }

    static async Task<ProbeResult> FinalizePublishAsync(
        string root,string cache,string candidate,string dest,bool destAlreadyValid,bool own,
        LanguagePack p,ExpandedSpec? expanded,
        Func<string,LanguagePack,CancellationToken,Task<ProbeResult>>? probe,
        IProgress<PackProgress>? progress,CancellationToken token,Action releaseTemp)
    {
        progress?.Report(new(90,"Verifying archive header & expansion bounds…"));
        if(expanded!=null){
            if(!VerifyExpanded(candidate,expanded,token))
                throw new InvalidDataException("Archive expanded validation failed.");
        }else if(probe!=null){
            if(!VerifyStreamingBounded(candidate,MaxUnpackedBytes,out _,out _,out _,token))
                throw new InvalidDataException("Archive corrupt, invalid TZF header, or exceeds 96 MiB bound.");
        }
        ProbeResult verdict=new(true,null,Catalog.EngineAbi,"TZF0",0,null,p.Codes,null);
        if(probe!=null){
            progress?.Report(new(94,"Checking ABI 10 & language-tag compatibility…"));
            verdict=await probe(candidate,p,token);
            if(!verdict.Ok || verdict.EngineAbi!=Catalog.EngineAbi || !p.Codes.All(c=>verdict.Langs.Contains(c,StringComparer.Ordinal))){
                string reason=verdict.Detail??verdict.Error??"ABI 10 compatibility probe failed.";
                throw new CompatibilityException(verdict.Error??"ABI_INCOMPATIBLE",reason);
            }
        }
        PrivateFiles.NoLinks(cache);
        token.ThrowIfCancellationRequested();
        if(!destAlreadyValid){
            File.Move(candidate,dest,false);
            releaseTemp();
        }
        if(!p.IsBaseline && probe!=null){
            WriteReceipt(root,new(p.File,p.Hash,p.Bytes,verdict.EngineAbi,verdict.Format??"TZF0",verdict.RawBytes,verdict.RawSha256??"",verdict.Langs));
        }
        progress?.Report(new(100,"Installed · ABI 10 compatible."));
        return verdict;
    }
}

internal sealed class CompatibilityException(string code,string detail):Exception(detail){
    internal string Code {get;}=code;
}
