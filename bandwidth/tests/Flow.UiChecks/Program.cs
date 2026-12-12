using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Markup;
using System.Windows.Interop;
using System.Xml.Linq;
using Flow.Core;
using Flow.Desktop;

static class Program
{
    static readonly Dictionary<string, object> results = [];

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length is < 1 or > 2) return 2;
        string root = Path.GetFullPath(args[0]);
        bool showcase = args.Length == 2 && args[1] == "--showcase";
        Directory.CreateDirectory(root);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // Reuse the app's actual XAML without running its singleton startup or touching user settings.
        var source = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "QA-App.xaml")).Root!;
        var ns = source.Name.Namespace;
        var resources = new XElement(ns + "ResourceDictionary",
            source.Attributes().Where(a => a.IsNamespaceDeclaration),
            source.Element(ns + "Application.Resources")!.Elements());
        app.Resources = (ResourceDictionary)XamlReader.Parse(resources.ToString());
        app.Dispatcher.BeginInvoke(async () =>
        {
            int code = 0;
            try { if (showcase) await Showcase(root); else await RunChecks(root); }
            catch (Exception ex) { results["error"] = ex.ToString(); Console.Error.WriteLine(ex); code = 1; }
            finally
            {
                var json = JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(Path.Combine(root, showcase?"showcase_results.json":"ui_results.json"), json);
                Console.WriteLine(json);
                app.Shutdown(code);
            }
        }, DispatcherPriority.ApplicationIdle);
        return app.Run();
    }

    static T Find<T>(Window w, string id) where T : FrameworkElement =>
        w.FindName(id) as T ?? throw new InvalidOperationException($"Missing {id}");

    static async Task Wait(Func<bool> condition, string reason, int seconds = 10)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed.TotalSeconds > seconds) throw new TimeoutException(reason);
            await Task.Delay(35);
        }
    }

    static void Check(bool assertion, string why)
    {
        if (!assertion) throw new InvalidOperationException(why);
    }

    static async Task Click(Window w, string name)
    {
        var button = Find<Button>(w, name);
        Check(button.IsEnabled && button.IsVisible, $"{name} is not enabled or visible");
        button.BringIntoView();
        var provider = (IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!;
        provider.Invoke();
        await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    static void Type(Window w, string name, string value)
    {
        var box = Find<TextBox>(w, name);
        var provider = (IValueProvider)new TextBoxAutomationPeer(box).GetPattern(PatternInterface.Value)!;
        provider.SetValue(value);
    }

    static async Task<MainWindow> Open(RuleFile store)
    {
        var ctor = typeof(MainWindow).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null, [typeof(AccessMode), typeof(RuleFile)], modifiers: null)!;
        var w = (MainWindow)ctor.Invoke([AccessMode.Proxy, store]);
        w.ShowActivated = false;
        w.ShowInTaskbar = false;
        w.Show();
        await Wait(() => Find<DataGrid>(w, "Apps").SelectedItem is AppRow && Find<Button>(w, "PauseButton").IsEnabled,
            "The startup proxy or the browser selection did not become ready");
        return w;
    }

    static async Task Close(Window w)
    {
        w.Close();
        await Wait(() => !w.IsVisible, "Window did not close");
    }

    static async Task Render(Window window, string path)
    {
        window.UpdateLayout();
        var frames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        void OnRender(object? sender,EventArgs args) { if(++count>=2) frames.TrySetResult(); }
        CompositionTarget.Rendering += OnRender;
        try
        {
            window.InvalidateVisual();
            await frames.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { CompositionTarget.Rendering -= OnRender; }
        window.UpdateLayout();
        // This is the client-size top-level AdornerDecorator, so margins and the entire
        // window are preserved. Render the live visual, independently of DWM's cached HWND bitmap.
        var surface=(FrameworkElement)VisualTreeHelper.GetChild(window,0);
        var dpi=VisualTreeHelper.GetDpi(surface);
        var bitmap=new RenderTargetBitmap((int)Math.Ceiling(surface.ActualWidth*dpi.DpiScaleX),
            (int)Math.Ceiling(surface.ActualHeight*dpi.DpiScaleY),dpi.PixelsPerInchX,dpi.PixelsPerInchY,PixelFormats.Pbgra32);
        bitmap.Render(surface);
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file=File.Create(path);
        encoder.Save(file);
    }

    static async Task<JsonElement> CurlTraffic(string root, string endpoint, int kib, string direction = "download", string runner = "curl")
    {
        var start = new ProcessStartInfo("python") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var a in new[] { Path.Combine(root, "transfer_probe.py"), "run", "--runners", runner,
            "--directions", direction, "--connections", "2", "--kib", kib.ToString(), "--proxy", endpoint })
            start.ArgumentList.Add(a);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Unable to start curl probe");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(35));
        Check(child.ExitCode == 0, await stderr);
        using var json = JsonDocument.Parse(await stdout);
        return json.RootElement.GetProperty("measurements").EnumerateArray()
            .Single(row => row.GetProperty("route").GetString() == "proxy").Clone();
    }

    static async Task<JsonElement> EdgeTraffic(string root, string endpoint)
    {
        var start = new ProcessStartInfo("python") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(root,"showcase_edge.py"));
        start.ArgumentList.Add(endpoint);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Edge test");
        Task<string> stdout = child.StandardOutput.ReadToEndAsync(), stderr = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(80));
        Check(child.ExitCode == 0, await stderr);
        using var json = JsonDocument.Parse(await stdout);
        return json.RootElement.Clone();
    }

    static async Task Showcase(string root)
    {
        var outDir = Directory.CreateDirectory(Path.Combine(root,"ui-showcase")).FullName;
        var store = new RuleFile(Path.Combine(outDir, $"rules-{Guid.NewGuid():N}", "rules.json"));
        var w = await Open(store);
        try
        {
            var grid = Find<DataGrid>(w,"Apps");
            var edge = grid.Items.OfType<AppRow>().Single(r=>r.Name.Equals("msedge.exe",StringComparison.OrdinalIgnoreCase));
            await Render(w,Path.Combine(outDir,"01-home.png"));
            string endpoint="";
            async Task Dialog()
            {
                await Wait(()=>Application.Current.Windows.OfType<AccessWindow>().Any(x=>x.IsVisible),"Access window");
                var modal=Application.Current.Windows.OfType<AccessWindow>().Single(x=>x.IsVisible);
                try
                {
                    endpoint=Find<TextBox>(modal,"EndpointText").Text;
                    await Render(modal,Path.Combine(outDir,"05-access.png"));
                }
                finally { modal.Close(); }
            }
            var dialog=Dialog();
            await Click(w,"AccessButton");
            await dialog;
            Check(endpoint.StartsWith("http://127.0.0.1:"),"No local test endpoint");
            await CurlTraffic(root,endpoint,128);
            var pythonWarmup=await CurlTraffic(root,endpoint,128,"download","python");
            string pythonPath=pythonWarmup.GetProperty("executable").GetString()!;
            await Wait(()=>grid.Items.OfType<AppRow>().Any(r=>r.Name.Equals("curl.exe",StringComparison.OrdinalIgnoreCase)),"Curl was not recognized");
            var curl=grid.Items.OfType<AppRow>().Single(r=>r.Name.Equals("curl.exe",StringComparison.OrdinalIgnoreCase));
            await Wait(()=>grid.Items.OfType<AppRow>().Any(r=>r.Path.Equals(pythonPath,StringComparison.OrdinalIgnoreCase)),"Python was not recognized");
            var secondary=grid.Items.OfType<AppRow>().Single(r=>r.Path.Equals(pythonPath,StringComparison.OrdinalIgnoreCase));
            async Task<JsonElement> RoundTrip()
            {
                var download=await CurlTraffic(root,endpoint,2048);
                var upload=await CurlTraffic(root,endpoint,2048,"upload");
                return JsonSerializer.SerializeToElement(new{download,upload});
            }
            async Task Apply(AppRow app,int down,int up)
            {
                grid.SelectedItem=app;
                Type(w,"DownLimit",down.ToString());
                Type(w,"UpLimit",up.ToString());
                await Click(w,"SaveButton");
                await Wait(()=>store.Load().TryGetValue(app.Path,out var v) && v.Download==down*1024L && v.Upload==up*1024L,"Rule commit");
            }
            var samples=new List<object>();
            var clock=Stopwatch.StartNew();
            async Task CaptureTask(string label,Func<Task<JsonElement>> transfer,int delayMs)
            {
                await Task.Delay(delayMs);
                double start=clock.Elapsed.TotalSeconds;
                var result=await transfer();
                samples.Add(new{label,startSeconds=Math.Round(start,2),finishSeconds=Math.Round(clock.Elapsed.TotalSeconds,2),result});
            }
            await Apply(secondary,256,220);
            await Apply(curl,640,384);
            await Task.WhenAll(
                CaptureTask("curl initial GET and POST",RoundTrip,0),
                CaptureTask("Python initial download",()=>CurlTraffic(root,endpoint,512,"download","python"),3100),
                CaptureTask("Python initial upload",()=>CurlTraffic(root,endpoint,512,"upload","python"),9200));
            await Task.Delay(1400);
            await Apply(secondary,640,192);
            await Apply(curl,1024,512);
            await Task.WhenAll(
                CaptureTask("curl second GET and POST",RoundTrip,0),
                CaptureTask("Python second download",()=>CurlTraffic(root,endpoint,1536,"download","python"),3300));
            await Task.Delay(1300);
            await Apply(secondary,448,128);
            await Apply(curl,640,384);
            var finish=Task.WhenAll(
                CaptureTask("curl final download",()=>CurlTraffic(root,endpoint,4096),0),
                CaptureTask("curl final upload",()=>CurlTraffic(root,endpoint,3072,"upload"),0),
                CaptureTask("Python final upload",()=>CurlTraffic(root,endpoint,512,"upload","python"),400),
                CaptureTask("Python final download",()=>CurlTraffic(root,endpoint,1024,"download","python"),2400));
            await Task.Delay(6800);
            await Wait(()=>curl.DownBytes>120000 && curl.UpBytes>80000,"Selected curl never reached simultaneous bidirectional traffic",8);
            Check(clock.Elapsed.TotalSeconds>=30 && !finish.IsCompleted,"Expected sustained live traffic at screenshot time");
            grid.SelectedItem=curl;
            await Render(w,Path.Combine(outDir,"02-live-traffic.png"));
            await Click(w,"ThemeButton");
            await Render(w,Path.Combine(outDir,"06-dark.png"));
            await Click(w,"ThemeButton");
            Type(w,"DownLimit","832");
            Find<TextBox>(w,"DownLimit").Focus();
            Find<TextBox>(w,"DownLimit").SelectAll();
            await Render(w,Path.Combine(outDir,"03-editing.png"));
            w.Width=w.MinWidth; w.Height=w.MinHeight;
            await w.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
            await Render(w,Path.Combine(outDir,"04-narrow.png"));
            results["secondsAlreadyMeasuredWhenCaptured"]=Math.Round(clock.Elapsed.TotalSeconds,1);
            results["selectedAtCapture"]=new { curl.Name,curl.Down,curl.Up };
            await finish;
            results["streams"]=samples;
            results["passed"]=true;
        }
        finally { await Close(w); }
    }

    static async Task RunChecks(string root)
    {
        var store = new RuleFile(Path.Combine(root, $"ui-rules-{Guid.NewGuid():N}", "rules.json"));
        var w = await Open(store);
        var grid = Find<DataGrid>(w, "Apps");
        var browser = (AppRow)grid.SelectedItem!;
        string label() => Find<TextBlock>(w, "Notice").Text;
        await Render(w, Path.Combine(root, "ui-initial.png"));
        results["initial"] = new { browser.Name, WindowWidth = w.ActualWidth, WindowHeight = w.ActualHeight,
            Font = w.FontFamily.Source, Background = w.Background?.ToString() };
        string endpoint = "";
        async Task VerifyDialog()
        {
            await Wait(() => Application.Current.Windows.OfType<AccessWindow>().Any(x => x.IsVisible), "Access settings not shown");
            var modal = Application.Current.Windows.OfType<AccessWindow>().Single(x => x.IsVisible);
            try
            {
                endpoint = Find<TextBox>(modal, "EndpointText").Text;
                Check(Uri.TryCreate(endpoint, UriKind.Absolute, out var address) &&
                    address.Host == "127.0.0.1" && address.Port > 0, "Invalid displayed proxy endpoint");
                Check(Find<RadioButton>(modal, "Proxy").IsChecked == true, "Current connection mode not shown");
                Check(Find<RadioButton>(modal, "SystemMode").IsEnabled == InstalledService.Available,
                    "Installed service availability did not match the mode selector");
                await Render(modal, Path.Combine(root, "ui-access.png"));
            }
            finally { modal.Close(); }
        }
        var dialogCheck = VerifyDialog();
        await Click(w, "AccessButton");
        await dialogCheck;
        results["accessSettings"] = true;

        Type(w, "SearchBox", "no-such-flow-ui-application");
        await Wait(() => grid.Items.Count == 0, "Search did not filter");
        Check(!Find<StackPanel>(w, "Editor").IsEnabled, "Editor remained enabled without a selection");
        Type(w, "SearchBox", browser.Name[..Math.Min(4, browser.Name.Length)].ToUpperInvariant());
        await Wait(() => grid.Items.Contains(browser), "Case-insensitive search did not find browser");
        Type(w, "SearchBox", "");
        grid.SelectedItem = browser;
        await Wait(() => Find<StackPanel>(w, "Editor").IsEnabled, "Rule editor did not follow selection");
        results["search"] = true;

        var showAll = Find<CheckBox>(w, "ShowAll");
        int pinned = grid.Items.Count;
        showAll.IsChecked = true;
        await Wait(() => grid.Items.Count > pinned, "All-process filter did not reveal active processes");
        showAll.IsChecked = false;
        grid.SelectedItem = browser;
        var down = Find<TextBox>(w, "DownLimit");
        var up = Find<TextBox>(w, "UpLimit");
        string fractional = 321.5m.ToString(CultureInfo.CurrentCulture);
        Type(w, "DownLimit", fractional);
        Type(w, "UpLimit", "128");
        Find<RadioButton>(w,"Mib").IsChecked=true;
        Check(decimal.Parse(down.Text,CultureInfo.CurrentCulture)*1024==321.5m && decimal.Parse(up.Text,CultureInfo.CurrentCulture)*1024==128,"Unit conversion lost information");
        Find<RadioButton>(w,"Kib").IsChecked=true;
        Check(down.Text==fractional && up.Text=="128","Round trip changed values");
        Type(w,"UpLimit","19");
        await Click(w,"QuickUpload");
        await Click(w,"QuickDownload");
        Check(up.Text=="128" && down.Text=="5120" && store.Load().Count==0,"Presets committed prematurely");
        await Click(w,"ResetEdit");
        Check(down.Text=="" && up.Text=="","Cannot discard pending inputs");
        Type(w,"UpLimit","128");
        Type(w,"DownLimit",fractional);
        grid.SelectedItem=grid.Items.OfType<AppRow>().First(r=>r!=browser);
        grid.SelectedItem=browser;
        Check(down.Text==fractional && up.Text=="128","Draft lost after switching rows");
        Type(w,"SearchBox","no-such-flow-ui-application");
        await Render(w,Path.Combine(root,"ui-empty.png"));
        await Click(w,"ClearSearch");
        grid.SelectedItem=browser;
        Check(down.Text==fractional && up.Text=="128","Draft lost after filtering");
        Find<RadioButton>(w,"Range300").IsChecked=true;
        await Click(w,"ThemeButton");
        await Render(w,Path.Combine(root,"ui-dark.png"));
        Check(w.Background?.ToString()=="#FF10151F","Dark theme not applied");
        await Click(w,"ThemeButton");
        Check(w.Background?.ToString()=="#FFF2F5F9","Light theme not restored");
        Find<RadioButton>(w,"Range900").IsChecked=true;
        Find<RadioButton>(w,"Range60").IsChecked=true;
        results["unitsDraftsPresetsTheme"]=true;
        await Task.Delay(4350); // The real application refreshes its process list every four ticks.
        Check(down.Text == fractional && up.Text == "128" && grid.SelectedItem == browser,
            "Background refresh reset unsaved input or selection");
        results["pendingEditsSurviveProcessRefresh"] = true;
        await Click(w, "SaveButton");
        await Wait(() => store.Load().TryGetValue(browser.Path, out var r) &&
            r.Download == (long)(321.5m * 1024) && r.Upload == 128 * 1024, "Rule persistence");
        await Wait(()=>Find<Button>(w,"SaveButton").IsEnabled,"Rule editor did not reenable");
        var rulesOnly=Find<CheckBox>(w,"RulesOnly");
        rulesOnly.IsChecked=true;
        Check(grid.Items.Count==1 && grid.Items.Contains(browser) && showAll.IsChecked==false,"Saved-only filter");
        rulesOnly.IsChecked=false;
        grid.SelectedItem=browser;
        results["filterByRules"]=true;
        results["saved"] = store.Load()[browser.Path];
        await Render(w, Path.Combine(root, "ui-editor.png"));

        w.Width = w.MinWidth; w.Height = w.MinHeight;
        await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Render(w, Path.Combine(root, "ui-editor-narrow.png"));
        results["narrowWidth"] = w.ActualWidth;
        w.Width = 1120; w.Height = 740;
        Type(w, "DownLimit", "-1");
        await Click(w, "SaveButton");
        await Wait(() => label().Contains("操作未完成"), "Invalid input was not explained");
        Check(store.Load()[browser.Path].Download == (long)(321.5m * 1024), "Invalid input altered saved rule");
        Type(w, "DownLimit", fractional);
        results["invalidInputSafe"] = true;

        await Click(w, "PauseButton");
        await Wait(() => Equals(Find<Button>(w, "PauseButton").Content, "恢复规则"), "Pause did not apply");
        Type(w, "UpLimit", "64");
        await Click(w, "SaveButton");
        await Wait(() => label().Contains("恢复规则后生效"), "Rule edits while paused were not saved");
        await Click(w, "PauseButton");
        await Wait(() => Equals(Find<Button>(w, "PauseButton").Content, "暂停规则"), "Resume did not apply");
        results["pauseResumeAndEdit"] = true;

        await Click(w, "TestButton");
        await Wait(() => Find<Button>(w, "TestButton").IsEnabled, "Local diagnostic did not finish", 22);
        Check(label().Contains("测速通过"), "Local diagnostic: " + label());
        results["guiSpeedTest"] = label();

        await CurlTraffic(root, endpoint, 256);
        await Wait(() => grid.Items.OfType<AppRow>().Any(r => r.Name.Equals("curl.exe", StringComparison.OrdinalIgnoreCase)),
            "New traffic-producing application was not listed");
        var curl = grid.Items.OfType<AppRow>().Single(r => r.Name.Equals("curl.exe", StringComparison.OrdinalIgnoreCase));
        grid.SelectedItem = curl;
        Type(w, "DownLimit", "256");
        Type(w, "UpLimit", "128");
        await Click(w, "SaveButton");
        var live = CurlTraffic(root, endpoint, 1024);
        await Wait(() => curl.Down.Contains("KiB/s") && !live.IsCompleted, "No live traffic appeared in data grid");
        await Task.Delay(1400);
        await Render(w, Path.Combine(root, "ui-live.png"));
        var capped = await live;
        double actual = capped.GetProperty("aggregate_KiB_s").GetDouble();
        Check(actual is > 210 and < 305, $"GUI-applied 256 KiB/s cap measured {actual}");
        results["actualGuiLimitedCurl"] = capped;
        await Click(w, "RemoveButton");
        await Close(w);

        var reopened = await Open(store);
        Check(Find<TextBox>(reopened, "DownLimit").Text == fractional && Find<TextBox>(reopened, "UpLimit").Text == "64",
            "Reopening the UI did not restore the saved rules");
        await Click(reopened, "RemoveButton");
        await Wait(() => store.Load().Count == 0, "Removing a rule did not persist");
        await Wait(()=>Find<Button>(reopened,"SaveButton").IsEnabled,"Remove did not finish");
        Check(Find<TextBox>(reopened, "DownLimit").Text == "" && !Find<Button>(reopened, "RemoveButton").IsEnabled,
            "Editor did not reflect rule removal");
        await Click(reopened,"UndoRemove");
        await Wait(()=>store.Load().ContainsKey(browser.Path) && Find<Button>(reopened,"SaveButton").IsEnabled,"Undo remove did not persist");
        Check(store.Load()[browser.Path].Upload==64*1024,"Undo lost upload cap");
        await Click(reopened,"RemoveButton");
        await Wait(()=>store.Load().Count==0 && Find<Button>(reopened,"SaveButton").IsEnabled,"Second remove failed");
        results["undoRemove"]=true;
        await Close(reopened);
        results["reopenRemoveClose"] = true;
        results["passed"] = true;
    }
}
