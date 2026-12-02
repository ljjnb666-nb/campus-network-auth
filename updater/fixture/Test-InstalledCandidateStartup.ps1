param(
    [Parameter(Mandatory)][string]$Setup,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
    throw 'This test installs the actual candidate and requires a disposable GitHub-hosted runner.'
}
$root = Join-Path $env:LOCALAPPDATA 'CheZhiCampus'
if (Test-Path -LiteralPath $root) { throw 'Expected a clean product directory.' }

function Start-TestProcess([string]$File, [string[]]$Arguments, [bool]$Redirect = $false) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $Redirect
    $info.RedirectStandardOutput = $Redirect
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    return [Diagnostics.Process]::Start($info)
}
function Close-TestProcess([Diagnostics.Process]$Process) {
    try {
        if (!$Process.HasExited) {
            $Process.Kill()
            [void]$Process.WaitForExit(5000)
        }
    } finally { $Process.Dispose() }
}

# Suppress ordinary first launch by forwarding a switch rejected by the candidate.
$installer = Start-TestProcess (Resolve-Path -LiteralPath $Setup).Path @('--silent','--installto',$root,'--','--fixture-do-not-launch')
try {
    if (!$installer.WaitForExit(90000) -or $installer.ExitCode -ne 0) {
        throw 'The actual Velopack Setup did not complete.'
    }
} finally { Close-TestProcess $installer }
$desktop = (Resolve-Path -LiteralPath (Join-Path $root 'current/CheZhi-LicensedCandidate.exe')).Path

foreach ($commit in @($false,$true)) {
    $nonce = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
    $client = Start-TestProcess $desktop @('--chezhi-update-health',$nonce) $true
    try {
        $receipt = $client.StandardOutput.ReadLineAsync()
        if (!$receipt.Wait(20000) -or $receipt.Result -cne "health-v1 $Version $nonce") {
            throw 'The installed candidate did not return the expected startup receipt.'
        }
        if (!$commit) {
            $client.StandardInput.Close()
            if (!$client.WaitForExit(10000) -or $client.ExitCode -ne 1) {
                throw 'Startup unexpectedly continued without the installer response.'
            }
            continue
        }
        $client.StandardInput.Write("commit`n")
        $client.StandardInput.Flush()
        $until = [Diagnostics.Stopwatch]::StartNew()
        do {
            $client.Refresh()
            if ($client.HasExited) { throw 'The committed desktop exited before opening its window.' }
            if ($client.MainWindowTitle -ceq '澈知科技 - 校园网连接') { break }
            Start-Sleep -Milliseconds 200
        } while ($until.Elapsed.TotalSeconds -lt 15)
        if ($client.MainWindowTitle -cne '澈知科技 - 校园网连接') { throw 'The committed desktop did not open its window.' }
    } finally { Close-TestProcess $client }
}
Write-Host 'FIXTURE_ACTUAL_INSTALLED_DESKTOP_STARTUP_RECEIPT_PASS'
