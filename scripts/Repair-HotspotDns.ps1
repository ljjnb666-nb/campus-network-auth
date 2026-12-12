# Run under Windows PowerShell 5.1. Default mode only checks; -Repair permits
# one bounded restart after a sustained failure local to the Windows hotspot.
[CmdletBinding()]
param([switch]$Repair, [switch]$Monitor, [string]$ExpectedSsid, [guid]$ExpectedUplink)

$hotspotMonitorKey = 'HKLM:\SOFTWARE\CheZhiTech\HotspotDnsMonitor'

function Test-HotspotDns {
    param([string]$Server)
    foreach ($domain in @('www.baidu.com', 'www.apple.com.cn')) {
        $query = @{ Name = $domain; Type = 'A'; DnsOnly = $true; NoHostsFile = $true
                    QuickTimeout = $true; ErrorAction = 'SilentlyContinue' }
        if ($Server) { $query.Server = $Server }
        if (Resolve-DnsName @query | Where-Object IPAddress) { return $true }
    }
    return $false
}

function Get-HotspotDnsDecision {
    param([string]$Gateway, [string[]]$UpstreamDns, [switch]$AllowRepair)
    if (Test-HotspotDns $Gateway) { return 'healthy' }
    if (-not ($UpstreamDns | Where-Object { Test-HotspotDns $_ } | Select-Object -First 1)) { return 'upstream-unavailable' }
    if (-not $AllowRepair) { return 'hotspot-dns-unavailable' }
    Start-Sleep -Seconds 4
    if (Test-HotspotDns $Gateway) { return 'healthy' }
    if (-not ($UpstreamDns | Where-Object { Test-HotspotDns $_ } | Select-Object -First 1)) { return 'upstream-unavailable' }
    return 'repair-required'
}

function Get-HotspotDnsContext {
    $network = [Windows.Networking.Connectivity.NetworkInformation,Windows,ContentType=WindowsRuntime]
    $tethering = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager,Windows,ContentType=WindowsRuntime]
    $profile = $network::GetInternetConnectionProfile()
    if ($null -eq $profile -or $profile.GetNetworkConnectivityLevel() -ne 'InternetAccess' -or
        -not $profile.NetworkAdapter -or $profile.NetworkAdapter.IanaInterfaceType -ne 6) { return }
    $manager = $tethering::CreateFromConnectionProfile($profile)
    if ($manager.TetheringOperationalState -ne 'On') { return }

    $hotspotAdapters = @(Get-NetAdapter -IncludeHidden | Where-Object {
        $_.Status -eq 'Up' -and $_.InterfaceDescription -like 'Microsoft Wi-Fi Direct Virtual Adapter*'
    })
    if ($hotspotAdapters.Count -ne 1) { return }
    $addresses = @(Get-NetIPAddress -InterfaceIndex $hotspotAdapters[0].ifIndex -AddressFamily IPv4 |
        Where-Object { $_.AddressState -eq 'Preferred' -and $_.IPAddress -like '192.168.*' })
    if ($addresses.Count -ne 1) { return }
    $ics = Get-CimInstance Win32_Service -Filter "Name='SharedAccess' AND State='Running'"
    $dhcp = Get-NetUDPEndpoint -LocalAddress $addresses[0].IPAddress -LocalPort 67 -ErrorAction SilentlyContinue
    if (-not $ics -or -not ($dhcp | Where-Object OwningProcess -eq $ics.ProcessId)) { return }

    $uplinkAdapter = Get-NetAdapter | Where-Object { [guid]$_.InterfaceGuid -eq $profile.NetworkAdapter.NetworkAdapterId }
    if (-not $uplinkAdapter) { return }
    $upstreamDns = @((Get-DnsClientServerAddress -InterfaceIndex $uplinkAdapter.ifIndex -AddressFamily IPv4).ServerAddresses |
        Where-Object { $_ -ne $addresses[0].IPAddress })

    [pscustomobject]@{
        Manager = $manager
        Uplink = $profile.NetworkAdapter.NetworkAdapterId
        UpstreamDns = $upstreamDns
        Gateway = $addresses[0].IPAddress
        Ssid = $manager.GetCurrentAccessPointConfiguration().Ssid
    }
}

function Wait-HotspotOperation {
    param($Operation)
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $result = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult,Windows,ContentType=WindowsRuntime]
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Count -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    } | Select-Object -First 1
    $task = $asTask.MakeGenericMethod($result).Invoke($null, @($Operation))
    if (-not $task.Wait(25000)) { throw 'Windows hotspot operation timed out.' }
    if ($task.Result.Status -ne 'Success') { throw "Windows hotspot operation returned $($task.Result.Status)." }
}

