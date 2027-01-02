using System.Globalization;
using System.Text;

namespace Verba;

// Volatile session-local contextual biasing hints.
// Never persisted to disk, never exported, never logged, never passed via CLI/env.
internal sealed record SanitizedContext(
    string Title,
    string[] Terms,
    string JoinedTerms,
    int DroppedDuplicates,
    int DroppedItems,
    bool WasClipped)
{
    internal bool IsEmpty=>Title.Length==0 && Terms.Length==0;
    internal string SummaryBadge(){
        if(IsEmpty) return "";
        if(Title.Length>0 && Terms.Length>0)
            return $"Topic + {Terms.Length} {(Terms.Length==1?"term":"terms")}";
        if(Title.Length>0) return "Topic set";
        return $"{Terms.Length} {(Terms.Length==1?"term":"terms")}";
    }
}

internal static class ContextBias
{
    internal const int MaxTitleChars=120;
    internal const int MaxTitleUtf8Bytes=256;
    internal const int MaxTermsCount=64;
    internal const int MaxTermChars=64;
    internal const int MaxTermsChars=1024;
    internal const int MaxTermsUtf8Bytes=2048;

    static string CleanSegment(string raw,int maxChars,int maxUtf8Bytes,out bool clipped){
        clipped=false;
        if(string.IsNullOrWhiteSpace(raw)) return "";
        string norm=raw.Normalize(NormalizationForm.FormC);
        var sb=new StringBuilder(Math.Min(norm.Length,maxChars));
        bool prevSpace=true;
        foreach(char c in norm){
            if(c=='\0') continue;
            if(char.IsWhiteSpace(c)){
                if(!prevSpace){ sb.Append(' '); prevSpace=true; }
                continue;
            }
            if(char.IsControl(c) || char.GetUnicodeCategory(c)==UnicodeCategory.Format) continue;
            sb.Append(c);
            prevSpace=false;
        }
        string s=sb.ToString().Trim();
        if(s.Length>maxChars){
            s=s[..maxChars].TrimEnd();
            clipped=true;
        }
        while(s.Length>0 && Encoding.UTF8.GetByteCount(s)>maxUtf8Bytes){
            int len=s.Length-1;
            if(len>0 && char.IsHighSurrogate(s[len-1])) len--;
            s=s[..len].TrimEnd();
            clipped=true;
        }
        return s;
    }

    internal static SanitizedContext Normalize(string? rawTitle,string? rawTerms){
        string title=CleanSegment(rawTitle??"",MaxTitleChars,MaxTitleUtf8Bytes,out bool titleClipped);
        bool clipped=titleClipped;
        int dupes=0,dropped=0;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var terms=new List<string>();
        var joined=new StringBuilder();

        if(!string.IsNullOrWhiteSpace(rawTerms)){
            var parts=rawTerms.Split([',',';','\r','\n'],StringSplitOptions.RemoveEmptyEntries);
            foreach(var part in parts){
                string item=CleanSegment(part,MaxTermChars,MaxTermChars*4,out bool itemClipped);
                if(item.Length==0) continue;
                if(itemClipped) clipped=true;
                if(!seen.Add(item)){ dupes++; continue; }
                if(terms.Count>=MaxTermsCount){ dropped++; clipped=true; continue; }
                string sep=joined.Length>0?", ":"";
                string candidate=joined.ToString()+sep+item;
                if(candidate.Length>MaxTermsChars || Encoding.UTF8.GetByteCount(candidate)>MaxTermsUtf8Bytes){
                    dropped++; clipped=true; continue;
                }
                if(sep.Length>0) joined.Append(sep);
                joined.Append(item);
                terms.Add(item);
            }
        }
        return new(title,terms.ToArray(),joined.ToString(),dupes,dropped,clipped);
    }
}
