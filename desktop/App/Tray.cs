using System.Windows;
using System.Windows.Controls;
using Forms=System.Windows.Forms;
namespace Verba;

internal enum NativeMeeting { None, Teams, Telegram }
internal readonly record struct ActivityPair(NativeMeeting Capture,NativeMeeting Render,bool Ambiguous=false);
internal sealed class SuggestionGate {
    NativeMeeting candidate;
    readonly MeetingEpisode episode=new();
    internal bool Sample(long ms,ActivityPair pair,bool idle,bool enabled,bool unlocked){
        if(!enabled||!idle||!unlocked||pair.Ambiguous||
            pair.Capture!=0 && pair.Render!=0 && pair.Capture!=pair.Render){
            candidate=0;episode.Interrupt();return false;
        }
        bool duplex=pair.Capture!=0 && pair.Capture==pair.Render;
        if(duplex && candidate!=0 && candidate!=pair.Capture)episode.Interrupt();
        candidate=duplex?pair.Capture:0;
        return episode.Sample(ms,duplex);
    }
}

sealed partial class Shell {
    internal readonly CheckBox KeepTray=new(){Content="Keep in tray when closing an idle window",Margin=new(0,12,0,6)};
    internal readonly CheckBox Suggest=new(){Content="Suggest transcription during meetings",IsEnabled=false};
    internal readonly CheckBox StartAtLogon=new(){Content="Start with Windows (in tray)",Margin=new(0,8,0,4)};
    internal readonly Button StartupRepairButton=new(){Content="Repair shortcut",Height=28,Padding=new(9,2,9,2),Margin=new(0,4,6,0),Visibility=Visibility.Collapsed};
    internal readonly Button StartupRemoveButton=new(){Content="Remove shortcut",Height=28,Padding=new(9,2,9,2),Margin=new(0,4,0,0),Visibility=Visibility.Collapsed};
    readonly TextBlock startupStatusText=new(){TextWrapping=TextWrapping.Wrap,FontSize=12,Margin=new(0,2,0,4),Visibility=Visibility.Collapsed};
    internal string? StartupDirOverride;
    internal string? StartupExeOverride;
    internal string StartupStatusMessage=>startupStatusText.Text;
    string EffectiveStartupDir=>StartupDirOverride??StartupLink.DefaultStartupDir;
    string? EffectiveStartupExe=>StartupExeOverride??StartupLink.CurrentPortableExe();

    internal static bool ShouldStartParked(bool startInTray,bool supervised,bool booting,string? uiBlock,
        bool isEnabled,bool exiting,TrayChoice preferences,bool trayIconVisible,bool canPark)=>
        startInTray && supervised && !booting && uiBlock==null && isEnabled && !exiting &&
        preferences.Keep && trayIconVisible && canPark;

    internal bool TryStartInTray(TrayChoice preferences){
        bool ok=ShouldStartParked(true,host.Supervised,host.Booting,host.UiBlock,IsEnabled,exiting,
            preferences,trayIcon?.Visible==true && KeepTray.IsChecked==true,
            CanPark(host.Status(),checking||preparing||downloading!=null));
        if(!ok)return false;
        if(SettingsOpen)Page(-1);
        trayHidden=true;
        Hide();
        Refresh();
        return true;
    }

