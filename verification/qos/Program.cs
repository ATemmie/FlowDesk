using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Flow.Core;
using Flow.Desktop;

if (args is ["steam-info"] or ["steam-open"])
{
    string installed = SteamAccess.FindExecutable() ?? throw new Exception("Missing Steam");
    if (!SteamAccess.IsClient(installed) || SteamAccess.IsClient(Path.Combine(Path.GetTempPath(),"steam.exe"))) throw new Exception("Steam identity mismatch");
    Console.WriteLine(SteamAccess.ReadSavedLimit(installed));
    Console.WriteLine(SteamAccess.DescribeTarget(1048576));
    Console.WriteLine(SteamAccess.DescribeTarget(0));
    if (args[0] == "steam-open") SteamAccess.OpenDownloads(installed);
    return;
}
string executable = Environment.ProcessPath!;
string report = Path.Combine(AppContext.BaseDirectory, "qos-result.json");
var findings = new Dictionary<string, object?>();
void Save() => File.WriteAllText(report, JsonSerializer.Serialize(findings, new JsonSerializerOptions { WriteIndented = true }));
var rule = new AppLimit(executable, 0, 131072);
if (args is ["crash-child"])
{
    await using var qos = new NativeUpload();
    await qos.ApplyAsync([rule]);
    Console.WriteLine("ARMED");
    await Task.Delay(TimeSpan.FromMinutes(2));
    return;
}

async Task<long[]> ReadRates()
{
    var ps = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
    foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
        "$ErrorActionPreference='Stop'; foreach ($p in @(Get-NetQosPolicy -PolicyStore ActiveStore)) { if ($p.AppPathNameMatchCondition -eq $env:FLOWDESK_PROBE_PATH -and $p.Name -like 'FlowDesk.697d163ae8674bf6.*') { [Console]::WriteLine($p.ThrottleRateAction) } }" }) ps.ArgumentList.Add(arg);
    ps.Environment["FLOWDESK_PROBE_PATH"] = executable;
    using var process = Process.Start(ps)!;
    string result = await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new Exception("Independent policy query returned " + process.ExitCode);
    return result.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray();
}

async Task<double?> Upload()
{
    try
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        var payload = new byte[1024 * 1024];
        using var content = new ByteArrayContent(payload);
        var timer = Stopwatch.StartNew();
        using var result = await client.PostAsync("https://speed.cloudflare.com/__up", content);
        result.EnsureSuccessStatusCode();
        return Math.Round(payload.Length / 1024 / timer.Elapsed.TotalSeconds, 1);
    }
    catch (Exception ex) { findings["measurementError"] = ex.GetBaseException().Message; return null; }
}

try
{
    findings["admin"] = NativeUpload.IsAdministrator;
    if (!NativeUpload.IsAdministrator) throw new UnauthorizedAccessException("A standard token cannot create the temporary test policy.");
    findings["baselineKiBps"] = await Upload(); Save();
    await using var qos = new NativeUpload();
    await qos.ApplyAsync([rule]);
    findings["acknowledgedPolicies"] = qos.AppliedCount;
    findings["appliedBitsPerSecond"] = await ReadRates(); Save();
    findings["limitedKiBps"] = await Upload(); Save();
    await qos.ApplyAsync([rule with { Upload = 65536 }]);
    findings["updatedBitsPerSecond"] = await ReadRates();
    await qos.ClearAsync();
    findings["afterClear"] = await ReadRates(); Save();
    findings["restoredKiBps"] = await Upload(); Save();
    using var child = Process.Start(new ProcessStartInfo(executable, "crash-child") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true })!;
    try
    {
        if (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25)) != "ARMED") throw new Exception("Crash-test child did not activate its test policy.");
        findings["beforeCrash"] = await ReadRates(); Save();
    }
    finally
    {
        if (!child.HasExited) child.Kill();
        await child.WaitForExitAsync();
    }
    for (int attempt = 0; attempt < 8; attempt++)
    {
        var remaining = await ReadRates();
        findings["afterCrash"] = remaining;
        if (remaining.Length == 0) break;
        await Task.Delay(500);
    }
    bool Checked(string key, params long[] expected) => findings[key] is long[] actual && actual.SequenceEqual(expected);
    if (!Checked("appliedBitsPerSecond",1048576) || !Checked("updatedBitsPerSecond",524288) || !Checked("beforeCrash",1048576) || !Checked("afterClear") || !Checked("afterCrash"))
        throw new InvalidDataException("Independent active policy verification failed.");
    findings["complete"] = true;
}
catch (Exception ex) { findings["error"] = ex.Message; Environment.ExitCode = 1; }
finally { Save(); }
