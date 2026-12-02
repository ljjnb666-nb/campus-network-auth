# Package the reviewed licensed candidate. Signing and publication are separate steps.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidateDirectory,
    [Parameter(Mandatory)][string]$VpkArchive,
    [Parameter(Mandatory)][string]$Dotnet,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$DotnetSha256,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$main = 'CheZhi-LicensedCandidate.exe'
$product = 'CheZhiCampus'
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
if ($manifest.status -cne 'NON_RELEASE_CANDIDATE' -or $manifest.updateInstall -isnot [bool] -or
    !$manifest.updateInstall -or $manifest.velopackVersion -cne '1.2.161' -or
    $version -notmatch '^(0|[1-9][0-9]{0,4}).(0|[1-9][0-9]{0,4}).(0|[1-9][0-9]{0,4})$') {
    throw 'Expected an installation-enabled licensed candidate built with Velopack 1.2.161.'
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
$runtime = Get-VerifiedFile $Dotnet $DotnetSha256
$vpkDigest = '2b56ce117f803fc70c103cb423bd040e395e40370f6ff6e10818e9ff9c26a323'
$vpk = Get-VerifiedFile $VpkArchive $vpkDigest
$destination = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $destination) { throw 'Output directory must not already exist.' }
$temp = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('chezhi-pack-' + [Guid]::NewGuid().ToString('N')))).FullName
try {
    $stage = (New-Item -ItemType Directory -Path (Join-Path $temp 'app')).FullName
    foreach ($name in $files.Keys) {
        $inputFile = Get-VerifiedFile (Join-Path $source.FullName $name) $files[$name]
        $staged = Join-Path $stage $name
        [IO.File]::Copy($inputFile, $staged)
        $null = Get-VerifiedFile $staged $files[$name]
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
    $zip = [IO.Compression.ZipFile]::OpenRead($packages[0].FullName)
    try {
        $metadata = @($zip.Entries | Where-Object FullName -like '*.nuspec')
        if ($metadata.Count -ne 1) { throw 'Expected one Velopack metadata entry.' }
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.CloseInput = $true
        $reader = [Xml.XmlReader]::Create($metadata[0].Open(), $settings)
        try {
            $xml = [xml]::new()
            $xml.Load($reader)
        } finally { $reader.Dispose() }
        $identity = $xml.package.metadata
        if ($identity.id -cne $product -or $identity.version -cne $version -or $identity.mainExe -cne $main -or
            $identity.os -cne 'win' -or $identity.machineArchitecture -cne 'x64') {
            throw 'Package identity does not match the updater.'
        }
        foreach ($name in $files.Keys) {
            $entries = @($zip.Entries | Where-Object { $_.Name -ceq $name })
            if ($entries.Count -ne 1) { throw "Missing or duplicate package entry: $name" }
            $stream = $entries[0].Open()
            try { $actual = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
            finally { $stream.Dispose() }
            if ($actual -ne $files[$name]) { throw "Package entry digest mismatch: $name" }
        }
    } finally { $zip.Dispose() }
    $null = New-Item -ItemType Directory -Path $destination
    foreach ($file in @($setups[0], $packages[0])) {
        [IO.File]::Copy($file.FullName, (Join-Path $destination $file.Name))
    }
    $record = [ordered]@{
        classification = 'UNSIGNED_CANDIDATE'
        product = $product
        version = $version
        runtime = 'win-x64'
        mainExe = $main
        files = @(Get-ChildItem -LiteralPath $destination -File | ForEach-Object {
            [ordered]@{ name = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
        })
    }
    $record | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $destination 'package-manifest.json') -Encoding utf8
    Write-Output $destination
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ((Split-Path -Parent $resolved).TrimEnd('\') -eq ([IO.Path]::GetTempPath()).TrimEnd('\')) {
        Remove-Item -LiteralPath $resolved -Recurse
    }
}
