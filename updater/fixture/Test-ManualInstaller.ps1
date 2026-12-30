[CmdletBinding(DefaultParameterSetName='Packaging')]
param(
    [Parameter(Mandatory, ParameterSetName='Packaging')][string]$PackagedBaseline,
    [Parameter(Mandatory, ParameterSetName='Packaging')][string]$CandidateDirectory,
    [Parameter(Mandatory, ParameterSetName='Transaction')][switch]$TransactionOnly,
    [string]$AlternateDriveParent
)
$ErrorActionPreference = 'Stop'
$updater = Split-Path $PSScriptRoot -Parent
$temp = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('chezhi-manual-test-' + [guid]::NewGuid().ToString('N')))).FullName
$alternate = $null
try {
    if ($AlternateDriveParent) {
        $parent = (Resolve-Path -LiteralPath $AlternateDriveParent).ProviderPath
        if ([IO.Path]::GetPathRoot($parent) -eq [IO.Path]::GetPathRoot($temp)) { throw 'Expected a different drive for the rollback fixture.' }
        $alternate = (New-Item -ItemType Directory -Path (Join-Path $parent ('chezhi-manual-test-' + [guid]::NewGuid().ToString('N')))).FullName
    }
    $test = Join-Path $temp 'ManualInstallerSmoke.cs'
    @'
using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class ManualInstallerBuild {
    internal const string Version = "1.1.1";
    internal const long SetupBytes = 3;
    internal const string SetupSHA256 = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
    internal static readonly Dictionary<string,string> ExpectedFiles = new Dictionary<string,string>();
}

internal static class ManualInstallerSmoke {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    private static void Require(bool valid, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) {
        if (!valid) throw new Exception("Manual installer assertion failed at fixture line " + line + ".");
    }
    private static void TestSetupProcess(string scratch) {
        var executable = Assembly.GetExecutingAssembly().Location;
        Require(ManualInstallerProcess.Run(executable) == 41);
        Require(ManualInstallerProcess.Run(executable, Path.Combine(scratch, "Custom Apps", "CheZhiCampus")) == 43);
        var marker = Path.Combine(scratch, "setup-child.pid");
        using (var wrapper = new Process()) {
            wrapper.StartInfo = new ProcessStartInfo(executable, "--test-wrapper") { UseShellExecute = false };
            wrapper.StartInfo.EnvironmentVariables["CHEZHI_TEST_CHILD_MARKER"] = marker;
            wrapper.Start();
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(marker) && !wrapper.HasExited && deadline.ElapsedMilliseconds < 10000)
                Thread.Sleep(50);
            Require(!wrapper.HasExited && File.Exists(marker));
            using (var child = Process.GetProcessById(Int32.Parse(File.ReadAllText(marker)))) {
                Require(!child.HasExited);
                wrapper.Kill();
                Require(wrapper.WaitForExit(5000));
                Require(child.WaitForExit(5000));
            }
        }
        File.Delete(marker);
        var elapsed = Stopwatch.StartNew();
        Environment.SetEnvironmentVariable("CHEZHI_TEST_CHILD_MARKER", marker);
        try {
            bool timedOut = false;
            try { ManualInstallerProcess.RunBounded(executable, null, 3000); }
            catch (TimeoutException) { timedOut = true; }
            Require(timedOut && elapsed.ElapsedMilliseconds < 10000 && File.Exists(marker));
            try {
                using (var child = Process.GetProcessById(Int32.Parse(File.ReadAllText(marker)))) Require(child.HasExited);
            }
            catch (ArgumentException) { } // The child exited and its process ID was retired.
        }
        finally { Environment.SetEnvironmentVariable("CHEZHI_TEST_CHILD_MARKER", null); }
        Console.WriteLine("PASS setup exit-code propagation, bounded timeout and child termination");
    }

    private static void TestBoundSetup(string scratch) {
        var setup = Path.Combine(scratch, "inner-fixture.exe");
        File.WriteAllBytes(setup, new byte[] { 97, 98, 99 });
        using (ManualInstaller.OpenVerifiedSetup(setup, ManualInstallerBuild.SetupBytes, ManualInstallerBuild.SetupSHA256)) {
            try { File.WriteAllBytes(setup, new byte[] { 1 }); throw new Exception("Setup write was not blocked."); }
            catch (IOException) { }
            try { File.Move(setup, setup + ".moved"); throw new Exception("Setup rename was not blocked."); }
            catch (IOException) { }
        }
        File.WriteAllBytes(setup, new byte[] { 97, 98, 100 });
        try { ManualInstaller.OpenVerifiedSetup(setup, ManualInstallerBuild.SetupBytes, ManualInstallerBuild.SetupSHA256).Dispose();
            throw new Exception("Changed Setup was accepted."); }
        catch (System.Security.SecurityException) { }
        Console.WriteLine("PASS embedded Setup digest, actual file lock and mutation refusal");
    }

    private static void TestSafeErrorMessage() {
        var raw = new Exception(@"example.invalid C:\fixture\private.txt \\server\share");
        string displayed = ManualInstaller.SafeFailureText(raw);
        Require(!displayed.Contains("example.invalid") && !displayed.Contains("private.txt") && !displayed.Contains("server"));
        Console.WriteLine("PASS user-facing Setup failures do not expose raw domains or paths");
    }

    private static void TestPermissionBoundary(string scratch) {
        var parent = Directory.CreateDirectory(Path.Combine(scratch, "acl-fixture")).FullName;
        var root = Directory.CreateDirectory(Path.Combine(parent, "product")).FullName;
        var basic = Directory.GetAccessControl(parent);
        var users = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
        var rule = new System.Security.AccessControl.FileSystemAccessRule(users,
            System.Security.AccessControl.FileSystemRights.CreateDirectories | System.Security.AccessControl.FileSystemRights.CreateFiles,
            System.Security.AccessControl.AccessControlType.Allow);
        basic.AddAccessRule(rule);
        Directory.SetAccessControl(parent, basic);
        ManualInstaller.CheckInstallationPermissions(root);
        basic.RemoveAccessRuleSpecific(rule);
        var delete = new System.Security.AccessControl.FileSystemAccessRule(users,
            System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles, System.Security.AccessControl.AccessControlType.Allow);
        basic.AddAccessRule(delete);
        Directory.SetAccessControl(parent, basic);
        try { ManualInstaller.CheckInstallationPermissions(root); throw new Exception("Shared ancestor could delete the target."); }
        catch (ManualInstaller.UnsafeInstallPermissionsException) { }
        basic.RemoveAccessRuleSpecific(delete);
        Directory.SetAccessControl(parent, basic);
        var rootSecurity = Directory.GetAccessControl(root);
        rootSecurity.AddAccessRule(rule);
        Directory.SetAccessControl(root, rootSecurity);
        try { ManualInstaller.CheckInstallationPermissions(root); throw new Exception("Shared application root was accepted."); }
        catch (ManualInstaller.UnsafeInstallPermissionsException) { }
        Console.WriteLine("PASS ACL accepts sibling creation and rejects target deletion and shared application writes");
    }

    private static void TestManualRecovery(string scratch, string oldManifest, Version oldVersion, Version target) {
        var worker = Path.Combine(scratch, "recovery-worker");
        var root = Path.Combine(scratch, "recovery-product");
        var current = Path.Combine(root, "current");
        var receipt = Path.Combine(current, "sq.version");
        Directory.CreateDirectory(current);
        File.WriteAllText(receipt, oldManifest);
        File.WriteAllText(Path.Combine(current, "fixture-old-data"), "preserve old payload");
        var stages = new List<string>();

        using (var resource = new MemoryStream(new byte[] { 1, 2, 3 })) {
            try {
                ManualInstaller.ApplySetup(worker, root, oldVersion, target, resource, delegate {
                    Require(Directory.Exists(root) && !Directory.Exists(current));
                    Directory.CreateDirectory(current);
                    throw new InvalidOperationException("simulated setup failure");
                }, report: stages.Add);
                throw new Exception("Installation failure was not reported.");
            } catch (InvalidOperationException e) {
                Require(e.Message == "simulated setup failure");
            }
        }
        Require(ManualInstaller.ReadInstalledVersion(root) == oldVersion);
        Require(File.ReadAllText(Path.Combine(current, "fixture-old-data")) == "preserve old payload");
        Require(stages.Count == 3 && stages[0].Contains("\u51c6\u5907") && stages[1].Contains("\u5e94\u7528\u6587\u4ef6") && stages[2].Contains("\u6062\u590d"));

        // Recreate on-disk state left by a wrapper terminated during Setup.
        var journal = Path.Combine(worker, DesktopUpdateLease.ManualDirectory);
        Directory.CreateDirectory(journal);
        File.WriteAllText(Path.Combine(journal, DesktopUpdateLease.ManualPending), oldVersion.ToString());
        ManualInstaller.WriteTreeEvidence(journal, ManualInstaller.CaptureTreeIdentity(root), journal);
        Directory.Move(root, Path.Combine(journal, "previous"));
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(journal, "candidate-identity-v1"), ManualInstaller.CaptureTreeIdentity(root));
        var image = Path.Combine(journal, "VelopackSetup.exe");
        using (var busy = new FileStream(image, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) {
            try {
                ManualInstaller.RestoreInterrupted(worker, root);
                throw new Exception("Recovery proceeded with a busy installer image.");
            } catch (IOException) { }
        }
        Require(DesktopUpdateLease.HasManualRecovery(journal));
        var proof = Path.Combine(journal, "tree-identities-v1");
        File.Move(proof, proof + ".held");
        try {
            ManualInstaller.RestoreInterrupted(worker, root);
            throw new Exception("Legacy recovery proceeded without directory evidence.");
        } catch (IOException) { }
        Require(Directory.Exists(root) && Directory.Exists(Path.Combine(journal, "previous")));
        File.Move(proof + ".held", proof);
        var replacement = root + "-unrelated";
        Directory.Move(root, replacement);
        Directory.CreateDirectory(root);
        try {
            ManualInstaller.RestoreInterrupted(worker, root);
            throw new Exception("Replacement directory was accepted.");
        } catch (System.Security.SecurityException) { }
        Require(Directory.Exists(Path.Combine(journal, "previous")) && Directory.Exists(root));
        Directory.Delete(root);
        Directory.Move(replacement, root);
        ManualInstaller.RestoreInterrupted(worker, root);
        Require(!DesktopUpdateLease.HasManualRecovery(journal));
        ManualInstaller.RestoreInterrupted(worker, root);
        Require(ManualInstaller.ReadInstalledVersion(root) == oldVersion);
        Require(File.ReadAllText(Path.Combine(current, "fixture-old-data")) == "preserve old payload");

        SafeFileHandle openJournal = null;
        stages.Clear();
        try {
            using (var resource = new MemoryStream(new byte[] { 1, 2, 3 })) {
                ManualInstaller.ApplySetup(worker, root, oldVersion, target, resource, delegate {
                    // Keep the directory itself open without FILE_SHARE_DELETE.
                    openJournal = CreateFile(journal, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                    Require(!openJournal.IsInvalid);
                    Directory.CreateDirectory(current);
                    File.WriteAllText(receipt, oldManifest.Replace(oldVersion.ToString(), target.ToString()));
                }, report: stages.Add);
            }
            Require(File.Exists(Path.Combine(journal, "finished")));
        } finally {
            if (openJournal != null) openJournal.Dispose();
        }
        Require(!DesktopUpdateLease.HasManualRecovery(journal));
        Require(ManualInstaller.ReadInstalledVersion(root) == target);
        Require(stages.Count == 4 && stages[2].Contains("\u6838\u9a8c") && stages[3].Contains("\u5b8c\u6210\u5b89\u88c5"));
        Require(ManualInstaller.ValidateInstallRoot(Path.Combine(scratch, "CheZhiCampus"), worker) == Path.Combine(scratch, "CheZhiCampus"));
        try { ManualInstaller.ValidateInstallRoot(Path.Combine(worker, "CheZhiCampus"), worker); throw new Exception("Unsafe destination accepted."); }
        catch (IOException) { }
        Console.WriteLine("PASS manual rollback, interrupted recovery, missing proof and replacement refusal, busy image and busy commit journal");
    }

    private static void TestCrossDriveRecovery(string scratch, string alternate, string manifest, Version oldVersion, Version target) {
        var root = Path.Combine(alternate, "CheZhiCampus");
        var worker = Path.Combine(scratch, "cross-drive-worker");
        Directory.CreateDirectory(worker);
        Directory.CreateDirectory(Path.Combine(root, "current"));
        File.WriteAllText(Path.Combine(root, "current", "sq.version"), manifest);
        using (var resource = new MemoryStream(new byte[] { 1 })) {
            try {
                ManualInstaller.ApplySetup(worker, root, oldVersion, target, resource, delegate {
                    Require(Directory.Exists(root) && !Directory.Exists(Path.Combine(root, "current")));
                    Directory.CreateDirectory(root);
                    File.WriteAllText(Path.Combine(root, "partial"), "discard");
                    throw new InvalidOperationException("isolated cross-drive failure");
                });
                throw new Exception("Expected interrupted setup.");
            } catch (ManualInstaller.UnsafeInstallPermissionsException) {
                Require(ManualInstaller.ReadInstalledVersion(root) == oldVersion);
                Require(!File.Exists(Path.Combine(root, "partial")));
                Require(!DesktopUpdateLease.HasManualRecovery(Path.Combine(worker, DesktopUpdateLease.ManualDirectory)));
                Console.WriteLine("PASS cross-drive shared destination refused before setup or journal mutation");
                return;
            } catch (InvalidOperationException e) { Require(e.Message == "isolated cross-drive failure"); }
        }
        Require(ManualInstaller.ReadInstalledVersion(root) == oldVersion && !File.Exists(Path.Combine(root, "partial")));
        Require(!DesktopUpdateLease.HasManualRecovery(Path.Combine(worker, DesktopUpdateLease.ManualDirectory)));
        Console.WriteLine("PASS cross-drive failed upgrade restored original directory");
    }
    internal static int Main(string[] args) {
        if (args.Length == 3 && args[0] == "--silent" && args[1] == "--installto")
            return args[2].EndsWith(@"\Custom Apps\CheZhiCampus", StringComparison.Ordinal) ? 43 : 44;
        if (args.Length == 1 && args[0] == "--silent") {
            var marker = Environment.GetEnvironmentVariable("CHEZHI_TEST_CHILD_MARKER");
            if (marker == null) return 41;
            var temporary = marker + ".tmp";
            using (var child = Process.GetCurrentProcess())
                File.WriteAllText(temporary, child.Id.ToString());
            File.Move(temporary, marker);
            Thread.Sleep(30000);
            return 42;
        }
        if (args.Length == 1 && args[0] == "--test-wrapper")
            return (int)ManualInstallerProcess.Run(Assembly.GetExecutingAssembly().Location);
        TestSetupProcess(args[0]);
        TestBoundSetup(args[0]);
        TestSafeErrorMessage();
        TestPermissionBoundary(args[0]);
        const long reserve = 128L * 1024L * 1024L;
        Require(ManualInstallPolicy.HasMinimumSetupSpace(10, reserve + 30, 0, true));
        Require(!ManualInstallPolicy.HasMinimumSetupSpace(10, reserve + 29, 0, true));
        Require(ManualInstallPolicy.HasMinimumSetupSpace(10, 10, reserve + 20, false));
        Require(!ManualInstallPolicy.HasMinimumSetupSpace(10, 9, reserve + 20, false));
        Require(!ManualInstallPolicy.HasMinimumSetupSpace(10, 10, reserve + 19, false));
        Require(!ManualInstallPolicy.HasMinimumSetupSpace(Int64.MaxValue, Int64.MaxValue, Int64.MaxValue, true));
        var root = Path.Combine(args[0], "isolated-install");
        var current = Path.Combine(root, "current");
        var previous = Version.Parse("1.0.0");
        var target = Version.Parse("1.1.1");
        Require(ManualInstaller.ReadInstalledVersion(root) == null);
        Require(ManualInstallPolicy.ShouldInstall(null, target, false));
        Directory.CreateDirectory(current);
        var manifest = Path.Combine(current, "sq.version");
        var good = "<package xmlns=\"http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd\"><metadata><id>CheZhiCampus</id><version>1.0.0</version><mainExe>CheZhi-LicensedCandidate.exe</mainExe><os>win</os><machineArchitecture>x64</machineArchitecture></metadata></package>";
        try { TestManualRecovery(args[0], good, previous, target); }
        catch (Exception e) {
            Console.Error.WriteLine(e.GetType().FullName + ": " + e.Message + "\n" + e.StackTrace);
            return 7;
        }
        if (args.Length == 2) {
            try { TestCrossDriveRecovery(args[0], args[1], good, previous, target); }
            catch (Exception e) {
                Console.Error.WriteLine(e.GetType().FullName + ": " + e.Message + "\n" + e.StackTrace);
                return 5;
            }
        }
        File.WriteAllText(manifest, good);
        Require(ManualInstaller.ReadInstalledVersion(root) == previous);
        Require(ManualInstallPolicy.ShouldInstall(previous, target, false));
        Require(!ManualInstallPolicy.ShouldInstall(target, target, true));
        Require(ManualInstallPolicy.ShouldInstall(target, target, false));
        var name = "payload.bin";
        var digest = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
        Require(!ManualInstaller.MatchesInstalledFile(current, name, digest));
        File.WriteAllBytes(Path.Combine(current, name), new byte[] { 97, 98, 99 });
        Require(ManualInstaller.MatchesInstalledFile(current, name, digest));
        File.WriteAllBytes(Path.Combine(current, name), new byte[] { 97, 98, 100 });
        Require(!ManualInstaller.MatchesInstalledFile(current, name, digest));
        try { ManualInstallPolicy.ShouldInstall(target, previous, false); return 3; }
        catch (InvalidOperationException) { }
        File.WriteAllText(manifest, good.Replace("<id>CheZhiCampus</id>", "<id>DifferentProduct</id>"));
        try { ManualInstaller.ReadInstalledVersion(root); return 4; }
        catch (InvalidDataException) { }
        bool damaged;
        var main = "CheZhi-LicensedCandidate.exe";
        ManualInstallerBuild.ExpectedFiles[main] = digest;
        var exe = Path.Combine(current, main);
        File.WriteAllBytes(exe, new byte[] { 97, 98, 99 });
        File.Delete(manifest);
        Require(ManualInstaller.ReadRepairableVersion(root, out damaged) == target && damaged);
        File.WriteAllText(manifest, "<package>");
        Require(ManualInstaller.ReadRepairableVersion(root, out damaged) == target && damaged);
        File.WriteAllText(manifest, good.Replace("1.0.0", "9.0.0"));
        Require(ManualInstaller.ReadRepairableVersion(root, out damaged) == Version.Parse("9.0.0") && !damaged);
        File.Delete(manifest);
        File.Delete(exe);
        try { ManualInstaller.ReadRepairableVersion(root, out damaged); return 6; }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS first install, forward upgrade, healthy repeat, same-version repair, downgrade and wrong product");
        return 0;
    }
}
'@ | Set-Content -LiteralPath $test -Encoding utf8
    $csc = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    $exe = Join-Path $temp 'ManualInstallerSmoke.exe'
    $sourceRoot = (Resolve-Path -LiteralPath (Join-Path $updater '..')).Path
    $manualSources = (Import-PowerShellDataFile (Join-Path $sourceRoot 'desktop/Sources.psd1')).ManualInstaller |
        ForEach-Object { (Resolve-Path -LiteralPath (Join-Path $sourceRoot $_)).Path }
    & $csc /nologo /platform:x64 /main:ManualInstallerSmoke /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll "/out:$exe" $test `
        $manualSources `
        (Join-Path $updater 'desktop/DesktopUpdateLease.cs')
    if ($LASTEXITCODE) { throw 'Manual installer policy test compilation failed.' }
    $testArguments = @($temp)
    if ($alternate) { $testArguments += $alternate }
    & $exe @testArguments
    if ($LASTEXITCODE) { throw 'Manual installer policy test failed.' }
    if ($TransactionOnly) { return }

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
                -PreviousPackageManifest $PackagedBaseline -HostedSourceFixture:($manifest.sourceKind -ceq 'HOSTED_MUTABLE_FIXTURE')
            throw 'Stale version reached packaging.'
        } catch {
            if ($_.Exception.Message -notlike '*must be newer than previous version*') { throw }
        }
    }
    Write-Output 'PASS packaging rejects identical and lower versions before invoking Velopack'
} finally {
    if ($alternate -and (Test-Path -LiteralPath $alternate)) {
        $resolvedAlternate = (Resolve-Path -LiteralPath $alternate).ProviderPath
        if ($resolvedAlternate -eq $alternate -and (Split-Path -Parent $resolvedAlternate) -eq $parent -and
            (Split-Path -Leaf $resolvedAlternate) -match '^chezhi-manual-test-[a-f0-9]{32}$') {
            Remove-Item -LiteralPath $resolvedAlternate -Recurse
        }
    }
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ((Split-Path -Parent $resolved).TrimEnd('\') -eq ([IO.Path]::GetTempPath()).TrimEnd('\')) {
        Remove-Item -LiteralPath $resolved -Recurse
    }
}
