# Compile-only source check, with deliberately unusable trust configuration.
# The optional hosted native probe embeds only the core built from this checkout.
[CmdletBinding()]
param(
    [string]$VelopackAssemblyPath,
    [string]$NewtonsoftAssemblyPath,
    [switch]$HostedSourceCoreProbe,
    [string]$UpdateSurfaceEvidence,
    [string]$ManualRollbackBaseline
)
$ErrorActionPreference='Stop'
if ($ManualRollbackBaseline -and !$UpdateSurfaceEvidence) { throw 'Manual rollback baseline requires the isolated update surface fixture.' }
$root=(Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$temp=Join-Path ([IO.Path]::GetTempPath()) ('chezhi-license-compile-'+[Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $temp)
# Parallel negative process probes only. Never send exact restore or an
# empty argument vector to the production-shaped executable.
function Test-DeniedProcessBatch {
    param([string]$Binary,[object[]]$Cases)
    $children=[System.Collections.Generic.List[object]]::new()
    try {
        foreach ($case in $Cases) {
            $opts=@{FilePath=$Binary;PassThru=$true}
            if ($case.arg.Length -gt 0) { $opts.ArgumentList=$case.arg }
            $child=Start-Process @opts
            $children.Add(@{process=$child;expected=$case.code;label=$case.label})
        }
        foreach ($entry in $children) {
            if (-not $entry.process.WaitForExit(10000)) { throw "Denial probe timed out: $($entry.label)" }
            if ($entry.process.ExitCode -ne $entry.expected) { throw "Unexpected denial result: $($entry.label), code $($entry.process.ExitCode)" }
        }
    } finally {
        foreach ($entry in $children) {
            try {
                if (-not $entry.process.HasExited) {
                    $entry.process.Kill()
                    if (-not $entry.process.WaitForExit(5000)) { throw 'Probe termination not confirmed' }
                }
            } finally { $entry.process.Dispose() }
        }
    }
}
try {
    $trust=Join-Path $temp 'CandidateTrust.cs'
    @'
internal static class CandidateTrust {
    internal static readonly string Origin="https://compile-only.invalid";
    internal const bool SignedDecision=false;
    internal const bool DeploymentScopedStorage=false;
    internal static readonly byte[] DllHash=new byte[32], Scope=new byte[32], SigningKey=new byte[32], CA=null;
}
'@ | Set-Content -LiteralPath $trust -Encoding UTF8
    $csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $refs=@('/r:System.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll','/r:System.ServiceProcess.dll','/r:System.Management.dll','/r:System.Security.dll')
    $inputsManifest=Import-PowerShellDataFile (Join-Path $root 'desktop/Sources.psd1')
    # A newly split file must be listed explicitly, never globbed into a build.
    $listed=@($inputsManifest.Shared + $inputsManifest.Licensed + $inputsManifest.ManualInstaller + $inputsManifest.Updater)
    if (($listed | Sort-Object -Unique).Count -ne $listed.Count) { throw 'Duplicate compiler input in desktop/Sources.psd1' }
    foreach ($folder in @('desktop','licensing','updater/desktop')) {
        $expected=@($listed | Where-Object { $_ -like "$folder/*" })
        $actual=@(Get-ChildItem -LiteralPath (Join-Path $root $folder) -Filter '*.cs' -File |
            Where-Object { $folder -eq 'desktop' -or $_.Name -notlike '*Smoke.cs' } |
            ForEach-Object { "$folder/$($_.Name)" })
        if ($folder -eq 'updater/desktop') {
            # Handoff and health files depend on the packaging mode.
            $expected += @('updater/desktop/DesktopInstallHandoff.cs','updater/desktop/DesktopUpdateLease.cs',
                'updater/desktop/DesktopUpdateHealth.cs')
        }
        $mismatch=Compare-Object -ReferenceObject $expected -DifferenceObject $actual -CaseSensitive
        if ($mismatch) { throw "Compiler inputs differ from desktop/Sources.psd1 in $folder ($($mismatch.InputObject -join ', '))" }
    }
    $uxProbe=Join-Path $temp 'DesktopExperienceSmoke.exe'
    $uxSources=(@('Program.cs') + $inputsManifest.Shared + @('scripts/DesktopExperienceSmoke.cs','updater/desktop/DesktopUpdateHealth.cs')) |
        ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    & $csc /nologo /target:exe /platform:x64 /main:DesktopExperienceSmoke "/out:$uxProbe" $refs $uxSources
    if ($LASTEXITCODE) { throw 'Desktop experience probe compilation failed' }
    & $uxProbe (Join-Path $temp 'isolated-empty-account') --service-recovery-fixture
    if ($LASTEXITCODE) { throw "Service recovery fixture failed ($LASTEXITCODE)" }
    & $uxProbe (Join-Path $temp 'isolated-empty-account') --ui-stress-fixture
    if ($LASTEXITCODE) { throw "UI resource stress fixture failed ($LASTEXITCODE)" }
    & $uxProbe (Join-Path $temp 'isolated-empty-account')
    if ($LASTEXITCODE) { throw "Desktop experience probe failed ($LASTEXITCODE)" }

    $sources=(@('Program.cs') + $inputsManifest.Shared + $inputsManifest.Licensed) | ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    # The reusable UI must compile without Program, the license gate or the updater.
    $uiFiles=@('ThemeManager','WindowThemePalette','DesktopTheme','ControlDrawing','ButtonLayout','ResponsiveLayout','Controls',
        'WorkspaceControls','ThroughputGraph','PageControls','DialogUI','DesktopPreferences','PreferencesPage') |
        ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root ("desktop/$_.cs"))).Path }
    $uiLibrary=Join-Path $temp 'desktop-ui.dll'
    & $csc /nologo /target:library /r:System.Drawing.dll /r:System.Windows.Forms.dll "/out:$uiLibrary" $uiFiles
    if ($LASTEXITCODE) { throw 'Standalone desktop controls compile failed' }
    Write-Host 'PASS independent desktop controls and preferences page compile'
    $layoutProbe=Join-Path $temp 'layout.exe'
    & $csc /nologo /target:exe /r:System.Drawing.dll "/out:$layoutProbe" (Join-Path $root 'desktop/ResponsiveLayout.cs') (Join-Path $root 'desktop/DesktopTheme.cs') (Join-Path $PSScriptRoot 'DesktopLayoutSmoke.cs')
    if ($LASTEXITCODE) { throw 'Layout test compile failed' }
    & $layoutProbe
    if ($LASTEXITCODE) { throw 'Desktop layout regression' }
    $policyProbe=Join-Path $temp 'desktop-policy.exe'
    $policyFiles=@('ConnectionStates.cs','desktop/ConnectionRecovery.cs','desktop/NetworkEvidence.cs','desktop/NetworkSampler.cs',
        'desktop/NetworkChangeMonitor.cs',
        'desktop/NetworkReport.cs',
        'desktop/WindowsNetworkProbe.cs','desktop/NetworkDiagnostics.cs',
        'desktop/IdleEnvironmentMonitor.cs','desktop/LicenseReview.cs','licensing/AuthorizationState.cs','licensing/LicenseRenewalSchedule.cs',
        'scripts/DesktopPolicySmoke.cs') | ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    & $csc /nologo /target:exe /define:CHEZHI_LICENSED "/out:$policyProbe" $policyFiles
    if ($LASTEXITCODE) { throw 'Independent desktop policies failed to compile' }
    & $policyProbe
    if ($LASTEXITCODE) { throw 'Desktop policy regression' }
    $endurance=Join-Path $temp 'endurance.exe'
    $enduranceFiles=@('ConnectionStates.cs','desktop/OperationCoordinator.cs','desktop/ConnectionRecovery.cs',
        'desktop/SessionDiagnostics.cs','desktop/DiagnosticReport.cs','desktop/DesktopPreferences.cs','desktop/NotificationCenter.cs','desktop/ConnectionController.cs','desktop/InstallCoordinator.cs','scripts/DesktopEnduranceSmoke.cs') |
        ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    & $csc /nologo /target:exe "/out:$endurance" $enduranceFiles
    if ($LASTEXITCODE) { throw 'Desktop endurance probe failed to compile' }
    & $endurance
    if ($LASTEXITCODE) { throw 'Desktop endurance regression' }
    $workflowProbe=Join-Path $temp 'desktop-workflow.exe'
    $workflowFiles=@('ConnectionStates.cs','desktop/IdleEnvironmentMonitor.cs','desktop/ConnectionPreflight.cs',
        'desktop/LicenseManagement.cs','desktop/ServiceProcessMonitor.cs','desktop/ServiceTransactionController.cs',
        'desktop/OperationCoordinator.cs','ServiceJournal.cs','CredentialStore.cs','scripts/DesktopWorkflowSmoke.cs') |
        ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    & $csc /nologo /target:exe /r:System.Security.dll /r:System.Web.Extensions.dll /define:CHEZHI_LICENSED,CHEZHI_UPDATE_INSTALL "/out:$workflowProbe" $workflowFiles
    if ($LASTEXITCODE) { throw 'Independent desktop workflows failed to compile' }
    & $workflowProbe
    if ($LASTEXITCODE) { throw 'Desktop workflow regression' }
    $panelProbe=Join-Path $temp 'retention.exe'
    $panelFiles=@('updater/desktop/UpdateProtocol.cs','updater/desktop/UpdatePanel.cs','scripts/UpdateRetentionSmoke.cs') |
        ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    & $csc /nologo /target:exe /define:CHEZHI_DESKTOP_HANDOFF,CHEZHI_PUBLIC_FIRST_INSTALL "/out:$panelProbe" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll $panelFiles
    if ($LASTEXITCODE) { throw 'Update retention fixture compile failed' }
    & $panelProbe
    if ($LASTEXITCODE) { throw 'Update retention regression' }
    $themedPanel=Join-Path $temp 'retention-themed.exe'
    & $csc /nologo /target:exe /define:CHEZHI_LICENSED,CHEZHI_DESKTOP_HANDOFF,CHEZHI_PUBLIC_FIRST_INSTALL "/out:$themedPanel" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll $panelFiles $uiFiles
    if ($LASTEXITCODE) { throw 'Themed update panel fixture compile failed' }
    & $themedPanel
    if ($LASTEXITCODE) { throw 'Themed update panel regression' }
    Write-Host 'UPDATE_DIALOG_LAYOUT_PASS'
    $settingsFiles=@('ConnectionStates.cs','desktop/DesktopPreferences.cs','desktop/SettingsController.cs','desktop/PreferenceStore.cs',
        'desktop/TrafficCounters.cs','desktop/OperationView.cs','desktop/WindowLifetime.cs',
        'scripts/DesktopSettingsSmoke.cs') | ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    foreach ($flavor in @('STANDARD','CHEZHI_PUBLIC_FIRST_INSTALL')) {
        $settingsProbe=Join-Path $temp ("settings-$flavor.exe")
        & $csc /nologo /target:exe "/define:$flavor" "/out:$settingsProbe" $settingsFiles
        if ($LASTEXITCODE) { throw "Settings policy compile failed ($flavor)" }
        & $settingsProbe
        if ($LASTEXITCODE) { throw "Settings policy regression ($flavor)" }
    }
    $registryProbe=Join-Path $temp 'settings-registry.exe'
    & $csc /nologo /target:exe /main:DesktopRegistrySmoke "/out:$registryProbe" $settingsFiles (Join-Path $PSScriptRoot 'DesktopRegistrySmoke.cs')
    if ($LASTEXITCODE) { throw 'Settings registry fixture compile failed' }
    & $registryProbe
    if ($LASTEXITCODE) { throw 'Settings crash recovery regression' }
    $trafficProbe=Join-Path $temp 'traffic.exe'
    & $csc /nologo /target:exe "/out:$trafficProbe" (Join-Path $root 'desktop/TrafficCounters.cs') (Join-Path $PSScriptRoot 'TrafficCountersSmoke.cs')
    if ($LASTEXITCODE) { throw 'Traffic policy test compile failed' }
    & $trafficProbe
    if ($LASTEXITCODE) { throw 'Traffic policy regression' }
    $exe=Join-Path $temp 'compile-only.exe'
    & $csc /nologo /target:winexe /platform:x64 /define:CHEZHI_LICENSED "/out:$exe" $refs $sources $trust
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $exe)) { throw 'Licensed candidate source compile failed' }
    $scopedTrust=Join-Path $temp 'ScopedCandidateTrust.cs'
    (Get-Content -LiteralPath $trust -Raw).Replace('DeploymentScopedStorage=false','DeploymentScopedStorage=true') |
        Set-Content -LiteralPath $scopedTrust -Encoding UTF8
    $scoped=Join-Path $temp 'scoped-compile-only.exe'
    & $csc /nologo /target:winexe /platform:x64 /define:CHEZHI_LICENSED "/out:$scoped" $refs $sources $scopedTrust
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $scoped)) { throw 'Deployment-scoped candidate compile failed' }
    Write-Host 'PASS legacy and deployment-scoped candidate compile'
    $previewTrust=Join-Path $temp 'UpdateTrust.cs'
    'internal static class UpdateBuildInfo { internal const string Version = "1.2.0"; internal static readonly string HelperHash = new string(''0'',64); }' |
        Set-Content -LiteralPath $previewTrust -Encoding UTF8
    $preview=Join-Path $temp 'update-preview-compile-only.exe'
    $updateSource=$inputsManifest.Updater | ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    & $csc /nologo /target:winexe /platform:x64 /define:CHEZHI_LICENSED,CHEZHI_UPDATE_PREVIEW "/out:$preview" $refs $sources $trust $updateSource $previewTrust
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $preview)) { throw 'Licensed update preview compile failed' }
    Write-Host 'PASS .NET Framework licensed WinForms update preview compile'
    # Keep protocol, helper and release decisions independent of the WinForms host.
    $handoffFixture=@('updater/desktop/DesktopUpdateLease.cs','updater/desktop/DesktopInstallHandoff.cs') |
        ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $root $_)).Path }
    $releaseSmoke=Join-Path $temp 'release-smoke.exe'
    $releaseSources=@('licensing/AuthorizationState.cs','licensing/LicenseDisplay.cs',
        'updater/desktop/ManualInstallPolicy.cs','updater/desktop/ManualTransaction.cs',
        'desktop/WindowLifetime.cs','desktop/UpdateCoordinator.cs','desktop/InstallCoordinator.cs','desktop/UpdateHistory.cs','desktop/SettingsController.cs','desktop/PreferenceStore.cs','desktop/DesktopPreferences.cs','desktop/TrafficCounters.cs',
        'scripts/DesktopReleaseSmoke.cs') |
        ForEach-Object { Join-Path $root $_ }
    $updateCore=$updateSource | Where-Object { (Split-Path $_ -Leaf) -ne 'UpdatePanel.cs' }
    & $csc /nologo /define:CHEZHI_LICENSED,CHEZHI_UPDATE_PREVIEW,CHEZHI_DESKTOP_HANDOFF "/out:$releaseSmoke" /r:System.Web.Extensions.dll $releaseSources $updateCore $previewTrust $handoffFixture
    if ($LASTEXITCODE) { throw 'Independent release modules failed to compile' }
    & $releaseSmoke
    if ($LASTEXITCODE) { throw 'Release module regression' }
    $policySmoke=Join-Path $temp 'update-policy-smoke.exe'
    $policySource=Join-Path $root 'updater/desktop/UpdatePolicySmoke.cs'
    & $csc /nologo /target:exe /platform:x64 "/out:$policySmoke" $refs $updateSource $previewTrust $policySource
    if ($LASTEXITCODE -ne 0) { throw 'Update policy fixture compile failed' }
    & $policySmoke
    if ($LASTEXITCODE -ne 0) { throw 'Update policy expiry fixture failed' }
    # These exact paths must return before any service/network/core access.
    # Do not invoke restore or general startup in the resource-less fixture.
    foreach ($test in @(@{arg='--admin-prepare';code=28},@{arg='--not-a-supported-command';code=2},@{arg='--self-test-license-boundary';code=2},@{arg='--self-test-core';code=2})) {
        $p=Start-Process -FilePath $exe -ArgumentList $test.arg -PassThru
        try {
            if (-not $p.WaitForExit(5000)) { $p.Kill(); throw 'Candidate CLI probe timed out' }
            if ($p.ExitCode -ne $test.code) { throw "Unexpected candidate CLI exit: $($p.ExitCode)" }
        } finally { $p.Dispose() }
    }
    $negativeCases=@(
        @{arg='--admin-prepare';code=28;label='exact prepare'},
        @{arg='--admin-prepare';code=28;label='duplicate prepare'},
        @{arg='--admin-prepare unexpected';code=2;label='extra argument'},
        @{arg='--ADMIN-PREPARE';code=2;label='case variant'},
        @{arg='--admin-restore unexpected';code=2;label='malformed restore'},
        @{arg='--self-test-service-gate invalid';code=2;label='legacy gate command'},
        @{arg='--self-test-stub';code=2;label='legacy stub'}
    )
    Test-DeniedProcessBatch -Binary $exe -Cases ($negativeCases + @(
        @{arg='--admin-prepare not-a-journal-id S-1-5-18';code=28;label='invalid prepare journal binding'}
    ))
    Write-Host 'PASS licensed candidate x64 compile, privileged prepare and self-test denial; concurrent negative CLI probes'
    if ($VelopackAssemblyPath -or $NewtonsoftAssemblyPath) {
        if (!$VelopackAssemblyPath -or !$NewtonsoftAssemblyPath) { throw 'Both pinned runtime assemblies are required' }
        $velo=(Copy-Item -LiteralPath $VelopackAssemblyPath -Destination (Join-Path $temp 'Velopack.dll') -PassThru).FullName
        $json=(Copy-Item -LiteralPath $NewtonsoftAssemblyPath -Destination (Join-Path $temp 'Newtonsoft.Json.dll') -PassThru).FullName
        if ((Get-FileHash -LiteralPath $velo).Hash -ne '56CE5247B40CA20F6EBFFA7CB388FB847BD666BA778D85B7494FD8F10F263E17' -or
            (Get-FileHash -LiteralPath $json).Hash -ne 'E0C40CFC6AA59C6DCA061D5054FAA9DD6EC8C8F1E626E34B713C157A9EB202B3') {
            throw 'Runtime assembly digest mismatch'
        }
        $installerCandidate=Join-Path $temp 'installer-compile-only.exe'
        $leaseSource=Join-Path $root 'updater/desktop/DesktopUpdateLease.cs'
        $healthSource=Join-Path $root 'updater/desktop/DesktopUpdateHealth.cs'
        $handoffSource=Join-Path $root 'updater/desktop/DesktopInstallHandoff.cs'
        & $csc /nologo /target:winexe /platform:x64 /define:CHEZHI_LICENSED,CHEZHI_UPDATE_PREVIEW,CHEZHI_VELOPACK,CHEZHI_UPDATE_INSTALL,CHEZHI_DESKTOP_HANDOFF "/out:$installerCandidate" "/r:$velo" "/r:$json" $refs $sources $trust $updateSource $previewTrust $leaseSource $healthSource $handoffSource
        if ($LASTEXITCODE -ne 0) { throw 'Licensed Velopack startup compile failed' }
        Test-DeniedProcessBatch -Binary $installerCandidate -Cases ($negativeCases + @(
            @{arg='--admin-prepare not-a-journal-id S-1-5-18';code=28;label='invalid prepare journal binding'},
            @{arg='--chezhi-update-health abc';code=2;label='malformed startup receipt nonce'},
            @{arg='--veloapp-install 1.0.0';code=0;label='Velopack install lifecycle exit'},
            @{arg='--veloapp-updated 1.1.0';code=0;label='Velopack update lifecycle exit'}
        ))
        Write-Host 'PASS licensed candidate Velopack lifecycle hooks and CLI boundary'
    }
    $fixture=Join-Path $temp 'negative-ui-fixture.exe'
    $publicCompileTrust = Join-Path $temp 'PublicCompileTrust.cs'
    'internal static class UpdateBuildInfo { internal const string Version = "1.2.0"; internal static readonly string HelperHash = new string(''0'',64); internal static readonly bool PublicUpdatesConfigured = true; }' |
        Set-Content -LiteralPath $publicCompileTrust -Encoding UTF8
    $publicCompile = Join-Path $temp 'public-compile-only.exe'
    & $csc /nologo /target:winexe /platform:x64 /define:CHEZHI_LICENSED,CHEZHI_UPDATE_PREVIEW,CHEZHI_DESKTOP_HANDOFF,CHEZHI_PUBLIC_FIRST_INSTALL "/out:$publicCompile" $refs $sources $trust $updateSource $publicCompileTrust $handoffFixture
    if ($LASTEXITCODE) { throw 'Public desktop compile failed' }
    Write-Host 'PASS public desktop update UI compile (synthetic trust)'
    $fixtureSources = $sources
    $fixtureDefines = 'CHEZHI_LICENSED,CHEZHI_LICENSED_TEST,CHEZHI_UPDATE_PREVIEW,CHEZHI_DESKTOP_HANDOFF'
    $fixtureResources = @()
    if ($HostedSourceCoreProbe) {
        if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
            throw 'The source-core update probe requires an isolated GitHub-hosted runner.'
        }
        $core = (Resolve-Path -LiteralPath (Join-Path $root 'build-core/认证核心-源码重建.exe')).Path
        $coreHash = (Get-FileHash -LiteralPath $core -Algorithm SHA256).Hash
        $original = Join-Path $root 'Program.cs'
        $program = Get-Content -LiteralPath $original -Raw -Encoding UTF8
        $pattern = 'private const string CoreHash = "[0-9A-Fa-f]{64}";'
        if ([regex]::Matches($program, $pattern).Count -ne 1) { throw 'Cannot locate the embedded core digest.' }
        $program = [regex]::Replace($program, $pattern, ('private const string CoreHash = "' + $coreHash + '";'))
        $generated = Join-Path $temp 'Program.native-probe.cs'
        Set-Content -LiteralPath $generated -Value $program -Encoding UTF8
        $fixtureSources = @($sources | Where-Object { $_ -cne $original }) + @($generated)
        $fixtureDefines += ',CHEZHI_UPDATE_NATIVE_PROBE'
        $fixtureResources = @("/resource:$core,Chezhi.AuthCore")
    }
    & $csc /nologo /target:winexe /platform:x64 "/define:$fixtureDefines" "/out:$fixture" $refs $fixtureSources $fixtureResources $trust $updateSource $previewTrust $handoffFixture
    if ($LASTEXITCODE -ne 0) { throw 'Negative-only licensed UI fixture compile failed' }
    Test-DeniedProcessBatch -Binary $fixture -Cases ($negativeCases+@(
        @{arg='--admin-restore';code=2;label='fixture restore forbidden'},
        @{arg='';code=2;label='fixture production startup forbidden'},
        @{arg='--self-test-ui';code=2;label='fixture legacy UI forbidden'},
        @{arg='--self-test-license-boundary unexpected';code=2;label='malformed fixture entry'}
    ))
    Write-Host 'PASS isolated negative fixture entrypoint allowlist and concurrent denial'
    $p=Start-Process -FilePath $fixture -ArgumentList '--self-test-license-boundary' -PassThru
    try {
        if (-not $p.WaitForExit(30000)) { $p.Kill(); throw 'Licensed UI negative fixture timed out' }
        if ($p.ExitCode -ne 0) { throw "Licensed UI negative fixture failed: $($p.ExitCode)" }
    } finally { $p.Dispose() }
    Write-Host 'PASS licensed negative-only UI/core admission, active-session update refusal, cancellation, restore availability, tray and disposal (no service/network changes)'
    if ($HostedSourceCoreProbe) { Write-Host 'FIXTURE_LICENSED_NATIVE_CORE_UPDATE_REFUSAL_GRACEFUL_STOP_PASS' }
    # Standalone journal fixture cannot call the production service helper.
    $journalSources=@('ServiceJournal.cs','CredentialStore.cs','licensing/JournalProcessSmoke.cs') | ForEach-Object {(Resolve-Path -LiteralPath (Join-Path $root $_)).Path}
    $journalExe=Join-Path $temp 'journal-process-smoke.exe'
    & $csc /nologo /target:exe /platform:x64 /define:CHEZHI_JOURNAL_PROCESS_TEST "/out:$journalExe" /r:System.dll /r:System.Core.dll /r:System.Security.dll /r:System.Web.Extensions.dll $journalSources
    if ($LASTEXITCODE -ne 0) { throw 'Journal process fixture compilation failed' }
    $journalStart=[Diagnostics.ProcessStartInfo]::new($journalExe)
    $journalStart.UseShellExecute=$false
    $journalStart.CreateNoWindow=$true
    $p=[Diagnostics.Process]::Start($journalStart)
    try {
        if (-not $p.WaitForExit(45000)) { $p.Kill(); [void]$p.WaitForExit(5000); throw 'Journal process fixture timed out' }
        if ($p.ExitCode -ne 0) { throw "Journal process fixture failed: $($p.ExitCode)" }
    } finally { $p.Dispose() }
    Write-Host 'PASS isolated cross-process journal regression'
    $helper = Join-Path $temp 'CheZhi.Update.exe'
    $updateFixture = Join-Path $root 'updater/fixture'
    & $csc /nologo /platform:x64 "/out:$helper" (Join-Path $updateFixture 'PublicManualStub.cs')
    if ($LASTEXITCODE) { throw 'Isolated transfer helper compile failed.' }
    $pin = (Get-FileHash -LiteralPath $helper).Hash
    $publicTrust = Join-Path $temp 'PublicUpdateTrust.cs'
    "internal static class UpdateBuildInfo { internal const string Version = ""1.0.8"", HelperHash = ""$pin""; internal const bool PublicUpdatesConfigured = true; }" |
        Set-Content -LiteralPath $publicTrust -Encoding utf8
    $surface = Join-Path $temp 'update-surfaces.exe'
    $manualSources=$inputsManifest.ManualInstaller |
        ForEach-Object { (Join-Path $root $_) }
    & $csc /nologo /platform:x64 /main:UpdateSurfaceFixture /define:CHEZHI_LICENSED,CHEZHI_LICENSED_TEST,CHEZHI_UPDATE_PREVIEW,CHEZHI_DESKTOP_HANDOFF,CHEZHI_PUBLIC_FIRST_INSTALL `
        "/out:$surface" "/win32manifest:$(Join-Path $root 'app.manifest')" "/win32icon:$(Join-Path $root 'chezhi.ico')" /r:System.Xml.dll $refs $sources $trust `
        $updateSource $handoffFixture $manualSources $publicTrust (Join-Path $updateFixture 'UpdateSurfaceFixture.cs')
    if ($LASTEXITCODE) { throw 'Update and installer surface compile failed.' }
    Write-Host 'PASS public installer and rollback surface compile (synthetic trust)'
    if ($UpdateSurfaceEvidence) {
        $evidence = (Resolve-Path -LiteralPath $UpdateSurfaceEvidence).ProviderPath
        if (Get-ChildItem -LiteralPath $evidence -Force) { throw 'Update surface evidence directory must be empty.' }
        $surfaceArguments = @($evidence)
        if ($ManualRollbackBaseline) { $surfaceArguments += (Resolve-Path -LiteralPath $ManualRollbackBaseline).ProviderPath }
        Push-Location -LiteralPath $temp
        try {
            & $surface @surfaceArguments
            if ($LASTEXITCODE) { throw 'Update and installer surface fixture failed.' }
        } finally { Pop-Location }
    }
} finally { Remove-Item -LiteralPath $temp -Recurse -Force }
