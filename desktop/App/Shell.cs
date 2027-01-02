using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Verba;

sealed partial class Shell:Window
{
    readonly Controller host;
    static Controller MakeController()=>new(()=>Environment.TickCount64,new()){
        Recheck=choice=>SourceProfile.Review(choice.Root.App) is {} profile &&
            Discovery.Scan(out _,profile) is {} fresh && fresh.Root==choice.Root &&
            (profile.Key!="system" || (fresh.DefaultRender==choice.DefaultRender && fresh.DefaultId==choice.DefaultId &&
             fresh.Outputs.OrderBy(x=>x.Id).SequenceEqual(choice.Outputs.OrderBy(x=>x.Id)))) &&
            fresh.Mics.OrderBy(m=>m.Id).SequenceEqual(choice.Mics.OrderBy(m=>m.Id))
    };

    readonly CheckBox consent=new(){Content="I confirm participant consent for this synthetic test.",Margin=new(0,10,0,10)};
    readonly ComboBox limit=new(){ItemsSource=new[]{0,1,5,15,30,60,90,120},SelectedIndex=0};
    readonly Button start=new(){Content="Request synthetic session",Height=36};
    readonly Button approve=new(){Content="Approve simulation",Height=36};
    readonly Button deny=new(){Content="Deny",Height=36};
    readonly Button stop=new(){Content="Stop / Cancel",Height=42,Background=Brushes.Firebrick,Foreground=Brushes.White};

