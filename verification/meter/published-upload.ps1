param([Parameter(Mandatory=$true)][string]$Exe,[Parameter(Mandatory=$true)][string]$Report,[Parameter(Mandatory=$true)][string]$Probe)
$ErrorActionPreference='Stop'
$r=[ordered]@{ok=$false;utc=[datetime]::UtcNow.ToString('o');admin=$false}
$gui=$null; $expected=$null; $created=$false; $verifiedBefore=$false
$profile=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FlowDesk\rules.json'
function Qos { @(Get-NetQosPolicy -PolicyStore ActiveStore | Where-Object Name -like 'FlowDesk.*') }
function TraceNames {
    $lines=& (Join-Path $env:SystemRoot 'System32\logman.exe') query -ets
    if($LASTEXITCODE -ne 0){throw 'Cannot enumerate ETW sessions'}
    return @($lines | Where-Object {$_ -match '^\s*FlowDesk\.Network\.'} | ForEach-Object {($_.Trim() -split '\s+')[0]})
}
function UiLabel($root,[string]$id){
    $c=[Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$id)
    $e=$root.FindFirst([Windows.Automation.TreeScope]::Descendants,$c)
    if($null -eq $e){return ''}
    return [string]$e.Current.Name
}
function Dump { [IO.File]::WriteAllText($Report,($r|ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false)) }
try {
    $r.admin=([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if(!$r.admin){throw 'UAC was not approved.'}
    $r.sha256=(Get-FileHash -LiteralPath $Exe -Algorithm SHA256).Hash
    $r.bytes=(Get-Item -LiteralPath $Exe).Length
    $r.stageFiles=@(Get-ChildItem -LiteralPath (Split-Path $Exe) -File).Count
    if(@(Get-Process FlowDesk -ErrorAction SilentlyContinue).Count){throw 'Another FlowDesk instance is running; no changes made.'}
    $r.qosBefore=@(Qos).Count
    $r.etwBefore=@(TraceNames).Count
    if($r.qosBefore -ne 0 -or $r.etwBefore -ne 0){throw 'A product policy or trace is already active; no changes made.'}
    if(Test-Path -LiteralPath $profile){throw 'A real user rule file exists; no changes made.'}
    $verifiedBefore=$true
    $wanted=ConvertTo-Json -Compress -InputObject @([ordered]@{Path=$Probe;Download=0;Upload=262144})
    $expected=[Text.Encoding]::UTF8.GetBytes($wanted)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($profile))
    $f=[IO.File]::Open($profile,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    $created=$true
    try {$f.Write($expected,0,$expected.Length);$f.Flush($true)}finally{$f.Dispose()}
    $r.testProfileCreated=$true
    Add-Type -AssemblyName UIAutomationClient
    $gui=Start-Process -FilePath $Exe -ArgumentList '--upload' -WindowStyle Minimized -PassThru
    $ready=$false
    for($i=0;$i -lt 80;$i++){
        Start-Sleep -Milliseconds 250; $gui.Refresh()
        if($gui.HasExited){throw 'Published UI process exited before readiness.'}
        if($gui.MainWindowHandle -eq 0){continue}
        $root=[Windows.Automation.AutomationElement]::FromHandle($gui.MainWindowHandle)
        $title=UiLabel $root 'StateTitle'; $detail=UiLabel $root 'StateDetail'
        if($detail -match '^1\s'){ $ready=$true;break }
    }
    $r.title=$title; $r.detail=$detail
    if(!$ready){throw 'The upload UI did not report one configured policy.'}
    $noMeter=-join ([char[]]@(0x6d4b,0x91cf,0x4e0d,0x53ef,0x7528))
    if($detail.Contains($noMeter)){throw 'Published native meter reported unavailable.'}
    $policies=@(Qos); $r.qosDuring=$policies.Count
    $matched=@($policies|Where-Object {$_.AppPathNameMatchCondition -ieq $Probe -and [uint64]$_.ThrottleRateActionBitsPerSecond -eq 2097152})
    $r.matchingControlledPolicy=$matched.Count -eq 1
    $r.etwDuring=@(TraceNames).Count
    $r.guiListeningPorts=@(Get-NetTCPConnection -OwningProcess $gui.Id -State Listen -ErrorAction SilentlyContinue).Count
    if(!$r.matchingControlledPolicy -or $r.etwDuring -ne 1){throw 'Policy or live ETW session not present.'}
    $server=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0);$server.Start()
    try {
        $peer=Start-Process -FilePath $Probe -ArgumentList @('--peer',[string]$server.LocalEndpoint.Port) -WindowStyle Hidden -PassThru
        $accept=$server.AcceptTcpClientAsync()
        if(!$accept.Wait(10000)){throw 'Local test client did not arrive.'}
        $socket=$accept.Result; $socket.ReceiveTimeout=10000; $socket.SendTimeout=10000
        try {
            $stream=$socket.GetStream(); $buffer=[byte[]]::new(65536);$left=2097152
            while($left -gt 0){$taken=$stream.Read($buffer,0,[Math]::Min($left,$buffer.Length));if($taken -eq 0){throw 'Unexpected end of test flow.'};$left-=$taken}
            for($i=0;$i -lt 48;$i++){$stream.Write($buffer,0,$buffer.Length)}
            $r.loopbackReceived=2097152;$r.loopbackSent=3145728
            $hot=$false
            for($i=0;$i -lt 15;$i++){
                Start-Sleep -Milliseconds 180
                $up=UiLabel $root 'UpSpeed';$down=UiLabel $root 'DownSpeed'
                if($up -match '[1-9]' -and $down -match '[1-9]'){$hot=$true;break}
            }
            $r.guiSawActiveRates=$hot
        }finally{$socket.Dispose()}
        if(!$peer.WaitForExit(10000) -or $peer.ExitCode -ne 0){throw 'Local test peer failed.'}
    }finally{$server.Stop()}
    $r.completed=$true
} catch { $r.error=$_.Exception.Message }
finally {
    if($null -ne $gui){
        try {
            if(!$gui.HasExited){[void]$gui.CloseMainWindow(); if(!$gui.WaitForExit(20000)){throw 'The window did not close gracefully.'}}
            $r.guiExited=$gui.HasExited
        }catch{$r.cleanupError=$_.Exception.Message}
    }
    if($verifiedBefore){
        $r.qosAfter=@(Qos).Count;$r.etwAfter=@(TraceNames).Count
        if($null -ne $gui){$r.portsAfter=@(Get-NetTCPConnection -OwningProcess $gui.Id -State Listen -ErrorAction SilentlyContinue).Count}
    }
    if($created -and (Test-Path -LiteralPath $profile) -and [Convert]::ToBase64String([IO.File]::ReadAllBytes($profile)) -ceq [Convert]::ToBase64String($expected)){
        [IO.File]::Delete($profile)
    }
    $r.profileOriginalStateRestored=!(Test-Path -LiteralPath $profile)
    $r.ok=($r.completed -and $r.guiSawActiveRates -and $r.guiExited -and $r.qosAfter -eq 0 -and $r.etwAfter -eq 0 -and $r.portsAfter -eq 0 -and $r.profileOriginalStateRestored)
    Dump
}
if(!$r.ok){exit 1}
