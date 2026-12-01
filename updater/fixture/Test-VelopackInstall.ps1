# Isolated fixture only. Never use this script to install or roll back CheZhi.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Dotnet,
    [Parameter(Mandatory)][string] $Vpk,
    [Parameter(Mandatory)][string] $TransactionDriver,
    [Parameter(Mandatory)][string] $VelopackAssembly,
    [Parameter(Mandatory)][string] $JsonAssembly,
    [Parameter(Mandatory)][string] $EvidenceRoot,
    [string] $SdkFixtureBin,
    [string] $SignedHandoffFixture,
    [string] $TransactionEntryFixture
)
$ErrorActionPreference = 'Stop'
$identity = 'CheZhiM10BFixture' + ([Guid]::NewGuid().ToString('N').Substring(0, 12))
$base = (New-Item -ItemType Directory -Path (Join-Path (Resolve-Path -LiteralPath $EvidenceRoot) $identity)).FullName
$root = Join-Path $base 'installation'
$data = (New-Item -ItemType Directory -Path (Join-Path $base 'data')).FullName
$env:CHEZHI_M10B_FIXTURE_DATA = $data
$env:CHEZHI_M10B_FIXTURE_FAIL_B = '0'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

function Invoke-Cli {
    param([string] $Binary, [string[]] $Arguments)
    & $Binary @Arguments
    if ($LASTEXITCODE -ne 0) { throw "CLI returned $LASTEXITCODE" }
}

function Invoke-WorkerAssay([string] $Phase) {
    if (!$workerFixtureRunner) { return }
    $env:CHEZHI_TEST_TRANSACTION_FIXTURE = $base
    $env:CHEZHI_TEST_WORKER_PHASE = $Phase
    try {
        Invoke-Cli $workerFixtureRunner @('-test.run', '^TestInstalledWorkerSelfUpgrade$', '-test.v')
    } finally {
        Remove-Item Env:CHEZHI_TEST_TRANSACTION_FIXTURE, Env:CHEZHI_TEST_WORKER_PHASE -ErrorAction SilentlyContinue
    }
}

function Invoke-OfflineRecovery([string] $Case) {
    if (!$workerFixtureRunner) {
        Invoke-Cli $TransactionDriver @($base, $Case, 'recover')
        return
    }
    $env:CHEZHI_TEST_TRANSACTION_FIXTURE = $base
    $env:CHEZHI_TEST_RECOVERY_SCENARIO = $Case
    try {
        Invoke-Cli $workerFixtureRunner @('-test.run', '^TestOfflineRestoreReopensRetainedDesktop$', '-test.v')
    } finally {
        Remove-Item Env:CHEZHI_TEST_TRANSACTION_FIXTURE, Env:CHEZHI_TEST_RECOVERY_SCENARIO -ErrorAction SilentlyContinue
    }
}

function Invoke-Installer {
    param([string] $Binary, [string[]] $Arguments)
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Binary
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $base
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $child = [Diagnostics.Process]::Start($info)
    try {
        if (!$child.WaitForExit(90000)) { throw 'Fixture installer did not exit within 90 seconds' }
        if ($child.ExitCode -ne 0) { throw "Fixture installer returned $($child.ExitCode)" }
    } finally { $child.Dispose() }
}

function Invoke-Fixture([int] $Expected) {
    $path = Join-Path $root 'current\VelopackFixture.exe'
    $process = Start-Process -FilePath $path -ArgumentList '--m10b-fixture' -PassThru -WindowStyle Hidden
    try {
        if (!$process.WaitForExit(30000)) { throw 'Fixture startup timed out' }
        if ($process.ExitCode -ne $Expected) { throw "Unexpected fixture exit $($process.ExitCode)" }
    } finally {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit(5000) | Out-Null }
        $process.Dispose()
    }
}

function Read-Health([string] $Version) {
    $line = [IO.File]::ReadAllText((Join-Path $data 'health.txt'))
    if (!$line.StartsWith($Version + ':')) { throw 'Wrong version in startup health receipt' }
    return $line.Substring(2)
}

function Get-FullPackage([string] $Directory) {
    $packages = @(Get-ChildItem -LiteralPath $Directory -File -Filter '*-full.nupkg')
    if ($packages.Count -ne 1) { throw 'Expected one full package' }
    return $packages[0].FullName
}

