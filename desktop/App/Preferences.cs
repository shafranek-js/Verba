using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Globalization;
namespace Verba;

internal sealed class LanguageName:IValueConverter{
    public object Convert(object value,Type type,object parameter,CultureInfo culture)=>
        value is string code?Catalog.DisplayName(code):"";
    public object ConvertBack(object value,Type type,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}
internal sealed class LimitName:IValueConverter{
    public object Convert(object value,Type type,object parameter,CultureInfo culture)=>value switch{
        0=>"Until Stop (default)",
        1=>"1 minute (test)",
        5=>"5 minutes (test)",
        int n=>$"{n} minutes",
        _=>value?.ToString()??""
    };
    public object ConvertBack(object value,Type type,object parameter,CultureInfo culture)=>throw new NotSupportedException();
}
sealed partial class Shell{
    internal static MicChoice? Preferred(TrialChoice c){
        if(c.Outputs.Length==1)return c.Outputs[0];
        var matches=c.Outputs.Where(x=>x.Id==c.DefaultRender).ToArray();
        return matches.Length==1?matches[0]:null;
    }
    void Page(int tab){
        if(tab>=0){DisarmAutoStart("Opened Settings. Review and re-arm if desired.");StopWatching();}
        var v=studio;
        v.Preferences.Visibility=tab<0?Visibility.Collapsed:Visibility.Visible;
        v.Workspace.Visibility=tab<0?Visibility.Visible:Visibility.Collapsed;
        if(tab<0){v.Gear.Focus();return;}
        var tabs=new[]{v.GeneralTab,v.LanguageTab,v.DiagnosticTab};
        var pages=new[]{v.RecordingPage,v.LanguagePage,v.DiagnosticsPage};
        for(int i=0;i<3;i++){
            tabs[i].SetResourceReference(ForegroundProperty,i==tab?"Accent":"Ink");
            tabs[i].SetResourceReference(BackgroundProperty,i==tab?"Well":"Surface");
            pages[i].Visibility=i==tab?Visibility.Visible:Visibility.Collapsed;
        }
        if(tab==0)RefreshStartupUi();
        if(tab==1 && downloading==null)ShowPacks();
        tabs[tab].Focus();v.PreferencesScroll.ScrollToTop();
    }
    readonly StackPanel packsPanel=new(){Margin=new(0,0,10,0)};
    readonly TextBox catalogFilter=new(){Margin=new(0,0,0,4)};
    readonly TextBlock catalogSummary=new(){FontSize=12,Margin=new(0,0,0,4),TextWrapping=TextWrapping.Wrap};
    readonly StackPanel catalogList=new();
    readonly Dictionary<string,string> packIncompatibilities=new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> retryablePacks=new(StringComparer.OrdinalIgnoreCase);
    string? activePackFile;
    CatalogSnapshot? catalogCache;
    string? catalogError;
    internal string? PackRootOverride;
    internal Func<CatalogEntry,IProgress<PackProgress>,CancellationToken,Task<ProbeResult>>? PackTransferOverride;
    internal Task? ActiveTransferTask {get;private set;}
    internal TextBox CatalogFilter=>catalogFilter;
    internal TextBlock CatalogSummary=>catalogSummary;
    internal StackPanel CatalogList=>catalogList;
    readonly TextBlock reason=new(){TextWrapping=TextWrapping.Wrap,Margin=new(5)};
    readonly TextBlock progress=new(){TextWrapping=TextWrapping.Wrap,Margin=new(2,4,2,0),FontSize=11.5};
    CancellationTokenSource? downloading;
    Guid? localRequest;
    bool Local(Result r)=>r.State=="IDLE" && host.Supervised && Equals(apps.SelectedItem,SourceProfile.Output) && choice?.Root.App=="system";
    string issue="";
    readonly Button scanAgain=new(){Content="Check devices again",Visibility=Visibility.Collapsed};
    string EffectivePackRoot=>PackRootOverride??Fixture.Root;

