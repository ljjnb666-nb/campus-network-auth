param(
    [Parameter(Mandatory=$true)][string]$SdkCheckout,
    [ValidatePattern('\A[0-9a-f]{40}\z')][string]$ExpectedSource = 'ff153ecd7c773a60b75024621a32d7965ae5d63a'
)
$ErrorActionPreference = 'Stop'
$pin = 'ff153ecd7c773a60b75024621a32d7965ae5d63a'
if ($ExpectedSource -cne $pin) { throw 'Managed SDK source is not the desktop pin' }
$desktop = Split-Path -Parent $PSScriptRoot
$sdk = (Resolve-Path -LiteralPath $SdkCheckout).Path
$head = & git -C $sdk rev-parse --verify HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $pin) { throw 'Managed SDK checkout does not match the desktop pin' }
$changes = & git --no-optional-locks -C $sdk status --porcelain=v1 --untracked-files=no
if ($LASTEXITCODE -ne 0 -or $changes) { throw 'Managed SDK checkout must have no tracked changes' }
foreach ($name in 'AuthorizationState.cs','WindowsDeviceKey.cs','DeviceEnrollment.cs','NativeLicenseClient.cs','LicenseCoordinator.cs') {
    $expected = & git -C $sdk rev-parse --verify "${pin}:sdk/windows/$name"
    if ($LASTEXITCODE -ne 0) { throw "Cannot resolve pinned managed source: $name" }
    $actual = & git -C $desktop hash-object "--path=licensing/$name" -- (Join-Path $desktop "licensing/$name")
    if ($LASTEXITCODE -ne 0 -or $actual -cne $expected) { throw "Vendored SDK source drift: $name" }
}
