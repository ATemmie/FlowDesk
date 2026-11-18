$ErrorActionPreference = 'Stop'
$folder = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Locktime Software\NetLimiter'
Add-Type -TypeDefinition @'
using System;
using System.Reflection;
using System.IO;
public static class ProbeVendorResolve {
    public static void Enable(string folder) {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, args) => {
            string name = new AssemblyName(args.Name).Name;
            if (name != Path.GetFileName(name) || name.EndsWith(".resources")) return null;
            string file = Path.Combine(folder, name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        };
    }
}
'@
[ProbeVendorResolve]::Enable($folder)
$null = [Reflection.Assembly]::LoadFrom((Join-Path $folder 'NetLimiter.dll'))
$client = [NetLimiter.Service.NLClient]::new()
try {
    $client.Connect()
    $filters = @($client.Filters | ForEach-Object { [string]$_.Id })
    $rules = @($client.Rules | ForEach-Object { [string]$_.Id })
    [ordered]@{
        enabled = $client.IsLimiterEnabled; state = [string]$client.State
        filters = $filters; rules = $rules
    } | ConvertTo-Json -Depth 3 -Compress
} finally { $client.Dispose() }
