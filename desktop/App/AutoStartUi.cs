using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Verba;

sealed partial class Shell {
    internal readonly AutoStartArm arm=new();
    CancellationTokenSource? armStartCts;
    internal Guid? armedPendingRequest;

    readonly Button armOpenBtn=new(){Content="Arm next meeting",Height=36,Padding=new(11,6,11,6),Visibility=Visibility.Collapsed};
    readonly Border armConfirmBox=new(){CornerRadius=new(10),BorderThickness=new(1),Padding=new(10,8,10,8),Margin=new(0,6,0,2),Visibility=Visibility.Collapsed};
    readonly TextBlock armScopeText=new(){TextWrapping=TextWrapping.Wrap,FontSize=12.5,FontWeight=FontWeights.SemiBold,Margin=new(0,0,0,4)};
    readonly TextBlock armWarnText=new(){TextWrapping=TextWrapping.Wrap,FontSize=12,Margin=new(0,0,0,6),
        Text="One-shot RAM-only opt-in (expires in 5 min, never persists or rearms). Uses system duplex heuristic (8s playback + mic), which can misidentify unrelated activity. Shows a 3s cancellable countdown in the active window before capture."};
    readonly CheckBox armConsentBox=new(){Margin=new(0,0,0,6),Content=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=12,
        Text="I confirm participant consent to capture ALL audio on the selected output (including other apps and notifications) + this microphone for the next detected meeting."}};
    readonly Button armConfirmBtn=new(){Content="Arm one-shot (5 min)",Height=32,Padding=new(10,4,10,4),IsEnabled=false};
    readonly Button armCloseBtn=new(){Content="Cancel",Height=32,Padding=new(10,4,10,4)};

    readonly Border armBanner=new(){CornerRadius=new(10),BorderThickness=new(1),Padding=new(10,7,10,7),Margin=new(0,6,0,2),Visibility=Visibility.Collapsed};
    readonly TextBlock armBannerText=new(){TextWrapping=TextWrapping.Wrap,FontSize=12.5,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center};
    readonly Button armCancelBtn=new(){Content="Cancel auto-start",Height=30,Padding=new(10,4,10,4),Margin=new(10,0,0,0),VerticalAlignment=VerticalAlignment.Center};
    readonly TextBlock armNoticeText=new(){TextWrapping=TextWrapping.Wrap,FontSize=12,Margin=new(4,4,4,0),Visibility=Visibility.Collapsed};

    internal Button ArmOpenButton=>armOpenBtn;
    internal CheckBox ArmConsentCheck=>armConsentBox;
    internal Button ArmConfirmButton=>armConfirmBtn;
    internal Button ArmCancelButton=>armCancelBtn;
    internal bool ArmPanelOpen=>armConfirmBox.Visibility==Visibility.Visible;
    internal string ArmBannerStatus=>armBannerText.Text;

    void MountAutoStartUi(){
        var v=studio;
        armOpenBtn.ToolTip="One-shot auto-start for the next detected meeting (5 min expiry, RAM-only)";
        AutomationProperties.SetName(armOpenBtn,"Arm next meeting one-shot");
        v.Actions.Children.Add(armOpenBtn);

        armConfirmBox.SetResourceReference(Border.BackgroundProperty,"Well");
        armConfirmBox.SetResourceReference(Border.BorderBrushProperty,"Line");
        armWarnText.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
        armConfirmBtn.Background=Brushes.Firebrick;armConfirmBtn.Foreground=Brushes.White;
        AutomationProperties.SetName(armConsentBox,"Confirm participant consent for one-shot auto-start");
        AutomationProperties.SetName(armConfirmBtn,"Confirm arm one-shot auto-start");
        AutomationProperties.SetName(armCancelBtn,"Cancel one-shot auto-start");

        var confirmBtns=new WrapPanel();
        confirmBtns.Children.Add(armConfirmBtn);
        confirmBtns.Children.Add(armCloseBtn);
        var confirmStack=new StackPanel();
        confirmStack.Children.Add(armScopeText);
        confirmStack.Children.Add(armWarnText);
        confirmStack.Children.Add(armConsentBox);
        confirmStack.Children.Add(confirmBtns);
        armConfirmBox.Child=confirmStack;
        v.Review.Children.Add(armConfirmBox);

        armBanner.SetResourceReference(Border.BackgroundProperty,"Well");
        armBanner.SetResourceReference(Border.BorderBrushProperty,"Accent");
        armCancelBtn.Background=Brushes.Firebrick;armCancelBtn.Foreground=Brushes.White;
        var bannerDock=new DockPanel();
        DockPanel.SetDock(armCancelBtn,Dock.Right);
        bannerDock.Children.Add(armCancelBtn);
        bannerDock.Children.Add(armBannerText);
        armBanner.Child=bannerDock;
        v.Review.Children.Add(armBanner);

        armNoticeText.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
        v.Review.Children.Add(armNoticeText);

        armOpenBtn.Click+=(_,_)=>{
            if(!CanOfferArm())return;
            arm.ClearNotice();
            armConsentBox.IsChecked=false;
            armConfirmBox.Visibility=armConfirmBox.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;
            PaintArmUi();
        };
        armConsentBox.Checked+=(_,_)=>PaintArmUi();
        armConsentBox.Unchecked+=(_,_)=>PaintArmUi();
        armCloseBtn.Click+=(_,_)=>{
            armConsentBox.IsChecked=false;
            armConfirmBox.Visibility=Visibility.Collapsed;
            PaintArmUi();
        };
        armConfirmBtn.Click+=(_,_)=>ArmOneShotLocal();
        armCancelBtn.Click+=(_,_)=>{
            DisarmAutoStart("One-shot auto-start cancelled by user.");
            Refresh();
        };
        Deactivated+=(_,_)=>{
            if(arm.IsPendingStart){
                DisarmAutoStart("Auto-start cancelled: main window lost focus. Review and press Start manually.");
                Refresh();
            }
        };
        IsVisibleChanged+=(_,_)=>{
            if(!IsVisible && arm.IsPendingStart){
                DisarmAutoStart("Auto-start cancelled: main window hidden. Review and press Start manually.");
                Refresh();
            }
        };
        PreviewKeyDown+=(_,e)=>{
            if(e.Key==Key.Escape && (arm.IsPendingStart || armConfirmBox.Visibility==Visibility.Visible)){
                e.Handled=true;
                armConsentBox.IsChecked=false;
                armConfirmBox.Visibility=Visibility.Collapsed;
                if(arm.IsPendingStart) DisarmAutoStart("Auto-start cancelled (Escape). Review and press Start manually.");
                Refresh();
            }
        };
    }

    bool CanOfferArm()=>host.Supervised && !exiting && IsEnabled && !checking && !preparing &&
        downloading==null && !SettingsOpen && host.AssetsReady && host.UiBlock==null &&
        Local(shown) && approve.IsEnabled && CanPark(shown,false) && CardScope(host.SuggestionEpoch)!=null;

    internal bool ArmOneShotLocal(long? nowOverride=null){
        if(!CanOfferArm()){
            armConfirmBox.Visibility=Visibility.Collapsed;
            armConsentBox.IsChecked=false;
            PaintArmUi();
            return false;
        }
        var scope=CardScope(host.SuggestionEpoch);
        long now=nowOverride??Environment.TickCount64;
        if(!arm.Arm(scope,armConsentBox.IsChecked==true,true,now,out var err)){
            armNoticeText.Text=err;
            armNoticeText.Visibility=string.IsNullOrEmpty(err)?Visibility.Collapsed:Visibility.Visible;
            return false;
        }
        armConsentBox.IsChecked=false;
        armConfirmBox.Visibility=Visibility.Collapsed;
        watch.BeginArmEpisode();
        Health.Armed=arm.StateName;
        PaintArmUi();
        Refresh();
        return true;
    }

    void CancelArmedPendingRequest(){
        if(armedPendingRequest is not Guid rid) return;
        armedPendingRequest=null;
        var st=host.Status();
        if(st.State=="AWAITING_APPROVAL" && st.RequestId==rid)
            host.Review(rid,false,0);
    }

    internal void DisarmAutoStart(string reason){
        armConsentBox.IsChecked=false;
        armConfirmBox.Visibility=Visibility.Collapsed;
        try{armStartCts?.Cancel();}catch{}
        bool wasActive=arm.IsActive;
        arm.Cancel(reason);
        CancelArmedPendingRequest();
        Health.Armed=arm.StateName;
        if(wasActive && (Suggest.IsChecked!=true || trayIcon?.Visible!=true)) watch.Stop();
        PaintArmUi();
    }

    async Task FireArmedStart(QuickScope scope){
        using var cts=new CancellationTokenSource();
        armStartCts=cts;
        var token=cts.Token;
        try{
            bool WindowOk()=>!token.IsCancellationRequested && !exiting && IsVisible && IsActive &&
                WindowState!=WindowState.Minimized && !SettingsOpen && host.UiBlock==null;
            if(!WindowOk() || !arm.IsVerifying || arm.Scope!=scope || checking || preparing ||
               !host.AssetsReady || scope!=CardScope(scope.Epoch)){
                DisarmAutoStart("Auto-start cancelled before verification: window focus or scope changed. Review and press Start manually.");
                Refresh();
                return;
            }
            bool verified=false;
            try{
                verified=await Task.Run(()=>{
                    token.ThrowIfCancellationRequested();
                    return Fixture.RuntimeAvailable &&
                        Packs.Supports(scope.Lang,Packs.ScanState(Fixture.Root)) &&
                        host.Recheck?.Invoke(scope.Source)==true &&
                        (!scope.DefaultMic || Discovery.DefaultInput()==scope.Mic.Id);
                },token);
            }catch{verified=false;}

            long nowAfter=Environment.TickCount64;
            bool stillFresh=watch.Fresh(nowAfter,scope.Epoch);
            if(!verified || !WindowOk() || !arm.IsVerifying || arm.Scope!=scope ||
               !stillFresh || host.SuggestionEpoch!=scope.Epoch || scope!=CardScope(scope.Epoch)){
                if(arm.IsActive)
                    DisarmAutoStart("Auto-start cancelled after verification (devices, model, focus, lock, or meeting activity changed). Review and press Start manually.");
                Refresh();
                return;
            }

            await StartLocal(scope,token);
            var post=host.Status();
            if(post.State is "STARTING" or "RECORDING"){
                arm.CompleteOneShot();
                armedPendingRequest=null;
                Health.Armed=arm.StateName;
                PaintArmUi();
            }else{
                CancelArmedPendingRequest();
                if(arm.IsActive)
                    DisarmAutoStart("Auto-start did not begin capture. Review and press Start manually.");
            }
            Refresh();
        }finally{
            if(ReferenceEquals(armStartCts,cts)) armStartCts=null;
            CancelArmedPendingRequest();
        }
    }

    void PaintArmUi(){
        Health.Armed=arm.StateName;
        bool canOffer=CanOfferArm();
        if(!canOffer && armConfirmBox.Visibility==Visibility.Visible){
            armConfirmBox.Visibility=Visibility.Collapsed;
            armConsentBox.IsChecked=false;
        }
        armOpenBtn.Visibility=canOffer && !arm.IsActive?Visibility.Visible:Visibility.Collapsed;
        armOpenBtn.IsEnabled=canOffer && !arm.IsActive;

        if(armConfirmBox.Visibility==Visibility.Visible && CardScope(host.SuggestionEpoch) is {} preview){
            string lim=preview.Minutes==0?"Until Stop":$"{preview.Minutes} min test limit";
            armScopeText.Text=$"Exact scope: System audio ({preview.Output.Label}) + Mic ({preview.Mic.Label}) · {Catalog.DisplayName(preview.Lang)} · {lim}";
            armConfirmBtn.IsEnabled=armConsentBox.IsChecked==true && canOffer;
        }else{
            armConfirmBtn.IsEnabled=false;
        }

        if(arm.IsActive && arm.Scope is {} s){
            long now=Environment.TickCount64;
            armBanner.Visibility=Visibility.Visible;
            if(arm.IsVerifying){
                armBannerText.Text=$"Verifying devices & starting… · {s.Output.Label} + {s.Mic.Label} · {Catalog.DisplayName(s.Lang)} (press Cancel or Esc to abort)";
                armCancelBtn.Content="Cancel start";
            }else if(arm.IsCountdown){
                int secs=arm.RemainingCountdownSeconds(now);
                armBannerText.Text=$"Starting transcription in {secs}s… · {s.Output.Label} + {s.Mic.Label} · {Catalog.DisplayName(s.Lang)} (press Cancel or Esc to stop)";
                armCancelBtn.Content="Cancel start";
            }else{
                int rem=arm.RemainingArmSeconds(now);
                armBannerText.Text=$"ARMED (one-shot · {rem/60}:{rem%60:00} left) · {s.Output.Label} + {s.Mic.Label} · {Catalog.DisplayName(s.Lang)} · Waiting for new 8s duplex episode (system heuristic can misidentify unrelated activity)";
                armCancelBtn.Content="Cancel auto-start";
            }
        }else{
            armBanner.Visibility=Visibility.Collapsed;
        }

        bool showNotice=!arm.IsActive && !string.IsNullOrEmpty(arm.LastNotice) && shown.State=="IDLE";
        armNoticeText.Text=showNotice?arm.LastNotice:"";
        armNoticeText.Visibility=showNotice?Visibility.Visible:Visibility.Collapsed;
    }
}
