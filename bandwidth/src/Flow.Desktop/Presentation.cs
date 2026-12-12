using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Flow.Core;

namespace Flow.Desktop;

public enum AccessMode { Proxy, Upload, System }

public sealed class AppRow : INotifyPropertyChanged
{
    public AppRow(string path)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
        DisplayName = Name.ToLowerInvariant() switch
        {
            "msedge.exe" => "Microsoft Edge",
            "chrome.exe" => "Google Chrome",
            "steam.exe" => "Steam",
            "firefox.exe" => "Firefox",
            _ => Name
        };
    }
    public string Path { get; }
    public string Name { get; }
    public string DisplayName { get; }
    public int Processes { get; set; }
    public int Connections { get; set; }
    public bool Seen { get; set; }
    public bool Pinned { get; set; }
    public AppLimit? Limit { get; set; }
    public string Detail => Connections>0 ? $"{Connections} 个 TCP 连接" : Seen ? "本次已传输" : Processes > 0 ? $"{Processes} 个进程" : "待启动";
    public string RuleLabel => Limit is null ? "—" : Limit.Upload > 0 && Limit.Download > 0 ? "双向上限" : Limit.Upload > 0 ? "上传上限" : "下载上限";
    public string LimitSummary => Limit switch
    {
        null => "—",
        { Download: > 0, Upload: > 0 } => $"↓ {DesktopApps.Rate(Limit.Download)}\n↑ {DesktopApps.Rate(Limit.Upload)}",
        { Download: > 0 } => "↓ " + DesktopApps.Rate(Limit.Download),
        { Upload: > 0 } => "↑ " + DesktopApps.Rate(Limit.Upload),
        _ => ""
    };
    public string Down { get; set; } = "—";
    public string Up { get; set; } = "—";
    public double DownBytes { get; set; }
    public double UpBytes { get; set; }
    public double Activity => DownBytes+UpBytes;
    public event PropertyChangedEventHandler? PropertyChanged;
    // Process scans set counts to zero before repopulating them. Compare the
    // completed snapshot once, so unchanged rows don't invalidate WPF bindings.
    (int Processes, int Connections, bool Seen, bool Pinned, AppLimit? Limit) lastStatus;
    (string? Down, string? Up, double Download, double Upload) lastRates;
    static readonly PropertyChangedEventArgs AllChanged = new(null),
        DownChanged = new(nameof(Down)), UpChanged = new(nameof(Up)),
        DownloadChanged = new(nameof(DownBytes)), UploadChanged = new(nameof(UpBytes)),
        ActivityChanged = new(nameof(Activity));
    public void Refresh()
    {
        if (lastRates.Down == null || lastStatus != (Processes, Connections, Seen, Pinned, Limit))
        {
            lastStatus = (Processes, Connections, Seen, Pinned, Limit);
            lastRates = (Down, Up, DownBytes, UpBytes);
            PropertyChanged?.Invoke(this, AllChanged);
            return;
        }
        if (lastRates == (Down, Up, DownBytes, UpBytes)) return;
        var previous = lastRates;
        lastRates = (Down, Up, DownBytes, UpBytes);
        if (previous.Down != Down) PropertyChanged?.Invoke(this, DownChanged);
        if (previous.Up != Up) PropertyChanged?.Invoke(this, UpChanged);
        if (previous.Download != DownBytes) PropertyChanged?.Invoke(this, DownloadChanged);
        if (previous.Upload != UpBytes) PropertyChanged?.Invoke(this, UploadChanged);
        if (previous.Download + previous.Upload != Activity) PropertyChanged?.Invoke(this, ActivityChanged);
    }
}

internal static class DesktopApps
{
    internal static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowDesk");
    // Elevation starts a separate instance. Don't reopen a token on each UI tick.
    internal static bool IsAdmin { get; } = CheckElevation();
    static bool CheckElevation()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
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
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool K32EnumProcesses([Out] uint[] ids, int capacityBytes, out int returnedBytes);

    internal static Dictionary<string,int> Processes(Dictionary<string,int>? priorPaths=null)
    {
        // Enumerate only PIDs. Resolving MainModule creates Process objects,
        // snapshots every thread and raises exceptions for protected services.
        for (int capacity = 1024; ; capacity = checked(capacity * 2))
        {
            uint[] ids = ArrayPool<uint>.Shared.Rent(capacity);
            try
            {
                int bytes = checked(ids.Length * sizeof(uint));
                if (!K32EnumProcesses(ids, bytes, out int used)) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (used == bytes) continue; // The list may have been truncated.
                var result = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
                foreach (uint pid in ids.AsSpan(0, used / sizeof(uint)))
                {
                    if (pid == 0 || pid == Environment.ProcessId || WindowsOwner.ReadImage(pid,priorPaths) is not string path
                        || !Path.IsPathFullyQualified(path)) continue;
                    result[path] = result.GetValueOrDefault(path) + 1;
                }
                return result;
            }
            finally { ArrayPool<uint>.Shared.Return(ids); }
        }
    }
    internal static string Rate(double rate) => rate == 0 ? "0 B/s" : rate >= 1048576 ? $"{rate/1048576:0.##} MiB/s" : rate >= 1024 ? $"{rate/1024:0.#} KiB/s" : $"{rate:0} B/s";
}
