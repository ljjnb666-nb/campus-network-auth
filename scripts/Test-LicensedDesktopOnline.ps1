# Hosted CI only. Rebuild pinned public SDK, run a real modal authorization
# window against its temporary TLS fixture, never touch campus service/core.
param([Parameter(Mandatory=$true)][string]$SdkSource)
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Hosted CI fixture only' }
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$sdk=(Resolve-Path -LiteralPath $SdkSource).Path
& (Join-Path $root 'scripts/Assert-ManagedLicenseSdk.ps1') -SdkCheckout $sdk
$wrongPinRejected=$false
try {
    & (Join-Path $root 'scripts/Assert-ManagedLicenseSdk.ps1') -SdkCheckout $sdk -ExpectedSource ('0' * 40)
} catch {
    if ($_.Exception.Message -cne 'Managed SDK source is not the desktop pin') { throw }
    $wrongPinRejected=$true
}
if (!$wrongPinRejected) { throw 'Wrong managed SDK pin was accepted' }

$wrongFlagRejected=$false
$inputs=@{
    CorePath='unused'
    SdkPath='unused'
    SdkSha256=('1' * 64)
    Origin='https://compile-only.invalid'
    Deployment=('2' * 64)
    SigningKey=('3' * 64)
    SourceCommit=(& git -C $root rev-parse HEAD)
    ManagedSdkCheckout=$sdk
    ReviewedManagedSdkSource=(& git -C $sdk rev-parse HEAD)
}
try {
    & (Join-Path $root 'Build-LicensedCandidate.ps1') @inputs -EnableSignedDecision
} catch {
    if ($_.Exception.Message -cne 'Reviewed managed SDK inputs require deployment-scoped storage') { throw }
    $wrongFlagRejected=$true
}
if (!$wrongFlagRejected) { throw 'Managed source accepted without the scoped build flag' }
Write-Host 'PASS wrong managed SDK pin and missing scoped build flag rejected'

