function Read-IniComponentRows($Database, [string]$Table, $Tables, [string]$Component) {
    if ($Table -notin $Tables) { return @{ Status = 'TableAbsent'; Rows = @() } }
    try {
        $query = 'SELECT `FileName`, `DirProperty`, `Section`, `Key`, `Action` FROM `{0}` WHERE `Component_` = ''{1}''' -f $Table, $Component
        $rows = foreach ($row in @(Read-MsiRows $Database $query 5)) {
            [pscustomobject]@{
                FileName = $row[0]; DirProperty = $row[1]; Section = $row[2]
                Key = $row[3]; Action = $row[4]
            }
        }
        @{ Status = 'Read'; Rows = @($rows | Where-Object { $_ }) }
    } catch {
        @{ Status = 'ReadError'; Rows = @(); Error = $_.Exception.Message }
    }
}

function Read-CreateFolderComponentRows($Database, $Tables, [string]$Component) {
    if ('CreateFolder' -notin $Tables) { return @{ Status = 'TableAbsent'; Rows = @() } }
    try {
        $query = 'SELECT `Directory_` FROM `CreateFolder` WHERE `Component_` = ''{0}''' -f $Component
        $rows = foreach ($row in @(Read-MsiRows $Database $query 1)) {
            [pscustomobject]@{ Directory = $row[0]; TargetPath = $null; Resolution = 'UnresolvedDirectoryProperty' }
        }
        @{ Status = 'Read'; Rows = @($rows | Where-Object { $_ }) }
    } catch {
        @{ Status = 'ReadError'; Rows = @(); Error = $_.Exception.GetType().Name }
    }
}

