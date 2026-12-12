using System.Diagnostics;
using System.Globalization;

using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace Flow.Desktop;

public sealed class RatePlot : FrameworkElement
{
    readonly record struct Sample(double Time,DateTime WallTime,double Download,double Upload);
    readonly List<Sample> samples=[];
    static readonly Typeface Labels=new(new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),FontStyles.Normal,FontWeights.Normal,FontStretches.Normal);
    readonly Dictionary<(string, double), FormattedText> labels = new();
    Brush Text = Brushes.Gray, Down = Brushes.OrangeRed, Up = Brushes.RoyalBlue, Back = Brushes.White;
    readonly Brush Fore=Brushes.White, TipBack=new SolidColorBrush(Color.FromRgb(24,34,54));
    Pen DownLine=null!, UpLine=null!, Grid=null!;
    readonly Pen Cross=Stroke(Brushes.SlateGray,.9), TipEdge=Stroke(Brushes.SlateGray,.6);
    Brush DownFill=null!,UpFill=null!;
    int seconds=60;
    double lastActivity = double.NegativeInfinity;
    double dpi;
    bool hasCurve;

    public void ApplyPalette()
    {
        Brush Get(string name, Brush fallback) => TryFindResource(name) as Brush ?? fallback;
        Text=Get("Slate",Brushes.Gray);
        Down=Get("DownLine",Brushes.OrangeRed);
        Up=Get("UpLine",Brushes.RoyalBlue);
        Back=Get("Panel",Brushes.White);
        DownLine=Stroke(Down,2.1);
        UpLine=Stroke(Up,1.8);
        DownFill=Fill(((SolidColorBrush)Down).Color,65);
        UpFill=Fill(((SolidColorBrush)Up).Color,42);
        Grid=new Pen(Get("GridLine",Brushes.LightGray),1){DashStyle=new DashStyle(new[]{3d,4d},0)};
        Grid.Freeze();
        labels.Clear();
        InvalidateVisual();
    }
    static Pen Stroke(Brush brush,double width)
    {
        var pen=new Pen(brush,width){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round,LineJoin=PenLineJoin.Round};
        pen.Freeze();return pen;
    }
    public void SetRange(int duration)
    {
        seconds=duration;
        AutomationProperties.SetName(this,$"最近 {seconds/60} 分钟的下载与上传速度");
        InvalidateVisual();
    }
    Point? pointer;
    Rect plot;

    public RatePlot()
    {
        SnapsToDevicePixels=true;
        ApplyPalette(); SetRange(60);
        MouseMove+=(_,e)=>{
            var next=e.GetPosition(this);
            if(pointer is Point current && Math.Abs(next.X-current.X)<.8 && plot.Contains(next)==plot.Contains(current))return;
            pointer=next;
            if(lastActivity>=Now-seconds) InvalidateVisual();
        };
        MouseLeave+=(_,_)=>{pointer=null;if(lastActivity>=Now-seconds)InvalidateVisual();};
    }
    public void Update(double down,double up)
    {
        double now=(double)Stopwatch.GetTimestamp()/Stopwatch.Frequency;
        AddSample(now,DateTime.Now,down,up);
    }
    void AddSample(double stamp,DateTime wall,double down,double up)
    {
        if (!double.IsFinite(down)||!double.IsFinite(up)) return;
        while(samples.Count>0 && samples[0].Time<stamp-900) samples.RemoveAt(0);
        if(down>0 || up>0) lastActivity=stamp;
        samples.Add(new(stamp,wall,Math.Max(0,down),Math.Max(0,up)));
        if(hasCurve || lastActivity>=stamp-seconds-3) InvalidateVisual();
    }
    public void Reset() { samples.Clear();pointer=null;lastActivity=double.NegativeInfinity;InvalidateVisual(); }
    static double Now => (double)Stopwatch.GetTimestamp()/Stopwatch.Frequency;
    static Brush Fill(Color color,byte alpha)
    {
        var fill=new LinearGradientBrush(Color.FromArgb(alpha,color.R,color.G,color.B),Color.FromArgb(0,color.R,color.G,color.B),new Point(0,0),new Point(0,1));
        fill.Freeze();return fill;
    }
    FormattedText Label(string value,Brush brush,double size=10.5)
    {
        if(brush==Text && labels.TryGetValue((value,size),out var label)) return label;
        var result=new FormattedText(value,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,Labels,size,brush,dpi);
        if(brush==Text) labels[(value,size)]=result;
        return result;
    }
    static string Ago(int delta) => delta==0 ? "现在" : delta<60 ? $"-{delta} s" : delta%60==0 ? $"-{delta/60} min" : $"-{delta/60}:{delta%60:00}";
    protected override void OnRender(DrawingContext dc)
    {
        double scale=VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if(dpi!=scale){ dpi=scale; labels.Clear(); }
        var bounds=new Rect(RenderSize);
        dc.DrawRectangle(Back,null,bounds);
        if (bounds.Width<8||bounds.Height<8) return;
        bool compact=bounds.Width<160||bounds.Height<66;
        double left=compact?2:bounds.Width<280?58:78, bottom=compact?3:22;
        plot=new Rect(left,compact?2:9,Math.Max(1,bounds.Width-left-(compact?2:8)),Math.Max(1,bounds.Height-bottom-(compact?2:9)));
        double end=Now;
        int begin=samples.Count;
        double highest=0;
        while(begin>0 && samples[begin-1].Time>=end-seconds)
        {
            var sample=samples[--begin];
            highest=Math.Max(highest,Math.Max(sample.Download,sample.Upload));
        }
        var window=System.Runtime.InteropServices.CollectionsMarshal.AsSpan(samples)[begin..];
        double top=Math.Pow(2,Math.Ceiling(Math.Log2(Math.Max(1024,highest))));
        if(!double.IsFinite(top)) top=double.MaxValue;
        for (int i=0;i<=2;i++)
        {
            double y=plot.Bottom-plot.Height*i/2;
            dc.DrawLine(Grid,new(plot.Left,y),new(plot.Right,y));
            if (!compact)
            {
                var text=Label(i==0?"0":ShortRate(top*(i/2d)),Text);
                dc.DrawText(text,new(plot.Left-8-text.Width,Math.Clamp(y-text.Height/2,0,bounds.Height-text.Height)));
            }
        }
        int divisions=seconds>60 && plot.Width>=380?5:plot.Width>=410?4:2;
        for (int i=0;i<=divisions;i++)
        {
            double x=plot.Left+plot.Width*i/divisions;
            if (i>0 && i<divisions) dc.DrawLine(Grid,new(x,plot.Top),new(x,plot.Bottom));
            if(!compact)
            {
                int delta=seconds*(divisions-i)/divisions;
                var time=Label(Ago(delta),Text);
                var at=i==0?x:i==divisions?x-time.Width:x-time.Width/2;
                dc.DrawText(time,new(at,plot.Bottom+5));
            }
        }
        hasCurve=highest>0;
        if(!hasCurve) return;
        Point At(Sample s,bool download)=>new(plot.Right-(end-s.Time)*plot.Width/seconds,plot.Bottom-((download?s.Download:s.Upload)/top)*plot.Height);
        var segments=new List<(int Start,int Count)>();
        int start=0;
        for(int i=1;i<=window.Length;i++)
            if(i==window.Length||window[i].Time-window[i-1].Time>3.5){segments.Add((start,i-start));start=i;}
        dc.PushClip(new RectangleGeometry(new(plot.X-2,plot.Y-2,plot.Width+4,plot.Height+4)));
        foreach(bool download in new[]{true,false})
        {
            var pen=download?DownLine:UpLine;var fill=download?DownFill:UpFill;
            foreach(var segment in segments)
            {
                var first=At(window[segment.Start],download);
                var line=new StreamGeometry();var area=new StreamGeometry();
                using(var outline=line.Open())using(var shading=area.Open())
                {
                    outline.BeginFigure(first,false,false);
                    shading.BeginFigure(new(first.X,plot.Bottom),true,true);shading.LineTo(first,false,false);
                    var p=first;
                    for(int n=1;n<segment.Count;n++){p=At(window[segment.Start+n],download);outline.LineTo(p,true,false);shading.LineTo(p,false,false);}
                    shading.LineTo(new(p.X,plot.Bottom),false,false);
                }
                if(segment.Count>1){dc.DrawGeometry(fill,null,area);dc.DrawGeometry(null,pen,line);}
                else dc.DrawEllipse(pen.Brush,null,first,1.4,1.4);
            }
            var latest=At(window[^1],download);
            if(!compact && (download?window[^1].Download:window[^1].Upload)>0) dc.DrawEllipse(pen.Brush,null,latest,2.3,2.3);
        }
        dc.Pop();
        if(!compact && pointer is Point hover && plot.Contains(hover))
        {
            double at=end-(plot.Right-hover.X)*seconds/plot.Width;
            var nearest=window[^1];
            foreach(var sample in window) if(Math.Abs(sample.Time-at)<Math.Abs(nearest.Time-at)) nearest=sample;
            if(Math.Abs(nearest.Time-at)<=2.5)
            {
                var dp=At(nearest,true);var up=At(nearest,false);
                dc.DrawLine(Cross,new(dp.X,plot.Top),new(dp.X,plot.Bottom));
                dc.DrawEllipse(Down,Stroke(Back,1.1),dp,3.3,3.3);
                dc.DrawEllipse(Up,Stroke(Back,1.1),up,3.1,3.1);
                DrawTooltip(dc,nearest,dp.X,bounds);
            }
        }
    }
    void DrawTooltip(DrawingContext dc,Sample sample,double x,Rect bounds)
    {
        var stamp=Label(sample.WallTime.ToString("HH:mm:ss",CultureInfo.InvariantCulture),Brushes.LightSteelBlue,10);
        var down=Label("↓ "+DesktopApps.Rate(sample.Download),Fore,10.5);
        var up=Label("↑ "+DesktopApps.Rate(sample.Upload),Fore,10.5);
        double w=Math.Max(100,Math.Max(down.Width,up.Width)+24);
        double lx=Math.Clamp(x+w+10<bounds.Right?x+10:x-w-10,2,Math.Max(2,bounds.Right-w-2));
        var box=new Rect(lx,plot.Top+3,w,53);
        dc.DrawRoundedRectangle(TipBack,TipEdge,box,4,4);
        dc.DrawText(stamp,new(lx+8,box.Top+3));
        dc.DrawEllipse(Down,null,new(lx+9,box.Top+25),2,2);
        dc.DrawEllipse(Up,null,new(lx+9,box.Top+40),2,2);
        dc.DrawText(down,new(lx+17,box.Top+18));dc.DrawText(up,new(lx+17,box.Top+33));
    }
    static string ShortRate(double n)
    {
        if(n>=1073741824)return (n/1073741824).ToString("0.#",CultureInfo.InvariantCulture)+" GiB/s";
        if(n>=1048576)return (n/1048576).ToString("0.#",CultureInfo.InvariantCulture)+" MiB/s";
        return (n/1024).ToString("0.#",CultureInfo.InvariantCulture)+" KiB/s";
    }
}
