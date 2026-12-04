#requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Policy.ps1')
. (Join-Path $PSScriptRoot 'Inventory.ps1')
. (Join-Path $PSScriptRoot 'PilotEvidence.ps1')
. (Join-Path $PSScriptRoot 'TargetProcesses.ps1')

function Assert-Equal($Actual, $Expected, [string]$Name) {
    if ($Actual -ne $Expected) { throw "$Name expected [$Expected], got [$Actual]" }
    $script:passed++
    Write-Output "PASS $Name"
}

function New-ItemFixture($Edition, $Version, $Type = 'MSI', $Owner = 'Machine') {
    [pscustomobject]@{
        Id = "$Owner|Fixture"; Name = 'eXpress'; Edition = $Edition; Version = $Version
        Type = $Type; Owner = $Owner; Root = 'C:\Apps\eXpress'; Issue = ''; Code = ''
        Fingerprint = "$Edition|$Version|$Type|$Owner"
    }
}

$passed = 0
$minimum = Convert-ExpressVersion '3.76.0'
foreach ($version in '1.0','3.76.62','3.78.62','4.0.10.471','100.0.0.0') {
    Assert-Equal (Get-ExpressPlan (New-ItemFixture Public $version) $minimum Machine '').Plan Remove "Public $version"
}
foreach ($version in '3.76','3.76.0','3.76.0.1','3.76.62','3.78.62','3.100.0','4.0') {
    Assert-Equal (Get-ExpressPlan (New-ItemFixture Corporate $version) $minimum Machine '').Plan Keep "Corporate $version"
}
foreach ($version in '3.75.99','3.9.9999','3.75.9999.99') {
    Assert-Equal (Get-ExpressPlan (New-ItemFixture Corporate $version) $minimum Machine '').Plan Remove "Old Corporate $version"
}
foreach ($version in '', '3', '3.76.0-beta', '3.76..0', '3.76.0.0.0', '3.2147483648') {
    Assert-Equal (Get-ExpressPlan (New-ItemFixture Public $version) $minimum Machine '').Plan Skip "Rejected version [$version]"
}
Assert-Equal (Get-ExpressPlan (New-ItemFixture Unknown '3.75.0') $minimum Machine '').Plan Skip 'Unknown edition'
Assert-Equal (Get-ExpressPlan (New-ItemFixture Corporate '3.76.62') (Convert-ExpressVersion '3.77') Machine '').Plan Remove 'Custom minimum'
foreach ($name in 'Outlook Express','SQL Server Express','Visual Studio Express','ExpressVPN','Express Corporate Tools') {
    Assert-Equal (Test-ExpressCandidateName $name) $false "Excluded $name"
}
Assert-Equal (Test-ExpressCandidateName 'eXpress Corporate') $true 'Exact Corporate candidate'

$item = New-ItemFixture Public '3.1'
$script:calls = 0
$noLaunch = { $script:calls++; throw 'Unexpected launch' }
$goodLaunch = { $script:calls++; @{ Code = 0; Timeout = $false } }
$verifyAbsent = { 'Absent' }
$refreshSame = { @{ Items = @($item); Blocked = $false } }
$idle = { $false }
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $false { throw 'Unexpected refresh' } $idle $noLaunch $verifyAbsent
Assert-Equal $r.Plan Remove 'Audit proposes removal'
Assert-Equal $r.Action None 'Audit has no operation'
Assert-Equal $script:calls 0 'Audit does not launch'

