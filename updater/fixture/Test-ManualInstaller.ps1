[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagedBaseline,
    [Parameter(Mandatory)][string]$CandidateDirectory
)
$ErrorActionPreference = 'Stop'
$updater = Split-Path $PSScriptRoot -Parent
$temp = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('chezhi-manual-test-' + [guid]::NewGuid().ToString('N')))).FullName
try {
    $test = Join-Path $temp 'ManualInstallerSmoke.cs'
    @'
using System;
using System.IO;
using System.Collections.Generic;

internal static class ManualInstallerBuild {
    internal const string Version = "1.1.1";
    internal static readonly Dictionary<string,string> ExpectedFiles = new Dictionary<string,string>();
}

internal static class ManualInstallerSmoke {
    private static void Require(bool valid) {
        if (!valid) throw new Exception("Manual installer version policy failed.");
    }
    internal static int Main(string[] args) {
        var root = Path.Combine(args[0], "isolated-install");
        var current = Path.Combine(root, "current");
        var previous = Version.Parse("1.0.0");
        var target = Version.Parse("1.1.1");
        Require(ManualInstaller.ReadInstalledVersion(root) == null);
        Require(ManualInstaller.ShouldInstall(null, target, false));
        Directory.CreateDirectory(current);
        var manifest = Path.Combine(current, "sq.version");
        var good = "<package xmlns=\"http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd\"><metadata><id>CheZhiCampus</id><version>1.0.0</version><mainExe>CheZhi-LicensedCandidate.exe</mainExe><os>win</os><machineArchitecture>x64</machineArchitecture></metadata></package>";
        File.WriteAllText(manifest, good);
        Require(ManualInstaller.ReadInstalledVersion(root) == previous);
        Require(ManualInstaller.ShouldInstall(previous, target, false));
        Require(!ManualInstaller.ShouldInstall(target, target, true));
        Require(ManualInstaller.ShouldInstall(target, target, false));
        var name = "payload.bin";
        var digest = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
        Require(!ManualInstaller.MatchesInstalledFile(current, name, digest));
        File.WriteAllBytes(Path.Combine(current, name), new byte[] { 97, 98, 99 });
        Require(ManualInstaller.MatchesInstalledFile(current, name, digest));
        File.WriteAllBytes(Path.Combine(current, name), new byte[] { 97, 98, 100 });
        Require(!ManualInstaller.MatchesInstalledFile(current, name, digest));
        try { ManualInstaller.ShouldInstall(target, previous, false); return 3; }
        catch (InvalidOperationException) { }
        File.WriteAllText(manifest, good.Replace("<id>CheZhiCampus</id>", "<id>DifferentProduct</id>"));
        try { ManualInstaller.ReadInstalledVersion(root); return 4; }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS first install, forward upgrade, healthy repeat, same-version repair, downgrade and wrong product");
        return 0;
    }
}
'@ | Set-Content -LiteralPath $test -Encoding utf8
    $csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    $exe = Join-Path $temp 'ManualInstallerSmoke.exe'
    & $csc /nologo /platform:x64 /main:ManualInstallerSmoke /r:System.Windows.Forms.dll /r:System.Xml.dll "/out:$exe" $test `
        (Join-Path $updater 'desktop/ManualInstaller.cs') (Join-Path $updater 'desktop/DesktopUpdateLease.cs')
    if ($LASTEXITCODE) { throw 'Manual installer policy test compilation failed.' }
    & $exe $temp
    if ($LASTEXITCODE) { throw 'Manual installer policy test failed.' }

    $candidate = Join-Path $temp 'candidate'
    $null = New-Item -ItemType Directory -Path $candidate
    $manifest = Get-Content -LiteralPath (Join-Path $CandidateDirectory 'candidate-manifest.json') -Raw | ConvertFrom-Json
    $previous = Get-Content -LiteralPath $PackagedBaseline -Raw | ConvertFrom-Json
    foreach ($version in @($previous.version, '0.0.0')) {
        $manifest.updateVersion = $version
        $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $candidate 'candidate-manifest.json')
        try {
            & (Join-Path $updater 'Pack-WindowsCandidate.ps1') -CandidateDirectory $candidate -VpkArchive 'unused' `
                -Dotnet 'unused' -DotnetSha256 ('a' * 64) -OutputDirectory (Join-Path $temp 'must-not-exist') `
                -PreviousPackageManifest $PackagedBaseline
            throw 'Stale version reached packaging.'
        } catch {
            if ($_.Exception.Message -notlike '*must be newer than previous version*') { throw }
        }
    }
    Write-Output 'PASS packaging rejects identical and lower versions before invoking Velopack'
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ((Split-Path -Parent $resolved).TrimEnd('\') -eq ([IO.Path]::GetTempPath()).TrimEnd('\')) {
        Remove-Item -LiteralPath $resolved -Recurse
    }
}
