using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Runtime.InteropServices;
using Microsoft.Win32;

internal static class ManualInstallerBuild
{
    internal const string Version = "1.0.0";
    internal const long SetupBytes = 3;
    internal const string SetupSHA256 = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
    internal static readonly Dictionary<string, string> ExpectedFiles = new Dictionary<string, string>();
}

internal static class PublicFreshRecovery
{
    private static void Require(bool condition)
    {
        if (!condition) throw new Exception("Fixture assertion failed.");
    }

    private static void Refuses<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected refusal " + typeof(T).Name);
    }

    private static void WriteLink(string path, string current, string arguments = "")
    {
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        object shortcut = null;
        try
        {
            shortcut = ((dynamic)shell).CreateShortcut(path);
            dynamic link = shortcut;
            link.TargetPath = Path.Combine(current, "CheZhi-LicensedCandidate.exe");
            link.WorkingDirectory = current;
            link.Arguments = arguments;
            link.Save();
        }
        finally
        {
            if (shortcut != null) Marshal.FinalReleaseComObject(shortcut);
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void Register(RegistryKey registry, string root)
    {
        using (var entry = registry.CreateSubKey(ManualInstaller.Product))
        {
            var command = "\"" + Path.Combine(root, "Update.exe") + "\" --uninstall";
            entry.SetValue("DisplayName", ManualInstaller.Product);
            entry.SetValue("DisplayVersion", "1.0.0");
            entry.SetValue("InstallLocation", root);
            entry.SetValue("DisplayIcon", Path.Combine(root, "current", "CheZhi-LicensedCandidate.exe"));
            entry.SetValue("UninstallString", command);
            entry.SetValue("QuietUninstallString", command + " --silent");
        }
    }

    private static bool Has(RegistryKey registry, string product)
    {
        using (var entry = registry.OpenSubKey(product)) return entry != null;
    }

    [STAThread] private static void Main(string[] args)
    {
        string scratch = Path.Combine(Path.GetFullPath(args[0]), Guid.NewGuid().ToString("N"));
        string registryPath = @"Software\CheZhi-Recovery-Fixture-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var registry = Registry.CurrentUser.CreateSubKey(registryPath))
            {
                string worker = Path.Combine(scratch, "worker");
                string root = Path.Combine(scratch, ManualInstaller.Product);
                string work = Path.Combine(worker, DesktopUpdateLease.ManualDirectory);
                string desktop = Path.Combine(scratch, "desktop"), startMenu = Path.Combine(scratch, "start-menu");
                string programs = Path.Combine(startMenu, "Programs");
                string redirectedPrograms = Path.Combine(scratch, "redirectedPrograms");
                string current = Path.Combine(root, "current");
                foreach (var path in new[] { work, desktop, programs, redirectedPrograms }) Directory.CreateDirectory(path);
                string pending = Path.Combine(work, DesktopUpdateLease.ManualPending);
                string name = ManualInstaller.Product + ".lnk";
                string first = Path.Combine(desktop, name), second = Path.Combine(programs, name);
                string other = Path.Combine(programs, "CheZhiCampus.lnk");
                using (registry.CreateSubKey("CheZhiCampus")) {}
                WriteLink(other, current);
                string redirectedLink = Path.Combine(redirectedPrograms, name);
                WriteLink(redirectedLink, current);
                var target = Version.Parse("1.0.0");
                Action capture = () => ManualInstaller.CaptureFreshShellBaseline(work, root, "", target, registry, desktop, startMenu);
                Register(registry, root);
                Refuses<SecurityException>(capture);
                registry.DeleteSubKey(ManualInstaller.Product);
                WriteLink(first, current);
                Refuses<SecurityException>(capture);
                File.Delete(first);
                capture();

                Directory.CreateDirectory(current);
                File.WriteAllText(pending, "fresh");
                string destinationFile = Path.Combine(work, "destination.txt");
                File.WriteAllText(destinationFile, root + "\n");
                ManualInstaller.WriteTreeEvidence(work, "-", work);
                File.WriteAllText(Path.Combine(work, "candidate-identity-v1"), ManualInstaller.CaptureTreeIdentity(root));
                File.WriteAllText(Path.Combine(work, "VelopackSetup.exe"), "fixture");
                WriteLink(first, current);
                WriteLink(second, current);
                Register(registry, root);
                Action restore = () => ManualInstaller.RestoreInterrupted(worker, root,
                    (journal, destination, record) => ManualInstaller.RestoreFreshShell(journal, destination, record, registry, desktop, startMenu));


                string otherFile = Path.Combine(root, "unrelated.txt");
                File.WriteAllText(otherFile, "keep");
                Action unchanged = () => Require(File.Exists(pending) && File.ReadAllText(otherFile) == "keep" &&
                    File.Exists(first) && File.Exists(second) && Has(registry, ManualInstaller.Product) &&
                    Directory.GetDirectories(worker, "manual-history-*").Length == 0 &&
                    Directory.GetDirectories(work, "interrupted-*").Length == 0);
                File.Delete(destinationFile);
                Refuses<SecurityException>(restore);
                unchanged();
                File.WriteAllText(destinationFile, Path.Combine(scratch, "DifferentProduct") + "\n");
                Refuses<SecurityException>(restore);
                unchanged();
                File.WriteAllText(destinationFile, scratch + @"\.\CheZhiCampusPublic" + "\n");
                Refuses<SecurityException>(restore);
                unchanged();
                File.WriteAllText(destinationFile, root + "\n");
                string ownership = Path.Combine(work, "fresh-shell-version");
                string originalOwnership = File.ReadAllText(ownership);
                File.WriteAllText(ownership, originalOwnership.Replace(root, Path.Combine(scratch, "DifferentProduct")));
                Refuses<SecurityException>(restore);
                unchanged();
                File.WriteAllText(ownership, originalOwnership);
                using (var entry = registry.OpenSubKey(ManualInstaller.Product, true)) entry.DeleteValue("QuietUninstallString");
                Refuses<SecurityException>(restore);
                unchanged();
                Register(registry, root);
                Console.WriteLine("PASS missing, mismatched and noncanonical destination; wrong owner root; partial registry write leaves all state unchanged");

                // Reproduce the observed rollback boundary: the installation directory has already been moved.
                Directory.Move(root, Path.Combine(work, "interrupted-fixture"));
                string baseline = Path.Combine(work, "fresh-shell-version");
                string evidence = File.ReadAllText(baseline);
                File.Delete(baseline);
                Refuses<SecurityException>(restore);
                File.WriteAllText(baseline, evidence);
                Refuses<SecurityException>(() => ManualInstaller.RestoreFreshShell(work, root, new[] { root, "" }, registry, desktop, scratch));
                Register(registry, Path.Combine(scratch, "DifferentProduct"));
                Refuses<SecurityException>(restore);
                Require(File.Exists(pending) && File.Exists(first) && File.Exists(second) && Has(registry, ManualInstaller.Product));
                Register(registry, root);
                WriteLink(second, current, "--foreign");
                Refuses<SecurityException>(restore);
                Require(File.Exists(pending) && File.Exists(first) && File.Exists(second) && Has(registry, ManualInstaller.Product));
                WriteLink(second, current);

                using (File.Open(second, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Refuses<IOException>(restore);
                Require(File.Exists(pending) && !File.Exists(first) && File.Exists(second) && Has(registry, ManualInstaller.Product));
                restore();
                restore();
                Require(!File.Exists(pending) && !Directory.Exists(root) && !File.Exists(first) && !File.Exists(second));
                Require(!Has(registry, ManualInstaller.Product) && Has(registry, "CheZhiCampus") && File.Exists(other) && File.Exists(redirectedLink));
                string[] archives = Directory.GetDirectories(worker, "manual-history-*");
                Require(archives.Length == 1 && File.ReadAllText(Path.Combine(archives[0], "finished")) == "fresh");
                Console.WriteLine("PASS absent destination with stale registration and shortcuts; mismatch refusal; partial cleanup retry; unrelated artifacts and independently redirected Programs link preserved");
            }
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(registryPath, false);
            for (int attempt = 0; Directory.Exists(scratch); attempt++) {
                try { Directory.Delete(scratch, true); }
                catch (IOException) {
                    if (attempt == 5) throw;
                    System.Threading.Thread.Sleep(100);
                }
            }
        }
    }
}
