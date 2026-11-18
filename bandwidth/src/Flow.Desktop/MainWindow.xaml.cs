using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Runtime.InteropServices;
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
    readonly ObservableCollection<AppRow> rows = new();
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
    public MainWindow(AccessMode startMode) : this(startMode, new RuleFile(Path.Combine(DesktopApps.Data, "rules.json"))) { }
    internal MainWindow(AccessMode startMode, RuleFile store)
    {
        file = store;
        InitializeComponent();
        Width=Math.Min(Width,SystemParameters.WorkArea.Width);
        Height=Math.Min(Height,SystemParameters.WorkArea.Height);
        SourceInitialized+=(_,_)=>DarkCaption();
        SizeChanged+=(_,_)=>ArrangeConsole();
        ArrangeConsole();
        Apps.ItemsSource = rows;
        CollectionViewSource.GetDefaultView(rows).Filter = Accept;
        CollectionViewSource.GetDefaultView(rows).SortDescriptions.Add(new(nameof(AppRow.Activity),ListSortDirection.Descending));
        CollectionViewSource.GetDefaultView(rows).SortDescriptions.Add(new(nameof(AppRow.Connections),ListSortDirection.Descending));
        CollectionViewSource.GetDefaultView(rows).SortDescriptions.Add(new(nameof(AppRow.Name),ListSortDirection.Ascending));
        try { rules = file.Load(); } catch (Exception ex) { storeUnreadable = true; Notice.Text = "读取规则失败。原文件已保留。 " + ex.Message; }
        if (browser != null) Row(browser).Pinned = true;
        if (SteamAccess.FindExecutable() is string steam) Row(steam).Pinned=true;
        foreach (var rule in rules.Values) Row(rule.Path).Limit = rule;
        Loaded += async (_, _) =>
        {
            await Perform(async () => { await Activate(startMode); if (!storeUnreadable) Notice.Text = mode == AccessMode.Proxy ? "点击「打开限速浏览器」即可开始。其他软件的接入地址在「连接方式」中。" : "已切换连接方式。"; });
            if (closing) return;
            await RefreshProcesses();
            if (closing) return;
            if (Apps.SelectedItem == null && browser != null && byPath.TryGetValue(browser, out var row))
                Apps.SelectedItem = row;
            timer.Start();
        };
        timer.Tick += Tick;
        Closing += ClosingWindow;
        State();
    }
    void ArrangeConsole()
    {
        double w=ActualWidth>0?ActualWidth:Width, h=ActualHeight>0?ActualHeight:Height;
        bool narrow=w<1000, shortScreen=h<685;
        HeroSide.Width=EditorSide.Width=new GridLength(narrow?235:288);
        MetricWidth.Width=new GridLength(narrow?116:158);
        HeroRow.Height=new GridLength(shortScreen?158:206);
        HeaderRow.Height=new GridLength(shortScreen?53:66);
        FooterRow.Height=new GridLength(shortScreen?44:52);
        DownSpeed.FontSize=UpSpeed.FontSize=shortScreen?34:46;
        DownSpeed.LineHeight=UpSpeed.LineHeight=shortScreen?36:49;
        RootGrid.Margin=new Thickness(narrow?13:24,0,narrow?13:24,0);
        Sculpture.Width=narrow?137:180;
        ListHelp.Visibility=shortScreen?Visibility.Collapsed:Visibility.Visible;
    }
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd,int attribute,ref int value,int size);
    void DarkCaption()
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,17763) || SystemParameters.HighContrast) return;
        nint hwnd=new WindowInteropHelper(this).Handle;
        int enabled=1, surface=0x171514, text=0xECF2F4;
        DwmSetWindowAttribute(hwnd,20,ref enabled,4);
        DwmSetWindowAttribute(hwnd,35,ref surface,4);
        DwmSetWindowAttribute(hwnd,36,ref text,4);
    }
    AppRow Row(string path)
    {
        if (byPath.TryGetValue(path, out var r)) return r;
        r = new(path) { Limit = rules.GetValueOrDefault(path) }; byPath.Add(path, r); rows.Add(r); return r;
    }
    async void Tick(object? sender,EventArgs args)
    {
        if(closing) return;
        UpdateTraffic(); State();
        try
        {
            if(!busy && lease?.OwnershipLost==true)
                await Perform(async ()=>{ await RestoreProxy(); Notice.Text="系统代理已由其他程序更改，带宽台已结束接入。"; });
        }
        catch(Exception ex){ Notice.Text="暂时无法检查系统代理状态。 "+ex.Message; }
        if(++ticks % 4==0) await RefreshProcesses();
    }
    bool Accept(object item)
    {
        var r=(AppRow)item;
        string query=SearchBox.Text.Trim();
        return (ShowAll.IsChecked == true || r.Pinned || r.Seen || r.Connections>0 || r.Limit != null) &&
            (r.Path.Contains(query,StringComparison.OrdinalIgnoreCase) || r.DisplayName.Contains(query,StringComparison.OrdinalIgnoreCase));
    }
    void Refilter() { if (Apps?.ItemsSource != null) { CollectionViewSource.GetDefaultView(rows).Refresh(); ListCount.Text=Apps.Items.Count.ToString(CultureInfo.CurrentCulture); } }
    void Search_Changed(object sender, TextChangedEventArgs e) { if (SearchHint is null) return; SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden; Refilter(); }
    void Filter_Changed(object sender, RoutedEventArgs e) => Refilter();
    async Task RefreshProcesses()
    {
        if (refreshing || closing) return;
        refreshing = true;
        try
        {
            var (active,connected) = await Task.Run(()=> (DesktopApps.Processes(),WindowsOwner.EstablishedApps()));
            if (closing) return;
            foreach (var r in rows) { r.Processes = 0; r.Connections=0; }
            foreach(var (path,amount) in connected) Row(path).Connections=amount;
            foreach (var (path, count) in active.OrderBy(x => Path.GetFileName(x.Key), StringComparer.OrdinalIgnoreCase)) Row(path).Processes = count;
            foreach (var r in rows.ToArray())
            {
                if (r.Processes == 0 && r.Connections==0 && r.Limit == null && !r.Pinned && !r.Seen && r.Path != highlighted) { rows.Remove(r); byPath.Remove(r.Path); }
                else r.Refresh();
            }
            Refilter();
        }
        catch (Exception ex) { Notice.Text = "刷新进程失败。 " + ex.Message; }
        finally { refreshing = false; }
    }
    void UpdateTraffic()
    {
        var now = Stopwatch.GetTimestamp();
        double secs = Math.Max(.01, Stopwatch.GetElapsedTime(lastTick, now).TotalSeconds); lastTick=now;
        if (!started || (mode != AccessMode.Proxy && !meter.Active)) { UpSpeed.Text = DownSpeed.Text = "—"; UpUnit.Text=DownUnit.Text=""; return; }
        var list = mode == AccessMode.Proxy ? proxy.Traffic : meter.Traffic;
        double down=0,up=0;
        bool newSeen = false;
        foreach (var (path,counter) in list)
        {
            var current=counter.Read(); var prior=previous.GetValueOrDefault(path); previous[path]=current;
            var d=Math.Max(0,current.Download-prior.Download)/secs; var u=Math.Max(0,current.Upload-prior.Upload)/secs;
            down+=d; up+=u; var r=Row(path); newSeen |= !r.Seen; r.Seen=true;
            r.DownBytes=d; r.UpBytes=u; r.Down=DesktopApps.Rate(d); r.Up=DesktopApps.Rate(u); r.Refresh();
        }
        SetReadout(DownSpeed,DownUnit,down); SetReadout(UpSpeed,UpUnit,up); Plot.Update(down,up);
        if (newSeen) Refilter();
    }
    static void SetReadout(TextBlock number,TextBlock unit,double speed)
    {
        var parts=DesktopApps.Rate(speed).Split(' ',2);
        number.Text=parts[0]; unit.Text=parts[1];
    }
    void App_Selected(object sender, SelectionChangedEventArgs e)
    {
        var r=Apps.SelectedItem as AppRow;
        if (string.Equals(highlighted,r?.Path,StringComparison.OrdinalIgnoreCase) && r!=null) return;
        highlighted=r?.Path; BindEditor();
    }
    void BindEditor()
    {
        var r=Apps.SelectedItem as AppRow;
        Editor.IsEnabled=r!=null && !busy && !storeUnreadable;
        SelectedName.Text=r?.DisplayName ?? "选择一个程序";
        DesktopIcon.SetExecutable(SelectedIcon,r?.Path);
        SelectedPath.Text=r?.Path ?? "点击左侧一行来设置下载和上传上限。";
        SelectedPath.ToolTip=r?.Path;
        DownLimit.Text=Display(r?.Limit?.Download ?? 0); UpLimit.Text=Display(r?.Limit?.Upload ?? 0);
        RemoveButton.IsEnabled=r?.Limit!=null;
        SaveButton.IsEnabled=Editor.IsEnabled;
        DownLimit.IsEnabled=mode!=AccessMode.Upload;
        bool steam=SteamAccess.IsClient(r?.Path);
        SteamPanel.Visibility=steam ? Visibility.Visible : Visibility.Collapsed;
        SteamDetail.Text=steam ? SteamAccess.ReadSavedLimit(r!.Path) : "";
    }
    static string Display(long value) => value==0 ? "" : ((decimal)value/1024).ToString("0.##########", CultureInfo.CurrentCulture);
    static long Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        if (!decimal.TryParse(raw.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture,out var n) || n<=0 || n > AppLimit.MaxRate/1024)
            throw new ArgumentException("请输入大于 0 的 KiB/s 数值。留空代表不限速。");
        var bytes=decimal.ToInt64(decimal.Round(n*1024));
        if (bytes==0) throw new ArgumentException("最小速度为 1 B/s，约 0.001 KiB/s。");
        return bytes;
    }
    async Task Commit(string path, AppLimit? next)
    {
        if (storeUnreadable) throw new InvalidOperationException("原有规则文件无法读取。请先备份检查规则文件。");
        var copy=new Dictionary<string,AppLimit>(rules,StringComparer.OrdinalIgnoreCase);
        if (next==null || (next.Upload==0 && next.Download==0)) copy.Remove(path);
        else copy[path]=next.Validate();
        await ApplyNative(copy.Values,lifetime.Token);
        try { file.Save(copy.Values); }
        catch
        {
            await ApplyNative(rules.Values,CancellationToken.None);
            throw;
        }
        rules=copy; proxy.SetRules(rules.Values);
        var r=Row(path); r.Limit=rules.GetValueOrDefault(path); r.Pinned=true; r.Refresh(); Refilter(); BindEditor();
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
        DownLimit.Text=value;
        DownLimit.Focus();
        DownLimit.SelectAll();
        Notice.Text="已填入下载上限，点击「应用规则」生效。";
    }
    async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (Apps.SelectedItem is not AppRow r) return;
        await Perform(async () =>
        {
            var dl=mode==AccessMode.Upload ? r.Limit?.Download ?? 0 : Parse(DownLimit.Text);
            await Commit(r.Path,new(r.Path,dl,Parse(UpLimit.Text)));
            Notice.Text=paused ? $"已保存 {r.Name} 的规则；恢复规则后生效。" : mode==AccessMode.Proxy ? $"已保存 {r.Name} 的规则；仅限经过本地代理的连接。" : $"已保存 {r.Name} 的规则。";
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
        var r=Row(path); r.Pinned=true; SearchBox.Clear(); Refilter(); Apps.SelectedItem=r; Apps.ScrollIntoView(r); BindEditor();
    }
    async void Browser_Click(object sender,RoutedEventArgs e)
    {
        if(browser==null) return;
        await Perform(async () =>
        {
            if(mode!=AccessMode.Proxy || !proxy.Running) throw new InvalidOperationException("请先启用浏览器与代理模式。");
            if(DesktopApps.IsAdmin) throw new InvalidOperationException("请重新以普通权限打开带宽台，再启动浏览器。");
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
    void State()
    {
        ModeTitle.Text=mode switch {AccessMode.Upload=>"系统\n上传",AccessMode.System=>"全局\n双向",_=>lease==null?"浏览器\n代理":"日常\n应用"};
        WholeButton.Visibility=mode==AccessMode.Proxy && !DesktopApps.IsAdmin ? Visibility.Visible : Visibility.Collapsed;
        WholeButton.Content=lease==null?"接入日常应用":"恢复系统代理";
        WholeButton.IsEnabled=!busy && started;
        Editor.IsEnabled=Apps.SelectedItem is AppRow && !busy && !storeUnreadable;
        PauseButton.IsEnabled=!busy && started; PauseButton.Content=paused?"恢复规则":"暂停规则";
        BrowserButton.IsEnabled=!busy && started && mode==AccessMode.Proxy && browser!=null && !DesktopApps.IsAdmin;
        BrowserButton.Visibility=mode==AccessMode.Proxy ? Visibility.Visible : Visibility.Collapsed;
        TestButton.Content=mode==AccessMode.Proxy?"本机测速":"代理自测";
        BrowserHint.Text=mode==AccessMode.Upload ? "Windows 原生模式对选中程序执行上传上限。" : mode==AccessMode.System ? "此方式使用本机已有的 NetLimiter 服务。" : lease!=null ? "已接入使用 Windows 系统代理的新连接。" : "点击「接入日常应用」，或用下方的专用浏览器开始。";
        AccessButton.IsEnabled=!busy; SaveButton.IsEnabled=!busy && !storeUnreadable && Apps.SelectedItem is AppRow; RemoveButton.IsEnabled=!busy && Apps.SelectedItem is AppRow {Limit:not null} && !storeUnreadable;
        StateTitle.Text=!started?"尚未启用":paused?"规则已暂停":mode==AccessMode.Upload?"系统上传策略已启用":"正在监测";
        StatusLamp.Fill=!started || paused ? Brushes.Silver : (Brush)FindResource("LiveBrush");
        StateDetail.Text=!started?"通过连接方式启用":paused?"本工具的规则已暂停":mode==AccessMode.Proxy?$"{proxy.Connections} 个连接 · {(lease==null?"独立代理":"日常应用已接入")}":mode==AccessMode.Upload?$"{upload.AppliedCount} 条上传策略":$"{service.AppliedCount} 条服务规则";
        if(started && mode!=AccessMode.Proxy && !meter.Active) { StateDetail.Text+=" · 测量不可用"; StateDetail.ToolTip=meter.Error; }
        if(started && mode==AccessMode.Proxy && !proxy.Running){ started=false; StateTitle.Text="代理已停止"; Notice.Text="在「连接方式」中重新启用。"; }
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
        foreach(var r in rows){r.Down=r.Up="—";r.DownBytes=r.UpBytes=0;r.Seen=false;r.Refresh();}
        DownSpeed.Text=UpSpeed.Text="—";
    }
    async void Access_Click(object sender,RoutedEventArgs e)
    {
        if(busy) return;
        if(serviceStatus==null) { await Perform(async ()=>{ serviceStatus=await InstalledService.ProbeAsync(lifetime.Token); }); }
        if(closing) return;
        var dialog=new AccessWindow(mode,proxy.Port,serviceStatus?.Usable==true,serviceStatus?.Reason){Owner=this};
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
        TestButton.IsEnabled=false; Notice.Text="正在本机通过独立代理测试真实收发速度…";
        try { using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); timeout.CancelAfter(TimeSpan.FromSeconds(15)); Notice.Text=await LocalCheck.RunAsync(timeout.Token); }
        catch(Exception ex){if(!closing) Notice.Text="本机测速未完成。 "+ex.Message;}
        finally{TestButton.IsEnabled=true;}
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
