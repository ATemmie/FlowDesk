using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Flow.Core;

namespace Flow.Desktop;

/// <summary>Temporary, application-specific Windows QoS upload policies. Requires an elevated process.</summary>
public sealed class NativeUpload : IAsyncDisposable
{
    readonly SemaphoreSlim gate = new(1, 1);
    Process? worker;
    Task<string>? errorOutput;
    int count;
    bool disposed;
    public int AppliedCount => Volatile.Read(ref count);
    public static bool IsAdministrator
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    // The script is fixed. Executable paths and rates travel in JSON through the
    // standard-input pipe, never as executable PowerShell or command-line text.
    // All modifications target ActiveStore. Its rules expire at system restart.
    const string WorkerScript = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $WarningPreference = 'SilentlyContinue'
        $utf8 = [Text.UTF8Encoding]::new($false)
        [Console]::InputEncoding = $utf8
        [Console]::OutputEncoding = $utf8
        function Reply($ok, $count, $errorText) {
            $message = @{ ok=[bool]$ok; count=[int]$count; error=[string]$errorText } | ConvertTo-Json -Compress
            [Console]::Out.WriteLine($message)
            [Console]::Out.Flush()
        }
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $prefix = "FlowDesk.697d163ae8674bf6.$sid."
        $mutex = [Threading.Mutex]::new($false, "Global\FlowDesk.Qos.697d163ae8674bf6.$sid")
        $held = $false
        $available = $false
        function RuleName([string]$path) {
            $hash = [Security.Cryptography.SHA256]::Create()
            try {
                $raw = $utf8.GetBytes([IO.Path]::GetFullPath($path).ToUpperInvariant())
                return $prefix + [BitConverter]::ToString($hash.ComputeHash($raw)).Replace('-','').Substring(0,24)
            } finally { $hash.Dispose() }
        }
        function Snapshot {
            $found = @{}
            foreach ($p in @(NetQos\Get-NetQosPolicy -PolicyStore ActiveStore)) {
                $name = [string]$p.Name
                if (!$name.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { continue }
                $path = [string]$p.AppPathNameMatchCondition
                if ([string]::IsNullOrWhiteSpace($path) -or ![IO.Path]::IsPathRooted($path)) { continue }
                if ($name -ne (RuleName $path)) { continue }
                $found[$name] = @{ path=$path; bits=[uint64]$p.ThrottleRateAction }
            }
            return $found
        }
        function Reconcile($desired) {
            $current = Snapshot
            foreach ($name in $desired.Keys) {
                $entry = $desired[$name]
                if (!$current.ContainsKey($name)) {
                    $null = NetQos\New-NetQosPolicy -Name $name -PolicyStore ActiveStore -NetworkProfile All -AppPathNameMatchCondition $entry.path -ThrottleRateActionBitsPerSecond $entry.bits -Confirm:$false
                } elseif ($current[$name].bits -ne $entry.bits) {
                    $null = NetQos\Set-NetQosPolicy -Name $name -PolicyStore ActiveStore -ThrottleRateActionBitsPerSecond $entry.bits -Confirm:$false
                }
            }
            foreach ($name in $current.Keys) {
                if (!$desired.ContainsKey($name)) { NetQos\Remove-NetQosPolicy -Name $name -PolicyStore ActiveStore -Confirm:$false }
            }
            $after = Snapshot
            if ($desired.Count -ne $after.Count) { throw 'The number of active QoS policies differs from the requested number.' }
            foreach ($name in $desired.Keys) {
                if (!$after.ContainsKey($name) -or $after[$name].bits -ne $desired[$name].bits) { throw 'Windows did not confirm the requested bandwidth.' }
            }
        }
        try {
            try { $held = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $held = $true }
            if (!$held) { throw 'Another FlowDesk window is managing these QoS policies.' }
            Import-Module (Join-Path $PSHOME 'Modules\NetQos\NetQos.psd1') -ErrorAction Stop
            $available = $true
            # Reclaim stale entries after a previous helper was forcibly terminated.
            Reconcile @{}
            Reply $true 0 ''
            while ($null -ne ($line = [Console]::In.ReadLine())) {
                try {
                    $request = ConvertFrom-Json -InputObject $line
                    $desired = @{}
                    foreach ($entry in $request.rules) {
                        $candidate = [string]$entry.path
                        if (![IO.Path]::IsPathRooted($candidate)) { throw 'A full executable path is required.' }
                        $path = [IO.Path]::GetFullPath($candidate)
                        $bits = [uint64]$entry.bits
                        if ($bits -eq 0) { throw 'Invalid upload rate.' }
                        $desired[(RuleName $path)] = @{ path=$path; bits=$bits }
                    }
                    $before = Snapshot
                    try { Reconcile $desired } catch {
                        $failure = $_.Exception.Message
                        try { Reconcile $before } catch { $failure += " Rollback: " + $_.Exception.Message }
                        throw $failure
                    }
                    Reply $true $desired.Count ''
                } catch { Reply $false 0 $_.Exception.Message }
            }
        } catch { Reply $false 0 $_.Exception.Message }
        finally {
            # EOF also occurs when the GUI crashes or is terminated.
            if ($held) {
                if ($available) { try { Reconcile @{} } catch { [Console]::Error.WriteLine($_.Exception.Message) } }
                $mutex.ReleaseMutex()
            }
            $mutex.Dispose()
        }
        """;

    public async Task ApplyAsync(IEnumerable<AppLimit> limits, CancellationToken cancellationToken = default)
    {
        var selected = limits.Select(x => x.Validate()).Where(x => x.Upload > 0)
            .GroupBy(x => Path.GetFullPath(x.Path), StringComparer.OrdinalIgnoreCase)
            .Select(group => new { path = group.Key, bits = checked((ulong)group.Last().Upload * 8UL) }).ToArray();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!IsAdministrator) throw new UnauthorizedAccessException("Windows 系统上传限速需要管理员权限。");
            await EnsureWorkerAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await SendAsync(JsonSerializer.Serialize(new { rules = selected })).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (disposed || (!IsAdministrator && worker == null)) return;
            await EnsureWorkerAsync().ConfigureAwait(false);
            try { await SendAsync("""{"rules":[]}""").ConfigureAwait(false); }
            finally { await CloseWorkerAsync().ConfigureAwait(false); }
        }
        finally { gate.Release(); }
    }

    async Task EnsureWorkerAsync()
    {
        if (worker is { HasExited: false }) return;
        if (worker != null) await CloseWorkerAsync().ConfigureAwait(false);
        string exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var utf8 = new UTF8Encoding(false);
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", WorkerScript })
            start.ArgumentList.Add(arg);
        // Load only the Windows-supplied NetQos module in the privileged helper.
        start.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
        worker = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Windows QoS 组件。");
        errorOutput = worker.StandardError.ReadToEndAsync();
        try { await ReadResponseAsync().ConfigureAwait(false); }
        catch { await CloseWorkerAsync().ConfigureAwait(false); throw; }
    }

    async Task SendAsync(string json)
    {
        try
        {
            await worker!.StandardInput.WriteLineAsync(json).ConfigureAwait(false);
            await worker.StandardInput.FlushAsync().ConfigureAwait(false);
            await ReadResponseAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or JsonException)
        {
            await CloseWorkerAsync().ConfigureAwait(false);
            throw;
        }
    }

    async Task ReadResponseAsync()
    {
        string? line = await worker!.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40)).ConfigureAwait(false);
        if (line == null)
        {
            string detail = errorOutput is { IsCompletedSuccessfully: true } ? errorOutput.Result.Trim() : "";
            throw new IOException("Windows QoS 组件已退出。" + detail);
        }
        using var result = JsonDocument.Parse(line);
        if (!result.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException("Windows QoS 未确认更改。" + result.RootElement.GetProperty("error").GetString());
        Volatile.Write(ref count, result.RootElement.GetProperty("count").GetInt32());
    }

    async Task CloseWorkerAsync()
    {
        var process = worker;
        worker = null;
        if (process == null) return;
        try
        {
            process.StandardInput.Close();
            // Closing stdin lets the helper reconcile its own policies before exit.
            // Do not terminate a helper mid-transaction on a slow WMI provider.
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(40)).ConfigureAwait(false);
            if (errorOutput != null)
            {
                string error = (await errorOutput.ConfigureAwait(false)).Trim();
                if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException("Windows QoS 清理失败。" + error);
            }
            Volatile.Write(ref count, 0);
        }
        finally { process.Dispose(); errorOutput = null; }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            if (worker != null)
            {
                try { await SendAsync("""{"rules":[]}""").ConfigureAwait(false); }
                finally { await CloseWorkerAsync().ConfigureAwait(false); }
            }
        }
        finally { gate.Release(); }
    }
}
