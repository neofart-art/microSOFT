. (Join-Path $PSScriptRoot 'MsiEvidence.ps1')

function Get-SafeLocalPath([string]$Path) {
    if ($Path -notmatch '\A[A-Za-z]:\\[^:*?"<>|\x00-\x1f]+\z') { return }
    if ($Path -match '[. ](?:\\|$)' -or $Path.Contains('/')) { return }
    try { [IO.Path]::GetFullPath($Path).TrimEnd('\') } catch { return }
}

function Test-BelowPath([string]$Child, [string]$Parent) {
    return $Child -and $Parent -and
        $Child.StartsWith($Parent.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Test-PlainPath([string]$Path, [bool]$Directory) {
    $entry = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($entry.PSIsContainer -ne $Directory) { return $false }
    while ($entry) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
        if ($entry -is [IO.FileInfo]) { $entry = $entry.Directory } else { $entry = $entry.Parent }
    }
    return $true
}

function Get-RegisteredExecutable([string]$Command) {
    # Recognize a single .exe, with an optional documented /S. Never execute this value.
    if ($Command -match '\A\s*(?:"([^"]+\.exe)"|([^"]+?\.exe))(?:\s+/S)?\s*\z') {
        return Get-SafeLocalPath ($Matches[1] + $Matches[2])
    }
}

function Get-MsiProperty($Installer, [string]$Member, [string]$Code, [string]$Property) {
    $arguments = @($Code)
    if ($Property) { $arguments += $Property }
    $Installer.GetType().InvokeMember($Member, 'GetProperty', $null, $Installer, $arguments)
}

function Read-ExpressUninstall($Base, [string]$Prefix, [string]$Owner, [string]$View,
                               [string]$ProfilePath) {
    $key = $Base.OpenSubKey($Prefix + 'Software\Microsoft\Windows\CurrentVersion\Uninstall')
    if (!$key) { return }
    try {
        foreach ($name in $key.GetSubKeyNames()) {
            $entry = $key.OpenSubKey($name)
            if (!$entry) { continue }
            try {
                $values = @{}
                foreach ($property in 'DisplayName','DisplayVersion','Publisher','InstallLocation','DisplayIcon',
                    'WindowsInstaller','UninstallString','QuietUninstallString') {
                    $values[$property] = $entry.GetValue($property, $null, 'DoNotExpandEnvironmentNames')
                }
                $root = Get-SafeLocalPath $values.InstallLocation
                $exe = Get-RegisteredExecutable $values.UninstallString
                if (!$root -and $exe -and $values.WindowsInstaller -ne 1) {
                    $root = [IO.Path]::GetDirectoryName($exe)
                }
                if (!$root -and $values.DisplayIcon -match '\A\s*"?([^"]*\\eXpress(?:_Corporate)?\.exe)"?(?:,-?[0-9]+)?\s*\z') {
                    $icon = Get-SafeLocalPath $Matches[1]
                    if ($icon) { $root = [IO.Path]::GetDirectoryName($icon) }
                }
                $code = ''
                if ($values.WindowsInstaller -eq 1 -and $name -match '\A\{[0-9A-Fa-f-]{36}\}\z') {
                    $guid = [guid]::Empty
                    if ([guid]::TryParseExact($name, 'B', [ref]$guid)) { $code = $guid.ToString('B').ToUpperInvariant() }
                }
                [pscustomobject]@{
                    Id = "$Owner|$View|$name"; Owner = $Owner; View = $View; Key = $name
                    Name = ([string]$values.DisplayName).Trim(); Version = ([string]$values.DisplayVersion).Trim()
                    Publisher = ([string]$values.Publisher).Trim(); Root = $root; ProfilePath = $ProfilePath
                    RawRoot = [string]$values.InstallLocation; Code = $code; IsMsi = $values.WindowsInstaller -eq 1
                    Uninstaller = $exe; QuietRaw = [string]$values.QuietUninstallString
                }
            } finally { $entry.Dispose() }
        }
    } finally { $key.Dispose() }
}

function Test-CorporateLabel([string]$Name) {
    return $Name -match '\AeXpress(?:_Corporate|\s+Corporate)(?:\s*\(.*\))?\z'
}

function Test-MsiFileVersion([string]$RegistrationVersion, [string]$BinaryVersion) {
    $registered = Convert-ExpressVersion $RegistrationVersion
    $binary = Convert-ExpressVersion $BinaryVersion
    if (!$registered -or !$binary) { return $false }
    if ($registered -eq $binary) { return $true }
    return $RegistrationVersion.Split('.').Count -eq 3 -and $registered.ToString(3) -eq $binary.ToString(3)
}

function Get-ExpressEvidence($Record, $Profiles, $Installer, [string]$Sid, [bool]$Diagnostic) {
    $item = [pscustomobject]@{
        Id = $Record.Id; Owner = $Record.Owner; View = $Record.View; Name = $Record.Name
        Version = $Record.Version; Publisher = $Record.Publisher; Root = $Record.Root
        Code = $Record.Code; Type = 'EXE'; Edition = ''; Issue = ''; Exe = ''; Uninstaller = ''
        AppHash = ''; UninstallerHash = ''; CacheHash = ''; FileProduct = ''; FileCompany = ''
        FileVersion = ''; FileProductVersion = ''; MsiName = ''; MsiVersion = ''; MsiPublisher = ''
        Fingerprint = ''; ProfilePath = $Record.ProfilePath; RegistryVersion = $Record.Version
        MsiComponent = ''; MsiPath = ''; MsiKeyPath = ''; ResourceEvidence = 'Unavailable'; MsiTransformsPresent = $false
        ComponentIds = @(); ResourcePaths = @(); CoexistenceReviewed = $false
    }
    if ($Record.IsMsi) { $item.Type = 'MSI' }
    try {
        $programFiles = @(Get-ExpressProgramFiles)
        if ($item.Type -eq 'MSI') {
            if ($item.Owner -ne 'Machine' -or !$item.Code) {
                $item.Issue = 'UnsupportedMsiScopeCodeOrPath'
                return $item
            }
            if (!$Installer -or (Get-MsiProperty $Installer 'ProductState' $item.Code) -ne 5 -or
                (Get-MsiProperty $Installer 'ProductInfo' $item.Code 'AssignmentType') -ne '1') {
                $item.Issue = 'MsiNotInstalledForMachine'
                return $item
            }
            $item.MsiName = Get-MsiProperty $Installer 'ProductInfo' $item.Code 'InstalledProductName'
            $item.MsiVersion = Get-MsiProperty $Installer 'ProductInfo' $item.Code 'VersionString'
            $item.MsiPublisher = Get-MsiProperty $Installer 'ProductInfo' $item.Code 'Publisher'
            $msiRoot = Get-MsiProperty $Installer 'ProductInfo' $item.Code 'InstallLocation'
            $cache = Get-SafeLocalPath (Get-MsiProperty $Installer 'ProductInfo' $item.Code 'LocalPackage')
            if (!$cache -or !(Test-BelowPath $cache (Join-Path $env:SystemRoot 'Installer')) -or
                [IO.Path]::GetExtension($cache) -ne '.msi' -or !(Test-PlainPath $cache $false)) {
                $item.Issue = 'InvalidWindowsInstallerCache'
                return $item
            }
            $item.CacheHash = (Get-FileHash -LiteralPath $cache -Algorithm SHA256).Hash
            $msi = Get-MsiInstallEvidence $Installer $item.Code $cache @('eXpress.exe','eXpress_Corporate.exe')
            $item.MsiPath = $msi.Path
            $item.MsiComponent = $msi.Component
            $item.MsiKeyPath = $msi.KeyPath
            $item.MsiTransformsPresent = $msi.TransformsPresent
            $item.ComponentIds = @($msi.Components | Where-Object { $_ })
            $item.ResourcePaths = @($msi.Paths | Where-Object { $_ })
            if ($msi.Issue) { $item.Issue = $msi.Issue; return $item }
            if (!$msi.Path) { $item.Issue = 'MissingMsiExecutableEvidence'; return $item }
            $resolvedRoot = [IO.Path]::GetDirectoryName($msi.Path)
            if (!@($programFiles | Where-Object { Test-BelowPath $resolvedRoot $_ }).Count) {
                $item.Issue = 'UnsupportedMsiScopeCodeOrPath'
                return $item
            }
            if (($Record.RawRoot -and (Get-SafeLocalPath $Record.RawRoot) -ne $resolvedRoot) -or
                ($Record.Root -and $Record.Root -ne $resolvedRoot) -or
                ($msiRoot -and (Get-SafeLocalPath $msiRoot) -ne $resolvedRoot) -or
                $item.MsiName -ne $item.Name -or $item.MsiPublisher -ne $item.Publisher) {
                $item.Issue = 'ConflictingMsiRegistration'
                return $item
            }
            $item.Root = $resolvedRoot
            $item.Exe = $msi.Path
            if ($msi.Complete) { $item.ResourceEvidence = 'MsiFileComponents' }
            if ($msi.TransformsPresent) { $item.Issue = 'UnverifiedMsiTransforms' }
        } else {
            if (!$item.Root -or ($Record.RawRoot -and !(Get-SafeLocalPath $Record.RawRoot))) {
                $item.Issue = 'MissingOrInvalidInstallLocation'
                return $item
            }
            if ($item.Owner -eq 'Machine' -or !$Record.ProfilePath -or
                $item.Root -ne (Join-Path $Record.ProfilePath 'AppData\Local\Programs\eXpress')) {
                $item.Issue = 'UnsupportedExeScopeOrPath'
                return $item
            }
            if ($item.Owner -ne $Sid) {
                $item.Issue = 'RequiresProfileOwner'
                return $item
            }
            $item.Uninstaller = Join-Path $item.Root 'Uninstall eXpress.exe'
            if ($item.Uninstaller -ne $Record.Uninstaller -or
                ($Record.QuietRaw -and $item.Uninstaller -ne (Get-RegisteredExecutable $Record.QuietRaw))) {
                $item.Issue = 'UnexpectedUninstallerRegistration'
                return $item
            }
        }
        if (!$item.Exe) { $item.Exe = Join-Path $item.Root 'eXpress.exe' }
        if (!(Test-PlainPath $item.Exe $false)) {
            $item.Issue = 'InvalidExecutablePath'
            return $item
        }
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($item.Exe)
        $item.FileProduct = $info.ProductName
        $item.FileCompany = $info.CompanyName
        $item.FileVersion = $info.FileVersion
        $item.FileProductVersion = $info.ProductVersion
        $registeredVersion = Convert-ExpressVersion $item.Version
        $fileVersion = Convert-ExpressVersion $item.FileProductVersion
        $numericFileVersion = Convert-ExpressVersion $item.FileVersion
        $versionsAgree = $registeredVersion -and $registeredVersion -eq $fileVersion
        if ($item.Type -eq 'MSI') {
            $versionsAgree = (!$item.RegistryVersion -or (Test-MsiFileVersion $item.RegistryVersion $item.FileProductVersion)) -and
                (Test-MsiFileVersion $item.MsiVersion $item.FileProductVersion)
            if ($versionsAgree) { $item.Version = $item.FileProductVersion }
        }
        if (!$versionsAgree -or !$fileVersion -or ($numericFileVersion -and $numericFileVersion -ne $fileVersion)) {
            $item.Issue = 'UnknownOrConflictingFileVersion'
        }
        $item.AppHash = (Get-FileHash -LiteralPath $item.Exe -Algorithm SHA256).Hash
        if ($item.Type -eq 'EXE') {
            if (!(Test-PlainPath $item.Uninstaller $false)) {
                $item.Issue = 'InvalidUninstallerPath'
                return $item
            }
            $item.UninstallerHash = (Get-FileHash -LiteralPath $item.Uninstaller -Algorithm SHA256).Hash
        }
        if ($Diagnostic -or $item.Issue) {
            if (!$item.Issue) { $item.Issue = 'DiagnosticOnly' }
            return $item
        }
        $matching = @($Profiles | Where-Object {
            $_.Type -eq $item.Type -and $_.DisplayName -eq $item.Name -and $_.Publisher -eq $item.Publisher -and
            $_.FileProduct -eq $item.FileProduct -and $_.FileCompany -eq $item.FileCompany -and
            (Convert-ExpressVersion $_.Version) -eq $fileVersion -and $_.AppSha256 -eq $item.AppHash -and
            (($item.Type -eq 'MSI' -and $_.ProductCode -eq $item.Code -and $_.CacheSha256 -eq $item.CacheHash) -or
             ($item.Type -eq 'EXE' -and $_.UninstallerSha256 -eq $item.UninstallerHash))
        })
        if ($matching.Count -ne 1) {
            $item.Issue = 'NoUniqueApprovedEvidenceProfile'
            return $item
        }
        $item.Edition = $matching[0].Edition
        if ($item.Edition -notin 'Public','Corporate' -or
            ((Test-CorporateLabel $item.Name) -and $item.Edition -ne 'Corporate') -or
            ((Test-CorporateLabel $item.FileProduct) -and $item.Edition -ne 'Corporate') -or
            ($item.Exe -like '*\eXpress_Corporate.exe' -and $item.Edition -ne 'Corporate')) {
            $item.Issue = 'ConflictingEdition'
            return $item
        }
        $item.CoexistenceReviewed = $matching[0].MsiCoexistenceReviewed -is [bool] -and $matching[0].MsiCoexistenceReviewed
        $item.Fingerprint = (@($item.Edition, $fileVersion, $item.Root, $item.Name, $item.Publisher,
            $item.Code, $item.AppHash, $item.CacheHash, $item.UninstallerHash, $item.MsiComponent,
            $item.ResourceEvidence, $item.CoexistenceReviewed) + @($item.ResourcePaths | Sort-Object) +
            @($item.ComponentIds | Sort-Object)) -join '|'
    } catch {
        $item.Issue = 'EvidenceUnavailable:' + $_.Exception.GetType().Name
    }
    return $item
}

function Test-ExpressCandidateName([string]$Name, $Profiles) {
    $names = @('eXpress', 'eXpress Corporate', 'eXpress_Corporate') + @($Profiles | ForEach-Object DisplayName)
    return $Name -and ($Name -in $names -or $Name -match '\AeXpress(?:(?:\s+|_)Corporate)?\s*\(')
}

function Get-ExpressProgramFiles {
    @($env:ProgramFiles, ${env:ProgramFiles(x86)}) | Where-Object { $_ } | Sort-Object -Unique
}

function Get-UnregisteredCorporateEvidence($Items) {
    foreach ($base in Get-ExpressProgramFiles) {
        $root = Join-Path $base 'eXpress_Corporate'
        $path = Join-Path $root 'eXpress_Corporate.exe'
        if (@($Items | Where-Object { $_.Exe -eq $path -or ($_.Root -eq $root -and (Test-CorporateLabel $_.Name)) }).Count) {
            continue
        }
        try {
            $file = Get-Item -LiteralPath $path -Force -ErrorAction Stop
            $issue = 'CorporateFileWithoutVerifiedRegistration'
            $info = $null
            if (Test-PlainPath $path $false) {
                $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($file.FullName)
            }
        } catch [System.Management.Automation.ItemNotFoundException] {
            continue
        } catch {
            $issue = 'CorporatePathUnavailable'
            $info = $null
        }
        [pscustomobject]@{
            Id = "Machine|FileOnly|$path"; Owner = 'Machine'; Type = 'FileOnly'; Name = 'eXpress_Corporate'
            Root = $root; Exe = $path; Issue = $issue; Version = $info.ProductVersion
            FileProductVersion = $info.ProductVersion; FileVersion = $info.FileVersion
            FileProduct = $info.ProductName; FileCompany = $info.CompanyName
            ResourceEvidence = 'Unavailable'
        }
    }
}

function Get-ExpressInventory($Profiles, $Installer, [string]$Sid, [string]$Context, [bool]$Diagnostic) {
    $records = [Collections.Generic.List[object]]::new()
    $coverage = [Collections.Generic.List[object]]::new()
    $homes = @{}
    $blocked = $false
    $views = @('Registry32')
    if ([Environment]::Is64BitOperatingSystem) { $views = @('Registry64','Registry32') }
    $hklm = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', $views[0])
    try {
        $list = $hklm.OpenSubKey('SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList')
        if (!$list) { throw 'ProfileList unavailable' }
        try {
            foreach ($owner in $list.GetSubKeyNames()) {
                if ($owner -match '\AS-1-(?:5-21|12-1)-[0-9-]+\z') {
                    $profileRegistryKey = $list.OpenSubKey($owner)
                    if (!$profileRegistryKey) { continue }
                    try { $homes[$owner] = Get-SafeLocalPath ($profileRegistryKey.GetValue('ProfileImagePath')) }
                    finally { $profileRegistryKey.Dispose() }
                }
            }
        } finally { $list.Dispose() }
    } finally { $hklm.Dispose() }
    if ($Context -eq 'User' -and !$homes.ContainsKey($Sid)) { $homes[$Sid] = Get-SafeLocalPath $env:USERPROFILE }

    foreach ($view in $views) {
        $machine = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', $view)
        $users = [Microsoft.Win32.RegistryKey]::OpenBaseKey('Users', $view)
        try {
            try {
                foreach ($record in (Read-ExpressUninstall $machine '' 'Machine' $view '')) { $records.Add($record) }
                $coverage.Add(@{ Owner = 'Machine'; View = $view; Status = 'Scanned'; Issue = '' })
            } catch {
                $blocked = $true
                $coverage.Add(@{ Owner = 'Machine'; View = $view; Status = 'Unavailable'; Issue = 'RegistryReadFailed' })
            }
            $owners = @($homes.Keys + @($users.GetSubKeyNames() | Where-Object {
                $_ -match '\AS-1-(?:5-21|12-1)-[0-9-]+\z'
            }) | Sort-Object -Unique)
            foreach ($owner in $owners) {
                $status = 'Scanned'
                $issue = ''
                try {
                    $hive = $users.OpenSubKey($owner)
                    if (!$hive) {
                        $status = 'Unavailable'
                        $issue = 'HiveNotLoadedOrAccessible'
                    } else {
                        try {
                            foreach ($record in (Read-ExpressUninstall $hive '' $owner $view $homes[$owner])) {
                                $records.Add($record)
                            }
                        } finally { $hive.Dispose() }
                    }
                } catch {
                    $status = 'Unavailable'
                    $issue = 'RegistryReadFailed'
                }
                if ($status -ne 'Scanned' -and $owner -eq $Sid) { $blocked = $true }
                $coverage.Add(@{ Owner = $owner; ProfilePath = $homes[$owner]; View = $view; Status = $status; Issue = $issue })
            }
        } finally { $machine.Dispose(); $users.Dispose() }
    }

    $items = [Collections.Generic.List[object]]::new()
    $otherLocations = [Collections.Generic.List[object]]::new()
    $seen = @{}
    foreach ($record in $records) {
        if (!(Test-ExpressCandidateName $record.Name $Profiles)) {
            if ($record.Root -or $record.Code) { $otherLocations.Add($record) }
            continue
        }
        # HKU\Software is shared across registry views for these keys.
        if ($record.Owner -ne 'Machine') {
            $userKey = $record.Owner + '|' + $record.Key
            if ($seen.ContainsKey($userKey)) { continue }
            $seen[$userKey] = $true
        }
        $items.Add((Get-ExpressEvidence $record $Profiles $Installer $Sid $Diagnostic))
    }
    foreach ($fileOnly in (Get-UnregisteredCorporateEvidence $items.ToArray())) { $items.Add($fileOnly) }
    [pscustomobject]@{ Items = $items.ToArray(); Coverage = $coverage.ToArray(); OtherLocations = $otherLocations.ToArray(); Blocked = $blocked }
}
