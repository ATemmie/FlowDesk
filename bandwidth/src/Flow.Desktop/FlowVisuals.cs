using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace Flow.Desktop;

public sealed class SignalKnot : FrameworkElement
{
    // A closed trefoil cable. The cross-sections follow a local moving frame;
    // each visible surface patch carries its own engraving and depth.
    readonly record struct Vertex(Vector3 Position, Vector3 Normal, Point Screen);
    readonly record struct Patch(int Ring, int Side, float Depth);
    static readonly Lazy<DrawingImage> Illustration = new(CreateIllustration);

    public SignalKnot() => IsHitTestVisible = false;

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 1 || ActualHeight < 1) return;
        var image = Illustration.Value;
        double factor = Math.Min(ActualWidth / image.Width, ActualHeight / image.Height);
        double width = image.Width * factor, height = image.Height * factor;
        dc.DrawImage(image, new Rect((ActualWidth-width)/2, (ActualHeight-height)/2, width, height));
    }

    static Vector3 Curve(float t)
    {
        float radial = 1 + .47f * MathF.Cos(3*t);
        return new(radial*MathF.Cos(2*t), radial*MathF.Sin(2*t), .57f*MathF.Sin(3*t));
    }

    static DrawingImage CreateIllustration()
    {
        const int rings = 168, sides = 32;
        var vertices = new Vertex[rings, sides];
        var visible = new List<Patch>(rings*sides/2);
        var camera = Matrix4x4.CreateRotationZ(.33f) * Matrix4x4.CreateRotationX(.64f)
                   * Matrix4x4.CreateRotationY(-.35f) * Matrix4x4.CreateRotationZ(.13f);
        for (int i=0; i<rings; i++)
        {
            float t = MathF.Tau*i/rings;
            var center = Curve(t);
            var tangent = Vector3.Normalize(Curve(t+.001f)-Curve(t-.001f));
            var lateral = Vector3.Normalize(Vector3.Cross(tangent, Vector3.UnitZ));
            var vertical = Vector3.Normalize(Vector3.Cross(tangent, lateral));
            for (int j=0; j<sides; j++)
            {
                float a = MathF.Tau*j/sides;
                var normal = lateral*MathF.Cos(a) + vertical*MathF.Sin(a);
                var position = Vector3.Transform(center + .193f*normal,camera);
                var viewNormal = Vector3.TransformNormal(normal,camera);
                float perspective = 1/(1-.055f*position.Z);
                vertices[i,j] = new(position,viewNormal,new(108*position.X*perspective,-89*position.Y*perspective));
            }
        }
        for (int i=0; i<rings; i++)
        for (int j=0; j<sides; j++)
        {
            var a=vertices[i,j]; var opposite=vertices[(i+1)%rings,(j+1)%sides];
            if (a.Normal.Z+opposite.Normal.Z >= -.16f)
                visible.Add(new(i,j,(a.Position.Z+opposite.Position.Z)/2));
        }
        visible.Sort((a,b)=>a.Depth.CompareTo(b.Depth));
        var light=Vector3.Normalize(new Vector3(-.55f,.7f,.75f));
        var half=Vector3.Normalize(light+Vector3.UnitZ);
        const int levels=48;
        var bodies=new SolidColorBrush[levels];
        var seams=new Pen[levels];
        var ribs=new Pen[levels];
        for (int k=0;k<levels;k++)
        {
            double t=(double)k/(levels-1);
            bodies[k]=Ink(Blend(Color.FromRgb(22,24,27), Color.FromRgb(230,226,217), Math.Pow(t,1.45)));
            // Slightly overlapping same-tone faces suppress pixel-wide seams at all DPIs.
            seams[k]=Stroke(bodies[k],.37);
            ribs[k]=Stroke(Ink(Blend(Color.FromRgb(35,37,42),Color.FromRgb(255,238,219), Math.Pow(t,.7))),.88);
        }
        var thread=Stroke(Ink(Color.FromArgb(72,43,28,29)),.36);
        var group=new DrawingGroup();
        using (var d=group.Open())
        foreach (var patch in visible)
        {
            int i=patch.Ring, j=patch.Side, ni=(i+1)%rings, nj=(j+1)%sides;
            var a=vertices[i,j]; var b=vertices[ni,j]; var c=vertices[ni,nj]; var e=vertices[i,nj];
            var n=Vector3.Normalize(a.Normal+c.Normal);
            float matte=Math.Max(0,Vector3.Dot(n,light));
            float shine=MathF.Pow(Math.Max(0,Vector3.Dot(n,half)),17);
            var reflection=Vector3.Reflect(-Vector3.UnitZ,n);
            float strip=MathF.Exp(-MathF.Pow((reflection.X+.38f)/.18f,2));
            double surface=Math.Min(1,.035+.43*matte+.39*strip+.25*shine);
            int shade=(int)Math.Clamp(Math.Round((levels-1)*surface),0,levels-1);
            var face=new StreamGeometry();
            using (var path=face.Open())
            {
                path.BeginFigure(a.Screen,true,true);path.LineTo(b.Screen,true,false);
                path.LineTo(c.Screen,true,false);path.LineTo(e.Screen,true,false);
            }
            face.Freeze();
            d.DrawGeometry(bodies[shade],seams[shade],face);
            d.DrawLine(ribs[shade],a.Screen,e.Screen);
            if(j%4==0) d.DrawLine(thread,a.Screen,b.Screen);
        }
        group.Freeze();
        var image=new DrawingImage(group);image.Freeze();return image;
    }

    static Color Blend(Color from, Color to, double amount)
    {
        byte Channel(int a,int b)=>(byte)Math.Round(a+(b-a)*amount);
        return Color.FromRgb(Channel(from.R,to.R),Channel(from.G,to.G),Channel(from.B,to.B));
    }
    internal static SolidColorBrush Ink(Color color) { var brush=new SolidColorBrush(color);brush.Freeze();return brush; }
    internal static Pen Stroke(Brush brush,double width)
    {
        var pen=new Pen(brush,width){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round,LineJoin=PenLineJoin.Round};
        pen.Freeze();return pen;
    }
}

