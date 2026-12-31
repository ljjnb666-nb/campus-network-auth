[CmdletBinding(DefaultParameterSetName='Install')]
param(
    [Parameter(Mandatory)][string]$Parent,
    [Parameter(Mandatory,ParameterSetName='Install')][string]$Payload,
    [Parameter(Mandatory,ParameterSetName='Install')][string]$Manifest,
    [Parameter(Mandatory,ParameterSetName='Install')][string]$Signature,
    [Parameter(Mandatory,ParameterSetName='Install')][ValidatePattern('^[0-9a-f]{64}$')][string]$PublicKey,
    [Parameter(Mandatory,ParameterSetName='Install')][ValidatePattern('^[0-9a-f]{64}$')][string]$TrustedFingerprint,
    [Parameter(Mandatory,ParameterSetName='Install')][string]$Verifier,
    [Parameter(Mandatory,ParameterSetName='Install')][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$VerifierSha256,
    [Parameter(Mandatory,ParameterSetName='Retire')][switch]$Retire
)
$ErrorActionPreference = 'Stop'
# A PowerShell 7 parent can pass a module search path that omits Windows PowerShell.
Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Utility\Microsoft.PowerShell.Utility.psd1') -ErrorAction Stop
Import-Module (Join-Path $PSHOME 'Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1') -ErrorAction Stop
$root = Get-Item -LiteralPath $Parent -Force
if (!$root.PSIsContainer -or $root.PSProvider.Name -ne 'FileSystem' -or $root.FullName -notmatch '^[A-Za-z]:\\' -or
    [IO.DriveInfo]::new([IO.Path]::GetPathRoot($root.FullName)).DriveType -ne [IO.DriveType]::Fixed) {
    throw 'Choose an existing fixed local directory.'
}
for ($dir = [IO.DirectoryInfo]$root; $null -ne $dir; $dir = $dir.Parent) {
    if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse points are forbidden.' }
}
$target = Join-Path $root.FullName 'CheZhiCampus-LocalPortable-1.0.0'
$user = [Security.Principal.WindowsIdentity]::GetCurrent().User
$system = [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid,$null)
$parts = [Security.AccessControl.AccessControlSections]'Access,Owner'
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetOwner($user)
$acl.SetAccessRuleProtection($true,$false)
foreach ($sid in $user,$system) {
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')
    $acl.AddAccessRule($rule)
}
function Assert-ProtectedDirectory([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    $actual = Get-Acl -LiteralPath $Path
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        !$actual.AreAccessRulesProtected -or !$actual.GetOwner([Security.Principal.SecurityIdentifier]).Equals($user)) {
        throw 'Untrusted portable directory.'
    }
    $rules = @($actual.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
    if ($rules.Count -ne 2 -or @($rules | Where-Object {
        $_.IsInherited -or $_.AccessControlType -ne 'Allow' -or $_.FileSystemRights -ne 'FullControl' -or
        (!$_.IdentityReference.Equals($user) -and !$_.IdentityReference.Equals($system))
    }).Count -ne 0) { throw 'Untrusted portable directory ACL.' }
}
if ($Retire) {
    Assert-ProtectedDirectory $target
    $exe = Join-Path $target 'CheZhi-LicensedCandidate.exe'
    if (@(Get-Process -Name 'CheZhi-LicensedCandidate' -ErrorAction SilentlyContinue | Where-Object Path -IEQ $exe).Count) {
        throw 'Normally exit this portable client before retiring it.'
    }
    # An in-use image cannot be opened for writes. Never stop a process here.
    $guard = [IO.File]::Open($exe,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    $guard.Dispose()
    $retired = Join-Path $root.FullName ('.CheZhiCampus-LocalPortable-retired-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::Move($target,$retired)
    Write-Output $retired
    return
}
if (Test-Path -LiteralPath $target) { throw 'Independent portable destination already exists.' }
$tool = Get-Item -LiteralPath $Verifier -Force
if ($tool.PSIsContainer -or ($tool.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    (Get-FileHash -LiteralPath $tool.FullName).Hash -ine $VerifierSha256) { throw 'Verifier digest mismatch.' }
$staging = Join-Path $root.FullName ('.CheZhiCampus-LocalPortable-stage-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($staging,$acl)
try {
    Assert-ProtectedDirectory $staging
    $toolGuard = [IO.File]::Open($tool.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        if ((Get-FileHash -InputStream $toolGuard).Hash -ine $VerifierSha256) { throw 'Verifier changed before launch.' }
        & $tool.FullName verify $Payload $Manifest $Signature $PublicKey $TrustedFingerprint $staging
    }
    finally { $toolGuard.Dispose() }
    if ($LASTEXITCODE -ne 0) { throw 'Portable payload verification failed.' }
    [IO.Directory]::Move($staging,$target)
    Write-Output $target
}
finally {
    if (Test-Path -LiteralPath $staging) {
        # The verifier only creates four ordinary files in this private directory.
        foreach ($name in 'CheZhi-LicensedCandidate.exe','CheZhi-LicensedCandidate.exe.config','candidate-manifest.json','chezhi_license_sdk.dll') {
            $partial = Join-Path $staging $name
            if (Test-Path -LiteralPath $partial -PathType Leaf) { Remove-Item -LiteralPath $partial }
        }
        [IO.Directory]::Delete($staging)
    }
}
