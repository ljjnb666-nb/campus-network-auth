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
    internal const string Product = "CheZhiCampusPublic";
#else
    internal const string Product = "CheZhiCampus";
#endif
    private const string MainExe = "CheZhi-LicensedCandidate.exe";
    private const string DestinationFile = "destination.txt";
    internal const string ApplyingFiles = "正在安装应用文件";
    internal const string VerifyingFiles = "正在核验已安装的版本和文件";
    private const string FinalizingFiles = "核验通过，正在完成安装";
    internal const string RestoringFiles = "安装遇到问题，正在恢复安装前的状态";

    internal static string ValidateInstallRoot(string path, string transactionRoot)
    {
        if (String.IsNullOrWhiteSpace(path) || path.IndexOfAny(new[] {'"', '\r', '\n', '\0'}) >= 0 ||
            !Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]") || path.IndexOf(':', 2) >= 0)
            throw new IOException("请选择本机磁盘上的安装目录。");
        var given = path.Replace('/', Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (given.Length < 4 || !String.Equals(root, given, StringComparison.OrdinalIgnoreCase) ||
            Array.Exists(given.Substring(3).Split(Path.DirectorySeparatorChar), part => part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ")))
            throw new IOException("安装目录必须使用本机磁盘的规范路径。");
        if (!String.Equals(Path.GetFileName(root), Product, StringComparison.OrdinalIgnoreCase) ||
            root.StartsWith(transactionRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("安装目录必须是独立的 " + Product + " 文件夹。");
        if (new DriveInfo(Path.GetPathRoot(root)).DriveType != DriveType.Fixed)
            throw new IOException("请选择本机固定磁盘上的安装目录。");
        using (DirectoryLease.Open(Path.GetDirectoryName(root))) { }
        return root;
    }

    private static string ReadRegisteredRoot()
    {
        using (var entry = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Product)) {
            var value = entry == null ? null : entry.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value == null) return null;
            if (entry.GetValueKind("InstallLocation") != RegistryValueKind.String || !(value is string))
                throw new SecurityException("已登记的安装位置格式无效。");
            return (string)value;
        }
    }

    private static string FindInstalledRoot(string defaultRoot, string transactionRoot)
    {
        string registered = ReadRegisteredRoot();
        if (String.IsNullOrWhiteSpace(registered)) return defaultRoot;
        registered = ValidateInstallRoot(registered, transactionRoot);
        bool manifestDamaged;
        if (String.Equals(registered, defaultRoot, StringComparison.OrdinalIgnoreCase) || ReadRepairableVersion(registered, out manifestDamaged) == null)
            return defaultRoot;
        if (ReadRepairableVersion(defaultRoot, out manifestDamaged) != null)
            throw new IOException("发现两处澈知安装，请先确认要保留的安装位置。");
        return registered;
    }

    internal static Version ReadInstalledVersion(string root)
    {
        try
        {
            if ((File.GetAttributes(root) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new SecurityException("安装目录类型无效。");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        var current = Path.Combine(root, "current");
        if ((File.GetAttributes(current) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new SecurityException("当前版本目录类型无效。");
        var manifest = Path.Combine(current, "sq.version");
        if ((File.GetAttributes(manifest) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new SecurityException("当前版本清单类型无效。");

        var xml = new XmlDocument { XmlResolver = null };
        using (var reader = XmlReader.Create(manifest, new XmlReaderSettings {
            DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 32768 }))
            xml.Load(reader);
        var ns = new XmlNamespaceManager(xml.NameTable);
        ns.AddNamespace("n", "http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd");
        var metadata = xml.SelectNodes("/n:package/n:metadata", ns);
        if (metadata.Count != 1 || Value(metadata[0], ns, "id") != Product ||
            Value(metadata[0], ns, "mainExe") != MainExe || Value(metadata[0], ns, "os") != "win" ||
            Value(metadata[0], ns, "machineArchitecture") != "x64")
            throw new InvalidDataException("当前安装的产品标识或平台不匹配。");
        var version = Value(metadata[0], ns, "version");
        if (!Regex.IsMatch(version, @"\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z"))
            throw new InvalidDataException("当前安装的版本号无效。");
        return Version.Parse(version);
    }

    // Missing/malformed XML is recoverable only when the existing main
    // executable already matches this package's exact version-stamped payload.
    // A wrong product, a valid newer version, or a linked path never falls back.
    internal static Version ReadRepairableVersion(string root, out bool damaged)
    {
        damaged = false;
        try { return ReadInstalledVersion(root); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (XmlException) { }

        var current = Path.Combine(root, "current");
        string expected;
        if (Directory.Exists(current) && ManualInstallerBuild.ExpectedFiles.TryGetValue(MainExe, out expected) &&
            MatchesInstalledFile(current, MainExe, expected))
        {
            damaged = true;
            return Version.Parse(ManualInstallerBuild.Version);
        }
        throw new InvalidDataException("当前版本清单无法读取，且不能确认这是此安装包的同一版本。为防止降级或覆盖，已保留原文件；请联系售后确认原版本。");
    }

    private static string Value(XmlNode metadata, XmlNamespaceManager ns, string field)
    {
        var nodes = metadata.SelectNodes("n:" + field, ns);
        if (nodes.Count != 1) throw new InvalidDataException("当前安装清单缺少唯一的 " + field + "。");
        return nodes[0].InnerText;
    }

    internal static bool MatchesInstalledFile(string directory, string name, string expected)
    {
        var path = Path.Combine(directory, name);
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new SecurityException("安装文件类型无效。");
            using (var file = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "") == expected;
        }
        catch (FileNotFoundException) { return false; }
    }

    private static bool IsHealthy(string root)
    {
        var current = Path.Combine(root, "current");
        foreach (var file in ManualInstallerBuild.ExpectedFiles)
            if (!MatchesInstalledFile(current, file.Key, file.Value)) return false;
        return true;
    }

    private static void RequireStopped()
    {
        foreach (var name in new[] { "CheZhi-LicensedCandidate", "澈知科技-源码重建", "ESurfingClient" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            if (processes.Length != 0)
                throw new InvalidOperationException("客户端或校园网认证核心仍在运行。请在方便维护时从程序内正常退出，再运行安装包。");
        }
    }

    private static void RunSetup(string setup, string installRoot)
    {
        using (var directories = DirectoryLease.Open(Path.GetDirectoryName(setup)))
        using (var input = OpenVerifiedSetup(setup, ManualInstallerBuild.SetupBytes, ManualInstallerBuild.SetupSHA256))
        {
#if CHEZHI_PUBLIC_FIRST_INSTALL
            string jobRecord = Path.Combine(Path.GetDirectoryName(setup), SetupJob);
            var exitCode = ManualInstallerProcess.Run(setup, installRoot,
                PathExists(jobRecord) ? ReadSmallRecord(jobRecord) : null);
#else
            var exitCode = ManualInstallerProcess.Run(setup, installRoot);
#endif
            if (exitCode != 0)
                throw new IOException("Velopack 安装未完成，退出码：" + exitCode + "。");
            if (installRoot != null)
            {
                var registered = ReadRegisteredRoot();
                if (String.IsNullOrEmpty(registered) || !String.Equals(Path.GetFullPath(registered).TrimEnd(Path.DirectorySeparatorChar),
                    installRoot, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("安装器未登记所选位置，无法确认后续升级位置。");
            }
        }
    }

    internal static FileStream OpenVerifiedSetup(string path, long bytes, string expected)
    {
        if (bytes <= 0 || bytes > 512L * 1024 * 1024 || !Regex.IsMatch(expected ?? "", @"\A[A-F0-9]{64}\z"))
            throw new SecurityException("安装包缺少有效的内层校验信息。");
        var handle = DirectoryLease.OpenObject(path, false);
        FileStream input = null;
        try {
            input = new FileStream(handle, FileAccess.Read);
            using (var sha = SHA256.Create()) {
                if (input.Length != bytes || BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "") != expected)
                    throw new SecurityException("内层安装文件未通过完整性校验。");
            }
            return input;
        } catch {
            if (input == null) handle.Dispose(); else input.Dispose();
            throw;
        }
    }

    private static FileStream LockDesktop()
    {
        var lease = DesktopUpdateLease.TryAcquireDefault();
        if (lease == null)
            throw new InvalidOperationException("已有安装操作，请先确认现有安装状态。");
        try
        {
            if (DesktopUpdateLease.NeedsRecoveryDefault())
                throw new InvalidOperationException("已有待恢复的自动更新，请先恢复现有安装。");
            RequireStopped();
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    // This conservative minimum is not a reservation: Setup may consume
    // additional space and other processes can allocate after the check.
    private static void RequireMinimumSetupSpace(string worker, string root, Stream resource)
    {
        long bytes = resource.CanSeek ? resource.Length - resource.Position : 0;
        var workVolume = new DriveInfo(Path.GetPathRoot(worker));
        var installVolume = new DriveInfo(Path.GetPathRoot(root));
        if (!ManualInstallPolicy.HasMinimumSetupSpace(bytes, workVolume.AvailableFreeSpace, installVolume.AvailableFreeSpace, SameVolume(worker, root)))
            throw new IOException("安装磁盘或系统事务盘剩余空间不足，未移动原安装。请释放空间或选择空间更充足的本地磁盘。");
    }

    internal static void ApplySetup(string worker, string root, Version installed, Version target, Stream resource, Action<string> launch,
        bool damagedManifest = false, Action<string> report = null, string confirmed = null)
    {
        using (DirectoryLease.Open(Path.GetDirectoryName(worker)))
        using (DirectoryLease.Open(Path.GetDirectoryName(root)))
            ApplySetupWithLeases(worker, root, installed, target, resource, launch, damagedManifest, report, confirmed);
    }

    private static void ApplySetupWithLeases(string worker, string root, Version installed, Version target, Stream resource, Action<string> launch,
        bool damagedManifest, Action<string> report, string confirmed)
    {
        CheckInstallationPermissions(root);
        if (report != null) report("正在检查磁盘空间并准备安装文件");
        RequireMinimumSetupSpace(worker, root, resource);
        var work = Path.Combine(worker, DesktopUpdateLease.ManualDirectory);
        if (HasInstallerRecovery(work))
            throw new IOException("已有未完成的手动安装。");
        if (Directory.Exists(work))
            MoveInstallDirectory(work, Path.Combine(worker, "manual-preparation-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(work);
        var setup = Path.Combine(work, "VelopackSetup.exe");
        using (var output = new FileStream(setup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            resource.CopyTo(output);
            output.Flush(true);
        }
        var backupId = SameVolume(worker, root) ? "" : Guid.NewGuid().ToString("N");
        var backup = BackupDirectory(work, root, backupId);
        if (backupId != "") DesktopUpdateLease.PreparePrivateBackupDirectory(backup, true);
        string oldTree = installed == null ? "-" : DirectoryLease.Identity(root);
        if (confirmed != null && confirmed != oldTree) throw new SecurityException("安装目录身份已变更。");
        string backupIdentity = DirectoryLease.Identity(backup);
        WriteJournalFile(Path.Combine(work, "tree-identities-v1"), oldTree + "\n" + backupIdentity);
        WriteJournalFile(Path.Combine(work, DestinationFile), root + "\n" + backupId);
        var pending = Path.Combine(work, DesktopUpdateLease.ManualPending);
        var preparation = Path.Combine(work, "preparing");
        WriteJournalFile(preparation, installed == null ? "fresh" :
            (damagedManifest ? "damaged:" : "") + installed.ToString());
#if CHEZHI_PUBLIC_FIRST_INSTALL
        if (report != null) report("正在保存安装状态和快捷方式");
        using (var uninstall = Registry.CurrentUser.OpenSubKey(UninstallPath))
        {
            if (installed != null)
                CaptureUpgradeShell(work, root, backupId, installed, target, uninstall,
                    PublicKnownFolder(PublicDesktop), PublicKnownFolder(PublicStartMenu));
            else CaptureFreshShellBaseline(work, root, backupId, target, uninstall,
                    PublicKnownFolder(PublicDesktop), PublicKnownFolder(PublicStartMenu));
        }
#endif
        File.Move(preparation, pending);
        try
        {
            using (var retained = DirectoryLease.Open(backup)) {
                if (retained.ObjectID != backupIdentity) throw new SecurityException("安装备份目录身份已变更。");
                if (installed != null)
                    MoveInstallDirectory(root, Path.Combine(backup, "previous"), oldTree);
            }
            if (report != null) report(ApplyingFiles);
            var candidateStage = Path.Combine(Path.GetDirectoryName(root), "." + Product + "-prepare-" + Guid.NewGuid().ToString("N"));
            DirectoryLease.CreateExclusive(candidateStage);
            string candidateIdentity = DirectoryLease.Identity(candidateStage);
            WriteJournalFile(Path.Combine(work, "candidate-identity-v1"), candidateIdentity);
            MoveInstallDirectory(candidateStage, root, candidateIdentity);
            using (var candidate = DirectoryLease.Open(root)) {
                if (candidate.ObjectID != candidateIdentity) throw new SecurityException("待安装目录身份已变更。");
                CheckInstallationPermissions(root);
                launch(setup);
                CheckInstallationPermissions(root);
                if (report != null) report(VerifyingFiles);
                if (ReadInstalledVersion(root) != target || !IsHealthy(root))
                    throw new IOException("安装结果未通过版本和文件校验。");
            }
        }
        catch (ManualInstallerProcess.SetupStopUnconfirmedException)
        {
            // Preserve the journal for a subsequent recovery run; do not race
            // late installer writes with rollback.
            throw;
        }
        catch (Exception failure)
        {
            if (report != null) report(RestoringFiles);
            try { RestoreInterrupted(worker, root); }
            catch (Exception recovery)
            {
                throw new IOException(failure.Message + " 恢复尚未完成：" + recovery.Message,
                    new AggregateException(failure, recovery));
            }
            throw;
        }
        if (report != null) report(FinalizingFiles);
        RetireJournal(worker, work);
    }


    [STAThread]
    private static int Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(local)) throw new IOException("无法定位当前用户的安装目录。");
            var defaultRoot = Path.Combine(local, Product);
            var transactionRoot = Path.Combine(local, DesktopUpdateLease.RootName);
            if (HasInstallerRecovery(Path.Combine(transactionRoot, "worker", DesktopUpdateLease.ManualDirectory)))
            {
                ShowInstallProgress("恢复澈知科技安装", report => {
                    using (LockDesktop()) {
                        var worker = DesktopUpdateLease.PrepareWorkerDirectory();
                        var destination = ReadDestination(Path.Combine(worker, DesktopUpdateLease.ManualDirectory));
#if CHEZHI_PUBLIC_FIRST_INSTALL
                        if (destination == null) throw new SecurityException("Missing public recovery destination.");
#endif
                        var recoveryRoot = ValidateInstallRoot(destination == null ? defaultRoot : destination[0], transactionRoot);
                        string registered = ReadRegisteredRoot();
                        if (!String.IsNullOrEmpty(registered) && !String.Equals(ValidateInstallRoot(registered, transactionRoot), recoveryRoot, StringComparison.OrdinalIgnoreCase))
                            throw new SecurityException("当前登记位置与待恢复的安装不一致。");
                        report("正在恢复安装前的状态");
                        RestoreInterrupted(worker, recoveryRoot);
                    }
                }, standaloneRecovery: true);
                return 1;
            }
            var registeredRoot = FindInstalledRoot(defaultRoot, transactionRoot);
            var root = registeredRoot;
            var target = Version.Parse(ManualInstallerBuild.Version);
            bool damaged;
            var installed = ReadRepairableVersion(root, out damaged);
            var repairing = installed == target;
            if (!ManualInstallPolicy.ShouldInstall(installed, target, repairing && !damaged && IsHealthy(root)))
            {
                MessageBox.Show("已安装 " + target + "，无需重复安装。", Product);
                return 0;
            }
            if (installed == null)
            {
                using (var picker = new FolderBrowserDialog {
                    Description = "选择安装位置。安装器将在所选位置下创建 " + Product + " 文件夹。",
                    SelectedPath = local,
                    ShowNewFolderButton = true })
                {
                    if (picker.ShowDialog() != DialogResult.OK) return 0;
                    root = ValidateInstallRoot(Path.Combine(picker.SelectedPath, Product), transactionRoot);
                }
                if (ReadInstalledVersion(root) != null)
                    throw new IOException("所选位置已有程序。请通过原安装位置升级，或选择其他位置。");
            }
            var installTitle = (repairing ? "修复" : installed == null ? "安装" : "更新") + "澈知科技 " + target;
            var confirmed = installed == null ? "-" : DirectoryLease.Identity(root);
            if (!ConfirmInstallation(installTitle, root, installed, repairing)) return 0;
            ShowInstallProgress(installTitle, report => {
                using (var identity = WindowsIdentity.GetCurrent()) {
                    bool created;
                    using (var instance = new Mutex(false, @"Local\CheZhiCampus-" + identity.User.Value + "-instance", out created)) {
                        if (!created) throw new InvalidOperationException("客户端仍在运行，请正常退出后重试。");
                        using (LockDesktop()) {
                            var destination = ValidateInstallRoot(root, transactionRoot);
                            bool currentDamaged;
                            if (!String.Equals(registeredRoot, FindInstalledRoot(defaultRoot, transactionRoot), StringComparison.OrdinalIgnoreCase) ||
                                !Object.Equals(installed, ReadRepairableVersion(destination, out currentDamaged)) || currentDamaged != damaged)
                                throw new InvalidOperationException("安装状态已变化，请重新运行安装包。");
                            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("VelopackSetup")) {
                                if (resource == null || resource.Length != ManualInstallerBuild.SetupBytes)
                                    throw new SecurityException("内层安装资源大小与构建记录不符。");
                                ApplySetup(DesktopUpdateLease.PrepareWorkerDirectory(), destination, installed, target, resource,
                                    setup => RunSetup(setup, String.Equals(destination, defaultRoot, StringComparison.OrdinalIgnoreCase) ? null : destination),
                                    damaged, report, confirmed);
                            }
                        }
                    }
                }
            });
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(SafeFailureText(ex), Product, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    internal static string SafeFailureText(Exception error)
    {
        if (error is UnsafeInstallPermissionsException || error.InnerException is UnsafeInstallPermissionsException)
            return "安装位置的权限不安全。请选择仅由你或管理员管理的本机目录，或联系支持。";
        if (error is ManualInstallerProcess.SetupStopUnconfirmedException)
            return "安装程序尚未确认停止。请重启 Windows 后重新运行此安装包。";
        if (error is SecurityException)
            return "安装文件或恢复记录未通过校验。请保留现有文件，并联系澈知科技支持。";
        return "安装未完成。若提示恢复，请重新运行同一安装包。若仍无法完成，请联系澈知科技支持。";
    }
}
