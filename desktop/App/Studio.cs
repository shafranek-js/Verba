using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
namespace Verba;

sealed partial class Shell
{
    readonly StudioView studio=new();
    readonly TextBlock technical=new(){TextWrapping=TextWrapping.Wrap,Margin=new(4,8,4,8)};
    readonly TextBlock deviceInfo=new(){TextWrapping=TextWrapping.Wrap};
    readonly WaveMeter wave=new();
    readonly Button audioSettingsBtn=new(){Content="Audio settings…",Height=36,Padding=new(11,6,11,6),Visibility=Visibility.Collapsed};
    internal WaveMeter Waveform=>wave;
    internal Button AudioSettingsButton=>audioSettingsBtn;
    internal Button ContextToggleButton=>studio.ContextToggle;
    internal TextBox ContextTitleInput=>studio.ContextTitleBox;
    internal TextBox ContextTermsInput=>studio.ContextTermsBox;
    internal Button ContextClearButton=>studio.ContextClear;
    internal bool ContextOpen=>studio.ContextBody.Visibility==Visibility.Visible;
    internal SanitizedContext CurrentContext()=>ContextBias.Normalize(studio.ContextTitleBox.Text,studio.ContextTermsBox.Text);
    internal void ClearContext(){
        studio.ContextTitleBox.Text="";
        studio.ContextTermsBox.Text="";
        studio.ContextBody.Visibility=Visibility.Collapsed;
        studio.ContextToggle.Content="▸  Names, projects & terms";
    }

