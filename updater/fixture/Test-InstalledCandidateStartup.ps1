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

# Process.MainWindowTitle excludes owned modal dialogs. Inspect all visible
# top-level windows of this exact process, including its activation modal.
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class InstalledFixtureWindows {
    private delegate bool Visitor(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Visitor visitor, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    public static string[] Titles(int pid) {
        var titles = new List<string>();
        EnumWindows(delegate(IntPtr hwnd, IntPtr data) {
            uint owner; GetWindowThreadProcessId(hwnd, out owner);
            if(owner == (uint)pid && IsWindowVisible(hwnd)) {
                var text = new StringBuilder(512);
                if(GetWindowText(hwnd,text,text.Capacity)>0) titles.Add(text.ToString());
            }
            return true;
        }, IntPtr.Zero);
        return titles.ToArray();
    }
}
'@
# Velopack silent installation runs the install hook and skips first launch.
$installer = Start-TestProcess (Resolve-Path -LiteralPath $Setup).Path @('--silent','--installto',$root)
try {
    if (!$installer.WaitForExit(90000) -or $installer.ExitCode -ne 0) {
        throw 'The actual Velopack Setup did not complete.'
    }
} finally { Close-TestProcess $installer }
$desktop = (Resolve-Path -LiteralPath (Join-Path $root 'current/CheZhi-LicensedCandidate.exe')).Path

# A candidate can be correctly packaged yet lack a usable native authorization SDK.
# It must fail before granting a health receipt, even with no active license session.
$sdk = Join-Path (Split-Path -Parent $desktop) 'chezhi_license_sdk.dll'
$heldSdk = $sdk + '.held-by-fixture'
[IO.File]::Move($sdk, $heldSdk)
try {
    $nonce = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
    $client = Start-TestProcess $desktop @('--chezhi-update-health',$nonce) $true
    try {
        $output = $client.StandardOutput.ReadToEndAsync()
        if (!$client.WaitForExit(20000) -or $client.ExitCode -ne 1 -or !$output.Wait(5000) -or $output.Result.Length -ne 0) {
            throw 'The installed candidate returned a receipt or continued with its SDK missing.'
        }
    } finally { Close-TestProcess $client }
} finally { [IO.File]::Move($heldSdk, $sdk) }
Write-Host 'FIXTURE_ACTUAL_INSTALLED_DESKTOP_MISSING_SDK_REJECTED'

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
            # Clean profile: the first visible application window must be
            # activation, not the protected main UI. A health receipt alone
            # must never authorize a campus connection.
            $titles = @([InstalledFixtureWindows]::Titles($client.Id))
            if ($titles -ccontains '澈知科技 · 软件授权') {
                if ($titles -ccontains '澈知科技 - 校园网连接') {
                    throw 'The unlicensed installed desktop exposed its main window alongside activation.'
                }
                break
            }
            Start-Sleep -Milliseconds 200
        } while ($until.Elapsed.TotalSeconds -lt 15)
        if ($titles -cnotcontains '澈知科技 · 软件授权') {
            throw "The committed unlicensed desktop did not open its activation dialog. Visible windows: $($titles -join '; ')"
        }
        Write-Host 'FIXTURE_ACTUAL_INSTALLED_DESKTOP_ACTIVATION_REQUIRED'
    } finally { Close-TestProcess $client }
}
Write-Host 'FIXTURE_ACTUAL_INSTALLED_DESKTOP_STARTUP_RECEIPT_PASS'