$server=$null
try {
    if ($SdkFixtureBin) {
        $serverDir=(New-Item -ItemType Directory -Path (Join-Path $data 'licensing-server')).FullName
        $server=Start-Process -FilePath (Join-Path $SdkFixtureBin 'SdkTestServer.exe') -ArgumentList ('"'+$serverDir+'"') -PassThru -WindowStyle Hidden
        $cfg=Join-Path $serverDir 'fixture.txt'
        for($i=0; $i -lt 100 -and !(Test-Path -LiteralPath $cfg); $i++){
            if($server.HasExited){throw 'License fixture exited'}
            Start-Sleep -Milliseconds 100
        }
        if(!(Test-Path -LiteralPath $cfg)){throw 'License fixture startup timed out'}
        $sdkDll=Join-Path $SdkFixtureBin 'chezhi_license_sdk.dll'
        [IO.File]::WriteAllText((Join-Path $data 'sdk-hash.txt'), (Get-FileHash $sdkDll).Hash)
        [IO.File]::WriteAllText((Join-Path $data 'profile-id.txt'), [Guid]::NewGuid().ToString('D'))
    }
    $workerFixtureRunner = if ($SignedHandoffFixture) { $SignedHandoffFixture } else { $TransactionEntryFixture }
    foreach ($label in @('A', 'B')) {
        $build = (New-Item -ItemType Directory -Path (Join-Path $base ("build-" + $label))).FullName
        $output = Join-Path $base ("release-" + $label)
        $exe = Join-Path $build 'VelopackFixture.exe'
        $args = @('/nologo', '/platform:x64', '/target:winexe', "/out:$exe", '/r:System.Windows.Forms.dll', '/r:System.Security.dll', ("/r:" + $VelopackAssembly), ("/r:" + $JsonAssembly))
        $defines = @()
        if ($label -eq 'B') { $defines += 'VERSION_B' }
        $args += (Join-Path $PSScriptRoot 'VelopackFixture.cs')
        $args += (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\desktop\DesktopUpdateHealth.cs')).Path
        $args += (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\desktop\DesktopUpdateLease.cs')).Path
        if ($SdkFixtureBin) {
            $repo=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
            $defines += @('LICENSE_UPGRADE_FIXTURE', 'CHEZHI_LICENSED', 'CHEZHI_LICENSE_UI_TEST', 'CHEZHI_SDK_TEST', 'CHEZHI_CARD_TEST')
            $args += @(
                '/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Web.Extensions.dll',
                (Join-Path $PSScriptRoot 'LicenseUpgradeProbe.cs'))
            $args += @('AuthorizationState.cs','WindowsDeviceKey.cs','DeviceEnrollment.cs','NativeLicenseClient.cs',
                'LicenseCoordinator.cs','DesktopLicenseGate.cs','LicenseCardStore.cs','LicenseRenewalSchedule.cs','LicenseCardInput.cs') |
                ForEach-Object { Join-Path $repo ('licensing/'+$_) }
            Copy-Item -LiteralPath $sdkDll -Destination $build
        }
        if ($defines.Count) { $args += ('/define:' + ($defines -join ',')) }
        Invoke-Cli $csc $args
        Copy-Item -LiteralPath $VelopackAssembly, $JsonAssembly -Destination $build
        $version = if ($label -eq 'A') { '1.0.0' } else { '1.1.0' }
        if ($workerFixtureRunner) {
            $worker = Join-Path $build 'CheZhi.Update.exe'
            $public = '79b5562e8fe654f94078b112e8a98ba7901f853ae695bed7e0e3910bad049664'
            $pkg = 'chezhi.local/windowsupdater'
            $flags = "-X $pkg.currentVersion=$version -X $pkg.minimumSequence=40 -X $pkg.channel=internal -X $pkg.trustedKeys=$public"
            $priorOS, $priorArch, $priorCgo = $env:GOOS, $env:GOARCH, $env:CGO_ENABLED
            Push-Location (Join-Path $PSScriptRoot '..')
            try {
                $env:GOOS = 'windows'
                $env:GOARCH = 'amd64'
                $env:CGO_ENABLED = '0'
                Invoke-Cli 'go' @('test', '-c', '-trimpath', "-ldflags=$flags", '-o', $worker, '.')
            } finally {
                $env:GOOS, $env:GOARCH, $env:CGO_ENABLED = $priorOS, $priorArch, $priorCgo
                Pop-Location
            }
            if ($label -eq 'A') {
                $uiStamp = Join-Path $base 'UpdatePanelFixtureTrust.cs'
                $helperPin = (Get-FileHash -LiteralPath $worker).Hash
                "internal static class UpdateBuildInfo { internal const string Version = ""$version""; internal const string HelperHash = ""$helperPin""; }" |
                    Set-Content -LiteralPath $uiStamp -Encoding UTF8
                $ui = Join-Path $build 'UpdatePanelFixture.exe'
                $panelSource = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\desktop\UpdatePanel.cs')).Path
                $handoffSource = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\desktop\DesktopInstallHandoff.cs')).Path
                $leaseSource = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\desktop\DesktopUpdateLease.cs')).Path
                Invoke-Cli $csc @('/nologo', '/platform:x64', '/target:winexe', '/define:CHEZHI_DESKTOP_HANDOFF',
                    "/out:$ui", '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Web.Extensions.dll',
                    $panelSource, $handoffSource, $leaseSource, (Join-Path $PSScriptRoot 'UpdatePanelFixture.cs'), $uiStamp)
            }
        }
        Invoke-Cli $Dotnet @($Vpk, 'pack', '--packId', $identity, '--packVersion', $version, '--packDir', $build,
            '--mainExe', 'VelopackFixture.exe', '--runtime', 'win-x64', '--outputDir', $output)
    }
    $a = Join-Path $base 'release-A'
    $b = Join-Path $base 'release-B'
    if ($workerFixtureRunner) {
        $workerA = (Get-FileHash -LiteralPath (Join-Path $base 'build-A\CheZhi.Update.exe')).Hash
        $workerB = (Get-FileHash -LiteralPath (Join-Path $base 'build-B\CheZhi.Update.exe')).Hash
        if ($workerA -eq $workerB) { throw 'Expected distinct embedded updater builds' }
    }
    $setup = @(Get-ChildItem -LiteralPath $a -File -Filter '*Setup.exe')
    if ($setup.Count -ne 1) { throw 'Expected one installer' }
    Invoke-Cli $TransactionDriver @($base, 'bundle', 'extract')
    # Unique product id and path keep this fixture independent of real CheZhi.
    Invoke-Installer $setup[0].FullName @('--silent', '--installto', $root)
    Invoke-Fixture 0
    $original = Read-Health 'A'
    $cipher = (Get-FileHash -LiteralPath (Join-Path $data 'fixture.dpapi')).Hash
    [IO.File]::WriteAllText((Join-Path $data 'identity.txt'), $original, [Text.Encoding]::ASCII)
    Invoke-WorkerAssay 'installed'
    if ($TransactionEntryFixture -and !$SignedHandoffFixture) {
        $env:CHEZHI_TEST_TRANSACTION_FIXTURE = $base
        try {
            Invoke-Cli $TransactionEntryFixture @('-test.run', '^TestInstalledUpdatePanelInteraction$', '-test.v')
        } finally {
            Remove-Item Env:CHEZHI_TEST_TRANSACTION_FIXTURE -ErrorAction SilentlyContinue
        }
    }
    if ($SignedHandoffFixture) {
        if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Test signing is restricted to disposable hosted runners' }
        $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
        if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Hosted signing fixture requires an elevated certificate store' }
        $signed = Join-Path $base 'handoff-setup.exe'
        $unsigned = @(Get-ChildItem -LiteralPath $b -File -Filter '*-win-Setup.exe')
        if ($unsigned.Count -ne 1) { throw 'Expected one candidate Setup' }
        Copy-Item -LiteralPath $unsigned[0].FullName -Destination $signed
        Write-Output 'Creating disposable code signer'
        $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=$identity" -CertStoreLocation 'Cert:\CurrentUser\My' -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddHours(2)
        try {
            $certificateFile = Join-Path $base 'handoff-publisher.cer'
            Export-Certificate -Cert $certificate -FilePath $certificateFile | Out-Null
            Write-Output 'Installing disposable trust anchor on hosted runner'
            Import-Certificate -FilePath $certificateFile -CertStoreLocation 'Cert:\LocalMachine\Root' -Confirm:$false | Out-Null
            Write-Output 'Signing fixture Setup'
            $signature = Set-AuthenticodeSignature -FilePath $signed -Certificate $certificate -HashAlgorithm SHA256
            if ($signature.Status -ne 'Valid') { throw "Fixture signing failed with status $($signature.Status)" }
            $env:CHEZHI_HANDOFF_SETUP = $signed
            $env:CHEZHI_HANDOFF_PUBLISHER = (Get-FileHash -LiteralPath $certificateFile).Hash.ToLowerInvariant()
            $env:CHEZHI_HANDOFF_REFERENCE = Get-FullPackage $b
            $env:CHEZHI_HANDOFF_BASE = $base
            Invoke-Cli $SignedHandoffFixture @('-test.run', '^TestSignedVelopackInstallHandoff$', '-test.v')
        } finally {
            Remove-Item -LiteralPath ("Cert:\LocalMachine\Root\" + $certificate.Thumbprint) -ErrorAction SilentlyContinue
            Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $certificate.Thumbprint) -DeleteKey -ErrorAction SilentlyContinue
            Remove-Item Env:CHEZHI_HANDOFF_SETUP, Env:CHEZHI_HANDOFF_PUBLISHER, Env:CHEZHI_HANDOFF_REFERENCE, Env:CHEZHI_HANDOFF_BASE -ErrorAction SilentlyContinue
        }
    } elseif ($TransactionEntryFixture) {
        $env:CHEZHI_TEST_TRANSACTION_FIXTURE = $base
        try {
            Invoke-Cli $TransactionEntryFixture @('-test.run', '^TestDesktopTransactionFixture$', '-test.v')
        } finally {
            Remove-Item Env:CHEZHI_TEST_TRANSACTION_FIXTURE -ErrorAction SilentlyContinue
        }
    } else {
        Invoke-Cli $TransactionDriver @($base, 'healthy', 'install')
    }
    Invoke-WorkerAssay 'upgraded'
    $updater = Join-Path $root 'Update.exe'
    Invoke-Installer $updater @('apply', '--norestart', '--package', (Get-FullPackage $a))
    Invoke-Fixture 0
    Invoke-Cli $TransactionDriver @($base, 'unhealthy', 'install')
    Invoke-Cli $TransactionDriver @($base, 'wrong-receipt', 'install')
    & $TransactionDriver $base 'crash' 'install'
    if ($LASTEXITCODE -ne 73) { throw 'Expected intentional transaction process exit' }
    Invoke-OfflineRecovery 'crash'
    & $TransactionDriver $base 'crash-current-gap' 'install'
    if ($LASTEXITCODE -ne 75 -or (Test-Path -LiteralPath (Join-Path $root 'current'))) {
        throw 'Expected an interrupted directory exchange with current missing'
    }
    Invoke-OfflineRecovery 'crash-current-gap'
    & $TransactionDriver $base 'crash-after-receipt' 'install'
    if ($LASTEXITCODE -ne 74) { throw 'Expected intentional exit after startup receipt' }
    Invoke-Cli $TransactionDriver @($base, 'crash-after-receipt', 'recover')
    Invoke-Cli $TransactionDriver @($base, 'tampered-engine', 'install')
    Move-Item -LiteralPath (Join-Path $root 'Update.exe') -Destination (Join-Path $base 'tampered-fixture-engine.bin')
    Move-Item -LiteralPath (Join-Path $root 'Update.exe.verified-fixture') -Destination (Join-Path $root 'Update.exe')
    Invoke-Cli $TransactionDriver @($base, 'tampered-engine', 'recover')
    if ((Read-Health 'A') -ne $original -or (Get-FileHash -LiteralPath (Join-Path $data 'fixture.dpapi')).Hash -ne $cipher) {
        throw 'Rollback changed DPAPI identity or ciphertext'
    }
    Invoke-WorkerAssay 'restored'
    if ($SdkFixtureBin) { Write-Output "FIXTURE_SDK_DPAPI_AND_DEVICE_ACROSS_INSTALL_AND_ROLLBACK_PASS" }
    Write-Output "FIXTURE_EVIDENCE $base"
} finally {
    if ($server) { if (!$server.HasExited) { $server.Kill(); $server.WaitForExit(5000) | Out-Null }; $server.Dispose() }
    Remove-Item Env:CHEZHI_M10B_FIXTURE_DATA, Env:CHEZHI_M10B_FIXTURE_FAIL_B -ErrorAction SilentlyContinue
}
