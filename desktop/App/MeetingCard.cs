using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Automation;
namespace Verba;

internal sealed class MeetingCard:Border {
    internal readonly Button Review=new(){Content="Open Verba"};
    internal readonly Button Dismiss=new(){Content="Dismiss"};
    internal readonly Button Start=new(){Content="Start transcription",IsEnabled=false};
    readonly TextBlock consent=new(){TextWrapping=TextWrapping.Wrap,FontSize=13,LineHeight=19};
    readonly Brush ink,muted,primary,contrast,well;
    readonly bool high=SystemParameters.HighContrast;
    internal MeetingCard(Action open,Action close,StudioView? studio=null,ImageSource? logo=null,
        QuickScope? scope=null,Action? start=null){
        bool consumed=false;
        Brush Pick(string key,string hex)=>studio?.BrushFor(key)??new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        ink=high?SystemColors.WindowTextBrush:Pick("Ink","#27231F");
        muted=high?ink:Pick("Muted","#70695F");
        primary=high?SystemColors.HighlightBrush:Pick("Accent","#B93332");
        contrast=high?SystemColors.HighlightTextBrush:studio?.IsDarkTheme==true?Pick("Paper","#201E1C"):Brushes.White;
        well=high?SystemColors.WindowBrush:Pick("Well","#F0EDE7");
        Background=high?SystemColors.WindowBrush:Pick("Surface","#FFFEFB");
        BorderBrush=high?ink:Pick("Line","#E3DED6");BorderThickness=new(1);CornerRadius=new(18);
        UseLayoutRounding=true;Padding=new(18,14,18,14);
        var body=new StackPanel();Child=body;
        TextBlock Text(string s,double size,Brush color)=>new(){Text=s,FontSize=size,Foreground=color,TextWrapping=TextWrapping.Wrap};
        if(studio!=null){
            var header=new StackPanel{Orientation=Orientation.Horizontal};
            header.Children.Add(new Image{Source=logo,Width=26,Height=26,Margin=new(0,0,8,0)});
            var brand=Text("Verba",18,ink);brand.FontFamily=new("Georgia");brand.VerticalAlignment=VerticalAlignment.Center;
            header.Children.Add(brand);body.Children.Add(header);
            Resources[typeof(Button)]=studio.Resources[typeof(Button)];
            Resources["Focus"]=high?SystemColors.HighlightBrush:studio.BrushFor("Focus");
            Resources["Muted"]=muted;
        }
        var heading=Text("Possible meeting detected",studio==null?16:22,ink);
        heading.FontFamily=new("Georgia");heading.Margin=new(0,10,0,8);body.Children.Add(heading);
        void StyleButton(Button b,Brush bg,Brush fg){
            b.Background=bg;b.Foreground=fg;b.FontSize=13;b.Padding=new(10,7,10,7);
            b.Margin=new(0,0,5,0);b.MinHeight=34;
            AutomationProperties.SetName(b,(string)b.Content);
        }
        bool direct=scope!=null && start!=null;
        StyleButton(Review,direct?well:primary,direct?ink:contrast);
        StyleButton(Dismiss,Brushes.Transparent,muted);
        StyleButton(Start,primary,contrast);
        if(scope!=null){
            var line=Text("System audio + microphone",14,ink);line.FontWeight=FontWeights.SemiBold;
            body.Children.Add(line);
            var box=new StackPanel();
            void Row(string label,string value){
                var row=new Grid{Margin=new(0,2,0,2)};
                row.ColumnDefinitions.Add(new(){Width=new(88)});row.ColumnDefinitions.Add(new());
                row.Children.Add(Text(label,13,muted));
                var data=Text(value,13,ink);data.FontWeight=FontWeights.SemiBold;Grid.SetColumn(data,1);
                row.Children.Add(data);box.Children.Add(row);
            }
            Row("Speakers",scope.Output.Label);Row("Microphone",scope.Mic.Label);
            Row("Language",Catalog.DisplayName(scope.Lang));Row("Duration",scope.Minutes==0?"Until Stop":scope.Minutes+" min");
            body.Children.Add(new Border{Child=box,Background=well,CornerRadius=new(10),Padding=new(11,7,11,7),Margin=new(0,9,0,9)});
        }
        consent.Foreground=muted;consent.Text=direct?"Checking devices and language files…":"Open Verba to review sources. Nothing is recording.";
        body.Children.Add(consent);
        var actions=new WrapPanel{Margin=new(0,12,0,0)};
        body.Children.Add(actions);
        if(direct)actions.Children.Add(Start);
        actions.Children.Add(Review);actions.Children.Add(Dismiss);
        void Choose(Action? act){
            if(consumed)return;
            consumed=true;close();act?.Invoke();
        }
        Review.Click+=(_,_)=>Choose(open);
        Dismiss.Click+=(_,_)=>Choose(null);
        Start.Click+=(_,_)=>{if(direct && Start.IsEnabled)Choose(start);};
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true;Choose(null);}};
    }
    internal void Ready(bool valid){
        Start.IsEnabled=valid;
        consent.Text=valid?"By starting, I confirm participant consent to capture ALL sound on this output, including other apps and notifications, plus the microphone.":"Open Verba to review your devices and language. Nothing is recording.";
        if(!valid){Start.Visibility=Visibility.Collapsed;Review.Background=primary;Review.Foreground=contrast;}
    }
}

internal sealed record QuickScope(TrialChoice Source,MicChoice Mic,MicChoice Output,string Lang,int Minutes,long Epoch,bool DefaultMic){
    internal bool Clear=>Epoch>=0 && Source.Root.App=="system" && Source.Allows(Mic,Output) &&
        Minutes is 0 or 1 or 5 && Unique(Source.Mics,Mic) && Unique(Source.Outputs,Output);
    static bool Unique(MicChoice[] choices,MicChoice item)=>!string.IsNullOrWhiteSpace(item.Label) &&
        item.Label.Length<=78 && !item.Label.Any(char.IsControl) &&
        choices.Count(c=>string.Equals(c.Label.Trim(),item.Label.Trim(),StringComparison.OrdinalIgnoreCase))==1;
    internal bool Matches(QuickScope? current,long age)=>age is >=0 and <20000 && Clear && this==current;
}

