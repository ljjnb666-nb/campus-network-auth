# Only provision the disposable hosted Windows VM.
[CmdletBinding(DefaultParameterSetName='Replay')]
param(
    [Parameter(Mandatory, ParameterSetName='Replay')][string] $Bundle,
    [Parameter(Mandatory, ParameterSetName='Replay')][string] $TestDriver,
    [Parameter(Mandatory, ParameterSetName='Replay')][string] $SignedController,
    [Parameter(Mandatory, ParameterSetName='Ed25519')][hashtable] $Ed25519Fixture
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$IsWindows) {
    throw 'Standard-user acceptance requires a disposable hosted Windows runner'
}
$admin = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$admin.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Fixture provisioner requires an administrator' }
$account = 'CzM10B' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$password = ConvertTo-SecureString ('Aa!9' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))) -AsPlainText -Force
$fixture = (New-Item -ItemType Directory -Path (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) $account)).FullName
$logs = (New-Item -ItemType Directory -Path (Join-Path $fixture 'logs')).FullName
$user = $null
$process = $null
try {
    $user = New-LocalUser -Name $account -Password $password -Description 'Disposable CheZhi CI fixture'
    $usersGroup = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
    if ((Get-LocalGroupMember -SID $usersGroup).SID -notcontains $user.SID) {
        Add-LocalGroupMember -SID $usersGroup -Member $user
    }

    function Grant-FixtureAccess([string] $Path, [Security.AccessControl.FileSystemRights] $Rights) {
        $acl = Get-Acl -LiteralPath $Path
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $user.SID, $Rights, 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
        Set-Acl -LiteralPath $Path -AclObject $acl
    }
    Grant-FixtureAccess $fixture ReadAndExecute
    Grant-FixtureAccess $logs Modify

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Invoke-StandardUserReplay.ps1') -Destination $fixture
    $markerExpected = 'FIXTURE_STANDARD_USER_SIGNED_INSTALL_UPGRADE_ROLLBACK_PASS'
    $timeout = 240000
    if ($Ed25519Fixture) {
        $Ed25519Fixture | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixture 'ed25519.json')
        $markerExpected = 'FIXTURE_STANDARD_USER_ED25519_POSTGRES_PASS'
        $timeout = 330000
    } else {
        Copy-Item -LiteralPath $Bundle -Destination (Join-Path $fixture 'fixture.zip')
        Copy-Item -LiteralPath $TestDriver -Destination (Join-Path $fixture 'driver.exe')
        Copy-Item -LiteralPath $SignedController -Destination (Join-Path $fixture 'controller.exe')
        (Get-FileHash -LiteralPath $Bundle -Algorithm SHA256).Hash | Set-Content -LiteralPath (Join-Path $fixture 'fixture.sha256')
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Replay-VelopackFixture.ps1') -Destination $fixture
    }
    $user.SID.Value | Set-Content -LiteralPath (Join-Path $fixture 'fixture.sid')
    $entry = Join-Path $fixture 'Invoke-StandardUserReplay.ps1'
    $credential = [pscredential]::new("$env:COMPUTERNAME\$account", $password)
    $process = Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -ArgumentList "-NoProfile -NonInteractive -File ""$entry""" `
        -Credential $credential -UseNewEnvironment -LoadUserProfile -WorkingDirectory $fixture -WindowStyle Hidden -PassThru
    if (!$process.WaitForExit($timeout)) { throw 'Standard-user fixture timed out' }
    $transcript = Join-Path $logs 'replay.txt'
    if (Test-Path -LiteralPath $transcript) { Get-Content -LiteralPath $transcript | Select-Object -Last 100 }
    $result = Join-Path $logs 'result.txt'
    if ($process.ExitCode -ne 0 -or !(Test-Path -LiteralPath $result)) {
        throw "Standard-user replay failed with exit code $($process.ExitCode)"
    }
    $marker = (Get-Content -LiteralPath $result -Raw).Trim()
    if ($marker -cne $markerExpected) { throw 'Standard-user result mismatch' }
    Write-Output $marker
} finally {
    try {
        if ($process) {
            if (!$process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(5000) }
            $process.Dispose()
        }
    } finally {
        if ($user) { Remove-LocalUser -SID $user.SID }
        $password.Dispose()
    }
}
