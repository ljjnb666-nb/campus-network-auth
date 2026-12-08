$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Repair-HotspotDns.ps1')

function Start-Sleep {}
function Resolve-DnsName {
    [CmdletBinding()]
    param($Name, $Type, $Server, [switch]$DnsOnly, [switch]$NoHostsFile, [switch]$QuickTimeout)
    Write-Error 'Simulated Windows DNS transport failure.'
}
if (Test-HotspotDns '192.168.137.1') { throw 'A Windows DNS transport error must count as an unavailable resolver.' }
Remove-Item Function:\Resolve-DnsName

function Test-HotspotDns {
    param([string]$Server)
    $queue = $script:upstreamResponses
    if ($Server -eq '192.168.137.1') { $queue = $script:gatewayResponses }
    if ($queue.Count -eq 0) { throw 'Unexpected DNS probe.' }
    return $queue.Dequeue()
}
function Assert-Decision {
    param($Gateway, $Upstream, [bool]$Repair, [string]$Expected)
    $script:gatewayResponses = [Collections.Queue]::new()
    $script:upstreamResponses = [Collections.Queue]::new()
    foreach ($value in $Gateway) { $script:gatewayResponses.Enqueue($value) }
    foreach ($value in $Upstream) { $script:upstreamResponses.Enqueue($value) }
    $actual = Get-HotspotDnsDecision '192.168.137.1' @('192.0.2.53') -AllowRepair:$Repair
    if ($actual -ne $Expected -or $script:gatewayResponses.Count -or $script:upstreamResponses.Count) {
        throw "Expected $Expected, observed $actual with unused or unexpected DNS probes."
    }
}

Assert-Decision @($true) @() $true 'healthy'
Assert-Decision @($false) @($false) $true 'upstream-unavailable'
Assert-Decision @($false) @($true) $false 'hotspot-dns-unavailable'
Assert-Decision @($false, $true) @($true) $true 'healthy'
Assert-Decision @($false, $false) @($true, $false) $true 'upstream-unavailable'
Assert-Decision @($false, $false) @($true, $true) $true 'repair-required'

function Get-HotspotDnsContext {}
function Restart-HotspotDns { throw 'An inactive hotspot must never be restarted.' }
if ((Invoke-HotspotDnsCheck -AllowRepair) -ne 'hotspot-inactive-or-unsupported') {
    throw 'Expected an inactive hotspot decision.'
}

$ExpectedSsid = 'test-ssid'
$ExpectedUplink = [guid]::NewGuid()
function Get-HotspotDnsContext {
    [pscustomobject]@{ Gateway = '192.168.137.1'; Uplink = $ExpectedUplink; Ssid = 'test-ssid'; Manager = 'test-manager' }
}
function Get-HotspotDnsDecision { 'repair-required' }
function Get-ItemProperty { $script:monitorState }
$script:monitorState = [pscustomobject]@{ OutageAttemptUtc = 'set'; LastAttemptUtc = $null }
if ((Invoke-HotspotDnsCheck -AllowRepair -Automatic) -ne 'automatic-repair-already-attempted') {
    throw 'An unresolved outage must not trigger a second restart.'
}
$script:monitorState = [pscustomobject]@{ OutageAttemptUtc = $null; LastAttemptUtc = [DateTime]::UtcNow.ToString('o') }
if ((Invoke-HotspotDnsCheck -AllowRepair -Automatic) -ne 'automatic-repair-cooldown') {
    throw 'A new outage during the cooldown must not trigger a restart.'
}

$script:monitorState = [pscustomobject]@{ OutageAttemptUtc = $null; LastAttemptUtc = $null }
$script:writes = @()
function Set-ItemProperty {
    param($LiteralPath, $Name, $Value)
    $script:writes += $Name
}
function Restart-HotspotDns {
    param($Manager)
    if ($Manager -ne 'test-manager' -or ($script:writes -join ',') -ne 'OutageAttemptUtc,LastAttemptUtc') {
        throw 'An automatic restart was attempted without claiming the current outage.'
    }
}
$script:gatewayResponses.Enqueue($true)
if ((Invoke-HotspotDnsCheck -AllowRepair -Automatic) -ne 'recovered') {
    throw 'A responding gateway must confirm recovery.'
}
$script:writes = @()
foreach ($unused in 1..3) { $script:gatewayResponses.Enqueue($false) }
if ((Invoke-HotspotDnsCheck -AllowRepair -Automatic) -ne 'hotspot-dns-still-unavailable') {
    throw 'Service restart alone must not confirm recovery.'
}
Write-Output 'HOTSPOT_DNS_RECOVERY_PASS 12/12'

$testDirectory = Join-Path ([IO.Path]::GetTempPath()) ('chezhi-hotspot-launcher-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($testDirectory)
$launcher = Join-Path $testDirectory 'launcher.exe'
try {
    $compiler = Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'csc.exe'
    & $compiler /nologo /target:winexe /out:$launcher (Join-Path $PSScriptRoot 'HotspotDnsMonitorLauncher.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the hotspot launcher.' }
    $image = [IO.File]::ReadAllBytes($launcher)
    $header = [BitConverter]::ToInt32($image, 0x3c)
    if ([BitConverter]::ToUInt16($image, $header + 24 + 68) -ne 2) {
        throw 'The hotspot task launcher must use the Windows GUI subsystem.'
    }
    $command = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes('exit 23'))
    $launched = Start-Process -FilePath $launcher -ArgumentList $command -Wait -PassThru
    if ($launched.ExitCode -ne 23) { throw 'The hotspot launcher did not report the child exit code.' }
    Write-Output 'HOTSPOT_DNS_WINDOWLESS_LAUNCHER_PASS'
} finally {
    if (Test-Path -LiteralPath $launcher) { Remove-Item -LiteralPath $launcher }
    [IO.Directory]::Delete($testDirectory, $false)
}