function Restart-HotspotDns {
    param($Manager)
    try {
        Wait-HotspotOperation ($Manager.StopTetheringAsync())
        if ($Manager.TetheringOperationalState -ne 'Off') { throw 'The hotspot did not stop.' }
        foreach ($name in @('icssvc', 'SharedAccess')) {
            $service = Get-Service -Name $name
            if ($service.Status -ne 'Stopped') {
                $sc = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
                & $sc stop $name | Out-Null
                if ($LASTEXITCODE -ne 0 -and (Get-Service $name).Status -ne 'Stopped') {
                    throw "Windows refused to stop $name (sc.exe exit $LASTEXITCODE)."
                }
                try { $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20)) }
                catch { throw "Timed out stopping $name." }
            }
        }
    } finally {
        # Restore both services even if one step fails. The upstream adapter is
        # never disabled, reconfigured, or disconnected.
        foreach ($name in @('SharedAccess', 'icssvc')) {
            try {
                $service = Get-Service -Name $name
                if ($service.Status -ne 'Running') { Start-Service -Name $name }
                $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(10))
            } catch { Write-Warning "Could not restore Windows service $name." }
        }
        if ($Manager.TetheringOperationalState -eq 'Off') {
            Wait-HotspotOperation ($Manager.StartTetheringAsync())
        }
        if ($Manager.TetheringOperationalState -ne 'On') { throw 'The hotspot did not restart.' }
    }
}

function Invoke-HotspotDnsCheck {
    param([switch]$AllowRepair, [switch]$Automatic)
    $context = Get-HotspotDnsContext
    if (-not $context) { return 'hotspot-inactive-or-unsupported' }
    if ($Automatic -and ($context.Ssid -cne $ExpectedSsid -or $context.Uplink -ne $ExpectedUplink)) {
        return 'hotspot-not-enrolled'
    }
    $decision = Get-HotspotDnsDecision $context.Gateway $context.UpstreamDns -AllowRepair:$AllowRepair
    if ($Automatic -and $decision -eq 'healthy') {
        Remove-ItemProperty -LiteralPath $hotspotMonitorKey -Name OutageAttemptUtc -ErrorAction SilentlyContinue
    }
    if ($decision -ne 'repair-required') { return $decision }

    $current = Get-HotspotDnsContext
    if (-not $current -or $current.Gateway -ne $context.Gateway -or
        $current.Uplink -ne $context.Uplink -or $current.Ssid -cne $context.Ssid) { return 'hotspot-changed' }
    if ($Automatic) {
        $state = Get-ItemProperty -LiteralPath $hotspotMonitorKey
        if ($state.OutageAttemptUtc) { return 'automatic-repair-already-attempted' }
        if ($state.LastAttemptUtc -and
            ([DateTime]::UtcNow - [DateTime]::Parse($state.LastAttemptUtc).ToUniversalTime()).TotalMinutes -lt 30) {
            return 'automatic-repair-cooldown'
        }
        $now = [DateTime]::UtcNow.ToString('o')
        # Write before disconnecting anyone. A crash must not trigger another
        # restart on the next scheduled check.
        Set-ItemProperty -LiteralPath $hotspotMonitorKey -Name OutageAttemptUtc -Value $now
        Set-ItemProperty -LiteralPath $hotspotMonitorKey -Name LastAttemptUtc -Value $now
    }
    Restart-HotspotDns $current.Manager
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        $current = Get-HotspotDnsContext
        if ($current -and $current.Ssid -ceq $context.Ssid -and $current.Uplink -eq $context.Uplink -and
            (Test-HotspotDns $current.Gateway)) { return 'recovered' }
        Start-Sleep -Seconds 3
    }
    return 'hotspot-dns-still-unavailable'
}

if ($MyInvocation.InvocationName -ne '.') {
    $ErrorActionPreference = 'Stop'
    if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run using Windows PowerShell 5.1 (powershell.exe).' }
    $ProgressPreference = 'SilentlyContinue'
    if ($Repair -or $Monitor) {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object Security.Principal.WindowsPrincipal($identity)
        if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Repair requires an administrator session.'
        }
    }
    if ($Monitor) {
        try {
            $outcome = Invoke-HotspotDnsCheck -AllowRepair -Automatic
            # Record only the allowlisted decision and time. No SSID, device IDs or DNS addresses.
            try {
                Set-ItemProperty -LiteralPath $hotspotMonitorKey -Name LastOutcome -Value $outcome
                Set-ItemProperty -LiteralPath $hotspotMonitorKey -Name LastCheckUtc -Value ([DateTime]::UtcNow.ToString('o'))
            } catch { Write-Verbose 'Monitor status could not be persisted.' }
            if ($outcome -in @('recovered', 'hotspot-dns-still-unavailable')) {
                $entry = if ($outcome -eq 'recovered') { 'Information' } else { 'Warning' }
                Write-EventLog -LogName Application -Source CheZhiHotspotDns -EventId 110 -EntryType $entry -Message $outcome
            }
            if ($outcome -eq 'hotspot-dns-still-unavailable') { exit 1 }
        } catch {
            Write-EventLog -LogName Application -Source CheZhiHotspotDns -EventId 111 -EntryType Error -Message 'Windows hotspot DNS recovery encountered an error.'
            throw
        }
    } else {
        Invoke-HotspotDnsCheck -AllowRepair:$Repair
    }
}