    internal void RefreshStartupUi(string? explicitError=null){
        var info=StartupLink.Inspect(EffectiveStartupDir,EffectiveStartupExe);
        StartAtLogon.IsChecked=info.Status==StartupStatus.Enabled;
        StartAtLogon.IsEnabled=host.Supervised && info.Status is StartupStatus.Off or StartupStatus.Enabled;
        bool stale=info.Status==StartupStatus.Stale;
        StartupRepairButton.Visibility=stale && StartupLink.IsEligibleExe(EffectiveStartupExe)?Visibility.Visible:Visibility.Collapsed;
        StartupRemoveButton.Visibility=stale?Visibility.Visible:Visibility.Collapsed;
        string note=explicitError??info.Detail??"";
        if(string.IsNullOrEmpty(note) && info.Status==StartupStatus.Enabled && KeepTray.IsChecked!=true)
            note="Keep in tray is off: Verba will open visibly at logon until Keep in tray is enabled.";
        startupStatusText.Text=note;
        startupStatusText.Visibility=string.IsNullOrEmpty(note)?Visibility.Collapsed:Visibility.Visible;
    }
    Forms.NotifyIcon? trayIcon;
    Forms.ContextMenuStrip? trayMenu;
    System.Drawing.Icon? trayImage;
    bool trayHidden {get=>Health.Parked;set=>Health.Parked=value;}
    bool exiting;
    internal static bool CanPark(Result r,bool busy)=>!busy && r.State=="IDLE" && !r.CaptureActive &&
        r.SessionId==null && !r.ExportAvailable && r.Export==null;
    Task<bool> trayWrite=Task.FromResult(true);
    void RestoreTrayChoices(TrayChoice value){
        if(exiting || !host.Supervised || host.UiBlock!=null || !IsEnabled ||
           trayIcon==null || !KeepTray.IsEnabled || !value.Keep)return;
        KeepTray.IsChecked=true;
        if(trayIcon?.Visible==true && KeepTray.IsChecked==true && Suggest.IsEnabled)
            Suggest.IsChecked=value.Suggest;
    }
    void TraySettings(){
        RecordingPanel.Children.Add(KeepTray);RecordingPanel.Children.Add(Suggest);
        var hint=new TextBlock{Text="Both choices are remembered on this PC. Turning off Keep in tray also turns off suggestions. Pause lasts until exit. Suggestions check default input and output activity, without recording. Unrelated apps can trigger a suggestion. Muted calls may be missed.",TextWrapping=TextWrapping.Wrap,Margin=new(0,5,0,8)};
        RecordingPanel.Children.Add(hint);
        var warning=new TextBlock{TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed};
        RecordingPanel.Children.Add(warning);
        async void SaveClick(object sender,RoutedEventArgs e){
            if(!host.Supervised || host.Booting || exiting)return;
            var choice=TrayChoice.From(KeepTray.IsChecked==true,Suggest.IsChecked==true);
            var prior=trayWrite;
            var job=trayWrite=Task.Run(async ()=>{await prior;return choice.SaveLocal();});
            bool saved=await job;
            if(job!=trayWrite || exiting)return;
            warning.Text=saved?"":"Could not save tray choices. Previous settings may return on restart.";
            warning.Visibility=saved?Visibility.Collapsed:Visibility.Visible;
        }
        // Click follows Checked/Unchecked. Restoration and teardown never persist.
        KeepTray.Click+=SaveClick;
        Suggest.Click+=SaveClick;
        Suggest.Checked+=(_,_)=>{if(trayMenu!=null)trayMenu.Items[1].Enabled=true;};
        Suggest.Unchecked+=(_,_)=>{
            StopWatching();paused=false;
            if(trayMenu!=null){trayMenu.Items[1].Enabled=false;trayMenu.Items[1].Text="Pause suggestions";}
        };
        KeepTray.Checked+=(_,_)=>{
            try {
                BuildTray();
                trayIcon.Visible=true;Suggest.IsEnabled=host.Supervised;
            }catch{KeepTray.IsChecked=false;hint.Text="Tray unavailable. The window will stay in normal mode.";}
        };
        KeepTray.Unchecked+=(_,_)=>{DisposeTray();RefreshStartupUi();};
        KeepTray.Checked+=(_,_)=>RefreshStartupUi();
        if(host.Supervised){
            RecordingPanel.Children.Add(StartAtLogon);
            var startupHint=new TextBlock{Text="Adds or removes Verba.lnk in your per-user Startup folder only (no registry, task, or service). Starts in tray only after ready when Keep in tray is enabled; otherwise opens visibly. Never records or arms automatically.",TextWrapping=TextWrapping.Wrap,FontSize=12,Margin=new(0,0,0,4)};
            startupHint.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
            RecordingPanel.Children.Add(startupHint);
            startupStatusText.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
            RecordingPanel.Children.Add(startupStatusText);
            var startupBtns=new WrapPanel();
            startupBtns.Children.Add(StartupRepairButton);
            startupBtns.Children.Add(StartupRemoveButton);
            RecordingPanel.Children.Add(startupBtns);
            StartAtLogon.Click+=(_,_)=>{
                if(!host.Supervised || host.Booting || exiting)return;
                bool want=StartAtLogon.IsChecked==true;
                bool ok=want
                    ? StartupLink.Enable(EffectiveStartupDir,EffectiveStartupExe,out var err)
                    : StartupLink.Disable(EffectiveStartupDir,EffectiveStartupExe,out err);
                RefreshStartupUi(ok?null:err);
            };
            StartupRepairButton.Click+=(_,_)=>{
                if(!host.Supervised || host.Booting || exiting)return;
                bool ok=StartupLink.Enable(EffectiveStartupDir,EffectiveStartupExe,out var err);
                RefreshStartupUi(ok?null:err);
            };
            StartupRemoveButton.Click+=(_,_)=>{
                if(!host.Supervised || host.Booting || exiting)return;
                bool ok=StartupLink.Disable(EffectiveStartupDir,EffectiveStartupExe,out var err);
                RefreshStartupUi(ok?null:err);
            };
            RefreshStartupUi();
        }
        Closed+=(_,_)=>DisposeTray();
    }
    // Construct WinForms resources before READY. Never publish an icon or
    // poll metadata until the owner opts in.
    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(trayIcon))]
    void BuildTray(){
        if(trayIcon!=null)return;
        using var stream=typeof(Shell).Assembly.GetManifestResourceStream("Verba.Brand.ico")!;
        using var original=new System.Drawing.Icon(stream,32,32);
        trayImage=(System.Drawing.Icon)original.Clone();
        trayMenu=new();
        trayMenu.Items.Add("Open Verba",null,(_,_)=>RestoreTray());
        trayMenu.Items.Add("Pause suggestions",null,(_,_)=>{
            paused=!paused;StopWatching();
            trayMenu.Items[1].Text=paused?"Resume suggestions":"Pause suggestions";
        }).Enabled=false;
        trayMenu.Items.Add("Exit",null,(_,_)=>{
            if(!CanPark(host.Status(),preparing||checking||downloading!=null)){RestoreTray();return;}
            exiting=true;Close();
        });
        trayIcon=new(){Icon=trayImage,ContextMenuStrip=trayMenu,Text="Verba - Idle"};
        trayIcon.DoubleClick+=(_,_)=>RestoreTray();
    }
    void PrimeTray(){
        try{BuildTray();}
        catch{DisposeTray();KeepTray.IsEnabled=false;KeepTray.Content="Tray unavailable";}
    }
    void DisposeTray(){
        StopWatching();Suggest.IsChecked=false;Suggest.IsEnabled=false;trayIcon?.Dispose();trayIcon=null;trayMenu?.Dispose();trayMenu=null;trayImage?.Dispose();trayImage=null;
    }
    void RestoreTray(){
        ClearPrompt();trayHidden=false;Show();WindowState=WindowState.Normal;Activate();
        if(host.UiBlock=="UI_HEARTBEAT_TIMEOUT")approve.IsEnabled=false;
    }
    void TrayRefresh(Result r){
        if(arm.IsActive){
            if(trayHidden && !CanPark(r,false))RestoreTray();
            UpdateWatch();
            if(trayIcon!=null && KeepTray.IsChecked==true){
                Health.Stage="TRAY_ICON";
                var armedLabel=arm.IsPendingStart?"Verba - Starting transcription…":"Verba - Armed for next meeting (one-shot)";
                if(trayIcon.Text!=armedLabel)trayIcon.Text=armedLabel;
                trayMenu!.Items[2].Enabled=CanPark(r,checking||preparing||downloading!=null);
            }
            return;
        }
        if(trayIcon==null || KeepTray.IsChecked!=true){Health.Mode="OFF";Health.Armed="DISARMED";return;}
        if(trayHidden && !CanPark(r,false))RestoreTray();
        UpdateWatch();
        Health.Stage="TRAY_ICON";
        var label="Verba - "+(host.UiBlock=="UI_HEARTBEAT_TIMEOUT"?"Restart required":r.CaptureActive?"Recording":WatchEpoch()>=0?
            watch.Unavailable?"Session metadata unavailable":"Watching for possible meetings":
            paused && r.State=="IDLE"?"Suggestions paused":studio.State.Text);
        if(trayIcon.Text!=label)trayIcon.Text=label;
        trayMenu!.Items[2].Enabled=CanPark(r,checking||preparing||downloading!=null);
    }
    void CloseOrPark(object? sender,System.ComponentModel.CancelEventArgs e){
        if(!exiting && !arm.IsPendingStart && trayIcon?.Visible==true && IsEnabled && IsVisible &&
            CanPark(host.Status(),checking||preparing||downloading!=null)){
            e.Cancel=true;if(SettingsOpen)Page(-1);trayHidden=true;Hide();return;
        }
        exiting=true;DisarmAutoStart("Exited.");StopWatching();host.Interrupt("QUIT",true);
    }
}
