. (Join-Path $PSScriptRoot 'SharedComponentEvidence.ps1')

function Get-PilotInstallation($Snapshot, [string]$Code, [string]$Edition) {
    $items = @($Snapshot.Items | Where-Object { (!$Code -or $_.Code -eq $Code) -and $_.Edition -eq $Edition -and $_.Owner -eq 'Machine' })
    if ($Snapshot.Blocked -or $items.Count -ne 1) { throw "Expected one machine MSI registration for $Edition." }
    $item = $items[0]
    $public = $Edition -eq 'Public'
    $expectedRoot = if ($public) { 'C:\Program Files\eXpress' } else { 'C:\Program Files\eXpress_Corporate' }
    $expectedExe = if ($public) { 'eXpress.exe' } else { 'eXpress_Corporate.exe' }
    $expectedProduct = if ($public) { 'eXpress' } else { 'eXpress_Corporate' }
    $expectedVersion = if ($public) { '3.67.45.56050' } else { '3.78.62.63106' }
    if ($item.Issue -or $item.Edition -ne $Edition -or $item.Type -ne 'MSI' -or
        $item.Root -ne $expectedRoot -or $item.Exe -ne (Join-Path $expectedRoot $expectedExe) -or
        $item.FileProduct -ne $expectedProduct -or $item.FileCompany -ne 'Unlimited Technology LLC' -or
        ($public -and $item.Publisher -ne 'Unlimited Technology LLC') -or !$item.Publisher -or $item.Version -ne $expectedVersion -or
        $item.AppHash -notmatch '\A[0-9A-Fa-f]{64}\z' -or $item.CacheHash -notmatch '\A[0-9A-Fa-f]{64}\z') {
        throw "$Edition evidence differs from the pilot inventory. Reason: $($item.Issue)"
    }
    $item
}

function Assert-PrivatePilotDirectory([string]$Path) {
    if (!(Test-PlainPath $Path $true)) { throw 'Invalid pilot directory.' }
    $acl = Get-Acl -LiteralPath $Path
    $identityType = [Security.Principal.SecurityIdentifier]
    $trusted = @('S-1-5-18','S-1-5-32-544')
    $rules = @($acl.GetAccessRules($true, $true, $identityType))
    if (!$acl.AreAccessRulesProtected -or $acl.GetOwner($identityType).Value -notin $trusted -or
        @($rules | Where-Object { $_.IdentityReference.Value -notin $trusted }).Count) {
        throw 'Pilot directory is not restricted to SYSTEM and Administrators.'
    }
}

