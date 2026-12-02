#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Bundle,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $BundleSha256,
    [Parameter(Mandatory)][string] $EvidenceRoot,
    [Parameter(Mandatory)][switch] $DisposableVm,
    [ValidateSet('signed', 'local-unsigned')][string] $Mode = 'signed',
    [string] $TestDriver,
    [string] $SignedController
)
$ErrorActionPreference = 'Stop'
if (!$DisposableVm -or !$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Run the isolated fixture in a disposable Windows x64 VM'
}

function Invoke-FixtureProcess([string] $Path, [string[]] $Arguments, [int] $Seconds = 90) {
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Path
    $info.WorkingDirectory = $base
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit($Seconds * 1000)) {
            $process.Kill()
            [void]$process.WaitForExit(5000)
            throw "Fixture process timed out ($([IO.Path]::GetFileName($Path)))"
        }
        if ($process.ExitCode -ne 0) { throw "Fixture process returned $($process.ExitCode) ($([IO.Path]::GetFileName($Path)))" }
    } finally { $process.Dispose() }
}

$expected = @('Setup-A.exe', 'Setup-B.exe', 'Full-A.nupkg', 'Full-B.nupkg', 'SdkTestServer.exe', 'fixture.json', 'README.md')
if ($Mode -eq 'signed') { $expected += 'fixture-publisher.cer' }
$parent = (Resolve-Path -LiteralPath $EvidenceRoot).Path
if ((Get-Item -LiteralPath $parent).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Evidence root must be a plain directory' }
$bundlePath = (Resolve-Path -LiteralPath $Bundle).Path
$stream = [IO.File]::Open($bundlePath, 'Open', 'Read', 'Read')
try {
    if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ine $BundleSha256) { throw 'Fixture bundle SHA256 mismatch' }
    $stream.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($stream, 'Read', $true)
    try {
        $allowed = $expected + 'SHA256SUMS.txt'
        $names = @($zip.Entries | ForEach-Object FullName)
        if ($names.Count -ne $allowed.Count -or (Compare-Object $allowed $names -CaseSensitive) -or
            ($zip.Entries | Where-Object { $_.Length -le 0 -or $_.Length -gt 128MB })) {
            throw 'Unexpected fixture archive entries'
        }
        $spec = [IO.StreamReader]::new($zip.GetEntry('fixture.json').Open())
        try { $manifest = $spec.ReadToEnd() | ConvertFrom-Json } finally { $spec.Dispose() }
        if ($manifest.product -cnotmatch '^CheZhiM10BFixture[a-f0-9]{12}$' -or $manifest.architecture -cne 'windows-amd64' -or
            ($Mode -eq 'signed' -and $manifest.classification -cne 'isolated-test-only') -or
            ($Mode -eq 'local-unsigned' -and ($manifest.classification -cne 'local-isolated-fixture' -or $manifest.Authenticode -cne 'unsigned'))) {
            throw 'Invalid isolated fixture provenance'
        }
        $base = (New-Item -ItemType Directory -Path (Join-Path $parent $manifest.product)).FullName
        $inputDir = (New-Item -ItemType Directory -Path (Join-Path $base 'verified-artifacts')).FullName
        foreach ($item in $zip.Entries) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($item, (Join-Path $inputDir $item.FullName))
        }
    } finally { $zip.Dispose() }
} finally { $stream.Dispose() }

$digests = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($line in Get-Content -LiteralPath (Join-Path $inputDir 'SHA256SUMS.txt')) {
    if ($line -cnotmatch '^([a-f0-9]{64})  ([A-Za-z0-9._-]+)$' -or $expected -cnotcontains $Matches[2]) {
        throw 'Malformed fixture SHA256 entry'
    }
    $digests.Add($Matches[2], $Matches[1])
}
if ($digests.Count -ne $expected.Count) { throw 'Missing fixture file digest' }
foreach ($name in $expected) {
    if ((Get-FileHash -LiteralPath (Join-Path $inputDir $name) -Algorithm SHA256).Hash -ine $digests[$name]) {
        throw "Fixture file SHA256 mismatch ($name)"
    }
}
if ($Mode -eq 'signed') {
    $publisher = [Security.Cryptography.X509Certificates.X509Certificate2]::new((Join-Path $inputDir 'fixture-publisher.cer'))
    try {
        foreach ($name in @('Setup-A.exe', 'Setup-B.exe')) {
            $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $inputDir $name)
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -cne $publisher.Thumbprint) {
                throw 'The isolated VM must trust the matching, still-valid fixture publisher'
            }
        }
    } finally { $publisher.Dispose() }
}

$data = (New-Item -ItemType Directory -Path (Join-Path $base 'data')).FullName
$root = Join-Path $base 'installation'
foreach ($release in @(@('A','1.0.0'), @('B','1.1.0'))) {
    $label, $version = $release
    $output = (New-Item -ItemType Directory -Path (Join-Path $base "release-$label")).FullName
    Copy-Item -LiteralPath (Join-Path $inputDir "Setup-$label.exe") -Destination (Join-Path $output "$($manifest.product)-win-Setup.exe")
    Copy-Item -LiteralPath (Join-Path $inputDir "Full-$label.nupkg") -Destination (Join-Path $output "$($manifest.product)-$version-full.nupkg")
}

