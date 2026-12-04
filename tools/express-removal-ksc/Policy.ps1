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

function Test-ExpressOverlap($Item, $Items) {
    foreach ($other in $Items) {
        if ($other.Id -eq $Item.Id) { continue }
        if ($Item.Code -and $Item.Code -eq $other.Code) { return $true }
        # The vendor EXE uninstaller also removes the owner's AppData cache.
        if ($Item.Type -eq 'EXE' -and $other.PSObject.Properties['Issue'] -and
            $other.Owner -in $Item.Owner, 'Machine') { return $true }
        $corporatePeer = $other.Edition -eq 'Corporate' -or
            (Test-CorporateLabel $other.Name) -or (Test-CorporateLabel $other.FileProduct) -or
            $other.Exe -like '*\eXpress_Corporate.exe'
        if ($Item.Type -eq 'MSI' -and ($corporatePeer -or ($other.Type -eq 'MSI' -and $other.PSObject.Properties['Issue']))) {
            if ($Item.ResourceEvidence -ne 'MsiFileComponents' -or
                $other.ResourceEvidence -ne 'MsiFileComponents' -or !$other.Root) { return $true }
            foreach ($id in $Item.ComponentIds) {
                if ($id -in $other.ComponentIds -and
                    !($Item.PilotPeerId -eq $other.Id -and $id -eq '{4171FB60-FDC5-46CF-A4D8-4AE9CADB4BE9}')) { return $true }
            }
            foreach ($path in $Item.ResourcePaths) {
                if (!(Test-BelowPath $path $Item.Root) -or (Test-BelowPath $path $other.Root) -or
                    $path -in $other.ResourcePaths) { return $true }
            }
            foreach ($path in $other.ResourcePaths) {
                if (Test-BelowPath $path $Item.Root) { return $true }
            }
        }
        if (!$other.Root) {
            if ($other.Owner -eq $Item.Owner -and $other.Issue) { return $true }
            continue
        }
        $left = $Item.Root.TrimEnd('\') + '\'
        $right = $other.Root.TrimEnd('\') + '\'
        if ($left.StartsWith($right, [StringComparison]::OrdinalIgnoreCase) -or
            $right.StartsWith($left, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    }
    return $false
}

function Get-ExpressOverlapReason($Item, $Items) {
    foreach ($other in $Items) {
        if ($other.Id -ne $Item.Id -and @($Item.ResourcePaths | Where-Object { $_ -and $_ -in $other.ResourcePaths }).Count) {
            return 'SharedMsiResourcePath'
        }
    }
    $shared = foreach ($other in $Items) {
        if ($other.Id -ne $Item.Id -and $other.Type -eq 'MSI') {
            $Item.ComponentIds | Where-Object { $_ -and $_ -in $other.ComponentIds }
        }
    }
    $ids = @($shared | Sort-Object -Unique)
    if ($ids.Count) { return ('SharedMsiComponent:' + ($ids -join '|')) }
    return 'SharedOrUnresolvedLocation'
}

function Get-ExpressRevalidatedItem($Original, $Fresh, [version]$Minimum, $Context, $Sid) {
    $matches = @($Fresh.Items | Where-Object Id -eq $Original.Id)
    if ($matches.Count -ne 1 -or $Fresh.Blocked) {
        return @{ Reason = 'RegistrationChangedOrInventoryIncomplete' }
    }
    $item = $matches[0]
    $plan = Get-ExpressPlan $item $Minimum $Context $Sid
    if ($plan.Plan -ne 'Remove' -or $item.Fingerprint -ne $Original.Fingerprint -or
        $item.PilotPeerId -ne $Original.PilotPeerId) {
        return @{ Reason = 'EvidenceChangedOrRemovalNoLongerAllowed'; Verification = $plan.Reason }
    }
    $items = @($Fresh.Items) + @($Fresh.OtherLocations | Where-Object { $_ })
    if (Test-ExpressOverlap $item $items) {
        return @{ Reason = Get-ExpressOverlapReason $item $items; ResourceCheck = 'SharedOrUnresolved' }
    }
    return @{ Item = $item }
}

function Invoke-ExpressDecision {
    param($Item, $Snapshot, [version]$Minimum, $Context, $Sid, [bool]$Execute,
          [scriptblock]$Refresh, [scriptblock]$Running, [scriptblock]$Launch, [scriptblock]$Verify,
          [scriptblock]$VerifyProtected, [scriptblock]$CloseProcesses)
    $plan = Get-ExpressPlan $Item $Minimum $Context $Sid
    $resourceCheck = 'NotApplicable'
    if ($plan.Plan -eq 'Remove') {
        $resourceCheck = if ($Item.PilotPeerId) { 'PilotVerifiedDistinctIniTargets' } else { 'NoObservedOverlap' }
    }
    if ($plan.Plan -eq 'Remove' -and (Test-ExpressOverlap $Item $Snapshot)) {
        $resourceCheck = 'SharedOrUnresolved'
        $plan = @{ Plan = 'Skip'; Reason = Get-ExpressOverlapReason $Item $Snapshot }
    }
    $result = [ordered]@{
        Plan = $plan.Plan; Reason = $plan.Reason; Action = 'None'; ResourceCheck = $resourceCheck
        ExitCode = ''; Verification = 'NotRun'; Reboot = 'No'; Error = ''
        ProcessEvents = [Collections.Generic.List[object]]::new()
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
            if ($checked.ResourceCheck) { $result.ResourceCheck = $checked.ResourceCheck }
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
        if ($current.PilotPeerId -and $VerifyProtected) {
            $protected = & $VerifyProtected
            if ($protected -ne 'CorporateUnchanged') {
                $result.Action = 'Error'
                $result.Reason = 'CorporateVerificationFailed'
                $result.Verification = $protected
                return $result
            }
            $result.Verification = $protected
        }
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
        if ($result.Verification -eq 'CorporateUnchanged') { $result.Verification += '|' + $verification }
        else { $result.Verification = $verification }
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