$updated = New-ItemFixture Corporate '3.78.62'
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true { @{ Items = @($updated) } } $idle $noLaunch $verifyAbsent
Assert-Equal $r.Reason EvidenceChangedOrRemovalNoLongerAllowed 'Revalidation blocks update to protected Corporate'
Assert-Equal $r.Verification CorporateAtOrAboveMinimum 'Revalidation explains protected version'
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true $refreshSame { $true } $noLaunch $verifyAbsent
Assert-Equal $r.Reason ExpressProcessRunning 'Running app skipped'
Assert-Equal $r.Action Busy 'Running app is reported as Busy'
$exe = New-ItemFixture Public '3.2' EXE 'S-1-5-21-1'
$r = Invoke-ExpressDecision $exe @($exe) $minimum Machine 'S-1-5-18' $true {} $idle $noLaunch $verifyAbsent
Assert-Equal $r.Reason RequiresProfileOwner 'SYSTEM cannot launch user EXE'
$r = Invoke-ExpressDecision $exe @($exe) $minimum User 'S-1-5-21-2' $true {} $idle $noLaunch $verifyAbsent
Assert-Equal $r.Reason RequiresProfileOwner 'Another user cannot launch user EXE'
$updated.Id = 'AnotherKey'
$separateMachine = New-ItemFixture Corporate '3.78.62'
$separateMachine.Root = 'C:\Program Files\eXpress'
$r = Invoke-ExpressDecision $exe @($exe,$separateMachine) $minimum User $exe.Owner $true {} $idle $noLaunch $verifyAbsent
Assert-Equal $r.Reason SharedOrUnresolvedLocation 'Potential shared AppData blocks EXE removal'
$r = Invoke-ExpressDecision $exe @($exe) $minimum User $exe.Owner $false {} $idle $noLaunch $verifyAbsent
Assert-Equal $r.Plan Remove 'Owner can audit eligible EXE'
$r = Invoke-ExpressDecision $item @($item,$updated) $minimum Machine '' $true {} $idle $noLaunch $verifyAbsent
Assert-Equal $r.Reason SharedOrUnresolvedLocation 'Shared root blocks removal'
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true { @{ Items = @() } } $idle $noLaunch $verifyAbsent
Assert-Equal $r.Action Skipped 'Repeat or vanished registration never launches'
Assert-Equal $script:calls 0 'Guards prevent launches'

$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true $refreshSame $idle $goodLaunch $verifyAbsent
Assert-Equal $r.Action Removed 'Success requires verified absence'
Assert-Equal $script:calls 1 'Verified operation launches exactly once'
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true $refreshSame $idle $goodLaunch { 'StillPresent' }
Assert-Equal $r.Action Indeterminate 'Zero exit code with remaining files'
foreach ($case in @(
    @{ Code = 3010; Action = 'Reboot'; Reboot = 'Required' },
    @{ Code = 1641; Action = 'Reboot'; Reboot = 'InitiatedByInstaller' },
    @{ Code = 1618; Action = 'Busy'; Reboot = 'No' },
    @{ Code = 1603; Action = 'Error'; Reboot = 'No' }
)) {
    $r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true $refreshSame $idle { @{ Code = $case.Code } } $verifyAbsent
    Assert-Equal $r.Action $case.Action "Installer exit $($case.Code)"
    Assert-Equal $r.Reboot $case.Reboot "Reboot field $($case.Code)"
    Assert-Equal $r.ExitCode $case.Code "Installer exit retained $($case.Code)"
}
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true $refreshSame $idle { @{ Timeout = $true } } { throw 'Unexpected verify' }
Assert-Equal $r.Reason UninstallerTimeout 'Timeout makes outcome indeterminate'
Assert-Equal (Get-ExpressExitCode @([pscustomobject]$r)) 3 'Timeout exit code'
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true $refreshSame $idle { throw 'Mock error' } $verifyAbsent
Assert-Equal $r.Action Error 'Launch exception recorded'
Assert-Equal (Get-ExpressExitCode @([pscustomobject]@{ Action = 'Busy'; Plan = 'Remove' })) 2 'Partial exit code'
Assert-Equal (Get-ExpressExitCode @([pscustomobject]@{ Action = 'Removed'; Plan = 'Remove' })) 0 'Successful exit code'
Assert-Equal (Test-ExpressCandidateName 'eXpress_Corporate') $true 'Underscored Corporate registration'
Assert-Equal (Test-ExpressCandidateName 'eXpress_Corporate (x64)') $true 'Underscored Corporate with suffix'
Assert-Equal (Test-ExpressCandidateName 'eXpress_Corporate Tools') $false 'Unrelated Corporate-like name'
Assert-Equal (Test-CorporateLabel 'eXpress_Corporate') $true 'Underscored Corporate product identity'
Assert-Equal (Test-MsiFileVersion '3.67.45' '3.67.45.56050') $true 'MSI three-field version matches the binary build'
Assert-Equal (Test-MsiFileVersion '3.78.62' '3.78.62.63106') $true 'Corporate three-field version matches the binary build'
Assert-Equal (Test-MsiFileVersion '3.78.62.1' '3.78.62.63106') $false 'Conflicting explicit MSI build rejected'
Assert-Equal (Test-MsiFileVersion '3.78.61' '3.78.62.63106') $false 'Conflicting MSI patch rejected'

