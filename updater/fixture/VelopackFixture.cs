using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;
using Velopack;

internal static class VelopackFixture
{
#if VERSION_B
    private const string Version = "B";
#else
    private const string Version = "A";
#endif

    [STAThread]
    private static int Main(string[] args)
    {
        VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        // Installer hooks must never initialize fixture user data.
        string nonce = DesktopUpdateHealth.GetNonce(args);
        if (nonce == null && (args.Length != 1 || args[0] != "--m10b-fixture")) return 0;
        string root = Environment.GetEnvironmentVariable("CHEZHI_M10B_FIXTURE_DATA");
        if (String.IsNullOrEmpty(root) || !Directory.Exists(root)) return 10;
#if VERSION_B
        if (Environment.GetEnvironmentVariable("CHEZHI_M10B_FIXTURE_FAIL_B") == "1") return 21;
#endif
#if NATIVE_CORE_UPGRADE_FIXTURE
        if (!VerifyInstalledNativeCore()) return 32;
#endif
#if LICENSE_UPGRADE_FIXTURE
        if (!LicenseUpgradeProbe.Verify(root, Version == "A")) return 30;
        if (!CredentialStoreUpgradeProbe.Verify(root, Version == "A")) return 31;
#endif
        using (var window = new Form()) {
            var state = Path.Combine(root, "fixture.dpapi");
            if (Version == "A" && !File.Exists(state)) {
                var random = new byte[32];
                using (var generator = RandomNumberGenerator.Create()) generator.GetBytes(random);
                File.WriteAllBytes(state, ProtectedData.Protect(random, null, DataProtectionScope.CurrentUser));
            }
            var identity = ProtectedData.Unprotect(File.ReadAllBytes(state), null, DataProtectionScope.CurrentUser);
            if (identity.Length != 32) return 11;
            using (var hash = SHA256.Create()) {
                string fingerprint = Convert.ToBase64String(hash.ComputeHash(identity));
                File.WriteAllText(Path.Combine(root, "health.txt"), Version + ":" + fingerprint, Encoding.ASCII);
            }
            if (nonce != null)
            {
                using (var lease = DesktopUpdateLease.TryAcquire(Path.Combine(Directory.GetParent(root).FullName, "CheZhi.Update.Transactions")))
                {
                    if (lease == null) return 23;
                    var handle = window.Handle;
                    if (!DesktopUpdateHealth.WaitForCommit(Version == "A" ? "1.0.0" : "1.1.0", nonce))
                        return 22;
                    File.WriteAllText(Path.Combine(root, "committed.txt"), Version, Encoding.ASCII);
                }
            }
            return 0;
        }
    }

#if NATIVE_CORE_UPGRADE_FIXTURE
    private static bool VerifyInstalledNativeCore()
    {
        var info = new ProcessStartInfo {
            FileName = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CheZhi.NativeCoreProbe.exe"),
            Arguments = "--self-test-license-boundary",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        try
        {
            using (var probe = Process.Start(info))
            {
                if (probe.WaitForExit(20000)) return probe.ExitCode == 0;
                probe.Kill();
                probe.WaitForExit(3000);
                return false;
            }
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }
#endif
}
