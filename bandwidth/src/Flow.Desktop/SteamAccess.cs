using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Flow.Desktop;

public static class SteamAccess
{
    const string DownloadsUri = "steam://settings/downloads";
    static readonly Lazy<string?> installed = new(Locate);
    static readonly Regex savedRate = new("""^\s*"DownloadThrottleKbps"\s+"([0-9]+)"\s*$""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    public static string? FindExecutable() => installed.Value;
    public static bool IsClient(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || FindExecutable() is not string exe) return false;
        try { return string.Equals(Path.GetFullPath(path), exe, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    static string? Locate()
    {
        var candidates = new List<string?>();
        try
        {
            using var user = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            candidates.Add(user?.GetValue("SteamExe") as string);
            if (user?.GetValue("SteamPath") is string root) candidates.Add(Path.Combine(root, "steam.exe"));
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var steam = machine.OpenSubKey(@"SOFTWARE\Valve\Steam");
            if (steam?.GetValue("InstallPath") is string dir) candidates.Add(Path.Combine(dir, "steam.exe"));
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { }
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam", "steam.exe"));
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate) || !File.Exists(candidate)) continue;
            try
            {
                string full = Path.GetFullPath(candidate);
                var info = FileVersionInfo.GetVersionInfo(full);
                if (Path.GetFileName(full).Equals("steam.exe", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(info.CompanyName, "Valve Corporation", StringComparison.OrdinalIgnoreCase))
                    return full;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception) { }
        }
        return null;
    }

    // A running Steam client can have newer in-memory values than config.vdf.
    // Open read-only with sharing and report only this one client setting.
    public static string ReadSavedLimit(string path)
    {
        const string unavailable = "Steam 当前限值请查看其下载设置。";
        if (!IsClient(path)) return unavailable;
        try
        {
            using var file = new FileStream(Path.Combine(Path.GetDirectoryName(path)!, "config", "config.vdf"), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length > 16 * 1024 * 1024) return unavailable;
            using var reader = new StreamReader(file);
            long? found = null;
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains("DownloadThrottleKbps", StringComparison.OrdinalIgnoreCase)) continue;
                var match = savedRate.Match(line);
                if (!match.Success || found != null ||
                    !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var rate)) return unavailable;
                found = rate;
            }
            return found switch
            {
                0 => "Steam 最近保存的下载设置为不限速。",
                > 0 => $"Steam 最近保存的下载上限为 {found.Value} kbit/s。",
                _ => unavailable
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException) { return unavailable; }
    }

    public static string DescribeTarget(long bytesPerSecond)
    {
        if (bytesPerSecond <= 0) return "要取消 Steam 游戏下载限速，请在 Steam 下载设置里关闭「限制下载速度」。";
        decimal kilobits = decimal.Floor(bytesPerSecond * 8m / 1000);
        decimal kilobytes = decimal.Floor(bytesPerSecond / 1000m);
        if (kilobits == 0) return "这个速度小于 Steam 可输入的 1 kbit/s。";
        string numbers = kilobytes == 0 ? $"切换为按比特显示并输入 {kilobits:0} kbit/s"
            : $"显示 kbit/s 时填 {kilobits:0}，显示 kB/s 时填 {kilobytes:0}";
        return $"在 Steam 打开「限制下载速度」，{numbers}。输入后按 Tab 确认。";
    }

    public static void OpenDownloads(string path)
    {
        if (!IsClient(path)) throw new InvalidOperationException("没有识别到已安装的 Steam 桌面客户端。");
        // Explorer handles the fixed URI in the desktop user's shell when
        // FlowDesk is elevated. Never launch the Steam client elevated.
        var info = new ProcessStartInfo(NativeUpload.IsAdministrator
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")
            : FindExecutable()!) { UseShellExecute = false };
        info.ArgumentList.Add(DownloadsUri);
        Process.Start(info)?.Dispose();
    }
}