$variables = @('GOOS','GOARCH','CGO_ENABLED','GITHUB_ACTIONS','CHEZHI_M10B_FIXTURE_DATA','CHEZHI_M10B_FIXTURE_FAIL_B',
    'CHEZHI_HANDOFF_SETUP','CHEZHI_HANDOFF_PUBLISHER','CHEZHI_HANDOFF_REFERENCE','CHEZHI_HANDOFF_BASE')
$original = @{}
foreach ($name in $variables) { $original[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
$server = $null
try {
    $env:GOOS='windows'; $env:GOARCH='amd64'; $env:CGO_ENABLED='0'
    $env:GITHUB_ACTIONS='true'
    $env:CHEZHI_M10B_FIXTURE_DATA=$data
    $env:CHEZHI_M10B_FIXTURE_FAIL_B='0'
    if ($TestDriver -or $SignedController) {
        if (!$TestDriver -or !$SignedController -or $Mode -ne 'signed') { throw 'Supply both prebuilt signed replay helpers together' }
        $driver = (Resolve-Path -LiteralPath $TestDriver).ProviderPath
        $controller = (Resolve-Path -LiteralPath $SignedController).ProviderPath
    } else {
        $driver = Join-Path $base 'FixtureDriver.exe'
        $controller = Join-Path $base 'FixtureController.exe'
        Push-Location (Join-Path $PSScriptRoot '..')
        try {
            go build -trimpath -o $driver ./fixture/driver
            if ($LASTEXITCODE -ne 0) { throw 'Could not build the fixture driver' }
            if ($Mode -eq 'signed') {
                go test -c -trimpath -o $controller .
                if ($LASTEXITCODE -ne 0) { throw 'Could not build the signed fixture controller' }
            }
        } finally { Pop-Location }
    }
    Invoke-FixtureProcess $driver @($base, 'bundle', 'extract')
    $serverDir = (New-Item -ItemType Directory -Path (Join-Path $data 'licensing-server')).FullName
    $server = Start-Process -FilePath (Join-Path $inputDir 'SdkTestServer.exe') -ArgumentList ('"'+$serverDir+'"') -PassThru -WindowStyle Hidden
    $config = Join-Path $serverDir 'fixture.txt'
    for ($i=0; $i -lt 100 -and !(Test-Path -LiteralPath $config); $i++) {
        if ($server.HasExited) { throw 'Isolated licensing server exited' }
        Start-Sleep -Milliseconds 100
    }
    if (!(Test-Path -LiteralPath $config)) { throw 'Isolated licensing server startup timed out' }
    [IO.File]::WriteAllText((Join-Path $data 'profile-id.txt'), [Guid]::NewGuid().ToString('D'))
    Invoke-FixtureProcess (Join-Path $inputDir 'Setup-A.exe') @('--silent','--installto',$root)
    $current = Join-Path $root 'current'
    [IO.File]::WriteAllText((Join-Path $data 'sdk-hash.txt'), (Get-FileHash -LiteralPath (Join-Path $current 'chezhi_license_sdk.dll')).Hash)
    $desktop = Join-Path $current 'VelopackFixture.exe'
    Invoke-FixtureProcess $desktop @('--m10b-fixture') 30
    $health = [IO.File]::ReadAllText((Join-Path $data 'health.txt'))
    if (!$health.StartsWith('A:')) { throw 'Initial fixture is not A' }
    [IO.File]::WriteAllText((Join-Path $data 'identity.txt'), $health.Substring(2))
    $cipher = (Get-FileHash -LiteralPath (Join-Path $data 'fixture.dpapi')).Hash
    if ($Mode -eq 'signed') {
        $env:CHEZHI_HANDOFF_SETUP = Join-Path $inputDir 'Setup-B.exe'
        $env:CHEZHI_HANDOFF_PUBLISHER = $digests['fixture-publisher.cer']
        $env:CHEZHI_HANDOFF_REFERENCE = Join-Path $inputDir 'Full-B.nupkg'
        $env:CHEZHI_HANDOFF_BASE = $base
        Invoke-FixtureProcess $controller @('-test.run','^TestSignedVelopackInstallHandoff$','-test.v') 180
    } else {
        Invoke-FixtureProcess $driver @($base,'healthy','install')
    }
    Invoke-FixtureProcess (Join-Path $root 'Update.exe') @('apply','--norestart','--package',(Join-Path $base 'bundle-A.nupkg'))
    Invoke-FixtureProcess $driver @($base,'unhealthy','install')
    if ([IO.File]::ReadAllText((Join-Path $data 'health.txt')) -cne $health -or
        (Get-FileHash -LiteralPath (Join-Path $data 'fixture.dpapi')).Hash -cne $cipher) {
        throw 'Fixture identity or DPAPI state changed after rollback'
    }
    [pscustomobject]@{ Mode=$Mode; Result='PASS'; Evidence=$base }
} finally {
    if ($server) {
        if (!$server.HasExited) { $server.Kill(); [void]$server.WaitForExit(5000) }
        $server.Dispose()
    }
    foreach ($name in $variables) { [Environment]::SetEnvironmentVariable($name, $original[$name], 'Process') }
}
