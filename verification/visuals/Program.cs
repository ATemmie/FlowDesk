using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Flow.Desktop;

namespace Flow.Desktop
{
    internal static class DesktopApps { public static string Rate(double n)=>$"{n/1024:0.0} KiB/s"; }
}
internal static class Program
{
    [STAThread] static void Main(string[] args)
    {
        var root=new Grid{Width=680,Height=316,Background=new SolidColorBrush(Color.FromRgb(27,29,32))};
        root.RowDefinitions.Add(new RowDefinition{Height=new GridLength(130)});
        root.RowDefinitions.Add(new RowDefinition());
        var hero=new Border{Width=300,Height=130,HorizontalAlignment=HorizontalAlignment.Left,Padding=new Thickness(5),Background=new SolidColorBrush(Color.FromRgb(255,104,61)),Child=new SignalKnot()};
        root.Children.Add(hero);
        var rate=new RatePlot{Margin=new Thickness(12)};
        root.Children.Add(rate);Grid.SetRow(rate,1);
        var inject=typeof(RatePlot).GetMethod("AddSample",BindingFlags.Instance|BindingFlags.NonPublic)!;
        var timer=Stopwatch.StartNew();double stamp=(double)Stopwatch.GetTimestamp()/Stopwatch.Frequency;
        for(int i=0;i<60;i++)
        {
            double d=(Math.Sin(i*.21)+1)*500000+(i>32&&i<44?900000:0);
            double u=(Math.Sin(i*.39+.78)+1)*220000;
            inject.Invoke(rate,new object[]{stamp-59+i,DateTime.Now.AddSeconds(i-59),d,u});
        }
        root.Measure(new Size(680,316));root.Arrange(new Rect(0,0,680,316));root.UpdateLayout();
        var bmp=new RenderTargetBitmap(680,316,96,96,PixelFormats.Pbgra32);bmp.Render(root);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
        using var output=File.Create(args[0]);png.Save(output);
        rate.Reset();rate.Update(0,0);
        Console.WriteLine("Native geometry and test-only chart rendered in "+timer.ElapsedMilliseconds+" ms.");
    }
}
