using System.Collections.Immutable;
namespace Verba;

internal record BoundaryCount(string Channel,int HardCount,int HardOmitted,int JumpCount,int JumpOmitted,
    int ReanchorCount,int ReanchorOmitted);

// Single native producer. Read after producer shutdown only. Independent of Node detail truncation.
internal sealed class BoundaryLedger
{
    readonly Dictionary<string,(int[] totals,List<Gap> rows)> channels=new();
    internal bool Any=>channels.Count!=0;
    internal void Add(SelectedWasapi.StreamItem item){
        var gap=item switch {
            SelectedWasapi.GapNotice g=>new Gap(g.StartMs,g.EndMs,"DEVICE_GAP",g.Channel,g.EndMs-g.StartMs,true,"verified_device_gap"),
            SelectedWasapi.UncertainNotice u=>new Gap(u.StartMs,u.EndMs,u.Reason,u.Channel,u.EndMs-u.StartMs,false,u.Kind),
            _=>throw new ArgumentException()
        };
        if(!channels.TryGetValue(item.Channel,out var entry))
            channels.Add(item.Channel,entry=(new int[3],new List<Gap>()));
        int kind=gap.Verified?0:gap.Kind=="qpc_epoch_reanchor"?2:1;
        if(++entry.totals[kind]<=(kind==2?64:32)) entry.rows.Add(gap);
    }
    internal List<Gap> Rows()=>channels.Values.SelectMany(c=>c.rows).ToList();
    internal ImmutableArray<BoundaryCount> Counts()=>channels.Select(pair=>{
        var n=pair.Value.totals;
        return new BoundaryCount(pair.Key,n[0],Math.Max(0,n[0]-32),n[1],Math.Max(0,n[1]-32),n[2],Math.Max(0,n[2]-64));
    }).ToImmutableArray();
}