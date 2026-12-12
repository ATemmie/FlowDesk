using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Flow.Core;
using Microsoft.Win32;

namespace Flow.Desktop;

public partial class MainWindow : Window
{
    readonly ProxyEngine proxy = new(WebRequest.GetSystemWebProxy());
    readonly InstalledService service = new();
    readonly SystemMeter meter = new();
    SystemProxyLease? lease;
    (bool Usable,string Reason)? serviceStatus;
    readonly NativeUpload upload = new();
    readonly RuleFile file;
    readonly Dictionary<string,AppRow> byPath = new(StringComparer.OrdinalIgnoreCase);
    readonly VisibleRows rows = new();
    readonly Dictionary<string,(long Download,long Upload)> previous = new(StringComparer.OrdinalIgnoreCase);
    Dictionary<string,AppLimit> rules = new(StringComparer.OrdinalIgnoreCase);
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    readonly CancellationTokenSource lifetime = new();
    readonly string? browser = DesktopApps.Browser();
    AccessMode mode;
    bool paused, started, busy, closing, allowClose, refreshing, storeUnreadable;
    long lastTick = Stopwatch.GetTimestamp();
    int ticks;
    string? highlighted;
    public MainWindow(AccessMode startMode) : this(startMode, new RuleFile(Path.Combine(DesktopApps.Data, "rules.json")))
    {
        themePath=Path.Combine(DesktopApps.Data,"appearance.txt");
        try { if(File.Exists(themePath) && File.ReadAllText(themePath).Trim()=="dark") SetTheme(true); }
        catch(IOException) { }
        catch(UnauthorizedAccessException) { }
    }
    internal MainWindow(AccessMode startMode, RuleFile store)
    {
        file = store;
        InitializeComponent();
        Width=Math.Min(Width,SystemParameters.WorkArea.Width);
        Height=Math.Min(Height,SystemParameters.WorkArea.Height);
        SourceInitialized+=(_,_)=>Caption();
        StateChanged+=async (_,_)=>{ if(!closing && WindowState!=WindowState.Minimized && timer.IsEnabled) await RefreshProcesses(); };
        SizeChanged+=(_,_)=>ArrangeConsole();
        ArrangeConsole();
        Apps.ItemsSource = rows;
        Apps.MouseLeave+=(_,_)=>{ if(orderPending && !closing) Refilter(); };
        try { rules = file.Load(); } catch (Exception ex) { storeUnreadable = true; Notice.Text = "读取规则失败。原文件已保留。 " + ex.Message; }
        if (browser != null) Row(browser).Pinned = true;
        if (SteamAccess.FindExecutable() is string steam) Row(steam).Pinned=true;
        foreach (var rule in rules.Values) Row(rule.Path).Limit = rule;
        Refilter();
        Loaded += async (_, _) =>
        {
            await Perform(async () => { await Activate(startMode); if (!storeUnreadable) Notice.Text = mode == AccessMode.Proxy ? "选择应用设置上限，按 Ctrl+K 搜索程序。" : "已切换连接方式。"; });
            if (closing) return;
            await RefreshProcesses();
            if (closing) return;
            if(Apps.SelectedItem==null && browser!=null && byPath.TryGetValue(browser,out var row) && rows.Contains(row))
            {
                Apps.SelectedItem=row;
                Apps.ScrollIntoView(row);
            }
            timer.Start();
        };
        timer.Tick += Tick;
        Closing += ClosingWindow;
        State();
    }
    async Task Commit(string path, AppLimit? next)
    {
        if (storeUnreadable) throw new InvalidOperationException("原有规则文件无法读取。请先备份检查规则文件。");
        var copy=new Dictionary<string,AppLimit>(rules,StringComparer.OrdinalIgnoreCase);
        if (next==null || (next.Upload==0 && next.Download==0)) copy.Remove(path);
        else copy[path]=next.Validate();
        await ApplyNative(copy.Values,lifetime.Token);
        try { await Task.Run(()=>file.Save(copy.Values)); }
        catch
        {
            await ApplyNative(rules.Values,CancellationToken.None);
            throw;
        }
        removed=copy.ContainsKey(path)?null:rules.GetValueOrDefault(path);
        UndoRemove.Visibility=removed!=null?Visibility.Visible:Visibility.Collapsed;
        UndoRemove.ToolTip=removed==null?null:"恢复 "+Path.GetFileName(removed.Path)+" 的规则";
        rules=copy; proxy.SetRules(rules.Values);
        if(mode==AccessMode.Upload && next!=null && drafts.TryGetValue(path,out var pending) && pending.Down!=FormatLimit(next.Download,pending.MiB))
            drafts[path]=(pending.Down,FormatLimit(next.Upload,pending.MiB),pending.MiB);
        else drafts.Remove(path);
        var r=Row(path); r.Limit=rules.GetValueOrDefault(path); r.Pinned=true; r.Refresh(); Refilter(); if(Apps.SelectedItem==r) BindEditor();
    }
    Task ApplyNative(IEnumerable<AppLimit> value,CancellationToken token) => !started || paused ? Task.CompletedTask : mode switch
    {
        AccessMode.Upload=>upload.ApplyAsync(value,token),
        AccessMode.System=>service.ApplyAsync(value,token),
        _=>Task.CompletedTask
    };
    void Steam_Click(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not AppRow r || !SteamAccess.IsClient(r.Path)) return;
        try{string hint=SteamAccess.DescribeTarget(Parse(DownLimit.Text)); SteamAccess.OpenDownloads(r.Path); Notice.Text=hint;}
        catch(Exception ex){Notice.Text=ex.Message;}
    }
    void Preset_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not Button {Tag:string value} || !DownLimit.IsEnabled) return;
        DownLimit.Text=Display(long.Parse(value,CultureInfo.InvariantCulture)*1024);
        DownLimit.Focus();
        DownLimit.SelectAll();
        Notice.Text="已填入下载上限，点击「应用规则」生效。";
    }
    void UploadPreset_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not Button {Tag:string value} || !UpLimit.IsEnabled) return;
        UpLimit.Text=Display(long.Parse(value,CultureInfo.InvariantCulture)*1024);
        UpLimit.Focus(); UpLimit.SelectAll();
        Notice.Text="已填入上传上限，点击「应用规则」生效。";
    }
    async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (Apps.SelectedItem is not AppRow r) return;
        await Perform(async () =>
        {
            var dl=mode==AccessMode.Upload ? r.Limit?.Download ?? 0 : Parse(DownLimit.Text);
            await Commit(r.Path,new(r.Path,dl,Parse(UpLimit.Text)));
            Notice.Text=!rules.ContainsKey(r.Path) ? $"{r.Name} 未设置上限。" : paused ? $"已保存 {r.Name} 的规则；恢复规则后生效。" : mode==AccessMode.Proxy ? $"已保存 {r.Name} 的规则；仅限经过本地代理的连接。" : $"已保存 {r.Name} 的规则。";
        });
    }
    async void Remove_Click(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not AppRow r) return;
        await Perform(async () => { await Commit(r.Path,null); Notice.Text=$"已移除 {r.Name} 的规则。"; });
    }
    void Add_Click(object sender,RoutedEventArgs e)
    {
        if(busy) return;
        var picker=new OpenFileDialog { Filter="应用程序 (*.exe)|*.exe", Title="选择要管理的应用程序", CheckFileExists=true };
        if(picker.ShowDialog(this)==true) FocusRow(picker.FileName);
    }
    void FocusRow(string path)
    {
        var r=Row(path); r.Pinned=true; RulesOnly.IsChecked=false; SearchBox.Clear(); Refilter(); Apps.SelectedItem=r; Apps.ScrollIntoView(r); BindEditor();
    }
    async void Browser_Click(object sender,RoutedEventArgs e)
    {
        if(browser==null) return;
        await Perform(async () =>
        {
            if(mode!=AccessMode.Proxy || !proxy.Running) throw new InvalidOperationException("请先启用浏览器与代理模式。");
            if(DesktopApps.IsAdmin) throw new InvalidOperationException("请重新以普通权限打开带宽台，再启动浏览器。");
            if(!rules.ContainsKey(browser) && drafts.ContainsKey(browser))
            {
                FocusRow(browser);
                Notice.Text="浏览器的上限尚未应用，请先应用规则或点击「还原」。";
                return;
            }
            if(!rules.ContainsKey(browser)) await Commit(browser,new(browser,1048576,0));
            FocusRow(browser); DesktopApps.LaunchBrowser(browser,proxy.Port);
            Notice.Text=paused ? "专用浏览器已打开。点击「恢复规则」开始限速。" : "专用浏览器已打开。调整右侧上限可立即影响正在传输的连接。";
        });
    }
    async Task Perform(Func<Task> action)
    {
        if(busy || closing) return;
        busy=true; State();
        try { await action(); }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested) { }
        catch(Exception ex) { Notice.Text="操作未完成。 " + ex.Message; }
        finally { busy=false; State(); if (closing) _ = Dispatcher.BeginInvoke(new Action(Close)); }
    }
    void SetModeHint()
    {
        BrowserHint.Text=mode switch
        {
            AccessMode.Upload=>"Windows QoS 仅限制上传。退出或暂停时自动撤回本工具的临时策略。",
            AccessMode.System=>"通过本机 NetLimiter 服务限制直接联网程序的下载和上传。",
            _ when lease!=null=>"已接入遵循 Windows 系统代理的新连接。",
            _ when DesktopApps.IsAdmin=>"在应用中手动设置以下代理地址。启动专用浏览器需要普通权限。",
            _ when compact=>"仅统计和限制经过代理的流量。",
            _=>"仅统计和限制经过代理的流量。可打开专用浏览器，或接入使用系统代理的应用。"
        };
    }
    void State()
    {
        if(started && mode==AccessMode.Proxy && !proxy.Running){started=false;Notice.Text="代理已停止，请在「连接方式」中重新启用。";}
        bool local=mode==AccessMode.Proxy;
        ModeTitle.Text=mode switch {AccessMode.Upload=>"Windows 上传",AccessMode.System=>"全局双向",_=>lease==null?"浏览器与代理":"日常应用"};
        ConnectActions.Visibility=local && !DesktopApps.IsAdmin ? Visibility.Visible:Visibility.Collapsed;
        AddressButton.Visibility=local && started?Visibility.Visible:Visibility.Collapsed;
        Address.Text=local && started?$"http://127.0.0.1:{proxy.Port}":"";
        WholeButton.Content=lease==null?"接入日常应用":"恢复系统代理";
        WholeButton.IsEnabled=!busy && started;
        Editor.IsEnabled=Apps.SelectedItem is AppRow && !busy && !storeUnreadable;
        PauseButton.IsEnabled=!busy && started;
        PauseButton.Content=paused?"恢复规则":"暂停规则";
        BrowserButton.IsEnabled=!busy && started && local && browser!=null && !DesktopApps.IsAdmin && !storeUnreadable;
        if(TestButton.IsEnabled) TestLabel.Text=local?"本机测速":"代理自测";
        SetModeHint();
        AccessButton.IsEnabled=AddButton.IsEnabled=UndoRemove.IsEnabled=!busy;
        SaveButton.IsEnabled=Editor.IsEnabled;
        RemoveButton.IsEnabled=Editor.IsEnabled && Apps.SelectedItem is AppRow {Limit:not null};
        bool meterFailed=started && !local && !meter.Active;
        StateTitle.Text=!started?"尚未启用":paused?"规则已暂停":meterFailed?"测量不可用":"正在监测";
        string color=!started || paused || meterFailed?"Slate":"LiveBrush";
        StatusLamp.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,color);
        StateTitle.SetResourceReference(TextBlock.ForegroundProperty,color);
        displayedConnections=proxy.Connections;
        StateDetail.Text=!started?"尚未接入":local?$"{displayedConnections} 个代理连接  ·  {(lease==null?"独立代理":"系统代理已接入")}":mode==AccessMode.Upload?$"{upload.AppliedCount} 条上传策略":$"{service.AppliedCount} 条服务规则";
        StateDetail.ToolTip=meterFailed?meter.Error:null;
    }
    async Task Activate(AccessMode target)
    {
        await Deactivate();
        mode=target; paused=false; proxy.Paused=false;
        proxy.SetRules(rules.Values);
        switch(mode)
        {
            case AccessMode.Proxy:
                try {proxy.Start();} catch(SocketException ex) when(ex.SocketErrorCode==SocketError.AddressAlreadyInUse) {proxy.Start(0);}
                break;
            case AccessMode.Upload:
                if(!NativeUpload.IsAdministrator) throw new InvalidOperationException("Windows 上传策略需要管理员权限。");
                await upload.ApplyAsync(rules.Values,lifetime.Token); break;
            case AccessMode.System:
                serviceStatus=await InstalledService.ProbeAsync(lifetime.Token);
                if(!serviceStatus.Value.Usable) throw new InvalidOperationException(serviceStatus.Value.Reason);
                await service.ApplyAsync(rules.Values,lifetime.Token); break;
        }
        if(mode!=AccessMode.Proxy) { meter.Start(); ShowAll.IsChecked=true; }
        started=true; previous.Clear();
        var counts=mode==AccessMode.Proxy?proxy.Traffic:meter.Traffic;
        foreach(var (path,counter) in counts) previous[path]=counter.Read();
        lastTick=Stopwatch.GetTimestamp(); BindEditor(); State(); UpdateTraffic();
    }
    async Task Deactivate()
    {
        await RestoreProxy();
        if(started && mode==AccessMode.Upload) await upload.ClearAsync();
        if(started && mode==AccessMode.System) await service.ClearAsync();
        await proxy.StopAsync(); await meter.DisposeAsync(); started=false;
        Plot.Reset();
        totalDown=totalUp=0;
        DownTotal.Text=UpTotal.Text=Volume(0);
        foreach(var r in byPath.Values){r.Down=r.Up="—";r.DownBytes=r.UpBytes=0;r.Seen=false;r.Refresh();}
        DownSpeed.Text=UpSpeed.Text="—";
        UpUnit.Text=DownUnit.Text="";
    }
    async void Access_Click(object sender,RoutedEventArgs e)
    {
        if(busy || closing) return;
        var dialog=new AccessWindow(mode,proxy.Port,serviceStatus?.Usable==true,serviceStatus?.Reason){Owner=this};
        if(InstalledService.Available && serviceStatus?.Usable!=true)
            dialog.Loaded+=async (_,_)=>{
                dialog.ShowAvailability(false,"正在检查本机 NetLimiter 服务和授权…");
                try
                {
                    serviceStatus=await InstalledService.ProbeAsync(lifetime.Token);
                    if(dialog.IsVisible) dialog.ShowAvailability(serviceStatus.Value.Usable,serviceStatus.Value.Reason);
                }
                catch(Exception ex){ if(dialog.IsVisible) dialog.ShowAvailability(false,ex.Message); }
            };
        if(dialog.ShowDialog()!=true) return;
        await SwitchTo(dialog.Selected);
    }
    async void Whole_Click(object sender,RoutedEventArgs e)
    {
        if(busy || mode!=AccessMode.Proxy || !proxy.Running) return;
        bool enable=lease==null;
        if(enable && MessageBox.Show(this,"带宽台将临时接管当前 Windows 用户的 HTTP / HTTPS 系统代理，并沿用原来的上游设置。支持系统代理的浏览器和应用会在新连接上使用你的规则。点击「恢复系统代理」或正常退出即可结束。","接入日常应用",MessageBoxButton.OKCancel,MessageBoxImage.Information)!=MessageBoxResult.OK) return;
        await Perform(async ()=>
        {
            if(!enable){await RestoreProxy(); Notice.Text="已结束日常应用接入。";return;}
            var pending=SystemProxyLease.Prepare();
            proxy.SetUpstream(pending.Upstream);
            try {await pending.AttachAsync(proxy.Port); lease=pending;}
            catch {await pending.DisposeAsync(); proxy.SetUpstream(WebRequest.GetSystemWebProxy()); throw;}
            ShowAll.IsChecked=true;
            Notice.Text="日常应用已接入。选中程序设置上限后，刷新网页或重新开始传输即可观察新连接。";
        });
    }
    async Task RestoreProxy()
    {
        if(lease==null) return;
        await lease.ReleaseAsync();
        await lease.DisposeAsync();
        lease=null; proxy.SetUpstream(WebRequest.GetSystemWebProxy());
    }
    async Task SwitchTo(AccessMode target)
    {
        if(busy) return;
        if(target==mode && started) return;
        if(target!=AccessMode.Proxy && !DesktopApps.IsAdmin)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=true,Verb="runas",Arguments=target==AccessMode.Upload?"--upload":"--system"})?.Dispose();
                Close();
            }
            catch(Win32Exception ex){Notice.Text=ex.NativeErrorCode==1223?"已取消管理员授权，当前连接方式继续运行。":ex.Message;}
            return;
        }
        await Perform(async () => { await Activate(target); Notice.Text="连接方式已更新。"; });
    }
    async void Pause_Click(object sender,RoutedEventArgs e) => await Perform(async () =>
    {
        bool next=!paused;
        if(mode==AccessMode.Upload){if(next) await upload.ClearAsync(); else await upload.ApplyAsync(rules.Values,lifetime.Token);}
        if(mode==AccessMode.System){if(next) await service.ClearAsync(); else await service.ApplyAsync(rules.Values,lifetime.Token);}
        proxy.Paused=paused=next; Notice.Text=paused?"本工具的规则已暂停。":"规则已恢复。";
    });
    async void Test_Click(object sender,RoutedEventArgs e)
    {
        TestLabel.Text="测速中…"; TestButton.IsEnabled=false; Notice.Text="正在本机通过独立代理测试真实收发速度…";
        try { using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); timeout.CancelAfter(TimeSpan.FromSeconds(15)); Notice.Text=await LocalCheck.RunAsync(timeout.Token); }
        catch(Exception ex){if(!closing) Notice.Text="本机测速未完成。 "+ex.Message;}
        finally{TestButton.IsEnabled=true; TestLabel.Text=mode==AccessMode.Proxy?"本机测速":"代理自测";}
    }
    async void ClosingWindow(object? sender,CancelEventArgs e)
    {
        if(allowClose) return;
        e.Cancel=true;
        if(!closing){closing=true; timer.Stop(); IsEnabled=false;}
        if(busy) return;
        busy=true;
        try { await RestoreProxy(); }
        catch(Exception ex) { busy=closing=false; IsEnabled=true; timer.Start(); Notice.Text="系统代理尚未恢复，带宽台继续运行。 "+ex.Message; return; }
        lifetime.Cancel();
        try{ await Deactivate(); await proxy.DisposeAsync(); await service.DisposeAsync(); await upload.DisposeAsync(); }
        catch(Exception ex){ MessageBox.Show(this,"退出时遇到问题。 "+ex.Message,"带宽台"); }
        finally{ allowClose=true; _ = Dispatcher.BeginInvoke(new Action(Close)); }
    }
}