foreach ($fixture in @(
    @{ Name = 'eXpress'; File = 'eXpress'; Msi = 'eXpress'; Version = '3.12'; Expected = 'Remove' },
    @{ Name = 'eXpress'; File = 'eXpress'; Msi = 'eXpress'; Version = '999.10.1.1'; Expected = 'Remove' },
    @{ Name = 'eXpress Corporate'; File = 'eXpress_Corporate'; Msi = 'eXpress Corporate'; Version = '3.75.99'; Expected = 'Remove' },
    @{ Name = 'eXpress_Corporate'; File = 'eXpress_Corporate'; Msi = 'eXpress Corporate'; Version = '3.76.0'; Expected = 'Keep' }
)) {
    $recognized = [pscustomobject]@{
        Name = $fixture.Name; FileProduct = $fixture.File; MsiName = $fixture.Msi
        Publisher = 'Unlimited Technology LLC'; FileCompany = 'Unlimited Technology LLC'; MsiPublisher = 'Unlimited Technology LLC'
        Type = 'MSI'; Owner = 'Machine'; Version = $fixture.Version
        Code = [guid]::NewGuid().ToString('B'); Exe = 'C:\Example\eXpress.exe'; Edition = ''; Issue = ''
    }
    $identityResult = Get-ExpressIdentity $recognized
    $recognized.Edition = $identityResult.Edition
    Assert-Equal (Get-ExpressPlan $recognized $minimum Machine '').Plan $fixture.Expected "Identity without a package profile $($fixture.Name) $($fixture.Version)"
}
$recognized.FileCompany = 'Another Publisher'
Assert-Equal (Get-ExpressIdentity $recognized).Issue UnknownOrConflictingPublisher 'File company mismatch blocks edition'
$recognized.FileCompany = 'Unlimited Technology LLC'
$recognized.FileProduct = 'eXpress'
Assert-Equal (Get-ExpressIdentity $recognized).Issue ConflictingEdition 'Conflicting installed and binary editions skipped'

