using System.Windows;
using System.Windows.Controls;
using static Verba.SystemActivity;
namespace Verba;

// UI-thread owner. A timed-out COM invocation keeps its single slot until it returns.
internal sealed class MeetingWatch(Func<CancellationToken,Reading> provider) {
    Task<Reading>? flight;
    CancellationTokenSource? cancel;
    long epoch=-1, generation, started, ticket, next, last=-1, since=-1, quiet=-1, cooldown;
    bool sent;
    Reading? previous;
    internal int Accepted,Discarded;
    internal long ObservedAt=-1;
    internal Outcome Latest=Outcome.Unknown;
    internal bool Live {get;private set;}
    internal bool Unavailable {get;private set;}
    internal bool Fresh(long now,long current)=>Live && epoch==current && current>=0 && now>=last && now-last<=2500;
    void Break(){
        previous=null;Live=false;last=since=quiet=-1;
    }
    internal void Stop(){
        generation++;epoch=-1;cancel?.Cancel();Break();Unavailable=false;
    }
    internal bool Observe(long ms,Reading reading){
        Accepted++;ObservedAt=ms;Latest=reading.State;
        if(ms<last || ms-last>2500 || previous is {} old &&
            (old.Input!=reading.Input || old.Output!=reading.Output))Break();
        Unavailable=reading.State is Outcome.Unknown or Outcome.NoAccess or Outcome.ApiError or Outcome.NoEndpoint;
        if(Unavailable){Break();return false;}
        previous=reading;last=ms;
        if(reading.State==Outcome.Idle){
            if(quiet<0)quiet=ms;
            if(ms-quiet>=15000)sent=false;
        }else quiet=-1;
        Live=reading.State==Outcome.Duplex;
        if(!Live){since=-1;return false;}
        if(since<0)since=ms;
        if(sent||ms-since<8000)return false;
        sent=true;
        if(ms<cooldown)return false;
        cooldown=ms+120000;
        return true;
    }
    internal bool Tick(long now,long current,Func<long>? validEpoch=null){
        if(current!=epoch){Stop();epoch=current;next=now;}
        if(current<0)return false;
        if(last>=0 && now-last>2500)Break();
        if(flight!=null){
            if(!flight.IsCompleted){
                if(now-started>2000){cancel!.Cancel();Break();Unavailable=true;}
                return false;
            }
            bool accept=ticket==generation && now-started<=2000 && !cancel!.IsCancellationRequested;
            var result=flight.Result;
            flight=null;cancel!.Dispose();cancel=null;
            if(accept)return Observe(now,result);
            Discarded++;Break();return false;
        }
        if(now<next)return false;
        started=now;next=now+1000;ticket=generation;
        cancel=new CancellationTokenSource(2000);
        var token=cancel.Token;
        flight=Task.Run(()=>{
            try{
                token.ThrowIfCancellationRequested();
                if(Thread.CurrentThread.GetApartmentState()==ApartmentState.MTA &&
                    (validEpoch==null || validEpoch()==current))return provider(token);
            }catch{}
            return new Reading(Outcome.Unknown);
        });
        return false;
    }
}

