function Assert-ExpressLockDirectory([string]$Path) {
    if (!(Test-PlainPath $Path $true)) { throw 'Invalid lock directory.' }
    $acl = Get-Acl -LiteralPath $Path
    $identityType = [Security.Principal.SecurityIdentifier]
    $admins = @('S-1-5-32-544','S-1-5-18')
    $other = @($acl.GetAccessRules($true, $true, $identityType) | Where-Object {
        $_.IdentityReference.Value -notin $admins -and $_.AccessControlType -eq 'Allow' -and
        ($_.FileSystemRights -band (-bnot [int]([Security.AccessControl.FileSystemRights]'ReadAndExecute,Synchronize')))
    })
    if ($acl.GetOwner($identityType).Value -notin $admins -or $other.Count) { throw 'Untrusted operation lock directory.' }
}

function Initialize-ExpressOperationLock([string]$Directory) {
    $parent = Split-Path -Parent $Directory
    if (!(Test-PlainPath $parent $true)) { throw 'Invalid lock parent directory.' }
    $lock = Join-Path $Directory 'operation.lock'
    if (Test-Path -LiteralPath $Directory) {
        Assert-ExpressLockDirectory $Directory
        if (!(Test-PlainPath $lock $false)) { throw 'Existing lock directory needs review.' }
        return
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
    $null = [IO.Directory]::CreateDirectory($Directory, $acl)
    Assert-ExpressLockDirectory $Directory
    # CreateNew cannot overwrite a marker created by a concurrent execution.
    $stream = [IO.File]::Open($lock, 'CreateNew', 'Write', 'None')
    try { $stream.WriteByte(0); $stream.Flush($true) } finally { $stream.Dispose() }
    $fileAcl = Get-Acl -LiteralPath $lock
    $fileAcl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'Read,Write,Synchronize', 'Allow'))
    Set-Acl -LiteralPath $lock -AclObject $fileAcl
}

function Assert-ExpressPrivateDirectory([string]$Path) {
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
    Assert-ExpressPrivateDirectory $Path
}
