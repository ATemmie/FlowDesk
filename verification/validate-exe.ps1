param(
    [Parameter(Mandatory=$true)][string]$Exe,
    [Parameter(Mandatory=$true)][string]$Root
)
$ErrorActionPreference='Stop'
$exePath=(Resolve-Path -LiteralPath $Exe).Path
$rootPath=(Resolve-Path -LiteralPath $Root).Path
$container=Join-Path $rootPath ('isolated-'+[guid]::NewGuid().ToString('N'))
$null=New-Item -Path $container -ItemType Directory
$path=Join-Path $container 'FlowDesk.exe'
Copy-Item -LiteralPath $exePath -Destination $path
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing,WindowsBase
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class QaWindowPrint {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int left,top,right,bottom; }
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dest, int flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect bounds);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
'@
$null=[QaWindowPrint]::SetProcessDPIAware()
function SaveWindow($handle,$file) {
    $rect=New-Object QaWindowPrint+Rect
    if(![QaWindowPrint]::GetWindowRect($handle,[ref]$rect)){throw 'GetWindowRect failed'}
    $bmp=New-Object Drawing.Bitmap ($rect.right-$rect.left),($rect.bottom-$rect.top)
    $g=[Drawing.Graphics]::FromImage($bmp)
    try {
        $dc=$g.GetHdc()
        try { if(![QaWindowPrint]::PrintWindow($handle,$dc,2)){throw 'PrintWindow failed'} }
        finally { $g.ReleaseHdc($dc) }
        $bmp.Save($file,[Drawing.Imaging.ImageFormat]::Png)
    } finally { $g.Dispose();$bmp.Dispose() }
}
function FindControl($root,$property,$value) {
    $condition=New-Object Windows.Automation.PropertyCondition $property,$value
    return $root.FindFirst([Windows.Automation.TreeScope]::Descendants,$condition)
}
function WaitTest([scriptblock]$condition,[string]$reason,[int]$seconds=16) {
    $timer=[Diagnostics.Stopwatch]::StartNew()
    do {
        $v=& $condition
        if($v){return $v}
        Start-Sleep -Milliseconds 100
    } while($timer.Elapsed.TotalSeconds -lt $seconds)
    throw "Timed out: $reason"
}
function InvokeButton($button) {
    if(!$button.Current.IsEnabled){throw "Button is disabled: $($button.Current.Name)"}
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function HashIfExists($file) {
    if(Test-Path -LiteralPath $file){return (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash}
    return 'absent'
}
function ProxyValue {
    $r=Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
    $conn=Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings\Connections' -ErrorAction SilentlyContinue
    $blob=if($conn.DefaultConnectionSettings){[Convert]::ToBase64String($conn.DefaultConnectionSettings)}else{''}
    return ('{0}|{1}|{2}|{3}|{4}' -f $r.ProxyEnable,$r.ProxyServer,$r.ProxyOverride,$r.AutoConfigURL,$blob)
}
function CanConnect([int]$port) {
    $client=[Net.Sockets.TcpClient]::new()
    try {return $client.ConnectAsync('127.0.0.1',$port).Wait(700) -and $client.Connected}
    catch {return $false} finally {$client.Dispose()}
}
$rulesFile=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FlowDesk\rules.json'
$pendingLease=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FlowDesk\windows-proxy-lease.json'
if(Test-Path -LiteralPath $pendingLease){throw 'A user proxy recovery journal exists. This smoke test will leave that existing session untouched.'}
$initialRuleHash=HashIfExists $rulesFile
$initialProxy=ProxyValue
$app=$null
$report=[ordered]@{sourceSHA256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash;fileBytes=(Get-Item -LiteralPath $path).Length;initialSidecarCount=@(Get-ChildItem $container -File).Count-1}
try {
    $start=[Diagnostics.ProcessStartInfo]::new($path)
    $start.WorkingDirectory=$container
    $start.UseShellExecute=$false
    $start.EnvironmentVariables['DOTNET_BUNDLE_EXTRACT_BASE_DIR']=Join-Path $rootPath 'bundle-runtime'
    $start.EnvironmentVariables['DOTNET_ROOT']=Join-Path $rootPath 'unused-dotnet-root'
    $start.EnvironmentVariables['DOTNET_MULTILEVEL_LOOKUP']='0'
    $app=[Diagnostics.Process]::Start($start)
    $main=WaitTest {
        $app.Refresh()
        if($app.HasExited){throw "Application exited $($app.ExitCode) before showing a window"}
        if($app.MainWindowHandle -ne [IntPtr]::Zero){
            [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
        }
    } 'standalone application window' 30
    $report['windowTitle']=$main.Current.Name
    $installedRuntimeModules=@($app.Modules | Where-Object { $_.FileName -match '\\dotnet\\shared\\Microsoft\.' })
    $report['modulesFromInstalledDotnetSharedFramework']=$installedRuntimeModules.Count
    if($installedRuntimeModules.Count){throw 'Standalone release unexpectedly loaded modules from the installed shared .NET runtime'}
    $id=[Windows.Automation.AutomationElement]::AutomationIdProperty
    $name=[Windows.Automation.AutomationElement]::NameProperty
    $test=WaitTest { $c=FindControl $main $id 'TestButton'; if($c -and $c.Current.IsEnabled){$c} } 'benchmark button'
    $pause=WaitTest { $c=FindControl $main $id 'PauseButton'; if($c -and $c.Current.IsEnabled){$c} } 'active engine'
    InvokeButton $test
    $notice=WaitTest { $c=FindControl $main $id 'Notice'; if($c -and $c.Current.Name.StartsWith('测速通过')){$c} } 'benchmark completion' 25
    $report['guiBenchmark']=$notice.Current.Name
    SaveWindow $app.MainWindowHandle (Join-Path $rootPath 'release-window.png')
    $access=FindControl $main $id 'AccessButton'
    InvokeButton $access
    $modal=WaitTest {
        $processWindows=[Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,
            (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::ProcessIdProperty),$app.Id))
        foreach($w in $processWindows){ $ep=FindControl $w $id 'EndpointText'; if($ep){return $w} }
        $child=FindControl $main $id 'EndpointText'
        if($child){return $main}
    } 'connection-address dialog'
    $endpoint=(FindControl $modal $id 'EndpointText').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
    $port=([Uri]$endpoint).Port
    if($port -lt 1 -or !(CanConnect $port)){throw "Advertised port does not accept a local connection."}
    $report['listeningBeforeExit']=$true
    $back=FindControl $modal $name '返回'
    InvokeButton $back
    Start-Sleep -Milliseconds 250
    if(!$app.CloseMainWindow()){throw 'Unable to request normal close'}
    if(!$app.WaitForExit(15000)){throw 'Application failed to close normally'}
    $report['exitCode']=$app.ExitCode
    $report['listenerClosed']=!(CanConnect $port)
    $report['unchangedRules']=$initialRuleHash -eq (HashIfExists $rulesFile)
    $report['unchangedSystemProxy']=$initialProxy -ceq (ProxyValue)
    if($app.ExitCode -ne 0 -or !$report.listenerClosed -or !$report.unchangedRules -or !$report.unchangedSystemProxy){throw 'Post-exit state mismatch'}
    $report['passed']=$true
} catch { $report['error']=$_.Exception.ToString(); throw } finally {
    if($app -and !$app.HasExited) {
        $null=$app.CloseMainWindow()
        if(!$app.WaitForExit(7000)){$app.Kill();$app.WaitForExit(4000)}
    }
    if($app){$app.Dispose()}
    $report|ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $rootPath 'release-results.json') -Encoding utf8
    $report|ConvertTo-Json -Depth 4
}