function Get-ComponentReport($Installer, [string]$Code, [string]$Guid, [string]$ExpectedExe) {
    $report = [ordered]@{
        ProductCode = $Code; ProductName = ''; ProductVersion = ''
        ComponentId = $Guid; ComponentPathStatus = 'NotChecked'; RegisteredComponentPath = $null
        Component = $null; IniFile = $null; RemoveIniFile = $null; CreateFolder = $null; IniSequence = @()
        ApplicationFolder = $null; ApplicationFolderStatus = 'Unresolved'
        ApplicationFolderFromComponent = $null; ApplicationFolderFromExecutable = $null
        ExecutablePath = $null; ExecutableMsiDirectory = $null
        TransformsPresent = $null; IniTargets = @(); OtherComponentTables = @(); Errors = @()
    }
    $db = $null
    try {
        if ((Get-MsiProperty $Installer 'ProductInfo' $Code 'AssignmentType') -ne '1' -or
            (Get-MsiProperty $Installer 'ProductState' $Code) -ne 5) { throw 'Expected an installed machine MSI.' }
        $report.ProductName = Get-MsiProperty $Installer 'ProductInfo' $Code 'InstalledProductName'
        $report.ProductVersion = Get-MsiProperty $Installer 'ProductInfo' $Code 'VersionString'
        try {
            $report.RegisteredComponentPath = Get-MsiProperty $Installer 'ComponentPath' $Code $Guid
            $report.ComponentPathStatus = if ($report.RegisteredComponentPath) { 'Returned' } else { 'Empty' }
        } catch {
            $report.ComponentPathStatus = 'ReadError'
            $report.Errors += 'ComponentPath: ' + $_.Exception.Message
        }
        $cache = Get-SafeLocalPath (Get-MsiProperty $Installer 'ProductInfo' $Code 'LocalPackage')
        if (!$cache -or !(Test-BelowPath $cache (Join-Path $env:SystemRoot 'Installer')) -or
            [IO.Path]::GetExtension($cache) -ne '.msi' -or !(Test-PlainPath $cache $false)) {
            throw 'Invalid cached MSI path.'
        }
        $db = Invoke-MsiMember $Installer 'OpenDatabase' 'InvokeMethod' @($cache, 0)
        $productRow = @(Read-MsiRows $db 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductCode''' 1)
        if ($productRow.Count -ne 1 -or $productRow[0][0] -ne $Code) { throw 'Cached MSI ProductCode mismatch.' }
        $tables = @((Read-MsiRows $db 'SELECT `Name` FROM `_Tables`' 1) | ForEach-Object { $_[0] })
        $report.TransformsPresent = [bool](Get-MsiProperty $Installer 'ProductInfo' $Code 'Transforms')
        $query = 'SELECT `Component`, `Directory_`, `Attributes`, `Condition`, `KeyPath` FROM `Component` WHERE `ComponentId` = ''{0}''' -f $Guid
        $records = @(Read-MsiRows $db $query 5)
        if ($records.Count -ne 1) { throw 'Expected one Component row for the supplied ComponentId.' }
        $record = $records[0]
        if ($record[0] -notmatch '\A[A-Za-z_][A-Za-z0-9_.]*\z') { throw 'Unexpected MSI component identifier.' }
        $report.Component = [ordered]@{
            Name = $record[0]; Directory = $record[1]; Attributes = [int]$record[2]
            Condition = $record[3]; KeyPath = $record[4]
        }
        $report.IniFile = Read-IniComponentRows $db 'IniFile' $tables $record[0]
        $report.RemoveIniFile = Read-IniComponentRows $db 'RemoveIniFile' $tables $record[0]
        $report.CreateFolder = Read-CreateFolderComponentRows $db $tables $record[0]
        $linked = 'SELECT `Table` FROM `_Columns` WHERE `Name` = ''Component_'''
        foreach ($tableRow in @(Read-MsiRows $db $linked 1)) {
            $name = $tableRow[0]
            if ($name -in 'IniFile','CreateFolder','FeatureComponents') { continue }
            if ($name -notmatch '\A[A-Za-z_][A-Za-z0-9_]*\z') { throw 'Unexpected MSI table name.' }
            $query = 'SELECT `Component_` FROM `{0}` WHERE `Component_` = ''{1}''' -f $name, $record[0]
            if (@(Read-MsiRows $db $query 1).Count) { $report.OtherComponentTables += $name }
        }
        if ('InstallExecuteSequence' -in $tables) {
            $report.IniSequence = @(foreach ($action in @(Read-MsiRows $db 'SELECT `Action`, `Condition`, `Sequence` FROM `InstallExecuteSequence`' 3)) {
                if ($action[0] -in 'RemoveIniValues','WriteIniValues') {
                    [pscustomobject]@{ Action = $action[0]; Condition = $action[1]; Sequence = $action[2] }
                }
            })
        }

        if (!$record[4] -and !([int]$record[2] -band 36) -and $record[1] -eq 'APPLICATIONFOLDER') {
            $path = Get-SafeLocalPath $report.RegisteredComponentPath
            if ($path -and (Test-Path -LiteralPath $path -PathType Container) -and (Test-PlainPath $path $true)) {
                $report.ApplicationFolderFromComponent = $path
            }
        }
        $appEvidence = Get-MsiInstallEvidence $Installer $Code $cache @($ExpectedExe)
        $report.ExecutablePath = $appEvidence.Path
        if ($appEvidence.Path -and $appEvidence.Component -and (Test-PlainPath $appEvidence.Path $false)) {
            $appComponent = [guid]::Parse($appEvidence.Component).ToString('B').ToUpperInvariant()
            $query = 'SELECT `Directory_` FROM `Component` WHERE `ComponentId` = ''{0}''' -f $appComponent
            $appRecords = @(Read-MsiRows $db $query 1)
            if ($appRecords.Count -eq 1) {
                $report.ExecutableMsiDirectory = $appRecords[0][0]
                if ($report.ExecutableMsiDirectory -eq 'APPLICATIONFOLDER') {
                    $report.ApplicationFolderFromExecutable = [IO.Path]::GetDirectoryName($appEvidence.Path)
                }
            }
        }
        if ($report.TransformsPresent) { $report.ApplicationFolderStatus = 'TransformsPresent' }
        elseif ($report.ApplicationFolderFromComponent -and $report.ApplicationFolderFromExecutable) {
            if ($report.ApplicationFolderFromComponent -eq $report.ApplicationFolderFromExecutable) {
                $report.ApplicationFolder = $report.ApplicationFolderFromComponent
                $report.ApplicationFolderStatus = 'Corroborated'
            } else { $report.ApplicationFolderStatus = 'ConflictingPaths' }
        } elseif ($report.ApplicationFolderFromComponent) { $report.ApplicationFolderStatus = 'ComponentPathOnly' }
        elseif ($report.ApplicationFolderFromExecutable) { $report.ApplicationFolderStatus = 'ExecutablePathOnly' }

        if ($report.ApplicationFolder) {
            foreach ($folder in $report.CreateFolder.Rows) {
                # Only this property has two independent, current machine MSI observations.
                if ($folder.Directory -ceq 'APPLICATIONFOLDER') {
                    $folder.TargetPath = $report.ApplicationFolder
                    $folder.Resolution = 'CorroboratedApplicationFolder'
                }
            }
            $targets = foreach ($row in ($report.IniFile.Rows + $report.RemoveIniFile.Rows)) {
                $longName = ($row.FileName -split '\|')[-1]
                if ($row.DirProperty -eq 'APPLICATIONFOLDER' -and $longName -match '\A[^\\/:*?"<>|]+\.ini\z') {
                    Join-Path $report.ApplicationFolder $longName
                }
            }
            $report.IniTargets = @($targets | Sort-Object -Unique)
        }
    } catch {
        $report.Errors += $_.Exception.Message
    } finally {
        if ($db) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($db) }
    }
    [pscustomobject]$report
}
