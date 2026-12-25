param(
    [Parameter(Mandatory)][string]$NativeSourceArchive,
    [Parameter(Mandatory)][string]$NativeDll,
    [Parameter(Mandatory)][string]$DesktopSource,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
$registry = Join-Path $PSScriptRoot 'public-first-install-sdk.json'
$registeredText = Get-Content -LiteralPath $registry -Raw -Encoding UTF8
$approved = $registeredText | ConvertFrom-Json
if ($approved.product -cne 'CheZhiCampusPublic' -or $approved.version -cne $Version -or
    $approved.reviewReceipt -cnotmatch '\Amsg_[a-f0-9]+\z' -or
    $approved.reviewedDesktopBase -cnotmatch '\A[a-f0-9]{40}\z' -or
    $approved.nativeSdkCommit -cnotmatch '\A[a-f0-9]{40}\z' -or
    $approved.nativeSdkTree -cnotmatch '\A[a-f0-9]{40}\z' -or
    $approved.managedSdkCommit -cnotmatch '\A[a-f0-9]{40}\z') {
    throw 'Missing or invalid public SDK source registration'
}
$root = Split-Path -Parent $PSScriptRoot
& git -C $root merge-base --is-ancestor $approved.reviewedDesktopBase $DesktopSource
if ($LASTEXITCODE) { throw 'Desktop source does not descend from the reviewed public baseline' }
$registeredBlob = & git -C $root rev-parse --verify "${DesktopSource}:scripts/public-first-install-sdk.json"
if ($LASTEXITCODE) { throw 'The frozen desktop source has no public SDK registration' }
$actualBlob = & git -C $root hash-object --path=scripts/public-first-install-sdk.json -- $registry
if ($LASTEXITCODE -or $registeredBlob -cne $actualBlob) { throw 'Public SDK registration differs from the frozen desktop source' }
foreach ($pair in @(
    @{Path=$NativeSourceArchive;Sha256=$approved.nativeSourceArchiveSha256},
    @{Path=$NativeDll;Sha256=$approved.nativeDllSha256}
)) {
    $item = Get-Item -LiteralPath $pair.Path
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $pair.Sha256 -cnotmatch '\A[A-F0-9]{64}\z' -or (Get-FileHash -LiteralPath $item.FullName).Hash -cne $pair.Sha256) {
        throw 'Registered public SDK archive or DLL SHA-256 mismatch'
    }
}
$sha256 = [Security.Cryptography.SHA256]::Create()
try {
    $canonicalBytes = [Text.Encoding]::UTF8.GetBytes(($registeredText -replace "`r`n", "`n"))
    $registryDigest = [BitConverter]::ToString($sha256.ComputeHash($canonicalBytes)).Replace('-', '')
} finally { $sha256.Dispose() }
$approved | Add-Member -NotePropertyName registrySha256 -NotePropertyValue $registryDigest
$approved
