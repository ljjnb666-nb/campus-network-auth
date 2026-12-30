using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static partial class ManualInstaller
{
#if CHEZHI_PUBLIC_FIRST_INSTALL
    private const string SetupJob = "setup-job-v1";
    private const string ShellEvidence = "shell-conflict-v1";

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    private static void MoveDurably(string source, string destination)
    {
        // MOVEFILE_WRITE_THROUGH, no replacement and no cross-volume copy.
        if (!MoveFileEx(source, destination, 8))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
    }

    private static string DigestFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new SecurityException("Invalid recovery input.");
        using (var file = File.OpenRead(path))
        using (var sha = System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
    }

    // Only released versions with a complete, pinned file set may release the startup gate.
    private static readonly System.Collections.Generic.Dictionary<string, string[]> RollbackBinaries =
        new System.Collections.Generic.Dictionary<string, string[]> {
            { "1.0.0", new[] { "71B342F4E2C89731242F1D3121ED4915EB684B50C117AAD2986E9109A04C72EF", "72BDB889937A81570661F7A5CCFB8B02008FEB22DAE3D48F968C66F0B0D81D79" } },
            { "1.0.1", new[] { "BFA8B1789F7C65FC315549F297F528741CE6E5F0D313ED1038E8FEE10F9BD54B", "EA45F0F5466AC6E9ABBF88F81D55519CA1D118F504C8F90D4E1C0B5759843654" } },
            { "1.0.2", new[] { "5813D581CC8078B0C6FB4028A33E7E1327E0F2A4BC6308BA104BC9E0E200DCFB", "19EA70E9C1CC14C86FCB320D4218ACE349A95A859BE0E19F1AFFF4936D845C23" } },
            { "1.0.3", new[] { "3DEBA11B5560CBC5924F544454A4D5D46D52ADADFF50683FD8BA19E8FC313875", "100B896395A0E728280BA2AEDCC6B492CD4FB21E064B46E09A5547A21F4F20C3" } },
            { "1.0.4", new[] { "F061EB85FD9B7A737E33439958765857B79583E8522715EB4E7D6A405C76478E", "CDE0675BA841734D6E7370B4D5B15A476F18A6663509B7DD259E183F0663D267" } },
            { "1.0.5", new[] { "BC72773F6C2B65043690FCD4F5F04FDAA6C28830B864070DE29190D760A3F4D0", "E33958CF27877452221E32FAE26FF527049B2DE55839CB5A9396F91B59EA786D" } }
        };

    private static bool KnownRollbackVersion(Version installed)
    {
        return RollbackBinaries.ContainsKey(installed.ToString());
    }

    private static void VerifyShellEvidence(string work, string root, string id, Version installed, bool create)
    {
        var current = Path.Combine(root, "current");
        string[] binaries;
        if (!RollbackBinaries.TryGetValue(installed.ToString(), out binaries) || ReadInstalledVersion(root) != installed ||
            !MatchesInstalledFile(current, "CheZhi-LicensedCandidate.exe", binaries[0]) ||
            !MatchesInstalledFile(current, "CheZhi-LicensedCandidate.exe.config", "D2454CE86D947FCD72BB3A6A5056F63E98E590050DE4E5EC60A3872D35417DCC") ||
            !MatchesInstalledFile(current, "chezhi_license_sdk.dll", "2AA42930FAB6503EF077CAC1DA45D34E10517E28AB5ECA7D0FB58224F4BF8ADD") ||
            !MatchesInstalledFile(current, "CheZhi.Update.exe", binaries[1]) ||
            !MatchesInstalledFile(current, "Velopack.dll", "56CE5247B40CA20F6EBFFA7CB388FB847BD666BA778D85B7494FD8F10F263E17") ||
            !MatchesInstalledFile(current, "Newtonsoft.Json.dll", "E0C40CFC6AA59C6DCA061D5054FAA9DD6EC8C8F1E626E34B713C157A9EB202B3"))
            throw new IOException("无法确认旧版安装文件完整，仍保留安装恢复标记。");
        var state = UpgradeBaseline(work, root, id, installed);
        if (ReadSmallRecord(Path.Combine(work, "upgrade-baseline-v1")) != state)
            throw new SecurityException("Previous installation or shell snapshot changed.");
        var evidence = Path.Combine(work, ShellEvidence);
        if (create && !PathExists(evidence))
        {
            string temp = evidence + "." + Guid.NewGuid().ToString("N");
            WriteJournalFile(temp, state);
            MoveDurably(temp, evidence);
        }
        if (ReadSmallRecord(evidence) != state) throw new SecurityException("Shell recovery evidence mismatch.");
    }

    private static string UpgradeBaseline(string work, string root, string id, Version installed)
    {
        return root + "\n" + id + "\n" + installed + "\n" + ManualInstallerBuild.Version + "\n" +
            DigestFile(Path.Combine(root, "Update.exe")) + "\n" + DigestFile(Path.Combine(root, "current", "sq.version")) + "\n" +
            DigestFile(Path.Combine(work, SetupJob)) + "\n" + DigestFile(Path.Combine(work, UpgradeShellFile));
    }

    private static string ReadSmallRecord(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 16384 || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new SecurityException("Invalid recovery evidence.");
        return File.ReadAllText(path);
    }

    private const string FreshShellFile = "fresh-shell-version";
    private const string UninstallPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    private static bool PathExists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static readonly Guid PublicDesktop = new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    private static readonly Guid PublicStartMenu = new Guid("625B53C3-AB48-4EC1-BA1F-A1EF4146FC19");

    [System.Runtime.InteropServices.DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);

    private static string PublicKnownFolder(Guid folder)
    {
        IntPtr path;
        int result = SHGetKnownFolderPath(ref folder, 0, IntPtr.Zero, out path);
        try
        {
            if (result != 0 || path == IntPtr.Zero) throw new SecurityException("Cannot resolve the public shortcut folder.");
            return System.Runtime.InteropServices.Marshal.PtrToStringUni(path);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(path); }
    }

    private static string[] PublicLinks(string desktop, string startMenu)
    {
        var paths = new System.Collections.Generic.List<string>();
        if (String.IsNullOrEmpty(startMenu)) throw new SecurityException("Cannot identify the current user Start Menu.");
        // Velopack 1.2.161 uses FOLDERID_StartMenu + Programs, even if FOLDERID_Programs is redirected.
        foreach (var folder in new[] { desktop, Path.Combine(startMenu, "Programs") })
        {
            if (String.IsNullOrEmpty(folder) || !Path.IsPathRooted(folder) ||
                new DriveInfo(Path.GetPathRoot(folder)).DriveType != DriveType.Fixed)
                throw new SecurityException("Cannot identify the current user's local shortcut folder.");
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
                if (PathExists(dir.FullName) &&
                    (File.GetAttributes(dir.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new SecurityException("Shortcut folder is not a normal local directory.");
            var path = Path.Combine(folder, Product + ".lnk");
            if (!paths.Exists(existing => EqualPath(existing, path))) paths.Add(path);
        }
        return paths.ToArray();
    }

    internal static void CaptureFreshShellBaseline(string work, string root, string backupId, Version target, RegistryKey uninstall, string desktop, string startMenu)
    {
        using (var entry = uninstall == null ? null : uninstall.OpenSubKey(Product))
        {
            if (entry != null) throw new SecurityException("Public uninstall registration already exists.");
        }
        var links = PublicLinks(desktop, startMenu);
        foreach (var link in links)
            if (PathExists(link)) throw new SecurityException("A public shortcut already exists.");
        WriteJournalFile(Path.Combine(work, FreshShellFile), FreshShellRecord(root, backupId, target.ToString(3), links));
    }

    private static bool EqualPath(string first, string second)
    {
        return String.Equals(first, second, StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] ShellValues = { "DisplayName", "DisplayVersion", "InstallLocation", "DisplayIcon",
        "UninstallString", "QuietUninstallString", "InstallDate", "Publisher", "EstimatedSize", "NoModify", "NoRepair", "Language" };

    // Index by the fixed allow-list. Never replay a registry path or value name from disk.
    private static object[] ReadRegistration(RegistryKey uninstall)
    {
        using (var entry = uninstall == null ? null : uninstall.OpenSubKey(Product))
        {
            if (entry == null) return null;
            var values = new object[ShellValues.Length];
            if (entry.SubKeyCount != 0) throw new SecurityException("Unexpected uninstall subkeys.");
            foreach (var name in entry.GetValueNames())
            {
                int index = Array.FindIndex(ShellValues, n => EqualPath(n, name));
                var kind = entry.GetValueKind(name);
                if (index < 0 || (kind != RegistryValueKind.String && kind != RegistryValueKind.DWord))
                    throw new SecurityException("Unrecognized uninstall data.");
                values[index] = entry.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (values[index] == null) throw new IOException("Registration changed during read.");
            }
            return values;
        }
    }

    private static bool Owned(object[] values, string root, string version)
    {
        var command = "\"" + Path.Combine(root, "Update.exe") + "\" --uninstall";
        return values != null && (values[0] as string) == Product && (values[1] as string) == version &&
            EqualPath(values[2] as string, root) && EqualPath(values[3] as string, Path.Combine(root, "current", MainExe)) &&
            EqualPath(values[4] as string, command) && EqualPath(values[5] as string, command + " --silent");
    }

    private static bool CheckOwnedRegistration(RegistryKey uninstall, string root, string version)
    {
        var values = ReadRegistration(uninstall);
        if (values == null) return false;
        if (!Owned(values, root, version)) throw new SecurityException("Foreign uninstall registration.");
        return true;
    }

    private static string EncodeRegistration(object[] values)
    {
        if (values == null) return "-";
        return String.Join("|", Array.ConvertAll(values, value => value == null ? "-" :
            value is int ? "D" + Convert.ToBase64String(BitConverter.GetBytes((int)value)) :
            "S" + Convert.ToBase64String(Encoding.Unicode.GetBytes((string)value))));
    }

    private static object[] DecodeRegistration(string record)
    {
        if (record == "-") return null;
        var fields = record.Split('|');
        if (fields.Length != ShellValues.Length) throw new SecurityException("Invalid registration snapshot.");
        var values = new object[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i] == "-") continue;
            var bytes = Convert.FromBase64String(fields[i].Substring(1));
            if (fields[i][0] == 'D') values[i] = BitConverter.ToInt32(bytes, 0);
            else values[i] = Encoding.Unicode.GetString(bytes);
        }
        if (EncodeRegistration(values) != record) throw new SecurityException("Invalid registration encoding.");
        return values;
    }

    private static string LinkSnapshot(string path, string root)
    {
        if (!CheckOwnedShortcut(path, root)) return "-";
        if (new FileInfo(path).Length > 1048576) throw new IOException("Unexpected shortcut size.");
        return Convert.ToBase64String(File.ReadAllBytes(path));
    }

    private const string UpgradeShellFile = "upgrade-shell-v1";
    internal static void CaptureUpgradeShell(string work, string root, string id, Version installed, Version target,
        RegistryKey uninstall, string desktop, string startMenu)
    {
        var paths = PublicLinks(desktop, startMenu);
        var before = ReadRegistration(uninstall);
        if (before != null && !Owned(before, root, installed.ToString()))
            throw new SecurityException("Unexpected previous registration.");
        var header = FreshShellRecord(root, id, target.ToString(3), paths) + "\n" + installed;
        var snapshot = header + "\n" + EncodeRegistration(before);
        foreach (var path in paths) snapshot += "\n" + LinkSnapshot(path, root);
        if (Encoding.UTF8.GetByteCount(snapshot) > 4194304) throw new IOException("Shell snapshot too large.");
        WriteJournalFile(Path.Combine(work, UpgradeShellFile), snapshot);
        if (KnownRollbackVersion(installed) && installed < target)
        {
            WriteJournalFile(Path.Combine(work, SetupJob), Guid.NewGuid().ToString("N"));
            WriteJournalFile(Path.Combine(work, "upgrade-baseline-v1"), UpgradeBaseline(work, root, id, installed));
        }
    }

    // A crash while recreating a missing registration can leave a prefix of our own writes.
    // Only resume that exact prefix with a matching durable intent. Never delete a partial key.
    private static bool RestoringPrefix(string intent, string snapshot, object[] current, object[] before)
    {
        if (before == null || !PathExists(intent)) return false;
        var info = new FileInfo(intent);
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            info.Length > 4194304 || File.ReadAllText(intent) != snapshot) return false;
        bool gap = false;
        for (int i = 0; i < before.Length; i++)
        {
            if (current[i] == null && before[i] != null) gap = true;
            if (current[i] != null && (gap || !Object.Equals(current[i], before[i]))) return false;
        }
        return true;
    }

    internal static void RestoreUpgradeShell(string work, string root, string id, Version installed,
        RegistryKey uninstall, string desktop, string startMenu)
    {
        var file = new FileInfo(Path.Combine(work, UpgradeShellFile));
        if (!file.Exists || file.Length > 4194304 || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new SecurityException("Missing or invalid upgrade shell snapshot. Recovery remains pending.");
        var paths = PublicLinks(desktop, startMenu);
        var header = FreshShellRecord(root, id, ManualInstallerBuild.Version, paths) + "\n" + installed + "\n";
        var snapshot = File.ReadAllText(file.FullName);
        if (!snapshot.StartsWith(header, StringComparison.Ordinal)) throw new SecurityException("Mismatched upgrade snapshot.");
        var records = snapshot.Substring(header.Length).Split('\n');
        if (records.Length != paths.Length + 1) throw new SecurityException("Invalid shortcut count.");
        var before = DecodeRegistration(records[0]);
        if (before != null && !Owned(before, root, installed.ToString())) throw new SecurityException("Invalid previous registration.");
        var current = ReadRegistration(uninstall);
        var intent = Path.Combine(work, "recreate-uninstall-v1");
        if (current != null && !Owned(current, root, ManualInstallerBuild.Version) && !Owned(current, root, installed.ToString())
            && !RestoringPrefix(intent, snapshot, current, before))
            throw new SecurityException("Foreign uninstall registration.");
        var temps = new string[paths.Length];
        try
        {
            // Validate all live and saved links before touching any destination.
            for (int i = 0; i < paths.Length; i++)
            {
                if (LinkSnapshot(paths[i], root) == records[i + 1] || records[i + 1] == "-") continue;
                var temp = Path.Combine(Path.GetDirectoryName(paths[i]), Guid.NewGuid().ToString("N") + ".lnk");
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    temps[i] = temp;
                    var bytes = Convert.FromBase64String(records[i + 1]);
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                if (LinkSnapshot(temp, root) != records[i + 1]) throw new SecurityException("Invalid saved shortcut.");
            }
            for (int i = 0; i < paths.Length; i++)
            {
                bool exists = CheckOwnedShortcut(paths[i], root);
                if (temps[i] != null)
                {
                    if (exists) File.Replace(temps[i], paths[i], null);
                    else File.Move(temps[i], paths[i]);
                    temps[i] = null;
                }
                else if (exists && records[i + 1] == "-") File.Delete(paths[i]);
                if (LinkSnapshot(paths[i], root) != records[i + 1]) throw new IOException("Shortcut restore incomplete.");
            }
        }
        finally { foreach (var temp in temps) if (temp != null) File.Delete(temp); }
        if (EncodeRegistration(ReadRegistration(uninstall)) != EncodeRegistration(current))
            throw new IOException("Registration changed during recovery.");
        if (records[0] == EncodeRegistration(current)) return;
        if (uninstall == null) throw new IOException("Uninstall registry unavailable.");
        if (before != null && current == null && !PathExists(intent)) WriteJournalFile(intent, snapshot);
        if (before == null) uninstall.DeleteSubKey(Product, false);
        else using (var entry = uninstall.CreateSubKey(Product))
        {
            for (int i = 0; i < before.Length; i++)
                if (before[i] == null) entry.DeleteValue(ShellValues[i], false);
                else entry.SetValue(ShellValues[i], before[i], before[i] is int ? RegistryValueKind.DWord : RegistryValueKind.String);
            entry.Flush();
        }
        if (EncodeRegistration(ReadRegistration(uninstall)) != records[0]) throw new IOException("Registration restore incomplete.");
    }

    private static bool CheckOwnedShortcut(string path, string root)
    {
        if (!PathExists(path)) return false;
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new SecurityException("Public shortcut is not a normal file.");
        object shell = null, shortcut = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
            shortcut = ((dynamic)shell).CreateShortcut(path);
            dynamic link = shortcut;
            var current = Path.Combine(root, "current");
            if (!EqualPath((string)link.TargetPath, Path.Combine(current, MainExe)) ||
                !EqualPath((string)link.WorkingDirectory, current) || (string)link.Arguments != "")
                throw new SecurityException("Public shortcut does not belong to this transaction.");
            return true;
        }
        finally
        {
            if (shortcut != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
            if (shell != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }

    private static string FreshShellRecord(string root, string backupId, string version, string[] paths)
    {
        return version + "\n" + root + "\n" + backupId + "\n" + String.Join("\n", paths);
    }

    internal static void RestoreFreshShell(string work, string root, string[] destination, RegistryKey uninstall, string desktop, string startMenu)
    {
        var baseline = Path.Combine(work, FreshShellFile);
        var meta = new FileInfo(baseline);
        if (!meta.Exists || (meta.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || meta.Length > 16384)
            throw new SecurityException("Missing or invalid fresh public shell baseline. Recovery remains pending.");
        var paths = PublicLinks(desktop, startMenu);
        var version = ManualInstallerBuild.Version;
        if (destination == null || destination.Length != 2 || destination[0] != root ||
            File.ReadAllText(baseline) != FreshShellRecord(root, destination[1], version, paths))
            throw new SecurityException("Public shell baseline does not match the install destination, version, or shortcut folders.");
        // Validate every artifact before mutating any. Missing artifacts are also valid on retry.
        CheckOwnedRegistration(uninstall, root, version);
        foreach (var path in paths) CheckOwnedShortcut(path, root);
        foreach (var path in paths)
            if (CheckOwnedShortcut(path, root)) File.Delete(path);
        if (CheckOwnedRegistration(uninstall, root, version))
            uninstall.DeleteSubKey(Product, false);
        // Leave pending in place on any failure. RetireJournal is only called after shell and files recover.
        foreach (var path in paths)
            if (PathExists(path)) throw new IOException("Public shortcut remains after recovery.");
        using (var entry = uninstall == null ? null : uninstall.OpenSubKey(Product))
            if (entry != null) throw new IOException("Public uninstall registration remains after recovery.");
    }
#endif
}
