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
    [string] $PostgresFixtureServer,
    [string] $SignedHandoffFixture,
    [string] $TransactionEntryFixture,
    [string] $NativeCore,
    [switch] $Ed25519,
    [string] $ArtifactRoot
)
$ErrorActionPreference = 'Stop'
if ($Ed25519 -and (!$SignedHandoffFixture -or !$PostgresFixtureServer -or $ArtifactRoot)) {
    throw 'Ed25519 requires the isolated PostgreSQL handoff without package export'
}
if ($ArtifactRoot -and (!$SignedHandoffFixture -or !$SdkFixtureBin -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    ![IO.Path]::IsPathRooted($ArtifactRoot) -or (Test-Path -LiteralPath $ArtifactRoot))) {
    throw 'Artifact export requires a new absolute destination on a signed disposable hosted run'
}
if ($NativeCore) {
    if (!$SdkFixtureBin -or !$SignedHandoffFixture -or !$PostgresFixtureServer -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
        throw 'The licensed desktop fixture requires a signed hosted run with the SDK and PostgreSQL fixture'
    }
    $NativeCore = (Resolve-Path -LiteralPath $NativeCore).Path
}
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
    if (!$workerFixtureRunner -or $Ed25519) { return }
    $env:CHEZHI_TEST_TRANSACTION_FIXTURE = $base
    $env:CHEZHI_TEST_WORKER_PHASE = $Phase
    $env:CHEZHI_TEST_WORKER_PUBLISHER = $publisherPin
    try {
        Invoke-Cli $workerFixtureRunner @('-test.run', '^TestInstalledWorkerSelfUpgrade$', '-test.v')
    } finally {
        Remove-Item Env:CHEZHI_TEST_TRANSACTION_FIXTURE, Env:CHEZHI_TEST_WORKER_PHASE, Env:CHEZHI_TEST_WORKER_PUBLISHER -ErrorAction SilentlyContinue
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

function Get-Setup([string] $Directory) {
    $files = @(Get-ChildItem -LiteralPath $Directory -File -Filter '*-win-Setup.exe')
    if ($files.Count -ne 1) { throw 'Expected one Velopack Setup package' }
    return $files[0].FullName
}

function Copy-SignedSetup([string] $Source, [string] $Destination, $Signer) {
    Copy-Item -LiteralPath $Source -Destination $Destination
    $result = Set-AuthenticodeSignature -FilePath $Destination -Certificate $Signer -HashAlgorithm SHA256
    if ($result.Status -ne 'Valid') { throw "Fixture signing failed with status $($result.Status)" }
    return $Destination
}

function Export-FixtureArtifacts($Sources, $Signer) {
    $allowedNames = @('Setup-A.exe', 'Setup-B.exe', 'Full-A.nupkg', 'Full-B.nupkg', 'fixture-publisher.cer', 'SdkTestServer.exe')
    if (Compare-Object -ReferenceObject $allowedNames -DifferenceObject @($Sources.Keys) -CaseSensitive) {
        throw 'Unexpected fixture export file list'
    }
    $checkout = & git rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $checkout -cnotmatch '^[a-f0-9]{40}$' -or
        $checkout -cne $env:GITHUB_SHA -or $env:CHEZHI_FIXTURE_SOURCE_SHA -cnotmatch '^[a-f0-9]{40}$') {
        throw 'Invalid fixture build provenance'
    }
    $artifact = (New-Item -ItemType Directory -Path $ArtifactRoot).FullName
    foreach ($name in $allowedNames) {
        $source = Get-Item -LiteralPath $Sources[$name]
        if ($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Fixture export source must be a plain file'
        }
        Copy-Item -LiteralPath $source.FullName -Destination (Join-Path $artifact $name)
    }
    $manifest = [ordered]@{
        classification = 'isolated-test-only'
        source_commit = $env:CHEZHI_FIXTURE_SOURCE_SHA
        checkout_commit = $checkout
        run = $env:GITHUB_RUN_ID
        architecture = 'windows-amd64'
        product = $identity
        certificate_utc_expires = $Signer.NotAfter.ToUniversalTime().ToString('o')
        version_a = '1.0.0'
        version_b = '1.1.0'
        license_sdk_commit = '57369b9097534530db1b018e2ff9adbaa24c6578'
        checks = @('signed WinForms download and confirmation', 'detached updater and clean old exit',
            'Velopack update and startup receipt', 'offline rollback and restart',
            'DPAPI and device identity preserved', 'credential store and channel preserved', 'replay checkpoint and withdrawal preserved')
    }
    $manifest | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $artifact 'fixture.json') -Encoding UTF8
    @'
