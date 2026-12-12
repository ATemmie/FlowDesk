using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Input;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Flow.Core;

namespace Flow.Desktop;

public partial class MainWindow
{
    bool compact, dark, changingFilters, configuringUnit, bindingEditor, megabytes;
    bool showAll, rulesOnly, orderPending;
    readonly HashSet<AppRow> underPointer=new();
    AppLimit? removed;
    void ResetEdit_Click(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not AppRow item || busy) return;
        drafts.Remove(item.Path);
        BindEditor();
        Notice.Text="已撤销未应用的修改。";
    }
    async void UndoRemove_Click(object sender,RoutedEventArgs e)
    {
        if(removed is not AppLimit previousLimit || busy || rules.ContainsKey(previousLimit.Path)) return;
        await Perform(async ()=>
        {
            await Commit(previousLimit.Path,previousLimit);
            FocusRow(previousLimit.Path);
            Notice.Text="已恢复 "+Path.GetFileName(previousLimit.Path)+" 的规则。";
        });
    }
    Dictionary<string,int>? lastScan;
    string query="";
    readonly List<AppRow> nextRows = new();
    DataGridColumn? sortedBy;
    long totalDown, totalUp;
    int displayedConnections=-1;
    readonly Dictionary<string,(string Down,string Up,bool MiB)> drafts=new(StringComparer.OrdinalIgnoreCase);
    readonly string? themePath;
    static readonly (string Key,string Light,string Dark)[] colors =
    [
        ("Ink","#172033","#F1F4FA"),
        ("Slate","#586679","#A8B6CB"),
        ("Line","#DDE3EC","#333D4C"),
        ("Field","#C6D0DD","#485367"),
        ("Panel","#FFFFFF","#1B222F"),
        ("Floor","#F2F5F9","#10151F"),
        ("Subtle","#F3F6FA","#252E3E"),
        ("Hover","#EAF0F7","#303D51"),
        ("Select","#FFF0E9","#402C26"),
        ("Accent","#FF693B","#FF774D"),
        ("Focus","#C13D14","#FFA082"),
        ("Blue","#235FCB","#7EAEFF"),
        ("Sky","#EAF1FF","#21385D"),
        ("LiveBrush","#087959","#55D7AD"),
        ("Mint","#E3F7F0","#153B33"),
        ("Danger","#B02C36","#FF989F"),
        ("GridLine","#DCE4EE","#3A4558"),
        ("DownLine","#F35B26","#FF814E"),
        ("UpLine","#326FEE","#77AAFF"),
    ];
    void SetTheme(bool useDark)
    {
        dark=useDark;
        foreach(var (key,light,night) in colors)
        {
            var brush=new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark?night:light));
            brush.Freeze();
            Application.Current.Resources[key]=brush;
        }
        Plot.ApplyPalette();
        ThemeButton.ToolTip=dark?"切换到浅色":"切换到深色";
        ThemeIcon.Text=dark?"\uE706":"\uE708";
        if(IsLoaded) { Caption(); State(); }
    }
    void Theme_Click(object sender,RoutedEventArgs e)
    {
        SetTheme(!dark);
        if(themePath==null) return;
        try
        {
            Directory.CreateDirectory(DesktopApps.Data);
            File.WriteAllText(themePath,dark?"dark":"light");
        }
        catch(Exception ex){ Notice.Text="主题已切换，无法保存偏好。"+ex.Message; }
    }
    void ArrangeConsole()
    {
        double w=ActualWidth>0?ActualWidth:Width, h=ActualHeight>0?ActualHeight:Height;
        bool narrow=w<1040;
        compact=h<700;
        Tag=narrow?"Compact":"Standard";
        var side=narrow?268:w<1150?300:330;
        EditorSide.Width=new GridLength(side);
        HeroRow.Height=new GridLength(compact?166:Math.Clamp(h*.282,198,310));
        HeaderRow.Height=new GridLength(compact?51:65);
        RowGap.Height=Gap.Width=new GridLength(compact||narrow?10:16);
        int inset=narrow?12:22;
        Header.Margin=new Thickness(inset,0,inset,0);
        RootGrid.Margin=new Thickness(inset,compact?10:17,inset,0);
        Footer.Margin=new Thickness(inset,compact?7:12,inset,compact?7:12);
        DownSpeed.FontSize=UpSpeed.FontSize=compact||narrow?27:35;
        ChartFrame.Padding=new Thickness(narrow?12:22,compact?9:16,narrow?12:20,compact?4:11);
        ModeFrame.Padding=new Thickness(narrow?12:19,compact?9:16,narrow?12:19,compact?9:16);
        RuleFrame.Padding=new Thickness(narrow?12:19,h<780?8:16,narrow?12:19,h<780?8:16);
        TableFrame.Padding=new Thickness(narrow?8:15,0,narrow?8:15,0);
        ToolbarHeight.Height=new GridLength(compact?51:65);
        ListHelp.Visibility=compact?Visibility.Collapsed:Visibility.Visible;
        ConnectActions.Margin=new Thickness(0,compact?6:12,0,0);
        DownLimit.Height=UpLimit.Height=compact?34:41;
        AddLabel.Visibility=narrow?Visibility.Collapsed:Visibility.Visible;
        SearchArea.Width=narrow?Math.Clamp(w-685,149,245):w<1100?194:244;
        SearchHint.Text=narrow?"搜索应用":"搜索应用或路径";
        SearchKey.Visibility=narrow || SearchBox.Text.Length>0 ? Visibility.Collapsed:Visibility.Visible;
        Apps.RowHeight=compact?44:52;
        Apps.Columns[1].Width=Apps.Columns[2].Width=new DataGridLength(narrow?109:132);
        Apps.Columns[3].Width=new DataGridLength(narrow?122:145);
        Range60.Padding=Range300.Padding=Range900.Padding=new Thickness(narrow?5:11,4,narrow?5:11,4);
        NetworkOnly.Padding=RulesOnly.Padding=ShowAll.Padding=new Thickness(narrow?7:11,4,narrow?7:11,4);
        SetModeHint();
    }
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd,int attribute,ref int value,int size);
    void Caption()
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,17763) || SystemParameters.HighContrast) return;
        nint hwnd=new WindowInteropHelper(this).Handle;
        int enabled=dark?1:0, surface=dark?0x2F221B:0xFFFFFF, text=dark?0xFAF4F1:0x332017;
        DwmSetWindowAttribute(hwnd,20,ref enabled,4);
        DwmSetWindowAttribute(hwnd,35,ref surface,4);
        DwmSetWindowAttribute(hwnd,36,ref text,4);
    }
    void Range_Changed(object sender,RoutedEventArgs e)
    {
        if(Plot!=null && sender is RadioButton {Tag:string tag}) Plot.SetRange(int.Parse(tag,CultureInfo.InvariantCulture));
    }
    void CopyAddress_Click(object sender,RoutedEventArgs e)
    {
        try { Clipboard.SetText(Address.Text); Notice.Text="已复制代理地址 "+Address.Text; }
        catch(Exception ex){ Notice.Text="剪贴板不可用。"+ex.Message; }
    }
    void Window_KeyDown(object sender,KeyEventArgs e)
    {
        if(Keyboard.Modifiers==ModifierKeys.Control)
        {
            switch(e.Key)
            {
                case Key.K: case Key.F: SearchBox.Focus(); SearchBox.SelectAll(); break;
                case Key.O: Add_Click(this,e); break;
                case Key.S when SaveButton.IsEnabled: Save_Click(this,e); break;
                default: return;
            }
        }
        else if(Keyboard.Modifiers==ModifierKeys.None && e.Key==Key.Escape && SearchBox.IsKeyboardFocused) SearchBox.Clear();
        else if(e.Key==Key.Escape && (DownLimit.IsKeyboardFocused||UpLimit.IsKeyboardFocused)) ResetEdit_Click(this,e);
        else if(e.Key==Key.Enter && SearchBox.IsKeyboardFocused && rows.Count>0)
        {
            Apps.SelectedItem=rows[0]; Apps.ScrollIntoView(rows[0]); (mode==AccessMode.Upload?UpLimit:DownLimit).Focus();
        }
        else if(e.Key==Key.Enter && (DownLimit.IsKeyboardFocused||UpLimit.IsKeyboardFocused) && SaveButton.IsEnabled) Save_Click(this,e);
        else return;
        e.Handled=true;
    }
    AppRow Row(string path)
    {
        if(byPath.TryGetValue(path,out var r)) return r;
        r=new(path){Limit=rules.GetValueOrDefault(path)};
        byPath.Add(path,r);
        return r;
    }
    async void Tick(object? sender,EventArgs args)
    {
        if(closing) return;
        UpdateTraffic();
        if(started && ((mode==AccessMode.Proxy && (!proxy.Running || displayedConnections!=proxy.Connections)) ||
           (mode!=AccessMode.Proxy && !meter.Active && StateDetail.ToolTip==null))) State();
        try
        {
            if(!busy && lease?.OwnershipLost==true)
                await Perform(async ()=>{ await RestoreProxy(); Notice.Text="系统代理已由其他程序更改，带宽台已结束接入。"; });
        }
        catch(Exception ex){ Notice.Text="暂时无法检查系统代理状态。 "+ex.Message; }
        if(++ticks % 4==0 && WindowState!=WindowState.Minimized) await RefreshProcesses();
    }
    bool Accept(AppRow r) =>
        (rulesOnly ? r.Limit!=null : showAll || r.Pinned || r.Seen || r.Connections>0 || r.Limit!=null) &&
        (query.Length==0 || r.Path.Contains(query,StringComparison.OrdinalIgnoreCase) ||
         r.DisplayName.Contains(query,StringComparison.OrdinalIgnoreCase));

    void Apps_Sorting(object sender,DataGridSortingEventArgs e)
    {
        e.Handled=true;
        var prior=e.Column.SortDirection;
        if(sortedBy!=null) sortedBy.SortDirection=null;
        var first=e.Column.SortMemberPath=="DisplayName"?ListSortDirection.Ascending:ListSortDirection.Descending;
        sortedBy=prior!=null && prior!=first ? null:e.Column;
        if(sortedBy!=null) sortedBy.SortDirection=prior==null?first:first==ListSortDirection.Ascending?ListSortDirection.Descending:ListSortDirection.Ascending;
        Refilter();
    }
    int CompareRows(AppRow a,AppRow b)
    {
        var compare=StringComparer.OrdinalIgnoreCase;
        int diff=sortedBy?.SortMemberPath switch
        {
            "DisplayName"=>compare.Compare(a.DisplayName,b.DisplayName),
            "DownBytes"=>a.DownBytes.CompareTo(b.DownBytes),
            "UpBytes"=>a.UpBytes.CompareTo(b.UpBytes),
            "RuleLabel"=>Math.Max(a.Limit?.Download??0,a.Limit?.Upload??0).CompareTo(Math.Max(b.Limit?.Download??0,b.Limit?.Upload??0)),
            _=>b.Activity.CompareTo(a.Activity)
        };
        if(sortedBy?.SortDirection==ListSortDirection.Descending) diff=-diff;
        if(diff==0 && sortedBy==null) diff=b.Connections.CompareTo(a.Connections);
        if(diff==0) diff=compare.Compare(a.DisplayName,b.DisplayName);
        return diff!=0?diff:compare.Compare(a.Path,b.Path);
    }
    sealed class VisibleRows : ObservableCollection<AppRow>
    {
        public void Apply(List<AppRow> next)
        {
            if(Items.SequenceEqual(next)) return;
            // Small deltas keep virtualized row containers intact. Bound the number of
            // collection notifications when changing tabs or clearing a broad search.
            if(Math.Abs(Count-next.Count)<=4)
            {
                int edits=0;
                for(int i=0;i<next.Count && edits<5;i++)
                {
                    if(i<Count && this[i]==next[i]) continue;
                    int from=IndexOf(next[i]);
                    if(from<0) Insert(i,next[i]);
                    else if(from==i+1 && !next.Contains(this[i])) RemoveAt(i);
                    else Move(from,i);
                    edits++;
                }
                if(edits<5 && Count>=next.Count && Count-next.Count<=4)
                {
                    while(Count>next.Count) RemoveAt(Count-1);
                    return;
                }
            }
            Items.Clear();
            foreach(var item in next) Items.Add(item);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
    void RefreshVisible()
    {
        if(Apps.IsMouseOver && rows.Count!=0)
        {
            orderPending=true; // Never move a click target under the pointer.
            underPointer.Clear();
            underPointer.UnionWith(rows);
            foreach(var item in byPath.Values)
                if(Accept(item) && underPointer.Add(item)) rows.Add(item);
            ListCount.Text=$"共 {rows.Count} 个程序";
        }
        else Refilter();
    }
    // Keep the row containers and focus alive when a scan only changes counters.
    void Refilter()
    {
        if(Apps?.ItemsSource==null) return;
        nextRows.Clear();
        foreach(var r in byPath.Values) if(Accept(r)) nextRows.Add(r);
        nextRows.Sort(CompareRows);
        orderPending=false;
        var selected=Apps.SelectedItem as AppRow;
        rows.Apply(nextRows);
        if(selected!=null && Apps.SelectedItem!=selected && rows.Contains(selected)) Apps.SelectedItem=selected;
        ListCount.Text=$"共 {rows.Count} 个程序";
        RulesOnly.Content=$"已设规则 {rules.Count}";
        Empty.Visibility=rows.Count==0?Visibility.Visible:Visibility.Collapsed;
        if(rows.Count==0)
        {
            EmptyLabel.Text=query.Length>0?"没有匹配的应用或路径":rulesOnly?"还没有设置限速规则":"暂未发现联网程序";
            EmptyAction.Content=query.Length>0?"清空搜索":rulesOnly?"选择应用设置上限":"查看全部进程";
        }
    }
    void ClearSearch_Click(object sender,RoutedEventArgs e){ SearchBox.Clear(); SearchBox.Focus(); }
    void Empty_Click(object sender,RoutedEventArgs e)
    {
        if(query.Length>0) SearchBox.Clear();
        else if(rulesOnly) RulesOnly.IsChecked=false;
        else ShowAll.IsChecked=true;
    }
    void Search_Changed(object sender,TextChangedEventArgs e)
    {
        if(SearchHint==null)return;
        bool blank=SearchBox.Text.Length==0;
        SearchHint.Visibility=blank?Visibility.Visible:Visibility.Collapsed;
        SearchKey.Visibility=blank && ActualWidth>=1040?Visibility.Visible:Visibility.Collapsed;
        ClearSearch.Visibility=blank?Visibility.Collapsed:Visibility.Visible;
        query=SearchBox.Text.Trim();
        Refilter();
    }
    void Network_Click(object sender,RoutedEventArgs e)
    {
        NetworkOnly.IsChecked=true;
        ShowAll.IsChecked=RulesOnly.IsChecked=false;
    }
    void Filter_Changed(object sender,RoutedEventArgs e)
    {
        if(changingFilters) return;
        changingFilters=true;
        if(sender==ShowAll && ShowAll.IsChecked==true) RulesOnly.IsChecked=false;
        if(sender==RulesOnly && RulesOnly.IsChecked==true) ShowAll.IsChecked=false;
        showAll=ShowAll.IsChecked==true;
        rulesOnly=RulesOnly.IsChecked==true;
        NetworkOnly.IsChecked=!showAll && !rulesOnly;
        changingFilters=false;
        Refilter();
    }
    async Task RefreshProcesses()
    {
        if(refreshing || closing) return;
        refreshing=true;
        try
        {
            var (active,connected)=await Task.Run(()=> (DesktopApps.Processes(lastScan),WindowsOwner.EstablishedApps()));
            if(closing) return;
            lastScan=active;
            foreach(var path in connected.Keys) Row(path);
            foreach(var path in active.Keys) Row(path);
            foreach(var (path,r) in byPath)
            {
                r.Processes=active.GetValueOrDefault(path);
                r.Connections=connected.GetValueOrDefault(path);
                if(r.Processes==0 && r.Connections==0 && r.Limit==null && !r.Pinned && !r.Seen && path!=highlighted && !drafts.ContainsKey(path) && !Apps.IsMouseOver)
                    byPath.Remove(path);
                else r.Refresh();
            }
            RefreshVisible();
        }
        catch(Exception ex){ Notice.Text="刷新进程失败。 "+ex.Message; }
        finally { refreshing=false; }
    }
    static string Volume(long bytes) => bytes switch
    {
        >=1073741824 => $"累计 {bytes/1073741824d:0.##} GiB",
        >=1048576 => $"累计 {bytes/1048576d:0.##} MiB",
        >=1024 => $"累计 {bytes/1024d:0.#} KiB",
        _ => $"累计 {bytes} B"
    };
    void UpdateTraffic()
    {
        var now=Stopwatch.GetTimestamp();
        double secs=Math.Max(.01,Stopwatch.GetElapsedTime(lastTick,now).TotalSeconds); lastTick=now;
        if(!started || (mode!=AccessMode.Proxy && !meter.Active))
        {
            UpSpeed.Text=DownSpeed.Text="—";UpUnit.Text=DownUnit.Text="";
            PlotHint.Text=started?"当前无法读取系统流量":"请先选择连接方式";
            PlotHint.Visibility=Visibility.Visible;
            return;
        }
        var list=mode==AccessMode.Proxy ? proxy.Traffic : meter.Traffic;
        long down=0,up=0;
        bool changed=false;
        foreach(var (path,counter) in list)
        {
            var current=counter.Read(); var prior=previous.GetValueOrDefault(path); previous[path]=current;
            long d=Math.Max(0,current.Download-prior.Download), u=Math.Max(0,current.Upload-prior.Upload);
            down+=d;up+=u;
            var r=Row(path);
            if(r.Seen && r.Activity==0 && d==0 && u==0) continue;
            changed=true; r.Seen=true;
            r.DownBytes=d/secs; r.UpBytes=u/secs;
            r.Down=DesktopApps.Rate(r.DownBytes); r.Up=DesktopApps.Rate(r.UpBytes); r.Refresh();
        }
        if(down>0) DownTotal.Text=Volume(totalDown+=down);
        if(up>0) UpTotal.Text=Volume(totalUp+=up);
        if(changed || DownSpeed.Text=="—" || UpSpeed.Text=="—")
        {
            SetReadout(DownSpeed,DownUnit,down/secs); SetReadout(UpSpeed,UpUnit,up/secs);
        }
        Plot.Update(down/secs,up/secs);
        if(totalDown==0 && totalUp==0)
        {
            PlotHint.Text=mode==AccessMode.Proxy?"等待应用通过代理传输数据":"等待网络传输";
            PlotHint.Visibility=Visibility.Visible;
        }
        else PlotHint.Visibility=Visibility.Collapsed;
        if(changed) RefreshVisible();
    }
    static void SetReadout(TextBlock number,TextBlock unit,double speed)
    {
        string rate=DesktopApps.Rate(speed);
        int start=rate.IndexOf(' ');
        number.Text=rate[..start]; unit.Text=rate[(start+1)..];
    }
    void App_Selected(object sender, SelectionChangedEventArgs e)
    {
        var r=Apps.SelectedItem as AppRow;
        if(string.Equals(highlighted,r?.Path,StringComparison.OrdinalIgnoreCase) && r!=null) return;
        highlighted=r?.Path;
        BindEditor();
        RuleScroll.ScrollToTop();
    }
    void BindEditor()
    {
        var r=Apps.SelectedItem as AppRow;
        Editor.IsEnabled=r!=null && !busy && !storeUnreadable;
        SelectedName.Text=r?.DisplayName ?? "选择一个程序";
        DesktopIcon.SetExecutable(SelectedIcon,r?.Path);
        SelectedPath.Text=r?.Path ?? "选中左侧程序后可设置上限。";
        SelectedPath.ToolTip=r?.Path;
        bindingEditor=true;
        if(r!=null && drafts.TryGetValue(r.Path,out var draft))
        {
            SetUnit(draft.MiB);
            DownLimit.Text=mode==AccessMode.Upload?Display(r.Limit?.Download??0):draft.Down; UpLimit.Text=draft.Up;
        }
        else
        {
            DownLimit.Text=Display(r?.Limit?.Download ?? 0);
            UpLimit.Text=Display(r?.Limit?.Upload ?? 0);
        }
        bindingEditor=false;
        RemoveButton.IsEnabled=Editor.IsEnabled && r?.Limit!=null;
        SaveButton.IsEnabled=Editor.IsEnabled;
        DownLimit.IsEnabled=mode!=AccessMode.Upload;
        bool steam=SteamAccess.IsClient(r?.Path);
        SteamPanel.Visibility=steam ? Visibility.Visible : Visibility.Collapsed;
        SteamDetail.Text=steam ? SteamAccess.ReadSavedLimit(r!.Path) : "";
        UpdateEditHint();
    }
    long Factor=>megabytes?1048576:1024;
    string Display(long value) => FormatLimit(value,megabytes);
    static string FormatLimit(long value,bool mib) => value==0 ? "" : ((decimal)value/(mib?1048576:1024)).ToString("0.####################",CultureInfo.CurrentCulture);
    long Parse(string raw)
    {
        if(string.IsNullOrWhiteSpace(raw)) return 0;
        if(!decimal.TryParse(raw.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture,out var n) || n<=0 || n>AppLimit.MaxRate/Factor)
            throw new ArgumentException($"请输入大于 0 且不超过 {AppLimit.MaxRate/Factor} 的数值。");
        var bytes=decimal.ToInt64(decimal.Round(n*Factor));
        if(bytes==0) throw new ArgumentException("最小速度为 1 B/s。");
        return bytes;
    }
    void SetUnit(bool useMiB)
    {
        configuringUnit=true;
        megabytes=useMiB;
        (megabytes?Mib:Kib).IsChecked=true;
        DownSuffix.Text=UpSuffix.Text=megabytes?"MiB/s":"KiB/s";
        configuringUnit=false;
    }
    void Unit_Changed(object sender,RoutedEventArgs e)
    {
        if(configuringUnit || DownLimit==null || UpLimit==null) return;
        try
        {
            var d=Parse(DownLimit.Text); var u=Parse(UpLimit.Text);
            SetUnit(sender==Mib);
            bindingEditor=true;
            DownLimit.Text=Display(d); UpLimit.Text=Display(u);
            bindingEditor=false;
            TrackDraft();
        }
        catch(ArgumentException ex){ SetUnit(megabytes); Notice.Text=ex.Message; }
    }
    void Edit_Changed(object sender,TextChangedEventArgs e)
    {
        if(!bindingEditor && EditHint!=null) TrackDraft();
    }
    void TrackDraft()
    {
        if(Apps.SelectedItem is not AppRow r) return;
        if(mode==AccessMode.Upload && drafts.TryGetValue(r.Path,out var former) && former.Down!=FormatLimit(r.Limit?.Download??0,former.MiB))
        {
            // Keep a download draft in its original unit while the field is disabled.
            try
            {
                drafts[r.Path]=(former.Down,FormatLimit(Parse(UpLimit.Text),former.MiB),former.MiB);
            }
            catch(ArgumentException){ /* The invalid edit stays visible for correction. */ }
        }
        else if(DownLimit.Text==Display(r.Limit?.Download??0) && UpLimit.Text==Display(r.Limit?.Upload??0)) drafts.Remove(r.Path);
        else drafts[r.Path]=(DownLimit.Text,UpLimit.Text,megabytes);
        UpdateEditHint();
    }
    void UpdateEditHint()
    {
        ResetEdit.Visibility=Apps.SelectedItem is AppRow editing && drafts.ContainsKey(editing.Path)?Visibility.Visible:Visibility.Collapsed;
        EditHint.SetResourceReference(TextBlock.ForegroundProperty,"Slate");
        if(storeUnreadable) { EditHint.Text="无法读取规则，已禁止覆盖原文件。"; return; }
        if(Apps.SelectedItem is not AppRow r) {EditHint.Text="留空即不限速"; return;}
        try
        {
            var down=Parse(DownLimit.Text); var up=Parse(UpLimit.Text);
            bool dirty=drafts.ContainsKey(r.Path);
            if(dirty) EditHint.SetResourceReference(TextBlock.ForegroundProperty,"Focus");
            EditHint.Text=mode==AccessMode.Upload?"仅应用上传上限，保留下载设置":
                r.Limit!=null && down==0 && up==0?"应用后将移除此规则":
                dirty?"修改尚未应用":"留空即不限速，1 MiB/s = 1024 KiB/s";
        }
        catch(ArgumentException ex){ EditHint.Text=ex.Message; EditHint.SetResourceReference(TextBlock.ForegroundProperty,"Danger"); }
    }
}
