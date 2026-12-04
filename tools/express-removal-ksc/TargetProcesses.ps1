function Get-ExpressProcessSet($Item, [string]$Context, [string]$Sid) {
    $targetName = [IO.Path]::GetFileNameWithoutExtension($Item.Exe)
    $resourceNames = @((@($Item.Uninstaller) + @($Item.ResourcePaths)) | Where-Object { $_ -like '*.exe' } |
        ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) })
    foreach ($process in Get-Process -ErrorAction Stop) {
        $name = $null
        $underRoot = $false
        $processId = $process.Id
        try {
            $name = $process.ProcessName
            $processId = $process.Id
            try { $path = Get-SafeLocalPath $process.Path } catch { $path = $null }
            $underRoot = Test-BelowPath $path $Item.Root
            $reason = $null
            $stamp = $null
            if (!$path -and ($name -eq $targetName -or $name -in $resourceNames)) {
                $reason = 'ExpressProcessPathUnconfirmed'
            } elseif ($underRoot -and $path -ne $Item.Exe) {
                $reason = 'ExpressInstallationHelperRunning'
            } elseif ($path -eq $Item.Exe -and $underRoot) {
                try { $stamp = $process.StartTime.ToUniversalTime().Ticks }
                catch { $reason = 'ExpressProcessIdentityUnavailable' }
                if (!$reason -and $Context -eq 'User' -and !(Test-ExpressProcessOwner $processId $Sid)) {
                    $reason = 'ExpressProcessOwnerUnconfirmed'
                }
            } else { continue }
            if ($process.HasExited) { continue }
            $session = $null
            try { $session = $process.SessionId } catch {}
            [pscustomobject]@{
                ProcessId = $processId; SessionId = $session; Path = $path; StartTicks = $stamp
                BlockReason = $reason
            }
        } catch {
            if ($name -eq $targetName -or $name -in $resourceNames -or $underRoot) {
                $existing = Get-Process -Id $processId -ErrorAction SilentlyContinue
                if ($existing) {
                    $existing.Dispose()
                    [pscustomobject]@{
                        ProcessId = $processId; SessionId = $null; Path = $null; StartTicks = $null
                        BlockReason = 'ExpressProcessIdentityUnavailable'
                    }
                }
            }
        } finally { $process.Dispose() }
    }
}

function Test-ExpressProcessOwner([int]$ProcessId, [string]$Sid) {
    try {
        $instance = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId = $ProcessId" -OperationTimeoutSec 5 -ErrorAction Stop
        if (!$instance) { return $false }
        $owner = Invoke-CimMethod -InputObject $instance -MethodName GetOwnerSid -OperationTimeoutSec 5 -ErrorAction Stop
        return $owner.ReturnValue -eq 0 -and $owner.Sid -eq $Sid
    } catch { return $false }
}

function Invoke-VerifiedExpressProcessAction($Target, $Entry, [string]$Method, [string]$Context, [string]$Sid) {
    $process = Get-Process -Id $Entry.ProcessId -ErrorAction SilentlyContinue
    if (!$process) { return 'AlreadyExited' }
    try {
        if ($process.HasExited) { return 'AlreadyExited' }
        # The Process instance holds a Windows handle until disposed. Kill uses that handle.
        $null = $process.Handle
        if ($process.HasExited) { return 'AlreadyExited' }
        $path = Get-SafeLocalPath $process.Path
        if ($path -ne $Target.Exe -or !(Test-BelowPath $path $Target.Root) -or
            $process.StartTime.ToUniversalTime().Ticks -ne $Entry.StartTicks -or
            ($Context -eq 'User' -and !(Test-ExpressProcessOwner $Entry.ProcessId $Sid))) {
            return 'IdentityChanged'
        }
        if ($Method -eq 'Graceful') {
            if ($process.CloseMainWindow()) { return 'CloseRequested' }
            return 'NoReachableMainWindow'
        }
        $process.Kill()
        return 'TerminationRequested'
    } catch {
        try { if ($process.HasExited) { return 'AlreadyExited' } } catch {}
        return 'CloseFailed:' + $_.Exception.GetType().Name
    } finally { $process.Dispose() }
}