$iniFixture = [pscustomobject]@{
    ApplicationFolderStatus = 'Corroborated'; ApplicationFolder = $PSScriptRoot; TransformsPresent = $false
    Errors = @(); OtherComponentTables = @(); RemoveIniFile = @{ Status = 'TableAbsent' }
    Component = @{ Name = 'AddLineTo_AppConfig.ini'; Directory = 'APPLICATIONFOLDER'; Attributes = 256 }
    IniTargets = @((Join-Path $PSScriptRoot 'AppConfig.ini'))
    IniSequence = @(@{ Action = 'RemoveIniValues' }, @{ Action = 'WriteIniValues' })
    IniFile = @{ Status = 'Read'; Rows = @(
        foreach ($key in 'AutoLaunchCts','AutoUpdate','StartMinimized','Update','Vdi') {
            [pscustomobject]@{ Key = $key; Section = 'AppConfig'; Action = '0'; DirProperty = 'APPLICATIONFOLDER' }
        }
    ) }
}
$iniFixture | Add-Member -NotePropertyName CreateFolder -NotePropertyValue @{
    Status = 'Read'; Rows = @([pscustomobject]@{
        Directory = 'APPLICATIONFOLDER'; TargetPath = $PSScriptRoot; Resolution = 'CorroboratedApplicationFolder'
    })
}
Assert-Equal (Get-PilotComponentIssue $iniFixture $PSScriptRoot) $null 'Corroborated CreateFolder root is accepted'
$folderRow = $iniFixture.CreateFolder.Rows[0]
$folderRow.Directory = 'CommonAppDataFolder'
$folderRow.Resolution = 'UnresolvedDirectoryProperty'
Assert-Equal (Get-PilotComponentIssue $iniFixture $PSScriptRoot) 'CreateFolder:CommonAppDataFolder:UnresolvedTarget' 'Unresolved CreateFolder property blocks pilot'
$folderRow.Directory = 'APPLICATIONFOLDER'
$folderRow.Resolution = 'CorroboratedApplicationFolder'
$folderRow.TargetPath = Join-Path $PSScriptRoot 'Other'
Assert-Equal (Get-PilotComponentIssue $iniFixture $PSScriptRoot) "CreateFolder:APPLICATIONFOLDER:OutsideOwnRoot:$($folderRow.TargetPath)" 'Resolved folder outside its own root is refused'
$folderRow.TargetPath = $PSScriptRoot
$iniFixture.CreateFolder.Status = 'ReadError'
Assert-Equal (Get-PilotComponentIssue $iniFixture $PSScriptRoot) 'CreateFolder:RowsUnconfirmed:ReadError' 'Unreadable CreateFolder blocks pilot'
$iniFixture.CreateFolder.Status = 'Read'
$iniFixture.OtherComponentTables = @('Registry')
Assert-Equal (Get-PilotComponentIssue $iniFixture $PSScriptRoot) 'Component:UnsupportedResourceTables:Registry' 'Unreviewed Registry resource blocks pilot'
$iniFixture.OtherComponentTables = @()
$iniFixture.IniFile.Rows[0].Key = 'Update'
Assert-Equal (Get-PilotComponentIssue $iniFixture $PSScriptRoot) 'IniFile:AppConfig:UnexpectedRows' 'Duplicate or missing INI key blocks pilot'

$publicReport = @{ ApplicationFolder = 'C:\Apps\eXpress'; IniTargets = @('C:\Apps\eXpress\AppConfig.ini')
    CreateFolder = @{ Rows = @(@{ Directory = 'APPLICATIONFOLDER'; TargetPath = 'C:\Apps\eXpress' }) } }
$corporateReport = @{ ApplicationFolder = 'C:\Apps\eXpress_Corporate'; IniTargets = @('C:\Apps\eXpress_Corporate\AppConfig.ini') }
Assert-Equal (Get-PilotResourceOverlap $publicReport $corporateReport) $null 'Independent MSI CreateFolder roots do not overlap'
$corporateReport.ApplicationFolder = $publicReport.ApplicationFolder
Assert-Equal ((Get-PilotResourceOverlap $publicReport $corporateReport) -like 'Directory:APPLICATIONFOLDER:OverlapsCorporate:*') $true 'A common root is blocked'
$corporateReport.ApplicationFolder = 'C:\Apps\eXpress\Corporate'
Assert-Equal ((Get-PilotResourceOverlap $publicReport $corporateReport) -like 'Directory:APPLICATIONFOLDER:OverlapsCorporate:*') $true 'Nested roots are blocked on the path boundary'
$corporateReport.ApplicationFolder = 'C:\Apps\eXpress_Corporate'
$publicReport.CreateFolder.Rows[0].TargetPath = 'C:\Apps'
Assert-Equal ((Get-PilotResourceOverlap $publicReport $corporateReport) -like 'CreateFolder:APPLICATIONFOLDER:OverlapsCorporate:*') $true 'CreateFolder ancestor of Corporate is blocked'
$publicReport.CreateFolder.Rows[0].TargetPath = 'C:\Apps\eXpress_Corporate'
Assert-Equal ((Get-PilotResourceOverlap $publicReport $corporateReport) -like 'CreateFolder:APPLICATIONFOLDER:OverlapsCorporate:*') $true 'CreateFolder explicitly targeting Corporate is blocked'