$temp=Join-Path $env:RUNNER_TEMP ('desktop-online-'+[Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $temp)
try {
    $unreviewed = Join-Path $temp 'unreviewed-native-input.bin'
    [IO.File]::WriteAllBytes($unreviewed, [byte[]]@(1,2,3))
    $digest = (Get-FileHash -LiteralPath $unreviewed -Algorithm SHA256).Hash
    $inputs.CorePath = $unreviewed
    $inputs.ReviewedCoreSha256 = $digest
    $inputs.SdkPath = $unreviewed
    $inputs.SdkSha256 = $digest
    $nativeRejected = $false
    try {
        & (Join-Path $root 'Build-LicensedCandidate.ps1') @inputs -EnableSignedDecision -UseDeploymentScopedStorage `
            -ReviewedNativeSdkSource '0ddc002026dc411f44924fa60a410fdfb2059240'
    } catch {
        if ($_.Exception.Message -cne 'Native SDK does not match the approved source and digest') { throw }
        $nativeRejected = $true
    }
    if (!$nativeRejected) { throw 'Self-reported native digest was accepted as reviewed' }
    Write-Host 'PASS unreviewed native DLL rejected with a caller-matching digest'
    Push-Location -LiteralPath $sdk
    try {
        $gcc=Get-Command gcc.exe -ErrorAction SilentlyContinue
        if (-not $gcc) {
            $candidate='C:\mingw64\bin\gcc.exe'
            if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) {throw 'x64 MinGW unavailable'}
            $env:PATH=(Split-Path -Parent $candidate)+';'+$env:PATH
            $gcc=Get-Command gcc.exe
        }
        $machine=& $gcc.Source -dumpmachine
        if ($LASTEXITCODE -ne 0 -or $machine -notmatch '^x86_64.*mingw') {throw 'Wrong GCC architecture'}
        $env:GOTOOLCHAIN='local'
        $env:CGO_ENABLED='1';$env:GOOS='windows';$env:GOARCH='amd64';$env:CC=$gcc.Source
        go build -trimpath -buildmode=c-shared -o (Join-Path $temp 'chezhi_license_sdk.dll') ./cmd/windows-license-sdk
        if ($LASTEXITCODE -ne 0) {throw 'SDK build failed'}
        $env:CGO_ENABLED='0'
        go build -tags sdkfixture -trimpath -o (Join-Path $temp 'SdkTestServer.exe') ./cmd/sdk-test-server
        if ($LASTEXITCODE -ne 0) {throw 'Fixture build failed'}
    } finally {Pop-Location}
    $csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $sources=@('AuthorizationState.cs','WindowsDeviceKey.cs','DeviceEnrollment.cs','NativeLicenseClient.cs','LicenseCoordinator.cs','DesktopLicenseGate.cs','LicenseCardStore.cs','LicenseRenewalSchedule.cs','LicenseCardInput.cs','OfflineLicenseStore.cs','DesktopLicenseOnlineSmoke.cs') | ForEach-Object {(Resolve-Path -LiteralPath (Join-Path $root ('licensing/'+$_))).Path}
    $sources+=@('Program.cs','CredentialStore.cs','ConnectionStates.cs','ServiceIdentity.cs','ServiceJournal.cs') | ForEach-Object {(Resolve-Path -LiteralPath (Join-Path $root $_)).Path}
    $exe=Join-Path $temp 'OnlineSmoke.exe'
    & $csc /nologo /target:exe /platform:x64 /main:DesktopLicenseOnlineSmoke /define:CHEZHI_LICENSED,CHEZHI_LICENSE_UI_TEST,CHEZHI_SDK_TEST,CHEZHI_CARD_TEST /r:System.dll /r:System.Core.dll /r:System.Security.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.ServiceProcess.dll /r:System.Management.dll "/out:$exe" $sources
    if ($LASTEXITCODE -ne 0) {throw 'Desktop online fixture compile failed'}
    & (Join-Path $sdk 'sdk/windows/Run-OnlineSmoke.ps1') -Bin $temp
    $transfer=Join-Path $temp 'DesktopOfflineTransferSmoke.exe'
    $transferSources=@('AuthorizationState.cs','WindowsDeviceKey.cs','DeviceEnrollment.cs','NativeLicenseClient.cs','OfflineLicenseStore.cs','DesktopOfflineTransferSmoke.cs') |
        ForEach-Object {(Resolve-Path -LiteralPath (Join-Path $root ('licensing/'+$_))).Path}
    & $csc /nologo /target:exe /platform:x64 /define:CHEZHI_LICENSED,CHEZHI_LICENSE_UI_TEST /r:System.dll /r:System.Core.dll /r:System.Security.dll "/out:$transfer" $transferSources
    if ($LASTEXITCODE -ne 0) {throw 'Desktop offline fixture compile failed'}
    $offline=Join-Path $temp 'offline'
    [void](New-Item -ItemType Directory -Path $offline)
    $dll=Join-Path $temp 'chezhi_license_sdk.dll'
    try {
        & $transfer request $offline $dll
        if ($LASTEXITCODE -ne 0) {throw 'Desktop offline export failed'}
        $env:CHEZHI_OFFLINE_INTEROP_FIXTURE=$offline
        Push-Location -LiteralPath $sdk
        try {
            go test -run '^TestWindowsOfflineInteropFixture$' -count=1 -v ./internal/sdk
            if ($LASTEXITCODE -ne 0) {throw 'Desktop offline fixture signing failed'}
        } finally {Pop-Location}
        foreach($mode in @('import','reopen','denied')) {
            & $transfer $mode $offline $dll
            if ($LASTEXITCODE -ne 0) {throw "Desktop offline $mode failed"}
        }
    } finally {
        Remove-Item Env:CHEZHI_OFFLINE_INTEROP_FIXTURE -ErrorAction SilentlyContinue
        if ((Test-Path -LiteralPath (Join-Path $offline 'slot.bin')) -and
            (Test-Path -LiteralPath (Join-Path $offline 'fingerprint.bin'))) {
            & $transfer cleanup $offline $dll
            if ($LASTEXITCODE -ne 0) {throw 'Desktop offline fixture cleanup failed'}
        }
    }
    & (Join-Path $root 'updater/fixture/Invoke-WithPostgresFixture.ps1') -Action {
        $previousFixture = $env:CHEZHI_WINDOWS_OFFLINE_FIXTURE
        $env:CHEZHI_WINDOWS_OFFLINE_FIXTURE = $exe
        Push-Location -LiteralPath $sdk
        try {
            $log = @(go test -run '^TestPostgresWindowsDesktopOfflineLifecycle$' -count=1 -v ./cmd/chezhi-server)
            $testExit = $LASTEXITCODE
            $log | Write-Host
            if ($testExit -ne 0 -or !($log -match 'POSTGRES_DESKTOP_recover_PASS') -or
                !($log -match 'POSTGRES_DESKTOP_cleanup_PASS')) {
                throw 'Unified PostgreSQL and Windows offline lifecycle did not complete'
            }
        } finally {
            Pop-Location
            $env:CHEZHI_WINDOWS_OFFLINE_FIXTURE = $previousFixture
        }
    }
} finally {Remove-Item -LiteralPath $temp -Recurse -Force}
