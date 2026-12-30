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
    internal static void RestoreInterrupted(string worker, string root, Action<string, string, string[]> restorePublicShell = null)
    {
        if (!HasInstallerRecovery(Path.Combine(worker, DesktopUpdateLease.ManualDirectory))) return;
        using (DirectoryLease.Open(worker))
        using (DirectoryLease.Open(Path.GetDirectoryName(root)))
            RestoreWithLeases(worker, root, restorePublicShell);
    }

    private static void RestoreWithLeases(string worker, string root, Action<string, string, string[]> restorePublicShell)
    {
        var work = Path.Combine(worker, DesktopUpdateLease.ManualDirectory);
        if (!HasInstallerRecovery(work)) return;
        var destination = ReadDestination(work);
#if CHEZHI_PUBLIC_FIRST_INSTALL
        if (destination == null || !String.Equals(root, destination[0], StringComparison.Ordinal) ||
            !String.Equals(root, ValidateInstallRoot(root, worker), StringComparison.Ordinal))
            throw new SecurityException("Missing or noncanonical public recovery destination.");
#endif
        string id = destination == null ? "" : destination[1];
        if (destination != null && (!String.Equals(destination[0], root, StringComparison.OrdinalIgnoreCase) ||
            (id == "") != SameVolume(worker, root)))
            throw new SecurityException("恢复目标与原安装记录不一致。");
        bool shellOnly = !DesktopUpdateLease.HasManualRecovery(work);
        var pending = Path.Combine(work, shellOnly ? ShellRetry : DesktopUpdateLease.ManualPending);
        var marker = new FileInfo(pending);
        if (marker.Length == 0 || marker.Length > 25)
            throw new SecurityException("手动安装恢复记录无效。");
        string saved = File.ReadAllText(pending);
        bool damaged = saved.StartsWith("damaged:", StringComparison.Ordinal);
        if (damaged) saved = saved.Substring("damaged:".Length);
        Version installed = null;
        if (saved != "fresh" &&
            (!Regex.IsMatch(saved, @"\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z") ||
             !Version.TryParse(saved, out installed)))
            throw new SecurityException("手动安装恢复版本无效。");

        if (damaged && installed == null)
            throw new SecurityException("手动修复记录缺少原版本。");

        // Do not move any installation files until the previous Setup image is no longer in use.
        var image = Path.Combine(work, "VelopackSetup.exe");
        using (DirectoryLease.Open(work))
        using (var setup = DirectoryLease.OpenObject(image, false, exclusive: true))
        {
            var backup = BackupDirectory(work, root, id);
            string[] identities = ReadTreeEvidence(work);
            if ((identities[0] == "-") != (installed == null)) throw new SecurityException("安装恢复记录与原目录不符。");
            using (var backupLease = DirectoryLease.Open(backup)) {
                if (backupLease.ObjectID != identities[1]) throw new SecurityException("安装备份目录身份已变更。");
                if (id != "" && Directory.Exists(backup)) DesktopUpdateLease.PreparePrivateBackupDirectory(backup, false);
#if CHEZHI_PUBLIC_FIRST_INSTALL
                string jobRecord = Path.Combine(work, SetupJob);
                if (PathExists(jobRecord)) ManualInstallerProcess.RequireStoppedJob(ReadSmallRecord(jobRecord));
#endif
                var previous = Path.Combine(backup, "previous");
                bool hasPrevious = Directory.Exists(previous);
                CheckInstallationPermissions(root);
                using (var identity = WindowsIdentity.GetCurrent()) {
                    CheckPermission(backup, true, 0x500D0156, identity.User);
                    if (hasPrevious) CheckPermissionTree(previous, 0x500D0156, identity.User);
                }
#if CHEZHI_PUBLIC_FIRST_INSTALL
                if (PathExists(root) && (File.GetAttributes(root) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new SecurityException("Invalid recovery destination.");
#endif
                if (installed != null)
                {
                    if (DirectoryLease.Identity(hasPrevious ? previous : root) != identities[0])
                        throw new SecurityException("原安装目录身份已变更。");
                    if (ReadRecoveryVersion(hasPrevious ? previous : root, damaged) != installed)
                        throw new IOException("旧版备份未通过版本校验。");
                }
#if CHEZHI_PUBLIC_FIRST_INSTALL
                bool recorded = PathExists(Path.Combine(work, ShellEvidence));
                if (shellOnly || recorded)
                {
                    if (installed == null || damaged || PathExists(previous))
                        throw new SecurityException("Inconsistent shell recovery state.");
                    VerifyShellEvidence(work, root, id, installed, false);
                }
#endif
                if (installed == null || hasPrevious)
                {
                    string candidate = null;
                    if (PathExistsOnDisk(root)) {
                        candidate = ReadIdentityRecord(work, "candidate-identity-v1");
                        if (!ValidIdentity(candidate) || DirectoryLease.Identity(root) != candidate)
                            throw new SecurityException("待恢复的安装目录身份已变更。");
                    }
                    if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                        throw new SecurityException("待恢复安装目录类型无效。");
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    if (installed == null)
                    {
                        if (PathExists(root) && (File.GetAttributes(root) & FileAttributes.Directory) == 0)
                            throw new SecurityException("Public recovery destination is not an installation directory.");
                        if (restorePublicShell != null) restorePublicShell(work, root, destination);
                        else using (var uninstall = Registry.CurrentUser.OpenSubKey(UninstallPath, true))
                            RestoreFreshShell(work, root, destination, uninstall,
                            PublicKnownFolder(PublicDesktop), PublicKnownFolder(PublicStartMenu));
                    }
#endif
                    if (Directory.Exists(root))
                        MoveInstallDirectory(root, Path.Combine(backup, "interrupted-" + Guid.NewGuid().ToString("N")), candidate);
                    if (installed != null) MoveInstallDirectory(previous, root, identities[0]);
                }
#if CHEZHI_PUBLIC_FIRST_INSTALL
                // Once previous has moved back, a pending retry validates root in place
                // and skips both moves. Shell ownership failures must not strand the old tree.
                if (installed != null)
                {
                    try
                    {
                        if (restorePublicShell != null) restorePublicShell(work, root, destination);
                        else using (var uninstall = Registry.CurrentUser.OpenSubKey(UninstallPath, true))
                            RestoreUpgradeShell(work, root, destination[1], installed, uninstall,
                            PublicKnownFolder(PublicDesktop), PublicKnownFolder(PublicStartMenu));
                    }
                    catch (Exception error)
                    {
                        if (!shellOnly)
                        {
                            // The old client only recognizes pending. Never release that gate
                            // without an intact, independently retryable shell journal.
                            if (damaged || PathExists(previous)) throw;
                            VerifyShellEvidence(work, root, id, installed, true);
                            MoveDurably(pending, Path.Combine(work, ShellRetry));
                        }
                        throw new IOException("旧版文件已恢复。卸载登记或快捷方式仍有冲突，已单独保留修复记录。请核对冲突后关闭客户端，重新运行本安装包重试。" + error.Message, error);
                    }
                }
#endif
            }
        }
        RetireJournal(worker, work, shellOnly ? ShellRetry : DesktopUpdateLease.ManualPending);
    }

    private static bool PathExistsOnDisk(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private const string ShellRetry = "shell-retry";

    private static bool HasInstallerRecovery(string work)
    {
        bool pending = DesktopUpdateLease.HasManualRecovery(work);
#if CHEZHI_PUBLIC_FIRST_INSTALL
        string retry = Path.Combine(work, ShellRetry);
        bool finished = PathExists(Path.Combine(work, "finished"));
        if ((finished && pending) || (!finished && !pending && !PathExists(retry) && PathExists(Path.Combine(work, ShellEvidence))))
            throw new SecurityException("Incomplete shell journal transition.");
        if (PathExists(retry))
        {
            if (pending || finished ||
                (File.GetAttributes(retry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new SecurityException("Conflicting manual recovery markers.");
            return true;
        }
#endif
        return pending;
    }


    private static Version ReadRecoveryVersion(string root, bool damaged)
    {
        if (!damaged) return ReadInstalledVersion(root);
        bool ignored;
        return ReadRepairableVersion(root, out ignored);
    }

    private static void RetireJournal(string worker, string work, string marker = DesktopUpdateLease.ManualPending)
    {
        // A shell or scanner can hold the Setup directory after the process exits.
        // Commit by renaming the marker inside that directory before archiving it.
        File.Move(Path.Combine(work, marker), Path.Combine(work, "finished"));
        var retired = Path.Combine(worker, "manual-history-" + Guid.NewGuid().ToString("N"));
        try { MoveInstallDirectory(work, retired); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        // The archived files may be needed if Windows or the disk failed during
        // Setup. Keep the installations and only remove our temporary executable.
        try { File.Delete(Path.Combine(retired, "VelopackSetup.exe")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