function New-ExpressProcessEvent($Entry, [string]$Method, [string]$Outcome) {
    [pscustomobject]@{
        Pid = $Entry.ProcessId; Session = $Entry.SessionId; Path = $Entry.Path
        Method = $Method; Outcome = $Outcome
    }
}

function Get-ExpressProcessBlock($Entries, [scriptblock]$Record, [string]$Reason = 'ExpressProcessRunning') {
    $reasonFound = $null
    foreach ($entry in $Entries) {
        $outcome = if ($entry.BlockReason) { $entry.BlockReason } else { $Reason }
        & $Record (New-ExpressProcessEvent $entry 'None' $outcome)
        if (!$reasonFound -or $entry.BlockReason) { $reasonFound = $outcome }
    }
    $reasonFound
}

function Wait-ExpressProcessSet($Initial, [scriptblock]$Scan, [int]$Seconds, [scriptblock]$Record) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $entries = @(& $Scan)
        if (!$entries.Count) { return @{ Remaining = @() } }
        $blocked = @($entries | Where-Object BlockReason)
        if ($blocked.Count) { return @{ Reason = Get-ExpressProcessBlock $blocked $Record } }
        $new = @(foreach ($entry in $entries) {
            if (!@($Initial | Where-Object {
                $_.ProcessId -eq $entry.ProcessId -and $_.StartTicks -eq $entry.StartTicks -and $_.Path -eq $entry.Path
            }).Count) { $entry }
        })
        if ($new.Count) { return @{ Reason = Get-ExpressProcessBlock $new $Record 'ExpressProcessRestarted' } }
        if ($timer.Elapsed.TotalSeconds -ge $Seconds) { return @{ Remaining = $entries } }
        Start-Sleep -Milliseconds 200
    } while ($true)
}

function Close-ExpressProcessSet($Entries, [scriptblock]$Scan, [scriptblock]$Act, [scriptblock]$Record,
                                 [bool]$Force, [int]$TimeoutSeconds) {
    $blocked = @($Entries | Where-Object BlockReason)
    if ($blocked.Count) { return Get-ExpressProcessBlock $blocked $Record }
    if (!$Entries.Count) { return }

    foreach ($entry in $Entries) {
        $outcome = & $Act $entry 'Graceful'
        & $Record (New-ExpressProcessEvent $entry 'Graceful' $outcome)
        if ($outcome -like 'CloseFailed:*' -or $outcome -eq 'IdentityChanged') { return "ExpressGracefulClose:$outcome" }
    }
    $state = Wait-ExpressProcessSet $Entries $Scan $TimeoutSeconds $Record
    if ($state.Reason) { return $state.Reason }
    $remainingIds = @($state.Remaining | ForEach-Object ProcessId)
    foreach ($entry in $Entries) {
        if ($entry.ProcessId -notin $remainingIds) { & $Record (New-ExpressProcessEvent $entry 'Graceful' 'Exited') }
    }
    if (!$state.Remaining.Count) { return }
    if (!$Force) { return Get-ExpressProcessBlock $state.Remaining $Record 'ExpressGracefulCloseTimedOut' }

    $forceEntries = $state.Remaining
    foreach ($entry in $forceEntries) {
        $outcome = & $Act $entry 'Force'
        & $Record (New-ExpressProcessEvent $entry 'Force' $outcome)
        if ($outcome -like 'CloseFailed:*' -or $outcome -eq 'IdentityChanged') { return "ExpressForceClose:$outcome" }
    }
    $state = Wait-ExpressProcessSet $forceEntries $Scan 5 $Record
    if ($state.Reason) { return $state.Reason }
    if ($state.Remaining.Count) { return Get-ExpressProcessBlock $state.Remaining $Record 'ExpressForceCloseTimedOut' }
    foreach ($entry in $forceEntries) { & $Record (New-ExpressProcessEvent $entry 'Force' 'Exited') }
}