    void Mount(bool supervised){
        Width=1060;Height=820;MinWidth=520;MinHeight=570;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        var v=studio;Content=v;
        using(var icon=typeof(Shell).Assembly.GetManifestResourceStream("Verba.Brand.ico")!){
            var decoder=new System.Windows.Media.Imaging.IconBitmapDecoder(icon,
                System.Windows.Media.Imaging.BitmapCreateOptions.PreservePixelFormat,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            Icon=decoder.Frames.First(f=>f.PixelWidth==32);
            v.Brand.Source=Icon;
        }
        stop.Content="■  Stop";stop.Height=36;
        v.Actions.Children.Add(stop);stop.MinWidth=106;
        v.WaveSlot.Children.Add(wave);
        if(supervised){
            DataTemplate LabelTemplate(){
                var tb=new FrameworkElementFactory(typeof(TextBlock));
                tb.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding("Label"));
                tb.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);
                return new DataTemplate{VisualTree=tb};
            }
            AutomationProperties.SetName(language,"Language");
            language.Tag="Language";
            language.MinWidth=165;language.MaxWidth=220;language.Height=36;
            v.LanguageSlot.Children.Add(language);

            AutomationProperties.SetName(apps,"Audio source");
            apps.Tag="Choose a source";
            apps.DisplayMemberPath="";apps.ItemTemplate=LabelTemplate();
            v.Selectors.Children.Add(apps);

            outputLabel.Text="Speakers";outputLabel.Margin=new(4,0,0,2);outputLabel.Style=(Style)v.Resources["Small"];
            v.Speakers.Children.Add(outputLabel);v.Speakers.Children.Add(output);v.InputBox.Children.Add(microphone);
            foreach(var box in new[]{output,microphone}){
                box.Tag=box==output?"Choose an output":"Choose a microphone";
                AutomationProperties.SetName(box,(string)box.Tag);
                box.DisplayMemberPath="";box.ItemTemplate=LabelTemplate();
            }
            v.AudioNoticeBox.Children.Add(notice);
            notice.FontSize=12;notice.Margin=new(0,2,0,2);
            notice.SetResourceReference(ForegroundProperty,"Muted");
        }
        details.Margin=new(4,4,4,2);details.FontSize=12.5;
        details.SetResourceReference(ForegroundProperty,"Muted");
        foreach(var el in new FrameworkElement[]{details,consent,exportDetails,partial})
            v.Review.Children.Add(el);
        md.Content="Export Markdown";json.Content="Export JSON";
        audioSettingsBtn.ToolTip="Open Recording settings to choose audio source and devices";
        audioSettingsBtn.Click+=(_,_)=>Page(0);
        v.Actions.Children.Add(audioSettingsBtn);
        foreach(var b in new[]{md,json,deny,approve,reject,save,again}){
            b.Height=36;b.Padding=new(11,6,11,6);v.Actions.Children.Add(b);
        }
        repeat.Height=32;repeat.Padding=new(10,4,10,4);
        v.AudioActions.Children.Add(repeat);
        foreach(var b in new[]{approve,again,save}){
            b.Background=Brushes.Firebrick;b.Foreground=Brushes.White;b.MinWidth=98;
        }
        SettingsPanel();
        MountAutoStartUi();
        v.ContextToggle.Click+=(_,_)=>{
            bool open=v.ContextBody.Visibility!=Visibility.Visible;
            v.ContextBody.Visibility=open?Visibility.Visible:Visibility.Collapsed;
            v.ContextToggle.Content=(open?"▾":"▸")+"  Names, projects & terms";
            Refresh();
        };
        v.ContextTitleBox.TextChanged+=(_,_)=>Refresh();
        v.ContextTermsBox.TextChanged+=(_,_)=>Refresh();
        v.ContextClear.Click+=(_,_)=>{
            if(!v.ContextClear.IsEnabled) return;
            v.ContextTitleBox.Text="";
            v.ContextTermsBox.Text="";
            Refresh();
        };
        v.LimitBox.Children.Add(limit);limit.Width=185;AutomationProperties.SetName(limit,"Automatic stop limit");
        var options=v.DiagnosticsPage;
        void Section(string title,double top=12)=>options.Children.Add(new TextBlock{
            Text=title,FontSize=15,FontWeight=FontWeights.SemiBold,Margin=new(0,top,0,4)});
        if(supervised){
            Section("Verified source & endpoint IDs",4);
            identity.Margin=new(0,0,0,6);identity.FontSize=12;identity.SetResourceReference(ForegroundProperty,"Muted");
            deviceInfo.Margin=new(0,0,0,6);deviceInfo.FontFamily=new FontFamily("Consolas");deviceInfo.FontSize=12;
            options.Children.Add(identity);options.Children.Add(deviceInfo);
        }
        Section("Session telemetry",supervised?10:4);
        technical.Margin=new(0,0,0,8);technical.FontFamily=new FontFamily("Consolas");technical.FontSize=12;
        options.Children.Add(technical);
        Section("Synthetic tests",8);
        var synthRow=new WrapPanel{Margin=new(-3,2,0,0)};
        start.HorizontalAlignment=HorizontalAlignment.Left;
        fixture.HorizontalAlignment=HorizontalAlignment.Left;
        synthRow.Children.Add(start);synthRow.Children.Add(fixture);
        options.Children.Add(synthRow);
    }

    string CompactScopeLine(Result r,bool active){
        if(!host.Supervised) return "";
        bool sys=r.App=="system" || (r.State=="IDLE" && Equals(apps.SelectedItem,SourceProfile.Output));
        if(active) return sys?"Capturing all selected output audio + mic · Call end is not detected.":"Capturing selected app audio + mic · Call end is not detected.";
        if(sys) return "Start confirms participant consent · All selected output audio + mic";
        if(r.App is {} key && SourceProfile.Review(key) is {} p) return $"Start confirms participant consent · Entire {p.Label} audio + mic";
        if(apps.SelectedItem is SourceProfile sp) return $"Start confirms participant consent · Entire {sp.Label} audio + mic";
        return "Open Settings (⚙) to select a verified audio source and devices.";
    }

    string FriendlyDeviceSummary(Result r){
        if(!host.Supervised) return "";
        var parts=new List<string>();
        bool sys=r.App=="system" || (r.State=="IDLE" && Equals(apps.SelectedItem,SourceProfile.Output));
        if(sys){
            parts.Add("System audio");
            if(output.SelectedItem is MicChoice o) parts.Add(o.Label);
            if(microphone.SelectedItem is MicChoice m) parts.Add(m.Label);
        }else{
            if(r.App is {} key && SourceProfile.Review(key) is {} p) parts.Add(p.Label);
            else if(apps.SelectedItem is SourceProfile sp) parts.Add(sp.Label);
            if(microphone.SelectedItem is MicChoice m) parts.Add(m.Label);
        }
        return string.Join(" · ",parts);
    }

    internal static string FormatElapsed(long ms){
        var t=TimeSpan.FromMilliseconds(Math.Max(0,ms));
        return $"{(long)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
    }

    void Paint(Result r,bool active,bool pending,bool terminal,bool waiting){
        static Visibility Show(bool b)=>b?Visibility.Visible:Visibility.Collapsed;
        var v=studio;
        var (feed,doc)=host.Presentation(r.SessionId);
        v.Present(r.SessionId,feed,doc,active);
        v.State.Text=pending?"Review":r.State switch{
            "IDLE"=>"Idle","STOPPING"=>"Finishing","RECORDING"=>"Recording","STARTING"=>"Starting",
            "COMPLETED"=>"Complete","PARTIAL"=>"Incomplete","FAILED"=>"Stopped",_=>r.State};
        v.Time.Text=FormatElapsed(r.ElapsedMs);
        v.Dot.Fill=v.BrushFor(active||r.CaptureActive||r.State is "PARTIAL" or "FAILED"?"Accent":pending?"Amber":"Green");
        v.Kicker.Text=(r.Trial||host.Supervised && !r.FixtureMode && !active && !pending && !terminal?"ON DEVICE":"SYNTHETIC")+
            "    /    "+(r.Language??(string?)language.SelectedItem??"auto").ToUpperInvariant();
        v.Headline.Text=r.Trial?(r.App=="system"?"System audio":SourceProfile.Review(r.App!)?.Label??"Application audio"):
            terminal?"Meeting transcript":pending||active?"Synthetic session":"New meeting";
        v.Outcome.Text=r.Reason switch {
            "TIME_LIMIT"=>"Stopped at the test time limit",
            "TRANSCRIPT_CAPACITY_LIMIT"=>"Stopped at transcript capacity limit (4,096 segments / 1M chars)",
            "USER_STOP"=>"Stopped manually",
            _=>r.Reason??r.Error??""};
        if(r.State=="PARTIAL")v.Outcome.Text="Incomplete transcript · "+v.Outcome.Text;
        v.Outcome.Foreground=v.BrushFor(r.State=="COMPLETED"?"Muted":"Accent");
        v.Outcome.Visibility=Show(v.Outcome.Text.Length>0);
        v.EmptyTitle.Text=terminal?"No finalized speech":active?"Listening for speech":pending?"Ready for review":"Your transcript will appear here";
        v.EmptyHelp.Text=terminal?"Check the session status and diagnostics in Settings.":active?"Stop at any time using the control bar below.":
            pending?"Review the consent scope below or open Settings (⚙) for audio devices. Nothing starts until you approve.":
            host.Supervised?(apps.Items.Count==0?identity.Text:"Choose a language below and press Start. Change audio source or devices anytime in Settings (⚙)."):"Local test mode. Open Settings / Diagnostics for simulations.";
        if(!active && !pending && !terminal && host.Supervised && apps.Items.Count==0)v.EmptyTitle.Text="Waiting for a verified source";
        v.Setup.Visibility=Show(host.Supervised);
        v.LanguageSlot.Visibility=Show(host.Supervised && !terminal && (!pending && !active || r.Trial));
        v.WaveSlot.Visibility=Show(!terminal && !waiting);
        if(!active && !pending && host.Supervised && !terminal && !preparing && apps.Items.Count>0 && apps.SelectedIndex<0)
            apps.Tag="Choose an application or system audio";
        PreviewStart(r,r.State=="IDLE",pending);
        int capMins=limit.SelectedItem is int lm?lm:0;
        v.Cap.Text=capMins>0?$"/ {capMins} min test limit":"";
        v.Cap.Visibility=Show(capMins>0);
        v.Speakers.Visibility=output.Visibility;
        v.ArrangeDevices();
        v.Devices.Visibility=Show(Local(r)||r.Trial && (pending||active||r.CaptureActive));
        if(v.Devices.Visibility==Visibility.Visible){
            if(output.SelectedItem is MicChoice o)output.ToolTip=o.Label;
            else output.ToolTip=null;
            if(microphone.SelectedItem is MicChoice m)microphone.ToolTip=m.Label;
            else microphone.ToolTip=null;
            string selected=(output.Visibility==Visibility.Visible?"Output: "+(output.SelectedItem??"not selected")+"\n":"")+
                "Microphone: "+(microphone.SelectedItem??"not selected");
            deviceInfo.Text=selected;
        }
        details.Visibility=Show(details.Text.Length>0);
        bool showScope=host.Supervised && !terminal && !waiting;
        v.Scope.Visibility=Show(showScope);
        if(showScope){
            v.CompactConsent.Text=CompactScopeLine(r,active);
            string summary=FriendlyDeviceSummary(r);
            v.SourceSummary.Text=summary;
            v.SourceSummary.ToolTip=string.IsNullOrEmpty(summary)?null:summary;
            v.SourceSummary.Visibility=Show(summary.Length>0);
        }
        if(!Local(r) && !pending && !active && !r.CaptureActive){deviceInfo.Text="";output.ToolTip=microphone.ToolTip=null;}
        // Drive bounded scalar waveform strictly from active verified session feed (cleared immediately on Stop/Idle).
        if(active) wave.Step(true,feed?.ReadPeak(0)??0,feed?.ReadPeak(1)??0);
        else wave.Clear();

        if(waiting && v.Edited)exportDetails.Text+="\nIncludes manual names and group assignments."+(r.Export?.Format=="json"?" JSON v3 with original document.":"");
        save.IsEnabled=save.IsEnabled && v.Edit.Visibility!=Visibility.Visible;
        exportDetails.Visibility=Show(r.Export!=null);
        if(waiting)md.Visibility=json.Visibility=again.Visibility=Visibility.Collapsed;
        PaintContextPanel(r,active,pending,terminal);
        if(SettingsOpen)
            technical.Text=$"{r.State} · Model {r.ModelStatus} · Capture {(r.CaptureActive?"active":"inactive")}\n"+
                string.Join("\n",(r.Metrics??[]).Select(t=>$"{t.Ch}: {t.Frames} packets · peak queue {t.PeakQueue} · drops {t.Dropped} · gaps {t.Gaps} · drift {t.DriftMs:F2} ms"));
    }

    void PaintContextPanel(Result r,bool active,bool pending,bool terminal){
        var v=studio;
        var ctx=CurrentContext();
        bool editable=r.State=="IDLE" && !checking && !preparing;
        bool fakeSim=r.Synthetic && !r.FixtureMode && (pending || active || terminal);
        v.ContextPanel.Visibility=!terminal?Visibility.Visible:Visibility.Collapsed;
        v.ContextTitleBox.IsEnabled=editable;
        v.ContextTermsBox.IsEnabled=editable;
        v.ContextClear.IsEnabled=editable && (!string.IsNullOrEmpty(v.ContextTitleBox.Text) || !string.IsNullOrEmpty(v.ContextTermsBox.Text));

        string badge=ctx.SummaryBadge();
        if(fakeSim){
            v.ContextBadge.Text=ctx.IsEmpty?"":"Not used by simulation";
            v.ContextNote.Text="Context hints are not used in fake simulation mode (on-device WASM sessions only).";
        }else if(active || pending){
            if(host.CurrentContextSupported==false){
                v.ContextBadge.Text="Context unavailable in engine";
                v.ContextNote.Text="This engine build does not expose contextual biasing (tinyasr_session_set_context unavailable).";
            }else if(host.CurrentContextApplied && !ctx.IsEmpty){
                v.ContextBadge.Text=$"Active in session · {badge}";
                v.ContextNote.Text="Locked during active session — edits apply starting next session.";
            }else{
                v.ContextBadge.Text=ctx.IsEmpty?"":$"{badge} · next session";
                v.ContextNote.Text="Locked during active session — edits apply starting next session.";
            }
        }else if(ctx.IsEmpty){
            v.ContextBadge.Text="";
            v.ContextNote.Text="Optional local hints passed to TinyASR at session start (not saved to disk or exported).";
        }else{
            var extra=new List<string>();
            if(ctx.DroppedDuplicates>0) extra.Add($"{ctx.DroppedDuplicates} duplicate{(ctx.DroppedDuplicates==1?"":"s")} merged");
            if(ctx.DroppedItems>0) extra.Add($"{ctx.DroppedItems} over limit omitted");
            else if(ctx.WasClipped) extra.Add("clipped to limit");
            string suffix=extra.Count>0?$" ({string.Join(", ",extra)})":"";
            v.ContextBadge.Text=$"{badge} · next session";
            v.ContextNote.Text=$"{badge} ready{suffix} · applies starting next session · not saved to disk or exported.";
        }
    }
}
