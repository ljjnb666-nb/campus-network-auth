param([Parameter(Mandatory)][scriptblock] $Action)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$IsWindows) {
    throw 'The database fixture requires a disposable GitHub-hosted Windows VM'
}
$bin = (Resolve-Path -LiteralPath $env:PGBIN).ProviderPath
$initdb = Join-Path $bin 'initdb.exe'
$pgctl = Join-Path $bin 'pg_ctl.exe'
& $initdb --version
if ($LASTEXITCODE -ne 0) { throw 'Cannot locate the hosted PostgreSQL toolchain' }

$temp = (Resolve-Path -LiteralPath $env:RUNNER_TEMP).ProviderPath
$fixtureRoot = (New-Item -ItemType Directory -Path (Join-Path $temp ('chezhi-pg-' + [Guid]::NewGuid().ToString('N')))).FullName
$cluster = Join-Path $fixtureRoot 'data'
$passwordFile = Join-Path $fixtureRoot 'cluster-password'
$previous = $env:CHEZHI_TEST_DATABASE_URL
$password = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
try { $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
$started = $false
try {
    try {
        Set-Content -LiteralPath $passwordFile -Value $password -Encoding ascii
        & $initdb -D $cluster --username=chezhi_fixture --auth=scram-sha-256 --encoding=UTF8 --locale=C "--pwfile=$passwordFile"
        if ($LASTEXITCODE -ne 0) { throw 'Failed to create the isolated fixture cluster' }
    } finally {
        if (Test-Path -LiteralPath $passwordFile) { Remove-Item -LiteralPath $passwordFile }
    }
    Add-Content -LiteralPath (Join-Path $cluster 'postgresql.conf') -Value @("listen_addresses='127.0.0.1'", "port=$port") -Encoding ascii
    & $pgctl -D $cluster -w -t 45 -l (Join-Path $fixtureRoot 'postgres.log') start
    if ($LASTEXITCODE -ne 0) { throw 'Isolated PostgreSQL fixture could not start' }
    $started = $true
    $env:CHEZHI_TEST_DATABASE_URL = "postgres://chezhi_fixture:${password}@127.0.0.1:$port/postgres?sslmode=disable"
    & $Action
} finally {
    $env:CHEZHI_TEST_DATABASE_URL = $previous
    if ($started -or (Test-Path -LiteralPath (Join-Path $cluster 'postmaster.pid'))) {
        & $pgctl -D $cluster -m fast -w -t 30 stop
        if ($LASTEXITCODE -ne 0) { throw 'Isolated PostgreSQL fixture did not stop' }
    }
}
