# Windows PowerShell 5.1; invoked only by the installer, never by the client UI.
param(
    [ValidateSet('ValidateInstallRoot','SecureSchoolPolicyState','Prepare','PrepareLocalUpgrade','Restore','Complete','CompleteInstall','RestartLocalUpgrade')][string]$Action,
    [string]$InstallRoot,
    [string]$TransactionDirectory,
    [int]$InstallerProcessId
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    # A setup launched from PowerShell 7 inherits its incompatible module search path.
    $env:PSModulePath=$PSHOME+'\Modules;'+$env:ProgramFiles+'\WindowsPowerShell\Modules'
}
function GuardHash([string]$Text) {
    $sha=[Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Text)))).Replace('-','') }
    finally { $sha.Dispose() }
}
function GuardPath([string]$Path) { return [IO.Path]::GetFullPath($Path).TrimEnd('\') }
function AssertProtectedInstallerItem($Item, [bool]$MayWriteChildren) {
    if (($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Installation path is a reparse point.' }
    $privileged = @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    $sidType = [Security.Principal.SecurityIdentifier]
    $acl = Microsoft.PowerShell.Security\Get-Acl -LiteralPath $Item.FullName
    if ($acl.GetOwner($sidType).Value -notin $privileged) { throw 'Installation path is not administrator-owned.' }
    # Ancestors may permit creating unrelated siblings, but must protect this child from replacement.
    $rights = 0x100D0040 # GENERIC_ALL, DELETE, WRITE_DAC, WRITE_OWNER, DELETE_CHILD
    if ($MayWriteChildren) { $rights = $rights -bor 0x40000116 } # GENERIC_WRITE and write/create/attributes
    foreach ($entry in $acl.GetAccessRules($true, $true, $sidType)) {
        if ($entry.AccessControlType -ne 'Allow' -or $entry.IdentityReference.Value -in $privileged) { continue }
        if ($entry.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) {
            # This standard Program Files entry resolves to the owner of a newly created item.
            if (-not $MayWriteChildren -or $entry.IdentityReference.Value -eq 'S-1-3-0') { continue }
        }
        if (([int]$entry.FileSystemRights -band $rights) -ne 0) { throw 'Installation path is writable by a non-administrator.' }
    }
}
function AssertProtectedInstallerTree([string]$Path) {
    $root = [IO.DirectoryInfo]::new($Path)
    if ($root.Root.FullName.StartsWith('\\') -or $root.FullName -eq $root.Root.FullName) { throw 'Installation requires a local subdirectory.' }
    $directory = $root
    while (-not $directory.Exists) {
        try { $null = [IO.File]::GetAttributes($directory.FullName); throw 'Installation path is not a directory.' }
        catch [IO.FileNotFoundException] { }
        catch [IO.DirectoryNotFoundException] { }
        $directory = $directory.Parent
    }
    AssertProtectedInstallerItem $directory $true
    for ($parent = $directory.Parent; $null -ne $parent; $parent = $parent.Parent) { AssertProtectedInstallerItem $parent $false }
    if (-not $root.Exists) { return }
    $pending = [Collections.Generic.Stack[IO.FileSystemInfo]]::new()
    foreach ($name in @('app', 'maintenance', 'school-policy-state')) {
        $child = Join-Path $root.FullName $name
        try { $attributes = [IO.File]::GetAttributes($child) }
        catch [IO.FileNotFoundException] { continue }
        catch [IO.DirectoryNotFoundException] { continue }
        if (($attributes -band [IO.FileAttributes]::Directory) -eq 0) { throw 'Installation component path is not a directory.' }
        $pending.Push([IO.DirectoryInfo]::new($child))
    }
    while ($pending.Count -gt 0) {
        $item = $pending.Pop()
        AssertProtectedInstallerItem $item $true
        if ($item -is [IO.DirectoryInfo]) {
            foreach ($child in $item.EnumerateFileSystemInfos()) { $pending.Push($child) }
        }
    }
}
function ProtectSchoolPolicyDirectory([string]$InstallRoot) {
    AssertProtectedInstallerTree $InstallRoot
    $path = Join-Path $InstallRoot 'school-policy-state'
    $directory = [IO.DirectoryInfo]::new($path)
    AssertProtectedInstallerItem $directory $true
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    $security.SetAccessRuleProtection($true, $false)
    foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
        $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Microsoft.PowerShell.Security\Set-Acl -LiteralPath $path -AclObject $security
    AssertProtectedInstallerItem $directory $true
}
function ReadGuardJson([string]$Path) {
    if (-not [IO.File]::Exists($Path)) { return $null }
    if ((Get-Item -LiteralPath $Path).Length -gt 1048576) { throw 'Maintenance record too large.' }
    return ([IO.File]::ReadAllText($Path) | ConvertFrom-Json)
}
function WriteGuardJson([string]$Path, $Value) {
    $temporary=$Path+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    try {
        $bytes=[Text.Encoding]::UTF8.GetBytes(($Value | ConvertTo-Json -Depth 16))
        $stream=[IO.File]::Open($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temporary,$Path,[System.Management.Automation.Language.NullString]::Value) }
        else { [IO.File]::Move($temporary,$Path) }
    } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}
function GuardTaskInfo([string]$Name,[string]$Xml,[string]$Root) {
    $document=[xml]$Xml
    $ns=[Xml.XmlNamespaceManager]::new($document.NameTable)
    $ns.AddNamespace('t','http://schemas.microsoft.com/windows/2004/02/mit/task')
    $task=$document.DocumentElement
    $actions=@($task.SelectNodes('t:Actions/*',$ns))
    $principals=@($task.SelectNodes('t:Principals/t:Principal',$ns))
    $source=$task.SelectSingleNode('t:RegistrationInfo/t:Source',$ns)
    if ($source.InnerText -ne 'NPEduTools.Guard.v2' -or $actions.Count -ne 1 -or $actions[0].LocalName -ne 'Exec' -or $principals.Count -ne 1) { throw 'Guardian task ownership mismatch.' }
    $sid=$principals[0].SelectSingleNode('t:UserId',$ns).InnerText
    if ($sid -notmatch '^S-1-[0-9-]+$' -or $principals[0].SelectSingleNode('t:LogonType',$ns).InnerText -ne 'InteractiveToken') { throw 'Guardian principal mismatch.' }
    $match=[regex]::Match($Name,'^NPEduTools\.Guard\.([A-F0-9]{24})\.(Guard|Login|App|Host)$')
    if (-not $match.Success) { throw 'Guardian task name mismatch.' }
    $role=$match.Groups[2].Value
    $exe=switch($role) { 'App' {Join-Path $Root 'app\NPEduTools.App.exe'} 'Host' {Join-Path $Root 'app\Host\NPEduTools.Host.exe'} default {Join-Path $Root 'app\Guard\svchost.exe'} }
    if ($actions[0].SelectSingleNode('t:Command',$ns).InnerText -ine $exe -or $actions[0].SelectSingleNode('t:WorkingDirectory',$ns).InnerText -ine (Split-Path $exe)) { throw 'Guardian task path mismatch.' }
    # Task Scheduler drops an empty Arguments element when persisting the default Host.
    # Treat absence as empty, as native GuardTasks.OwnedDefinition does; required args
    # for every other role still have to match exactly below.
    $arguments=[string]$actions[0].SelectSingleNode('t:Arguments',$ns).InnerText
    $endpoint='default';$prefix='';$upstream=$null
    if ($arguments -match '^--pipe "([^"\r\n\\/:]{1,200})"(?: |$)') {
        $endpoint=$Matches[1];if ($endpoint.StartsWith('--') -or $endpoint -eq 'default') { throw 'Invalid or ambiguous guardian pipe.' }
        $prefix='--pipe "'+$endpoint+'"'
    } elseif ($role -in @('Guard','Login')) { $prefix='--default-pipe' }
    if ($arguments -match '(?:^| )--classisland-pipe "([^"\r\n\\/:]{1,200})"(?: |$)') {
        $upstream=$Matches[1];if ($upstream.StartsWith('--')) { throw 'Invalid upstream pipe.' }
    }
    $expected=$prefix
    if ($role -in @('App','Host') -and $upstream) { $expected+=' --classisland-pipe "'+$upstream+'"' }
    if ($role -eq 'App') { $expected+=' --guard-recovery' }
    if ($role -eq 'Login') { $expected+=' --at-login' }
    # Task checks may precede journal creation: identify the task without logging raw
    # command-line values or account identifiers in the only available result file.
    if ($arguments -cne $expected.Trim()) { throw ('Guardian task arguments or identity mismatch. Task: '+$Name+'; reason: ARGUMENTS_MISMATCH.') }
    if ($match.Groups[1].Value -cne (GuardHash ($sid+'|'+$endpoint)).Substring(0,24)) { throw ('Guardian task arguments or identity mismatch. Task: '+$Name+'; reason: IDENTITY_MISMATCH.') }
    return [pscustomobject]@{Name=$Name;Xml=$Xml;Sid=$sid;Endpoint=$endpoint;Role=$role;Upstream=$upstream;Key=$match.Groups[1].Value}
}
function GuardPlans($Tasks,[string]$Root) {
    # Find groups touching this installation, then inspect every member before any mutation.
    $selected=@{}
    foreach($task in $Tasks) {
        if ($task.Name -notlike 'NPEduTools.Guard.*') { continue }
        $xml=[xml]$task.Xml
        foreach($command in $xml.GetElementsByTagName('Command')) {
            if ($command.InnerText -in @((Join-Path $Root 'app\Guard\svchost.exe'),(Join-Path $Root 'app\NPEduTools.App.exe'),(Join-Path $Root 'app\Host\NPEduTools.Host.exe'))) {
                if ($task.Name -notmatch '^NPEduTools\.Guard\.([A-F0-9]{24})\.(Guard|Login|App|Host)$') { throw 'Unexpected guardian task name.' }
                $selected[$Matches[1]]=$true
            }
        }
    }
    $members=@()
    foreach($task in $Tasks) {
        if ($task.Name -match '^NPEduTools\.Guard\.([A-F0-9]{24})\.(Guard|Login|App|Host)$' -and $selected.ContainsKey($Matches[1])) {
            $members+=GuardTaskInfo $task.Name $task.Xml $Root
        }
    }
    foreach($group in @($members | Group-Object Key)) {
        $upstreams=@($group.Group | Where-Object Role -in @('App','Host') | ForEach-Object { [string]$_.Upstream } | Select-Object -Unique)
        if ($upstreams.Count -gt 1) { throw 'Guardian upstream mismatch.' }
    }
    return $members
}
function GuardData([string]$Sid,[string]$Endpoint) {
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    try { $currentSid=$identity.User.Value } finally { $identity.Dispose() }
    if ($Endpoint -eq 'default') {
        if ($currentSid -eq $Sid) { return Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'NPEduTools\config\guard' }
        $profile=Get-ItemProperty -LiteralPath ('HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\'+$Sid)
        return Join-Path ([Environment]::ExpandEnvironmentVariables($profile.ProfileImagePath)) 'AppData\Local\NPEduTools\config\guard'
    }
    if ($currentSid -ne $Sid) { throw 'Custom-pipe maintenance requires the owning Windows account.' }
    return Join-Path ([IO.Path]::GetTempPath()) ('NPEduTools\instances\'+(GuardHash $Endpoint).Substring(0,24)+'\guard')
}
function CurrentGuardTasks($Folder) {
    return @($Folder.GetTasks(1) | ForEach-Object { [pscustomobject]@{Name=[string]$_.Name;Xml=[string]$_.Xml} })
}
function OwnedGuardProcesses([string]$Root) {
    $path=Join-Path $Root 'app\Guard\svchost.exe'
    return @(Get-CimInstance Win32_Process -Filter "Name = 'svchost.exe'" | Where-Object { $_.ExecutablePath -ieq $path })
}
function GuardProcessInstance($Process) {
    $path=[string]$Process.ExecutablePath;$line=[string]$Process.CommandLine
    if ([string]::IsNullOrWhiteSpace($path) -or [string]::IsNullOrWhiteSpace($line)) { throw 'Cannot inspect guardian invocation; use manual maintenance.' }
    # Guard endpoints cannot contain quotes or backslashes. Recognize its supported
    # launch forms, including quoted paths/pipe names, without guessing on extra args.
    $programs=@([regex]::Escape('"'+$path+'"'))
    if ($path -notmatch '\s') { $programs+=[regex]::Escape($path) }
    $prefix='^\s*(?i:' + ($programs -join '|') + ')\s+'
    $arguments='(?:(?<Default>--default-pipe|"--default-pipe")|(?:--pipe|"--pipe")\s+(?:"(?<Pipe>[^"\r\n\\/:]{1,200})"|(?<Pipe>[^\s"\\/:]{1,200})))(?:\s+(?<Action>--at-login|--maintenance|"--at-login"|"--maintenance"))?\s*$'
    $match=[regex]::Match($line,$prefix+$arguments)
    if (-not $match.Success -or $match.Groups['Pipe'].Value.StartsWith('--')) { throw 'Cannot verify guardian invocation; use manual maintenance.' }
    $owner=Invoke-CimMethod -InputObject $Process -MethodName GetOwnerSid
    if ($owner.ReturnValue -ne 0 -or [string]$owner.Sid -notmatch '^S-1-[0-9-]+$') { throw 'Cannot inspect guardian owner.' }
    $endpoint=$match.Groups['Pipe'].Value
    if ($match.Groups['Default'].Success -or $endpoint -ceq ('NPEduTools.v1.'+$owner.Sid+'.'+$Process.SessionId)) { $endpoint='default' }
    elseif ($endpoint -ieq 'default') { throw 'Ambiguous guardian endpoint; use manual maintenance.' }
    return [pscustomobject]@{Sid=[string]$owner.Sid;Endpoint=$endpoint;Resident=(-not $match.Groups['Action'].Success)}
}
function GuardFileSnapshot([string]$Path) {
    if ([IO.File]::Exists($Path)) {
        if ((Get-Item -LiteralPath $Path).Length -gt 32768) { throw 'Guardian state record too large.' }
        return [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path))
    }
    return $null
}
function RestoreGuardFile([string]$Path,$Bytes) {
    if ($null -eq $Bytes) { if ([IO.File]::Exists($Path)) { [IO.File]::Delete($Path) } }
    else {
        $temporary=$Path+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
        try {
            $content=[Convert]::FromBase64String($Bytes)
            $stream=[IO.File]::Open($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
            try { $stream.Write($content,0,$content.Length);$stream.Flush($true) } finally { $stream.Dispose() }
            if ([IO.File]::Exists($Path)) { [IO.File]::Replace($temporary,$Path,[System.Management.Automation.Language.NullString]::Value) }
            else { [IO.File]::Move($temporary,$Path) }
        } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
    }
}
function CheckGuardMarker($Journal) {
    $marker=ReadGuardJson $Journal.Marker
    if ($null -eq $marker -or $marker.Id -ne $Journal.Id) { throw 'Installation maintenance ownership changed; manual recovery required.' }
}
function CheckGuardJournalOwnership($Journal) {
    foreach($task in $Journal.Tasks) {
        $expected=GuardTaskInfo $task.Name $task.Xml $Journal.Root
        foreach($field in @('Sid','Key','Role','Endpoint','Upstream')) {
            if ([string]$task.$field -cne [string]$expected.$field) { throw 'Guardian journal task identity mismatch.' }
        }
    }
    foreach($instance in $Journal.Instances) {
        $member=@($Journal.Tasks | Where-Object Key -eq $instance.Key)
        if ($member.Count -eq 0 -or $instance.Data -ine (GuardData $member[0].Sid $member[0].Endpoint)) { throw 'Guardian journal data directory mismatch.' }
    }
}
function MissingGuardTasks($Journal,$Folder) {
    if (@($Journal.Tasks).Count -eq 0) { return }
    $current=@(CurrentGuardTasks $Folder)
    foreach($task in $Journal.Tasks) {
        $found=@($current | Where-Object Name -eq $task.Name)
        if ($found.Count -eq 0) { $task;continue }
        $null=GuardTaskInfo $found[0].Name $found[0].Xml $Journal.Root
        if ($found.Count -ne 1 -or $found[0].Xml -cne $task.Xml) {
            throw 'Task changed while in maintenance; the current definition was left in place.'
        }
    }
}
function GuardResidentPresent([string]$Root,$Task) {
    foreach($process in @(OwnedGuardProcesses $Root)) {
        $instance=GuardProcessInstance $process
        if ($instance.Resident -and $instance.Sid -ceq $Task.Sid -and $instance.Endpoint -ceq $Task.Endpoint) { return $true }
    }
    return $false
}
function RestoreGuardMaintenance($Journal,$Folder,[string]$JournalPath) {
    if (-not $JournalPath) { throw 'Missing rollback journal path.' }
    if ($Journal.Phase -eq 'Restored') {
        # Completion can survive a crash before marker deletion. Finalize only
        # this transaction's marker, without registering or launching tasks again.
        if ([IO.File]::Exists($Journal.Marker)) { CheckGuardMarker $Journal;[IO.File]::Delete($Journal.Marker) }
        return
    }
    $pendingRestart=$Journal.Phase -eq 'RestartPending'
    if (-not $pendingRestart -and $Journal.Phase -ne 'Prepared') {
        throw 'Installation maintenance is not ready for rollback.'
    }
    if (-not $pendingRestart -or [IO.File]::Exists($Journal.Marker)) { CheckGuardMarker $Journal }
    CheckGuardJournalOwnership $Journal
    # Do not run the old guardian against an incomplete upgrade or a newer client generation.
    foreach($file in $Journal.Files) {
        if ((GuardFileFingerprint $file.Path) -cne $file.Hash) { throw 'Application files changed; automatic rollback cannot restart this bundle.' }
    }
    $currentFiles=@(Get-ChildItem -LiteralPath (Join-Path $Journal.Root 'app') -File -Recurse -Force | Where-Object FullName -ne $Journal.Marker | ForEach-Object FullName)
    $beforeNames=(@($Journal.Files | ForEach-Object Path | Sort-Object) -join "`n")
    if ($beforeNames -cne (@($currentFiles | Sort-Object) -join "`n")) { throw 'Application file set changed; automatic rollback refused.' }
    $ownedStops=@()
    $restarts=@()
    foreach($instance in $Journal.Instances) {
        $r=ReadGuardJson (Join-Path $instance.Data 'registration.json')
        if (($null -eq $instance.Generation -and $null -ne $r) -or
            ($null -ne $instance.Generation -and ($null -eq $r -or $r.Generation -ne $instance.Generation -or
                $r.BundleDirectory -ine (Join-Path $Journal.Root 'app')))) {
            throw 'Guardian generation changed; automatic rollback refused.'
        }
        $stopPath=Join-Path $instance.Data 'stop.json'
        if ((GuardFileSnapshot $stopPath) -cne $instance.PreviousStop) {
            $stop=ReadGuardJson $stopPath
            if ($pendingRestart -or -not $instance.Written -or $null -eq $stop -or
                $stop.InstallerTransaction -ne $Journal.Id -or $stop.Generation -ne $instance.Generation -or
                $stop.Reason -ne 'Maintenance') { throw 'Guardian maintenance stop changed; automatic rollback refused.' }
            $ownedStops+=$instance
        }
        if ($instance.WasRunning) {
            $previous=if ($instance.PreviousStop) { [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($instance.PreviousStop)) | ConvertFrom-Json } else { $null }
            if ($null -eq $previous -or $previous.Generation -ne $instance.Generation) {
                $guard=@($Journal.Tasks | Where-Object { $_.Key -eq $instance.Key -and $_.Role -eq 'Guard' })
                if ($guard.Count -ne 1) { throw 'Guardian task absent; manual restart required.' }
                $restarts+=$guard[0]
            }
        }
    }
    $missing=@(MissingGuardTasks $Journal $Folder)
    if (-not $pendingRestart) {
        # Preserve surviving definitions and verify Task Scheduler's readback before releasing the stop.
        foreach($task in $missing) { $null=$Folder.RegisterTask($task.Name,$task.Xml,2,$task.Sid,$null,3,$null) }
        $missing=@(MissingGuardTasks $Journal $Folder)
    }
    if ($missing.Count -gt 0) { throw ('Could not confirm the restored guardian task. Task: '+$missing[0].Name) }
    if (-not $pendingRestart) {
        foreach($instance in $ownedStops) { RestoreGuardFile (Join-Path $instance.Data 'stop.json') $instance.PreviousStop }
        # The existing Guard refuses to start while the marker is present. Record
        # a durable checkpoint before dropping it so a failed restart stays retryable.
        $Journal.Phase=if ($restarts.Count -gt 0) { 'RestartPending' } else { 'Restored' }
        try { WriteGuardJson $JournalPath $Journal }
        catch { $Journal.Phase='Prepared';throw }
    }
    if ([IO.File]::Exists($Journal.Marker)) { CheckGuardMarker $Journal;[IO.File]::Delete($Journal.Marker) }
    if ($restarts.Count -eq 0) { return }
    # Never start App/Host here. A resident that survived maintenance or started
    # before an interrupted checkpoint already satisfies the same rollback request.
    foreach($task in $restarts) {
        if ([IO.File]::Exists($Journal.Marker)) { throw 'Installation maintenance ownership changed; manual recovery required.' }
        if (-not (GuardResidentPresent $Journal.Root $task)) {
            $null=$Folder.GetTask($task.Name).Run($null)
            $deadline=[Diagnostics.Stopwatch]::StartNew()
            while (-not (GuardResidentPresent $Journal.Root $task)) {
                if ($deadline.Elapsed.TotalSeconds -ge 10) { throw 'Task Scheduler accepted the rollback request, but the resident guardian did not start.' }
                Start-Sleep -Milliseconds 250
            }
        }
    }
    $Journal.Phase='Restored'
    try { WriteGuardJson $JournalPath $Journal }
    catch { $Journal.Phase='RestartPending';throw }
}
function CompleteInstalledGuard($Journal,$Folder,[string]$JournalPath) {
    if ($Journal.Phase -eq 'Installed') {
        if ([IO.File]::Exists($Journal.Marker)) { CheckGuardMarker $Journal;[IO.File]::Delete($Journal.Marker) }
        return
    }
    if ($Journal.Phase -ne 'Prepared') { throw 'Installation maintenance is not ready for handoff.' }
    CheckGuardMarker $Journal
    CheckGuardJournalOwnership $Journal
    if (@($Journal.Tasks).Count -gt 0) {
        foreach($file in @('app\NPEduTools.App.exe','app\Host\NPEduTools.Host.exe','app\Guard\svchost.exe')) {
            if (-not [IO.File]::Exists((Join-Path $Journal.Root $file))) { throw 'The installed guardian bundle is incomplete.' }
        }
        $missing=@(MissingGuardTasks $Journal $Folder)
        $ownedStops=@()
        foreach($instance in $Journal.Instances) {
            $registration=ReadGuardJson (Join-Path $instance.Data 'registration.json')
            if (($null -eq $instance.Generation -and $null -ne $registration) -or
                ($null -ne $instance.Generation -and ($null -eq $registration -or $registration.Generation -ne $instance.Generation -or
                    $registration.BundleDirectory -ine (Join-Path $Journal.Root 'app')))) {
                throw 'Guardian generation changed; automatic handoff refused.'
            }
            $path=Join-Path $instance.Data 'stop.json'
            if ((GuardFileSnapshot $path) -ceq $instance.PreviousStop) { continue }
            $stop=ReadGuardJson $path
            if (-not $instance.Written -or $null -eq $stop -or $stop.InstallerTransaction -ne $Journal.Id -or
                $stop.Generation -ne $instance.Generation -or $stop.Reason -ne 'Maintenance') {
                throw 'Guardian maintenance stop changed; automatic handoff refused.'
            }
            $ownedStops+=$instance
        }
        # Create only missing definitions. Keep the marker until every task and
        # original stop is restored; neither a trigger nor a retry starts App/Host here.
        foreach($task in $missing) { $null=$Folder.RegisterTask($task.Name,$task.Xml,2,$task.Sid,$null,3,$null) }
        $missing=@(MissingGuardTasks $Journal $Folder)
        if ($missing.Count -gt 0) { throw ('Could not confirm the restored guardian task. Task: '+$missing[0].Name) }
        foreach($instance in $ownedStops) {
            RestoreGuardFile (Join-Path $instance.Data 'stop.json') $instance.PreviousStop
        }
    }
    $Journal.Phase='Installed'
    try { WriteGuardJson $JournalPath $Journal }
    catch { $Journal.Phase='Prepared';throw }
    [IO.File]::Delete($Journal.Marker)
}
# Hold ordinary files open without write/delete sharing across the legacy
# READY window. Only path/hash pairs, never streams, belong in the journal.
function UpgradeFiles([string]$App) {
    $pending=[Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($App))
    while ($pending.Count) {
        $dir=$pending.Pop()
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unsafe application directory.' }
        foreach ($child in $dir.EnumerateFileSystemInfos()) {
            if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unsafe application member.' }
            if ($child -is [IO.DirectoryInfo]) { $pending.Push($child) } else { $child.FullName }
        }
    }
}
function OpenUpgradeSnapshot([string]$Root) {
    $app=Join-Path $Root 'app'
    $marker=Join-Path $app 'guard-maintenance.json'
    $held=[Collections.Generic.Dictionary[string,IO.FileStream]]::new([StringComparer]::Ordinal)
    $files=[Collections.Generic.List[object]]::new()
    $sha=[Security.Cryptography.SHA256]::Create()
    try {
        foreach ($path in (UpgradeFiles $app)) {
            if ($path -ieq $marker) { throw 'Existing maintenance marker.' }
            $stream=[IO.File]::Open($path,'Open','Read','Read')
            $held.Add($path,$stream)
            $digest=[BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','')
            $files.Add([pscustomobject]@{Path=$path;Hash=$digest})
        }
        return [pscustomobject]@{App=$app;Marker=$marker;Held=$held;Files=$files.ToArray()}
    } catch {
        foreach ($stream in $held.Values) { $stream.Dispose() }
        throw 'LOCAL_UPGRADE_SNAPSHOT: Cannot reserve the installed files for a safe upgrade.'
    } finally { $sha.Dispose() }
}
function AssertUpgradeSnapshot($Snapshot,[switch]$Prepared) {
    $count=0
    foreach ($path in (UpgradeFiles $Snapshot.App)) {
        if ($Prepared -and $path -ieq $Snapshot.Marker) { continue }
        if (-not $Snapshot.Held.ContainsKey($path)) { throw 'LOCAL_UPGRADE_SNAPSHOT: Application files changed.' }
        $count++
    }
    if ($count -ne $Snapshot.Held.Count) { throw 'LOCAL_UPGRADE_SNAPSHOT: Application files missing.' }
}
function CheckUpgradeBudget($Budget) {
    # Protocol 1: a grant lives 60s from issue, the request 120s from publication.
    # Keep headroom for a late READY and the final Host authorization check.
    if ($Budget -and ($Budget.Ready.Elapsed.TotalSeconds -ge 40 -or $Budget.Request.Elapsed.TotalSeconds -ge 105)) {
        throw 'LOCAL_UPGRADE_EXPIRED: Handoff preparation exceeded its safe window.'
    }
}
function PrepareGuardMaintenance([string]$Root,[string]$JournalPath,$Folder,[switch]$RestoreTasksOnComplete,$Snapshot,$Budget) {
    $members=@(GuardPlans (CurrentGuardTasks $Folder) $Root)
    $processes=@(OwnedGuardProcesses $Root)
    $instances=@($processes | ForEach-Object { GuardProcessInstance $_ })
    foreach($instance in $instances) {
        # Rollback can restart a resident only from its original Guard task.
        if ($instance.Resident -and @($members | Where-Object { $_.Role -eq 'Guard' -and $_.Sid -eq $instance.Sid -and $_.Endpoint -ceq $instance.Endpoint }).Count -ne 1) {
            throw 'Running guardian has no matching owned task group; use manual maintenance.'
        }
    }
    $journal=[pscustomobject]@{Id=[guid]::NewGuid().ToString('N');Root=$Root;Marker=(Join-Path $Root 'app\guard-maintenance.json');JournalPath=$JournalPath;Phase='Prepared';RestoreTasksOnComplete=[bool]$RestoreTasksOnComplete;Tasks=$members;Instances=@();Files=@()}
    if ($Snapshot) {
        $journal.Files=$Snapshot.Files
    } elseif ([IO.Directory]::Exists((Join-Path $Root 'app'))) {
        foreach($file in @(Get-ChildItem -LiteralPath (Join-Path $Root 'app') -File -Recurse -Force)) {
            $journal.Files+= [pscustomobject]@{Path=$file.FullName;Hash=(GuardFileFingerprint $file.FullName)}
        }
    }
    foreach($group in @($members | Group-Object Key)) {
        $first=$group.Group[0];$data=GuardData $first.Sid $first.Endpoint
        $registration=ReadGuardJson (Join-Path $data 'registration.json')
        $generation=$null
        if ($registration) {
            $guid=[guid]::Empty
            if (-not [guid]::TryParse([string]$registration.Generation,[ref]$guid) -or $guid -eq [guid]::Empty -or $registration.BundleDirectory -ine (Join-Path $Root 'app')) { throw 'Guardian registration mismatch.' }
            $generation=[string]$registration.Generation
        }
        $running=@($instances | Where-Object { $_.Resident -and $_.Sid -eq $first.Sid -and $_.Endpoint -ceq $first.Endpoint }).Count -gt 0
        if ($running -and $null -eq $generation) { throw 'Running guardian has no readable registration.' }
        $null=ReadGuardJson (Join-Path $data 'stop.json') # Fail on damaged state before deleting tasks, not during rollback.
        $journal.Instances+=[pscustomobject]@{Key=$first.Key;Data=$data;Generation=$generation;PreviousStop=(GuardFileSnapshot (Join-Path $data 'stop.json'));Written=$false;WasRunning=$running}
    }
    if ($processes.Count -gt 0 -and $members.Count -eq 0) { throw 'Running guardian has no owned tasks; use manual maintenance.' }
    if ($Snapshot) { AssertUpgradeSnapshot $Snapshot; CheckUpgradeBudget $Budget }
    # CreateNew never takes over an earlier interrupted installer transaction.
    $parent=Split-Path $journal.Marker
    if (-not [IO.Directory]::Exists($parent)) { [IO.Directory]::CreateDirectory($parent) | Out-Null }
    # An abrupt exit must not leave a launch-blocking marker without its recovery
    # record. Persist the checkpoint before making maintenance visible to clients.
    WriteGuardJson $JournalPath $journal
    try { $marker=[IO.File]::Open($journal.Marker,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None) }
    catch { [IO.File]::Delete($JournalPath);throw } # No marker or runtime state was taken over.
    try { $bytes=[Text.Encoding]::UTF8.GetBytes(($journal | Select-Object Id,Root,JournalPath | ConvertTo-Json));$marker.Write($bytes,0,$bytes.Length);$marker.Flush($true) } finally { $marker.Dispose() }
    try {
        foreach($instance in $journal.Instances) {
            if ($null -ne $instance.Generation) {
                $instance.Written=$true;WriteGuardJson $JournalPath $journal
                WriteGuardJson (Join-Path $instance.Data 'stop.json') @{Generation=$instance.Generation;Reason='Maintenance';InstallerTransaction=$journal.Id}
            }
        }
        CheckUpgradeBudget $Budget
        foreach($task in $members) { $Folder.DeleteTask($task.Name,0) }
        $deadline=[Diagnostics.Stopwatch]::StartNew()
        while (@(OwnedGuardProcesses $Root).Count -gt 0) {
            if ($deadline.Elapsed.TotalSeconds -ge 10) { throw 'Guardian did not stop within ten seconds; no process was force-killed.' }
            Start-Sleep -Milliseconds 100
        }
        if (@(GuardPlans (CurrentGuardTasks $Folder) $Root).Count -gt 0) { throw 'Guardian tasks reappeared during maintenance.' }
        WriteGuardJson $JournalPath $journal
    } catch {
        $failure=$_.Exception.Message
        try { RestoreGuardMaintenance $journal $Folder $JournalPath }
        catch { throw ($failure+' Rollback failed: '+$_.Exception.Message+' Journal: '+$JournalPath) }
        throw $failure
    }
}
function GuardFileFingerprint([string]$Path) {
    if (-not [IO.File]::Exists($Path)) { return $null }
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}
function LocalUpgradePaths([string]$Root) {
    $maintenance=Join-Path $Root 'maintenance'
    return @{
        Request=(Join-Path $maintenance 'local-upgrade-request.txt')
        Ready=(Join-Path $maintenance 'local-upgrade-ready.txt')
        Detail=(Join-Path $maintenance 'local-upgrade-detail.txt')
        Commit=(Join-Path $maintenance 'local-upgrade-commit.txt')
        Lock=(Join-Path $maintenance 'local-upgrade.lock')
    }
}
function ReadLocalUpgradeSignal([string]$Path) {
    if (-not [IO.File]::Exists($Path)) { return }
    $item=Get-Item -LiteralPath $Path
    AssertProtectedInstallerItem $item $true
    # The desktop may replace READY with a commit-time rejection while Setup reads it.
    $stream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,
        ([IO.FileShare]::Read -bor [IO.FileShare]::Delete))
    $reader=[IO.StreamReader]::new($stream,[Text.Encoding]::ASCII)
    try {
        if ($stream.Length -gt 128) { throw 'Local upgrade signal exceeds its expected size.' }
        while (-not $reader.EndOfStream) { $reader.ReadLine() }
    } finally { $reader.Dispose() }
}
function WriteLocalUpgradeSignal([string]$Path,[string[]]$Lines,[bool]$Replace) {
    $temporary=$Path+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    try {
        $stream=[IO.File]::Open($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try {
            $bytes=[Text.Encoding]::ASCII.GetBytes(($Lines -join "`n")+"`n")
            $stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)
        } finally { $stream.Dispose() }
        $file=[IO.FileInfo]::new($temporary)
        $acl=$file.GetAccessControl()
        $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
        $file.SetAccessControl($acl)
        AssertProtectedInstallerItem $file $true
        if ($Replace -and [IO.File]::Exists($Path)) {
            AssertProtectedInstallerItem (Get-Item -LiteralPath $Path) $true
            [IO.File]::Replace($temporary,$Path,[System.Management.Automation.Language.NullString]::Value)
        } else { [IO.File]::Move($temporary,$Path) }
    } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
}
function LockLocalUpgrade([string]$Path) {
    if (-not [IO.File]::Exists($Path)) {
        try { WriteLocalUpgradeSignal $Path @('NPEduTools local upgrade') $false }
        catch [IO.IOException] { if (-not [IO.File]::Exists($Path)) { throw } }
    }
    AssertProtectedInstallerItem (Get-Item -LiteralPath $Path) $true
    try { return [IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None) }
    catch [IO.IOException] { throw 'LOCAL_UPGRADE_BUSY: Another installer is using this installation.' }
}
function RemoveLocalUpgradeSignals($Paths,[string]$Nonce) {
    try {
        # The optional explanation is never a condition for withdrawal or rollback.
        try {
            $hint=@(ReadLocalUpgradeSignal $Paths.Detail)
            if ($hint.Count -gt 0 -and $hint[0] -ceq $Nonce) { [IO.File]::Delete($Paths.Detail) }
        } catch { }
        foreach ($file in @($Paths.Commit,$Paths.Ready)) {
            $signal=@(ReadLocalUpgradeSignal $file)
            if ($signal.Count -gt 0 -and $signal[0] -ceq $Nonce) { [IO.File]::Delete($file) }
        }
    } finally {
        $signal=@(ReadLocalUpgradeSignal $Paths.Request)
        if ($signal.Count -gt 0 -and $signal[0] -ceq $Nonce) { [IO.File]::Delete($Paths.Request) }
    }
}
function LocalUpgradePublisherExists([int]$ProcessId,[datetime]$Written) {
    $publisher=Get-CimInstance Win32_Process -Filter ('ProcessId='+$ProcessId)
    return $null -ne $publisher -and ($null -eq $publisher.CreationDate -or
        $publisher.CreationDate.ToUniversalTime() -le $Written)
}
function ClearAbandonedLocalUpgrade([string]$Root,$Paths) {
    if (-not [IO.File]::Exists($Paths.Request)) { return }
    $request=@(ReadLocalUpgradeSignal $Paths.Request)
    $publisherId=0
    if ($request.Count -ne 2 -or $request[0] -cnotmatch '^[0-9a-f]{32}$' -or $request[0] -ceq ('0'*32) -or
        $request[1] -notmatch '^[0-9]+$' -or -not [int]::TryParse($request[1],[ref]$publisherId) -or $publisherId -le 0) {
        throw 'LOCAL_UPGRADE_UNAVAILABLE: Cannot verify the previous local upgrade request.'
    }
    $written=[IO.File]::GetLastWriteTimeUtc($Paths.Request)
    if (LocalUpgradePublisherExists $publisherId $written) {
        throw 'LOCAL_UPGRADE_BUSY: The previous local installer is still running.'
    }
    if ([IO.File]::Exists((Join-Path $Root 'app\guard-maintenance.json'))) {
        throw 'LOCAL_UPGRADE_UNAVAILABLE: Restore the originating guardian journal before trying again.'
    }
    RemoveLocalUpgradeSignals $Paths $request[0]
}
function OwnedLocalUpgradeRuntime([string]$Root,[switch]$WaitForExit) {
    $app=Join-Path $Root 'app\NPEduTools.App.exe'
    $hostExe=Join-Path $Root 'app\Host\NPEduTools.Host.exe'
    # A second installation can still share the default endpoint and user state.
    foreach ($process in @(Get-CimInstance Win32_Process -Filter "Name='NPEduTools.App.exe' OR Name='NPEduTools.Host.exe'" -ErrorAction Stop)) {
        $expected=if ($process.Name -ieq 'NPEduTools.App.exe') { $app } else { $hostExe }
        # During teardown WMI may still list a PID after its image becomes
        # unreadable. It still counts as busy. Only a later empty scan releases
        # Setup. Never use an unidentified process for selection or recovery.
        if ($WaitForExit -and !$process.ExecutablePath) { $process; continue }
        if ($process.ExecutablePath -ine $expected) { throw 'LOCAL_UPGRADE_RUNTIME: Cannot verify the running installation.' }
        $process
    }
}
function PrimaryLocalUpgradeRuntime([string]$Root) {
    # ClassIsland probes are child instances of Host.exe. Exclude them only
    # from pair selection, never from the final wait for every image to exit.
    $all=@(OwnedLocalUpgradeRuntime $Root)
    $workers=@()
    $servers=@()
    foreach ($item in $all) {
        if ($item.Name -ine 'NPEduTools.Host.exe') { $item; continue }
        if (!$item.CommandLine) { throw 'LOCAL_UPGRADE_RUNTIME: Missing Host command line.' }
        if ($item.CommandLine -match '^\s*(?:"[^"]+"|\S+)\s+--(?:ipc|monitor|schedule|calendar|bridge|powerpoint)-worker(?:\s|$)') {
            $workers+=$item
        } else { $servers+=$item }
    }
    if ($servers.Count -gt 1) { throw 'LOCAL_UPGRADE_RUNTIME: Multiple Host instances.' }
    foreach ($child in $workers) {
        if ($servers.Count -ne 1 -or $child.ParentProcessId -ne $servers[0].ProcessId -or
            $child.SessionId -ne $servers[0].SessionId -or $null -eq $child.CreationDate -or
            $null -eq $servers[0].CreationDate -or $child.CreationDate -lt $servers[0].CreationDate) {
            throw 'LOCAL_UPGRADE_RUNTIME: Cannot associate the worker with the original Host.'
        }
        try { $owner=LocalUpgradeOwnerSid $child }
        catch {
            # A short-lived query may finish between the process and SID lookups.
            if (@(OwnedLocalUpgradeRuntime $Root | Where-Object ProcessId -eq $child.ProcessId).Count -eq 0) { continue }
            throw
        }
        if ($owner -cne (LocalUpgradeOwnerSid $servers[0])) { throw 'LOCAL_UPGRADE_RUNTIME: Worker account mismatch.' }
    }
    $servers
}
function LocalUpgradeOwnerSid($Process) {
    try { $owner=Invoke-CimMethod -InputObject $Process -MethodName GetOwnerSid -ErrorAction Stop }
    catch { throw 'LOCAL_UPGRADE_RUNTIME: Cannot query the classroom session owner.' }
    if ($owner.ReturnValue -ne 0 -or [string]$owner.Sid -notmatch '^S-1-[0-9-]+$') { throw 'LOCAL_UPGRADE_RUNTIME: Cannot verify the classroom session owner.' }
    return [string]$owner.Sid
}
function ReadLocalUpgradeDecision([string]$Path,[string]$Nonce) {
    $ready=@(ReadLocalUpgradeSignal $Path)
    if ($ready.Count -eq 0 -or $ready[0] -cne $Nonce) { return $null }
    if ($ready.Count -ne 2) { throw 'The local upgrade reply is incomplete.' }
    switch -CaseSensitive ($ready[1]) {
        'READY' { return 'READY' }
        'BUSY' {
            # Protocol 1 remains two lines. A hint can only explain an existing refusal.
            try { $detail=@(ReadLocalUpgradeSignal (Join-Path (Split-Path $Path) 'local-upgrade-detail.txt')) }
            catch { $detail=@() }
            if ($detail.Count -eq 2 -and $detail[0] -ceq $Nonce -and
                $detail[1] -cin @('DRAFT','WINDOW','RECORDING','STUDY','ACTIVITY')) {
                throw ('LOCAL_UPGRADE_BUSY: '+$detail[1])
            }
            throw 'LOCAL_UPGRADE_BUSY: NPEduTools is busy or has unsaved work.'
        }
        'POLICY' { throw 'LOCAL_UPGRADE_POLICY: School policy or the original exit verification did not authorize local shutdown.' }
        'UNAVAILABLE' { throw 'LOCAL_UPGRADE_UNAVAILABLE: The handoff was not completed. No files were replaced.' }
        default { throw 'The local upgrade reply has an unknown status.' }
    }
}
function PrepareLocalUpgrade([string]$Root,[string]$JournalPath,$Folder,$Setup) {
    $paths=LocalUpgradePaths $Root
    $directory=Split-Path $paths.Request
    # A partial removal can leave the registry protocol but no handshake directory.
    # Only an idle installation can rebuild it. Keep the usual lock and journal.
    if (-not [IO.Directory]::Exists($directory)) {
        if ($Setup.HasExited -or @(OwnedLocalUpgradeRuntime $Root).Count -ne 0) {
            throw 'LOCAL_UPGRADE_UNAVAILABLE: Close the running installation before repairing its missing maintenance directory.'
        }
        AssertProtectedInstallerTree $Root
        [IO.Directory]::CreateDirectory($directory) | Out-Null
        AssertProtectedInstallerTree $Root
    }
    AssertProtectedInstallerItem (Get-Item -LiteralPath $directory) $true
    $lock=LockLocalUpgrade $paths.Lock
    try {
        ClearAbandonedLocalUpgrade $Root $paths
        InvokeLocalUpgradeHandoff $Root $JournalPath $Folder $Setup $paths
    } finally { $lock.Dispose() }
}
function RecordHandoffStage([string]$Stage) {
    if (-not $traceClock) { return }
    try {
        [IO.File]::AppendAllText($traceFile,("$($traceClock.ElapsedMilliseconds) $Stage" + [Environment]::NewLine))
    } catch { } # Diagnostic only. Never change a maintenance decision.
}
function InvokeLocalUpgradeHandoff([string]$Root,[string]$JournalPath,$Folder,$Setup,$Paths) {
    if ($Setup.HasExited) { throw 'The owning setup exited before maintenance began.' }
    $runtime=@(PrimaryLocalUpgradeRuntime $Root)
    if ($runtime.Count -eq 0) {
        # No original session will be restarted to register its tasks again.
        PrepareGuardMaintenance $Root $JournalPath $Folder -RestoreTasksOnComplete
        return
    }
    $app=@($runtime | Where-Object Name -eq 'NPEduTools.App.exe')
    $service=@($runtime | Where-Object Name -eq 'NPEduTools.Host.exe')
    if ($app.Count -ne 1 -or $service.Count -ne 1) { throw 'LOCAL_UPGRADE_RUNTIME: Cannot verify the running desktop and Host pair.' }
    if ($null -eq $app[0].CreationDate -or $null -eq $service[0].CreationDate) {
        throw 'LOCAL_UPGRADE_RUNTIME: Cannot verify process start times.'
    }
    $session=$Setup.SessionId
    if ($session -le 0 -or $app[0].SessionId -ne $session -or $service[0].SessionId -ne $session) {
        throw 'LOCAL_UPGRADE_RUNTIME: NPEduTools runs in a different Windows session.'
    }
    $sid=LocalUpgradeOwnerSid $app[0]
    if ((LocalUpgradeOwnerSid $service[0]) -cne $sid) { throw 'LOCAL_UPGRADE_RUNTIME: The desktop and Host run under different Windows accounts.' }
    $guardData=GuardData $sid 'default'
    $registration=ReadGuardJson (Join-Path $guardData 'registration.json')
    $stop=ReadGuardJson (Join-Path $guardData 'stop.json')
    if ($null -ne $registration -and $registration.BundleDirectory -ieq (Join-Path $Root 'app') -and
        $null -ne $stop -and $stop.Generation -eq $registration.Generation -and $stop.Reason -eq 'Maintenance') {
        throw 'The original account is in guardian maintenance. Use the idle installer path to preserve the pause.'
    }
    $originalTasks=@(GuardPlans (CurrentGuardTasks $Folder) $Root |
        Where-Object { $_.Endpoint -ceq 'default' -and $_.Sid -ceq $sid })
    $appTask=@($originalTasks | Where-Object Role -eq 'App')
    $hostTask=@($originalTasks | Where-Object Role -eq 'Host')
    if ($appTask.Count -ne 1 -or $hostTask.Count -ne 1 -or $originalTasks.Count -ne 4) {
        throw 'LOCAL_UPGRADE_UNAVAILABLE: Cannot verify the original task group.'
    }
    $nonce=[guid]::NewGuid().ToString('N')
    $traceFile=Join-Path (Split-Path $JournalPath) 'handoff-ms.txt'
    $traceClock=[Diagnostics.Stopwatch]::StartNew()
    RecordHandoffStage 'SNAPSHOT'
    $snapshot=OpenUpgradeSnapshot $Root
    $published=$false
    try {
        if ($Setup.HasExited) { throw 'The owning setup exited before handoff.' }
        $deadline=[Diagnostics.Stopwatch]::StartNew()
        WriteLocalUpgradeSignal $Paths.Request @($nonce,[string]$Setup.Id) $false
        $published=$true
        RecordHandoffStage 'REQUEST'
        while ((ReadLocalUpgradeDecision $Paths.Ready $nonce) -ne 'READY') {
            if ($Setup.HasExited -or $deadline.Elapsed.TotalSeconds -ge 90) {
                throw 'LOCAL_UPGRADE_NO_REPLY: Timed out waiting for the classroom desktop to reserve the local upgrade.'
            }
            Start-Sleep -Milliseconds 150
        }
        if ($Setup.HasExited) { throw 'The owning setup exited before guardian maintenance.' }
        RecordHandoffStage 'READY'
        $budget=@{Ready=[Diagnostics.Stopwatch]::StartNew();Request=$deadline}
        PrepareGuardMaintenance $Root $JournalPath $Folder -RestoreTasksOnComplete -Snapshot $snapshot -Budget $budget
        $current=@(PrimaryLocalUpgradeRuntime $Root)
        foreach ($original in $runtime) {
            if (-not @($current | Where-Object { $_.ProcessId -eq $original.ProcessId -and $_.CreationDate -eq $original.CreationDate }).Count) {
                throw 'The original desktop or Host changed during the upgrade handoff.'
            }
        }
        AssertUpgradeSnapshot $snapshot -Prepared
        CheckUpgradeBudget $budget
        if ($current.Count -ne $runtime.Count -or $Setup.HasExited -or
            (ReadLocalUpgradeDecision $Paths.Ready $nonce) -ne 'READY') { throw 'The local upgrade handoff expired.' }
        $prepared=ReadGuardJson $JournalPath
        foreach ($task in $originalTasks) {
            $matching=@($prepared.Tasks | Where-Object { $_.Name -ceq $task.Name -and $_.Xml -ceq $task.Xml })
            if ($matching.Count -ne 1) { throw 'Original task changed during handoff.' }
        }
        WriteGuardJson (Join-Path (Split-Path $JournalPath) 'local-upgrade-restart.json') @{
            Sid=$sid;Session=$session;AppTask=$appTask[0];Nonce=$nonce;JournalId=$prepared.Id
            AppPid=$app[0].ProcessId;AppStarted=([datetime]$app[0].CreationDate).Ticks
        }
        CheckUpgradeBudget $budget
        WriteLocalUpgradeSignal $Paths.Commit @($nonce) $true
        RecordHandoffStage 'COMMIT'
        $exitDeadline=[Diagnostics.Stopwatch]::StartNew()
        do {
            $null=ReadLocalUpgradeDecision $Paths.Ready $nonce
            if (@(OwnedLocalUpgradeRuntime $Root -WaitForExit).Count -eq 0) { break }
            if ($Setup.HasExited -or $exitDeadline.Elapsed.TotalSeconds -ge 12) {
                throw 'LOCAL_UPGRADE_EXIT_TIMEOUT: Timed out waiting for the desktop and Host to exit. No process was forced to close.'
            }
            Start-Sleep -Milliseconds 150
        } while ($true)
        RecordHandoffStage 'EXITED'
        AssertUpgradeSnapshot $snapshot -Prepared
    } finally {
        foreach ($stream in $snapshot.Held.Values) { $stream.Dispose() }
        if ($published) { RemoveLocalUpgradeSignals $Paths $nonce }
    }
    # Fail before Setup writes anything if another reader still owns the files.
    foreach ($file in $snapshot.Files) {
        try { [IO.File]::Open($file.Path,'Open','Read','None').Dispose() }
        catch { throw 'LOCAL_UPGRADE_SNAPSHOT: Application files still in use.' }
    }
    RecordHandoffStage 'RELEASED'
}
function RestartLocalUpgrade([string]$Root,$Journal,[string]$Directory,$Folder) {
    $path=Join-Path $Directory 'local-upgrade-restart.json'
    if (-not [IO.File]::Exists($path)) { return }
    $lock=LockLocalUpgrade (LocalUpgradePaths $Root).Lock
    try { ResumeOriginalDesktop $Root $Journal $Directory $Folder }
    finally { $lock.Dispose() }
}
function VerifiedDesktopRuntime($Root,$Restart) {
    $runtime=@(PrimaryLocalUpgradeRuntime $Root)
    foreach ($process in $runtime) {
        if ($process.SessionId -ne $Restart.Session -or (LocalUpgradeOwnerSid $process) -cne $Restart.Sid) {
            throw 'This installation is already active in another Windows session.'
        }
    }
    foreach ($name in @('NPEduTools.App.exe','NPEduTools.Host.exe')) {
        if (@($runtime | Where-Object Name -eq $name).Count -gt 1) { throw 'Multiple application instances during recovery.' }
    }
    return $runtime
}
function ResumeOriginalDesktop([string]$Root,$Journal,[string]$Directory,$Folder) {
    $path=Join-Path $Directory 'local-upgrade-restart.json'
    $restart=ReadGuardJson $path
    if ($null -eq $restart) { return }
    $paths=LocalUpgradePaths $Root
    if ($Journal.Phase -notin @('Installed','Completed','Restored') -or [IO.File]::Exists($Journal.Marker) -or [IO.File]::Exists($paths.Request)) {
        throw 'Installation or restoration did not complete. The application was not started.'
    }
    $task=GuardTaskInfo $restart.AppTask.Name $restart.AppTask.Xml $Root
    if ($task.Role -ne 'App' -or $task.Endpoint -cne 'default' -or $task.Sid -cne $restart.Sid -or [int]$restart.Session -le 0) {
        throw 'Cannot verify the original Windows session and task definition.'
    }
    if (-not $restart.JournalId -or $restart.JournalId -cne $Journal.Id) { throw 'Recovery transaction mismatch.' }
    if (@($Journal.Tasks | Where-Object { $_.Name -ceq $task.Name -and $_.Xml -ceq $task.Xml }).Count -ne 1) {
        throw 'Original desktop task mismatch.'
    }
    $runtime=@(VerifiedDesktopRuntime $Root $restart)
    $launch=$null
    if ($runtime.Name -notcontains 'NPEduTools.App.exe') {
        # Starting the desktop also starts the Host if its mutex is absent.
        $launch=$task
    } elseif ($runtime.Name -notcontains 'NPEduTools.Host.exe' -and $Journal.Phase -eq 'Restored') {
        # Only the original, already authorized App may need its Host back.
        # A new App must perform its own startup and agreement checks.
        $app=$runtime[0]
        if ($app.ProcessId -ne $restart.AppPid -or ([datetime]$app.CreationDate).Ticks -ne $restart.AppStarted) {
            throw 'Desktop changed during rollback.'
        }
        $hosts=@($Journal.Tasks | Where-Object { $_.Key -ceq $task.Key -and $_.Role -ceq 'Host' })
        if ($hosts.Count -ne 1) { throw 'Missing original Host task.' }
        $launch=GuardTaskInfo $hosts[0].Name $hosts[0].Xml $Root
        if ($launch.Key -cne $task.Key -or $launch.Role -cne 'Host') { throw 'Original Host task mismatch.' }
    }
    if ($launch) {
        $relative=if ($launch.Role -eq 'App') { 'app\NPEduTools.App.exe' } else { 'app\Host\NPEduTools.Host.exe' }
        AssertProtectedInstallerItem (Get-Item -LiteralPath (Join-Path $Root $relative)) $true
        $existing=@(CurrentGuardTasks $Folder | Where-Object Name -eq $launch.Name)
        if ($existing.Count -ne 1 -or $existing[0].Xml -cne $launch.Xml) {
            throw 'The original launch task is missing or changed.'
        }
        $live=@(VerifiedDesktopRuntime $Root $restart)
        if ($launch.Role -eq 'Host' -and
            @($live | Where-Object { $_.ProcessId -eq $restart.AppPid -and ([datetime]$_.CreationDate).Ticks -eq $restart.AppStarted }).Count -ne 1) {
            throw 'Original desktop exited during rollback.'
        }
        if ($live.Name -notcontains ('NPEduTools.'+$launch.Role+'.exe')) {
            # TASK_RUN_USE_SESSION_ID | TASK_RUN_USER_SID. Preserve the original interactive token.
            $null=$Folder.GetTask($launch.Name).RunEx($null,12,[int]$restart.Session,$task.Sid)
        }
    }
    # RunEx may report success for a disabled or queued task. Confirm both exact
    # executable paths and the original user/session before reporting success.
    $deadline=[Diagnostics.Stopwatch]::StartNew()
    do {
        $runtime=@(VerifiedDesktopRuntime $Root $restart)
        if ($runtime.Name -contains 'NPEduTools.App.exe' -and $runtime.Name -contains 'NPEduTools.Host.exe') { break }
        if ($deadline.Elapsed.TotalSeconds -ge 15) { throw 'Cannot confirm both installed processes in the original Windows session.' }
        Start-Sleep -Milliseconds 250
    } while ($true)
    $restored=@(GuardPlans (CurrentGuardTasks $Folder) $Root | Where-Object Key -ceq $task.Key)
    if ($restored.Count -ne 4) {
        throw 'App and Host restarted, but the original Windows account still has incomplete guardian login registration.'
    }
    [IO.File]::Delete($path)
}
function WriteGuardResult([string]$Directory,[string]$Operation,[string]$Message) {
    # Keep Prepare's failure even if the installer's later Restore succeeds.
    if ($Operation -in @('Prepare','PrepareLocalUpgrade','Restore','Complete','CompleteInstall','RestartLocalUpgrade')) {
        [IO.File]::WriteAllText((Join-Path $Directory ($Operation+'-result.txt')),$Message,[Text.Encoding]::UTF8)
    }
    [IO.File]::WriteAllText((Join-Path $Directory 'result.txt'),$Message,[Text.Encoding]::UTF8)
}
# Tests dot-source the same ownership and transaction code with private scheduler fixtures.
if ($MyInvocation.InvocationName -eq '.') { return }
try {
    if ($Action -eq 'ValidateInstallRoot') { AssertProtectedInstallerTree $InstallRoot; exit 0 }
    if ($Action -eq 'SecureSchoolPolicyState') { ProtectSchoolPolicyDirectory $InstallRoot; exit 0 }
    if (-not $Action -or -not $InstallRoot -or -not $TransactionDirectory) { throw 'Missing maintenance arguments.' }
    $root=GuardPath $InstallRoot;$directory=GuardPath $TransactionDirectory
    if ($directory -ieq $root -or $directory.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Maintenance journal must be outside installation.' }
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    # Never allow an unprivileged account to replace XML that an elevated restore executes.
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal=[Security.Principal.WindowsPrincipal]::new($identity)
        $acl=[IO.Directory]::GetAccessControl($directory,[Security.AccessControl.AccessControlSections]::Access)
        $acl.SetAccessRuleProtection($true,$false)
        foreach($rule in @($acl.Access)) { $acl.RemoveAccessRuleSpecific($rule) }
        $sids=@('S-1-5-18','S-1-5-32-544')
        if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { $sids+=$identity.User.Value }
        foreach($sid in $sids) { $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),'FullControl','ContainerInherit,ObjectInherit','None','Allow')) }
        [IO.Directory]::SetAccessControl($directory,$acl)
    } finally { $identity.Dispose() }
    $journalPath=Join-Path $directory 'journal.json'
    if ($Action -in @('Prepare','PrepareLocalUpgrade')) {
        if ([IO.File]::Exists($journalPath)) { throw 'Maintenance transaction already exists.' }
        $service=New-Object -ComObject Schedule.Service;$service.Connect();$folder=$service.GetFolder('\')
        if ($Action -eq 'PrepareLocalUpgrade') {
            $setup=[Diagnostics.Process]::GetProcessById($InstallerProcessId)
            try { PrepareLocalUpgrade $root $journalPath $folder $setup }
            finally { $setup.Dispose() }
        } else { PrepareGuardMaintenance $root $journalPath $folder }
    } else {
        $journal=ReadGuardJson $journalPath
        if ($null -eq $journal -or $journal.Root -ine $root -or $journal.Marker -ine (Join-Path $root 'app\guard-maintenance.json')) { throw 'Maintenance transaction mismatch.' }
        if ($Action -eq 'Restore') {
            # A durable Restored checkpoint needs only local marker cleanup.
            # Do not block it (or Complete below) on an unrelated COM service.
            $folder=$null
            if ($journal.Phase -ne 'Restored') {
                $service=New-Object -ComObject Schedule.Service;$service.Connect();$folder=$service.GetFolder('\')
            }
            RestoreGuardMaintenance $journal $folder $journalPath
        } elseif ($Action -eq 'CompleteInstall' -or
            ($Action -eq 'Complete' -and $journal.RestoreTasksOnComplete -eq $true)) {
            $folder=$null
            if ($journal.Phase -eq 'Prepared' -and @($journal.Tasks).Count -gt 0) {
                $service=New-Object -ComObject Schedule.Service;$service.Connect();$folder=$service.GetFolder('\')
            }
            CompleteInstalledGuard $journal $folder $journalPath
        } elseif ($Action -eq 'RestartLocalUpgrade') {
            if ([IO.File]::Exists((Join-Path $directory 'local-upgrade-restart.json'))) {
                $service=New-Object -ComObject Schedule.Service;$service.Connect();$folder=$service.GetFolder('\')
                RestartLocalUpgrade $root $journal $directory $folder
            }
        } else {
            if ($journal.Phase -ne 'Completed' -or [IO.File]::Exists($journal.Marker)) { CheckGuardMarker $journal }
            $journal.Phase='Completed';WriteGuardJson $journalPath $journal
            [IO.File]::Delete($journal.Marker)
        }
    }
    WriteGuardResult $directory $Action 'OK'
    exit 0
} catch {
    if ($Action -in @('Prepare','PrepareLocalUpgrade','Restore','Complete','CompleteInstall','RestartLocalUpgrade') -and $TransactionDirectory -and [IO.Directory]::Exists($TransactionDirectory)) {
        WriteGuardResult $TransactionDirectory $Action $_.Exception.Message
    }
    Write-Error $_ -ErrorAction Continue
    exit 1
}
