# Non-release integration candidate. Requires independently trusted inputs.
# Does not alter the legacy build or the stable desktop executable.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$CorePath,
    [ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ReviewedCoreSha256,
    [Parameter(Mandatory=$true)][string]$SdkPath,
    [Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$SdkSha256,
    [Parameter(Mandatory=$true)][string]$Origin,
    [Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$Deployment,
    [Parameter(Mandatory=$true)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$SigningKey,
    [string]$CaDerPath = '',
    [string]$UpdateHelperPath = '',
    [ValidatePattern('^[0-9a-fA-F]{64}$')][string]$UpdateHelperSha256,
    [ValidatePattern('^(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})$')][string]$UpdateVersion,
    [string]$VelopackAssemblyPath = '',
    [string]$NewtonsoftAssemblyPath = '',
    [ValidatePattern('\A[0-9a-f]{40}\z')][string]$SourceCommit,
    [switch]$HostedSourceFixture,
    [switch]$EnableUpdateInstall,
    [switch]$UseDeploymentScopedStorage,
    [string]$ManagedSdkCheckout,
    [ValidatePattern('\A[0-9a-f]{40}\z')][string]$ReviewedNativeSdkSource,
    [ValidatePattern('\A[0-9a-f]{40}\z')][string]$ReviewedManagedSdkSource,
    [switch]$EnableSignedDecision,
    [switch]$AuthorizationOnlyTrial,
    [switch]$LocalPortableV1,
    [switch]$PublicFirstInstall,
    [string]$PublicNativeSourceArchive,
    [string]$PublicUpdateConfiguration
)
$ErrorActionPreference='Stop'
if ($PublicFirstInstall -and (!$UseDeploymentScopedStorage -or !$EnableSignedDecision -or !$UpdateVersion -or
    $UpdateHelperPath -or $UpdateHelperSha256 -or !$VelopackAssemblyPath -or !$NewtonsoftAssemblyPath -or
    $AuthorizationOnlyTrial -or $HostedSourceFixture)) {
    throw 'Public installation requires a source-built helper and scoped signed licensing'
}
if ($PublicUpdateConfiguration -and !$PublicFirstInstall) { throw 'Public distribution configuration requires public product packaging' }
if ($PublicFirstInstall) { $EnableUpdateInstall = $true }
if ($LocalPortableV1 -and !$AuthorizationOnlyTrial) { throw 'Local portable v1 requires the scoped portable build' }
if ($AuthorizationOnlyTrial -and (!$UseDeploymentScopedStorage -or !$EnableSignedDecision -or
    $HostedSourceFixture -or $UpdateHelperPath -or $UpdateHelperSha256 -or $UpdateVersion -or
    $VelopackAssemblyPath -or $NewtonsoftAssemblyPath -or $EnableUpdateInstall)) {
    throw 'Authorization-only trial requires scoped signed authorization and a portable build without an updater'
}
function Resolve-CleanCandidateSource {
    $root = & git -C $PSScriptRoot rev-parse --show-toplevel
    if ($LASTEXITCODE -ne 0 -or !$root -or (Resolve-Path -LiteralPath $root).Path -ne $PSScriptRoot) {
        throw 'Use a dedicated Git checkout of the candidate source.'
    }
    $sha = & git -C $PSScriptRoot rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0 -or $sha -cnotmatch '\A[0-9a-f]{40}\z') { throw 'Cannot resolve candidate HEAD.' }
    $changes = & git --no-optional-locks -C $PSScriptRoot status --porcelain=v1 --untracked-files=no
    if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Candidate checkout contains tracked changes.' }
    return $sha
}
if ($HostedSourceFixture) {
    if ($env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or -not $SourceCommit -or $Origin -cne 'https://127.0.0.1:1') {
        throw 'Archive fixtures are restricted to the disposable hosted fixture.'
    }
    $actualSource=$SourceCommit
    $sourceKind='HOSTED_MUTABLE_FIXTURE'
} else {
    $actualSource=Resolve-CleanCandidateSource
    if ($SourceCommit -and $actualSource -cne $SourceCommit) { throw 'Requested SourceCommit differs from checkout HEAD.' }
    $sourceKind='TRACKED_CHECKOUT'
}
if ($UseDeploymentScopedStorage) {
    if (!$EnableSignedDecision -or !$SourceCommit -or !$ManagedSdkCheckout -or !$ReviewedManagedSdkSource -or $HostedSourceFixture) {
        throw 'Deployment-scoped build requires signed decisions, reviewed desktop source and pinned managed SDK'
    }
    & (Join-Path $PSScriptRoot 'scripts/Assert-ManagedLicenseSdk.ps1') -SdkCheckout $ManagedSdkCheckout -ExpectedSource $ReviewedManagedSdkSource
} elseif ($ManagedSdkCheckout -or $ReviewedManagedSdkSource) {
    throw 'Reviewed managed SDK inputs require deployment-scoped storage'
}
$uri=$null
if (-not [Uri]::TryCreate($Origin,[UriKind]::Absolute,[ref]$uri) -or $uri.Scheme -cne 'https' -or
    $uri.UserInfo -or $uri.Query -or $uri.Fragment -or $uri.AbsolutePath -ne '/' -or
    [Text.Encoding]::UTF8.GetByteCount($Origin) -gt 2048 -or $Origin -match '[%#\r\n]') { throw 'Invalid HTTPS origin' }
if ($Deployment -match '^0{64}$' -or $SigningKey -match '^0{64}$') { throw 'Invalid trust configuration' }
$core=(Resolve-Path -LiteralPath $CorePath).Path
$sdk=(Resolve-Path -LiteralPath $SdkPath).Path
$source=Join-Path $PSScriptRoot 'Program.cs'
$raw=Get-Content -LiteralPath $source -Raw -Encoding UTF8
$pins=[regex]::Matches($raw,'private const string CoreHash = "([0-9a-fA-F]{64})";')
if ($pins.Count -ne 1) { throw 'Expected exactly one authentication core pin in Program.cs' }
$pin=$pins[0].Groups[1]
$coreHash=if ($ReviewedCoreSha256) { $ReviewedCoreSha256.ToUpperInvariant() } else { $pin.Value }
if ((Get-FileHash -LiteralPath $core -Algorithm SHA256).Hash -ne $coreHash) { throw 'Core hash mismatch: supply the exact reviewed core and digest' }
$nativeSdkDigest = (Get-FileHash -LiteralPath $sdk -Algorithm SHA256).Hash
if ($nativeSdkDigest -ine $SdkSha256) { throw 'SDK hash mismatch' }
# Auditor-reviewed native build input, independent of the vendored managed files.
$approvedNativeSdkSource = '0ddc002026dc411f44924fa60a410fdfb2059240'
$approvedNativeSdkDigest = 'b0fd90e4c758ff78f2cb8a05bd5f392db9b5d65f28e68de4f4ecd79747b3dcce'
$publicSdk = $null
if ($PublicFirstInstall) {
    if (!$PublicNativeSourceArchive -or !$ReviewedNativeSdkSource) { throw 'Public SDK source registration and archive are required' }
    $publicSdk = & (Join-Path $PSScriptRoot 'scripts/Assert-PublicFirstInstallSdk.ps1') -NativeSourceArchive $PublicNativeSourceArchive -NativeDll $sdk -DesktopSource $actualSource -Version $UpdateVersion
    if ($ReviewedManagedSdkSource -cne $publicSdk.managedSdkCommit) { throw 'Public managed SDK registration mismatch' }
    $approvedNativeSdkSource = $publicSdk.nativeSdkCommit
    $approvedNativeSdkDigest = $publicSdk.nativeDllSha256
} elseif ($PublicNativeSourceArchive) {
    throw 'Public SDK archive is only supported for the independent public installer'
}
$nativeSdkSourceVerified = $nativeSdkDigest -ieq $approvedNativeSdkDigest
if ($ReviewedNativeSdkSource -and
    ($ReviewedNativeSdkSource -cne $approvedNativeSdkSource -or !$nativeSdkSourceVerified)) {
    throw 'Native SDK does not match the approved source and digest'
}
$ca='null'
if ($CaDerPath) {
    $caBytes=[IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $CaDerPath).Path)
    if ($caBytes.Length -lt 1 -or $caBytes.Length -gt 16384) { throw 'Invalid CA DER length' }
    $ca='Convert.FromBase64String("'+[Convert]::ToBase64String($caBytes)+'")'
}
# Embed public trust configuration; no external configuration override.
function HexBase64([string]$hex) {
    $bytes=New-Object byte[] ($hex.Length/2)
    for ($i=0;$i -lt $bytes.Length;$i++) { $bytes[$i]=[Convert]::ToByte($hex.Substring($i*2,2),16) }
    return [Convert]::ToBase64String($bytes)
}
function Copy-PinnedAssembly([string]$InputPath, [string]$Destination, [string]$Sha256) {
    $item=Get-Item -LiteralPath $InputPath
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid runtime assembly path' }
    Copy-Item -LiteralPath $item.FullName -Destination $Destination
    if ((Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ne $Sha256) { throw 'Unexpected runtime assembly digest' }
}
function Assert-X64UpdateHelper([string]$Path) {
    $peReader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($peReader.BaseStream.Length -lt 128 -or $peReader.ReadUInt16() -ne 0x5a4d) {
            throw 'Update helper must be a Windows x64 executable'
        }
        $peReader.BaseStream.Position = 0x3c
        $header = $peReader.ReadUInt32()
        if ($header -lt 64 -or $header -gt $peReader.BaseStream.Length - 26) {
            throw 'Invalid update helper PE header'
        }
        $peReader.BaseStream.Position = $header
        if ($peReader.ReadUInt32() -ne 0x00004550 -or $peReader.ReadUInt16() -ne 0x8664) {
            throw 'Update helper must be a Windows x64 executable'
        }
        $peReader.BaseStream.Position = [long]$header + 24
        if ($peReader.ReadUInt16() -ne 0x020b) { throw 'Expected a PE32+ update helper' }
    } finally { $peReader.Dispose() }
}
$out=Join-Path $PSScriptRoot ('build-licensed-candidate-'+[Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $out)
try {
    $decision=if ($EnableSignedDecision) {'true'} else {'false'}
    $scopedStorage=if ($UseDeploymentScopedStorage) {'true'} else {'false'}
    $trust=Join-Path $out 'CandidateTrust.cs'
    $registeredMetadata = if ($publicSdk) { "[assembly: System.Reflection.AssemblyMetadata(""PublicSdkRegistrySHA256"", ""$($publicSdk.registrySha256)"")]" } else { "" }
    $origin64=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Origin))
    @"
using System;
using System.Text;
$registeredMetadata
internal static class CandidateTrust {
    internal static readonly string Origin=Encoding.UTF8.GetString(Convert.FromBase64String("$origin64"));
    internal static readonly byte[] DllHash=Convert.FromBase64String("$(HexBase64 $SdkSha256)");
    internal const bool DeploymentScopedStorage=$scopedStorage;
    internal const string ManagedSdkSource="$ReviewedManagedSdkSource";
    internal static readonly byte[] Scope=Convert.FromBase64String("$(HexBase64 $Deployment)");
    internal static readonly byte[] SigningKey=Convert.FromBase64String("$(HexBase64 $SigningKey)");
    internal static readonly byte[] CA=$ca;
    internal const bool SignedDecision=$decision;
}
"@ | Set-Content -LiteralPath $trust -Encoding UTF8
    $dll=Join-Path $out 'chezhi_license_sdk.dll'
    Copy-Item -LiteralPath $sdk -Destination $dll
    if ((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash -ne $SdkSha256) { throw 'Copied SDK hash mismatch' }
    $coreCopy=Join-Path $out 'core-resource.bin'
    Copy-Item -LiteralPath $core -Destination $coreCopy
    if ((Get-FileHash -LiteralPath $coreCopy -Algorithm SHA256).Hash -ne $coreHash) { throw 'Copied core hash mismatch' }
    $exe=Join-Path $out 'CheZhi-LicensedCandidate.exe'
    $csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $refs=@('/r:System.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Web.Extensions.dll','/r:System.ServiceProcess.dll','/r:System.Management.dll','/r:System.Security.dll')
    $sources=@('Program.cs','CredentialStore.cs','ConnectionStates.cs','ServiceIdentity.cs','ServiceJournal.cs','licensing/AuthorizationState.cs','licensing/WindowsDeviceKey.cs','licensing/DeviceEnrollment.cs','licensing/NativeLicenseClient.cs','licensing/LicenseCoordinator.cs','licensing/DesktopLicenseGate.cs','licensing/LicenseCardStore.cs','licensing/LicenseRenewalSchedule.cs','licensing/LicenseCardInput.cs','licensing/OfflineLicenseStore.cs') | ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot $_)).Path }
    if ($coreHash -ne $pin.Value) {
        $candidateProgram=Join-Path $out 'Program.cs'
        $generated=$raw.Remove($pin.Index,$pin.Length).Insert($pin.Index,$coreHash)
        Set-Content -LiteralPath $candidateProgram -Value $generated -Encoding UTF8 -NoNewline
        $sources[0]=$candidateProgram
    }
    $arguments=@('/nologo','/target:winexe','/platform:x64','/optimize+',"/out:$exe",('/win32icon:'+(Join-Path $PSScriptRoot 'chezhi.ico')),('/win32manifest:'+(Join-Path $PSScriptRoot 'app.manifest')),("/resource:$coreCopy"+',Chezhi.AuthCore'),('/resource:'+(Join-Path $PSScriptRoot 'Licenses.txt')+',Chezhi.Licenses'))
    $defines=@('CHEZHI_LICENSED')
    if ($AuthorizationOnlyTrial) { $defines += 'CHEZHI_AUTHORIZATION_ONLY_TRIAL' }
    if ($LocalPortableV1) { $defines += 'CHEZHI_LOCAL_PORTABLE_V1' }
    if ($PublicFirstInstall) { $defines += 'CHEZHI_PUBLIC_FIRST_INSTALL' }
    $updateStamp=$null
    $publicUpdatesConfigured = $false
    $publicUpdateConfigHash = $null
    if ($PublicFirstInstall) {
        $UpdateHelperPath = Join-Path $out 'public-helper-source-build.exe'
        $linker = @('-X main.channel=public-stable', '-X main.installProduct=CheZhiCampusPublic',
            "-X main.currentVersion=$UpdateVersion", '-X main.updateTrustScope=chezhi.windows-update.self-signed.v1')
        if ($PublicUpdateConfiguration) {
            $configurationBytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $PublicUpdateConfiguration).Path)
            $configuration = [Text.UTF8Encoding]::new($false, $true).GetString($configurationBytes) | ConvertFrom-Json
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $publicUpdateConfigHash = [BitConverter]::ToString($sha.ComputeHash($configurationBytes)).Replace('-', '') }
            finally { $sha.Dispose() }
            if ($configuration.hostname -cnotmatch '\A(?=.{1,253}\z)([a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z' -or
                $configuration.hostname -ceq 'update.082515.online' -or
                $configuration.hostname -match '\A[0-9.]+\z' -or
                $configuration.minimumSequence.ToString() -cnotmatch '\A[1-9][0-9]{0,9}\z' -or
                [long]$configuration.minimumSequence -gt [uint32]::MaxValue) { throw 'Invalid public distribution hostname or sequence floor' }
            $roles = @($configuration.catalogPublic, $configuration.setupPublic, $configuration.recoveryPublic)
            if (@($roles | Where-Object { $_ -cnotmatch '\A[0-9a-f]{64}\z' -or $_ -match '\A0+\z' }).Count -ne 0 -or
                @($roles | Select-Object -Unique).Count -ne 3) { throw 'Expected three separate public verification roles' }
            $linker += @("-X main.publicUpdateHost=$($configuration.hostname)", "-X main.minimumSequence=$($configuration.minimumSequence)",
                "-X main.trustedKeys=$($roles[0])", "-X main.trustedPackageKeys=$($roles[1])", "-X main.recoveryAuthority=$($roles[2])")
            if ($configuration.recoveryGrantHex -or $configuration.recoverySignatureHex) {
                if ($configuration.recoveryGrantHex -cnotmatch '\A(?:[0-9a-f]{2}){1,1024}\z' -or
                    $configuration.recoverySignatureHex -cnotmatch '\A[0-9a-f]{128}\z') {
                    throw 'Expected an exact canonical recovery grant and detached signature in hexadecimal'
                }
                $linker += @("-X main.recoveryGrant=$($configuration.recoveryGrantHex)",
                    "-X main.recoverySignature=$($configuration.recoverySignatureHex)")
            }
            $publicUpdatesConfigured = $true
        }
        Push-Location -LiteralPath (Join-Path $PSScriptRoot 'updater')
        try {
            $savedGoArch = $env:GOARCH
            $savedCgo = $env:CGO_ENABLED
            $env:GOARCH = 'amd64'
            $env:CGO_ENABLED = '0'
            & go build -trimpath -buildvcs=false -ldflags ($linker -join ' ') -o $UpdateHelperPath .
            if ($LASTEXITCODE -ne 0) { throw 'Public update helper build failed' }
            if ($publicUpdatesConfigured) {
                & $UpdateHelperPath validate-public-config
                if ($LASTEXITCODE -ne 0) { throw 'Public updater trust configuration did not validate offline' }
            }
        } finally {
            $env:GOARCH = $savedGoArch
            $env:CGO_ENABLED = $savedCgo
            Pop-Location
        }
        $UpdateHelperSha256 = (Get-FileHash -LiteralPath $UpdateHelperPath).Hash
    }
    if ($UpdateHelperPath -or $UpdateHelperSha256 -or $UpdateVersion) {
        if (!$UpdateHelperPath -or !$UpdateHelperSha256 -or !$UpdateVersion) { throw 'Update preview requires helper, trusted digest and version together' }
        $helperSource=Get-Item -LiteralPath $UpdateHelperPath
        if ($helperSource.PSIsContainer -or ($helperSource.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid update helper path' }
        $helperTarget=Join-Path $out 'CheZhi.Update.exe'
        Copy-Item -LiteralPath $helperSource.FullName -Destination $helperTarget
        if ((Get-FileHash -LiteralPath $helperTarget -Algorithm SHA256).Hash -ne $UpdateHelperSha256) { throw 'Unknown update helper digest' }
        Assert-X64UpdateHelper $helperTarget
        if ($PublicFirstInstall) { Remove-Item -LiteralPath $UpdateHelperPath -Force }
        $manualUrl=if ($publicUpdatesConfigured) { "https://$($configuration.hostname)/download/CheZhiCampusPublic-Manual-Setup.exe" } else { '' }
        $updateStamp=Join-Path $out 'UpdateBuildInfo.cs'
        "[assembly: System.Reflection.AssemblyMetadata(""SourceCommit"", ""$actualSource"")] internal static class UpdateBuildInfo { internal const string Version = ""$UpdateVersion""; internal const string HelperHash = ""$UpdateHelperSha256""; internal const string ManualDownloadUrl = ""$manualUrl""; internal const bool PublicUpdatesConfigured = $($publicUpdatesConfigured.ToString().ToLowerInvariant()); }" |
            Set-Content -LiteralPath $updateStamp -Encoding UTF8
        $defines += 'CHEZHI_UPDATE_PREVIEW'
        $sources += @((Join-Path $PSScriptRoot 'updater/desktop/UpdatePanel.cs'), $updateStamp)
    }
    if ($VelopackAssemblyPath -or $NewtonsoftAssemblyPath) {
        if (!$VelopackAssemblyPath -or !$NewtonsoftAssemblyPath -or !$updateStamp) { throw 'Velopack requires both pinned assemblies and the signed updater configuration' }
        $velopack=Join-Path $out 'Velopack.dll'
        $newtonsoft=Join-Path $out 'Newtonsoft.Json.dll'
        Copy-PinnedAssembly $VelopackAssemblyPath $velopack '56CE5247B40CA20F6EBFFA7CB388FB847BD666BA778D85B7494FD8F10F263E17'
        Copy-PinnedAssembly $NewtonsoftAssemblyPath $newtonsoft 'E0C40CFC6AA59C6DCA061D5054FAA9DD6EC8C8F1E626E34B713C157A9EB202B3'
        $refs += @("/r:$velopack", "/r:$newtonsoft")
        $sources += Join-Path $PSScriptRoot 'updater/desktop/DesktopUpdateLease.cs'
        $sources += Join-Path $PSScriptRoot 'updater/desktop/DesktopUpdateHealth.cs'
        $defines += 'CHEZHI_VELOPACK'
    }
    if ($EnableUpdateInstall) {
        if ($defines -notcontains 'CHEZHI_VELOPACK') { throw 'Installation requires the Velopack and signed updater configuration' }
        $sources += Join-Path $PSScriptRoot 'updater/desktop/DesktopInstallHandoff.cs'
        $defines += @('CHEZHI_UPDATE_INSTALL', 'CHEZHI_DESKTOP_HANDOFF')
    }
    $arguments += '/define:'+($defines -join ',')
    & $csc $arguments $refs $sources $trust
    if ($LASTEXITCODE -ne 0) { throw 'Licensed candidate compile failed' }
    if ($updateStamp) { Remove-Item -LiteralPath $updateStamp -Force }
    Remove-Item -LiteralPath $trust,$coreCopy -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'app.config') -Destination ($exe+'.config')
    if (!$HostedSourceFixture -and (Resolve-CleanCandidateSource) -cne $actualSource) { throw 'Candidate checkout changed during the build.' }
    $manifest=[ordered]@{status='NON_RELEASE_CANDIDATE';sourceCommit=$actualSource;sourceKind=$sourceKind;managedSdkSourceVerified=$false;managedSdkSource=$null;nativeSdkSourceVerified=$nativeSdkSourceVerified;nativeSdkSource=$(if ($nativeSdkSourceVerified) { $approvedNativeSdkSource } else { $null });sdkSha256=$SdkSha256;coreSha256=$coreHash;origin=$Origin;deployment=$Deployment;signingKey=$SigningKey;exeSha256=(Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash}
    if ($UpdateHelperPath) { $manifest.updateHelperSha256=$UpdateHelperSha256; $manifest.updateVersion=$UpdateVersion }
    if ($VelopackAssemblyPath) { $manifest.velopackVersion='1.2.161' }
    if ($EnableUpdateInstall) { $manifest.updateInstall=$true }
    if ($publicSdk) {
        $manifest.publicFirstInstallProduct = $publicSdk.product
        $manifest.publicUpdateChannel = 'public-stable'
        $manifest.publicUpdatesConfigured = $publicUpdatesConfigured
        $manifest.publicUpdateConfigurationSha256 = $publicUpdateConfigHash
        $manifest.publicSdkRegistrySha256 = $publicSdk.registrySha256
        $manifest.nativeSdkTree = $publicSdk.nativeSdkTree
        $manifest.nativeSourceArchiveSha256 = $publicSdk.nativeSourceArchiveSha256
    }
    if ($EnableSignedDecision) { $manifest.signedDecision=$true }
    if ($LocalPortableV1) { $manifest.localPortableVersion='1.0.0' }
    if ($AuthorizationOnlyTrial) {
        $manifest.authorizationOnlyTrialArgument='--authorization-only'
        $manifest.fullWindowTrialArgument='--skip-startup-auto-connect'
    }
    if ($UseDeploymentScopedStorage) {
        & (Join-Path $PSScriptRoot 'scripts/Assert-ManagedLicenseSdk.ps1') -SdkCheckout $ManagedSdkCheckout -ExpectedSource $ReviewedManagedSdkSource
        $manifest.deploymentScopedStorage=$true
        $manifest.managedSdkSourceVerified=$true
        $manifest.managedSdkSource=$ReviewedManagedSdkSource
        $manifest.configSha256=(Get-FileHash -LiteralPath ($exe+'.config') -Algorithm SHA256).Hash
    }
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'candidate-manifest.json') -Encoding UTF8
    Write-Host "NON-RELEASE candidate: $out"
} catch {
    Remove-Item -LiteralPath $out -Recurse -Force
    throw
}
