using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using Flow.Core;
using Flow.Desktop;

static class Program
{
    const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly Dictionary<string, object> results = [];
    static readonly JsonSerializerOptions format = new() { WriteIndented = true };
    static readonly Process process = Process.GetCurrentProcess();
    static double Median(IEnumerable<double> values) => Math.Round(values.Order().ElementAt(values.Count() / 2), 3);
    static async Task Settle(Window w)
    {
        await w.Dispatcher.InvokeAsync(() => w.UpdateLayout(), DispatcherPriority.ApplicationIdle);
    }
    static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > 15000)
                throw new TimeoutException("Timed out waiting for UI");
            await Task.Delay(3);
        }
    }
    static async Task Run(string[] args, double dispatcherStartupMs)
    {
        results["dispatcherStartupMs"] = dispatcherStartupMs;
        string isolated = Path.Combine(AppContext.BaseDirectory,"fixtures",Guid.NewGuid().ToString("N"));
        var store = new RuleFile(Path.Combine(isolated,"rules.json"));
        int n = args.Length>1 ? int.Parse(args[1]) : 0;
        if(n>0) store.Save(Enumerable.Range(1,n).Select(i=>new AppLimit(Path.Combine(isolated,$"Fixture-{i}.exe"),524288,131072)));
        results["syntheticRules"] = n;
        var ctor = typeof(MainWindow).GetConstructor(Private, null, [typeof(AccessMode), typeof(RuleFile)], null)!;
        long bytes = GC.GetTotalAllocatedBytes(true);
        var load = Stopwatch.StartNew();
        MainWindow w = (MainWindow)ctor.Invoke([AccessMode.Proxy, store]);
        var grid = (DataGrid)w.FindName("Apps");
        var search = (TextBox)w.FindName("SearchBox");
        var showAll = (CheckBox)w.FindName("ShowAll");
        var refresh = typeof(MainWindow).GetMethod("RefreshProcesses", Private)!;
        var timer = (DispatcherTimer)typeof(MainWindow).GetField("timer", Private)!.GetValue(w)!;
        w.ShowActivated=false;
        w.ShowInTaskbar=false;
        w.WindowStartupLocation=WindowStartupLocation.Manual;
        w.Left=-20000; w.Top=-20000;
        w.Width=1200; w.Height=790;
        w.Show();
        try
        {
            await Until(()=>grid.SelectedItem is AppRow && timer.IsEnabled && grid.Items.OfType<AppRow>().Any(r=>r.Processes>0));
            await Settle(w);
            results["windowToListMs"]=Math.Round(load.Elapsed.TotalMilliseconds,2);
            results["windowToListBytes"]=GC.GetTotalAllocatedBytes(true)-bytes;
            results["initialRows"]=grid.Items.Count;
            showAll.IsChecked=true;
            await Settle(w);
            int count=grid.Items.Count;
            if(count<10+n)throw new Exception($"Insufficient processes: {count}");
            results["allRows"]=count;
            if(!args.Contains("--quick"))
            {
                int ticks=0;
                void OnTick(object? sender,EventArgs e) => ticks++;
                timer.Tick+=OnTick;
                await Task.Delay(1000);
                ticks=0;
                bytes=GC.GetTotalAllocatedBytes(true);
                var cpu=process.TotalProcessorTime;
                var span=Stopwatch.StartNew();
                await Task.Delay(13000);
                await Settle(w);
                timer.Tick-=OnTick;
                results["idleSeconds"]=Math.Round(span.Elapsed.TotalSeconds,3);
                results["idleCpuMs"]=Math.Round((process.TotalProcessorTime-cpu).TotalMilliseconds,2);
                results["idleBytes"]=GC.GetTotalAllocatedBytes(true)-bytes;
                results["ticks"]=ticks;
            }
            timer.Stop();
            await Task.Delay(250);
            double[] ms=new double[15], alloc=new double[15];
            for(int i=-3;i<ms.Length;i++)
            {
                bytes=GC.GetTotalAllocatedBytes(true);
                var span=Stopwatch.StartNew();
                await (Task)refresh.Invoke(w,null)!;
                await Settle(w);
                if(i>=0)
                {
                    ms[i]=span.Elapsed.TotalMilliseconds;
                    alloc[i]=GC.GetTotalAllocatedBytes(true)-bytes;
                }
                await Task.Delay(50);
            }
            results["refreshMs"]=Median(ms);
            results["refreshBytes"]=Median(alloc);
            results["refreshSamples"]=ms.ToArray();
            count=grid.Items.Count;
            var expected=grid.Items.OfType<AppRow>().Where(r=>r.Path.Contains("edge",StringComparison.OrdinalIgnoreCase)||r.DisplayName.Contains("edge",StringComparison.OrdinalIgnoreCase)).ToHashSet();
            if(expected.Count==0 || expected.Count==count)throw new Exception("Need Edge process in fixture");
            for(int i=-3;i<ms.Length;i++)
            {
                bytes=GC.GetTotalAllocatedBytes(true);
                var span=Stopwatch.StartNew();
                search.Text="edge";
                await Until(()=>grid.Items.Count==expected.Count);
                await Settle(w);
                if (!expected.SetEquals(grid.Items.OfType<AppRow>()))throw new Exception("Incorrect results");
                search.Clear();
                await Until(()=>grid.Items.Count==count);
                await Settle(w);
                if(i>=0)
                {
                    ms[i]=span.Elapsed.TotalMilliseconds;
                    alloc[i]=GC.GetTotalAllocatedBytes(true)-bytes;
                }
                await Task.Delay(50);
            }
            results["edgeRows"]=expected.Count;
            results["filterAndClearMs"]=Median(ms);
            results["filterAndClearBytes"]=Median(alloc);
            results["filterAndClearSamples"]=ms;
        }
        finally
        {
            w.Close(); await Until(()=>!w.IsVisible);
        }
    }
    [STAThread]
    static int Main(string[] args)
    {
        var init=Stopwatch.StartNew();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var x = XDocument.Load(Path.Combine(AppContext.BaseDirectory,"QA-App.xaml")).Root!;
        var ns=x.Name.Namespace;
        var dict=new XElement(ns+"ResourceDictionary",x.Attributes().Where(a=>a.IsNamespaceDeclaration),x.Element(ns+"Application.Resources")!.Elements());
        app.Resources=(ResourceDictionary)XamlReader.Parse(dict.ToString());
        app.Dispatcher.BeginInvoke(async () =>
        {
            int code=0;
            try { await Run(args,init.Elapsed.TotalMilliseconds); }
            catch(Exception ex){results["error"]=ex.ToString();code=1;}
            finally
            {
                string output=JsonSerializer.Serialize(results, format);
                Console.WriteLine(output);
                File.WriteAllText(args[0],output);
                app.Shutdown(code);
            }
        },DispatcherPriority.ApplicationIdle);
        return app.Run();
    }
}
