#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [guid]$CorporateProductCode,
    [guid]$PublicProductCode = '{D9F01741-B458-4871-9638-518401405691}',
    [guid]$ComponentId = '{4171FB60-FDC5-46CF-A4D8-4AE9CADB4BE9}'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Inventory.ps1')

. (Join-Path $PSScriptRoot 'SharedComponentEvidence.ps1')

if ($env:OS -ne 'Windows_NT') { throw 'Run this diagnostic in native Windows PowerShell 5.1.' }
if ($CorporateProductCode -eq $PublicProductCode) { throw 'Provide two different product codes.' }
$installer = New-Object -ComObject WindowsInstaller.Installer
try {
    $guid = $ComponentId.ToString('B').ToUpperInvariant()
    $reports = @(
        Get-ComponentReport $installer ($PublicProductCode.ToString('B').ToUpperInvariant()) $guid 'eXpress.exe'
        Get-ComponentReport $installer ($CorporateProductCode.ToString('B').ToUpperInvariant()) $guid 'eXpress_Corporate.exe'
    )
    ConvertTo-Json -InputObject $reports -Depth 8
} finally {
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
}