    readonly TextBlock details=new(){TextWrapping=TextWrapping.Wrap};
    readonly Button fixture=new(){Content="Request WASAPI voice fixture (audible)",Height=36};
    readonly Button md=new(){Content="Request Markdown",Height=30};
    readonly Button json=new(){Content="Request JSON",Height=30};
    readonly TextBlock exportDetails=new(){TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,8)};
    readonly Button save=new(){Content="Save sensitive plaintext locally",Height=34};
    readonly Button reject=new(){Content="Decline export",Height=30};
    readonly CheckBox partial=new(){Content="I acknowledge this transcript is incomplete."};
    Result shown=new();
    internal UiHealth Health=>host.Ui;
    readonly TextBlock outputLabel=new(){Text="Choose one Windows output device (all apps)",Margin=new(0,10,0,4),Visibility=Visibility.Collapsed};
    readonly ComboBox output=new(){Height=34,Visibility=Visibility.Collapsed};
    internal ComboBox OutputSelector=>output;
    internal string ReviewNotice=>notice.Text;
    readonly ComboBox microphone=new(){Height=34};
    readonly ComboBox language=new(){ItemsSource=Packs.Names.Keys.ToArray(),SelectedIndex=0,Height=34};
    readonly TextBlock notice=new(){TextWrapping=TextWrapping.Wrap,Margin=new(4,6,4,6)};

    internal bool SettingsOpen=>studio.Preferences.Visibility==Visibility.Visible;

    bool preparing,checking,binding,manual;
    string? saved;
    readonly Button again=new(){Content="New session",Height=38};
    readonly Button repeat=new(){Content="Review selected source",Height=32};
    internal Button RepeatButton=>repeat;
    internal ComboBox Duration=>limit;
    int pilotMinutes=0;
    Func<SourceProfile,TrialChoice?> scanner=_=>null;
    internal async Task ResetView(Guid sid){
        if(preparing || checking || host.ResetBlock(sid)!=null) return;
        var prior=shown.App;
        preparing=true;
        Refresh();
        try{
            var fresh=await Task.Run(()=> {
                var found=new Dictionary<string,TrialChoice>();
                if(host.Supervised)
                    foreach(var p in new[]{SourceProfile.Chat,SourceProfile.Teams,SourceProfile.Telegram,SourceProfile.Output})
                        if(scanner(p) is {} c) found.Add(p.Key,c);
                return found;
            });
            if(!host.NewSession(sid,fresh.Values)) return;
            ClearContext();
            binding=true;
            choice=null;
            microphone.ItemsSource=null;
            apps.Items.Clear();
            choices.Clear();
            foreach(var pair in fresh){
                choices.Add(pair.Key,pair.Value);
                apps.Items.Add(SourceProfile.Review(pair.Key)!);
            }
            if(host.Supervised) SyncLanguages();
        identity.Text=fresh.Count==0?"No verified source.":"Choose a source.";
            if(fresh.ContainsKey("system"))apps.SelectedItem=SourceProfile.Output;
            else if(prior!=null && prior!="system" && fresh.ContainsKey(prior)) apps.SelectedItem=SourceProfile.Review(prior);
        }catch {identity.Text="Source check failed. Retry New session.";Page(2);}
        finally{binding=false;preparing=false;Refresh();}
    }
    internal ComboBox Applications=>apps;
    internal ComboBox LanguageSelector=>language;
    internal Grid TopPanel=>studio.Transport;
    internal StackPanel RecordingPanel=>studio.RecordingPage;
    internal Button Primary=>approve;
    internal Button Halt=>stop;
    internal bool StartEnabled=>approve.IsEnabled;
    internal bool IsPreparing=>preparing;
    readonly TextBlock identity=new(){TextWrapping=TextWrapping.Wrap};
    readonly ComboBox apps=new(){Height=34,DisplayMemberPath="Label"};
    readonly Dictionary<string,TrialChoice> choices=new();
    TrialChoice? choice;
    internal async Task Initialize(Func<SourceProfile,TrialChoice?> scan){
        IsEnabled=false;
        scanner=scan;
        var found=await Task.Run(()=>{
            Health.BootMark("PACK_SCAN"); host.PackState=Packs.ScanState(Fixture.Root); Health.BootMark("PACKS_READY");
            Health.BootMark("INPUT_PREF"); if(host.Supervised && host.Recheck!=null) saved=InputPreference.Read();
            var list=new List<(SourceProfile Profile,TrialChoice Choice)>();
            if(host.Supervised)
                foreach(var p in new[]{SourceProfile.Output,SourceProfile.Chat,SourceProfile.Teams,SourceProfile.Telegram})
                { Health.BootMark("SCAN_"+p.Key); if(scan(p) is {} c) list.Add((p,c)); }
            return list;
        });
        Dispatcher.VerifyAccess(); Health.BootMark("BIND_SOURCES");
        SyncLanguages();
        foreach(var (profile,verified) in found){
            choices.Add(profile.Key,verified);
            host.AllowOneTrial(verified);
            apps.Items.Add(profile);
        }
        identity.Text=choices.Count==0?"No verified source.":"Select a source.";
        binding=true;
        if(choices.ContainsKey("system"))apps.SelectedItem=SourceProfile.Output;
        binding=false;
        if(!host.Booting)IsEnabled=true;
        Health.BootMark("INITIAL_REFRESH"); Refresh(); Health.BootMark("SOURCES_BOUND");
    }
    internal ComboBox Input=>microphone;
    internal Shell(bool supervised,Controller? controller=null)
    {
        host=controller??MakeController();
        IsEnabled=false;
        host.Supervised=supervised;
        Title=supervised?"Verba / Supervised trial":"Verba / Synthetic only";
        if(supervised){
            identity.Text="Checking applications and audio device metadata...";
            apps.SelectionChanged+=(_,_)=>{
                consent.IsChecked=false;
                if(apps.SelectedItem is not SourceProfile profile) return;
                issue="";
                choice=choices[profile.Key];
                microphone.ItemsSource=choice.Mics;
                microphone.SelectedIndex=-1;
                output.ItemsSource=choice.Outputs;
                output.SelectedIndex=-1;
                if(profile.Key=="system"){
                    output.SelectedItem=Preferred(choice);
                    manual=false;microphone.SelectedItem=InputPreference.Pick(choice,saved);
                    identity.Text="Review both devices. No automatic switching during capture.";return;
                }
                var root=choice.Root;
                identity.Text=$"{profile.Label} | {profile.AppId} | PID {root.Pid} | {new DateTime(root.CreatedUtc,DateTimeKind.Utc):O}\n"+
                    $"{(profile.FullName==""?"Telegram FZ-LLC":profile.Publisher)} | {root.Image}\n"+
                    "Includes ALL child audio and notifications. No tab or call isolation."+
                    (profile.Key=="chatgpt"?" Includes Codex.":"");
            };
        }
        Mount(supervised);

        again.Click+=async (_,_)=>{
            if(shown.SessionId is not Guid sid) return;
            if((studio.Edited || shown.ExportAvailable && host.SavedPath==null) &&
                MessageBox.Show(this,"Discard the current result, display names and diagnostics? Choose No to go back. Exports keep channel labels.",
                    "New session",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)!=MessageBoxResult.Yes) return;
            await ResetView(sid);
        };
        if(supervised){
            limit.ItemsSource=new[]{0,1,5};
            limit.SelectedItem=pilotMinutes;

            output.SelectionChanged+=(_,_)=>{if(!binding){DisarmAutoStart("Audio output changed. Review and re-arm if desired.");if(!preparing && (Local(shown)||shown.App=="system"))Refresh();}};

            apps.SelectionChanged+=(_,e)=>{if(!binding)DisarmAutoStart("Audio source changed. Review and re-arm if desired.");if(Equals(apps.SelectedItem,SourceProfile.Output)){if(!binding)Refresh();}else Prepare(apps,e);};
            repeat.Click+=Prepare;
            async void Prepare(object sender,RoutedEventArgs e){
                if(binding || checking || preparing || apps.SelectedItem is not SourceProfile p) return;
                preparing=true;
                apps.IsEnabled=false;
                language.IsEnabled=false;
                var lang=(string)language.SelectedItem;
                var result=await Task.Run(()=>host.Execute(new("start",Guid.NewGuid(),p.Key,lang)));
                preparing=false;
                if(!result.Ok){
                    apps.SelectedIndex=-1;
                    Page(2);
                    identity.Text="Source unavailable: "+result.Error;
                }
                Refresh();
            }
        }
        microphone.SelectionChanged+=(_,_)=>{
            if(!binding && microphone.SelectedItem is MicChoice){manual=true;DisarmAutoStart("Microphone changed. Review and re-arm if desired.");Refresh();}
            consent.IsChecked=false;
        };
        limit.SelectionChanged+=(_,_)=>{if(supervised && !binding && limit.SelectedItem is int n && n is 0 or 1 or 5) pilotMinutes=n;consent.IsChecked=false;if(!binding){DisarmAutoStart("Duration limit changed. Review and re-arm if desired.");Refresh();}};

        void Request(string format){
            if(shown.ExportSessionId is Guid id) host.Execute(new("export",id,ExportId:Guid.NewGuid(),Format:format));
            Refresh();
        }
        md.Click+=(_,_)=>Request("md");
        json.Click+=(_,_)=>Request("json");
        save.Click+=(_,_)=>{if(shown.Export is {} e) host.ReviewExport(e,true,partial.IsChecked==true,studio.Snapshot()); Refresh();};
        reject.Click+=(_,_)=>{if(shown.Export is {} e) host.ReviewExport(e,false,false); Refresh();};
        fixture.Click+=(_,_)=>{host.Execute(new("start",Guid.NewGuid(),"fixture")); Refresh();};
        start.Click+=(_,_)=>{host.Execute(new("start",Guid.NewGuid())); Refresh();};
        approve.Click+=async (_,_)=>{if(arm.IsActive)DisarmAutoStart("Manual Start pressed.");await StartLocal(null);};
        deny.Click+=(_,_)=>{if(shown.RequestId is Guid id) host.Review(id,false,0); Refresh();};
        stop.Click+=(_,_)=>{if(shown.SessionId is Guid id) host.Execute(new("stop",id)); Refresh();};
        StateChanged+=(_,_)=>{if(WindowState==WindowState.Minimized){if(arm.IsPendingStart)DisarmAutoStart("Window minimized during start.");host.Interrupt("MINIMIZED");}};
        TraySettings();Closing+=CloseOrPark;
        Refresh();
    }
    async Task StartLocal(QuickScope? quick,CancellationToken armCancel=default){
            if(armCancel.IsCancellationRequested || checking || !IsVisible || !IsActive || WindowState==WindowState.Minimized || !approve.IsEnabled)return;
            if(quick!=null && quick!=CardScope(quick.Epoch))return;
            bool isArmedStart=armCancel.CanBeCanceled;
            if(Local(shown)){
                var rid=Guid.NewGuid();
                localRequest=rid;
                if(isArmedStart) armedPendingRequest=rid;
                var lang=(string)language.SelectedItem;
                checking=true;Refresh();
                var result=await Task.Run(()=>host.Execute(new("start",rid,"system",lang)));
                checking=false;Refresh();localRequest=null;
                if(armCancel.IsCancellationRequested){
                    CancelArmedPendingRequest();
                    Refresh();return;
                }
                if(!result.Ok || shown.RequestId!=rid){
                    if(isArmedStart) CancelArmedPendingRequest();
                    issue="Source or model changed. Recheck devices or select another source.";
                    Refresh();return;
                }
            }
            if(armCancel.IsCancellationRequested || checking || shown.State!="AWAITING_APPROVAL" || shown.RequestId is not Guid id ||
               !IsVisible || !IsActive || WindowState==WindowState.Minimized){
                if(isArmedStart) CancelArmedPendingRequest();
                return;
            }
            int minutes=(int)limit.SelectedItem;
            bool SameScope()=>quick==null || (shown.App=="system" && quick.Lang==shown.Language &&
                quick.Minutes==minutes && Equals(limit.SelectedItem,minutes) && ReferenceEquals(choice,quick.Source) &&
                Equals(microphone.SelectedItem,quick.Mic) && Equals(output.SelectedItem,quick.Output) &&
                Equals(language.SelectedItem,quick.Lang) && !SettingsOpen);
            if(!SameScope()){
                if(isArmedStart) CancelArmedPendingRequest();
                return;
            }
            if(!shown.Trial){
                if(consent.IsChecked==true) host.Review(id,true,minutes);
            }else if(choice is {} c && c.Root.App==shown.App && microphone.SelectedItem is MicChoice mic){
                var selectedOutput=shown.App=="system"?output.SelectedItem as MicChoice:null;
                if(!c.Allows(mic,selectedOutput)){if(isArmedStart) CancelArmedPendingRequest();return;}
                checking=true;
                bool fromDefault=!manual && saved==null;
                Refresh();
                var requested=shown.Language??"auto";
                bool valid=await Task.Run(()=>Packs.Supports(requested,Packs.ScanState(Fixture.Root)) && host.Recheck?.Invoke(c)==true &&
                    (!fromDefault || Discovery.DefaultInput()==mic.Id));
                checking=false;
                if(armCancel.IsCancellationRequested){
                    CancelArmedPendingRequest();
                    Refresh();return;
                }
                if(!valid){
                    if(isArmedStart) CancelArmedPendingRequest();
                    if(shown.RequestId==id){
                        microphone.SelectedIndex=-1;
                        Page(2);
                        identity.Text="Input or source changed. Deny and choose New session to rescan.";
                    }
                }else if(IsVisible && IsActive && WindowState!=WindowState.Minimized &&
                    SameScope() && shown.RequestId==id && Equals(microphone.SelectedItem,mic) &&
                    (shown.App!="system" || Equals(output.SelectedItem,selectedOutput)) &&
                    (!isArmedStart || arm.IsVerifying)){
                    bool approved=host.ApproveTrial(id,mic,minutes,selectedOutput,CurrentContext(),quick?.Epoch);
                    if(!approved && isArmedStart) CancelArmedPendingRequest();
                    if(approved && manual){
                        saved=InputPreference.Key(mic);
                        await Task.Run(()=>InputPreference.Remember(mic));
                    }
                }else if(isArmedStart){
                    CancelArmedPendingRequest();
                }
            }
            Refresh();
        }
    internal void Refresh()
    {

        Dispatcher.VerifyAccess();
        Health.Stage="STATUS";
        var r=host.Status();
        if(trayHidden && CanPark(r,false)){
            shown=r;
            Health.Stage="PARKED_TRAY";
            TrayRefresh(r);
            Health.Complete(true);
            return;
        }
        Health.Stage="CONTROLS";
        bool pending=r.State=="AWAITING_APPROVAL";
        bool active=r.State is "RECORDING" or "STARTING";
        if(shown.RequestId!=r.RequestId || !pending) consent.IsChecked=false;
        if(IsVisible && pending && shown.RequestId!=r.RequestId) { WindowState=WindowState.Normal; Activate(); }
        if(r.RequestId!=shown.RequestId && !Local(r) && (localRequest==null || r.RequestId!=localRequest)){
            binding=true;
            if(r.Trial) apps.SelectedItem=SourceProfile.Review(r.App!);
            if(r.Trial && r.Language is string reqLang && language.Items.Contains(reqLang))
                language.SelectedItem=reqLang;
            output.SelectedItem=r.Trial && r.App=="system" && choice!=null?Preferred(choice):null;
            manual=false;
            microphone.SelectedItem=r.Trial && choice!=null?InputPreference.Pick(choice,saved):null;
            issue="";
            limit.ItemsSource=host.Supervised?new[]{0,1,5}:new[]{0,1,5,15,30,60,90,120};
            limit.SelectedItem=host.Supervised?pilotMinutes:0;
            binding=false;
        }
        if(!pending && shown.State=="AWAITING_APPROVAL" && r.State=="FAILED"){
            apps.SelectedIndex=-1;
            choice=null;
        }
        bool system=r.Trial && r.App=="system";
        outputLabel.Visibility=output.Visibility=system && (pending || active || r.CaptureActive)?Visibility.Visible:Visibility.Collapsed;
        output.IsEnabled=system && pending && !checking;
        notice.Text=system || Local(r)
            ?"By pressing Start I confirm participant consent and permission to capture ALL audio on the selected output (including notifications, other apps and other Windows sessions) and the displayed microphone."
            :"By pressing Start I confirm participant consent and permission to capture the entire selected app tree, including notifications, and the displayed microphone.";
        notice.Visibility=(Local(r) || (pending || active || r.CaptureActive) && r.Trial)?Visibility.Visible:Visibility.Collapsed;
        consent.Visibility=pending && !r.Trial?Visibility.Visible:Visibility.Collapsed;
        approve.Visibility=deny.Visibility=pending?Visibility.Visible:Visibility.Collapsed;
        stop.Visibility=active || r.CaptureActive?Visibility.Visible:Visibility.Collapsed;
        microphone.IsEnabled=pending && r.Trial && !checking;
        bool terminal=r.State is "COMPLETED" or "PARTIAL" or "FAILED";
        var block=terminal && r.SessionId is Guid sid?host.ResetBlock(sid):null;
        again.Visibility=terminal?Visibility.Visible:Visibility.Collapsed;
        again.IsEnabled=!checking && !preparing && block==null;
        again.Content=preparing?"Checking sources…":block??"New session";
        apps.IsEnabled=(!terminal || r.State=="FAILED" && block==null) && !preparing && !checking && !pending && !active && r.State!="STOPPING" &&
            r.Export?.State!="AWAITING_EXPORT_APPROVAL" && !(r.Trial && host.Candidate==null);
        language.IsEnabled=apps.IsEnabled;
        repeat.Visibility=apps.IsEnabled && apps.SelectedItem!=null?Visibility.Visible:Visibility.Collapsed;
        string clockNote=r.Metrics?.Any(t=>!t.DeviceClockAvailable || t.TimingUncertain)==true
            ? "\nDevice clock unavailable on remote (QPC/sample mode; timing uncertain)." : "";
        details.Text=(r.Trial && (pending || active || r.CaptureActive)?
            (active?"Call end is not detected.":"") :
            pending || active ? (r.FixtureMode?"Audible synthetic test. No microphone.":"Silent simulation.") : "")+clockNote;

        approve.Content=r.Trial?(checking?"Checking…":"Start"):r.FixtureMode?"Approve local synthetic process recording":"Approve simulation";
        bool waiting=r.Export?.State=="AWAITING_EXPORT_APPROVAL";
        if(r.Export!=shown.Export){
            partial.IsChecked=false;
            if(waiting){WindowState=WindowState.Normal;Activate();}
        }
        if(r.Export!=shown.Export) {save.ReleaseMouseCapture(); reject.ReleaseMouseCapture();}
        md.IsEnabled=json.IsEnabled=r.ExportAvailable && !waiting;
        md.Visibility=json.Visibility=r.ExportAvailable?Visibility.Visible:Visibility.Collapsed;
        partial.Visibility=waiting && r.Export!.Partial?Visibility.Visible:Visibility.Collapsed;
        save.Visibility=reject.Visibility=waiting?Visibility.Visible:Visibility.Collapsed;
        save.IsEnabled=waiting && (!r.Export!.Partial || partial.IsChecked==true);
        exportDetails.Text=r.Export is {} e ?
            $"{e.State} / {e.Format} / session {e.SessionId}\nRequest {e.RequestId}\n{host.SavedPath??PrivateFiles.Root}\nSensitive plaintext. No sharing." :
            r.ExportAvailable?$"Final transcript {r.ExportSessionId}":"";
        if(SettingsOpen && (shown.State!=r.State || waiting && shown.Export!=r.Export))Page(-1);
        shown=r;
        Topmost=active || pending || waiting || r.CaptureActive;

        consent.IsEnabled=deny.IsEnabled=pending;
        limit.IsEnabled=!checking && (pending || host.Supervised && apps.IsEnabled);
        approve.IsEnabled=pending && !checking && (r.Trial ? choice?.Root.App==r.App && microphone.SelectedItem is MicChoice && (!system || output.SelectedItem is MicChoice) : consent.IsChecked==true);
        start.IsEnabled=(!terminal || r.State=="FAILED" && block==null) && !preparing && !waiting && !pending && !active && r.State!="STOPPING";
        fixture.IsEnabled=start.IsEnabled && Fixture.Available;
        stop.IsEnabled=pending || active;
        Health.Stage="PAINT";
        Paint(r,active,pending,terminal,waiting);
        PaintArmUi();
        Health.Stage="WINDOW_TRAY";
        TrayRefresh(r);
        if(host.UiBlock=="UI_HEARTBEAT_TIMEOUT"){
            approve.IsEnabled=false;
            studio.Outcome.Text="Interface stopped responding. Exit and reopen Verba before starting.";
            studio.Outcome.Visibility=Visibility.Visible;
        }
        Health.Complete(false);
    }
    // This callback is posted to the real dispatcher. A queued pulse is never
    // evidence of responsiveness. Recheck age in case a normal tick won the race.
    internal TrayPump CreateHealthPump()=>new(Dispatcher,()=>{
        if(exiting || !Health.Due)return;
        host.Watch(false,Health.Age);
        bool fallback=!trayHidden;
        Refresh();
        if(fallback)Health.FallbackTicks++;
    });

    internal void CheckHealth(TrayPump pump,bool serverEnded){
        host.Watch(serverEnded,Health.Age);
        if(Health.Due)pump.Request();
        Health.PendingPulse=pump.Waiting;
    }

    internal void CompleteStartup(){
        Dispatcher.VerifyAccess();
        if(!host.Booting)return;
        Health.BootMark("PRE_READY_REFRESH"); Refresh(); // disabled UI, first full dispatcher pass after initialization
        if(!host.FinishBoot())return;
        Title=host.Supervised?"Verba / Supervised trial":"Verba / Synthetic only";
        IsEnabled=true; SyncLanguages();
        Refresh(); Health.BootMark("READY");
    }

    public static int Run(bool supervised=false,bool startInTray=false)
    {
        long origin=Environment.TickCount64;
        using var pipe=Pipe.Listen();
        using var cancel=new CancellationTokenSource();
        Controller? ready=null;
        var server=Task.Run(()=>Pipe.Serve(pipe,()=>Volatile.Read(ref ready),cancel.Token));
        var h=MakeController();
        h.BeginBoot(origin);
        Volatile.Write(ref ready,h);
        using var deadline=new System.Threading.Timer(_=>h.FailBoot("UI_STARTUP_TIMEOUT"),null,(int)Math.Clamp(45000-(Environment.TickCount64-origin),0,45000),Timeout.Infinite);
        var app=new Application();
        var window=new Shell(supervised,h);
        window.Title="Verba - Starting..."; h.Ui.BootMark("WINDOW_CREATED");
        bool reported=false;
        void ReportFailure(){
            if(reported || window.exiting || h.Booting || h.UiBlock is not ("UI_STARTUP_TIMEOUT" or "UI_STARTUP_FAILED" or "IPC_SERVER_STOPPED"))return;
            reported=true;
            window.Title="Verba - Startup failed";
            window.IsEnabled=false;
            MessageBox.Show(window,"Verba could not initialize ("+h.UiBlock+"). Recording is disabled. Close and reopen Verba.\n\nStartup stages: "+h.Ui.BootSummary,"Verba",MessageBoxButton.OK,MessageBoxImage.Error);
        }
        bool initializing=false;
        window.ContentRendered+=async (_,_)=>{
            if(initializing) return;
            initializing=true;
            try{
                if(h.Booting)await window.Initialize(p=>Discovery.Scan(out _,p));
                h.Ui.BootMark("TRAY_PREFS"); var preferences=supervised && h.Booting ? await Task.Run(TrayChoice.LoadLocal) : default;
                h.Ui.BootMark("TRAY_DEFERRED"); // native tray initialization is optional and never blocks READY
                h.Ui.BootMark("DISPATCHER_PASS"); await Dispatcher.Yield(DispatcherPriority.Background);
                if(!window.IsLoaded || cancel.IsCancellationRequested)return;
                if(server.IsCompleted)h.FailBoot("IPC_SERVER_STOPPED");
                if(h.Booting){
                    window.CompleteStartup();
                    h.Ui.BootMark("RESTORE_TRAY"); window.RestoreTrayChoices(preferences,startInTray);
                    h.Ui.BootMark("STARTUP_DONE");
                }
            }catch{h.FailBoot("UI_STARTUP_FAILED");}
            ReportFailure();
        };
        var healthPump=window.CreateHealthPump();
        using var watchdog=new System.Threading.Timer(_=>{
            if(h.Booting){h.Watch(server.IsCompleted,0);return;}
            window.CheckHealth(healthPump,server.IsCompleted);
            h.Status();
        },null,100,100);
        var timer=new DispatcherTimer(DispatcherPriority.Normal){Interval=TimeSpan.FromMilliseconds(150)};
        timer.Tick+=(_,_)=>{
            if(h.Booting || window.exiting)return;
            ReportFailure();
            if(reported || window.trayHidden || healthPump.Waiting)return;
            h.Watch(false,h.Ui.Age);
            window.Refresh();
        };
        timer.Start();
        SystemEvents.SessionSwitch+=(_,e)=>{
            if(e.Reason==SessionSwitchReason.SessionUnlock) h.Unlock();
            else if(e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
                or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
                {h.Interrupt("SESSION_LOCKED",true);window.Dispatcher.InvokeAsync(()=>{window.DisarmAutoStart("Session locked or disconnected.");window.StopWatching();});}
        };
        SystemEvents.PowerModeChanged+=(_,e)=>{
            if(e.Mode==PowerModes.Suspend){h.Interrupt("SUSPEND",true);window.Dispatcher.InvokeAsync(()=>{window.DisarmAutoStart("System suspended.");window.StopWatching();});}
            if(e.Mode==PowerModes.Resume) h.Unlock();
        };
        try {return app.Run(window);}
        finally {
            Volatile.Write(ref ready,null);
            h.Interrupt("QUIT",true);
            cancel.Cancel();
            window.trayWrite.Wait(1500);
            Task.WhenAny(server,Task.Delay(1500)).GetAwaiter().GetResult();
        }
    }
}

