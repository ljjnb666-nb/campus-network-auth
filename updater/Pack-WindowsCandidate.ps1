# Package the reviewed licensed candidate. Signing and publication are separate steps.
[CmdletBinding(DefaultParameterSetName='Upgrade')]
param(
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [Parameter(Mandatory)][string]$VpkArchive,
    [Parameter(Mandatory)][string]$Dotnet,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$DotnetSha256,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory, ParameterSetName='Upgrade')][string]$PreviousPackageManifest,
    [Parameter(Mandatory, ParameterSetName='Initial')][switch]$InitialInstall,
    [Parameter(Mandatory, ParameterSetName='PublicInitial')][switch]$PublicFirstInstall,
    [Parameter(Mandatory, ParameterSetName='PublicInitial')][string]$PublicNativeSourceArchive,
    [Parameter(Mandatory, ParameterSetName='PublicInitial')][string]$PublicManagedSdkCheckout,
    [switch]$HostedSourceFixture,
    [switch]$IncludeManualInstaller
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$main = 'CheZhi-LicensedCandidate.exe'
$product = if ($PublicFirstInstall) { 'CheZhiCampusPublic' } else { 'CheZhiCampus' }
if ($PublicFirstInstall -and ($HostedSourceFixture -or !$IncludeManualInstaller)) {
    throw 'Public first-install requires the tracked, guarded manual installer'
}
$source = Get-Item -LiteralPath $CandidateDirectory
if (!$source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Expected the licensed build directory.'
}
function Get-VerifiedFile([string]$Path, [string]$Digest) {
    $item = Get-Item -LiteralPath $Path
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $Digest -notmatch '^[a-fA-F0-9]{64}$' -or
        (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -ne $Digest) {
        throw "File verification failed: $($item.Name)"
    }
    return $item.FullName
}
$manifest = Get-Content -LiteralPath (Join-Path $source.FullName 'candidate-manifest.json') -Raw | ConvertFrom-Json
$version = $manifest.updateVersion
if ($PublicFirstInstall) {
    if ($manifest.publicFirstInstallProduct -cne $product -or $manifest.updateInstall -ne $true -or
        $manifest.publicUpdateChannel -cne 'public-stable' -or $manifest.publicUpdatesConfigured -isnot [bool] -or
        ($manifest.publicUpdatesConfigured -and $manifest.publicUpdateConfigurationSha256 -cnotmatch '\A[0-9A-F]{64}\z') -or
        $manifest.signedDecision -ne $true -or $manifest.deploymentScopedStorage -ne $true) {
        throw 'Expected an isolated public installation candidate with its own updater'
    }
} elseif ($manifest.publicFirstInstallProduct -or $manifest.updateInstall -isnot [bool] -or !$manifest.updateInstall) {
    throw 'Expected an installation-enabled historical product candidate'
}
if ($manifest.status -cne 'NON_RELEASE_CANDIDATE' -or $manifest.velopackVersion -cne '1.2.161' -or
    $version -notmatch '\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z' -or
    $manifest.sourceCommit -cnotmatch '\A[0-9a-f]{40}\z') {
    throw 'Expected an installation-enabled licensed candidate built with Velopack 1.2.161.'
}
if ($HostedSourceFixture) {
    if ($env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
        $manifest.sourceKind -cne 'HOSTED_MUTABLE_FIXTURE' -or $manifest.origin -cne 'https://127.0.0.1:1') {
        throw 'Expected a hosted archive fixture.'
    }
} else {
    $checkout = & git -C $PSScriptRoot rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0 -or $manifest.sourceKind -cne 'TRACKED_CHECKOUT' -or $manifest.sourceCommit -cne $checkout) {
        throw 'Use the same tracked checkout used to build the candidate.'
    }
    $changes = & git --no-optional-locks -C $PSScriptRoot status --porcelain=v1 --untracked-files=no
    if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Packaging checkout contains tracked changes.' }
}
$publicSdk = $null
if ($PublicFirstInstall) {
    $publicSdk = & (Join-Path $PSScriptRoot '../scripts/Assert-PublicFirstInstallSdk.ps1') -NativeSourceArchive $PublicNativeSourceArchive -NativeDll (Join-Path $source.FullName 'chezhi_license_sdk.dll') -DesktopSource $checkout -Version $version
    & (Join-Path $PSScriptRoot '../scripts/Assert-ManagedLicenseSdk.ps1') -SdkCheckout $PublicManagedSdkCheckout -ExpectedSource $publicSdk.managedSdkCommit
    if ($manifest.nativeSdkSourceVerified -ne $true -or $manifest.managedSdkSourceVerified -ne $true -or
        $manifest.nativeSdkSource -cne $publicSdk.nativeSdkCommit -or $manifest.nativeSdkTree -cne $publicSdk.nativeSdkTree -or
        $manifest.sdkSha256 -ine $publicSdk.nativeDllSha256 -or $manifest.managedSdkSource -cne $publicSdk.managedSdkCommit -or
        $manifest.nativeSourceArchiveSha256 -cne $publicSdk.nativeSourceArchiveSha256 -or
        $manifest.publicSdkRegistrySha256 -cne $publicSdk.registrySha256) {
        throw 'Candidate does not bind the registered public SDK sources'
    }
}
$previousRecord = $null
if ($PSCmdlet.ParameterSetName -eq 'Upgrade') {
    $previousFile = Get-Item -LiteralPath $PreviousPackageManifest
    $previous = Get-Content -LiteralPath $previousFile.FullName -Raw | ConvertFrom-Json
    if ((!$HostedSourceFixture -and $previous.classification -ceq 'UNSIGNED_TEST_FIXTURE') -or
        ($HostedSourceFixture -and $previous.classification -cne 'UNSIGNED_TEST_FIXTURE')) {
        throw 'Hosted fixture baselines must not be mixed with ordinary candidates.'
    }
    if ($previous.product -cne $product -or $previous.mainExe -cne $main -or $previous.runtime -cne 'win-x64' -or
        $previous.version -notmatch '\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z') {
        throw 'Invalid previous Windows package identity.'
    }
    if ([version]$version -le [version]$previous.version) {
        throw "Candidate version $version must be newer than previous version $($previous.version)."
    }
    $previousName = "$product-$($previous.version)-full.nupkg"
    $previousPackage = @($previous.files | Where-Object name -CEQ $previousName)
    if ($previousPackage.Count -ne 1) { throw 'Previous manifest must declare exactly one matching full package.' }
    $previousPath = Get-VerifiedFile (Join-Path $previousFile.DirectoryName $previousName) $previousPackage[0].sha256
    Push-Location -LiteralPath $PSScriptRoot
    try {
        go run ./cmd/audit-bundle --full-package $previousPath $previous.version
        if ($LASTEXITCODE -ne 0) { throw 'Previous full package did not match its declared identity.' }
    } finally { Pop-Location }
    $previousRecord = [ordered]@{ version = $previous.version; sha256 = $previousPackage[0].sha256 }
} elseif (!$InitialInstall -and !$PublicFirstInstall) {
    throw 'First-time packaging requires explicit -InitialInstall.'
}
$config = Join-Path $PSScriptRoot '../app.config'
$files = [ordered]@{
    $main = $manifest.exeSha256
    "$main.config" = (Get-FileHash -LiteralPath $config).Hash
    'chezhi_license_sdk.dll' = $manifest.sdkSha256
    'CheZhi.Update.exe' = $manifest.updateHelperSha256
    'Velopack.dll' = '56CE5247B40CA20F6EBFFA7CB388FB847BD666BA778D85B7494FD8F10F263E17'
    'Newtonsoft.Json.dll' = 'E0C40CFC6AA59C6DCA061D5054FAA9DD6EC8C8F1E626E34B713C157A9EB202B3'
}
if ($publicSdk -and $DotnetSha256 -ine '64A0B49BE5CCE1C90C1D980FC195EB851BE503FC6C66A314DF5CCFD06308B0CD') {
    throw 'Public first-install runtime host digest is not the approved .NET 10.0.16 Windows x64 host'
}
$runtime = Get-VerifiedFile $Dotnet $DotnetSha256
$vpkDigest = '2b56ce117f803fc70c103cb423bd040e395e40370f6ff6e10818e9ff9c26a323'
$vpk = Get-VerifiedFile $VpkArchive $vpkDigest
$destination = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw 'Output directory must not already exist.' }
$parent = Split-Path -Parent $destination
$targetStage = $null
$null = [IO.Directory]::CreateDirectory($parent)
$temp = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('chezhi-pack-' + [Guid]::NewGuid().ToString('N')))).FullName
try {
    $stage = (New-Item -ItemType Directory -Path (Join-Path $temp 'app')).FullName
    foreach ($name in $files.Keys) {
        $inputFile = Get-VerifiedFile (Join-Path $source.FullName $name) $files[$name]
        $staged = Join-Path $stage $name
        [IO.File]::Copy($inputFile, $staged)
        $null = Get-VerifiedFile $staged $files[$name]
    }
    if ($publicSdk) {
        $app = [Reflection.Assembly]::ReflectionOnlyLoad([IO.File]::ReadAllBytes((Join-Path $stage $main)))
        $metadata = @($app.GetCustomAttributesData() | Where-Object { $_.AttributeType.FullName -ceq 'System.Reflection.AssemblyMetadataAttribute' })
        foreach ($entry in @{
            SourceCommit = $checkout
            PublicSdkRegistrySHA256 = $publicSdk.registrySha256
        }.GetEnumerator()) {
            $matches = @($metadata | Where-Object {
                $_.ConstructorArguments[0].Value -ceq $entry.Key -and $_.ConstructorArguments[1].Value -ceq $entry.Value
            })
            if ($matches.Count -ne 1) { throw "Executable does not bind $($entry.Key)" }
        }
        if ((Get-FileHash -LiteralPath (Join-Path $stage 'chezhi_license_sdk.dll')).Hash -cne $publicSdk.nativeDllSha256) {
            throw 'Staged public DLL digest mismatch'
        }
    }
    $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $stage $main))
    if ($versionInfo.FileVersion -cne "$version.0" -or $versionInfo.ProductVersion -cne $version) {
        throw 'Packaged executable version differs from the candidate version.'
    }
    $tool = Join-Path $temp 'vpk'
    $archive = Join-Path $temp 'vpk.nupkg'
    [IO.File]::Copy($vpk, $archive)
    $null = Get-VerifiedFile $archive $vpkDigest
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $tool)
    $entry = Join-Path $tool 'tools/net10.0/any/vpk.dll'
    if (!(Test-Path -LiteralPath $entry -PathType Leaf)) { throw 'Vpk entrypoint missing.' }
    $packed = Join-Path $temp 'packed'
    & $runtime $entry pack --packId $product --packVersion $version --packDir $stage --mainExe $main --runtime win-x64 --outputDir $packed
    if ($LASTEXITCODE -ne 0) { throw "Velopack pack failed: exit $LASTEXITCODE" }
    $setups = @(Get-ChildItem -LiteralPath $packed -File -Filter '*-win-Setup.exe')
    $packages = @(Get-ChildItem -LiteralPath $packed -File -Filter '*-full.nupkg')
    if ($setups.Count -ne 1 -or $packages.Count -ne 1) { throw 'Expected one full package and one installer.' }
    Push-Location -LiteralPath $PSScriptRoot
    try {
        [string[]]$auditOptions = @(if ($PublicFirstInstall) { '--public-first-install' })
        go run ./cmd/audit-bundle @auditOptions $setups[0].FullName $packages[0].FullName $version
        if ($LASTEXITCODE -ne 0) { throw 'Setup and full package verification failed.' }
    } finally { Pop-Location }
    $packagedFiles = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $zip = [IO.Compression.ZipFile]::OpenRead($packages[0].FullName)
    try {
        foreach ($entry in $zip.Entries) {
            if (!$entry.Name -or $entry.FullName -cnotlike 'lib/app/*') { continue }
            $stream = $entry.Open()
            try { $actual = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
            finally { $stream.Dispose() }
            $packagedFiles.Add($entry.FullName, $actual)
        }
        foreach ($name in $files.Keys) {
            $path = "lib/app/$name"
            if (!$packagedFiles.ContainsKey($path)) { throw "Missing required package entry: $path" }
            if ($packagedFiles[$path] -ne $files[$name]) { throw "Package entry digest mismatch: $path" }
        }
    } finally { $zip.Dispose() }
    $manual = $null
    $innerSetup = $null
    if ($IncludeManualInstaller) {
        $manual = Join-Path $temp "$product-Manual-Setup.exe"
        $settings = Join-Path $temp 'ManualInstallerBuild.cs'
        $setupLength = $setups[0].Length
        if ($setupLength -le 0 -or $setupLength -gt 512MB) { throw 'The inner Setup is outside the supported size range.' }
        $setupSHA256 = (Get-FileHash -LiteralPath $setups[0].FullName -Algorithm SHA256).Hash
        $innerSetup = [ordered]@{ bytes = $setupLength; sha256 = $setupSHA256 }
        $expectedFiles = foreach ($entry in $files.GetEnumerator()) {
            '        {{ "{0}", "{1}" }},' -f $entry.Key, $entry.Value.ToUpperInvariant()
        }
        @"
using System.Collections.Generic;
internal static class ManualInstallerBuild {
    internal const string Version = "$version";
    internal const long SetupBytes = $($setupLength)L;
    internal const string SetupSHA256 = "$setupSHA256";
    internal static readonly Dictionary<string,string> ExpectedFiles = new Dictionary<string,string> {
$($expectedFiles -join [Environment]::NewLine)
    };
}
"@ | Set-Content -LiteralPath $settings -Encoding utf8
        $csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        [string[]]$manualDefines = @(if ($PublicFirstInstall) { '/define:CHEZHI_PUBLIC_FIRST_INSTALL' })
        $setupLease = [IO.File]::Open($setups[0].FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        try {
        if ($setupLease.Length -ne $setupLength -or (Get-FileHash -InputStream $setupLease -Algorithm SHA256).Hash -cne $setupSHA256) {
            throw 'The inner Setup changed before packaging.'
        }
        $sourceRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
        $manualSources = (Import-PowerShellDataFile (Join-Path $sourceRoot 'desktop/Sources.psd1')).ManualInstaller |
            ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $sourceRoot $_)).Path }
        & $csc @manualDefines /nologo /target:winexe /platform:x64 /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll "/out:$manual" `
            "/win32manifest:$(Join-Path $PSScriptRoot '../app.manifest')" `
            "/win32icon:$(Join-Path $PSScriptRoot '../chezhi.ico')" `
            "/resource:$($setups[0].FullName),VelopackSetup" $settings `
            $manualSources `
            (Join-Path $PSScriptRoot 'desktop/DesktopUpdateLease.cs')
        if ($LASTEXITCODE -ne 0) { throw 'Guarded manual installer build failed.' }
        } finally { $setupLease.Dispose() }
    }
    # Build the complete output beside the destination. Directory.Move is
    # same-volume and refuses to replace an existing destination.
    $targetStage = (New-Item -ItemType Directory -Path (Join-Path $parent ('.chezhi-pack-' + [Guid]::NewGuid().ToString('N')))).FullName
    $publishFiles = @($setups[0].FullName, $packages[0].FullName)
    if ($manual) { $publishFiles += $manual }
    foreach ($file in $publishFiles) {
        $copy = Join-Path $targetStage ([IO.Path]::GetFileName($file))
        [IO.File]::Copy($file, $copy)
        $null = Get-VerifiedFile $copy (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    }
    $record = [ordered]@{
        classification = $(if ($HostedSourceFixture) { 'UNSIGNED_TEST_FIXTURE' } else { 'UNSIGNED_CANDIDATE' })
        product = $product
        version = $version
        sourceCommit = $manifest.sourceCommit
        sourceKind = $manifest.sourceKind
        # Public packaging rechecks registered source inputs. The historical path retains its existing checks.
        managedSdkSourceVerified = [bool]$publicSdk
        nativeSdkSourceVerified = [bool]$publicSdk
        previousPackage = $previousRecord
        runtime = 'win-x64'
        mainExe = $main
        inputs = [ordered]@{
            dotnetHostSha256 = $DotnetSha256.ToLowerInvariant()
            velopackCliSha256 = $vpkDigest
            packagedFileSha256 = $files
        }
        installedFileSha256 = $packagedFiles
        files = @(Get-ChildItem -LiteralPath $targetStage -File | ForEach-Object {
            [ordered]@{ name = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
        })
    }
    if ($publicSdk) {
        $record.publicSdkRegistration = $publicSdk
        $record.publicUpdateChannel = $manifest.publicUpdateChannel
        $record.publicUpdatesConfigured = $manifest.publicUpdatesConfigured
        $record.publicUpdateConfigurationSha256 = $manifest.publicUpdateConfigurationSha256
        $record.publicUpdatesDefaultEnabled = $false
    }
    if ($innerSetup) { $record['manualInnerSetup'] = $innerSetup }
    $record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $targetStage 'package-manifest.json') -Encoding utf8
    [IO.Directory]::Move($targetStage, $destination)
    $targetStage = $null
    Write-Output $destination
} finally {
    if ($targetStage -and (Test-Path -LiteralPath $targetStage)) { Remove-Item -LiteralPath $targetStage -Recurse -ErrorAction Continue }
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ((Split-Path -Parent $resolved).TrimEnd('\') -eq ([IO.Path]::GetTempPath()).TrimEnd('\')) {
        Remove-Item -LiteralPath $resolved -Recurse
    }
}
