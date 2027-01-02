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
        KeepTray.Unchecked+=(_,_)=>DisposeTray();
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
