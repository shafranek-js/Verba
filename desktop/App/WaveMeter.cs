using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Verba;

// Bounded scalar-envelope waveform (28 bars, 0.7 decay). Zero PCM retention, zero capture.
internal sealed class WaveMeter:Border
{
    internal const int BarCount=28;
    internal const double Decay=0.7;
    internal const double SilenceFloor=0.015;
    const double MinBarHeight=4;
    const double MaxBarHeight=26;

    readonly double[] bars=new double[BarCount];
    readonly byte[] sources=new byte[BarCount]; // 0 = idle/silent, 1 = remote, 2 = mic
    readonly Border[] visuals=new Border[BarCount];
    double remoteEnv,micEnv;
    bool active;

    internal IReadOnlyList<double> Bars=>bars;
    internal IReadOnlyList<byte> Sources=>sources;
    internal double MaxBar=>bars.Length==0?0:bars.Max();
    internal bool IsActive=>active;

    internal WaveMeter(){
        Height=34;
        MinWidth=130;
        CornerRadius=new(10);
        Padding=new(8,3,8,3);
        VerticalAlignment=VerticalAlignment.Center;
        AutomationProperties.SetName(this,"Audio activity waveform");
        SetResourceReference(BackgroundProperty,"Well");

        var grid=new Grid{VerticalAlignment=VerticalAlignment.Center,Height=MaxBarHeight};
        for(int i=0;i<BarCount;i++){
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
            var bar=new Border{
                Width=3,
                Height=MinBarHeight,
                CornerRadius=new(1.5),
                HorizontalAlignment=HorizontalAlignment.Center,
                VerticalAlignment=VerticalAlignment.Center,
                Opacity=0.36
            };
            bar.SetResourceReference(BackgroundProperty,"Muted");
            Grid.SetColumn(bar,i);
            grid.Children.Add(bar);
            visuals[i]=bar;
        }
        Child=grid;
    }

    internal void Step(bool isActive,double remotePeak,double micPeak){
        if(!isActive){
            Clear();
            return;
        }
        active=true;
        double r=double.IsFinite(remotePeak)?Math.Clamp(remotePeak,0,1):0;
        double m=double.IsFinite(micPeak)?Math.Clamp(micPeak,0,1):0;
        remoteEnv=Math.Max(r,remoteEnv*Decay);
        micEnv=Math.Max(m,micEnv*Decay);
        if(remoteEnv<SilenceFloor) remoteEnv=0;
        if(micEnv<SilenceFloor) micEnv=0;

        for(int i=0;i<BarCount-1;i++){
            bars[i]=bars[i+1];
            sources[i]=sources[i+1];
        }
        double amp=Math.Max(remoteEnv,micEnv);
        if(amp<SilenceFloor){
            bars[BarCount-1]=0;
            sources[BarCount-1]=0;
        }else{
            bars[BarCount-1]=amp;
            sources[BarCount-1]=remoteEnv>=micEnv?(byte)1:(byte)2;
        }
        Render();
    }

    internal void Clear(){
        bool dirty=active || remoteEnv>0 || micEnv>0 || bars.Any(b=>b>0);
        active=false;
        remoteEnv=0;
        micEnv=0;
        if(dirty){
            Array.Clear(bars);
            Array.Clear(sources);
            Render();
        }
    }

    void Render(){
        for(int i=0;i<BarCount;i++){
            double amp=active?bars[i]:0;
            byte src=active?sources[i]:(byte)0;
            var bar=visuals[i];
            bar.Height=MinBarHeight+amp*(MaxBarHeight-MinBarHeight);
            if(src==0 || amp<SilenceFloor){
                bar.SetResourceReference(BackgroundProperty,"Muted");
                bar.Opacity=0.36;
            }else{
                bar.SetResourceReference(BackgroundProperty,src==1?"Blue":"Green");
                bar.Opacity=0.92;
            }
        }
    }
}
