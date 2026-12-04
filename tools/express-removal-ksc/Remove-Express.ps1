#requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('Machine','User')] [string]$Context = 'Machine',
    [string]$MinCorporateVersion = '3.76.0',
    [string]$LogDirectory,
    [string]$PilotDirectory,
    [ValidateRange(1,3600)] [int]$TimeoutSeconds = 300,
    [switch]$CloseTargetProcesses,
    [switch]$ForceCloseTargetProcesses,
    [ValidateRange(1,300)] [int]$CloseTimeoutSeconds = 30,
    [switch]$Execute,
    [switch]$Diagnostic
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Policy.ps1')
. (Join-Path $PSScriptRoot 'Inventory.ps1')

. (Join-Path $PSScriptRoot 'PilotEvidence.ps1')

. (Join-Path $PSScriptRoot 'TargetProcesses.ps1')
. (Join-Path $PSScriptRoot 'OperationLock.ps1')

function Set-OperationMarker($Stream, [int]$State) {
    $Stream.Position = 0
    $Stream.WriteByte([byte]$State)
    $Stream.SetLength(1)
    $Stream.Flush($true)
}

function Write-RunRow($Row) {
    $csvValues = [ordered]@{}
    foreach ($property in $Row.PSObject.Properties) {
        $value = $property.Value
        if ($value -is [string] -and $value -match '\A(?:\s*[=+@-]|[\t\r\n])') {
            $value = "'" + $value
        }
        $csvValues[$property.Name] = $value
    }
    [pscustomobject]$csvValues | Export-Csv -LiteralPath $csv -Encoding UTF8 -NoTypeInformation -Append
    $text = '[{0}] {1} {2} {3} [{4}] {5} / {6} / {7} (code={8}, verify={9}, reboot={10}, error={11}, edition={12}, version={13}, path={14})' -f
        $Row.Time, $Row.Computer, $Row.Kind, $Row.Name, $Row.Owner, $Row.Plan, $Row.Action,
        $Row.Reason, $Row.UninstallerCode, $Row.Verification, $Row.Reboot, $Row.Error, $Row.Edition, $Row.Version, $Row.Path
    if ($Row.ProcessHandling) { $text += ' processes=' + $Row.ProcessHandling }
    Add-Content -LiteralPath $log -Value $text -Encoding UTF8
}

function New-RunRow($Kind, $Item, $Result) {
    [pscustomobject][ordered]@{
        Time = [DateTimeOffset]::Now.ToString('o'); Computer = $env:COMPUTERNAME
        Account = $identity.Name; Context = $Context; RunMode = $mode; Kind = $Kind
        Owner = $Item.Owner; ProfilePath = $Item.ProfilePath; RegistryView = $Item.View
        Registration = $Item.Id; Name = $Item.Name; Publisher = $Item.Publisher
        Edition = $Item.Edition; Version = $Item.Version; Type = $Item.Type; Path = $Item.Root
        MinCorporateVersion = $MinCorporateVersion
        Plan = $Result.Plan; Action = $Result.Action; Reason = $Result.Reason
        UninstallerCode = $Result.ExitCode; Verification = $Result.Verification
        Reboot = $Result.Reboot; Error = $Result.Error
        ProductCode = $Item.Code; AppSha256 = $Item.AppHash; CacheSha256 = $Item.CacheHash
        UninstallerSha256 = $Item.UninstallerHash; UninstallerPath = $Item.Uninstaller
        FileProduct = $Item.FileProduct; FileCompany = $Item.FileCompany; FileVersion = $Item.FileVersion
        FileProductVersion = $Item.FileProductVersion; MsiName = $Item.MsiName
        MsiVersion = $Item.MsiVersion; MsiPublisher = $Item.MsiPublisher; RegistryVersion = $Item.RegistryVersion
        MsiExecutablePath = $Item.MsiPath; MsiExecutableComponent = $Item.MsiComponent; MsiComponentKeyPath = $Item.MsiKeyPath
        MsiTransformsPresent = $Item.MsiTransformsPresent; ResourceEvidence = $Item.ResourceEvidence
        ResourceCheck = $Result.ResourceCheck; PilotEvidence = $Item.PilotIssue
        MsiComponentIds = $Item.ComponentIds -join '|'; MsiResourcePaths = $Item.ResourcePaths -join '|'
        ProcessCloseAttempted = [bool]@($Result.ProcessEvents | Where-Object { $_.Method -in 'Graceful','Force' }).Count
        ProcessHandling = if ($Result.ProcessEvents -and $Result.ProcessEvents.Count) {
            ConvertTo-Json -InputObject ($Result.ProcessEvents.ToArray()) -Compress -Depth 3
        }
    }
}

