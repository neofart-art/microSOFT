#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Inventory.ps1')
$parent = [Environment]::GetFolderPath('CommonApplicationData')
if (!(Test-PlainPath $parent $true)) { throw 'Invalid ProgramData path.' }
$directory = Join-Path $parent 'ExpressRemoval'
if (Test-Path -LiteralPath $directory) {
    throw 'Directory already exists. Review its owner, ACL and operation.lock state. Initialization must not reset a marker.'
}
$admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$users = [Security.Principal.SecurityIdentifier]::new('S-1-5-11')
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
$acl.SetOwner($admins)
foreach ($account in $admins, $system) {
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $account, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
}
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'ReadAndExecute', 'Allow'))
$null = [IO.Directory]::CreateDirectory($directory, $acl)
$lock = Join-Path $directory 'operation.lock'
$stream = [IO.File]::Open($lock, 'CreateNew', 'Write', 'None')
try { $stream.WriteByte(0); $stream.Flush($true) } finally { $stream.Dispose() }
$fileAcl = Get-Acl -LiteralPath $lock
$fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'Read,Write,Synchronize', 'Allow'))
Set-Acl -LiteralPath $lock -AclObject $fileAcl
Write-Host "Initialized $lock"
