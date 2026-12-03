# Child process launched by Test-StandardUserReplay.ps1.
$ErrorActionPreference = 'Stop'
Start-Transcript -LiteralPath (Join-Path $PSScriptRoot 'logs/replay.txt') | Out-Null
try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $expected = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'fixture.sid') -Raw).Trim()
    $groups = @($identity.Groups | ForEach-Object Value)
    if ($identity.User.Value -ne $expected -or $groups -contains 'S-1-5-32-544' -or $groups -notcontains 'S-1-5-32-545') {
        throw 'Replay must run as the newly created standard user'
    }
    $profile = Get-ItemPropertyValue -LiteralPath "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$expected" -Name ProfileImagePath
    $local = [Environment]::GetFolderPath('LocalApplicationData')
    if ($local -ine (Join-Path $profile 'AppData\Local') -or !(Test-Path -LiteralPath $local -PathType Container)) {
        throw 'The replay has not loaded its standard user profile'
    }
    $env:USERPROFILE = $profile
    $env:LOCALAPPDATA = $local
    $env:TEMP = (New-Item -ItemType Directory -Path (Join-Path $local 'CheZhiFixtureTemp')).FullName
    $env:TMP = $env:TEMP
    $evidence = (New-Item -ItemType Directory -Path (Join-Path $local 'CheZhiStandardUserFixture')).FullName
    $ed25519 = Join-Path $PSScriptRoot 'ed25519.json'
    if (Test-Path -LiteralPath $ed25519 -PathType Leaf) {
        $config = Get-Content -LiteralPath $ed25519 -Raw | ConvertFrom-Json -AsHashtable
        $env:PATH = (Split-Path -Parent $config.Go) + ';' + $env:PATH
        $env:PGBIN = $config.Postgres
        $env:RUNNER_TEMP = $env:TEMP
        $env:GITHUB_ACTIONS = 'true'
        $env:RUNNER_ENVIRONMENT = 'github-hosted'
        $env:GOTOOLCHAIN = 'local'
        $parameters = $config.Parameters
        & (Join-Path $config.Fixture 'Invoke-WithPostgresFixture.ps1') -Action {
            & (Join-Path $config.Fixture 'Test-VelopackInstall.ps1') @parameters -Ed25519 -EvidenceRoot $evidence | Out-Host
        }
        Set-Content -LiteralPath (Join-Path $PSScriptRoot 'logs/result.txt') -Value 'FIXTURE_STANDARD_USER_ED25519_POSTGRES_PASS'
        return
    }
    $replay = @{
        Bundle = Join-Path $PSScriptRoot 'fixture.zip'
        BundleSha256 = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'fixture.sha256') -Raw).Trim()
        EvidenceRoot = $evidence
        DisposableVm = $true
        TestDriver = Join-Path $PSScriptRoot 'driver.exe'
        SignedController = Join-Path $PSScriptRoot 'controller.exe'
    }
    & (Join-Path $PSScriptRoot 'Replay-VelopackFixture.ps1') @replay | Out-Host
    Set-Content -LiteralPath (Join-Path $PSScriptRoot 'logs/result.txt') -Value 'FIXTURE_STANDARD_USER_SIGNED_INSTALL_UPGRADE_ROLLBACK_PASS'
} catch {
    Write-Error -ErrorRecord $_ -ErrorAction Continue
    exit 1
} finally { Stop-Transcript | Out-Null }
