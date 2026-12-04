#requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Policy.ps1')
. (Join-Path $PSScriptRoot 'Inventory.ps1')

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
    Assert-Equal (Test-ExpressCandidateName $name @()) $false "Excluded $name"
}
Assert-Equal (Test-ExpressCandidateName 'eXpress Corporate' @()) $true 'Exact Corporate candidate'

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
foreach ($file in Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.ps1') {
    $tokens = $null
    $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$tokens, [ref]$errors)
    Assert-Equal $errors.Count 0 "Parse $($file.Name)"
}
Write-Output "TOTAL $passed passed."