public sealed class RatePlot : FrameworkElement
{
    readonly record struct Sample(double Time,DateTime WallTime,double Download,double Upload);
    readonly List<Sample> samples=[];
    static readonly Typeface Labels=new(new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),FontStyles.Normal,FontWeights.Normal,FontStretches.Normal);
    static readonly SolidColorBrush Back=Paint(27,29,32), Text=Paint(154,161,171), Fore=Paint(240,242,246);
    static readonly SolidColorBrush Down=Paint(255,119,77), Up=Paint(147,194,244), TipBack=Paint(43,47,53);
    static readonly Pen DownLine=SignalKnot.Stroke(Down,1.9),UpLine=SignalKnot.Stroke(Up,1.55);
    static readonly Pen Grid=GridPen(), Cross=SignalKnot.Stroke(Paint(121,128,137),.8), TipEdge=SignalKnot.Stroke(Paint(83,88,95),.8);
    static readonly Brush DownFill=Fill(255,116,74,48),UpFill=Fill(149,194,247,26);
    Point? pointer;
    Rect plot;

    public RatePlot()
    {
        SnapsToDevicePixels=true;
        AutomationProperties.SetName(this,"最近六十秒的实际下载和上传速度");
        MouseMove+=(_,e)=>{pointer=e.GetPosition(this);InvalidateVisual();};
        MouseLeave+=(_,_)=>{pointer=null;InvalidateVisual();};
    }
    public void Update(double down,double up)
    {
        double now=(double)Stopwatch.GetTimestamp()/Stopwatch.Frequency;
        AddSample(now,DateTime.Now,down,up);
    }
    void AddSample(double stamp,DateTime wall,double down,double up)
    {
        if (!double.IsFinite(down)||!double.IsFinite(up)) return;
        samples.RemoveAll(s=>s.Time<stamp-60);
        samples.Add(new(stamp,wall,Math.Max(0,down),Math.Max(0,up)));
        InvalidateVisual();
    }
    public void Reset() { samples.Clear();pointer=null;InvalidateVisual(); }
    static SolidColorBrush Paint(byte r,byte g,byte b)=>SignalKnot.Ink(Color.FromRgb(r,g,b));
    static Brush Fill(byte r,byte g,byte b,byte alpha)
    {
        var fill=new LinearGradientBrush(Color.FromArgb(alpha,r,g,b),Color.FromArgb(0,r,g,b),new Point(0,0),new Point(0,1));
        fill.Freeze();return fill;
    }
    static Pen GridPen()
    {
        var p=new Pen(Paint(77,81,87),.65){DashStyle=new DashStyle(new[]{2d,5d},0)};p.Freeze();return p;
    }
    FormattedText Label(string value,Brush brush,double size=10)
        =>new(value,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,Labels,size,brush,VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext dc)
    {
        var bounds=new Rect(RenderSize);
        dc.DrawRectangle(Back,null,bounds);
        if (bounds.Width<8||bounds.Height<8) return;
        bool compact=bounds.Width<160||bounds.Height<66;
        double left=compact?2:bounds.Width<280?47:58, bottom=compact?3:22;
        plot=new Rect(left,compact?2:9,Math.Max(1,bounds.Width-left-(compact?2:8)),Math.Max(1,bounds.Height-bottom-(compact?2:9)));
        double end=(double)Stopwatch.GetTimestamp()/Stopwatch.Frequency;
        var window=samples.Where(s=>s.Time>=end-60).ToArray();
        double highest=window.Select(s=>Math.Max(s.Download,s.Upload)).DefaultIfEmpty(0).Max();
        double top=Math.Pow(2,Math.Ceiling(Math.Log2(Math.Max(1024,highest))));
        if(!double.IsFinite(top)) top=double.MaxValue;
        for (int i=0;i<=2;i++)
        {
            double y=plot.Bottom-plot.Height*i/2;
            dc.DrawLine(Grid,new(plot.Left,y),new(plot.Right,y));
            if (!compact)
            {
                var text=Label(i==0?"0":ShortRate(top*(i/2d)),Text,9);
                dc.DrawText(text,new(plot.Left-8-text.Width,Math.Clamp(y-text.Height/2,0,bounds.Height-text.Height)));
            }
        }
        int divisions=plot.Width>=410?4:2;
        for (int i=0;i<=divisions;i++)
        {
            double x=plot.Left+plot.Width*i/divisions;
            if (i>0 && i<divisions) dc.DrawLine(Grid,new(x,plot.Top),new(x,plot.Bottom));
            if(!compact)
            {
                int seconds=60*(divisions-i)/divisions;
                var time=Label(seconds==0?"现在":"−"+seconds+" s",Text,9);
                var at=i==0?x:i==divisions?x-time.Width:x-time.Width/2;
                dc.DrawText(time,new(at,plot.Bottom+5));
            }
        }
        if(window.Length==0) return;
        Point At(Sample s,bool download)=>new(plot.Right-(end-s.Time)*plot.Width/60,plot.Bottom-((download?s.Download:s.Upload)/top)*plot.Height);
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
            double at=end-(plot.Right-hover.X)*60/plot.Width;
            var nearest=window.MinBy(s=>Math.Abs(s.Time-at));
            if(Math.Abs(nearest.Time-at)<=2.5)
            {
                var dp=At(nearest,true);var up=At(nearest,false);
                dc.DrawLine(Cross,new(dp.X,plot.Top),new(dp.X,plot.Bottom));
                dc.DrawEllipse(Down,SignalKnot.Stroke(Back,1.1),dp,3.3,3.3);
                dc.DrawEllipse(Up,SignalKnot.Stroke(Back,1.1),up,3.1,3.1);
                DrawTooltip(dc,nearest,dp.X,bounds);
            }
        }
    }
    void DrawTooltip(DrawingContext dc,Sample sample,double x,Rect bounds)
    {
        var stamp=Label(sample.WallTime.ToString("HH:mm:ss",CultureInfo.InvariantCulture),Text,9);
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
