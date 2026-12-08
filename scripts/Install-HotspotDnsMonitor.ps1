# Explicit opt-in. Run in an elevated Windows PowerShell session.
# The task runs only while this administrator account is logged on.
[CmdletBinding()]
param([switch]$Uninstall)

$ErrorActionPreference = 'Stop'
$taskName = 'CheZhiCampus Hotspot DNS Recovery'
$stateKey = 'HKLM:\SOFTWARE\CheZhiTech\HotspotDnsMonitor'
$eventSource = 'CheZhiHotspotDns'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if ($PSVersionTable.PSEdition -ne 'Desktop' -or
    -not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run using an elevated Windows PowerShell 5.1 session.'
}

$existing = Get-ScheduledTask -TaskPath '\' -TaskName $taskName -ErrorAction SilentlyContinue
if ($existing -and $existing.Description -ne 'CheZhiCampus: Windows hotspot DNS recovery') {
    throw 'A different task already uses the recovery task name.'
}
if ($Uninstall) {
    if ($existing) { Unregister-ScheduledTask -TaskPath '\' -TaskName $taskName -Confirm:$false }
    return
}

# Embed the reviewed recovery code in the Administrator-owned task instead
# of running a local script that a standard user could modify.
$repairPath = Join-Path $PSScriptRoot 'Repair-HotspotDns.ps1'
. $repairPath
$context = Get-HotspotDnsContext
if (-not $context -or -not $context.Ssid -or (-not $existing -and -not (Test-HotspotDns $context.Gateway))) {
    throw 'A Windows hotspot with an Ethernet uplink must be active, and healthy at first enrollment.'
}
$repairSource = Get-Content -LiteralPath $repairPath -Raw
$ssidBytes = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($context.Ssid))
$command = "& {`r`n$repairSource`r`n} -Monitor -ExpectedSsid ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('$ssidBytes'))) -ExpectedUplink '$($context.Uplink)'"
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
$launcherSource = Join-Path $PSScriptRoot 'HotspotDnsMonitorLauncher.cs'
$launcherHash = (Get-FileHash -LiteralPath $launcherSource -Algorithm SHA256).Hash
$launcherDirectory = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'CheZhiCampus Hotspot DNS Recovery'
if (-not (Test-Path -LiteralPath $launcherDirectory)) { New-Item -Path $launcherDirectory -ItemType Directory | Out-Null }
$launcherFolder = Get-Item -LiteralPath $launcherDirectory
if (-not $launcherFolder.PSIsContainer -or ($launcherFolder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The launcher directory must be a normal local directory in Program Files.'
}
$launcher = Join-Path $launcherDirectory "HotspotDnsLauncher-$launcherHash.exe"
if (-not (Test-Path -LiteralPath $launcher -PathType Leaf)) {
    $compiler = Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'csc.exe'
    $staged = Join-Path $launcherDirectory ("launcher-" + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        & $compiler /nologo /target:winexe /out:$staged $launcherSource
        if ($LASTEXITCODE -ne 0) { throw 'Could not compile the windowless hotspot launcher.' }
        Move-Item -LiteralPath $staged -Destination $launcher
    } finally {
        if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged }
    }
}
$action = New-ScheduledTaskAction -Execute $launcher -Argument $encoded
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 2)
$runAs = New-ScheduledTaskPrincipal -UserId $identity.User.Value -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
if (-not (Test-Path -LiteralPath $stateKey)) { New-Item -Path $stateKey -Force | Out-Null }
if (-not [Diagnostics.EventLog]::SourceExists($eventSource)) {
    New-EventLog -LogName Application -Source $eventSource
}
Register-ScheduledTask -TaskPath '\' -TaskName $taskName -Description 'CheZhiCampus: Windows hotspot DNS recovery' `
    -Action $action -Trigger $trigger -Principal $runAs -Settings $settings -Force | Out-Null
Get-ScheduledTask -TaskPath '\' -TaskName $taskName | Select-Object TaskName, State