    internal void SyncLanguages(){
        if(host.Status().State!="IDLE") return;
        var next=Packs.SelectableLanguages(host.PackState);
        var current=language.ItemsSource as string[];
        if(current!=null && current.SequenceEqual(next)) return;
        string? selected=language.SelectedItem as string;
        binding=true;
        language.ItemsSource=next;
        language.SelectedItem=selected!=null && next.Contains(selected)?selected:"auto";
        binding=false;
    }

    async Task Rescan(){
        if(preparing||checking||host.Status().State!="IDLE")return;
        preparing=true;Refresh();
        try {
            var found=await Task.Run(()=>scanner(SourceProfile.Output));
            if(!host.ReplaceOutput(found))return;
            binding=true;
            apps.SelectedIndex=-1;choice=null;apps.Items.Remove(SourceProfile.Output);
            choices.Remove("system");
            if(found!=null){
                choices.Add("system",found);apps.Items.Add(SourceProfile.Output);
                apps.SelectedItem=SourceProfile.Output;
            }else issue="System audio unavailable. Recheck devices or choose an application.";
        }catch{issue="Device verification failed.";}
        finally {binding=false;preparing=false;Refresh();}
    }
    void SettingsPanel(){
        var label=new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty,new Binding(){Converter=new LanguageName()});
        label.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);
        language.ItemTemplate=new DataTemplate{VisualTree=label};
        var limLabel=new FrameworkElementFactory(typeof(TextBlock));
        limLabel.SetBinding(TextBlock.TextProperty,new Binding(){Converter=new LimitName()});
        limLabel.SetValue(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis);
        limit.ItemTemplate=new DataTemplate{VisualTree=limLabel};
        var v=studio;v.LanguagePage.Children.Add(packsPanel);
        AutomationProperties.SetName(catalogFilter,"Filter language catalog");
        catalogFilter.ToolTip="Filter by language name, ISO/script code, or pack filename";
        catalogFilter.TextChanged+=(_,_)=>RenderCatalog();
        catalogSummary.SetResourceReference(ForegroundProperty,"Muted");
        v.LimitHelp.Text="Records until you press Stop (default). Optional 1 or 5 minute test limits are available below. Call end is not detected; sessions also stop cleanly if transcript capacity (4,096 segments or 1M chars) is reached.";
        v.VersionInfo.Text="Verba Desktop  /  "+typeof(Shell).Assembly.GetName().Version?.ToString(3);
        v.Gear.Click+=(_,_)=>Page(SettingsOpen?-1:0);
        v.CloseSettings.Click+=(_,_)=>Page(-1);
        v.GeneralTab.Click+=(_,_)=>Page(0);
        v.LanguageTab.Click+=(_,_)=>Page(1);
        v.DiagnosticTab.Click+=(_,_)=>Page(2);
        PreviewKeyDown+=(_,e)=>{
            if(e.Key==System.Windows.Input.Key.Escape && SettingsOpen){Page(-1);e.Handled=true;}
            if(e.Key==System.Windows.Input.Key.OemComma && System.Windows.Input.Keyboard.Modifiers==System.Windows.Input.ModifierKeys.Control){Page(SettingsOpen?-1:0);e.Handled=true;}
        };
        studio.Review.Children.Add(reason);
        scanAgain.Height=32;scanAgain.Padding=new(10,4,10,4);
        studio.AudioActions.Children.Insert(0,scanAgain);
        scanAgain.Click+=async (_,_)=>await Rescan();
        Closed+=(_,_)=>downloading?.Cancel();
        language.SelectionChanged+=(_,_)=>{if(!binding){DisarmAutoStart("Language changed. Review and re-arm if desired.");Refresh();}};
    }
    void ShowPacks(){
        packsPanel.Children.Clear();
        TextBlock Heading(string text,double top=4)=>new(){Text=text,FontSize=14.5,FontWeight=FontWeights.SemiBold,Margin=new(0,top,0,3)};
        TextBlock Muted(string text,double bottom=5){
            var tb=new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap,FontSize=11.5,Margin=new(0,0,0,bottom)};
            tb.SetResourceReference(ForegroundProperty,"Muted");
            return tb;
        }
        var installedHead=new DockPanel{Margin=new(0,0,0,3)};
        var check=new Button{Content=downloading==null?"Check files":"Cancel",Padding=new(10,4,10,4),FontSize=12,Margin=new(6,0,0,0)};
        check.Click+=async (_,_)=>{
            if(downloading!=null)downloading.Cancel();
            else { ActiveTransferTask=UpdateCatalogPack(null); await ActiveTransferTask; }
        };
        DockPanel.SetDock(check,Dock.Right);
        installedHead.Children.Add(check);
        installedHead.Children.Add(new TextBlock{Text="Installed & active packs",FontSize=14.5,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center});
        packsPanel.Children.Add(installedHead);
        packsPanel.Children.Add(Muted("Auto supports CS, EN and RU only. Installed fixed packs switch between sessions (never while recording).",4));

        var inv=host.PackState;
        var installedGrid=new Grid();
        installedGrid.ColumnDefinitions.Add(new ColumnDefinition());
        installedGrid.ColumnDefinitions.Add(new ColumnDefinition());
        for(int i=0;i<Packs.All.Length;i++){
            var pack=Packs.All[i];
            bool ok=inv?.BaselineFlags?[i]==true;
            var card=new Border{CornerRadius=new(9),Padding=new(9,7,9,7),Margin=i==0?new(0,2,4,2):new(4,2,0,2)};
            card.SetResourceReference(Border.BackgroundProperty,"Well");
            var body=new StackPanel();
            body.Children.Add(new TextBlock{Text=pack.Title,FontWeight=FontWeights.SemiBold,FontSize=12.5,TextWrapping=TextWrapping.Wrap});
            var badge=new TextBlock{Text=ok?"Installed · Baseline":"Missing or invalid",FontSize=11.5,FontWeight=FontWeights.SemiBold,Margin=new(0,2,0,0)};
            badge.SetResourceReference(ForegroundProperty,ok?"Green":"Accent");
            body.Children.Add(badge);
            var meta=new TextBlock{Text=$"{pack.File} · {pack.Bytes/1048576.0:F1} MB · {string.Join(", ",pack.Codes)}",FontSize=11,TextWrapping=TextWrapping.Wrap,Margin=new(0,2,0,0)};
            meta.SetResourceReference(ForegroundProperty,"Muted");
            body.Children.Add(meta);
            if(!ok && downloading==null && inv!=null){
                var get=new Button{Content="Download from GitHub",HorizontalAlignment=HorizontalAlignment.Left,Padding=new(9,4,9,4),FontSize=12,Margin=new(0,5,0,0)};
                get.Click+=async (_,_)=>{ ActiveTransferTask=UpdateBaselinePack(pack); await ActiveTransferTask; };
                body.Children.Add(get);
            }
            card.Child=body;
            Grid.SetColumn(card,i);
            installedGrid.Children.Add(card);
        }
        packsPanel.Children.Add(installedGrid);

        catalogCache=Catalog.Load(EffectivePackRoot,inv,packIncompatibilities,out catalogError);
        if(catalogCache!=null){
            var extraInstalled=catalogCache.Entries.Where(e=>e.State==CatalogState.CatalogInstalledCompatible).ToArray();
            if(extraInstalled.Length>0){
                var extraWrap=new WrapPanel{Margin=new(0,4,0,0)};
                foreach(var opt in extraInstalled){
                    var chip=new Border{CornerRadius=new(8),Padding=new(8,5,8,5),Margin=new(0,2,6,2)};
                    chip.SetResourceReference(Border.BackgroundProperty,"Well");
                    var sp=new StackPanel();
                    sp.Children.Add(new TextBlock{Text=string.Join(" · ",opt.DisplayNames),FontSize=12,FontWeight=FontWeights.SemiBold});
                    var st=new TextBlock{Text=$"Installed · ABI {opt.MinAbi} compatible (upstream quality) · {string.Join(", ",opt.Codes)}",FontSize=11};
                    st.SetResourceReference(ForegroundProperty,"Green");
                    sp.Children.Add(st);
                    chip.Child=sp;
                    extraWrap.Children.Add(chip);
                }
                packsPanel.Children.Add(extraWrap);
            }
        }
        if(!string.IsNullOrEmpty(progress.Text)) packsPanel.Children.Add(progress);

        var divider=new Border{Height=1,Margin=new(0,10,0,8)};
        divider.SetResourceReference(Border.BackgroundProperty,"Line");
        packsPanel.Children.Add(divider);

        string catTitle=catalogCache!=null
            ?$"Available language catalog ({catalogCache.SpeechPackCount} packs · {catalogCache.DistinctCodeCount} codes)"
            :"Available language catalog";
        packsPanel.Children.Add(Heading(catTitle,0));
        packsPanel.Children.Add(Muted("Upstream TinyASR ABI 10 catalog. Downloads run only when clicked while idle; Verba verifies SHA-256, bounded unpacking, and ABI 10 language-tag compatibility (upstream recognition quality).",4));
        packsPanel.Children.Add(catalogFilter);
        packsPanel.Children.Add(catalogSummary);
        packsPanel.Children.Add(catalogList);
        RenderCatalog();
    }
    void RenderCatalog(){
        catalogList.Children.Clear();
        if(catalogCache==null){
            catalogSummary.Text="Catalog unavailable (local manifest check failed"+(string.IsNullOrWhiteSpace(catalogError)?"":": "+catalogError)+").";
            return;
        }
        var matches=Catalog.Filter(catalogCache,catalogFilter.Text);
        int matchedCodes=matches.Sum(e=>e.Codes.Length);
        catalogSummary.Text=string.IsNullOrWhiteSpace(catalogFilter.Text)
            ?$"Showing all {matches.Length} of {catalogCache.SpeechPackCount} speech packs · {matchedCodes} declared codes (ABI {catalogCache.EngineAbi})"
            :$"Showing {matches.Length} of {catalogCache.SpeechPackCount} packs · {matchedCodes} codes for \"{catalogFilter.Text.Trim()}\"";
        if(matches.Length==0){
            var none=new TextBlock{Text="No catalog entries match this filter.",FontSize=12,Margin=new(0,4,0,4)};
            none.SetResourceReference(ForegroundProperty,"Muted");
            catalogList.Children.Add(none);
            return;
        }
        bool canAct=host.Status().State=="IDLE" && !checking && !preparing && downloading==null;
        foreach(var entry in matches){
            var row=new Border{CornerRadius=new(8),BorderThickness=new(1),Padding=new(10,7,10,7),Margin=new(0,3,0,3)};
            row.SetResourceReference(Border.BorderBrushProperty,"Line");
            row.SetResourceReference(Border.BackgroundProperty,"Surface");
            var outer=new DockPanel();

            bool showAction=entry.State is CatalogState.CatalogAvailable or CatalogState.CatalogStagedLocal or CatalogState.BaselineMissing;
            bool isThisActive=downloading!=null && string.Equals(activePackFile,entry.File,StringComparison.OrdinalIgnoreCase);
            if(showAction || isThisActive){
                string label=isThisActive?"Cancel"
                    :entry.State==CatalogState.CatalogStagedLocal?"Install local"
                    :retryablePacks.Contains(entry.File)?"Retry"
                    :"Download";
                var btn=new Button{
                    Content=label,
                    Tag=entry.File,
                    Padding=new(10,4,10,4),
                    FontSize=12,
                    Margin=new(10,0,0,0),
                    VerticalAlignment=VerticalAlignment.Center,
                    IsEnabled=isThisActive || canAct
                };
                AutomationProperties.SetName(btn,$"{label} {entry.File}");
                if(isThisActive){
                    btn.Click+=(_,_)=>downloading?.Cancel();
                }else{
                    var captured=entry;
                    btn.Click+=async (_,_)=>{ ActiveTransferTask=UpdateCatalogPack(captured); await ActiveTransferTask; };
                }
                DockPanel.SetDock(btn,Dock.Right);
                outer.Children.Add(btn);
            }

            var stack=new StackPanel();
            var top=new DockPanel();
            var badge=new TextBlock{Text=entry.Badge,FontSize=11.5,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center,Margin=new(8,0,0,0)};
            badge.SetResourceReference(ForegroundProperty,entry.State switch{
                CatalogState.BaselineInstalled or CatalogState.CatalogInstalledCompatible=>"Green",
                CatalogState.CatalogStagedLocal=>"Blue",
                CatalogState.CatalogIncompatible=>"Accent",
                _=>"Muted"});
            DockPanel.SetDock(badge,Dock.Right);
            top.Children.Add(badge);
            top.Children.Add(new TextBlock{Text=string.Join(" · ",entry.DisplayNames),FontSize=13,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
            stack.Children.Add(top);
            var meta=new TextBlock{
                Text=$"{entry.File}  ·  {entry.Bytes/1048576.0:F1} MB  ·  ABI {entry.MinAbi}  ·  Codes: {string.Join(", ",entry.Codes)}",
                FontSize=11.5,TextWrapping=TextWrapping.Wrap,Margin=new(0,3,0,0)};
            meta.SetResourceReference(ForegroundProperty,"Muted");
            stack.Children.Add(meta);
            if(entry.State==CatalogState.CatalogIncompatible){
                var note=new TextBlock{Text=entry.Detail,FontSize=11.5,TextWrapping=TextWrapping.Wrap,Margin=new(0,3,0,0)};
                note.SetResourceReference(ForegroundProperty,"Accent");
                stack.Children.Add(note);
            }else if(entry.State==CatalogState.CatalogStagedLocal){
                var note=new TextBlock{Text="Staged verified local package ready — click Install local (no network).",FontSize=11.5,TextWrapping=TextWrapping.Wrap,Margin=new(0,2,0,0)};
                note.SetResourceReference(ForegroundProperty,"Blue");
                stack.Children.Add(note);
            }
            outer.Children.Add(stack);
            row.Child=outer;
            catalogList.Children.Add(row);
        }
    }
    async Task UpdateBaselinePack(LanguagePack pack){
        if(downloading!=null || host.Status().State!="IDLE")return;
        using var stopTransfer=new CancellationTokenSource();
        downloading=stopTransfer;
        activePackFile=pack.File;
        progress.Text="Connecting to raw.githubusercontent.com…";
        ShowPacks();Refresh();
        var report=new Progress<int>(n=>{if(downloading==stopTransfer)progress.Text=$"Downloading {pack.File}: {n}%";});
        try{
            await Task.Run(()=>Packs.Download(pack,report,stopTransfer.Token));
            retryablePacks.Remove(pack.File);
            progress.Text=$"Installed {pack.File}.";
        }catch(OperationCanceledException){
            retryablePacks.Add(pack.File);
            progress.Text="Cancelled or timed out.";
        }catch(Exception){
            retryablePacks.Add(pack.File);
            progress.Text="Download failed. Check connectivity, file integrity and the local cache.";
        }finally{
            host.PackState=await Task.Run(()=>Packs.ScanState(EffectivePackRoot));
            downloading=null;activePackFile=null;
            SyncLanguages();ShowPacks();Refresh();
        }
    }
    async Task UpdateCatalogPack(CatalogEntry? entry){
        if(downloading!=null || host.Status().State!="IDLE")return;
        using var stopTransfer=new CancellationTokenSource();
        downloading=stopTransfer;
        activePackFile=entry?.File;
        progress.Text=entry==null?"Checking installed files & ABI 10 compatibility…":
            (entry.StagedLocalPath!=null?$"Installing {entry.File} from verified local package…":$"Connecting for {entry.File}…");
        ShowPacks();Refresh();
        var report=new Progress<PackProgress>(p=>{
            if(downloading==stopTransfer) progress.Text=$"{entry?.File ?? "Check"}: {p.Stage}";
        });
        try{
            if(entry==null){
                host.PackState=await Task.Run(()=>Packs.ScanAndProbeUnverified(EffectivePackRoot,stopTransfer.Token));
                packIncompatibilities.Clear();
                foreach(var kv in host.PackState.Incompatibilities) packIncompatibilities[kv.Key]=kv.Value;
                progress.Text="Check complete.";
            }else{
                var verdict=PackTransferOverride!=null
                    ?await PackTransferOverride(entry,report,stopTransfer.Token)
                    :await Task.Run(()=>Packs.DownloadOrInstallCatalogPack(EffectivePackRoot,entry,report,stopTransfer.Token));
                if(!verdict.Ok) throw new CompatibilityException(verdict.Error??"ABI_INCOMPATIBLE",verdict.Detail??"ABI 10 compatibility check failed.");
                packIncompatibilities.Remove(entry.File);
                retryablePacks.Remove(entry.File);
                progress.Text=$"Installed {entry.File} ({string.Join(", ",entry.Codes)}) — ready to select without restarting.";
            }
        }catch(CompatibilityException ex){
            if(entry!=null) packIncompatibilities[entry.File]=$"{ex.Code}: {ex.Message}";
            progress.Text=$"ABI incompatible ({entry?.File}): {ex.Message}";
        }catch(OperationCanceledException){
            if(entry!=null) retryablePacks.Add(entry.File);
            progress.Text="Cancelled or timed out.";
        }catch(Exception ex){
            if(entry!=null) retryablePacks.Add(entry.File);
            progress.Text=$"Transfer failed ({entry?.File}): {ex.Message}";
        }finally{
            if(entry!=null) host.PackState=await Task.Run(()=>Packs.ScanState(EffectivePackRoot));
            downloading=null;activePackFile=null;
            SyncLanguages();ShowPacks();Refresh();
        }
    }
    void PreviewStart(Result r,bool idle,bool pending){
        if(r.State!="IDLE" && downloading!=null)downloading.Cancel();
        studio.LanguagePage.IsEnabled=r.State=="IDLE" && !checking && !preparing;
        bool local=Local(r);
        if(local){
            repeat.Visibility=Visibility.Collapsed;
            outputLabel.Visibility=output.Visibility=notice.Visibility=Visibility.Visible;
            output.IsEnabled=microphone.IsEnabled=!checking && !preparing;
            details.Text="";
            studio.Headline.Text="System audio";
            studio.EmptyTitle.Text="Ready for review";
            studio.EmptyHelp.Text="Choose a language below and press Start. Review or change audio devices anytime in Settings (⚙).";
        }
        if(host.Supervised && idle){
            approve.Visibility=Visibility.Visible;approve.Content=checking?"Checking…":"Start";
            approve.IsEnabled=local && !checking && !preparing && host.AssetsReady &&
                output.SelectedItem is MicChoice o && microphone.SelectedItem is MicChoice m && choice!.Allows(m,o);
        }
        string msg="";
        bool needsAudioSetup=false;
        if(host.Supervised && (idle || pending && r.Trial)){
            string code=(string)language.SelectedItem;
            if(!IsEnabled||checking||preparing)msg="Checking source and language files…";
            else if(downloading!=null)msg="Wait for model installation or verification.";
            else if(!host.AssetsReady)msg="Local runtime unavailable.";
            else if((host.PackState==null && host.VerifiedPacks==null) || !host.SupportsLanguage(code))msg="Language pack unavailable. Check Settings / Languages.";
            else if(choice==null){msg="No verified audio source selected. Open Audio settings.";needsAudioSetup=true;}
            else if(choice.Root.App=="system" && output.SelectedItem==null){msg="Choose one active output in Audio settings.";needsAudioSetup=true;}
            else if(microphone.SelectedItem==null){msg="Choose an active microphone in Audio settings.";needsAudioSetup=true;}
            if(idle && issue.Length>0){msg=issue;needsAudioSetup=true;}
            if(msg!="")approve.IsEnabled=false;
        }
        audioSettingsBtn.Visibility=host.Supervised && (idle || pending && r.Trial) && needsAudioSetup && !SettingsOpen?Visibility.Visible:Visibility.Collapsed;
        audioSettingsBtn.IsEnabled=!checking && !preparing;
        scanAgain.Visibility=idle && host.Supervised && IsEnabled?Visibility.Visible:Visibility.Collapsed;
        scanAgain.IsEnabled=!checking && !preparing;
        reason.Text=msg;reason.Visibility=msg==""?Visibility.Collapsed:Visibility.Visible;
    }
}
