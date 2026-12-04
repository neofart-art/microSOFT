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
        if ($Item.Type -eq 'MSI' -and $corporatePeer) {
            if (!$Item.CoexistenceReviewed -or $Item.ResourceEvidence -ne 'MsiFileComponents' -or
                $other.ResourceEvidence -ne 'MsiFileComponents' -or !$other.Root) { return $true }
            foreach ($id in $Item.ComponentIds) {
                if ($id -in $other.ComponentIds) { return $true }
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
    $shared = foreach ($other in $Items) {
        if ($other.Id -ne $Item.Id -and $other.Type -eq 'MSI') {
            $Item.ComponentIds | Where-Object { $_ -and $_ -in $other.ComponentIds }
        }
    }
    $ids = @($shared | Sort-Object -Unique)
    if ($ids.Count) { return ('SharedMsiComponent:' + ($ids -join '|')) }
    return 'SharedOrUnresolvedLocation'
}

function Invoke-ExpressDecision {
    param($Item, $Snapshot, [version]$Minimum, $Context, $Sid, [bool]$Execute,
          [scriptblock]$Refresh, [scriptblock]$Running, [scriptblock]$Launch, [scriptblock]$Verify)
    $plan = Get-ExpressPlan $Item $Minimum $Context $Sid
    $resourceCheck = 'NotApplicable'
    if ($plan.Plan -eq 'Remove') { $resourceCheck = 'NoObservedOverlap' }
    if ($plan.Plan -eq 'Remove' -and (Test-ExpressOverlap $Item $Snapshot)) {
        $resourceCheck = 'SharedOrUnresolved'
        $plan = @{ Plan = 'Skip'; Reason = Get-ExpressOverlapReason $Item $Snapshot }
    }
    $result = [ordered]@{
        Plan = $plan.Plan; Reason = $plan.Reason; Action = 'None'; ResourceCheck = $resourceCheck
        ExitCode = ''; Verification = 'NotRun'; Reboot = 'No'; Error = ''
    }
    if (!$Execute -or $plan.Plan -ne 'Remove') { return $result }

    try {
        $fresh = & $Refresh
        $matches = @($fresh.Items | Where-Object Id -eq $Item.Id)
        if ($matches.Count -ne 1 -or $fresh.Blocked) {
            $result.Action = 'Skipped'
            $result.Reason = 'RegistrationChangedOrInventoryIncomplete'
            return $result
        }
        $current = $matches[0]
        $currentPlan = Get-ExpressPlan $current $Minimum $Context $Sid
        if ($currentPlan.Plan -eq 'Remove' -and
            (Test-ExpressOverlap $current (@($fresh.Items) + @($fresh.OtherLocations | Where-Object { $_ })))) {
            $result.Action = 'Skipped'
            $result.Reason = Get-ExpressOverlapReason $current (@($fresh.Items) + @($fresh.OtherLocations | Where-Object { $_ }))
            $result.ResourceCheck = 'SharedOrUnresolved'
            return $result
        }
        if ($currentPlan.Plan -ne 'Remove' -or $current.Fingerprint -ne $Item.Fingerprint) {
            $result.Action = 'Skipped'
            $result.Reason = 'EvidenceChangedOrRemovalNoLongerAllowed'
            $result.Verification = $currentPlan.Reason
            return $result
        }
        if (& $Running) {
            $result.Action = 'Skipped'
            $result.Reason = 'ExpressProcessRunning'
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
        $result.Verification = & $Verify $current
        if ($result.Reboot -ne 'No') {
            $result.Action = 'Reboot'
            $result.Reason = 'InstallerReportedReboot'
        } elseif ($result.Verification -eq 'Absent') {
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
