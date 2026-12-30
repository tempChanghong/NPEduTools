# Same production transaction code, synthetic tasks/processes, private files only.
$ErrorActionPreference='Stop'
$projectRoot=Split-Path $PSScriptRoot -Parent
. (Join-Path $projectRoot 'installer/guard-maintenance.ps1')
$scratch=Join-Path $projectRoot ('.artifacts/guard-maintenance-tests/'+[guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($scratch) | Out-Null
$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
$sid=$identity.User.Value;$identity.Dispose()
$self=[Diagnostics.Process]::GetCurrentProcess();$testSession=$self.SessionId;$self.Dispose()
$defaultData=GuardData $sid 'default'
if ($defaultData -ne (Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'NPEduTools\config\guard')) { throw 'Default data path does not match native KnownFolder.' }
$script:checks=@();$script:runs=0
function Check([string]$Name,[bool]$Value) {
    if (-not $Value) { throw ('FAIL: '+$Name) }
    $script:checks+=$Name;Write-Output ('PASS: '+$Name)
}
function Throws([string]$Name,[scriptblock]$Work,[string]$Pattern) {
    $errorMessage=$null
    try { & $Work | Out-Null } catch { $errorMessage=$_.Exception.Message }
    Check $Name ($null -ne $errorMessage -and $errorMessage -match $Pattern)
}
$newProtectedRoot = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) ('NPEduTools-PathTest-' + [guid]::NewGuid().ToString('N'))
AssertProtectedInstallerTree $newProtectedRoot
Check 'a fresh Program Files destination passes without creating a directory' (-not [IO.Directory]::Exists($newProtectedRoot))
Throws 'a user-owned install root is rejected before starting an elevated helper' {
    AssertProtectedInstallerTree $env:LOCALAPPDATA
} 'not administrator-owned|writable by a non-administrator'
Throws 'a volume root cannot become the installation root' {
    AssertProtectedInstallerTree ([IO.Path]::GetPathRoot($newProtectedRoot))
} 'requires a local subdirectory'
function TaskXml([string]$Role,[string]$Root,[string]$Pipe,[string]$Sid) {
    $exe=switch($Role) { 'App' {Join-Path $Root 'app\NPEduTools.App.exe'} 'Host' {Join-Path $Root 'app\Host\NPEduTools.Host.exe'} default {Join-Path $Root 'app\Guard\svchost.exe'} }
    $args=if ($Pipe -eq 'default') { if ($Role -in @('Guard','Login')) { '--default-pipe' } else { '' } } else { '--pipe "'+$Pipe+'"' }
    if ($Role -eq 'App') { $args+=' --guard-recovery' }
    if ($Role -eq 'Login') { $args+=' --at-login' }
    $args=$args.Trim()
    $command=[Security.SecurityElement]::Escape($exe);$wd=[Security.SecurityElement]::Escape((Split-Path $exe))
    return '<Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><RegistrationInfo><Source>NPEduTools.Guard.v2</Source></RegistrationInfo><Principals><Principal id="User"><UserId>'+ $Sid+'</UserId><LogonType>InteractiveToken</LogonType></Principal></Principals><Actions Context="User"><Exec><Command>'+$command+'</Command><Arguments>'+$args+'</Arguments><WorkingDirectory>'+$wd+'</WorkingDirectory></Exec></Actions></Task>'
}
function Fixture([string]$Name,[switch]$Default) {
    $root=Join-Path $scratch ($Name+'\installed');$data=Join-Path $scratch ($Name+'\data');$transaction=Join-Path $scratch ($Name+'\transaction')
    foreach($directory in @($data,$transaction,(Join-Path $root 'app\Host'),(Join-Path $root 'app\Guard'))) { [IO.Directory]::CreateDirectory($directory) | Out-Null }
    foreach($file in @('app\NPEduTools.App.exe','app\Host\NPEduTools.Host.exe','app\Guard\svchost.exe')) { [IO.File]::WriteAllText((Join-Path $root $file),'NOT EXECUTABLE fixture') }
    $pipe=if ($Default) { 'default' } else { 'NPEduTools.Test.Maintenance.'+[guid]::NewGuid().ToString('N') };$key=(GuardHash ($sid+'|'+$pipe)).Substring(0,24)
    $registration=@{Generation=[guid]::NewGuid().ToString();App=@{Id=$PID;StartedUtcTicks=1};Upstream=$null;BundleDirectory=(Join-Path $root 'app')}
    WriteGuardJson (Join-Path $data 'registration.json') $registration
    $folder=[pscustomobject]@{Rows=@{};Deleted=@();Registered=@();Launched=@();FailDelete=$null;FailRun=$false;DropRun=$false;FailRegisterAfter=-1;DropRegistration=$null}
    $folder | Add-Member ScriptMethod GetTasks { param($flags) return @($this.Rows.Values) }
    $folder | Add-Member ScriptMethod DeleteTask { param($name,$flags) if ($this.FailDelete -eq $name) { $this.FailDelete=$null;throw 'Synthetic deletion failure' };$this.Rows.Remove($name);$this.Deleted+=$name }
    $folder | Add-Member ScriptMethod RegisterTask {
        param($name,$xml,$flags,$user,$password,$logon,$sddl)
        if ($this.Registered.Count -eq $this.FailRegisterAfter) { throw 'Synthetic registration failure' }
        $task=[pscustomobject]@{Name=$name;Xml=$xml}
        if ($this.DropRegistration -ne $name) { $this.Rows[$name]=$task }
        $this.Registered+=$name
        return $task
    }
    $folder | Add-Member ScriptMethod GetTask {
        param($name)
        if (-not $this.Rows.ContainsKey($name)) { throw 'Fixture task missing.' }
        $task=[pscustomobject]@{Name=$name;Folder=$this}
        $task | Add-Member ScriptMethod Run {
            param($value)
            if ($this.Folder.FailRun) { $this.Folder.FailRun=$false;throw 'Synthetic guardian restart failure' }
            $script:runs++;$this.Folder.Launched+=$this.Name
            # A Task Scheduler request still succeeds if Guard immediately exits
            # at its installer marker check.
            if (-not $this.Folder.DropRun -and
                -not [IO.File]::Exists((Join-Path $script:active.Root 'app\guard-maintenance.json'))) {
                $script:active.Running=$true
            }
        }
        return $task
    }
    foreach($role in @('Guard','Login','App','Host')) {
        $name='NPEduTools.Guard.'+$key+'.'+$role
        $folder.Rows[$name]=[pscustomobject]@{Name=$name;Xml=(TaskXml $role $root $pipe $sid)}
    }
    $script:active=[pscustomobject]@{Root=$root;Data=$data;DataByEndpoint=@{$pipe=$data};Transaction=$transaction;Journal=(Join-Path $transaction 'journal.json');Folder=$folder;Generation=$registration.Generation;Running=$true;NeverStops=$false;Pipe=$pipe;Key=$key;CommandLine=$null}
    return $script:active
}
# Substitute only environmental adapters. No production scheduler/process is touched.
function GuardData([string]$Sid,[string]$Endpoint) {
    if ($Sid -ne $sid -or -not $script:active.DataByEndpoint.ContainsKey($Endpoint)) { throw 'Fixture data ownership mismatch' }
    return $script:active.DataByEndpoint[$Endpoint]
}
function OwnedGuardProcesses([string]$Root) {
    if ($Root -ne $script:active.Root) { throw 'Fixture process scope mismatch' }
    $stop=ReadGuardJson (Join-Path $script:active.Data 'stop.json')
    if (-not $script:active.NeverStops -and $null -ne $stop -and $stop.Generation -eq $script:active.Generation) {
        $script:active.Running=$false
    }
    if ($script:active.Running) {
        $path=Join-Path $Root 'app\Guard\svchost.exe'
        $arguments=if($script:active.Pipe -eq 'default'){'--default-pipe'}else{'--pipe "'+$script:active.Pipe+'"'}
        $line=if($null -ne $script:active.CommandLine){$script:active.CommandLine}else{'"'+$path+'" '+$arguments}
        return @([pscustomobject]@{ProcessId=12345;ExecutablePath=$path;CommandLine=$line;SessionId=$testSession})
    }
    return @()
}
function Invoke-CimMethod($InputObject,[string]$MethodName) { return [pscustomobject]@{ReturnValue=0;Sid=$sid} }
function MaintenanceWithoutScheduler([string]$Action,$Fixture) {
    # Exercise the real helper entry point, including its journal/ACL/results logic.
    # Only COM creation is faulted in a private child process; no Windows service is stopped.
    $runner=Join-Path $scratch 'scheduler-unavailable.ps1'
    if (-not [IO.File]::Exists($runner)) {
        [IO.File]::WriteAllText($runner,@'
param([string]$Helper,[string]$Action,[string]$Root,[string]$Transaction,[string]$Calls)
function New-Object {
    param([string]$ComObject)
    [IO.File]::WriteAllText($Calls,$ComObject)
    throw 'Injected Task Scheduler unavailable'
}
& $Helper -Action $Action -InstallRoot $Root -TransactionDirectory $Transaction
exit $LASTEXITCODE
'@)
    }
    $prefix=Join-Path $Fixture.Transaction ($Action+'-outage-'+[guid]::NewGuid().ToString('N'))
    $calls=$prefix+'-calls.txt'
    $arguments='-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "'+$runner+'" -Helper "'+(Join-Path $projectRoot 'installer/guard-maintenance.ps1')+'" -Action '+$Action+' -Root "'+$Fixture.Root+'" -Transaction "'+$Fixture.Transaction+'" -Calls "'+$calls+'"'
    $start=[Diagnostics.ProcessStartInfo]::new()
    $start.FileName="$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe";$start.Arguments=$arguments
    $start.UseShellExecute=$false;$start.CreateNoWindow=$true;$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
    # Retain the process handle from creation, even when local cleanup exits quickly.
    $child=[Diagnostics.Process]::new();$child.StartInfo=$start
    $null=$child.Start()
    $stdout=$child.StandardOutput.ReadToEndAsync();$stderr=$child.StandardError.ReadToEndAsync()
    try {
        if (-not $child.WaitForExit(15000)) {
            $child.Kill();$child.WaitForExit()
            throw 'Private maintenance helper timed out.'
        }
        [IO.File]::WriteAllText(($prefix+'-stdout.txt'),$stdout.Result)
        [IO.File]::WriteAllText(($prefix+'-stderr.txt'),$stderr.Result)
        return [pscustomobject]@{ExitCode=$child.ExitCode;SchedulerCalled=[IO.File]::Exists($calls)}
    } finally { $child.Dispose() }
}
function InterruptInitialCheckpoint($Fixture,[int]$WriteNumber=1) {
    # The helper owns no real tasks/processes. Exit before the selected journal
    # write, skipping normal catch/finally recovery as an abrupt process exit would.
    $runner=Join-Path $scratch 'interrupt-initial-checkpoint.ps1'
    if (-not [IO.File]::Exists($runner)) {
        [IO.File]::WriteAllText($runner,@'
param([string]$Helper,[string]$InputPath)
$ErrorActionPreference='Stop'
. $Helper
$script:testState=ReadGuardJson $InputPath
function CurrentGuardTasks($Folder) { return @($script:testState.Tasks) }
function OwnedGuardProcesses([string]$Root) {
    if ($Root -cne $script:testState.Root) { throw 'Private process boundary mismatch.' }
    return @()
}
function GuardData([string]$Sid,[string]$Endpoint) {
    if ($Sid -cne $script:testState.Sid -or $Endpoint -cne $script:testState.Pipe) { throw 'Private task boundary mismatch.' }
    return $script:testState.Data
}
$script:writer=${function:WriteGuardJson}
$script:journalWrites=0
function WriteGuardJson([string]$Path,$Value) {
    if ($Path -ceq $script:testState.Journal) {
        $script:journalWrites++
        if ($script:journalWrites -eq $script:testState.WriteNumber) {
            [IO.File]::WriteAllText($script:testState.Reached,('before journal persistence '+$script:journalWrites))
            [Environment]::Exit(91)
        }
    }
    & $script:writer $Path $Value
}
PrepareGuardMaintenance $script:testState.Root $script:testState.Journal $null
throw 'Expected checkpoint was not reached.'
'@)
    }
    $inputPath=Join-Path $Fixture.Transaction 'interruption-input.json'
    $reached=Join-Path $Fixture.Transaction 'interruption-reached.txt'
    WriteGuardJson $inputPath @{Root=$Fixture.Root;Data=$Fixture.Data;Sid=$sid;Pipe=$Fixture.Pipe;Journal=$Fixture.Journal;Tasks=@($Fixture.Folder.Rows.Values);Reached=$reached;WriteNumber=$WriteNumber}
    $start=[Diagnostics.ProcessStartInfo]::new()
    $start.FileName="$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
    $start.Arguments='-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "'+$runner+'" -Helper "'+(Join-Path $projectRoot 'installer/guard-maintenance.ps1')+'" -InputPath "'+$inputPath+'"'
    $start.UseShellExecute=$false;$start.CreateNoWindow=$true;$start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
    $child=[Diagnostics.Process]::new();$child.StartInfo=$start
    try {
        $null=$child.Start()
        $stdout=$child.StandardOutput.ReadToEndAsync();$stderr=$child.StandardError.ReadToEndAsync()
        if (-not $child.WaitForExit(15000)) { $child.Kill();$child.WaitForExit();throw 'Private checkpoint fixture timed out.' }
        [IO.File]::WriteAllText((Join-Path $Fixture.Transaction 'interruption-stdout.txt'),$stdout.Result)
        [IO.File]::WriteAllText((Join-Path $Fixture.Transaction 'interruption-stderr.txt'),$stderr.Result)
        Check ('private helper exits abruptly before journal write '+$WriteNumber) ($child.ExitCode -eq 91 -and [IO.File]::Exists($reached))
    } finally { $child.Dispose() }
}
function CheckLocalUpgradeHandoff {
    # Simulate the authenticated desktop and its application task. Keep the
    # production journal, nonce checks and guard Prepare/Restore implementations.
    function AssertProtectedInstallerItem($Item,[bool]$MayWriteChildren) {
        if (-not $Item.FullName.StartsWith($scratch+'\',[StringComparison]::OrdinalIgnoreCase)) {
            throw 'Private local upgrade fixture path expected.'
        }
    }
    & {
        $instance=[pscustomobject]@{Name='NPEduTools.App.exe';ExecutablePath=(Join-Path $scratch 'app\NPEduTools.App.exe')}
        function Get-CimInstance { return $instance }
        Check 'exact path and role match' (@(OwnedLocalUpgradeRuntime $scratch).Count -eq 1)
        foreach ($other in @((Join-Path $scratch 'app\Host\NPEduTools.Host.exe'),(Join-Path $scratch 'other\NPEduTools.App.exe'),$null)) {
            $instance.ExecutablePath=$other
            Throws 'unknown, mismatched or foreign runtime blocks handoff' { OwnedLocalUpgradeRuntime $scratch } 'LOCAL_UPGRADE_RUNTIME'
        }
        $instance.ExecutablePath=$null
        Check 'exiting process without image is still busy' (@(OwnedLocalUpgradeRuntime $scratch -WaitForExit).Count -eq 1)
        $instance.ExecutablePath=Join-Path $scratch 'other\NPEduTools.App.exe'
        Throws 'visible foreign image still blocks exit' { OwnedLocalUpgradeRuntime $scratch -WaitForExit } 'LOCAL_UPGRADE_RUNTIME'
        $instance=@()
        Check 'exit requires a fresh empty scan' (@(OwnedLocalUpgradeRuntime $scratch -WaitForExit).Count -eq 0)
    }
    function OwnedLocalUpgradeRuntime([string]$Root,[switch]$WaitForExit) {
        if ($Root -ne $script:active.Root) { throw 'Private local runtime scope mismatch.' }
        return $script:upgradeRuntime
    }
    & {
        $f=Fixture 'worker-pair' -Default
        $main=[pscustomobject]@{Name='NPEduTools.Host.exe';CommandLine='"C:\Program Files\Host.exe"';SessionId=7;ProcessId=19;CreationDate=1}
        $probe=[pscustomobject]@{Name=$main.Name;CommandLine='';ParentProcessId=19;SessionId=7;ProcessId=20;CreationDate=2}
        $script:upgradeRuntime=@($probe,$main)
        foreach ($mode in 'bridge','monitor','ipc','calendar','schedule','powerpoint') {
            $probe.CommandLine=$main.CommandLine+' --'+$mode+'-worker --observe-ms 3000'
            Check ('same-image child is not a second Host: '+$mode) (
                @(PrimaryLocalUpgradeRuntime $f.Root).Count -eq 1 -and @(OwnedLocalUpgradeRuntime $f.Root).Count -eq 2)
        }
        $probe.ParentProcessId=10
        Throws 'foreign parent rejected' { PrimaryLocalUpgradeRuntime $f.Root } 'LOCAL_UPGRADE_RUNTIME'
        $probe.ParentProcessId=19
        $probe.CreationDate=0
        Throws 'reused parent rejected' { PrimaryLocalUpgradeRuntime $f.Root } 'LOCAL_UPGRADE_RUNTIME'
        $probe.CreationDate=2
        $probe.CommandLine=$main.CommandLine+' --pipe --monitor-worker'
        Throws 'worker token inside argument is not a worker' { PrimaryLocalUpgradeRuntime $f.Root } 'Multiple Host'
        $probe.CommandLine=$main.CommandLine+' --monitor-worker'
        $script:upgradeRuntime=@($probe)
        Throws 'orphan is not a desktop Host' { PrimaryLocalUpgradeRuntime $f.Root } 'LOCAL_UPGRADE_RUNTIME'
    }
    function LocalUpgradePublisherExists([int]$ProcessId,[datetime]$Written) {
        return $ProcessId -eq $setup.Id
    }
    function WriteLocalUpgradeSignal([string]$Path,[string[]]$Lines,[bool]$Replace) {
        if ([IO.File]::Exists($Path) -and -not $Replace) { throw 'Local upgrade signal already exists.' }
        [IO.File]::WriteAllLines($Path,$Lines)
        if ($Path -eq $signals.Request -or $Path -eq $signals.Commit) {
            $exe=Join-Path $f.Root 'app\NPEduTools.App.exe'
            $blocked=$false
            try { [IO.File]::Open($exe,'Open','Write','ReadWrite').Dispose() }
            catch [IO.IOException] { $blocked=$true }
            Check 'handoff locks original files through commit' $blocked
        }
        if ($Path -eq $signals.Request) {
            if ($scenario -eq 'ADDED') {
                $added=Join-Path $f.Root 'app\added.dll'
                [IO.File]::WriteAllText($added,'changed')
                [IO.File]::SetAttributes($added,'Hidden')
            }
            Check 'local request is published while guard tasks are intact' ($f.Folder.Rows.Count -eq 4 -and
                -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')) -and $Lines[1] -eq [string]$setup.Id)
            [IO.File]::WriteAllLines($signals.Ready,[string[]]@($Lines[0],$decision))
        }
        if ($Path -eq $signals.Commit) {
            Check 'local commit waits for guarded prepare and binds the original nonce' ($f.Folder.Rows.Count -eq 0 -and
                [IO.File]::Exists((Join-Path $f.Data 'stop.json')) -and (ReadLocalUpgradeSignal $signals.Request)[0] -ceq $Lines[0])
            $script:upgradeRuntime=@()
        }
    }
    $setup=[pscustomobject]@{Id=$PID;SessionId=7;HasExited=$false}
    & {
        $f=Fixture 'removed-maintenance' -Default
        $f.Running=$false
        $guard=Join-Path $f.Root 'app\Guard\svchost.exe'
        [IO.File]::Delete($guard)
        $script:upgradeRuntime=@([pscustomobject]@{Name='NPEduTools.App.exe'})
        Throws 'cannot rebuild a running handoff' { PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup } 'LOCAL_UPGRADE_UNAVAILABLE'
        $script:upgradeRuntime=@()
        function AssertProtectedInstallerTree($Path) { throw 'Synthetic unsafe parent' }
        Throws 'missing maintenance checks original root before writing' { PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup } 'unsafe parent'
        Check 'failed recovery takes no ownership' (-not [IO.Directory]::Exists((Join-Path $f.Root 'maintenance')) -and $f.Folder.Rows.Count -eq 4)
        function AssertProtectedInstallerTree($Path) { if ($Path -ne $f.Root) { throw 'Wrong repair path' } }
        PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
        $j=ReadGuardJson $f.Journal
        Throws 'cannot complete without restored guardian' { CompleteInstalledGuard $j $f.Folder $f.Journal } 'incomplete'
        [IO.File]::WriteAllText($guard,'Restored inert fixture')
        CompleteInstalledGuard $j $f.Folder $f.Journal
        Check 'idle reinstall preserves tasks without launching anything' ($f.Folder.Rows.Count -eq 4 -and $f.Folder.Launched.Count -eq 0 -and
            [IO.File]::Exists((LocalUpgradePaths $f.Root).Lock) -and -not [IO.File]::Exists($j.Marker))
        $f=Fixture 'missing-resident-task' -Default
        $f.Folder.Rows.Remove('NPEduTools.Guard.'+$f.Key+'.Guard')
        Throws 'running resident requires its rollback task' { PrepareGuardMaintenance $f.Root $f.Journal $f.Folder } 'no matching owned task group'
        Check 'no partial transaction when rollback impossible' ($f.Folder.Rows.Count -eq 3 -and -not [IO.File]::Exists($f.Journal))
    }
    & {
        $folder=Join-Path $scratch 'details'
        $null=[IO.Directory]::CreateDirectory($folder)
        $ready=Join-Path $folder 'local-upgrade-ready.txt'
        $hint=Join-Path $folder 'local-upgrade-detail.txt'
        $id=[guid]::NewGuid().ToString('N')
        [IO.File]::WriteAllLines($ready,[string[]]@($id,'BUSY'))
        [IO.File]::WriteAllLines($hint,[string[]]@($id,'DRAFT'))
        Throws 'correlated refusal hint' { ReadLocalUpgradeDecision $ready $id } 'BUSY: DRAFT'
        foreach ($bad in @("other|DRAFT","$id|READY","$id|STUDY|other")) {
            [IO.File]::WriteAllLines($hint,$bad.Split('|'))
            Throws 'foreign or malformed hint cannot alter a refusal' { ReadLocalUpgradeDecision $ready $id } 'BUSY: NPEduTools'
        }
        [IO.File]::WriteAllText($hint,('x'*129))
        $request=Join-Path $folder 'request.txt'
        [IO.File]::WriteAllText($request,$id)
        RemoveLocalUpgradeSignals @{Request=$request;Ready=$ready;Commit=(Join-Path $folder 'commit.txt');Detail=$hint} $id
        Check 'unreadable optional hint cannot hold request or reply' (-not [IO.File]::Exists($request) -and -not [IO.File]::Exists($ready))
    }
    $budget=@{Ready=@{Elapsed=[TimeSpan]::FromSeconds(39)};Request=@{Elapsed=[TimeSpan]::FromSeconds(100)}}
    CheckUpgradeBudget $budget
    $budget.Ready.Elapsed=[TimeSpan]::FromSeconds(40)
    Throws 'bound READY preparation before legacy grant expiry' { CheckUpgradeBudget $budget } 'LOCAL_UPGRADE_EXPIRED'
    $budget.Ready.Elapsed=[TimeSpan]::FromSeconds(16)
    $budget.Request.Elapsed=[TimeSpan]::FromSeconds(105)
    Throws 'late READY cannot exceed request lifetime' { CheckUpgradeBudget $budget } 'LOCAL_UPGRADE_EXPIRED'
    foreach ($scenario in @('EXPIRED','HELD','ADDED','MARKER','BUSY','POLICY','UNAVAILABLE','HOST-ONLY','OTHER-SESSION','MAINTENANCE','READY','READY-COMPLETE','READY-INCOMPLETE')) {
        $decision=if ($scenario -in @('EXPIRED','HELD','ADDED','MARKER','MAINTENANCE','READY-COMPLETE','READY-INCOMPLETE')) { 'READY' } else { $scenario }
        $f=Fixture ('local-upgrade-'+$scenario) -Default
        $originalTasks=@($f.Folder.Rows.Values)
        $signals=LocalUpgradePaths $f.Root
        [IO.Directory]::CreateDirectory((Split-Path $signals.Request)) | Out-Null
        $script:upgradeRuntime=@(
            [pscustomobject]@{Name='NPEduTools.App.exe';SessionId=$setup.SessionId;ProcessId=761;CreationDate=1},
            [pscustomobject]@{Name='NPEduTools.Host.exe';CommandLine='"C:\Program Files\NPEduTools\app\Host\NPEduTools.Host.exe"';SessionId=$setup.SessionId;ProcessId=762;CreationDate=2}
        )
        if ($scenario -in @('EXPIRED','HELD')) {
            $exe=Join-Path $f.Root 'app\NPEduTools.App.exe'
            if ($scenario -eq 'EXPIRED') {
                & {
                    function CheckUpgradeBudget($Budget) {
                        if ($f.Folder.Rows.Count -eq 0) { throw 'LOCAL_UPGRADE_EXPIRED: synthetic late prepare' }
                    }
                    Throws 'expiry after guardian pause prevents COMMIT' {
                        PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
                    } 'LOCAL_UPGRADE_EXPIRED'
                }
                Check 'expired preparation leaves app and host running' ($script:upgradeRuntime.Count -eq 2)
            } else {
                $reader=[IO.File]::OpenRead($exe)
                try {
                    Throws 'reader remains after runtime exit' {
                        PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
                    } 'LOCAL_UPGRADE_SNAPSHOT'
                } finally { $reader.Dispose() }
                Check 'release check follows commit' ($script:upgradeRuntime.Count -eq 0)
            }
            $beforeRuns=$script:runs
            try { RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal }
            finally { $script:runs=$beforeRuns }
            Check ('rollback restores tasks and cleans handoff on '+$scenario) ($f.Folder.Rows.Count -eq 4 -and
                -not [IO.File]::Exists($signals.Request) -and -not [IO.File]::Exists($signals.Commit) -and
                -not [IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')))
            [IO.File]::Open($exe,'Open','Write','None').Dispose()
        } elseif ($scenario -in @('ADDED','MARKER')) {
            $marker=Join-Path $f.Root 'app\guard-maintenance.json'
            if ($scenario -eq 'MARKER') { [IO.File]::WriteAllText($marker,'prior') }
            Throws ('snapshot rejects '+$scenario) {
                PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
            } 'LOCAL_UPGRADE_SNAPSHOT'
            Check ('no tasks changed, journal or signal left on '+$scenario) ($f.Folder.Rows.Count -eq 4 -and
                -not [IO.File]::Exists($signals.Request) -and -not [IO.File]::Exists($f.Journal))
            if ($scenario -eq 'MARKER') { Check 'foreign maintenance retained' ([IO.File]::ReadAllText($marker) -ceq 'prior') }
            [IO.File]::Open((Join-Path $f.Root 'app\NPEduTools.App.exe'),'Open','Write','None').Dispose()
        } elseif ($scenario -in @('HOST-ONLY','OTHER-SESSION')) {
            if ($scenario -eq 'HOST-ONLY') { $script:upgradeRuntime=@($script:upgradeRuntime[1]) }
            else { $script:upgradeRuntime[0].SessionId=8 }
            Throws ('local upgrade must not take over '+$scenario) {
                PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
            } 'LOCAL_UPGRADE_RUNTIME'
            Check ('no signal or task mutation on '+$scenario) ($f.Folder.Rows.Count -eq 4 -and
                -not [IO.File]::Exists($signals.Request) -and -not [IO.File]::Exists($f.Journal))
        } elseif ($scenario -eq 'MAINTENANCE') {
            $stopPath=Join-Path $f.Data 'stop.json'
            WriteGuardJson $stopPath @{Generation=$f.Generation;Reason='Maintenance'}
            $priorStop=GuardFileSnapshot $stopPath
            Throws 'running local upgrade refuses an explicit stop before requesting an App relaunch' {
                PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
            } 'original account is in guardian maintenance'
            $different=@($originalTasks | Where-Object { $f.Folder.Rows[$_.Name].Xml -cne $_.Xml })
            Check 'running local upgrade preserves the explicit stop, task quartet and original processes' (
                (GuardFileSnapshot $stopPath) -ceq $priorStop -and $f.Folder.Rows.Count -eq 4 -and $different.Count -eq 0 -and
                $script:upgradeRuntime.Count -eq 2 -and $f.Folder.Deleted.Count -eq 0 -and $f.Folder.Registered.Count -eq 0 -and
                $f.Folder.Launched.Count -eq 0 -and -not [IO.File]::Exists($f.Journal) -and
                -not [IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')) -and
                -not [IO.File]::Exists((Join-Path $f.Transaction 'local-upgrade-restart.json')))
        } elseif ($decision -ne 'READY') {
            Throws ('local handoff stops before maintenance on '+$decision) {
                PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
            } ('LOCAL_UPGRADE_'+$decision)
            Check ('local handoff preserves all runtime and guard tasks on '+$decision) ($f.Folder.Rows.Count -eq 4 -and
                $script:upgradeRuntime.Count -eq 2 -and -not [IO.File]::Exists($f.Journal))
        } else {
            PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
            $journal=ReadGuardJson $f.Journal
            Throws 'local restart cannot run during an unfinished maintenance journal' {
                RestartLocalUpgrade $f.Root $journal $f.Transaction $f.Folder
            } 'did not complete'
            if ($scenario -in @('READY-COMPLETE','READY-INCOMPLETE')) {
                Check 'running local upgrade journals the original task restore' ($journal.RestoreTasksOnComplete -eq $true)
                [IO.File]::WriteAllText((Join-Path $f.Root 'app\NPEduTools.App.exe'),'NEW VERSION fixture')
                $result=MaintenanceWithoutScheduler 'Complete' $f
                Check 'running local upgrade cannot complete if login tasks cannot be restored' (
                    $result.ExitCode -eq 1 -and $result.SchedulerCalled -and $f.Folder.Rows.Count -eq 0 -and
                    (ReadGuardJson $f.Journal).Phase -eq 'Prepared' -and [IO.File]::Exists($journal.Marker))
                CompleteInstalledGuard (ReadGuardJson $f.Journal) $f.Folder $f.Journal
                $different=@($originalTasks | Where-Object { $f.Folder.Rows[$_.Name].Xml -cne $_.Xml })
                Check 'running local upgrade restores the exact quartet before relaunching App' (
                    $f.Folder.Rows.Count -eq 4 -and $different.Count -eq 0 -and $f.Folder.Launched.Count -eq 0 -and
                    (ReadGuardJson $f.Journal).Phase -eq 'Installed' -and -not [IO.File]::Exists($journal.Marker))
            } else {
                $previousRuns=$script:runs
                try { RestoreGuardMaintenance $journal $f.Folder $f.Journal }
                finally { $script:runs=$previousRuns }
            }
            $f.Folder | Add-Member -Force ScriptMethod GetTask {
                param($name)
                if (-not $this.Rows.ContainsKey($name)) { throw 'Test task missing.' }
                $task=[pscustomobject]@{Name=$name;Folder=$this}
                $task | Add-Member ScriptMethod RunEx {
                    param($arguments,$flags,$session,$sid)
                    $this.Folder.Launched+= [pscustomobject]@{Name=$this.Name;Flags=$flags;Session=$session;Sid=$sid}
                    $script:upgradeRuntime=@(
                        [pscustomobject]@{Name='NPEduTools.App.exe';SessionId=$session;ProcessId=763;CreationDate=3},
                        [pscustomobject]@{Name='NPEduTools.Host.exe';CommandLine='"C:\Program Files\NPEduTools\app\Host\NPEduTools.Host.exe"';SessionId=$session;ProcessId=764;CreationDate=4}
                    )
                }
                return $task
            }
            $launches=$f.Folder.Launched.Count
            $registrations=$f.Folder.Registered.Count
            if ($scenario -eq 'READY') {
                $resumeFile=Join-Path $f.Transaction 'local-upgrade-restart.json'
                $record=ReadGuardJson $resumeFile
                $app=[pscustomobject]@{Name='NPEduTools.App.exe';SessionId=7;ProcessId=761;CreationDate=1}
                $service=[pscustomobject]@{Name='NPEduTools.Host.exe';CommandLine='"C:\Program Files\NPEduTools\app\Host\NPEduTools.Host.exe"';SessionId=7;ProcessId=762;CreationDate=2}
                $script:upgradeRuntime=@($app)
                $app.ProcessId=888
                Throws 'never start Host for replaced App' { RestartLocalUpgrade $f.Root $journal $f.Transaction $f.Folder } 'Desktop changed'
                $app.ProcessId=761
                $app.SessionId=9
                Throws 'reject different rollback session' { RestartLocalUpgrade $f.Root $journal $f.Transaction $f.Folder } 'another Windows session'
                $app.SessionId=7
                & {
                    function Invoke-CimMethod { return [pscustomobject]@{ReturnValue=0;Sid='S-1-5-18'} }
                    Throws 'reject another account in same session' { RestartLocalUpgrade $f.Root $journal $f.Transaction $f.Folder } 'another Windows session'
                }
                $hostName='NPEduTools.Guard.'+$f.Key+'.Host'
                $saved=$f.Folder.Rows[$hostName]
                $f.Folder.Rows.Remove($hostName)
                Throws 'missing Host definition cannot launch' { RestartLocalUpgrade $f.Root $journal $f.Transaction $f.Folder } 'missing or changed'
                $f.Folder.Rows[$hostName]=$saved
                Check 'no unsafe launch' ($f.Folder.Launched.Count -eq $launches)
                foreach ($case in @('both','app','host')) {
                    WriteGuardJson $resumeFile $record
                    $script:upgradeRuntime=@($app,$service)
                    if ($case -eq 'app') { $script:upgradeRuntime=@($app) }
                    if ($case -eq 'host') { $script:upgradeRuntime=@($service) }
                    RestartLocalUpgrade $f.Root $journal $f.Transaction $f.Folder
                    if ($case -ne 'both') {
                        $launches++
                        $role=if ($case -eq 'app') { '.Host' } else { '.App' }
                        Check ('relaunch only '+$role) ($f.Folder.Launched[-1].Name.EndsWith($role))
                    }
                    Check ('rollback survivor: '+$case) ($f.Folder.Launched.Count -eq $launches -and -not [IO.File]::Exists($resumeFile))
                }
                $script:upgradeRuntime=@()
                WriteGuardJson $resumeFile $record
            }
            if ($scenario -eq 'READY-INCOMPLETE') {
                $loginTask='NPEduTools.Guard.'+$f.Key+'.Login'
                $loginDefinition=$f.Folder.Rows[$loginTask]
                $f.Folder.Rows.Remove($loginTask)
                Throws 'App and Host alone cannot complete the original session restart' {
                    RestartLocalUpgrade $f.Root (ReadGuardJson $f.Journal) $f.Transaction $f.Folder
                } 'incomplete guardian login registration'
                Check 'incomplete login registration retains the restart record without recreating the missing task' (
                    $script:upgradeRuntime.Count -eq 2 -and $f.Folder.Launched.Count -eq $launches+1 -and
                    $f.Folder.Rows.Count -eq 3 -and $f.Folder.Registered.Count -eq $registrations -and
                    [IO.File]::Exists((Join-Path $f.Transaction 'local-upgrade-restart.json')))
                $f.Folder.Rows[$loginTask]=$loginDefinition
            }
            RestartLocalUpgrade $f.Root (ReadGuardJson $f.Journal) $f.Transaction $f.Folder
            $restart=$f.Folder.Launched[-1]
            Check ('local upgrade starts the original interactive session once after '+ $scenario) ($restart.Name.EndsWith('.App') -and
                $restart.Flags -eq 12 -and $restart.Session -eq $setup.SessionId -and $restart.Sid -eq $sid -and
                $f.Folder.Launched.Count -eq $launches+1 -and $f.Folder.Registered.Count -eq $registrations -and
                -not [IO.File]::Exists((Join-Path $f.Transaction 'local-upgrade-restart.json')))
            RestartLocalUpgrade $f.Root (ReadGuardJson $f.Journal) $f.Transaction $f.Folder
            Check ('repeated local restart does not launch again after '+ $scenario) ($f.Folder.Launched.Count -eq $launches+1)
        }
        Check ('local handoff withdraws owned signals on '+$scenario) (-not [IO.File]::Exists($signals.Request) -and
            -not [IO.File]::Exists($signals.Ready) -and -not [IO.File]::Exists($signals.Commit))
    }

    foreach ($keepMaintenance in @($false,$true)) {
        $f=Fixture ('idle-local-upgrade-'+$keepMaintenance) -Default
        [IO.Directory]::CreateDirectory((Split-Path (LocalUpgradePaths $f.Root).Request)) | Out-Null
        $stopPath=Join-Path $f.Data 'stop.json'
        if ($keepMaintenance) { WriteGuardJson $stopPath @{Generation=$f.Generation;Reason='Maintenance'} }
        $priorStop=GuardFileSnapshot $stopPath
        $originalTasks=@($f.Folder.Rows.Values)
        $script:upgradeRuntime=@()
        PrepareLocalUpgrade $f.Root $f.Journal $f.Folder $setup
        $journal=ReadGuardJson $f.Journal
        Check ('idle local upgrade prepares but does not reserve an App restart ('+$keepMaintenance+')') (
            $f.Folder.Rows.Count -eq 0 -and [IO.File]::Exists($journal.Marker) -and
            -not [IO.File]::Exists((Join-Path $f.Transaction 'local-upgrade-restart.json')))
        [IO.File]::WriteAllText((Join-Path $f.Root 'app\NPEduTools.App.exe'),'NEW VERSION fixture')
        $result=MaintenanceWithoutScheduler 'Complete' $f
        Check ('idle local upgrade needs Task Scheduler to restore existing login tasks ('+$keepMaintenance+')') (
            $result.ExitCode -eq 1 -and $result.SchedulerCalled -and [IO.File]::Exists($journal.Marker) -and
            (ReadGuardJson $f.Journal).Phase -eq 'Prepared')
        CompleteInstalledGuard (ReadGuardJson $f.Journal) $f.Folder $f.Journal
        $different=@($originalTasks | Where-Object { $f.Folder.Rows[$_.Name].Xml -cne $_.Xml })
        Check ('idle local upgrade keeps all original tasks and stops without launching a program ('+$keepMaintenance+')') (
            $f.Folder.Rows.Count -eq 4 -and $different.Count -eq 0 -and $f.Folder.Launched.Count -eq 0 -and
            (GuardFileSnapshot $stopPath) -ceq $priorStop -and -not [IO.File]::Exists($journal.Marker))
        $result=MaintenanceWithoutScheduler 'Complete' $f
        Check ('completed idle upgrade does not repeat task registration ('+$keepMaintenance+')') (
            $result.ExitCode -eq 0 -and -not $result.SchedulerCalled -and $f.Folder.Registered.Count -eq 4)
        $result=MaintenanceWithoutScheduler 'RestartLocalUpgrade' $f
        Check ('idle local upgrade completes without asking Task Scheduler to start App or Host ('+$keepMaintenance+')') (
            $result.ExitCode -eq 0 -and -not $result.SchedulerCalled -and $f.Folder.Launched.Count -eq 0)
    }

    $f=Fixture 'local-upgrade-interruption' -Default
    $signals=LocalUpgradePaths $f.Root
    [IO.Directory]::CreateDirectory((Split-Path $signals.Request)) | Out-Null
    $nonce=[guid]::NewGuid().ToString('N')
    $foreignNonce=[guid]::NewGuid().ToString('N')
    $lock=LockLocalUpgrade $signals.Lock
    try {
        Throws 'local handoff has one exclusive writer' {
            $secondLock=LockLocalUpgrade $signals.Lock
            $secondLock.Dispose()
        } 'LOCAL_UPGRADE_BUSY'
        [IO.File]::WriteAllLines($signals.Request,[string[]]@($nonce,[string]$setup.Id))
        [IO.File]::WriteAllLines($signals.Ready,[string[]]@($foreignNonce,'READY'))
        [IO.File]::WriteAllLines($signals.Commit,[string[]]@($nonce))
        Throws 'local handoff preserves an active publisher' { ClearAbandonedLocalUpgrade $f.Root $signals } 'LOCAL_UPGRADE_BUSY'
        Check 'active and nonmatching signals remain unchanged' ((ReadLocalUpgradeSignal $signals.Request)[0] -ceq $nonce -and
            (ReadLocalUpgradeSignal $signals.Ready)[0] -ceq $foreignNonce -and [IO.File]::Exists($signals.Commit))
        [IO.File]::WriteAllLines($signals.Request,[string[]]@($nonce,[string]($setup.Id+1)))
        $guardMarker=Join-Path $f.Root 'app\guard-maintenance.json'
        [IO.File]::WriteAllText($guardMarker,'{}')
        Throws 'an abandoned publisher still defers to the original guardian journal' { ClearAbandonedLocalUpgrade $f.Root $signals } 'originating guardian journal'
        Check 'stale cleanup leaves outstanding maintenance intact' ([IO.File]::Exists($guardMarker) -and [IO.File]::Exists($signals.Request))
        [IO.File]::Delete($guardMarker)
        ClearAbandonedLocalUpgrade $f.Root $signals
        Check 'stale uncommitted handoff clears only its own nonce' (-not [IO.File]::Exists($signals.Request) -and
            -not [IO.File]::Exists($signals.Commit) -and (ReadLocalUpgradeSignal $signals.Ready)[0] -ceq $foreignNonce)
    } finally { $lock.Dispose() }
}
try {
    Check 'default instance uses current account LocalAppData KnownFolder' ($null -ne $defaultData)
    CheckLocalUpgradeHandoff

    $f=Fixture 'standalone-install-complete'
    $original=@($f.Folder.Rows.Values)
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    [IO.File]::WriteAllText((Join-Path $f.Root 'app\NPEduTools.App.exe'),'NEW VERSION fixture')
    $journal=ReadGuardJson $f.Journal
    CompleteInstalledGuard $journal $f.Folder $f.Journal
    $mismatched=@($original | Where-Object { $f.Folder.Rows[$_.Name].Xml -cne $_.Xml })
    Check 'standalone completion restores the exact owned task definitions without starting a process' ($f.Folder.Rows.Count -eq 4 -and $mismatched.Count -eq 0 -and $f.Folder.Launched.Count -eq 0)
    Check 'standalone completion removes only its stop and marker after committing the installed checkpoint' ((ReadGuardJson $f.Journal).Phase -eq 'Installed' -and -not [IO.File]::Exists($journal.Marker) -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')))
    CompleteInstalledGuard (ReadGuardJson $f.Journal) $null $f.Journal
    Check 'already installed checkout does not require Task Scheduler or reinstall tasks' ($f.Folder.Registered.Count -eq 4)

    $f=Fixture 'standalone-explicit-maintenance'
    $loginTask='NPEduTools.Guard.'+$f.Key+'.Login'
    $f.Folder.Rows[$loginTask].Xml=$f.Folder.Rows[$loginTask].Xml.Replace('<Actions','<Settings><Enabled>false</Enabled></Settings><Actions')
    $disabledXml=$f.Folder.Rows[$loginTask].Xml
    $stopPath=Join-Path $f.Data 'stop.json'
    WriteGuardJson $stopPath @{Generation=$f.Generation;Reason='Maintenance'}
    $stop=GuardFileSnapshot $stopPath
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    CompleteInstalledGuard (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'a pre-existing explicit maintenance stop is restored byte for byte' ((GuardFileSnapshot $stopPath) -ceq $stop -and $f.Folder.Launched.Count -eq 0)
    Check 'a disabled login task remains disabled after completion' ($f.Folder.Rows[$loginTask].Xml -ceq $disabledXml)

    $f=Fixture 'standalone-registration-interrupted'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $f.Folder.FailRegisterAfter=1
    Throws 'failure after registering the first task is reported' {
        CompleteInstalledGuard $journal $f.Folder $f.Journal
    } 'Synthetic registration failure'
    Check 'partially restored tasks remain fenced by the original maintenance marker and stop' ([IO.File]::Exists($journal.Marker) -and (ReadGuardJson $f.Journal).Phase -eq 'Prepared' -and (ReadGuardJson (Join-Path $f.Data 'stop.json')).InstallerTransaction -eq $journal.Id -and $f.Folder.Registered.Count -eq 1 -and $f.Folder.Launched.Count -eq 0)
    $f.Folder.FailRegisterAfter=-1
    CompleteInstalledGuard (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'retry registers only the remaining original tasks and clears the owned marker' ($f.Folder.Registered.Count -eq 4 -and -not [IO.File]::Exists($journal.Marker))

    $f=Fixture 'standalone-registration-dropped'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $loginTask='NPEduTools.Guard.'+$f.Key+'.Login'
    $f.Folder.DropRegistration=$loginTask
    Throws 'scheduler success without retaining the login definition is reported' {
        CompleteInstalledGuard $journal $f.Folder $f.Journal
    } 'task.*(restore|read|missing|confirm|register|verif)|login'
    Check 'the marker and original stop fence a task that failed scheduler readback' (
        [IO.File]::Exists($journal.Marker) -and (ReadGuardJson $f.Journal).Phase -eq 'Prepared' -and
        (ReadGuardJson (Join-Path $f.Data 'stop.json')).InstallerTransaction -eq $journal.Id -and
        $f.Folder.Registered.Count -eq 4 -and $f.Folder.Rows.Count -eq 3 -and $f.Folder.Launched.Count -eq 0)
    $f.Folder.DropRegistration=$null
    CompleteInstalledGuard (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'readback failure retry restores only the absent login task before removing the marker' (
        $f.Folder.Registered.Count -eq 5 -and $f.Folder.Registered[-1] -ceq $loginTask -and $f.Folder.Rows.Count -eq 4 -and
        (ReadGuardJson $f.Journal).Phase -eq 'Installed' -and -not [IO.File]::Exists($journal.Marker) -and $f.Folder.Launched.Count -eq 0)

    $f=Fixture 'standalone-stop-changed'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $stopPath=Join-Path $f.Data 'stop.json'
    WriteGuardJson $stopPath @{Generation=$f.Generation;Reason='Maintenance';InstallerTransaction='another-transaction'}
    Throws 'standalone completion cannot clear a newer maintenance stop' {
        CompleteInstalledGuard $journal $f.Folder $f.Journal
    } 'maintenance stop changed'
    Check 'foreign stop and marker survive a rejected handoff' ([IO.File]::Exists($journal.Marker) -and $f.Folder.Rows.Count -eq 0 -and (ReadGuardJson $stopPath).InstallerTransaction -eq 'another-transaction')

    $f=Fixture 'standalone-first-install'
    $f.Running=$false;$f.Folder.Rows.Clear()
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    CompleteInstalledGuard (ReadGuardJson $f.Journal) $null $f.Journal
    Check 'a first install with no task history never tries to create a login task' ($f.Folder.Rows.Count -eq 0 -and (ReadGuardJson $f.Journal).Phase -eq 'Installed')
    WriteGuardResult $scratch 'Prepare' 'Synthetic prepare failure'
    WriteGuardResult $scratch 'Restore' 'OK'
    Check 'successful rollback preserves the original Prepare diagnostic' ([IO.File]::ReadAllText((Join-Path $scratch 'Prepare-result.txt')) -ceq 'Synthetic prepare failure')
    Check 'rollback and legacy last-result files still report their own success' ([IO.File]::ReadAllText((Join-Path $scratch 'Restore-result.txt')) -ceq 'OK' -and [IO.File]::ReadAllText((Join-Path $scratch 'result.txt')) -ceq 'OK')
    $f=Fixture 'default-host-empty-arguments' -Default
    $name='NPEduTools.Guard.'+$f.Key+'.Host'
    $xml=$f.Folder.Rows[$name].Xml
    Check 'explicit empty default Host arguments accepted' ((GuardTaskInfo $name $xml $f.Root).Endpoint -eq 'default')
    # Windows Task Scheduler omits an empty Arguments element on XML round-trip.
    $f.Folder.Rows[$name].Xml=$xml.Replace('<Arguments></Arguments>','')
    $f.Running=$false
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    Check 'omitted default Host arguments do not block maintenance' ($f.Folder.Rows.Count -eq 0)
    $journal=ReadGuardJson $f.Journal
    RestoreGuardMaintenance $journal $f.Folder $f.Journal
    Check 'default Host rollback preserves scheduler-normalized XML' ($f.Folder.Rows[$name].Xml -ceq $xml.Replace('<Arguments></Arguments>',''))
    foreach($role in @('Guard','Login','App')) {
        $name='NPEduTools.Guard.'+$f.Key+'.'+$role
        $xml=$f.Folder.Rows[$name].Xml -replace '<Arguments>[^<]*</Arguments>',''
        Throws ('omitted required '+$role+' arguments still refused') { GuardTaskInfo $name $xml $f.Root } 'mismatch'
    }

    $f=Fixture 'normal'
    $original=GuardFileSnapshot (Join-Path $f.Data 'registration.json')
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    Check 'all four owned tasks removed' ($f.Folder.Rows.Count -eq 0)
    Check 'generation-scoped stop persisted before completion' ((ReadGuardJson (Join-Path $f.Data 'stop.json')).Generation -eq $f.Generation)
    Check 'maintenance marker present and registration preserved' ([IO.File]::Exists($journal.Marker) -and (GuardFileSnapshot (Join-Path $f.Data 'registration.json')) -eq $original)
    RestoreGuardMaintenance $journal $f.Folder $f.Journal
    Check 'cancel restores tasks, original stop and a resident guardian' ($f.Folder.Rows.Count -eq 4 -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')) -and $f.Running -and $script:runs -eq 1)
    Check 'cancel releases installation marker' (-not [IO.File]::Exists($journal.Marker))
    RestoreGuardMaintenance $journal $f.Folder $f.Journal
    Check 'repeated rollback does not launch twice' ($script:runs -eq 1)

    $f=Fixture 'stale-stop'
    WriteGuardJson (Join-Path $f.Data 'stop.json') @{Generation=[guid]::NewGuid().ToString();Reason='WindowsSessionEnding'}
    $previous=GuardFileSnapshot (Join-Path $f.Data 'stop.json')
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'prior stale stop restored byte-for-byte and guardian resumed' ((GuardFileSnapshot (Join-Path $f.Data 'stop.json')) -eq $previous -and $script:runs -eq 2)

    $f=Fixture 'partial-failure';$f.Folder.FailDelete='NPEduTools.Guard.'+$f.Key+'.Host'
    Throws 'partial deletion failure rolls back' {PrepareGuardMaintenance $f.Root $f.Journal $f.Folder} 'Synthetic deletion failure'
    Check 'partial rollback restores all tasks and clears maintenance' ($f.Folder.Rows.Count -eq 4 -and -not [IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')))

    $f=Fixture 'rollback-registration-dropped'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $loginTask='NPEduTools.Guard.'+$f.Key+'.Login'
    $f.Folder.DropRegistration=$loginTask
    Throws 'rollback rejects scheduler success without a retained login task' {
        RestoreGuardMaintenance $journal $f.Folder $f.Journal
    } 'Could not confirm the restored guardian task'
    Check 'rollback task readback failure retains its fence and exact recovery record' (
        [IO.File]::Exists($journal.Marker) -and (ReadGuardJson $f.Journal).Phase -eq 'Prepared' -and
        (ReadGuardJson (Join-Path $f.Data 'stop.json')).InstallerTransaction -eq $journal.Id -and
        $f.Folder.Rows.Count -eq 3 -and $f.Folder.Launched.Count -eq 0)
    $f.Folder.DropRegistration=$null
    RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'rollback retry writes only the missing task before guardian launch' (
        $f.Folder.Registered.Count -eq 5 -and $f.Folder.Registered[-1] -ceq $loginTask -and
        $f.Running -and -not [IO.File]::Exists($journal.Marker))

    $f=Fixture 'mismatch';$name='NPEduTools.Guard.'+$f.Key+'.Host';$f.Folder.Rows[$name].Xml=$f.Folder.Rows[$name].Xml.Replace('NPEduTools.Guard.v2','Other.Product')
    Throws 'all ownership checked before touching any member' {PrepareGuardMaintenance $f.Root $f.Journal $f.Folder} 'ownership mismatch'
    Check 'ownership mismatch preserves all tasks and configuration' ($f.Folder.Deleted.Count -eq 0 -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')))

    $f=Fixture 'other-installation';$other=TaskXml 'Guard' (Join-Path $scratch 'another') $f.Pipe $sid
    Check 'other installation tasks ignored' (@(GuardPlans @([pscustomobject]@{Name=('NPEduTools.Guard.'+$f.Key+'.Guard');Xml=$other}) $f.Root).Count -eq 0)
    foreach($change in @('path','arguments','principal','source')) {
        $xml=TaskXml 'Guard' $f.Root $f.Pipe $sid
        switch($change) {
            'path' {$xml=$xml.Replace('svchost.exe','foreign.exe')}
            'arguments' {$xml=$xml.Replace('</Arguments>',' --unexpected</Arguments>')}
            'principal' {$xml=$xml.Replace($sid,'S-1-5-18')}
            'source' {$xml=$xml.Replace('NPEduTools.Guard.v2','Other')}
        }
        Throws ('changed '+$change+' refused') { GuardTaskInfo ('NPEduTools.Guard.'+$f.Key+'.Guard') $xml $f.Root } 'mismatch'
    }

    $f=Fixture 'missing-guardian';$f.Running=$false
    $beforeIdle=$script:runs
    [IO.File]::Delete((Join-Path $f.Root 'app\Guard\svchost.exe'))
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    Check 'missing guardian executable does not block owned task cleanup' ($f.Folder.Rows.Count -eq 0)
    RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'idle missing-guardian rollback never starts components' ($script:runs -eq $beforeIdle)

    $f=Fixture 'changed-bundle';PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    [IO.File]::WriteAllText((Join-Path $f.Root 'app\Host\NPEduTools.Host.exe'),'PARTIAL UPGRADE')
    Throws 'partial upgrade cannot restart mixed bundle' {RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal} 'Application files changed'
    Check 'mixed bundle retains stop and recovery journal' ([IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')) -and $f.Folder.Rows.Count -eq 0)

    $f=Fixture 'changed-generation';PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $r=ReadGuardJson (Join-Path $f.Data 'registration.json');$r.Generation=[guid]::NewGuid().ToString();WriteGuardJson (Join-Path $f.Data 'registration.json') $r
    Throws 'new client generation cannot be overwritten by rollback' {RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal} 'generation changed'

    $f=Fixture 'timeout';$f.NeverStops=$true
    Throws 'nonresponsive guard times out without force-killing any process' {PrepareGuardMaintenance $f.Root $f.Journal $f.Folder} 'ten seconds'
    Check 'timeout restores task registrations' ($f.Folder.Rows.Count -eq 4 -and (ReadGuardJson $f.Journal).Phase -eq 'Restored')

    $f=Fixture 'rollback-launch-failure'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $f.Folder.FailRun=$true
    Throws 'rollback guardian launch failure is reported' {RestoreGuardMaintenance $journal $f.Folder $f.Journal} 'Synthetic guardian restart failure'
    Check 'failed rollback launch retains a restart checkpoint without a marker that would block startup' (
        -not [IO.File]::Exists($journal.Marker) -and (ReadGuardJson $f.Journal).Phase -eq 'RestartPending' -and
        $f.Folder.Rows.Count -eq 4 -and -not $f.Running)
    $beforeRetry=$script:runs
    $retryJournal=ReadGuardJson $f.Journal
    RestoreGuardMaintenance $retryJournal $f.Folder $f.Journal
    Check 'same rollback transaction can be retried after transient launch failure' ($script:runs -eq ($beforeRetry+1) -and -not [IO.File]::Exists($journal.Marker) -and $f.Folder.Rows.Count -eq 4 -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')))
    RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'successful rollback retry is durable and does not relaunch twice' ((ReadGuardJson $f.Journal).Phase -eq 'Restored' -and $script:runs -eq ($beforeRetry+1))

    $f=Fixture 'rollback-resident-not-started'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $f.Folder.DropRun=$true
    Throws 'scheduler acceptance without a live resident does not complete rollback' {
        RestoreGuardMaintenance $journal $f.Folder $f.Journal
    } 'resident guardian did not start'
    Check 'unconfirmed guardian launch leaves the task definitions available and keeps the restart checkpoint' (
        (ReadGuardJson $f.Journal).Phase -eq 'RestartPending' -and $f.Folder.Rows.Count -eq 4 -and
        $f.Folder.Launched.Count -eq 1 -and -not $f.Running -and -not [IO.File]::Exists($journal.Marker))
    # The normal scheduler timer could have recovered it before the retry.
    $f.Running=$true
    RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'retry confirms an already live resident without another launch' (
        (ReadGuardJson $f.Journal).Phase -eq 'Restored' -and $f.Folder.Launched.Count -eq 1)

    $f=Fixture 'rollback-restart-checkpoint-write-failure'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    & {
        $persist=${function:WriteGuardJson}
        function WriteGuardJson([string]$Path,$Value) {
            if ($Path -ceq $f.Journal -and $Value.Phase -eq 'Restored') { throw 'Synthetic final checkpoint write failure' }
            & $persist $Path $Value
        }
        Throws 'failure persisting a confirmed restart is reported' {
            RestoreGuardMaintenance $journal $f.Folder $f.Journal
        } 'Synthetic final checkpoint write failure'
    }
    Check 'a live resident survives an interrupted final checkpoint' (
        (ReadGuardJson $f.Journal).Phase -eq 'RestartPending' -and $f.Running -and $f.Folder.Launched.Count -eq 1)
    RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'retry finalizes an interrupted confirmation without duplicate starts' (
        (ReadGuardJson $f.Journal).Phase -eq 'Restored' -and $f.Folder.Launched.Count -eq 1)

    $f=Fixture 'rollback-explicit-maintenance'
    $stopPath=Join-Path $f.Data 'stop.json'
    WriteGuardJson $stopPath @{Generation=$f.Generation;Reason='Maintenance'}
    $priorStop=GuardFileSnapshot $stopPath
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'rollback preserves explicit maintenance and does not start its resident' (
        (GuardFileSnapshot $stopPath) -ceq $priorStop -and $f.Folder.Launched.Count -eq 0 -and
        (ReadGuardJson $f.Journal).Phase -eq 'Restored')

    foreach($change in @('bundle','generation','task','stop')) {
        $f=Fixture ('rollback-retry-changed-'+$change)
        PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
        $f.Folder.FailRun=$true
        Throws ('initial rollback '+$change+' fixture launch failure') {RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal} 'Synthetic guardian restart failure'
        switch($change) {
            'bundle' {[IO.File]::WriteAllText((Join-Path $f.Root 'app\Host\NPEduTools.Host.exe'),'CHANGED AFTER FAILED ROLLBACK');$pattern='Application files changed'}
            'generation' {$r=ReadGuardJson (Join-Path $f.Data 'registration.json');$r.Generation=[guid]::NewGuid().ToString();WriteGuardJson (Join-Path $f.Data 'registration.json') $r;$pattern='generation changed'}
            'task' {$name='NPEduTools.Guard.'+$f.Key+'.Guard';$f.Folder.Rows[$name].Xml=$f.Folder.Rows[$name].Xml.Replace('NPEduTools.Guard.v2','Other.Product');$pattern='ownership mismatch'}
            'stop' {WriteGuardJson (Join-Path $f.Data 'stop.json') @{Generation=$f.Generation;Reason='Maintenance'};$pattern='maintenance stop changed'}
        }
        $beforeRetry=$script:runs
        Throws ('rollback retry rejects changed '+$change) {RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal} $pattern
        Check ('changed '+$change+' preserves restart checkpoint without launching') (
            (ReadGuardJson $f.Journal).Phase -eq 'RestartPending' -and $script:runs -eq $beforeRetry)
    }

    $f=Fixture 'rollback-checkpoint-write-failure'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    # Real Windows sharing failure: readers are allowed, replacement is blocked.
    $journalLock=[IO.File]::Open($f.Journal,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        # Older callers wrote completion only after Restore had released the marker.
        Throws 'rollback completion write failure is reported' {RestoreGuardMaintenance $journal $f.Folder $f.Journal;WriteGuardJson $f.Journal $journal} 'Replace'
        Check 'rollback checkpoint failure keeps marker and retryable in-memory state' ([IO.File]::Exists($journal.Marker) -and $journal.Phase -eq 'Prepared' -and (ReadGuardJson $f.Journal).Phase -eq 'Prepared')
    } finally { $journalLock.Dispose() }
    RestoreGuardMaintenance $journal $f.Folder $f.Journal
    Check 'rollback persists completion before releasing ownership' ((ReadGuardJson $f.Journal).Phase -eq 'Restored' -and -not [IO.File]::Exists($journal.Marker))

    foreach($owner in @('same','foreign')) {
        $f=Fixture ('rollback-marker-cleanup-'+$owner)
        PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
        $journal=ReadGuardJson $f.Journal
        $markerLock=[IO.File]::Open($journal.Marker,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try {
            Throws ('rollback marker cleanup '+$owner+' failure is reported') {RestoreGuardMaintenance $journal $f.Folder $f.Journal} 'Delete'
            Check ('rollback restart checkpoint '+$owner+' remains durable despite locked marker') (
                (ReadGuardJson $f.Journal).Phase -eq 'RestartPending' -and [IO.File]::Exists($journal.Marker) -and $f.Folder.Launched.Count -eq 0)
        } finally { $markerLock.Dispose() }
        $beforeRetry=$script:runs;$beforeRegisters=$f.Folder.Registered.Count
        if($owner -eq 'foreign') {
            $foreignId=[guid]::NewGuid().ToString('N')
            WriteGuardJson $journal.Marker @{Id=$foreignId}
            Throws 'pending rollback restart cannot remove another transaction marker' {RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal} 'ownership changed'
            Check 'foreign marker remains untouched without restarting or registering' ((ReadGuardJson $journal.Marker).Id -eq $foreignId -and $script:runs -eq $beforeRetry -and $f.Folder.Registered.Count -eq $beforeRegisters)
        } else {
            RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
            Check 'pending rollback retries marker cleanup before requesting one restart' (
                -not [IO.File]::Exists($journal.Marker) -and $script:runs -eq ($beforeRetry+1) -and
                $f.Folder.Registered.Count -eq $beforeRegisters -and $f.Running)
        }
    }

    $f=Fixture 'rollback-explicit-checkpoint-path'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $otherPath=Join-Path $scratch 'unrelated-checkpoint.json'
    [IO.File]::WriteAllText($otherPath,'preserve unrelated file')
    $journal.JournalPath=$otherPath
    RestoreGuardMaintenance $journal $f.Folder $f.Journal
    Check 'rollback checkpoint uses caller transaction path instead of record data' ([IO.File]::ReadAllText($otherPath) -ceq 'preserve unrelated file' -and (ReadGuardJson $f.Journal).Phase -eq 'Restored')

    foreach($registered in @($true,$false)) {
        $f=Fixture ('multiple-endpoints-'+$registered)
        $idlePipe='NPEduTools.Test.Idle.'+[guid]::NewGuid().ToString('N')
        $idleKey=(GuardHash ($sid+'|'+$idlePipe)).Substring(0,24)
        $idleData=Join-Path $scratch ('idle-data-'+[guid]::NewGuid().ToString('N'))
        $f.DataByEndpoint[$idlePipe]=$idleData
        if($registered) {
            [IO.Directory]::CreateDirectory($idleData) | Out-Null
            WriteGuardJson (Join-Path $idleData 'registration.json') @{Generation=[guid]::NewGuid().ToString();BundleDirectory=(Join-Path $f.Root 'app')}
        }
        $idleRegistration=GuardFileSnapshot (Join-Path $idleData 'registration.json')
        foreach($role in @('Guard','Login','App','Host')) {
            $name='NPEduTools.Guard.'+$idleKey+'.'+$role
            $f.Folder.Rows[$name]=[pscustomobject]@{Name=$name;Xml=(TaskXml $role $f.Root $idlePipe $sid)}
        }
        PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
        $journal=ReadGuardJson $f.Journal
        Check ('multiple endpoints '+$registered+' record only the actual resident') (@($journal.Instances | Where-Object WasRunning).Count -eq 1 -and ($journal.Instances | Where-Object Key -eq $f.Key).WasRunning)
        RestoreGuardMaintenance $journal $f.Folder $f.Journal
        Check ('multiple endpoints '+$registered+' never launch the idle guardian') ($f.Folder.Rows.Count -eq 8 -and $f.Folder.Launched.Count -eq 1 -and $f.Folder.Launched[0] -ceq ('NPEduTools.Guard.'+$f.Key+'.Guard'))
        Check ('idle endpoint '+$registered+' state is preserved') ((GuardFileSnapshot (Join-Path $idleData 'registration.json')) -ceq $idleRegistration -and -not [IO.File]::Exists((Join-Path $idleData 'stop.json')) -and ($registered -or -not [IO.Directory]::Exists($idleData)))
    }

    $probePath='C:\NPEduTools test & fixture\app\Guard\svchost.exe'
    $defaultPipe='NPEduTools.v1.'+$sid+'.'+$testSession
    $forms=@(
        @{Arguments='--pipe NPEduTools.Test.Exact';Endpoint='NPEduTools.Test.Exact';Resident=$true},
        @{Arguments='--pipe "NPEduTools.Test.Exact [A] with spaces"';Endpoint='NPEduTools.Test.Exact [A] with spaces';Resident=$true},
        @{Arguments='--default-pipe';Endpoint='default';Resident=$true},
        @{Arguments='"--default-pipe"';Endpoint='default';Resident=$true},
        @{Arguments=('--pipe "'+$defaultPipe+'"');Endpoint='default';Resident=$true},
        @{Arguments='--default-pipe --at-login';Endpoint='default';Resident=$false},
        @{Arguments='--pipe NPEduTools.Test.Exact --maintenance';Endpoint='NPEduTools.Test.Exact';Resident=$false}
    )
    foreach($form in $forms) {
        $probe=[pscustomobject]@{ExecutablePath=$probePath;CommandLine=('"'+$probePath+'" '+$form.Arguments);SessionId=$testSession}
        $parsed=GuardProcessInstance $probe
        Check ('guardian invocation '+$form.Arguments+' maps to its own instance') ($parsed.Sid -eq $sid -and $parsed.Endpoint -ceq $form.Endpoint -and $parsed.Resident -eq $form.Resident)
    }
    foreach($arguments in @('','--pipe','--pipe default','--pipe NPEduTools.Test.Exact --unexpected')) {
        $probe=[pscustomobject]@{ExecutablePath=$probePath;CommandLine=('"'+$probePath+'" '+$arguments);SessionId=$testSession}
        Throws ('ambiguous guardian invocation rejected: '+$arguments) {GuardProcessInstance $probe} 'invocation|endpoint'
    }

    $f=Fixture 'unknown-resident-endpoint'
    $f.CommandLine='"'+(Join-Path $f.Root 'app\Guard\svchost.exe')+'" --pipe NPEduTools.Test.Unknown'
    Throws 'unmatched resident endpoint is rejected before any mutation' {PrepareGuardMaintenance $f.Root $f.Journal $f.Folder} 'no matching owned task group'
    Check 'unmatched endpoint preserves tasks and state' ($f.Folder.Deleted.Count -eq 0 -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')) -and -not [IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')))

    $f=Fixture 'bootstrap-is-not-resident'
    $f.CommandLine='"'+(Join-Path $f.Root 'app\Guard\svchost.exe')+'" --pipe "'+$f.Pipe+'" --at-login'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    RestoreGuardMaintenance $journal $f.Folder $f.Journal
    Check 'a bootstrap process alone does not cause a guardian restart on rollback' ($f.Folder.Launched.Count -eq 0)

    $f=Fixture 'scheduler-outage-complete'
    $registration=GuardFileSnapshot (Join-Path $f.Data 'registration.json')
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $result=MaintenanceWithoutScheduler 'Complete' $f
    Check 'completion succeeds without accessing an unavailable scheduler' ($result.ExitCode -eq 0 -and -not $result.SchedulerCalled)
    Check 'completion persists its phase and releases only its marker' ((ReadGuardJson $f.Journal).Phase -eq 'Completed' -and -not [IO.File]::Exists($journal.Marker))
    Check 'completion preserves registration and generation-scoped maintenance stop' ((GuardFileSnapshot (Join-Path $f.Data 'registration.json')) -ceq $registration -and (ReadGuardJson (Join-Path $f.Data 'stop.json')).InstallerTransaction -eq $journal.Id)
    Check 'completion reports its own successful result' ([IO.File]::ReadAllText((Join-Path $f.Transaction 'Complete-result.txt')) -ceq 'OK')
    $result=MaintenanceWithoutScheduler 'Complete' $f
    Check 'completed transaction retry needs no scheduler' ($result.ExitCode -eq 0 -and -not $result.SchedulerCalled -and -not [IO.File]::Exists($journal.Marker))

    # A completed checkpoint can outlive a failed marker deletion. Cleanup must
    # remain retryable without reintroducing scheduler availability as a gate.
    WriteGuardJson $journal.Marker @{Id=$journal.Id}
    $markerLock=[IO.File]::Open($journal.Marker,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        $result=MaintenanceWithoutScheduler 'Complete' $f
        Check 'locked completion marker reports a local failure without scheduler access' ($result.ExitCode -eq 1 -and -not $result.SchedulerCalled -and [IO.File]::Exists($journal.Marker) -and (ReadGuardJson $f.Journal).Phase -eq 'Completed')
    } finally { $markerLock.Dispose() }
    $result=MaintenanceWithoutScheduler 'Complete' $f
    Check 'completion cleanup retries after the local file lock is released' ($result.ExitCode -eq 0 -and -not $result.SchedulerCalled -and -not [IO.File]::Exists($journal.Marker))
    $foreignId=[guid]::NewGuid().ToString('N');WriteGuardJson $journal.Marker @{Id=$foreignId}
    $result=MaintenanceWithoutScheduler 'Complete' $f
    Check 'scheduler-free completion still refuses a foreign transaction marker' ($result.ExitCode -eq 1 -and -not $result.SchedulerCalled -and (ReadGuardJson $journal.Marker).Id -eq $foreignId)

    $f=Fixture 'scheduler-outage-prepare'
    $result=MaintenanceWithoutScheduler 'Prepare' $f
    Check 'preparation still requires a working scheduler' ($result.ExitCode -eq 1 -and $result.SchedulerCalled)
    Check 'failed scheduler access leaves preparation state untouched' (-not [IO.File]::Exists($f.Journal) -and -not [IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')) -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')))
    Check 'scheduler preparation failure retains an actionable diagnostic' ([IO.File]::ReadAllText((Join-Path $f.Transaction 'Prepare-result.txt')).Contains('Injected Task Scheduler unavailable'))

    $f=Fixture 'scheduler-outage-restore'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $journal=ReadGuardJson $f.Journal
    $stop=GuardFileSnapshot (Join-Path $f.Data 'stop.json')
    $result=MaintenanceWithoutScheduler 'Restore' $f
    Check 'pending task restoration still requires a working scheduler' ($result.ExitCode -eq 1 -and $result.SchedulerCalled)
    Check 'unavailable scheduler retains pending rollback ownership and stop' ([IO.File]::Exists($journal.Marker) -and (ReadGuardJson $f.Journal).Phase -eq 'Prepared' -and (GuardFileSnapshot (Join-Path $f.Data 'stop.json')) -ceq $stop)
    RestoreGuardMaintenance $journal $f.Folder $f.Journal
    WriteGuardJson $journal.Marker @{Id=$journal.Id}
    $beforeLaunch=$f.Folder.Launched.Count
    $result=MaintenanceWithoutScheduler 'Restore' $f
    Check 'already-restored transaction cleans up its marker without scheduler access' ($result.ExitCode -eq 0 -and -not $result.SchedulerCalled -and -not [IO.File]::Exists($journal.Marker) -and (ReadGuardJson $f.Journal).Phase -eq 'Restored')
    Check 'restored cleanup does not change task launches or the prior stop' ($f.Folder.Launched.Count -eq $beforeLaunch -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')))
    $foreignId=[guid]::NewGuid().ToString('N');WriteGuardJson $journal.Marker @{Id=$foreignId}
    $result=MaintenanceWithoutScheduler 'Restore' $f
    Check 'scheduler-free restored cleanup still refuses a foreign marker' ($result.ExitCode -eq 1 -and -not $result.SchedulerCalled -and (ReadGuardJson $journal.Marker).Id -eq $foreignId)

    $f=Fixture 'interrupted-initial-checkpoint';$f.Running=$false
    $registration=GuardFileSnapshot (Join-Path $f.Data 'registration.json')
    InterruptInitialCheckpoint $f
    Check 'interrupted initial checkpoint never leaves an installation blocker without a journal' (-not [IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')) -and -not [IO.File]::Exists($f.Journal))
    Check 'initial checkpoint interruption preserves tasks and instance state' ($f.Folder.Rows.Count -eq 4 -and $f.Folder.Deleted.Count -eq 0 -and (GuardFileSnapshot (Join-Path $f.Data 'registration.json')) -ceq $registration -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')))
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal
    Check 'maintenance can be retried after an interrupted initial checkpoint' ($f.Folder.Rows.Count -eq 4 -and $f.Folder.Launched.Count -eq 0 -and (ReadGuardJson $f.Journal).Phase -eq 'Restored' -and -not [IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')))

    $f=Fixture 'interrupted-after-marker';$f.Running=$false
    $registration=GuardFileSnapshot (Join-Path $f.Data 'registration.json')
    InterruptInitialCheckpoint $f 2
    $journal=ReadGuardJson $f.Journal
    Check 'visible maintenance marker already has a durable matching checkpoint' ($null -ne $journal -and (ReadGuardJson $journal.Marker).Id -ceq $journal.Id -and $journal.Phase -eq 'Prepared')
    Check 'post-marker interruption precedes task or stop mutation' ($f.Folder.Deleted.Count -eq 0 -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')) -and -not $journal.Instances[0].Written)
    RestoreGuardMaintenance $journal $f.Folder $f.Journal
    Check 'durable initial checkpoint can restore an interrupted visible transaction' ((ReadGuardJson $f.Journal).Phase -eq 'Restored' -and -not [IO.File]::Exists($journal.Marker) -and (GuardFileSnapshot (Join-Path $f.Data 'registration.json')) -ceq $registration -and $f.Folder.Rows.Count -eq 4 -and $f.Folder.Launched.Count -eq 0)

    $f=Fixture 'initial-foreign-marker'
    $marker=Join-Path $f.Root 'app\guard-maintenance.json'
    WriteGuardJson $marker @{Id='existing-transaction'}
    $markerBytes=GuardFileSnapshot $marker
    Throws 'initial marker collision is reported' {PrepareGuardMaintenance $f.Root $f.Journal $f.Folder} 'Open'
    Check 'initial marker collision preserves its owner without a misleading new journal' ((GuardFileSnapshot $marker) -ceq $markerBytes -and -not [IO.File]::Exists($f.Journal) -and $f.Folder.Deleted.Count -eq 0 -and -not [IO.File]::Exists((Join-Path $f.Data 'stop.json')))

    foreach($hiddenKind in @('file','directory')) {
        $f=Fixture ('changed-hidden-'+$hiddenKind)
        $component=Join-Path $f.Root 'app\Host\NPEduTools.Host.exe'
        $hiddenPath=if($hiddenKind -eq 'directory'){Split-Path $component}else{$component}
        [IO.File]::SetAttributes($hiddenPath,([IO.File]::GetAttributes($hiddenPath) -bor [IO.FileAttributes]::Hidden))
        PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
        # Opening the existing file preserves Hidden, unlike a replacement that
        # might accidentally turn the case into an ordinary visible-file check.
        $stream=[IO.File]::Open($component,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try {
            $bytes=[Text.Encoding]::UTF8.GetBytes('PARTIAL UPGRADE inside hidden '+$hiddenKind)
            $stream.SetLength(0);$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)
        } finally { $stream.Dispose() }
        Throws ('changed hidden '+$hiddenKind+' component refuses rollback') {RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal} 'Application files changed'
        Check ('changed hidden '+$hiddenKind+' retains maintenance without restoring or launching tasks') ([IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')) -and (ReadGuardJson (Join-Path $f.Data 'stop.json')).InstallerTransaction -eq (ReadGuardJson $f.Journal).Id -and $f.Folder.Registered.Count -eq 0 -and $f.Folder.Launched.Count -eq 0)

        $f=Fixture ('unchanged-hidden-'+$hiddenKind)
        $component=Join-Path $f.Root 'app\Host\NPEduTools.Host.exe'
        $hiddenPath=if($hiddenKind -eq 'directory'){Split-Path $component}else{$component}
        [IO.File]::SetAttributes($hiddenPath,([IO.File]::GetAttributes($hiddenPath) -bor [IO.FileAttributes]::Hidden))
        $before=GuardFileFingerprint $component
        PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
        $journal=ReadGuardJson $f.Journal
        Check ('hidden '+$hiddenKind+' component is included in the original snapshot') (@($journal.Files | Where-Object Path -eq $component).Count -eq 1)
        RestoreGuardMaintenance $journal $f.Folder $f.Journal
        Check ('unchanged hidden '+$hiddenKind+' allows normal cancellation rollback') ((GuardFileFingerprint $component) -ceq $before -and (ReadGuardJson $f.Journal).Phase -eq 'Restored' -and -not [IO.File]::Exists($journal.Marker) -and $f.Folder.Rows.Count -eq 4 -and $f.Folder.Launched.Count -eq 1)
    }

    $f=Fixture 'added-hidden-file'
    PrepareGuardMaintenance $f.Root $f.Journal $f.Folder
    $extra=Join-Path $f.Root 'app\extra-hidden-library.dll'
    [IO.File]::WriteAllText($extra,'NOT EXECUTABLE partial upgrade fixture')
    [IO.File]::SetAttributes($extra,[IO.FileAttributes]::Hidden)
    Throws 'new hidden file refuses rollback of a changed file set' {RestoreGuardMaintenance (ReadGuardJson $f.Journal) $f.Folder $f.Journal} 'file set changed'
    Check 'added hidden file leaves recovery ownership intact without task mutations' ([IO.File]::Exists((Join-Path $f.Root 'app\guard-maintenance.json')) -and $f.Folder.Registered.Count -eq 0 -and $f.Folder.Launched.Count -eq 0)

    foreach($diagnostic in @('arguments','identity')) {
        $f=Fixture ('task-diagnostic-'+$diagnostic)
        $name='NPEduTools.Guard.'+$f.Key+'.Guard'
        $xml=$f.Folder.Rows[$name].Xml
        if($diagnostic -eq 'arguments') {
            $xml=$xml.Replace('</Arguments>',' --private-argument-canary</Arguments>')
            $reason='ARGUMENTS_MISMATCH'
        } else {
            $changedKey=if($f.Key[0] -eq '0'){'1'+$f.Key.Substring(1)}else{'0'+$f.Key.Substring(1)}
            $name='NPEduTools.Guard.'+$changedKey+'.Guard';$reason='IDENTITY_MISMATCH'
        }
        $message=$null
        try { GuardTaskInfo $name $xml $f.Root | Out-Null } catch { $message=$_.Exception.Message }
        Check ('task '+$diagnostic+' diagnostic identifies the failing task and reason') ($null -ne $message -and $message.Contains($name) -and $message.Contains($reason))
        Check ('task '+$diagnostic+' diagnostic does not expose raw arguments or account identity') (-not $message.Contains('private-argument-canary') -and -not $message.Contains($f.Pipe) -and -not $message.Contains($sid))
    }
    @{status='PASSED';checks=$script:checks;scheduler='SIMULATED';processes='SIMULATED';realDevices='NOT_RUN'} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $scratch 'result.json') -Encoding utf8
    Write-Output ('GUARD_MAINTENANCE_RESULT: '+(Join-Path $scratch 'result.json'))
} catch {
    @{status='FAILED';checks=$script:checks;error=$_.Exception.Message} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $scratch 'result.json') -Encoding utf8
    throw
}
