function Convert-ExpressVersion([string]$Value) {
    if ($Value -notmatch '\A[0-9]+(?:\.[0-9]+){1,3}\z') { return }
    $parts = @($Value.Split('.'))
    while ($parts.Count -lt 4) { $parts += '0' }
    $version = $null
    if ([version]::TryParse(($parts -join '.'), [ref]$version)) { $version }
}

function Get-ExpressPlan($Item, [version]$Minimum, [string]$Context, [string]$Sid) {
    if ($Item.Issue) { return @{ Plan = 'Skip'; Reason = $Item.Issue } }
    $version = Convert-ExpressVersion $Item.Version
    if (!$version -or $Item.Edition -notin 'Public', 'Corporate') {
        return @{ Plan = 'Skip'; Reason = 'UnknownVersionOrEdition' }
    }
    if ($Item.Edition -eq 'Corporate' -and $version -ge $Minimum) {
        return @{ Plan = 'Keep'; Reason = 'CorporateAtOrAboveMinimum' }
    }
    if ($Item.Type -eq 'EXE' -and ($Context -ne 'User' -or $Sid -ne $Item.Owner)) {
        return @{ Plan = 'Skip'; Reason = 'RequiresProfileOwner' }
    }
    if ($Item.Type -eq 'MSI' -and $Context -ne 'Machine') {
        return @{ Plan = 'Skip'; Reason = 'RequiresMachineContext' }
    }
    return @{ Plan = 'Remove'; Reason = 'PublicOrCorporateBelowMinimum' }
}

function Get-ExpressTargetConflict($Item, $Items) {
    foreach ($other in $Items) {
        if ($other.Id -eq $Item.Id) { continue }
        if ($Item.Code -and $Item.Code -eq $other.Code) { return 'AmbiguousMsiProductRegistration' }
        if ($Item.Exe -and $Item.Exe -eq $other.Exe) { return 'AmbiguousTargetExecutable' }
        # The documented EXE uninstaller clears the owner's AppData cache.
        if ($Item.Type -eq 'EXE' -and $other.PSObject.Properties['Issue'] -and
            $other.Owner -in $Item.Owner, 'Machine') { return 'SharedUserCache' }
    }
}

function Get-ExpressSharedComponents($Item, $Items) {
    foreach ($other in $Items) {
        if ($other.Id -ne $Item.Id -and $other.Type -eq 'MSI') {
            $Item.ComponentIds | Where-Object { $_ -and $_ -in $other.ComponentIds }
        }
    }
}

function Get-ExpressRevalidatedItem($Original, $Fresh, [version]$Minimum, $Context, $Sid) {
    $matches = @($Fresh.Items | Where-Object Id -eq $Original.Id)
    if ($matches.Count -ne 1 -or $Fresh.Blocked) {
        return @{ Reason = 'RegistrationChangedOrInventoryIncomplete' }
    }
    $item = $matches[0]
    $plan = Get-ExpressPlan $item $Minimum $Context $Sid
    if ($plan.Plan -ne 'Remove' -or $item.Fingerprint -ne $Original.Fingerprint) {
        return @{ Reason = 'EvidenceChangedOrRemovalNoLongerAllowed'; Verification = $plan.Reason }
    }
    $items = @($Fresh.Items) + @($Fresh.OtherLocations | Where-Object { $_ })
    $conflict = Get-ExpressTargetConflict $item $items
    if ($conflict) { return @{ Reason = $conflict } }
    return @{ Item = $item }
}

function Invoke-ExpressDecision {
    param($Item, $Snapshot, [version]$Minimum, $Context, $Sid, [bool]$Execute,
          [scriptblock]$Refresh, [scriptblock]$Running, [scriptblock]$Launch, [scriptblock]$Verify,
          [scriptblock]$CloseProcesses)
    $plan = Get-ExpressPlan $Item $Minimum $Context $Sid
    if ($plan.Plan -eq 'Remove') {
        $conflict = Get-ExpressTargetConflict $Item $Snapshot
        if ($conflict) { $plan = @{ Plan = 'Skip'; Reason = $conflict } }
    }
    $result = [ordered]@{
        Plan = $plan.Plan; Reason = $plan.Reason; Action = 'None'
        SharedMsiComponents = @(Get-ExpressSharedComponents $Item $Snapshot | Sort-Object -Unique) -join '|'
        ExitCode = ''; Verification = 'NotRun'; Reboot = 'No'; Error = ''
        ProcessEvents = [Collections.Generic.List[object]]::new()
    }
    if ($plan.Plan -eq 'Skip' -and $Item.Issue -and
        $Item.Issue -notin 'DiagnosticOnly','RequiresProfileOwner') {
        $result.Action = 'Error'
    }
    if (!$Execute -or $plan.Plan -ne 'Remove') { return $result }

    try {
        $record = { param($event) $result.ProcessEvents.Add($event) }
        $fresh = & $Refresh
        $checked = Get-ExpressRevalidatedItem $Item $fresh $Minimum $Context $Sid
        if (!$checked.Reason -and $CloseProcesses) {
            $closeReason = & $CloseProcesses $checked.Item $fresh $record
            if ($closeReason) {
                $result.Action = 'Busy'
                $result.Reason = $closeReason
                return $result
            }
            $fresh = & $Refresh
            $checked = Get-ExpressRevalidatedItem $Item $fresh $Minimum $Context $Sid
        }
        if ($checked.Reason) {
            $result.Action = 'Skipped'
            $result.Reason = $checked.Reason
            if ($checked.Verification) { $result.Verification = $checked.Verification }
            return $result
        }
        $current = $checked.Item
        $runningReason = & $Running $current $fresh $record ([bool]$CloseProcesses)
        if ($runningReason) {
            $result.Action = 'Busy'
            $result.Reason = if ($runningReason -is [string]) { $runningReason } else { 'ExpressProcessRunning' }
            return $result
        }
        $run = & $Launch $current
        if ($run.Timeout) {
            $result.Action = 'Indeterminate'
            $result.Reason = 'UninstallerTimeout'
            return $result
        }
        $result.ExitCode = $run.Code
        if ($current.Type -eq 'MSI' -and $run.Code -eq 1618) {
            $result.Action = 'Busy'
            $result.Reason = 'WindowsInstallerBusy'
            return $result
        }
        if ($current.Type -eq 'MSI' -and $run.Code -in 3010, 1641) {
            $result.Reboot = 'Required'
            if ($run.Code -eq 1641) { $result.Reboot = 'InitiatedByInstaller' }
        } elseif ($run.Code -ne 0) {
            $result.Action = 'Error'
            $result.Reason = 'UninstallerFailed'
            return $result
        }
        $result.Action = 'Indeterminate'
        $verification = & $Verify $current
        $result.Verification = $verification
        if ($result.Reboot -ne 'No') {
            $result.Action = 'Reboot'
            $result.Reason = 'InstallerReportedReboot'
        } elseif ($verification -eq 'Absent') {
            $result.Action = 'Removed'
        } else {
            $result.Reason = 'RemovalNotVerified'
        }
    } catch {
        if ($result.Action -ne 'Indeterminate') { $result.Action = 'Error' }
        $result.Error = $_.Exception.GetType().Name
        $result.Reason = 'OperationFailed'
    }
    return $result
}

function Get-ExpressExitCode($Rows) {
    if (@($Rows | Where-Object Action -in 'Error','Indeterminate').Count) { return 3 }
    if (@($Rows | Where-Object { $_.Plan -eq 'Skip' -or $_.Action -in 'Skipped','Busy','Reboot' }).Count) {
        return 2
    }
    return 0
}
