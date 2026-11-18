using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using Flow.Core;

namespace Flow.Desktop;

// The vendor API targets .NET Framework. A private x64 Windows PowerShell process
// loads the installed, version-matched API and owns the lifetime of our filters.
public sealed class InstalledService : IAsyncDisposable
{
    static readonly string Vendor = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Locktime Software", "NetLimiter");
    readonly SemaphoreSlim gate = new(1, 1);
    Process? worker;
    int applied;
    bool disposed;
    public static bool Available => File.Exists(Path.Combine(Vendor, "NetLimiter.dll")) && File.Exists(Path.Combine(Vendor, "NLInterop.dll"));
    public int AppliedCount => Volatile.Read(ref applied);

    public static async Task<(bool Usable, string Reason)> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!Available) return (false, "此电脑未安装 NetLimiter 5 服务组件。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var check = Process.Start(Command(InstalledServiceScript.Probe));
        if (check == null) return (false, "无法检查本机服务授权。");
        check.StandardInput.Close();
        check.BeginErrorReadLine();
        try
        {
            string? line = await check.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            await check.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (line == null) return (false, "本机服务没有返回授权状态。");
            using var reply = JsonDocument.Parse(line);
            return (reply.RootElement.GetProperty("ok").GetBoolean(), reply.RootElement.GetProperty("reason").GetString() ?? "");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, "本机服务没有及时响应，可稍后重新检查。");
        }
        finally { if (!check.HasExited) check.Kill(); }
    }

    public async Task ApplyAsync(IEnumerable<AppLimit> rules, CancellationToken cancellationToken = default)
    {
        var desired = rules.Select(x => x.Validate()).Where(x => x.Download > 0 || x.Upload > 0).ToArray();
        if (desired.Any(x => x.Download > uint.MaxValue || x.Upload > uint.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(rules), "已安装服务支持的单方向上限是 4,294,967,295 B/s。");
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await OpenAsync().ConfigureAwait(false);
            await SendAsync(desired).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task ClearAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { if (worker != null) await SendAsync([]).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    async Task OpenAsync()
    {
        if (worker is { HasExited: false }) return;
        worker?.Dispose(); worker = null;
        if (!Available) throw new InvalidOperationException("未找到本机已安装的 NetLimiter 5 API。");
        worker = Process.Start(Command(InstalledServiceScript.Code)) ?? throw new IOException("无法启动本机限速服务连接程序。");
        // Drain the error channel so an unexpected PowerShell diagnostic cannot block the worker.
        worker.BeginErrorReadLine();
        try { await ReplyAsync().ConfigureAwait(false); }
        catch { await CloseAsync().ConfigureAwait(false); throw; }
    }

    static ProcessStartInfo Command(string script)
    {
        var utf8 = new UTF8Encoding(false);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            WorkingDirectory = Vendor,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        start.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
            start.ArgumentList.Add(arg);
        return start;
    }

    async Task SendAsync(AppLimit[] rules)
    {
        string json = JsonSerializer.Serialize(rules);
        try
        {
            await worker!.StandardInput.WriteLineAsync(json).ConfigureAwait(false);
            await worker.StandardInput.FlushAsync().ConfigureAwait(false);
            await ReplyAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or JsonException or TimeoutException)
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }
    }

    async Task ReplyAsync()
    {
        string? line = await worker!.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40)).ConfigureAwait(false);
        if (line == null) throw new IOException("原厂服务连接程序已经退出。");
        using var response = JsonDocument.Parse(line);
        if (!response.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(response.RootElement.GetProperty("error").GetString());
        Volatile.Write(ref applied, response.RootElement.GetProperty("count").GetInt32());
    }

    async Task CloseAsync()
    {
        var current = worker;
        worker = null;
        if (current == null) return;
        try
        {
            current.StandardInput.Close();
            await current.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)).ConfigureAwait(false);
            if (current.ExitCode != 0) throw new IOException("原厂服务未确认完整清理。下次开启时将重试清理本工具的记录。");
            Volatile.Write(ref applied, 0);
        }
        finally { current.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            try { if (worker != null) await SendAsync([]).ConfigureAwait(false); }
            finally { await CloseAsync().ConfigureAwait(false); }
        }
        finally { gate.Release(); }
    }
}
