using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Flow.Core;
using Flow.Desktop;

internal static class Program
{
    static readonly Dictionary<string,object?> result=[];
    [STAThread]
    static int Main(string[] args)
    {
        var dir=Path.GetFullPath(args[0]); Directory.CreateDirectory(dir);
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var source=XDocument.Load(Path.Combine(AppContext.BaseDirectory,"QA-App.xaml")).Root!;
        var ns=source.Name.Namespace;
        app.Resources=(ResourceDictionary)XamlReader.Parse(new XElement(ns+"ResourceDictionary",source.Attributes().Where(a=>a.IsNamespaceDeclaration),source.Element(ns+"Application.Resources")!.Elements()).ToString());
        if(args.Length==2 && args[1]=="--startup")
        {
            app.Dispatcher.BeginInvoke(async ()=>
            {
                try
                {
                    var cases=new List<object>();result["cases"]=cases;
                    for(int attempt=0;attempt<4;attempt++)await CheckStartup(dir,attempt!=0,cases);
                    result["ok"]=true;
                }catch(Exception e){result["ok"]=false;result["error"]=e.ToString();}
                finally
                {
                    File.WriteAllText(Path.Combine(dir,"startup_results.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
                    app.Shutdown(Equals(result["ok"],true)?0:1);
                }
            },DispatcherPriority.ApplicationIdle);
            return app.Run();
        }
        app.Dispatcher.BeginInvoke(async ()=>
        {
            var path=Path.Combine(dir,"private-rules-"+Guid.NewGuid().ToString("N")+".json");var store=new RuleFile(path);MainWindow? w=null;
            try
            {
                result["elevated"]=new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
                Require(Equals(result["elevated"],false),"requires normal user");
                var exe=Environment.ProcessPath!;store.Save([new(exe,1024,137*1024)]);
                var ctor=typeof(MainWindow).GetConstructor(BindingFlags.Instance|BindingFlags.NonPublic,null,[typeof(AccessMode),typeof(RuleFile)],null)!;
                w=(MainWindow)ctor.Invoke([AccessMode.Proxy,store]);w.Width=860;w.Height=w.MinHeight;w.ShowActivated=false;w.ShowInTaskbar=false;w.Show();
                var grid=(DataGrid)w.FindName("Apps");var save=(Button)w.FindName("SaveButton");var down=(TextBox)w.FindName("DownLimit");var up=(TextBox)w.FindName("UpLimit");
                var refresh=(DispatcherTimer)typeof(MainWindow).GetField("timer",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(w)!;
                await Wait(()=>refresh.IsEnabled && ((Button)w.FindName("PauseButton")).IsEnabled && grid.Items.Cast<AppRow>().Any(x=>x.Path.Equals(exe,StringComparison.OrdinalIgnoreCase)));
                var item=grid.Items.Cast<AppRow>().First(x=>x.Path.Equals(exe,StringComparison.OrdinalIgnoreCase));
                grid.SelectedItem=item;grid.ScrollIntoView(item);w.UpdateLayout();await Task.Delay(40);
                var client=(FrameworkElement)w.Content;
                var savedBounds=save.TransformToAncestor(client).TransformBounds(new Rect(save.RenderSize));
                result["windowWidth"]=w.ActualWidth;result["clientSize"]=new[]{client.ActualWidth,client.ActualHeight};
                result["saveBounds"]=new[]{savedBounds.Left,savedBounds.Top,savedBounds.Right,savedBounds.Bottom};
                Require(new Rect(client.RenderSize).Contains(savedBounds)&&save.IsVisible&&save.IsEnabled,"save button clipped at minimum window size");
                var proxy=(ProxyEngine)typeof(MainWindow).GetField("proxy",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(w)!;
                var evidence=new List<object>(); result["presets"]=evidence;
                foreach(int rate in new[]{512,1024,5120})
                {
                    var preset=Desc<Button>((DependencyObject)w.FindName("PresetBox")).Single(x=>x.Tag?.ToString()==rate.ToString());
                    long previous=store.Load()[exe].Download;
                    Click(preset);await w.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                    result["lastClick"]=new {rate,down=down.Text,up=up.Text,selected=(grid.SelectedItem as AppRow)?.Name,previous,persisted=store.Load()[exe].Download,enabled=preset.IsEnabled,focused=down.IsFocused};
                    Require(down.Text==rate.ToString()&&up.Text=="137"&&store.Load()[exe].Download==previous,"preset changed upload or persisted before saving");
                    Click(save);await Wait(()=>store.Load()[exe].Download==rate*1024L&&save.IsEnabled);
                    Require(store.Load()[exe].Upload==137*1024,"upload changed on commit");
                    double actual=await Measure(proxy.Port,rate);
                    evidence.Add(new {targetKiBps=rate,uploadFieldKiBps=137,savedBytesPerSec=store.Load()[exe].Download,measuredKiBps=Math.Round(actual,1)});
                    Require(actual>rate*.7&&actual<rate*1.38,"throughput deviates from applied preset");
                }
                // Check the widest common formatter output inside both actual data-grid cells.
                refresh.Stop();
                ((TextBox)w.FindName("SearchBox")).Text=item.Name;
                grid.ScrollIntoView(item);w.UpdateLayout();
                item.Up=item.Down="1023.99 KiB/s";item.Refresh();
                await w.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);w.UpdateLayout();
                var cells=grid.Columns.OfType<DataGridTextColumn>().Select(x=>x.GetCellContent(item)).OfType<TextBlock>().Where(x=>x.Text=="1023.99 KiB/s").ToArray();
                result["textCells"]=grid.Columns.OfType<DataGridTextColumn>().Select(x=>new {column=x.Header?.ToString(),kind=x.GetCellContent(item)?.GetType().Name,text=(x.GetCellContent(item) as TextBlock)?.Text}).ToArray();
                Require(cells.Length==2,"both rate cells must be realized");
                var metrics=new List<object>();result["cells"]=metrics;
                foreach(var tb in cells)
                {
                    var size=new FormattedText(tb.Text,CultureInfo.CurrentCulture,tb.FlowDirection,new Typeface(tb.FontFamily,tb.FontStyle,tb.FontWeight,tb.FontStretch),tb.FontSize,tb.Foreground,VisualTreeHelper.GetDpi(tb).PixelsPerDip);
                    Rect inGrid=tb.TransformToAncestor(grid).TransformBounds(new Rect(tb.RenderSize));
                    double room=tb.ActualWidth-tb.Padding.Left-tb.Padding.Right;
                    metrics.Add(new{sample=tb.Text,textWidth=Math.Round(size.WidthIncludingTrailingWhitespace,1),availableWidth=Math.Round(room,1),cellRight=inGrid.Right,gridWidth=grid.ActualWidth});
                    Require(room>=size.WidthIncludingTrailingWhitespace-.2&&inGrid.Right<=grid.ActualWidth+.1,"rate cell clipped");
                }
                result["ok"]=true;
            }catch(Exception ex){result["ok"]=false;result["error"]=ex.ToString();}
            finally
            {
                if(w!=null){w.Close();await Wait(()=>!w.IsVisible);}
                if(File.Exists(path))File.Delete(path);
                File.WriteAllText(Path.Combine(dir,"preset_results.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
                app.Shutdown(Equals(result["ok"],true)?0:1);
            }
        },DispatcherPriority.ApplicationIdle);
        return app.Run();
    }

    static async Task CheckStartup(string dir,bool selectEarly,List<object> cases)
    {
        string file=Path.Combine(dir,"startup-"+Guid.NewGuid().ToString("N")+".json");
        var store=new RuleFile(file);string exe=Environment.ProcessPath!;
        store.Save([new(exe,0,0)]);
        var ctor=typeof(MainWindow).GetConstructor(BindingFlags.Instance|BindingFlags.NonPublic,null,[typeof(AccessMode),typeof(RuleFile)],null)!;
        var w=(MainWindow)ctor.Invoke([AccessMode.Proxy,store]);
        var grid=(DataGrid)w.FindName("Apps");
        var timer=(DispatcherTimer)typeof(MainWindow).GetField("timer",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(w)!;
        bool selectedBeforeTimer=false;
        try
        {
            w.ShowActivated=false;w.ShowInTaskbar=false;
            w.Loaded+=(_,_)=>{
                if(!selectEarly)return;
                var target=grid.Items.Cast<AppRow>().Single(row=>row.Path.Equals(exe,StringComparison.OrdinalIgnoreCase));
                selectedBeforeTimer=!timer.IsEnabled;
                grid.CurrentCell=new DataGridCellInfo(target,grid.Columns[0]);
                grid.SelectedItem=target;
            };
            w.Show();await Wait(()=>timer.IsEnabled);
            await w.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            string actual=(grid.SelectedItem as AppRow)?.Name??"";
            string expected=selectEarly?Path.GetFileName(exe):"msedge.exe";
            cases.Add(new{selectEarly,selectedBeforeTimer,expected,actual});
            Require(actual.Equals(expected,StringComparison.OrdinalIgnoreCase)&&(!selectEarly||selectedBeforeTimer),"startup selection regression");
        }
        finally {w.Close();await Wait(()=>!w.IsVisible);File.Delete(file);}
    }

    static async Task<double> Measure(int proxyPort,int kib)
    {
        using var token=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var origin=new TcpListener(IPAddress.Loopback,0);origin.Start();
        using var client=new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback,proxyPort,token.Token);
        int dest=((IPEndPoint)origin.LocalEndpoint).Port;
        var stream=client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{dest} HTTP/1.1\r\nHost: 127.0.0.1:{dest}\r\n\r\n"),token.Token);
        List<byte> head=[]; var b=new byte[1];
        while(head.Count<=1024)
        {
            await stream.ReadExactlyAsync(b,token.Token);head.Add(b[0]);
            if(head.Count>=4 && head[^4]==13&&head[^3]==10&&head[^2]==13&&head[^1]==10)break;
        }
        Require(Encoding.ASCII.GetString(head.ToArray()).Contains(" 200 "),"CONNECT failed");
        using var peer=await origin.AcceptTcpClientAsync(token.Token);
        byte[] payload=new byte[kib*2048];
        var clock=Stopwatch.StartNew();
        var writing=peer.GetStream().WriteAsync(payload,token.Token);
        await stream.ReadExactlyAsync(payload,token.Token);await writing;
        return payload.Length/1024d/clock.Elapsed.TotalSeconds;
    }

    static void Click(Button button)
    {
        if(!button.IsEnabled)throw new Exception("button disabled");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
    }
    static void Require(bool value,string message){if(!value)throw new InvalidOperationException(message);}
    static async Task Wait(Func<bool> fn){var t=Stopwatch.StartNew();while(!fn()){if(t.Elapsed.TotalSeconds>12)throw new TimeoutException();await Task.Delay(30);}}
    static IEnumerable<T> Desc<T>(DependencyObject obj) where T:DependencyObject
    {for(int i=0;i<VisualTreeHelper.GetChildrenCount(obj);i++){var child=VisualTreeHelper.GetChild(obj,i);if(child is T t)yield return t;foreach(var x in Desc<T>(child))yield return x;}}
}
