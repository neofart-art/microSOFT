#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding(DefaultParameterSetName = 'Prepare')]
param(
    [Parameter(ParameterSetName = 'Prepare')] [guid]$CorporateProductCode,
    [Parameter(Mandatory, ParameterSetName = 'Verify')] [string]$VerifyPilotDirectory
)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT' -or
    ([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess)) {
    throw 'Run this helper in native Windows PowerShell.'
}
. (Join-Path $PSScriptRoot 'Policy.ps1')
. (Join-Path $PSScriptRoot 'Inventory.ps1')

. (Join-Path $PSScriptRoot 'PilotEvidence.ps1')

$common = [Environment]::GetFolderPath('CommonApplicationData')
if (!(Test-PlainPath $common $true)) { throw 'Invalid ProgramData path.' }
if ($env:COMPUTERNAME -ne 'M-TRUSHKINNEW') { throw 'This pilot helper is restricted to M-TRUSHKINNEW.' }
$machineId = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Cryptography' -Name MachineGuid).MachineGuid
if (!$machineId) { throw 'Machine identifier unavailable.' }
$installer = New-Object -ComObject WindowsInstaller.Installer
try {
    $snapshot = Get-ExpressInventory $installer '' 'Machine' $false
    if ($PSCmdlet.ParameterSetName -eq 'Verify') {
        $baseline = Read-PilotBaseline $VerifyPilotDirectory
        $result = Get-PilotVerification $snapshot $baseline
        if ($baseline.PublicProductCode) {
            $result | Add-Member -NotePropertyName PublicProductState -NotePropertyValue (
                Get-MsiProperty $installer 'ProductState' $baseline.PublicProductCode
            )
        }
        $result
        if (!$result.RegistrationMatches -or !$result.ExecutableMatches -or
            !$result.ConfigurationMatches -or !$result.BackupMatches) { throw 'Corporate evidence changed.' }
        return
    }

    $code = if ($CorporateProductCode -ne [guid]::Empty) { $CorporateProductCode.ToString('B') }
    $public = Get-PilotInstallation $snapshot '' 'Public'
    $corporate = Get-PilotInstallation $snapshot $code 'Corporate'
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
        PublicProductCode = $public.Code; PublicExeSha256 = $public.AppHash; PublicMsiSha256 = $public.CacheHash
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $path 'Corporate-baseline.json') -Encoding UTF8

    [pscustomobject]@{
        PilotDirectory = $path
        SharedComponentIds = @($public.ComponentIds | Where-Object { $_ -in $corporate.ComponentIds }) -join '|'
    }
} finally {
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
}