function New-ExpressPrivateDirectory([string]$Path) {
    if (Test-Path -LiteralPath $Path) { throw 'Private directory already exists.' }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    foreach ($sid in 'S-1-5-18','S-1-5-32-544') {
        $account = [Security.Principal.SecurityIdentifier]::new($sid)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $account, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    $null = [IO.Directory]::CreateDirectory($Path, $acl)
    Assert-PrivatePilotDirectory $Path
}

function Get-PilotFileHash([string]$Path) {
    if (!(Test-PlainPath $Path $false)) { throw 'Invalid pilot evidence file path.' }
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Read-PilotBaseline([string]$Path) {
    $directory = Get-SafeLocalPath $Path
    $common = [Environment]::GetFolderPath('CommonApplicationData')
    if ($env:COMPUTERNAME -ne 'M-TRUSHKINNEW' -or !$directory -or
        (Split-Path -Parent $directory) -ne $common -or
        (Split-Path -Leaf $directory) -notmatch '\AExpressPilot-[a-f0-9]{32}\z') {
        throw 'Pilot directory is valid only on its original test PC.'
    }
    Assert-PrivatePilotDirectory $directory
    $baselinePath = Join-Path $directory 'Corporate-baseline.json'
    if (!(Test-PlainPath $baselinePath $false)) { throw 'Invalid baseline file.' }
    $baseline = Get-Content -LiteralPath $baselinePath -Raw -Encoding UTF8 | ConvertFrom-Json
    $machine = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Cryptography' -Name MachineGuid).MachineGuid
    if (!$machine -or $machine -ne $baseline.Machine) { throw 'Pilot baseline belongs to another PC.' }
    if (!$baseline.PublicProductCode) {
        # Existing pilot bundles recorded the same hashes in the protected local profile.
        $legacy = Join-Path $directory 'Profiles.json'
        if (Test-Path -LiteralPath $legacy -PathType Leaf) {
            if (!(Test-PlainPath $legacy $false)) { throw 'Invalid legacy pilot evidence file.' }
            $public = @((Get-Content -LiteralPath $legacy -Raw -Encoding UTF8 | ConvertFrom-Json).Profiles |
                Where-Object { $_.Edition -eq 'Public' -and $_.Type -eq 'MSI' -and $_.Version -eq '3.67.45.56050' })
            if ($public.Count -eq 1) {
                $baseline | Add-Member -NotePropertyMembers @{
                    PublicProductCode = $public[0].ProductCode; PublicExeSha256 = $public[0].AppSha256
                    PublicMsiSha256 = $public[0].CacheSha256
                } -Force
            }
        }
    }
    $baseline | Add-Member -NotePropertyName Directory -NotePropertyValue $directory
    $baseline
}

function Get-PilotVerification($Snapshot, $Baseline) {
    $registered = $false
    try {
        $corporate = Get-PilotInstallation $Snapshot $Baseline.ProductCode 'Corporate'
        $registered = $Baseline.Registration -eq $corporate.Id -and $Baseline.CacheSha256 -eq $corporate.CacheHash
    } catch { $registered = $false }

    # Verify both files even if Windows Installer no longer provides a valid registration.
    $root = 'C:\Program Files\eXpress_Corporate'
    $executable = [IO.Path]::Combine($root, 'eXpress_Corporate.exe')
    $config = [IO.Path]::Combine($root, 'AppConfig.ini')
    $backup = Join-Path $Baseline.Directory 'Corporate-AppConfig.ini'
    try { $exeMatches = $Baseline.ExeSha256 -eq (Get-PilotFileHash $executable) }
    catch { $exeMatches = $false }
    try { $configMatches = $Baseline.ConfigSha256 -eq (Get-PilotFileHash $config) }
    catch { $configMatches = $false }
    try { $backupMatches = $Baseline.ConfigSha256 -eq (Get-PilotFileHash $backup) }
    catch { $backupMatches = $false }
    [pscustomobject]@{
        RegistrationMatches = $registered
        ExecutableMatches = $exeMatches
        ConfigurationMatches = $configMatches
        BackupMatches = $backupMatches
        PublicStillRegistered = @($Snapshot.Items | Where-Object { $_.Edition -eq 'Public' -and $_.Type -eq 'MSI' }).Count -gt 0
    }
}

function Get-PilotComponentIssue($Report, [string]$Root) {
    if (@($Report.Errors | Where-Object { $_ }).Count) { return 'ComponentReport:ReadError' }
    if ($Report.TransformsPresent -ne $false) { return 'ComponentReport:TransformsUnconfirmed' }
    if ($Report.ApplicationFolderStatus -ne 'Corroborated' -or $Report.ApplicationFolder -ne $Root) {
        return "Directory:APPLICATIONFOLDER:$($Report.ApplicationFolderStatus):Expected:$Root"
    }
    if ($Report.Component.Name -ne 'AddLineTo_AppConfig.ini' -or $Report.Component.Attributes -ne 256 -or
        $Report.Component.KeyPath -or $Report.Component.Condition -or $Report.Component.Directory -cne 'APPLICATIONFOLDER') {
        return 'Component:AddLineTo_AppConfig.ini:UnexpectedDefinition'
    }
    if ($Report.RemoveIniFile.Status -ne 'TableAbsent') { return "RemoveIniFile:ExpectedAbsent:$($Report.RemoveIniFile.Status)" }
    $other = @($Report.OtherComponentTables | Where-Object { $_ })
    if ($other.Count) { return ('Component:UnsupportedResourceTables:' + ($other -join '|')) }

    if ($Report.CreateFolder.Status -notin 'Read','TableAbsent') {
        return "CreateFolder:RowsUnconfirmed:$($Report.CreateFolder.Status)"
    }
    foreach ($folder in $Report.CreateFolder.Rows) {
        if ($folder.Resolution -ne 'CorroboratedApplicationFolder' -or !$folder.TargetPath) {
            return "CreateFolder:$($folder.Directory):UnresolvedTarget"
        }
        if ($folder.Directory -cne 'APPLICATIONFOLDER' -or $folder.TargetPath -ne $Root) {
            return "CreateFolder:$($folder.Directory):OutsideOwnRoot:$($folder.TargetPath)"
        }
    }

    $expectedIni = Join-Path $Root 'AppConfig.ini'
    if ($Report.IniFile.Status -ne 'Read' -or $Report.IniTargets.Count -ne 1 -or $Report.IniTargets[0] -ne $expectedIni) {
        return "IniFile:AppConfig.ini:TargetUnconfirmed:$($Report.IniFile.Status)"
    }
    $keys = @('AutoLaunchCts','AutoUpdate','StartMinimized','Update','Vdi')
    $rows = @($Report.IniFile.Rows)
    if ($rows.Count -ne $keys.Count -or
        @($rows | Where-Object { $_.Key -notin $keys -or $_.Section -ne 'AppConfig' -or $_.Action -ne '0' -or
            $_.DirProperty -cne 'APPLICATIONFOLDER' }).Count -or
        @($rows.Key | Sort-Object -Unique).Count -ne $keys.Count) { return 'IniFile:AppConfig:UnexpectedRows' }
    if ('RemoveIniValues' -notin $Report.IniSequence.Action -or 'WriteIniValues' -notin $Report.IniSequence.Action) {
        return 'InstallExecuteSequence:IniActionsUnconfirmed'
    }
}

function Get-PilotResourceOverlap($PublicReport, $CorporateReport) {
    $left = $PublicReport.ApplicationFolder
    $right = $CorporateReport.ApplicationFolder
    if ($left -eq $right -or (Test-BelowPath $left $right) -or (Test-BelowPath $right $left)) {
        return "Directory:APPLICATIONFOLDER:OverlapsCorporate:$left|$right"
    }
    foreach ($folder in $PublicReport.CreateFolder.Rows) {
        $target = $folder.TargetPath
        if ($target -eq $right -or (Test-BelowPath $target $right) -or (Test-BelowPath $right $target)) {
            return "CreateFolder:$($folder.Directory):OverlapsCorporate:$target|$right"
        }
    }
    if ($PublicReport.IniTargets[0] -eq $CorporateReport.IniTargets[0]) {
        return "IniFile:AppConfig.ini:SharedTarget:$($PublicReport.IniTargets[0])"
    }
}

function Get-PilotFileId([string]$Path) {
    if (!(Test-PlainPath $Path $false)) { throw 'Pilot INI path is unavailable.' }
    $utility = Join-Path ([Environment]::SystemDirectory) 'fsutil.exe'
    $answer = & $utility file queryfileid $Path 2>$null
    if ($LASTEXITCODE -ne 0 -or ($answer -join ' ') -notmatch '0x[0-9a-fA-F]+\s*$') {
        throw 'PilotIniFileIdentityUnavailable'
    }
    return $Matches[0].Trim() -replace '\A0x0*', ''
}

function Set-PilotSnapshotEvidence($Snapshot, $Installer, $Baseline, [version]$Minimum) {
    # Pilot mode never selects any additional installation.
    foreach ($item in $Snapshot.Items) {
        if ((Get-ExpressPlan $item $Minimum 'Machine' '').Plan -eq 'Remove' -and $item.Edition -ne 'Public') {
            $item.Issue = 'OutsideSinglePcPilotScope'
        }
    }
    $candidates = @($Snapshot.Items | Where-Object Edition -eq 'Public')
    try {
        $public = Get-PilotInstallation $Snapshot $Baseline.PublicProductCode 'Public'
        $corporate = Get-PilotInstallation $Snapshot $Baseline.ProductCode 'Corporate'
        if ($candidates.Count -ne 1 -or (Get-ExpressPlan $corporate $Minimum 'Machine' '').Plan -ne 'Keep') {
            throw 'Pilot requires one Public candidate and a kept Corporate MSI.'
        }
        if ($public.Code -ne $Baseline.PublicProductCode -or $public.AppHash -ne $Baseline.PublicExeSha256 -or
            $public.CacheHash -ne $Baseline.PublicMsiSha256) { throw 'PilotPublicBaselineChangedOrLegacy' }
        $verification = Get-PilotVerification $Snapshot $Baseline
        $changed = @('RegistrationMatches','ExecutableMatches','ConfigurationMatches','BackupMatches' |
            Where-Object { $verification.$_ -eq $false })
        if ($changed.Count) { throw ('PilotCorporateBaselineChanged:' + ($changed -join '|')) }
        $guid = '{4171FB60-FDC5-46CF-A4D8-4AE9CADB4BE9}'
        $shared = @($public.ComponentIds | Where-Object { $_ -in $corporate.ComponentIds } | Sort-Object -Unique)
        if ($shared.Count -ne 1 -or $shared[0] -ne $guid) { throw 'PilotSharedComponentSetChanged' }
        $publicReport = Get-ComponentReport $Installer $public.Code $guid 'eXpress.exe'
        $corporateReport = Get-ComponentReport $Installer $corporate.Code $guid 'eXpress_Corporate.exe'
        $publicIssue = Get-PilotComponentIssue $publicReport $public.Root
        if ($publicIssue) { throw "Public:$publicIssue" }
        $corporateIssue = Get-PilotComponentIssue $corporateReport $corporate.Root
        if ($corporateIssue) { throw "Corporate:$corporateIssue" }
        $overlap = Get-PilotResourceOverlap $publicReport $corporateReport
        if ($overlap) { throw $overlap }
        try {
            $publicIniId = Get-PilotFileId $publicReport.IniTargets[0]
            $corporateIniId = Get-PilotFileId $corporateReport.IniTargets[0]
        } catch { throw 'IniFile:AppConfig.ini:PhysicalIdentityUnconfirmed' }
        if ($publicIniId -eq $corporateIniId) { throw 'IniFile:AppConfig.ini:SharedPhysicalIdentity' }
        $public.PilotPeerId = $corporate.Id
        $public.PilotIssue = 'VerifiedSinglePcIniTrial'
    } catch {
        foreach ($item in $candidates) {
            $item.PilotIssue = $_.Exception.Message
            if (!$item.Issue) { $item.Issue = 'PilotPreflightFailed' }
        }
    }
}