# M10-B Windows isolated acceptance

Setup-A.exe is the signed initial installer used by this run. Setup-B.exe is the signed Setup downloaded and applied through the WinForms updater. Full-A.nupkg and Full-B.nupkg are the corresponding Velopack payloads. The artifact includes the public test publisher certificate and the pinned loopback license fixture server.

Verify the exact filenames and SHA256 values in SHA256SUMS.txt. Build and run details, signature expiration and linked test coverage are recorded in fixture.json and the associated Actions log.

Use a disposable Windows x64 VM for reproduction. The publisher certificate is for the isolated test only. Any trust added to a VM for the test should be removed at the end. These builds use a synthetic activation and a separate product identity.
'@ | Set-Content -LiteralPath (Join-Path $artifact 'README.md') -Encoding UTF8
    $files = $allowedNames + @('fixture.json', 'README.md')
    $lines = foreach ($name in ($files | Sort-Object)) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $artifact $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $name"
    }
    $lines | Set-Content -LiteralPath (Join-Path $artifact 'SHA256SUMS.txt') -Encoding ASCII
    Write-Output 'FIXTURE_SIGNED_ARTIFACT_ALLOWLIST_PASS'
}

$server=$null
$certificate=$null
try {
    if ($SdkFixtureBin) {
        $serverDir=(New-Item -ItemType Directory -Path (Join-Path $data 'licensing-server')).FullName
        if ($PostgresFixtureServer) {
            $env:CHEZHI_M10B_PG_FIXTURE_DIR = $serverDir
            $postgresFixtureLog = Join-Path $base 'postgres-license-fixture.log'
            $server=Start-Process -FilePath $PostgresFixtureServer -ArgumentList '-test.run=^TestServePostgresWindowsUpgradeFixture$','-test.v' -PassThru -WindowStyle Hidden -RedirectStandardOutput $postgresFixtureLog
        } else {
            $server=Start-Process -FilePath (Join-Path $SdkFixtureBin 'SdkTestServer.exe') -ArgumentList ('"'+$serverDir+'"') -PassThru -WindowStyle Hidden
        }
        $cfg=Join-Path $serverDir 'fixture.txt'
        for($i=0; $i -lt 100 -and !(Test-Path -LiteralPath $cfg); $i++){
            if ($server.HasExited) {
                if ($PostgresFixtureServer -and (Test-Path -LiteralPath $postgresFixtureLog)) {
                    Get-Content -LiteralPath $postgresFixtureLog | Select-Object -Last 20
                }
                throw 'License fixture exited'
            }
            Start-Sleep -Milliseconds 100
        }
        if(!(Test-Path -LiteralPath $cfg)){throw 'License fixture startup timed out'}
        $sdkDll=Join-Path $SdkFixtureBin 'chezhi_license_sdk.dll'
        [IO.File]::WriteAllText((Join-Path $data 'sdk-hash.txt'), (Get-FileHash $sdkDll).Hash)
        [IO.File]::WriteAllText((Join-Path $data 'profile-id.txt'), [Guid]::NewGuid().ToString('D'))
    }
    $publisherPin = if ($Ed25519) { '' } else { 'c' * 64 }
    if ($SignedHandoffFixture -and !$Ed25519) {
        if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Test signing is restricted to disposable hosted runners' }
        $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
        if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Hosted signing fixture requires an elevated certificate store' }
        Write-Output 'Creating disposable code signer'
        $certificate = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=$identity" -CertStoreLocation 'Cert:\CurrentUser\My' -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddDays(8)
        $certificateFile = Join-Path $base 'handoff-publisher.cer'
        Export-Certificate -Cert $certificate -FilePath $certificateFile | Out-Null
        Import-Certificate -FilePath $certificateFile -CertStoreLocation 'Cert:\LocalMachine\Root' -Confirm:$false | Out-Null
        $publisherPin = (Get-FileHash -LiteralPath $certificateFile -Algorithm SHA256).Hash.ToLowerInvariant()
    }
    if ($NativeCore) {
        $coreHash = (Get-FileHash -LiteralPath $NativeCore -Algorithm SHA256).Hash
        $program = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../Program.cs') -Raw -Encoding UTF8
        $pattern = 'private const string CoreHash = "[0-9A-Fa-f]{64}";'
        if ([regex]::Matches($program, $pattern).Count -ne 1) { throw 'Cannot locate the embedded core digest.' }
        $program = [regex]::Replace($program, $pattern, ('private const string CoreHash = "' + $coreHash + '";'))
        $generatedProgram = Join-Path $base 'Program.licensed-fixture.cs'
        Set-Content -LiteralPath $generatedProgram -Value $program -Encoding UTF8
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
                (Join-Path $PSScriptRoot 'LicenseUpgradeProbe.cs'),
                (Join-Path $PSScriptRoot 'CredentialStoreUpgradeProbe.cs'),
                (Join-Path $repo 'CredentialStore.cs'))
            $licensedSources=(Import-PowerShellDataFile (Join-Path $repo 'desktop/Sources.psd1')).Licensed
            $args += $licensedSources | ForEach-Object { Join-Path $repo $_ }
            Copy-Item -LiteralPath $sdkDll -Destination $build
        }
        Copy-Item -LiteralPath $VelopackAssembly, $JsonAssembly -Destination $build
        $version = if ($label -eq 'A') { '1.0.0' } else { '1.1.0' }
        if ($workerFixtureRunner) {
            $worker = Join-Path $build 'CheZhi.Update.exe'
            $public = '79b5562e8fe654f94078b112e8a98ba7901f853ae695bed7e0e3910bad049664'
            $successor = '8c9075cf8324361a510908f4e6e89bea776487f0cab2cd117b6d688b67c6211a'
            if ($label -eq 'B') { $public += ",$successor" }
            $pkg = 'chezhi.local/windowsupdater'
            $flags = "-X $pkg.currentVersion=$version -X $pkg.minimumSequence=40 -X $pkg.channel=internal -X $pkg.trustedKeys=$public"
            if ($Ed25519) {
                $flags += " -X $pkg.updateTrustScope=chezhi.windows-update.self-signed.v1 -X $pkg.trustedPackageKeys=2152f8d19b791d24453242e15f2eab6cb7cffa7b6a5ed30097960e069881db12 -X $pkg.recoveryAuthority=22fc297792f0b6ffc0bfcfdb7edb0c0aa14e025a365ec0e342e86e3829cb74b6"
            } else {
                $flags += " -X $pkg.trustedPublishers=$publisherPin"
            }
            $priorOS, $priorArch, $priorCgo = $env:GOOS, $env:GOARCH, $env:CGO_ENABLED
            Push-Location (Join-Path $PSScriptRoot '..')
            try {
                $env:GOOS = 'windows'
                $env:GOARCH = 'amd64'
                $env:CGO_ENABLED = '0'
                Invoke-Cli 'go' @('test', '-c', '-trimpath', "-ldflags=$flags", '-o', $worker, '.')
                if ($label -eq 'B' -and !$Ed25519) {
                    $successorWorker = Join-Path $base 'NewKeyOnlyWorker.exe'
                    $successorFlags = "-X $pkg.currentVersion=1.1.0 -X $pkg.minimumSequence=40 -X $pkg.channel=internal -X $pkg.trustedKeys=$successor -X $pkg.trustedPublishers=$publisherPin"
                    Invoke-Cli 'go' @('test', '-c', '-trimpath', "-ldflags=$successorFlags", '-o', $successorWorker, '.')
                }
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
                $sourceRoot=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
                $panelSources=(Import-PowerShellDataFile (Join-Path $sourceRoot 'desktop/Sources.psd1')).Updater |
                    ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $sourceRoot $_)).Path }
                $handoffSource = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\desktop\DesktopInstallHandoff.cs')).Path
                $leaseSource = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\desktop\DesktopUpdateLease.cs')).Path
                Invoke-Cli $csc (@('/nologo', '/platform:x64', '/target:winexe', '/define:CHEZHI_DESKTOP_HANDOFF',
                    "/out:$ui", '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Web.Extensions.dll',
                    $handoffSource, $leaseSource, (Join-Path $PSScriptRoot 'UpdatePanelFixture.cs'), $uiStamp) + $panelSources)
            }
        }
        if ($NativeCore) {
            $stamp = Join-Path $base 'UpdateBuildInfo.signed-fixture.cs'
            $helperPin = (Get-FileHash -LiteralPath $worker).Hash
            "internal static class UpdateBuildInfo { internal const string Version = ""$version""; internal const string HelperHash = ""$helperPin""; }" |
                Set-Content -LiteralPath $stamp -Encoding UTF8
            $defines += @('CHEZHI_LICENSED_TEST', 'CHEZHI_UPDATE_PREVIEW', 'CHEZHI_DESKTOP_HANDOFF',
                'CHEZHI_UPDATE_NATIVE_PROBE', 'NATIVE_CORE_UPGRADE_FIXTURE')
            $args += @('/main:VelopackFixture', '/r:System.ServiceProcess.dll', '/r:System.Management.dll',
                "/resource:$NativeCore,Chezhi.AuthCore", $generatedProgram, $stamp)
            $shared=(Import-PowerShellDataFile (Join-Path $repo 'desktop/Sources.psd1')).Shared
            # CredentialStore is already part of the upgrade probe.
            $args += ($shared | Where-Object { $_ -ne 'CredentialStore.cs' } | ForEach-Object { Join-Path $repo $_ })
            $args += ((Import-PowerShellDataFile (Join-Path $repo 'desktop/Sources.psd1')).Updater + @('updater/desktop/DesktopInstallHandoff.cs')) |
                ForEach-Object { Join-Path $repo $_ }
        }
        if ($defines.Count) { $args += ('/define:' + ($defines -join ',')) }
        Invoke-Cli $csc $args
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
    $setupA = Get-Setup $a
    $setupB = Get-Setup $b
    if ($SignedHandoffFixture -and !$Ed25519) {
        $setupA = Copy-SignedSetup $setupA (Join-Path $base 'signed-A.exe') $certificate
        $setupB = Copy-SignedSetup (Get-Setup $b) (Join-Path $base 'signed-B.exe') $certificate
    }
    Invoke-Cli $TransactionDriver @($base, 'bundle', 'extract')
    # Unique product id and path keep this fixture independent of real CheZhi.
    Invoke-Installer $setupA @('--silent', '--installto', $root)
    $registeredRoot = (Get-ItemProperty -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$identity" -Name InstallLocation).InstallLocation
    if ([IO.Path]::GetFullPath($registeredRoot).TrimEnd('\') -ine $root.TrimEnd('\')) {
        throw 'Velopack did not register the selected install directory.'
    }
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
        try {
            $env:CHEZHI_HANDOFF_TRUST = if ($Ed25519) { 'ed25519' } else { 'authenticode' }
            $env:CHEZHI_HANDOFF_SETUP = $setupB
            $env:CHEZHI_HANDOFF_PUBLISHER = $publisherPin
            $env:CHEZHI_HANDOFF_REFERENCE = Get-FullPackage $b
            $env:CHEZHI_HANDOFF_BASE = $base
            Invoke-Cli $SignedHandoffFixture @('-test.run', '^TestSignedVelopackInstallHandoff$', '-test.v')
            if ($Ed25519) {
                Invoke-Installer (Join-Path $root 'Update.exe') @('apply', '--norestart', '--package', (Get-FullPackage $a))
                Invoke-Fixture 0
                $env:CHEZHI_M10B_FIXTURE_FAIL_B = '1'
                Invoke-Cli $SignedHandoffFixture @('-test.run', '^TestSignedVelopackInstallHandoff$', '-test.v')
            }
        } finally {
                $env:CHEZHI_M10B_FIXTURE_FAIL_B = '0'
            Remove-Item Env:CHEZHI_HANDOFF_TRUST, Env:CHEZHI_HANDOFF_SETUP, Env:CHEZHI_HANDOFF_PUBLISHER, Env:CHEZHI_HANDOFF_REFERENCE, Env:CHEZHI_HANDOFF_BASE -ErrorAction SilentlyContinue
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
    if (!$Ed25519) {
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
    }
    if ((Read-Health 'A') -ne $original -or (Get-FileHash -LiteralPath (Join-Path $data 'fixture.dpapi')).Hash -ne $cipher) {
        throw 'Rollback changed DPAPI identity or ciphertext'
    }
    Invoke-WorkerAssay 'restored'
    if ($workerFixtureRunner) { Invoke-WorkerAssay 'new-key-only' }
    if ($PostgresFixtureServer) {
        New-Item -ItemType File -Path (Join-Path $serverDir 'finish') | Out-Null
        if (!$server.WaitForExit(30000)) { throw 'PostgreSQL fixture did not finish' }
        $proof = @(Get-Content -LiteralPath $postgresFixtureLog)
        $proof | Select-Object -Last 20
        if ($server.ExitCode -ne 0 -or !($proof -match 'FIXTURE_REAL_POSTGRES_SINGLE_BINDING_PASS')) {
            throw 'PostgreSQL licensing fixture did not confirm upgrade and rollback binding integrity'
        }
    }
    if ($SdkFixtureBin) {
        Write-Output 'FIXTURE_SDK_DPAPI_AND_DEVICE_ACROSS_INSTALL_AND_ROLLBACK_PASS'
        Write-Output 'FIXTURE_CREDENTIAL_STORE_DPAPI_AND_CHANNEL_ACROSS_INSTALL_AND_ROLLBACK_PASS'
    }
    if ($NativeCore) { Write-Output 'FIXTURE_SIGNED_INSTALL_UPGRADE_ROLLBACK_LICENSED_WINDOW_PASS' }
    if ($Ed25519) { Write-Output 'FIXTURE_ED25519_POSTGRES_CONFIG_AND_ROLLBACK_PASS' }
    if ($ArtifactRoot) {
        Export-FixtureArtifacts ([ordered]@{
            'Setup-A.exe' = $setupA
            'Setup-B.exe' = $setupB
            'Full-A.nupkg' = Get-FullPackage $a
            'Full-B.nupkg' = Get-FullPackage $b
            'fixture-publisher.cer' = $certificateFile
            'SdkTestServer.exe' = Join-Path $SdkFixtureBin 'SdkTestServer.exe'
        }) $certificate
    }
    Write-Output "FIXTURE_EVIDENCE $base"
} finally {
    if ($certificate) {
        Remove-Item -LiteralPath ("Cert:\LocalMachine\Root\" + $certificate.Thumbprint) -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath ("Cert:\CurrentUser\My\" + $certificate.Thumbprint) -DeleteKey -ErrorAction SilentlyContinue
    }
    if ($server) { if (!$server.HasExited) { $server.Kill(); $server.WaitForExit(5000) | Out-Null }; $server.Dispose() }
    Remove-Item Env:CHEZHI_M10B_FIXTURE_DATA, Env:CHEZHI_M10B_FIXTURE_FAIL_B, Env:CHEZHI_M10B_PG_FIXTURE_DIR -ErrorAction SilentlyContinue
}