# Isolate Windows file paths for these tests so the same fixtures run on Windows PowerShell 5.1 and Linux.
& {
    function Get-SafeLocalPath([string]$Path) {
        if ($Path -match '\A[A-Z]:\\') { $Path }
    }
    $publicId = '{00000000-0000-4000-8000-000000000001}'
    $corporateId = '{00000000-0000-4000-8000-000000000002}'
    $publicRoot = 'C:\Program Files\eXpress'
    $corporateRoot = 'C:\Program Files\eXpress_Corporate'
    $publicComponents = ,@('AppComponent', $publicId, 'KeyFile')
    $publicFiles = @( @('KeyFile', 'AppComponent', 'helper.dll'), @('MainFile', 'AppComponent', 'EXPRES~1.EXE|eXpress.exe') )
    $publicEvidence = Resolve-MsiInstallEvidence $publicComponents $publicFiles @('eXpress.exe') '' {
        param($id)
        if ($id -eq $publicId) { "$publicRoot\helper.dll" }
    }
    Assert-Equal $publicEvidence.Path "$publicRoot\eXpress.exe" 'No InstallLocation needed with a registered component key file'
    Assert-Equal $publicEvidence.KeyPath "$publicRoot\helper.dll" 'Reports the file that anchors the registered component'
    Assert-Equal $publicEvidence.Component $publicId 'Reports owning MSI component GUID'
    Assert-Equal $publicEvidence.Complete $true 'Complete file component inventory'
    $missing = Resolve-MsiInstallEvidence $publicComponents $publicFiles @('eXpress.exe') '' { $null }
    Assert-Equal $missing.Issue ExecutableMsiKeyPathMissingOrAmbiguous 'A plausible executable cannot replace MSI path proof'
    $wrong = Resolve-MsiInstallEvidence $publicComponents $publicFiles @('eXpress.exe') '' { "$publicRoot\unrelated.exe" }
    Assert-Equal $wrong.Issue ExecutableMsiKeyPathMissingOrAmbiguous 'Unexpected registered key filename rejected'
    $corporateEvidence = Resolve-MsiInstallEvidence (,@('Corp', $corporateId, 'CorpFile')) (,@('CorpFile', 'Corp', 'eXpress_Corporate.exe')) @('eXpress_Corporate.exe') '' {
        "$corporateRoot\eXpress_Corporate.exe"
    }
    Assert-Equal $corporateEvidence.Path "$corporateRoot\eXpress_Corporate.exe" 'Corporate executable resolved from its own component'

    $candidate = New-ItemFixture Public '3.67.45.56050'
    $protected = New-ItemFixture Corporate '3.78.62.63106'
    $candidate.Root = $publicRoot
    $protected.Root = $corporateRoot
    $protected.Id = 'Machine|Corporate'
    $protected.Name = 'eXpress_Corporate'
    $candidate | Add-Member -NotePropertyMembers @{
        ResourceEvidence = 'MsiFileComponents'; ComponentIds = $publicEvidence.Components
        ResourcePaths = $publicEvidence.Paths
    }
    $protected | Add-Member -NotePropertyMembers @{
        ResourceEvidence = 'MsiFileComponents'; ComponentIds = $corporateEvidence.Components
        ResourcePaths = $corporateEvidence.Paths
    }
    $result = Invoke-ExpressDecision $candidate @($candidate,$protected) $minimum Machine '' $false {} $idle $noLaunch $verifyAbsent
    Assert-Equal $result.Plan Remove 'Reviewed ordinary MSI eligible beside a disjoint Corporate installation'
    Assert-Equal $result.ResourceCheck NoObservedOverlap 'Audit reports checked distinct MSI resources'
    Assert-Equal (Get-ExpressPlan $protected $minimum Machine '').Plan Keep 'Corporate four-field build is preserved'
    $originalPaths = $candidate.ResourcePaths
    $candidate.ResourcePaths = @($originalPaths) + @("$corporateRoot\plugin.dll")
    Assert-Equal (Test-ExpressOverlap $candidate @($candidate,$protected)) $true 'File below Corporate root blocks ordinary removal'
    $candidate.ResourcePaths = $originalPaths
    $protected.ComponentIds = @($publicId)
    Assert-Equal (Test-ExpressOverlap $candidate @($candidate,$protected)) $true 'Shared GUID blocks removal despite distinct folders'
    $result = Invoke-ExpressDecision $candidate @($candidate,$protected) $minimum Machine '' $false {} $idle $noLaunch $verifyAbsent
    Assert-Equal $result.Reason "SharedMsiComponent:$publicId" 'Pilot audit reports the blocked shared GUID'
    $pilotId = '{4171FB60-FDC5-46CF-A4D8-4AE9CADB4BE9}'
    $candidate.ComponentIds = @($pilotId)
    $protected.ComponentIds = @($pilotId)
    $candidate | Add-Member -NotePropertyName PilotPeerId -NotePropertyValue $protected.Id
    Assert-Equal (Test-ExpressOverlap $candidate @($candidate,$protected)) $false 'Verified pilot permits only the known shared GUID and peer'
    $candidate.ResourcePaths = @($candidate.ResourcePaths) + @($protected.ResourcePaths[0])
    Assert-Equal (Get-ExpressOverlapReason $candidate @($candidate,$protected)) SharedMsiResourcePath 'Real file overlap is distinguished from GUID coincidence'
    Assert-Equal (Test-ExpressOverlap $candidate @($candidate,$protected)) $true 'Pilot never bypasses overlapping paths'
    $candidate.ResourcePaths = $originalPaths
    $protected.ComponentIds += $publicId
    $candidate.ComponentIds += $publicId
    Assert-Equal (Test-ExpressOverlap $candidate @($candidate,$protected)) $true 'Pilot does not permit another shared GUID'
    $candidate.ComponentIds = @($pilotId)
    $protected.ComponentIds = @($pilotId)
    $trial = Invoke-ExpressDecision $candidate @($candidate,$protected) $minimum Machine '' $true {
        @{ Items = @($candidate,$protected); Blocked = $false }
    } $idle $goodLaunch $verifyAbsent { 'CorporateMismatch:ConfigurationMatches' }
    Assert-Equal $trial.Action Error 'Corporate changes stop subsequent operations'
    Assert-Equal $trial.Reason CorporateVerificationFailed 'Corporate mismatch reported after launch'
    $protected.ComponentIds = $corporateEvidence.Components
    $protected.ResourceEvidence = 'Unavailable'
    Assert-Equal (Test-ExpressOverlap $candidate @($candidate,$protected)) $true 'Unregistered or unresolved Corporate blocks removal'
    $protected.ResourceEvidence = 'MsiFileComponents'

}
$target = [pscustomobject]@{
    ProcessId = 101; SessionId = 2; Path = 'C:\Apps\eXpress\eXpress.exe'; StartTicks = 1; BlockReason = ''
}
$events = [Collections.Generic.List[object]]::new()
$recordProcess = { param($event) $events.Add($event) }
$gracefulNoWindow = { param($entry, $method) 'NoReachableMainWindow' }
$outcome = Close-ExpressProcessSet @($target) { $target } $gracefulNoWindow $recordProcess $false 0
Assert-Equal $outcome ExpressGracefulCloseTimedOut 'A tray process is Busy without approval to force'
Assert-Equal @($events | Where-Object Method -eq 'Force').Count 0 'Graceful only never attempts to force'
$events.Clear()
$script:forceTestLive = $true
$outcome = Close-ExpressProcessSet @($target) { if ($script:forceTestLive) { $target } } {
    param($entry, $method)
    if ($method -eq 'Force') { $script:forceTestLive = $false; 'TerminationRequested' }
    else { 'NoReachableMainWindow' }
} $recordProcess $true 0
Assert-Equal $outcome $null 'Tray process exits after explicit force permission'
Assert-Equal ($events.Method -join ',') 'Graceful,Force,Force' 'Process report records the graceful attempt before force'

