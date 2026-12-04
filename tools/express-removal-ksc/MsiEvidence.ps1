function Invoke-MsiMember($Object, [string]$Name, [string]$Kind, [object[]]$Arguments) {
    $Object.GetType().InvokeMember($Name, $Kind, $null, $Object, $Arguments)
}

function Read-MsiRows($Database, [string]$Query, [int]$Columns) {
    $view = Invoke-MsiMember $Database 'OpenView' 'InvokeMethod' @($Query)
    try {
        $null = Invoke-MsiMember $view 'Execute' 'InvokeMethod' @()
        while ($record = Invoke-MsiMember $view 'Fetch' 'InvokeMethod' @()) {
            try {
                $values = for ($index = 1; $index -le $Columns; $index++) {
                    [string](Invoke-MsiMember $record 'StringData' 'GetProperty' @($index))
                }
                ,@($values)
            } finally { $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
        }
    } finally { $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($view) }
}

function Get-MsiInstallEvidence($Installer, [string]$Code, [string]$Cache, [string[]]$Names) {
    $database = Invoke-MsiMember $Installer 'OpenDatabase' 'InvokeMethod' @($Cache, 0)
    try {
        $productRow = @(Read-MsiRows $database 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductCode''' 1)
        if ($productRow.Count -ne 1 -or $productRow[0][0] -ne $Code) {
            return @{ Issue = 'CachedMsiProductCodeMismatch' }
        }
        $components = @(Read-MsiRows $database 'SELECT `Component`, `ComponentId`, `KeyPath` FROM `Component`' 3)
        $files = @(Read-MsiRows $database 'SELECT `File`, `Component_`, `FileName` FROM `File`' 3)
        $transforms = Get-MsiProperty $Installer 'ProductInfo' $Code 'Transforms'
        return Resolve-MsiInstallEvidence $components $files $Names $transforms {
            param($componentCode)
            $componentFile = Get-SafeLocalPath (Get-MsiProperty $Installer 'ComponentPath' $Code $componentCode)
            if ($componentFile -and (Test-PlainPath $componentFile $false)) { $componentFile }
        }
    } finally { $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($database) }
}

function Resolve-MsiInstallEvidence($Components, $Files, [string[]]$Names, [string]$Transforms,
                                    [scriptblock]$ComponentPath) {
    $componentIds = [Collections.Generic.List[string]]::new()
    $paths = [Collections.Generic.List[string]]::new()
    $executables = [Collections.Generic.List[object]]::new()
    $complete = $Components.Count -gt 0 -and $Files.Count -gt 0 -and !$Transforms
    foreach ($component in $Components) {
        $guid = [guid]::Empty
        if (![guid]::TryParseExact($component[1], 'B', [ref]$guid)) {
            $complete = $false
            continue
        }
        $componentIds.Add($guid.ToString('B'))
        $ownedFiles = @($Files | Where-Object { $_[1] -eq $component[0] })
        if (!$ownedFiles.Count) { continue }
        $keyFile = @($ownedFiles | Where-Object { $_[0] -eq $component[2] })
        if ($keyFile.Count -ne 1) { $complete = $false; continue }
        try {
            $path = Get-SafeLocalPath (& $ComponentPath $component[1])
        } catch { $path = $null }
        if (!$path) { $complete = $false; continue }
        $separator = $path.LastIndexOf([char]92)
        $leaf = $path.Substring($separator + 1)
        $keyNames = $keyFile[0][2] -split '\|'
        if ($leaf -notin $keyNames) { $complete = $false; continue }
        $directory = $path.Substring(0, $separator)
        foreach ($file in $ownedFiles) {
            $fileNames = $file[2] -split '\|'
            $name = $fileNames[-1]
            if ($name -notmatch '\A[^\\/:*?"<>|]+\z' -or $name -match '[. ]\z') {
                $complete = $false
                continue
            }
            $filePath = $directory + '\' + $name
            $paths.Add($filePath)
            if ($name -in $Names) {
                $executables.Add(@{ Path = $filePath; Component = $component[1]; KeyPath = $path })
            }
        }
    }
    $result = @{
        Complete = $complete; Paths = $paths.ToArray(); Components = $componentIds.ToArray()
        TransformsPresent = [bool]$Transforms
    }
    if ($executables.Count -ne 1) { $result.Issue = 'ExecutableMsiKeyPathMissingOrAmbiguous' }
    else {
        $result.Path = $executables[0].Path
        $result.Component = $executables[0].Component
        $result.KeyPath = $executables[0].KeyPath
    }
    return $result
}
