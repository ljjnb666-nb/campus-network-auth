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
if (-not $context -or -not $context.Ssid -or -not (Test-HotspotDns $context.Gateway)) {
    throw 'A healthy Windows hotspot with an Ethernet uplink must be active for enrollment.'
}
$repairSource = Get-Content -LiteralPath $repairPath -Raw
$ssidBytes = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($context.Ssid))
$command = "& {`r`n$repairSource`r`n} -Monitor -ExpectedSsid ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('$ssidBytes'))) -ExpectedUplink '$($context.Uplink)'"
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$action = New-ScheduledTaskAction -Execute $windowsPowerShell -Argument "-NoProfile -NonInteractive -EncodedCommand $encoded"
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
