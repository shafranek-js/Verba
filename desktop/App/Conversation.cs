using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
namespace Verba;

internal record Turn(Guid Id,int Ms,string Ch,string Lang,string Text,bool Uncertain,bool Draft=false);

// References the already bounded ASR commits and only the latest draft per channel.
internal sealed class TurnFeed
{
    readonly List<Turn> turns=[];
    readonly Dictionary<string,Turn> drafts=[];
    readonly int[] peaks=new int[2];
    int revision;
    internal void Peak(string channel,short[] samples){
        int max=0;
        foreach(short s in samples) max=Math.Max(max,Math.Abs((int)s));
        // Single producer, UI consumes once per refresh. Never retain audio.
        int i=channel=="mic"?1:0;
        if(max>Volatile.Read(ref peaks[i])) Interlocked.Exchange(ref peaks[i],max);
    }
    internal double ReadPeak(int i)=>Math.Sqrt(Interlocked.Exchange(ref peaks[i],0)/32768d);
    internal void Put(Turn t){
        lock(turns){
            if(t.Draft) drafts[t.Ch]=t;
            else {drafts.Remove(t.Ch);turns.Add(t);}
            revision++;
        }
    }
    internal void ClearDraft(string ch){lock(turns) if(drafts.Remove(ch)) revision++;}
    internal Turn[]? Changes(ref int seen,bool live){
        lock(turns){
            if(seen==revision)return null;
            seen=revision;
            return live?turns.Concat(drafts.Values).ToArray():turns.ToArray();
        }
    }
}

