#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding(DefaultParameterSetName = 'Prepare')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Prepare')] [guid]$CorporateProductCode,
    [Parameter(Mandatory, ParameterSetName = 'Verify')] [string]$VerifyPilotDirectory
)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or
    ([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess)) {
    throw 'Run this helper in native Windows PowerShell.'
}
. (Join-Path $PSScriptRoot 'Policy.ps1')
. (Join-Path $PSScriptRoot 'Inventory.ps1')

function Get-PilotInstallation($Snapshot, [string]$Code, [string]$Edition) {
    $items = @($Snapshot.Items | Where-Object { $_.Code -eq $Code -and $_.Owner -eq 'Machine' })
    if ($Snapshot.Blocked -or $items.Count -ne 1) { throw "Expected one machine MSI registration for $Edition." }
    $item = $items[0]
    $public = $Edition -eq 'Public'
    $expectedRoot = if ($public) { 'C:\Program Files\eXpress' } else { 'C:\Program Files\eXpress_Corporate' }
    $expectedExe = if ($public) { 'eXpress.exe' } else { 'eXpress_Corporate.exe' }
    $expectedProduct = if ($public) { 'eXpress' } else { 'eXpress_Corporate' }
    $expectedVersion = if ($public) { '3.67.45.56050' } else { '3.78.62.63106' }
    if ($item.Issue -ne 'DiagnosticOnly' -or $item.Type -ne 'MSI' -or
        $item.Root -ne $expectedRoot -or $item.Exe -ne (Join-Path $expectedRoot $expectedExe) -or
        $item.FileProduct -ne $expectedProduct -or $item.FileCompany -ne 'Unlimited Technology LLC' -or
        ($public -and $item.Publisher -ne 'Unlimited Technology LLC') -or !$item.Publisher -or $item.Version -ne $expectedVersion -or
        $item.AppHash -notmatch '\A[0-9A-Fa-f]{64}\z' -or $item.CacheHash -notmatch '\A[0-9A-Fa-f]{64}\z') {
        throw "$Edition evidence differs from the pilot inventory. Reason: $($item.Issue)"
    }
    $item
}

function New-PilotProfile($Item, [string]$Edition) {
    [ordered]@{
        Type = 'MSI'; Edition = $Edition; DisplayName = $Item.Name; Publisher = $Item.Publisher
        Version = $Item.Version; FileProduct = $Item.FileProduct; FileCompany = $Item.FileCompany
        AppSha256 = $Item.AppHash; ProductCode = $Item.Code; CacheSha256 = $Item.CacheHash
    }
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

function Get-PilotFileHash([string]$Path) {
    if (!(Test-PlainPath $Path $false)) { throw 'Invalid pilot evidence file path.' }
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

$common = [Environment]::GetFolderPath('CommonApplicationData')
if (!(Test-PlainPath $common $true)) { throw 'Invalid ProgramData path.' }
$publicCode = '{D9F01741-B458-4871-9638-518401405691}'
$machineId = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Cryptography' -Name MachineGuid).MachineGuid
if (!$machineId) { throw 'Machine identifier unavailable.' }
$installer = New-Object -ComObject WindowsInstaller.Installer
try {
    $snapshot = Get-ExpressInventory @() $installer '' 'Machine' $true
    if ($PSCmdlet.ParameterSetName -eq 'Verify') {
        $path = Get-SafeLocalPath $VerifyPilotDirectory
        if (!$path -or (Split-Path -Parent $path) -ne $common -or
            (Split-Path -Leaf $path) -notmatch '\AExpressPilot-[a-f0-9]{32}\z') { throw 'Expected the original pilot directory.' }
        Assert-PrivatePilotDirectory $path
        $baselinePath = Join-Path $path 'Corporate-baseline.json'
        if (!(Test-PlainPath $baselinePath $false)) { throw 'Invalid baseline file.' }
        $baseline = Get-Content -LiteralPath $baselinePath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($baseline.Machine -ne $machineId) { throw 'The baseline belongs to another PC.' }
        $corporate = Get-PilotInstallation $snapshot $baseline.ProductCode 'Corporate'
        $config = Join-Path $corporate.Root 'AppConfig.ini'
        $result = [pscustomobject]@{
            CorporateProductCode = $corporate.Code
            RegistrationMatches = $baseline.Registration -eq $corporate.Id -and $baseline.CacheSha256 -eq $corporate.CacheHash
            ExecutableMatches = $baseline.ExeSha256 -eq $corporate.AppHash
            ConfigurationMatches = $baseline.ConfigSha256 -eq (Get-PilotFileHash $config)
            BackupMatches = $baseline.ConfigSha256 -eq (Get-PilotFileHash (Join-Path $path 'Corporate-AppConfig.ini'))
            PublicProductState = Get-MsiProperty $installer 'ProductState' $publicCode
        }
        $result
        if (!$result.RegistrationMatches -or !$result.ExecutableMatches -or
            !$result.ConfigurationMatches -or !$result.BackupMatches) { throw 'Corporate evidence changed.' }
        return
    }

    $public = Get-PilotInstallation $snapshot $publicCode 'Public'
    $corporate = Get-PilotInstallation $snapshot ($CorporateProductCode.ToString('B').ToUpperInvariant()) 'Corporate'
    $config = Join-Path $corporate.Root 'AppConfig.ini'
    $configHash = Get-PilotFileHash $config
    $path = Join-Path $common ('ExpressPilot-' + [guid]::NewGuid().ToString('N'))
    if (Test-Path -LiteralPath $path) { throw 'Pilot directory already exists.' }

    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    foreach ($sid in 'S-1-5-18','S-1-5-32-544') {
        $account = [Security.Principal.SecurityIdentifier]::new($sid)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $account, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    $null = [IO.Directory]::CreateDirectory($path, $acl)
    Assert-PrivatePilotDirectory $path
    $backup = Join-Path $path 'Corporate-AppConfig.ini'
    [IO.File]::Copy($config, $backup, $false)
    if ((Get-PilotFileHash $backup) -ne $configHash -or (Get-PilotFileHash $config) -ne $configHash -or
        (Get-PilotFileHash $corporate.Exe) -ne $corporate.AppHash) {
        throw 'Corporate files changed during backup. Do not use this pilot directory.'
    }
    [ordered]@{
        Machine = $machineId; ProductCode = $corporate.Code; Registration = $corporate.Id
        ExeSha256 = $corporate.AppHash; ConfigSha256 = $configHash; CacheSha256 = $corporate.CacheHash
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $path 'Corporate-baseline.json') -Encoding UTF8

    foreach ($file in 'Remove-Express.ps1','Policy.ps1','Inventory.ps1','MsiEvidence.ps1') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination (Join-Path $path $file) -ErrorAction Stop
    }
    @{ Profiles = @((New-PilotProfile $public 'Public'), (New-PilotProfile $corporate 'Corporate')) } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $path 'Profiles.json') -Encoding UTF8

    [pscustomobject]@{
        PilotDirectory = $path
        SharedComponentIds = @($public.ComponentIds | Where-Object { $_ -in $corporate.ComponentIds }) -join '|'
    }
} finally {
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
}