$operationLock = $null
$installer = $null
$identity = $null
$exitCode = 4
try {
    if ($ForceCloseTargetProcesses -and !$CloseTargetProcesses) {
        Write-Host 'ForceCloseTargetProcesses requires CloseTargetProcesses.'
        exit 4
    }
    if ($env:OS -ne 'Windows_NT' -or
        ([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess)) {
        throw 'Use native-bitness Windows PowerShell.'
    }
    $minimum = Convert-ExpressVersion $MinCorporateVersion
    if (!$minimum -or ($Execute -and $Diagnostic)) { throw 'Invalid version or incompatible modes.' }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $sid = $identity.User.Value
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    $admin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($Context -eq 'Machine' -and !$identity.IsSystem -and !$admin) { throw 'Machine mode requires SYSTEM or elevation.' }
    if ($Context -eq 'User' -and ($identity.IsSystem -or $admin -or
        [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0 -or $sid -match '\AS-1-5-(?:18|19|20)\z')) {
        throw 'User mode requires the unelevated interactive profile owner.'
    }

    $baseline = $null
    if ($PilotDirectory) {
        if ($Context -ne 'Machine' -or $Diagnostic -or $LogDirectory) {
            throw 'Pilot mode requires Machine context and its protected default log directory.'
        }
        $baseline = Read-PilotBaseline $PilotDirectory
        $LogDirectory = Join-Path $baseline.Directory 'Logs'
        # Keep MSI logs in the ACL-protected pilot root, independent of the Logs folder.
    }
    $common = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'ExpressRemoval'
    if (!$LogDirectory) {
        $base = if ($Context -eq 'Machine') { Join-Path $env:SystemRoot 'Logs\ExpressRemoval' } else {
            Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'ExpressRemoval'
        }
        $LogDirectory = Join-Path $base 'Logs'
    }
    $LogDirectory = Get-SafeLocalPath $LogDirectory
    if (!$LogDirectory) { throw 'Log directory must be an absolute local path.' }
    $parent = $LogDirectory
    while (!(Test-Path -LiteralPath $parent)) { $parent = Split-Path -Parent $parent }
    if (!(Test-PlainPath $parent $true)) { throw 'Reparse points in log paths are unsupported.' }
    $null = [IO.Directory]::CreateDirectory($LogDirectory)
    if (!(Test-PlainPath $LogDirectory $true)) { throw 'Invalid log directory.' }
    $stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ') + '-' + [guid]::NewGuid().ToString('N')
    $csv = Join-Path $LogDirectory ($stamp + '.csv')
    $log = Join-Path $LogDirectory ($stamp + '.log')
    $mode = if ($Execute) { 'Execute' } elseif ($Diagnostic) { 'Diagnostic' } else { 'Audit' }
    Set-Content -LiteralPath $log -Encoding UTF8 -Value "$mode $($env:COMPUTERNAME) $($identity.Name) $Context minimum=$MinCorporateVersion"
    Write-Host "CSV: $csv"
    Write-Host "Log: $log"

    try { $installer = New-Object -ComObject WindowsInstaller.Installer } catch {
        Write-RunRow (New-RunRow 'Run' @{} @{ Plan = 'Skip'; Reason = 'WindowsInstallerApiUnavailable' })
    }
    $refresh = {
        $inventory = Get-ExpressInventory $installer $sid $Context ([bool]$Diagnostic)
        if ($baseline) { Set-PilotSnapshotEvidence $inventory $installer $baseline $minimum }
        $inventory
    }
    $snapshot = & $refresh
    $rows = [Collections.Generic.List[object]]::new()
    foreach ($coverage in $snapshot.Coverage) {
        Write-RunRow (New-RunRow 'Coverage' $coverage @{ Action = $coverage.Status; Reason = $coverage.Issue })
    }

    $canExecute = [bool]$Execute -and !$snapshot.Blocked
    if ($canExecute -and @($snapshot.Items | Where-Object {
        (Get-ExpressPlan $_ $minimum $Context $sid).Plan -eq 'Remove'
    }).Count) {
        $lockPath = Join-Path $common 'operation.lock'
        try {
            if ($Context -eq 'Machine' -and !(Test-Path -LiteralPath $common)) {
                Initialize-ExpressOperationLock $common
            }
            Assert-ExpressLockDirectory $common
            if (!(Test-PlainPath $lockPath $false)) { throw 'Invalid lock file.' }
            $operationLock = [IO.File]::Open($lockPath, 'Open', 'ReadWrite', 'None')
            if ($operationLock.Length -ne 1 -or $operationLock.ReadByte() -ne 0) { throw 'Unresolved previous operation.' }
        } catch {
            $canExecute = $false
            $rows.Add((New-RunRow 'Run' @{} @{
                Plan = 'Skip'; Action = 'Skipped'; Reason = 'LockMissingInUseOrPreviousOperationUnresolved'
                Error = $_.Exception.GetType().Name
            }))
        }
    }

    $pilotProcessBlock = {
        param($item, $fresh, $record)
        if (!$item.PilotPeerId) { return }
        $peer = @($fresh.Items | Where-Object Id -eq $item.PilotPeerId)
        if ($peer.Count -ne 1) { return 'PilotCorporateProcessIdentityUnavailable' }
        $entries = @(Get-ExpressProcessSet $peer[0] $Context $sid)
        if ($entries.Count) {
            $null = Get-ExpressProcessBlock $entries $record 'PilotCorporateProcessMustBeClosed'
            return 'PilotCorporateProcessMustBeClosed'
        }
    }
    $running = {
        param($item, $fresh, $record, [bool]$AfterClose)
        $pilotReason = & $pilotProcessBlock $item $fresh $record
        if ($pilotReason) { return $pilotReason }
        $reason = if ($AfterClose) { 'ExpressProcessReappeared' } else { 'ExpressProcessRunning' }
        Get-ExpressProcessBlock @(Get-ExpressProcessSet $item $Context $sid) $record $reason
    }
    $closeProcesses = $null
    if ($Execute -and $CloseTargetProcesses) {
        $closeProcesses = {
            param($item, $fresh, $record)
            if (!$operationLock) { throw 'Exclusive operation lock unavailable.' }
            $pilotReason = & $pilotProcessBlock $item $fresh $record
            if ($pilotReason) { return $pilotReason }
            $scan = { Get-ExpressProcessSet $item $Context $sid }
            $act = {
                param($entry, $method)
                Invoke-VerifiedExpressProcessAction $item $entry $method $Context $sid
            }
            Close-ExpressProcessSet @(& $scan) $scan $act $record ([bool]$ForceCloseTargetProcesses) $CloseTimeoutSeconds
        }
    }
    $verifyProtected = {
        try {
            $currentState = Get-ExpressInventory $installer $sid 'Machine' $false
            $verified = Get-PilotVerification $currentState $baseline
            $mismatches = @('RegistrationMatches','ExecutableMatches','ConfigurationMatches','BackupMatches' |
                Where-Object { $null -ne $verified.$_ -and !$verified.$_ })
            if (!$mismatches.Count) { return 'CorporateUnchanged' }
            return ('CorporateMismatch:' + ($mismatches -join '|'))
        } catch { return ('CorporateVerificationUnavailable:' + $_.Exception.GetType().Name) }
    }
    $launch = {
        param($item)
        if (!$operationLock) { throw 'Exclusive operation lock unavailable.' }
        $path = $item.Uninstaller
        $arguments = '/S'
        if ($item.Type -eq 'MSI') {
            $path = Join-Path ([Environment]::SystemDirectory) 'msiexec.exe'
            $arguments = '/x ' + $item.Code + ' /qn /norestart MSIRESTARTMANAGERCONTROL=Disable'
            $privateLogRoot = if ($baseline) { $baseline.Directory } else {
                $pathForRun = Join-Path $common ('MsiLogs-' + $stamp)
                if (Test-Path -LiteralPath $pathForRun) { Assert-PrivatePilotDirectory $pathForRun }
                else { New-ExpressPrivateDirectory $pathForRun }
                $pathForRun
            }
            $msiLog = Join-Path $privateLogRoot ($stamp + '-' + $item.Code.Trim([char[]]'{}') + '-msi.log')
            $arguments += ' /L*v "' + $msiLog + '"'
            Add-Content -LiteralPath $log -Value ("Private MSI log: " + $msiLog) -Encoding UTF8
        }
        $start = [Diagnostics.ProcessStartInfo]::new($path, $arguments)
        $start.UseShellExecute = $false
        $start.WorkingDirectory = [IO.Path]::GetDirectoryName($path)
        Set-OperationMarker $operationLock 1
        $process = [Diagnostics.Process]::Start($start)
        try {
            if (!$process.WaitForExit($TimeoutSeconds * 1000)) { return @{ Timeout = $true } }
            return @{ Timeout = $false; Code = $process.ExitCode }
        } finally { $process.Dispose() }
    }
    $verify = {
        param($item)
        # Some EXE uninstallers delegate to a child and return before the files disappear.
        $deadline = [DateTime]::UtcNow.AddSeconds([Math]::Min(15, $TimeoutSeconds))
        do {
            $view = [Microsoft.Win32.RegistryView]$item.View
            $base = if ($item.Owner -eq 'Machine') { 'LocalMachine' } else { 'Users' }
            $prefix = if ($item.Owner -eq 'Machine') { '' } else { $item.Owner + '\' }
            $keyName = ($item.Id -split '\|', 3)[2]
            $hive = [Microsoft.Win32.RegistryKey]::OpenBaseKey($base, $view)
            try {
                if ($base -eq 'Users') {
                    $ownerHive = $hive.OpenSubKey($item.Owner)
                    if (!$ownerHive) { return 'OwnerHiveUnavailable' }
                    $ownerHive.Dispose()
                }
                $key = $hive.OpenSubKey($prefix + 'Software\Microsoft\Windows\CurrentVersion\Uninstall\' + $keyName)
                $registered = $null -ne $key
                if ($key) { $key.Dispose() }
            } finally { $hive.Dispose() }
            if ($item.Type -eq 'MSI') {
                $registered = $registered -or ((Get-MsiProperty $installer 'ProductState' $item.Code) -notin -1,2)
            }
            $filePresent = $false
            foreach ($file in @($item.Exe, $item.Uninstaller) | Where-Object { $_ }) {
                try { $null = Get-Item -LiteralPath $file -Force -ErrorAction Stop; $filePresent = $true }
                catch [System.Management.Automation.ItemNotFoundException] {}
            }
            if (!$registered -and !$filePresent) { return 'Absent' }
            if ([DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 500 }
        } while ([DateTime]::UtcNow -lt $deadline)
        return 'RegistrationOrExecutableStillPresent'
    }

    if (!$snapshot.Items.Count) {
        Write-RunRow (New-RunRow 'Run' @{} @{ Action = 'None'; Reason = 'NoCandidatesInScannedRegistry' })
    }
    foreach ($item in $snapshot.Items) {
        $result = Invoke-ExpressDecision $item ($snapshot.Items + $snapshot.OtherLocations) $minimum $Context $sid $canExecute $refresh $running $launch $verify $verifyProtected $closeProcesses
        if (!$canExecute -and $Execute -and $result.Plan -eq 'Remove') {
            $result.Action = 'Skipped'
            $result.Reason = 'ExecutionBlocked'
        }
        $row = New-RunRow 'Installation' $item $result
        Write-RunRow $row
        $rows.Add($row)
        Write-Host ("{0} {1} {2} {3} {4}" -f $item.Name, $item.Version, $row.Plan, $row.Action, $row.Reason)
        if ($item.PilotIssue) { Write-Host $item.PilotIssue }
        if ($row.Reason -eq 'CorporateVerificationFailed') {
            Write-Host 'Stop the rollout. Preserve the private baseline, backup and MSI log. See README recovery guidance.'
        }
        if ($operationLock -and $row.Action -in 'Removed','Busy') { Set-OperationMarker $operationLock 0 }
        if ($row.Action -in 'Error','Indeterminate','Reboot' -or $row.Reason -eq 'WindowsInstallerBusy') {
            $canExecute = $false
        }
    }
    foreach ($row in $rows | Where-Object Kind -eq 'Run') { Write-RunRow $row }
    $summary = 'Found={0} Keep={1} PlannedRemove={2} Removed={3} Skipped={4} Errors={5} Busy={6} Reboot={7}' -f
        $snapshot.Items.Count, @($rows | Where-Object Plan -eq 'Keep').Count,
        @($rows | Where-Object Plan -eq 'Remove').Count, @($rows | Where-Object Action -eq 'Removed').Count,
        @($rows | Where-Object { $_.Plan -eq 'Skip' -or $_.Action -eq 'Skipped' }).Count,
        @($rows | Where-Object Action -in 'Error','Indeterminate').Count,
        @($rows | Where-Object Action -eq 'Busy').Count, @($rows | Where-Object Action -eq 'Reboot').Count
    if (!@($rows | Where-Object Kind -eq 'Installation' | Where-Object Plan -ne 'Keep').Count) {
        Write-Host 'No eligible installations in the scanned scope.'
        Add-Content -LiteralPath $log -Value 'No eligible installations in the scanned scope.' -Encoding UTF8
    }
    Write-Host $summary
    Add-Content -LiteralPath $log -Value $summary -Encoding UTF8
    $exitCode = Get-ExpressExitCode $rows
    if ($exitCode -eq 0 -and (!$installer -or @($snapshot.Coverage | Where-Object Status -ne 'Scanned').Count)) { $exitCode = 2 }
} catch {
    $message = "Fatal error: $($_.Exception.GetType().Name)"
    Write-Host $message
    if ($log -and (Test-Path -LiteralPath $log)) {
        try {
            Write-RunRow (New-RunRow 'Run' @{} @{ Action = 'Error'; Reason = 'FatalError'; Error = $_.Exception.GetType().Name })
            } catch {}
    }
} finally {
    if ($operationLock) { $operationLock.Dispose() }
    if ($installer) { try { $null = [Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer) } catch {} }
    if ($identity) { $identity.Dispose() }
}
exit $exitCode
