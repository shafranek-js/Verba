using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Verba;

internal enum CatalogState {
    BaselineInstalled,
    BaselineMissing,
    CatalogInstalledCompatible,
    CatalogStagedLocal,
    CatalogAvailable,
    CatalogIncompatible
}

internal sealed record CatalogEntry(
    string Path,
    string File,
    string[] Codes,
    string[] DisplayNames,
    int MinAbi,
    long Bytes,
    string Sha256,
    string DownloadUrl,
    bool IsBaseline,
    CatalogState State,
    string Badge,
    string Detail,
    string? StagedLocalPath=null){
    internal LanguagePack ToLanguagePack()=>new(File,Bytes,Sha256,string.Join(" · ",DisplayNames),Codes,DownloadUrl,IsBaseline);
}

internal sealed record CatalogSnapshot(
    int EngineAbi,
    string ManifestSha256,
    string HfRevision,
    int SpeechPackCount,
    int DistinctCodeCount,
    CatalogEntry[] Entries,
    IReadOnlyDictionary<string,string> Names,
    IReadOnlyDictionary<string,CatalogEntry> RoutesByCode);

internal static class Catalog {
    internal const string StableManifestRelPath="releases/m79/stable.json";
    internal const string PinnedManifestSha256="0E8173346335AFCBAA8C6F6450B9E95E3393EC474F93ED221E7C814B5BD95E05";
    internal const string PinnedHfRevision="688bb321efd4609a4ff1378647faba0a6ce4e48e";
    internal const int EngineAbi=10;
    internal const int ExpectedSpeechPackCount=37;
    internal const int ExpectedDistinctCodeCount=94;

    static readonly Regex SafeManifestRelPath=new(@"^models/[a-z0-9][a-z0-9-]*\.tzf\.gz$",RegexOptions.Compiled);
    static readonly Regex SafeFileName=new(@"^[a-z0-9][a-z0-9-]*\.tzf\.gz$",RegexOptions.Compiled);

    internal static bool IsSafePackFile(string file)=>SafeFileName.IsMatch(file);
    internal static string NormalizeCode(string code)=>code.Replace('_','-').Trim().ToLowerInvariant();

    static readonly Lazy<CatalogSnapshot?> DefaultCatalog=new(()=>LoadRaw(Fixture.Root,null,null,out _));

    internal static bool IsKnownSpeechCode(string code){
        if(string.IsNullOrWhiteSpace(code)) return false;
        if(Packs.BaselineCodes.Contains(code)) return true;
        var snap=DefaultCatalog.Value;
        return snap!=null && snap.RoutesByCode.ContainsKey(code);
    }

    internal static string DisplayName(string code){
        if(Packs.Names.TryGetValue(code,out var baseName)) return baseName;
        var snap=DefaultCatalog.Value;
        if(snap!=null && snap.Names.TryGetValue(code,out var label))
            return $"{label} ({code})";
        return code;
    }

    static void RejectDuplicateKeys(ReadOnlySpan<byte> utf8){
        var reader=new Utf8JsonReader(utf8,new JsonReaderOptions{CommentHandling=JsonCommentHandling.Disallow,AllowTrailingCommas=false});
        var stack=new Stack<HashSet<string>>();
        while(reader.Read()){
            if(reader.TokenType==JsonTokenType.StartObject) stack.Push(new HashSet<string>(StringComparer.Ordinal));
            else if(reader.TokenType==JsonTokenType.EndObject) stack.Pop();
            else if(reader.TokenType==JsonTokenType.PropertyName){
                string name=reader.GetString()!;
                if(!stack.Peek().Add(name)) throw new InvalidDataException("Duplicate JSON key: "+name);
            }
        }
    }

    internal static CatalogSnapshot? Load(
        string root,
        PackInventory? inventory,
        IReadOnlyDictionary<string,string>? incompatibilities,
        out string? error,
        string? manifestRelPath=null)=>
        LoadRaw(root,inventory,incompatibilities,out error,manifestRelPath);

    internal static CatalogSnapshot? Load(string root,bool[]? verifiedBaseline,out string? error,string? manifestRelPath=null){
        PackInventory? inv=verifiedBaseline==null?null:PackInventory.FromBaselineFlags(verifiedBaseline);
        return LoadRaw(root,inv,null,out error,manifestRelPath);
    }