public partial class StudioView:UserControl
{
    internal record Row(Turn Turn,string Name,Brush Color,string Attribution,string Hint){
        public Visibility Assignable {get;init;}=Visibility.Collapsed;
        public string Stamp=>TimeSpan.FromMilliseconds(Turn.Ms).ToString(@"hh\:mm\:ss")+"  "+Turn.Lang.ToUpperInvariant()+(Turn.Uncertain?" ?":"");
        public string Text=>Turn.Text;
        public double Alpha=>Turn.Draft?.65:1;
    }
    const double BottomTolerance=28d;
    Guid? session;
    Transcript? frozen;
    Turn[] turns=[];
    readonly ObservableCollection<Row> rows=[];
    int seen=-1;
    bool live,dark,following=true,pendingFollowScroll,programmaticScroll,suppressScrollTracking,followQueued;
    ScrollViewer? transcriptScroll;
    readonly Dictionary<Guid,string> assignments=[];
    internal DisplayNames Snapshot()=>new(session,new(names),new(assignments));
    readonly Dictionary<string,string> names=[];
    internal bool Edited=>names.Count+assignments.Count>0;
    internal bool IsDarkTheme=>dark;
    internal bool IsFollowingLatest=>following;
    internal Button JumpLatestButton=>JumpLatest;
    internal ScrollViewer? TranscriptScroll=>EnsureTranscriptScroll();
    string? editing;
    Guid? assigning;
    internal Brush BrushFor(string key)=>(Brush)Resources[key];
    internal void ArrangeDevices(){
        bool narrow=ActualWidth<680, single=Speakers.Visibility==Visibility.Collapsed;
        Grid.SetColumn(InputBox,narrow||single?0:1);
        Grid.SetRow(InputBox,narrow&&!single?1:0);
        Grid.SetColumnSpan(InputBox,narrow||single?2:1);
        Grid.SetColumnSpan(Speakers,narrow?2:1);
        InputBox.Margin=new(0,narrow&&!single?4:0,0,0);

        bool compactDock=ActualWidth<640;
        if(compactDock){
            Grid.SetColumn(LanguageSlot,0);Grid.SetRow(LanguageSlot,0);Grid.SetColumnSpan(LanguageSlot,2);
            Grid.SetColumn(Actions,2);Grid.SetRow(Actions,0);Grid.SetColumnSpan(Actions,1);
            Grid.SetColumn(WaveSlot,0);Grid.SetRow(WaveSlot,1);Grid.SetColumnSpan(WaveSlot,3);
            WaveSlot.Margin=new(0,6,0,0);
            SourceSummary.Visibility=SourceSummary.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
            DockPanel.SetDock(SourceSummary,System.Windows.Controls.Dock.Bottom);
            SourceSummary.HorizontalAlignment=HorizontalAlignment.Left;
            SourceSummary.Margin=new(0,2,0,0);
        }else{
            Grid.SetColumn(LanguageSlot,0);Grid.SetRow(LanguageSlot,0);Grid.SetColumnSpan(LanguageSlot,1);
            Grid.SetColumn(WaveSlot,1);Grid.SetRow(WaveSlot,0);Grid.SetColumnSpan(WaveSlot,1);
            Grid.SetColumn(Actions,2);Grid.SetRow(Actions,0);Grid.SetColumnSpan(Actions,1);
            WaveSlot.Margin=new(2,0,10,0);
            DockPanel.SetDock(SourceSummary,System.Windows.Controls.Dock.Right);
            SourceSummary.HorizontalAlignment=HorizontalAlignment.Right;
            SourceSummary.Margin=new(12,0,0,0);
        }
    }
    public StudioView(){
        InitializeComponent();
        Rows.ItemsSource=rows;
        Rows.Loaded+=(_,_)=>EnsureTranscriptScroll();
        Rows.PreviewKeyDown+=OnRowsKeyDown;
        JumpLatest.Click+=(_,_)=>JumpToLatest();
        foreach(int h in new[]{6,12,23,14,32,45,20,13,26,39,52,30,15,22,33,17,10,5}){
            var bar=new Border{Height=h,Width=4,CornerRadius=new(2),Margin=new(2,0,2,0),Opacity=.35+h/90d};
            bar.SetResourceReference(BackgroundProperty,"Accent");
            Wave.Children.Add(bar);
        }
        Theme.Click+=(_,_)=>Palette(!dark);
        Dismiss.Click+=(_,_)=>CloseEditor();
        Apply.Click+=(_,_)=>Save();
        Alias.IsUndoEnabled=false;
        Alias.KeyDown+=(_,e)=>{if(EditorKey(e.Key))e.Handled=true;};
        SizeChanged+=(_,_)=>{
            ArrangeDevices();
            Actions.MaxWidth=Math.Max(300,ActualWidth-82);
            Headline.FontSize=ActualWidth<680?26:34;
            Wordmark.Visibility=ActualWidth<610?Visibility.Collapsed:Visibility.Visible;
            Heading.Margin=new(0,ActualHeight<680?8:24,0,4);
        };
        Palette(false);
    }
    void Palette(bool night){
        dark=night;
        var colors=(dark?"272421 201E1C 35312E F6F0E8 C2B9AE 49433D FF847B 85BBFF 92BDF8 75D6B0 DAB3FF F4BD7D FF9DB4 71D8DB 2E2A26 665E55 8B8176 B3A89C":
            "FFFEFB FAF8F3 F0EDE7 27231F 70695F E3DED6 B93332 235C9B 315F9C 217153 8251A6 915717 A13C63 13737F EBE6DE BDB5A9 968D80 70695F").Split();
        int i=0;
        foreach(string key in "Surface Paper Well Ink Muted Line Accent Focus Blue Green Violet Amber Pink Teal ScrollTrack ScrollThumb ScrollThumbHover ScrollThumbDrag".Split()){
            var b=new SolidColorBrush((Color)ColorConverter.ConvertFromString("#"+colors[i++]));
            b.Freeze();Resources[key]=b;
        }
        Theme.Content=dark?"\uE706":"\uE708";
        Theme.ToolTip=dark?"Light theme":"Dark theme";
        Build();
    }
    static ScrollViewer? FindScrollViewer(DependencyObject root){
        if(root is ScrollViewer sv) return sv;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){
            var found=FindScrollViewer(VisualTreeHelper.GetChild(root,i));
            if(found!=null) return found;
        }
        return null;
    }
    ScrollViewer? EnsureTranscriptScroll(){
        if(transcriptScroll!=null) return transcriptScroll;
        transcriptScroll=FindScrollViewer(Rows);
        if(transcriptScroll==null){
            Rows.ApplyTemplate();
            transcriptScroll=FindScrollViewer(Rows);
        }
        if(transcriptScroll!=null){
            transcriptScroll.ScrollChanged+=OnTranscriptScrollChanged;
        }
        return transcriptScroll;
    }
    static bool IsNearBottom(ScrollViewer sv)=>sv.ScrollableHeight<=0.5 || sv.VerticalOffset>=sv.ScrollableHeight-BottomTolerance;
    void ScrollToLatestInternal(ScrollViewer sv){
        programmaticScroll=true;
        try{ sv.ScrollToEnd(); }
        finally{ programmaticScroll=false; }
    }
    void UpdateJumpLatestButton(ScrollViewer? sv){
        bool show=live && !following && rows.Count>0 && sv!=null && sv.ScrollableHeight>BottomTolerance && !IsNearBottom(sv);
        JumpLatest.Visibility=show?Visibility.Visible:Visibility.Collapsed;
    }
    void FollowLatest(){
        pendingFollowScroll=true;
        var sv=EnsureTranscriptScroll();
        if(sv!=null){
            ScrollToLatestInternal(sv);
            if(sv.ScrollableHeight>0 && sv.VerticalOffset>=sv.ScrollableHeight-0.5 && !Rows.IsArrangeValid)
                pendingFollowScroll=true;
        }
        if(!followQueued){
            followQueued=true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>{
                followQueued=false;
                if(!pendingFollowScroll || !following || !live) return;
                var s=EnsureTranscriptScroll();
                if(s!=null) ScrollToLatestInternal(s);
                pendingFollowScroll=false;
                UpdateJumpLatestButton(s);
            }));
        }
    }
    internal void JumpToLatest(){
        following=true;
        var sv=EnsureTranscriptScroll();
        if(sv!=null){
            pendingFollowScroll=true;
            ScrollToLatestInternal(sv);
            if(sv.VerticalOffset>=sv.ScrollableHeight-0.5) pendingFollowScroll=false;
        }else{
            pendingFollowScroll=false;
        }
        bool hadFocus=JumpLatest.IsKeyboardFocused;
        UpdateJumpLatestButton(sv);
        if(hadFocus) Rows.Focus();
    }
    void OnTranscriptScrollChanged(object sender,ScrollChangedEventArgs e){
        if(sender is not ScrollViewer sv || programmaticScroll || suppressScrollTracking) return;
        if(pendingFollowScroll && following && live){
            if(e.VerticalChange<0 && !IsNearBottom(sv)){
                following=false;
                pendingFollowScroll=false;
                UpdateJumpLatestButton(sv);
                return;
            }
            if(e.ExtentHeightChange!=0 && sv.VerticalOffset<sv.ScrollableHeight-0.5){
                ScrollToLatestInternal(sv);
                UpdateJumpLatestButton(sv);
                return;
            }
            if(sv.VerticalOffset>=sv.ScrollableHeight-0.5){
                pendingFollowScroll=false;
                UpdateJumpLatestButton(sv);
                return;
            }
        }
        if(e.VerticalChange==0){
            UpdateJumpLatestButton(sv);
            return;
        }
        if(e.ViewportHeightChange!=0 || e.ViewportWidthChange!=0){
            UpdateJumpLatestButton(sv);
            return;
        }
        if(e.VerticalChange<0){
            if(!IsNearBottom(sv)){
                following=false;
                pendingFollowScroll=false;
            }
        }else if(e.VerticalChange>0){
            if(IsNearBottom(sv)){
                following=true;
                pendingFollowScroll=false;
            }
        }
        UpdateJumpLatestButton(sv);
    }
    void OnRowsKeyDown(object sender,KeyEventArgs e){
        if(e.OriginalSource is TextBox || (Keyboard.Modifiers & ModifierKeys.Alt)!=0) return;
        var sv=EnsureTranscriptScroll();
        if(sv==null || sv.ScrollableHeight<=0.5) return;
        switch(e.Key){
            case Key.PageUp: sv.PageUp(); e.Handled=true; break;
            case Key.PageDown: sv.PageDown(); e.Handled=true; break;
            case Key.Home: sv.ScrollToTop(); e.Handled=true; break;
            case Key.End: sv.ScrollToEnd(); e.Handled=true; break;
            case Key.Up: sv.ScrollToVerticalOffset(Math.Max(0,sv.VerticalOffset-48)); e.Handled=true; break;
            case Key.Down: sv.ScrollToVerticalOffset(Math.Min(sv.ScrollableHeight,sv.VerticalOffset+48)); e.Handled=true; break;
        }
    }
    static bool TurnsEqual(Turn[] a,Turn[] b){
        if(a.Length!=b.Length) return false;
        for(int i=0;i<a.Length;i++) if(a[i]!=b[i]) return false;
        return true;
    }
    internal void Present(Guid? id,TurnFeed? feed,Transcript? doc,bool active){
        if(id!=session){
            session=id;names.Clear();assignments.Clear();CloseEditor();
            frozen=null;seen=-1;turns=[];live=active;following=true;pendingFollowScroll=false;
            Build();
            UpdateJumpLatestButton(EnsureTranscriptScroll());
        }
        if(doc!=null && doc!=frozen){
            bool wasLive=live;
            frozen=doc;live=false;pendingFollowScroll=false;
            turns=doc.Segments.Select(s=>new Turn(s.Id,s.StartMs,s.Channel,s.Language,s.Text,s.Uncertain)).ToArray();
            Build();
            if(!wasLive) following=false;
            UpdateJumpLatestButton(EnsureTranscriptScroll());
        }else if(doc==null && feed!=null){
            bool becameActive=!live && active;
            if(live!=active){
                seen=-1;live=active;
                if(becameActive && turns.Length==0) following=true;
            }
            if(feed.Changes(ref seen,active) is {} changes){
                var ordered=changes.OrderBy(t=>t.Ms).ToArray();
                bool contentChanged=!TurnsEqual(turns,ordered);
                turns=ordered;
                Build();
                if(active && contentChanged && following && rows.Count>0) FollowLatest();
                else UpdateJumpLatestButton(EnsureTranscriptScroll());
            }else if(becameActive || !active){
                if(!active) pendingFollowScroll=false;
                UpdateJumpLatestButton(EnsureTranscriptScroll());
            }
        }else if(live!=active){
            live=active;
            if(!active) pendingFollowScroll=false;
            UpdateJumpLatestButton(EnsureTranscriptScroll());
        }
    }
    string Group(Turn t)=>assignments.GetValueOrDefault(t.Id,t.Ch);
    string Label(string key)=>names.GetValueOrDefault(key,key=="mic"?"You":"Remote");
    void Build(){
        foreach(var k in names.Keys.Where(k=>k.StartsWith("group:")&&!assignments.ContainsValue(k)).ToArray())names.Remove(k);
        var groups=turns.Select(Group).Distinct().ToArray();
        var palette=new[]{"Violet","Amber","Pink","Teal"};
        var colors=new Dictionary<string,Brush>();
        People.Children.Clear();
        
        foreach(var key in groups){
            Brush color=BrushFor(key=="mic"?"Green":key=="remote"?"Blue":palette[(int)(uint.Parse(key.Substring(6,8),System.Globalization.NumberStyles.HexNumber)%4)]);
            colors[key]=color;
            var chip=new Button{Content="●  "+Label(key),Foreground=color,ToolTip="Rename this group",Padding=new(9,4,9,4)};
            chip.Click+=(_,_)=>Open(key,null);
            People.Children.Add(chip);
        }
        var next=turns.Select(t=>{
            var key=Group(t);
            bool manual=names.ContainsKey(key);
            string source=t.Ch=="mic"?"Mic":"Remote";
            return new Row(t,Label(key),colors[key],source+(t.Draft?" · draft":manual?" · manual":" · channel"),
                "Rename this group"){Assignable=frozen!=null && t.Ch=="remote"?Visibility.Visible:Visibility.Collapsed};
        }).ToArray();
        suppressScrollTracking=true;
        try{
            if(next.Length==0){
                if(rows.Count>0) rows.Clear();
            }else{
                int common=Math.Min(rows.Count,next.Length);
                for(int i=0;i<common;i++){
                    if(rows[i]!=next[i]) rows[i]=next[i];
                }
                for(int i=common;i<next.Length;i++) rows.Add(next[i]);
                while(rows.Count>next.Length) rows.RemoveAt(rows.Count-1);
            }
            Empty.Visibility=turns.Length==0?Visibility.Visible:Visibility.Collapsed;
            Rows.Visibility=turns.Length==0?Visibility.Collapsed:Visibility.Visible;
        }finally{
            suppressScrollTracking=false;
        }
        if(turns.Length>0) EnsureTranscriptScroll();
    }
    internal void Assign(Guid target,string key){
        if(frozen==null || !assignments.ContainsValue(key) ||
           !turns.Any(t=>t.Id==target && t.Ch=="remote"))return;
        CloseEditor();assignments[target]=key;Build();
    }
    void GroupMenu(object sender,RoutedEventArgs e){
        if(((Button)sender).Tag is not Row r || frozen==null)return;
        var menu=new ContextMenu{PlacementTarget=(Button)sender};
        var owner=session;
        void Item(string title,Action action){
            var mi=new MenuItem{Header=title};mi.Click+=(_,_)=>{if(session==owner)action();};menu.Items.Add(mi);
        }
        if(assignments.Values.Distinct().Count()<16) Item("New speaker…",()=>Open("remote",r.Turn.Id));
        int n=0;
        foreach(var k in assignments.Values.Distinct())
            Item($"{++n} · {Label(k)}",()=>{Assign(r.Turn.Id,k);});
        Item("Reset to remote",()=>{assignments.Remove(r.Turn.Id);Build();});
        menu.IsOpen=true;
    }
    void OnName(object sender,RoutedEventArgs e){
        if(((Button)sender).Tag is Row row)
            Open(Group(row.Turn),null);
    }
    internal void Open(string group,Guid? id){
        if(id.HasValue && (frozen==null || !turns.Any(t=>t.Id==id && t.Ch=="remote")))return;
        editing=group;assigning=id;
        EditHint.Text=(id!=null?"New manual group for this turn. Blank resets to remote.":"Rename this group. Blank resets.")+
            " Local names are included in approved exports.";
        Alias.Text=id==null?Label(group):"";
        Edit.Visibility=Visibility.Visible;
        FocusManager.SetFocusedElement(FocusManager.GetFocusScope(Alias),Alias);
        Alias.Focus();Alias.SelectAll();
    }
    internal bool EditorKey(Key key){
        if(editing==null)return false;
        if(key==Key.Enter)Save();
        else if(key==Key.Escape)CloseEditor();
        else return false;
        return true;
    }
    void CloseEditor(){editing=null;assigning=null;Alias.Clear();Edit.Visibility=Visibility.Collapsed;}
    void Save(){
        if(editing==null)return;
        string value=Alias.Text.Trim();
        if(value.Any(c=>char.IsControl(c)||char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format)){
            EditHint.Text="Remove control or direction characters.";return;
        }
        if(assigning is Guid id){
            if(value=="") assignments.Remove(id);
            else{
                string key="group:"+Guid.NewGuid();
                assignments[id]=key;names[key]=value;
            }
        }else if(value!=Label(editing) && value!="") names[editing]=value;
        else if(value==""){
            foreach(var pair in assignments.Where(p=>p.Value==editing).ToArray())assignments.Remove(pair.Key);
            names.Remove(editing);
        }
        foreach(var k in names.Keys.Where(k=>k.StartsWith("group:")&&!assignments.ContainsValue(k)).ToArray())names.Remove(k);
        CloseEditor();Build();
    }
}
