using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Media;
using Flow.Core;

namespace Flow.Desktop;

public enum AccessMode { Proxy, Upload, System }

public sealed class AppRow(string path) : INotifyPropertyChanged
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public string DisplayName => Name.ToLowerInvariant() switch
    {
        "msedge.exe" => "Microsoft Edge",
        "chrome.exe" => "Google Chrome",
        "steam.exe" => "Steam",
        "firefox.exe" => "Firefox",
        _ => Name
    };
    public int Processes { get; set; }
    public int Connections { get; set; }
    public bool Seen { get; set; }
    public bool Pinned { get; set; }
    public AppLimit? Limit { get; set; }
    public string Detail => Connections>0 ? $"{Connections} 个 TCP 连接" : Seen ? "本次已传输" : Processes > 0 ? $"{Processes} 个进程" : "待启动";
    public string RuleLabel => Limit is null ? "—" : Limit.Upload > 0 && Limit.Download > 0 ? "双向上限" : Limit.Upload > 0 ? "上传上限" : "下载上限";
    public string LimitSummary => Limit==null ? "—" : string.Join("\n",
        new[]{Limit.Download>0 ? "↓ "+DesktopApps.Rate(Limit.Download) : null,
               Limit.Upload>0 ? "↑ "+DesktopApps.Rate(Limit.Upload) : null}.Where(x=>x!=null));
    public string Down { get; set; } = "—";
    public string Up { get; set; } = "—";
    public double DownBytes { get; set; }
    public double UpBytes { get; set; }
    public double Activity => DownBytes+UpBytes;
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

internal static class DesktopApps
{
    internal static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowDesk");
    internal static bool IsAdmin => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    internal static string? Browser()
    {
        foreach (string item in new[]{@"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe"})
        foreach (var key in new[]{Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData})
        {
            var candidate = Path.Combine(Environment.GetFolderPath(key), item);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
    internal static void LaunchBrowser(string exe, int port)
    {
        if (IsAdmin) throw new InvalidOperationException("请用普通权限打开带宽台，再启动专用浏览器。");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        start.ArgumentList.Add("--user-data-dir=" + Path.Combine(Data, "Browser-" + port));
        start.ArgumentList.Add("--proxy-server=http://127.0.0.1:" + port);
        start.ArgumentList.Add("--disable-quic");
        start.ArgumentList.Add("--no-first-run");
        start.ArgumentList.Add("--no-default-browser-check");
        start.ArgumentList.Add("--new-window");
        start.ArgumentList.Add("about:blank");
        Process.Start(start)?.Dispose();
    }
    internal static Dictionary<string,int> Processes()
    {
        var result = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses()) using (p)
        {
            try
            {
                if (p.Id == Environment.ProcessId || p.MainModule?.FileName is not string path || !Path.IsPathFullyQualified(path)) continue;
                result[path] = result.GetValueOrDefault(path) + 1;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
        }
        return result;
    }
    internal static string Rate(double rate) => rate >= 1048576 ? $"{rate/1048576:0.##} MiB/s" : rate >= 1024 ? $"{rate/1024:0.#} KiB/s" : $"{rate:0} B/s";
}