$events.Clear()
$changed = [pscustomobject]@{
    ProcessId = $target.ProcessId; SessionId = 2; Path = $target.Path; StartTicks = 2; BlockReason = ''
}
$outcome = Close-ExpressProcessSet @($target) { $changed } $gracefulNoWindow $recordProcess $true 0
Assert-Equal $outcome ExpressProcessRestarted 'Restarted process with a recycled PID blocks removal'
Assert-Equal @($events | Where-Object Method -eq 'Force').Count 0 'A restarted process is never forced'
$events.Clear()
$unconfirmed = [pscustomobject]@{ ProcessId = 9; SessionId = 2; BlockReason = 'ExpressProcessPathUnconfirmed' }
$outcome = Close-ExpressProcessSet @($target,$unconfirmed) {} { throw 'Unexpected action' } $recordProcess $true 0
Assert-Equal $outcome ExpressProcessPathUnconfirmed 'Unconfirmed process blocks before any closure'
$outcome = Close-ExpressProcessSet @($target) {} { 'CloseFailed:UnauthorizedAccessException' } $recordProcess $true 0
Assert-Equal $outcome 'ExpressGracefulClose:CloseFailed:UnauthorizedAccessException' 'Graceful closure error blocks removal even with force'

foreach ($versioned in @((New-ItemFixture Public '3.50'), (New-ItemFixture Corporate '3.75.99'))) {
    $script:processTrace = [Collections.Generic.List[string]]::new()
    $refreshTarget = { $script:processTrace.Add('Refresh'); @{ Items = @($versioned) } }
    $closeTarget = {
        param($item, $fresh, $record)
        $script:processTrace.Add('Close')
        & $record (New-ExpressProcessEvent $target 'Graceful' 'Exited')
    }
    $launchTarget = { $script:processTrace.Add('Launch'); @{ Code = 1603 } }
    $r = Invoke-ExpressDecision $versioned @($versioned) $minimum Machine '' $true $refreshTarget $idle $launchTarget $verifyAbsent $null $closeTarget
    Assert-Equal ($script:processTrace -join ',') 'Refresh,Close,Refresh,Launch' "Verified closure before uninstall for $($versioned.Edition)"
    Assert-Equal $r.ProcessEvents[0].Outcome Exited 'Process report survives failed uninstall'
}
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $false { throw 'Unexpected refresh' } $idle $noLaunch $verifyAbsent $null { throw 'Unexpected close' }
Assert-Equal $r.ProcessEvents.Count 0 'Audit never runs closure callback'
$r = Invoke-ExpressDecision $updated @($updated) $minimum Machine '' $true { throw 'Unexpected refresh' } $idle $noLaunch $verifyAbsent $null { throw 'Unexpected close' }
Assert-Equal $r.Plan Keep 'Protected Corporate does not run closure callback'
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true { @{ Items = @($item,$updated) } } $idle $noLaunch $verifyAbsent $null { throw 'Unexpected close' }
Assert-Equal $r.Action Skipped 'New shared resource blocks closure before uninstall'
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true $refreshSame { 'ExpressProcessReappeared' } $noLaunch $verifyAbsent $null {}
Assert-Equal $r.Reason ExpressProcessReappeared 'Final process recheck blocks launch'
$r = Invoke-ExpressDecision $item @($item) $minimum Machine '' $true $refreshSame $idle $noLaunch $verifyAbsent $null { 'ExpressForceCloseTimedOut' }
Assert-Equal $r.Reason ExpressForceCloseTimedOut 'Failed force blocks uninstall'

$inventoryTokens = $null
$inventoryErrors = $null
$inventoryAst = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'Inventory.ps1'), [ref]$inventoryTokens, [ref]$inventoryErrors)
$homeAssignments = $inventoryAst.FindAll({
    param($node)
    $node -is [Management.Automation.Language.AssignmentStatementAst] -and
        $node.Left -is [Management.Automation.Language.VariableExpressionAst] -and
        $node.Left.VariablePath.UserPath -eq 'HOME'
}, $true)
Assert-Equal $homeAssignments.Count 0 'Inventory does not assign to the read-only HOME variable'

foreach ($file in Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.ps1') {
    $tokens = $null
    $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$tokens, [ref]$errors)
    Assert-Equal $errors.Count 0 "Parse $($file.Name)"
}
Write-Output "TOTAL $passed passed."