    static CatalogSnapshot? LoadRaw(
        string root,
        PackInventory? inventory,
        IReadOnlyDictionary<string,string>? incompatibilities,
        out string? error,
        string? manifestRelPath=null)
    {
        error=null;
        try{
            string rel=manifestRelPath??StableManifestRelPath;
            string full=Path.GetFullPath(Path.Combine(root,rel));
            string fullRoot=Path.GetFullPath(root);
            if(!full.StartsWith(fullRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Manifest outside root");
            var info=new FileInfo(full);
            if(!info.Exists || info.LinkTarget!=null || info.Length is <=0 or >2_000_000)
                throw new InvalidDataException("Manifest missing or invalid size");
            PrivateFiles.NoLinks(info.DirectoryName!);
            byte[] raw=File.ReadAllBytes(full);
            byte[] lf=NormalizeLf(raw);
            string digest=Convert.ToHexString(SHA256.HashData(lf));
            if(digest!=PinnedManifestSha256)
                throw new InvalidDataException("Manifest SHA-256 mismatch");
            RejectDuplicateKeys(lf);
            using var doc=JsonDocument.Parse(lf);
            var rootEl=doc.RootElement;
            int abi=rootEl.GetProperty("engine").GetProperty("abi").GetInt32();
            if(abi!=EngineAbi) throw new InvalidDataException("Unsupported engine ABI");
            var upstream=rootEl.GetProperty("upstream");
            string hfRev=upstream.GetProperty("hf").GetString()??"";
            if(hfRev!=PinnedHfRevision) throw new InvalidDataException("Unexpected HF revision pin");
            var namesEl=upstream.GetProperty("names");
            var names=new Dictionary<string,string>(StringComparer.Ordinal);
            var normNames=new HashSet<string>(StringComparer.Ordinal);
            foreach(var prop in namesEl.EnumerateObject()){
                string val=prop.Value.GetString()??throw new InvalidDataException("Missing language name");
                names[prop.Name]=val;
                if(!normNames.Add(NormalizeCode(prop.Name)))
                    throw new InvalidDataException("Language alias collision");
            }
            var seenNorm=new Dictionary<string,(string Path,int MinAbi)>(StringComparer.Ordinal);
            var routesByCode=new Dictionary<string,CatalogEntry>(StringComparer.Ordinal);
            var list=new List<CatalogEntry>();
            foreach(var entry in upstream.GetProperty("entries").EnumerateArray()){
                string relModel=entry.GetProperty("path").GetString()??"";
                if(!relModel.EndsWith(".tzf.gz",StringComparison.Ordinal)) continue;
                if(!SafeManifestRelPath.IsMatch(relModel)) throw new InvalidDataException("Unsafe catalog model path: "+relModel);
                int minAbi=entry.GetProperty("minAbi").GetInt32();
                long bytes=entry.GetProperty("bytes").GetInt64();
                string sha=(entry.GetProperty("sha256").GetString()??"").ToUpperInvariant();
                if(minAbi<=0 || bytes<=0 || sha.Length!=64) throw new InvalidDataException("Invalid catalog entry");
                var codes=entry.GetProperty("codes").EnumerateArray().Select(c=>c.GetString()??"").ToArray();
                if(codes.Length==0) throw new InvalidDataException("Empty codes");
                var labels=new string[codes.Length];
                for(int i=0;i<codes.Length;i++){
                    if(!names.TryGetValue(codes[i],out var display))
                        throw new InvalidDataException("Unknown language code: "+codes[i]);
                    labels[i]=display;
                    if(minAbi<=abi){
                        string norm=NormalizeCode(codes[i]);
                        if(seenNorm.TryGetValue(norm,out var prior)){
                            if(prior.MinAbi==minAbi && prior.Path!=relModel)
                                throw new InvalidDataException("Ambiguous catalog route: "+codes[i]);
                            if(prior.MinAbi<minAbi) seenNorm[norm]=(relModel,minAbi);
                        }else seenNorm[norm]=(relModel,minAbi);
                    }
                }
                string file=Path.GetFileName(relModel);
                int baseIdx=Array.FindIndex(Packs.All,p=>p.File.Equals(file,StringComparison.OrdinalIgnoreCase));
                bool isBaseline=baseIdx>=0;
                long effectiveBytes=isBaseline?Packs.All[baseIdx].Bytes:bytes;
                string effectiveSha=isBaseline?Packs.All[baseIdx].Hash:sha;
                string url=isBaseline
                    ?Packs.All[baseIdx].Url
                    :$"https://huggingface.co/TelegramMessenger/TinyASR/resolve/{hfRev}/{relModel}";

                string? incompat=null;
                if(incompatibilities!=null && incompatibilities.TryGetValue(file,out var reason)) incompat=reason;
                else if(inventory?.Incompatibilities.TryGetValue(file,out var invReason)==true) incompat=invReason;

                CatalogState state;
                string badge,detail;
                string? stagedPath=null;
                if(isBaseline){
                    bool installed=inventory?.BaselineFlags!=null && baseIdx<inventory.BaselineFlags.Length && inventory.BaselineFlags[baseIdx];
                    state=installed?CatalogState.BaselineInstalled:CatalogState.BaselineMissing;
                    badge=installed?"Installed · Baseline":"Baseline · Not installed";
                    detail="Included in 6-language baseline. Auto uses CS, EN and RU only.";
                }else if(minAbi>abi){
                    state=CatalogState.CatalogIncompatible;
                    badge=$"ABI incompatible (needs ABI {minAbi})";
                    detail=$"Requires engine ABI {minAbi}; pinned local engine is ABI {abi}.";
                }else if(!string.IsNullOrWhiteSpace(incompat)){
                    state=CatalogState.CatalogIncompatible;
                    badge="ABI incompatible";
                    detail=incompat!;
                }else if(inventory?.InstalledPackFiles.Contains(file)==true){
                    state=CatalogState.CatalogInstalledCompatible;
                    badge="Installed · ABI 10 compatible (upstream quality)";
                    detail="SHA-256 and ABI 10 language-tag compatibility verified locally. Recognition quality is upstream TinyASR's responsibility.";
                }else{
                    var candidatePack=new LanguagePack(file,effectiveBytes,effectiveSha,string.Join(" · ",labels),codes,url,false);
                    if(file.Equals(Packs.FrDeCandidate.File,StringComparison.OrdinalIgnoreCase) &&
                       Packs.IsStagedValid(root,candidatePack,Packs.FrDeStagedRelPath)){
                        stagedPath=Path.GetFullPath(Path.Combine(root,Packs.FrDeStagedRelPath));
                        state=CatalogState.CatalogStagedLocal;
                        badge="Staged locally · ABI 10 · Ready to install";
                        detail="Verified local package staged in desktop/.local/M81/. Click Install local to verify ABI 10 compatibility and enable fixed-language selection (no network).";
                    }else{
                        state=CatalogState.CatalogAvailable;
                        badge="Upstream catalog · ABI 10 · Not installed";
                        detail="Not installed locally. Click Download while idle to fetch from immutable HuggingFace commit, check SHA-256 + ABI 10 compatibility, and enable fixed-language selection.";
                    }
                }
                var item=new CatalogEntry(relModel,file,codes,labels,minAbi,effectiveBytes,effectiveSha,url,isBaseline,state,badge,detail,stagedPath);
                list.Add(item);
                if(minAbi<=abi){
                    foreach(var c in codes) routesByCode[c]=item;
                }
            }
            if(list.Count!=ExpectedSpeechPackCount || seenNorm.Count!=ExpectedDistinctCodeCount)
                throw new InvalidDataException($"Unexpected catalog totals: {list.Count} packs / {seenNorm.Count} codes");
            return new(abi,digest,hfRev,list.Count,seenNorm.Count,list.ToArray(),names,routesByCode);
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or KeyNotFoundException){
            error=ex.Message;
            return null;
        }
    }

    static bool WordPrefix(string text,string queryLower){
        int idx=0;
        while(idx<text.Length){
            while(idx<text.Length && !char.IsLetterOrDigit(text[idx])) idx++;
            if(idx>=text.Length) break;
            int start=idx;
            while(idx<text.Length && char.IsLetterOrDigit(text[idx])) idx++;
            if(text.AsSpan(start,idx-start).StartsWith(queryLower.AsSpan(),StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static CatalogEntry[] Filter(CatalogSnapshot snap,string? query){
        string q=(query??"").Trim();
        if(q.Length==0) return snap.Entries;
        string qLower=q.ToLowerInvariant();
        string qNorm=NormalizeCode(q);
        return snap.Entries.Where(e=>
            e.Codes.Any(c=>{
                string cn=NormalizeCode(c);
                return cn==qNorm || cn.StartsWith(qNorm,StringComparison.Ordinal);
            }) ||
            e.DisplayNames.Any(n=>n.StartsWith(qLower,StringComparison.OrdinalIgnoreCase) || WordPrefix(n,qLower)) ||
            (qLower.Length>=3 && (e.File.Contains(qLower,StringComparison.OrdinalIgnoreCase) || WordPrefix(e.Badge,qLower))) ||
            (qLower.Contains('.') || qLower.Contains('-')) && e.File.Contains(qLower,StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    static byte[] NormalizeLf(byte[] raw){
        using var ms=new MemoryStream(raw.Length);
        for(int i=0;i<raw.Length;i++){
            if(raw[i]==0x0D && i+1<raw.Length && raw[i+1]==0x0A) continue;
            ms.WriteByte(raw[i]);
        }
        return ms.ToArray();
    }
}
