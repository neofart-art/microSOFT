#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Inventory.ps1')
. (Join-Path $PSScriptRoot 'OperationLock.ps1')
$directory = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'ExpressRemoval'
Initialize-ExpressOperationLock $directory
Write-Host "Operation lock is ready in $directory."