sealed partial class Shell {
    readonly MeetingWatch watch=new(SystemActivity.Sample);
    Window? prompt;
    long promptAt;
    bool paused;
    long WatchEpoch()=>!exiting && IsEnabled && !preparing && !checking && downloading==null &&
        !SettingsOpen && trayIcon?.Visible==true && Suggest.IsChecked==true && !paused &&
        CanPark(shown,false) ? host.SuggestionEpoch : -1;
    void ClearPrompt(){
        var old=prompt;prompt=null;old?.Close();
    }
    void StopWatching(){watch.Stop();ClearPrompt();}
    internal bool PollWatch(MeetingWatch monitor,long now,long epoch){
        var watch=monitor;
        Health.Stage="WATCH_TICK";
        Health.Mode=epoch>=0?"WATCHING":exiting?"EXIT":paused?"PAUSED":Suggest.IsChecked!=true?"DISABLED":
            SettingsOpen?"SETTINGS":host.UiBlock??"NOT_READY";
        bool offer=watch.Tick(now,epoch,()=>host.SuggestionEpoch);
        Health.Outcome=watch.Accepted==0?"NONE":watch.Latest.ToString();
        Health.Polls=watch.Accepted;Health.Stale=watch.Discarded;
        Interlocked.Exchange(ref Health.LastSample,watch.ObservedAt);
        if(watch.Unavailable && epoch>=0)Health.Mode="UNAVAILABLE";
        return offer;
    }
    void UpdateWatch(){
        long now=Environment.TickCount64,epoch=WatchEpoch();
        bool offer=PollWatch(watch,now,epoch);
        if(prompt!=null && (!watch.Fresh(now,epoch)||now-promptAt>=20000))ClearPrompt();
        if(!offer || !watch.Fresh(now,WatchEpoch()))return;
        Health.Stage="CARD_CREATE";Health.Attempts++;
        var area=SystemParameters.WorkArea;
        var scope=CardScope(epoch);
        var popup=new Window{Title="Verba • Possible meeting detected",ShowActivated=false,ShowInTaskbar=false,Topmost=true,
            ResizeMode=ResizeMode.NoResize,WindowStyle=WindowStyle.None,AllowsTransparency=true,
            Width=Math.Min(434,area.Width),SizeToContent=SizeToContent.Height,
            Background=System.Windows.Media.Brushes.Transparent,FontFamily=new("Segoe UI")};
        bool Current()=>watch.Fresh(Environment.TickCount64,WatchEpoch()) && epoch==host.SuggestionEpoch &&
            Environment.TickCount64-now<20000;
        void Open(){if(Current())RestoreTray();}
        async void Direct(){
            if(!Current() || scope==null)return;
            bool ready=scope.Matches(CardScope(epoch),Environment.TickCount64-now);
            RestoreTray();
            if(ready && IsActive && Current() && scope.Matches(CardScope(epoch),Environment.TickCount64-now))
                await StartLocal(scope);
        }
        var card=new MeetingCard(Open,()=>{if(prompt==popup)ClearPrompt();},studio,Icon,scope,Direct);
        popup.Content=card;
        void Position(){
            card.Measure(new Size(popup.Width,double.PositiveInfinity));
            popup.Left=Math.Max(area.Left,area.Right-popup.Width-14);
            popup.Top=Math.Max(area.Top,area.Bottom-card.DesiredSize.Height-14);
        }
        Position();
        if(card.DesiredSize.Height>area.Height-20){
            scope=null;card=new MeetingCard(Open,()=>{if(prompt==popup)ClearPrompt();},studio,Icon);
            popup.Content=card;Position();
        }
        popup.Closed+=(_,_)=>{if(prompt==popup)prompt=null;};
        prompt=popup;promptAt=now;
        Health.Stage="CARD_SHOW";
        try{popup.Show();if(popup.IsVisible)Health.Shown++;}catch{ClearPrompt();return;}
        if(scope!=null)_=PrepareCard();
        async Task PrepareCard(){
            var selected=scope!;
            bool ok=false;
            try{
                ok=await Task.Run(()=>Fixture.RuntimeAvailable &&
                    Packs.Supports(selected.Lang,Packs.ScanState(Fixture.Root)) &&
                    host.Recheck?.Invoke(selected.Source)==true &&
                    (!selected.DefaultMic || Discovery.DefaultInput()==selected.Mic.Id));
            }catch{ok=false;}
            if(prompt!=popup || !popup.IsVisible)return;
            card.Ready(ok && Current() && selected.Matches(CardScope(epoch),Environment.TickCount64-now));
            Position();
            if(card.DesiredSize.Height>area.Height-20){card.Ready(false);Position();}
        }
    }
    QuickScope? CardScope(long epoch){
        if(epoch<0 || host.SuggestionEpoch!=epoch || !Local(shown) || checking || preparing ||
            !approve.IsEnabled || !CanPark(shown,false) || choice==null || host.Recheck==null ||
            !ReferenceEquals(choice,choices.GetValueOrDefault("system")) ||
            microphone.SelectedItem is not MicChoice mic || output.SelectedItem is not MicChoice speakers ||
            language.SelectedItem is not string lang || limit.SelectedItem is not int minutes)return null;
        var scope=new QuickScope(choice,mic,speakers,lang,minutes,epoch,!manual && saved==null);
        return scope.Clear?scope:null;
    }
}
