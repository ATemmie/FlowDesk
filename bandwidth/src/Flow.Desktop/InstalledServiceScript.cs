namespace Flow.Desktop;

internal static class InstalledServiceScript
{
    const string LoadApi = """
        Add-Type -TypeDefinition @'
        using System;
        using System.IO;
        using System.Reflection;
        public static class FlowVendorLoader {
            public static void Install(string directory) {
                AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e) {
                    string name = new AssemblyName(e.Name).Name;
                    if (name != Path.GetFileName(name) || name.EndsWith(".resources")) return null;
                    string candidate = Path.Combine(directory, name + ".dll");
                    return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
                };
            }
        }
        '@
        [FlowVendorLoader]::Install($install)
        [void][Reflection.Assembly]::LoadFrom((Join-Path $install 'NetLimiter.dll'))
        function CapabilityProblem($svc) {
            $license=$svc.License
            if(!$license.IsRegistered -and $license.IsExpired -and $license.IsExtendedExpired){
                return '原厂 NetLimiter 试用已到期，当前授权无法创建限速规则。'
            }
            $sample=[NetLimiter.Service.LimitRule]::new([NetLimiter.Service.RuleDir]::In,[uint32]1024)
            if(!$license.SupporetedFeatures.IsCreateRuleSupported($sample)){
                return '原厂当前版本或授权不支持按程序双向限速。'
            }
            if(!$svc.IsLimiterEnabled){return 'NetLimiter 限速总开关已关闭，请在原软件中启用。'}
            return ''
        }
        """;
    internal const string Probe = """
        $ErrorActionPreference='Stop'
        $ProgressPreference='SilentlyContinue'
        $WarningPreference='SilentlyContinue'
        [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
        $install=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Locktime Software\NetLimiter'
        try {
        """ + "\n" + LoadApi + "\n" + """
            $svc=[NetLimiter.Service.NLClient]::new()
            $svc.Connect()
            $issue=CapabilityProblem $svc
            [Console]::Out.WriteLine((ConvertTo-Json -Compress -InputObject @{ok=[bool](!$issue);reason=[string]$issue}))
        } catch {
            [Console]::Out.WriteLine((ConvertTo-Json -Compress -InputObject @{ok=$false;reason='暂时无法通过本机 NetLimiter API 确认服务与授权状态。'}))
        } finally {if($svc){$svc.Dispose()}}
        """;
    internal const string Code = """
        $ErrorActionPreference='Stop'
        $ProgressPreference='SilentlyContinue'
        $WarningPreference='SilentlyContinue'
        $utf8=New-Object Text.UTF8Encoding($false)
        [Console]::InputEncoding=$utf8
        [Console]::OutputEncoding=$utf8
        $install=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Locktime Software\NetLimiter'
        $stateDir=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FlowDesk'
        $journal=Join-Path $stateDir 'owned-service-filters-v1.json'
        $records=@{}
        $held=$false
        $ready=$false
        $exitCode=0
        function Reply($ok,$count,$errorText) {
            [Console]::Out.WriteLine((ConvertTo-Json -Compress -InputObject @{ok=[bool]$ok; count=[int]$count; error=[string]$errorText}))
            [Console]::Out.Flush()
        }
        function Reason($e) {
            while ($e.InnerException) {$e=$e.InnerException}
            return $e.Message
        }
        function FlushRecords {
            [void][IO.Directory]::CreateDirectory($stateDir)
            $tmp=$journal+'.'+[Guid]::NewGuid().ToString('N')+'.tmp'
            try {
                $json=ConvertTo-Json -InputObject @($records.Values) -Depth 5 -Compress
                [IO.File]::WriteAllText($tmp,$json,$utf8)
                if ([IO.File]::Exists($journal)){[IO.File]::Replace($tmp,$journal,[NullString]::Value)}else{[IO.File]::Move($tmp,$journal)}
            } finally {if([IO.File]::Exists($tmp)){[IO.File]::Delete($tmp)}}
        }
        function OpenClient {
            $svc=[NetLimiter.Service.NLClient]::new()
            try { $svc.Connect(); return $svc } catch { $svc.Dispose(); throw }
        }
        function SnapshotClient {
            if($script:client){$script:client.Dispose()}
            $script:client=OpenClient
        }
        function CurrentFilter($rec) {
            $items=@($client.Filters | Where-Object { $_.Id -eq $rec.id })
            if($items.Count -eq 0){return $null}
            $f=$items[0]
            if($f.IsPredefined -or $f.Name -cne ('FlowDesk.'+$rec.id) -or $f.Functions.Count -ne 1 -or
                $f.Functions[0] -isnot [NetLimiter.Service.FFAppIdEqual] -or $f.Functions[0].Values.Count -ne 1 -or
                $f.Functions[0].Values[0].Path -ine $rec.path -or $f.BaseFilters.Count -ne 0){
                throw '本工具创建的筛选器已被外部更改，已保留。'
            }
            return $f
        }
        function OwnedRules($rec) {
            $known=@($rec.inId,$rec.outId)
            $all=@($client.Rules | Where-Object { $_.FilterId -eq $rec.id })
            foreach($r in $all){
                if($r.IsPredefined -or $r -isnot [NetLimiter.Service.LimitRule] -or $known -notcontains $r.Id){
                    throw '筛选器中有其他来源的规则，已保留。'
                }
            }
            return $all
        }
        function Exact($rec) {
            if(!(CurrentFilter $rec)){return $false}
            $rs=@(OwnedRules $rec)
            foreach($expected in @(@{id=$rec.inId;dir='In';size=$rec.down},@{id=$rec.outId;dir='Out';size=$rec.up})){
                if(!$expected.id){continue}
                $r=@($rs|Where-Object Id -eq $expected.id)
                if($r.Count -ne 1 -or !$r[0].IsEnabled -or $r[0].Dir.ToString() -cne $expected.dir -or $r[0].LimitSize -ne $expected.size){return $false}
            }
            return $true
        }
        function RemoveOwned($rec) {
            $f=CurrentFilter $rec
            if($null -ne $f){
                $rs=@(OwnedRules $rec)
                if(@($client.Filters | Where-Object {$_.BaseFilters -contains $rec.id}).Count){throw '筛选器已被其他筛选器引用，已保留。'}
                foreach($r in $rs){$client.RemoveRule($r)}
                SnapshotClient
                $f=CurrentFilter $rec
                if($null -ne $f){
                    if(@(OwnedRules $rec).Count -gt 0){throw '服务尚未确认移除本工具规则。'}
                    $client.RemoveFilter($f)
                    SnapshotClient
                    if(CurrentFilter $rec){ throw '服务尚未确认移除本工具筛选器。' }
                }
            }
            $records.Remove($rec.id)
            FlushRecords
        }
        function CreateOwned($entry) {
            $f=[NetLimiter.Service.Filter]::new('FlowDesk.pending')
            $f.Name='FlowDesk.'+$f.Id
            $id=[NetLimiter.Service.AppId]::new($entry.path)
            if($id.IsWild -or $id.IsAppEmpty){throw '服务需要准确的应用路径。'}
            $f.Functions.Add([NetLimiter.Service.FFAppIdEqual]::new($id))
            $inRule=$null
            $outRule=$null
            if($entry.down){$inRule=[NetLimiter.Service.LimitRule]::new([NetLimiter.Service.RuleDir]::In,[uint32]$entry.down)}
            if($entry.up){$outRule=[NetLimiter.Service.LimitRule]::new([NetLimiter.Service.RuleDir]::Out,[uint32]$entry.up)}
            $rec=[pscustomobject]@{id=$f.Id;path=$entry.path;down=$entry.down;up=$entry.up;inId=$inRule.Id;outId=$outRule.Id}
            $records[$f.Id]=$rec
            FlushRecords
            [void]$client.AddFilter($f)
            if($null -ne $inRule){[void]$client.AddRule($f.Id,$inRule)}
            if($null -ne $outRule){[void]$client.AddRule($f.Id,$outRule)}
            SnapshotClient
            if(!(Exact $rec)){throw '服务未确认新的限速规则。'}
            return $rec
        }
        function Reconcile($wanted) {
            SnapshotClient
            if($wanted.Count -gt 0){$issue=CapabilityProblem $client; if($issue){throw $issue}}
            $keep=@{}
            foreach($entry in $wanted.Values){
                $found=$null
                foreach($rec in @($records.Values)){
                    if($rec.path -ieq $entry.path -and $rec.down -eq $entry.down -and $rec.up -eq $entry.up -and (Exact $rec)){
                        $found=$rec; break
                    }
                }
                if($null -eq $found){$found=CreateOwned $entry}
                $keep[$found.id]=$true
            }
            foreach($rec in @($records.Values)){if(!$keep.ContainsKey($rec.id)){RemoveOwned $rec}}
        }
        try {
            $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $mutex=[Threading.Mutex]::new($false,'Global\FlowDesk.InstalledApi.33715e45.'+$sid)
            try {$held=$mutex.WaitOne(0)} catch [Threading.AbandonedMutexException] {$held=$true}
            if(!$held){throw '已有带宽台实例连接到原厂服务。'}
        """ + "\n" + LoadApi + "\n" + """
            $client=OpenClient
            $admin=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
            if($client.GetIsElevationRequired() -and !$admin){throw '原厂服务要求管理员权限，请允许 Windows 权限提示后重试。'}
            if([IO.File]::Exists($journal)){
                $saved=[IO.File]::ReadAllText($journal,$utf8)|ConvertFrom-Json
                foreach ($rec in $saved){
                    [void][Guid]::ParseExact([string]$rec.id,'D')
                    if(!$rec.path -or ![IO.Path]::IsPathRooted($rec.path)){throw '本工具的服务规则记录损坏。'}
                    $records[$rec.id]=$rec
                }
            }
            $ready=$true
            if($records.Count){Reconcile @{}}
            $previous=@{}
            Reply $true 0 ''
            while ($null -ne ($line=[Console]::In.ReadLine())){
                try {
                    $wanted=@{}
                    foreach($e in ($line|ConvertFrom-Json)){
                        $p=[string]$e.Path
                        if(![IO.Path]::IsPathRooted($p) -or $p.IndexOfAny([char[]]'*?') -ge 0){throw '无效程序路径。'}
                        $p=[IO.Path]::GetFullPath($p)
                        $d=[uint32]$e.Download; $u=[uint32]$e.Upload
                        if($d -or $u){$wanted[$p]=@{path=$p;down=$d;up=$u}}
                    }
                    try {Reconcile $wanted} catch {
                        $message=Reason $_.Exception
                        try {Reconcile $previous} catch {$message+=' 恢复上次状态时发生错误：'+(Reason $_.Exception)}
                        throw $message
                    }
                    $previous=$wanted
                    Reply $true $wanted.Count ''
                } catch {Reply $false 0 (Reason $_.Exception)}
            }
        } catch {Reply $false 0 (Reason $_.Exception)}
        finally {
            if($ready -and $records.Count){try {Reconcile @{}}catch{$exitCode=2}}
            if($client){$client.Dispose()}
            if($held){$mutex.ReleaseMutex()}
            if($mutex){$mutex.Dispose()}
        }
        exit $exitCode
        """;
}
