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

internal static class ManualInstaller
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

    internal static bool ShouldInstall(Version installed, Version target, bool healthy)
    {
        if (installed == null) return true;
        if (installed > target)
            throw new InvalidOperationException("已安装版本 " + installed + " 高于安装包版本 " + target + "，已拒绝降级。");
        return installed < target || !healthy;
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
    internal static bool HasMinimumSetupSpace(long setupBytes, long workerAvailable, long targetAvailable, bool sharedVolume)
    {
        const long WorkingReserve = 128L * 1024L * 1024L;
        if (setupBytes <= 0 || setupBytes > (Int64.MaxValue - WorkingReserve) / 3) return false;
        return sharedVolume ? workerAvailable >= 3 * setupBytes + WorkingReserve :
            workerAvailable >= setupBytes && targetAvailable >= 2 * setupBytes + WorkingReserve;
    }

    private static void RequireMinimumSetupSpace(string worker, string root, Stream resource)
    {
        long bytes = resource.CanSeek ? resource.Length - resource.Position : 0;
        var workVolume = new DriveInfo(Path.GetPathRoot(worker));
        var installVolume = new DriveInfo(Path.GetPathRoot(root));
        if (!HasMinimumSetupSpace(bytes, workVolume.AvailableFreeSpace, installVolume.AvailableFreeSpace, SameVolume(worker, root)))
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

    internal sealed class UnsafeInstallPermissionsException : SecurityException { }

    internal static void CheckInstallationPermissions(string root)
    {
        const int ancestorMutation = 0x500D0150;
        const int treeMutation = ancestorMutation | 6;
        using (var identity = WindowsIdentity.GetCurrent())
        using (DirectoryLease.Open(Path.GetDirectoryName(root))) {
            for (var path = Path.GetDirectoryName(root); !String.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
                CheckPermission(path, true, ancestorMutation, identity.User);
            if (PathExistsOnDisk(root)) CheckPermissionTree(root, treeMutation, identity.User);
        }
    }

    private static void CheckPermissionTree(string path, int mask, SecurityIdentifier user)
    {
        bool directory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
        using (directory ? (IDisposable)DirectoryLease.Open(path) : DirectoryLease.OpenObject(path, false)) {
            CheckPermission(path, directory, mask, user);
            if (directory)
                foreach (var child in Directory.EnumerateFileSystemEntries(path)) CheckPermissionTree(child, mask, user);
        }
    }

    private static void CheckPermission(string path, bool directory, int mask, SecurityIdentifier user)
    {
        var sections = AccessControlSections.Owner | AccessControlSections.Access;
        var security = directory ? (FileSystemSecurity)Directory.GetAccessControl(path, sections) : File.GetAccessControl(path, sections);
        var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!TrustedOwner(raw.Owner, user) || raw.DiscretionaryAcl == null) throw new UnsafeInstallPermissionsException();
        foreach (GenericAce entry in raw.DiscretionaryAcl) {
            bool inheritedOnly = (entry.AceFlags & AceFlags.InheritOnly) != 0;
            if (inheritedOnly && ((mask & 6) == 0 || (entry.AceFlags & (AceFlags.ObjectInherit | AceFlags.ContainerInherit)) == 0)) continue;
            var ace = entry as QualifiedAce;
            if (ace == null) throw new UnsafeInstallPermissionsException();
            if (inheritedOnly && ace is CommonAce && !ace.IsCallback && ace.SecurityIdentifier.IsWellKnown(WellKnownSidType.CreatorOwnerSid)) continue;
            if ((ace.AccessMask & mask) != 0 && ace.AceQualifier != AceQualifier.AccessDenied &&
                (!(ace is CommonAce) || ace.IsCallback || !TrustedOwner(ace.SecurityIdentifier, user)))
                throw new UnsafeInstallPermissionsException();
        }
    }

    private static bool TrustedOwner(SecurityIdentifier sid, SecurityIdentifier user)
    {
        return sid != null && (sid.Equals(user) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    }

    private static void WriteJournalFile(string path, string value)
    {
        var data = Encoding.UTF8.GetBytes(value);
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(data, 0, data.Length);
            output.Flush(true);
        }
    }

    private static bool SameVolume(string first, string second)
    {
        using (var left = DirectoryLease.Open(DirectoryLease.Existing(first)))
        using (var right = DirectoryLease.Open(DirectoryLease.Existing(second))) return left.Volume == right.Volume;
    }

    private sealed class DirectoryLease : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdentity {
            internal uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh,
                WrittenLow, WrittenHigh, Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileIdentity info);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, IntPtr info, uint size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateDirectory(string path, IntPtr security);

        private readonly System.Collections.Generic.List<SafeFileHandle> handles = new System.Collections.Generic.List<SafeFileHandle>();
        internal uint Volume { get; private set; }
        internal string ObjectID { get; private set; }

        private static string FormatIdentity(FileIdentity info) {
            return info.Volume.ToString("X8") + info.IndexHigh.ToString("X8") + info.IndexLow.ToString("X8");
        }

        internal static string Identity(string path) { using (var lease = Open(path)) return lease.ObjectID; }

        internal static void CreateExclusive(string path) {
            if (!CreateDirectory(path, IntPtr.Zero)) throw new IOException("无法独占创建安装目录。");
        }

        internal static SafeFileHandle OpenObject(string path, bool directory, bool exclusive = false)
        {
            // OPEN_REPARSE_POINT and no delete sharing keep the inspected object pinned.
            var handle = CreateFile(path, exclusive ? 0xC0000000 : 0x80000000,
                exclusive ? 0u : directory ? 3u : 1u, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            FileIdentity info;
            uint expected = directory ? 0x10u : 0u;
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out info) || (info.Attributes & 0x410) != expected ||
                (!directory && info.Links != 1)) {
                handle.Dispose();
                throw new IOException("无法安全打开安装目录或文件。");
            }
            return handle;
        }

        internal static string Existing(string path)
        {
            for (string part = path; !String.IsNullOrEmpty(part); part = Path.GetDirectoryName(part)) {
                try { File.GetAttributes(part); return part; }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
            throw new IOException("无法确认安装卷身份。");
        }

        internal static DirectoryLease Open(string path)
        {
            var lease = new DirectoryLease();
            try {
                var chain = new System.Collections.Generic.Stack<string>();
                for (string part = path; !String.IsNullOrEmpty(part); part = Path.GetDirectoryName(part)) chain.Push(part);
                while (chain.Count > 0) lease.handles.Add(OpenObject(chain.Pop(), true));
                FileIdentity info;
                if (lease.handles.Count == 0 || !GetFileInformationByHandle(lease.handles[lease.handles.Count - 1], out info))
                    throw new IOException("无法确认安装卷身份。");
                lease.Volume = info.Volume;
                lease.ObjectID = FormatIdentity(info);
                return lease;
            } catch { lease.Dispose(); throw; }
        }

        public void Dispose()
        {
            for (int i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
        }

        internal static void Move(string source, string target, uint volume, string expected)
        {
            using (var handle = CreateFile(source, 0x00010080, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero)) {
                FileIdentity info;
                if (handle.IsInvalid) throw new IOException("安装目录正被占用，无法移动。", new System.ComponentModel.Win32Exception());
                if (!GetFileInformationByHandle(handle, out info) || (info.Attributes & 0x410) != 0x10 || info.Volume != volume)
                    throw new SecurityException("源安装目录的类型或卷已变化。");
                if (expected != null && FormatIdentity(info) != expected)
                    throw new SecurityException("待移动的安装目录身份已变更。");
                byte[] name = Encoding.Unicode.GetBytes(target);
                int lengthOffset = IntPtr.Size * 2;
                int nameOffset = lengthOffset + sizeof(uint);
                // FILE_RENAME_INFO with ReplaceIfExists clear and a fully qualified destination.
                int size = nameOffset + name.Length + sizeof(char);
                IntPtr data = Marshal.AllocHGlobal(size);
                try {
                    Marshal.WriteIntPtr(data, 0, IntPtr.Zero);
                    Marshal.WriteIntPtr(data, IntPtr.Size, IntPtr.Zero);
                    Marshal.WriteInt32(data, lengthOffset, name.Length);
                    Marshal.Copy(name, 0, IntPtr.Add(data, nameOffset), name.Length);
                    Marshal.WriteInt16(data, nameOffset + name.Length, 0);
                    if (!SetFileInformationByHandle(handle, 3, data, (uint)size))
                        throw new IOException("安装目录无法移动。", new System.ComponentModel.Win32Exception());
                } finally { Marshal.FreeHGlobal(data); }
            }
        }
    }

    private static void MoveInstallDirectory(string source, string target, string expected = null)
    {
        using (var from = DirectoryLease.Open(Path.GetDirectoryName(source)))
        using (var to = DirectoryLease.Open(Path.GetDirectoryName(target))) {
            if (from.Volume != to.Volume)
                throw new SecurityException("安装目录无法在原卷上安全移动。");
            DirectoryLease.Move(source, target, from.Volume, expected);
        }
    }

    private static string BackupDirectory(string work, string root, string id)
    {
        return id == "" ? work : Path.Combine(Path.GetDirectoryName(root), "." + Product + "-rollback-" + id);
    }

    internal static void WriteTreeEvidence(string work, string oldTree, string backup)
    {
        WriteJournalFile(Path.Combine(work, "tree-identities-v1"), oldTree + "\n" + DirectoryLease.Identity(backup));
    }

    internal static string CaptureTreeIdentity(string directory) { return DirectoryLease.Identity(directory); }

    private static string[] ReadTreeEvidence(string work)
    {
        var values = ReadIdentityRecord(work, "tree-identities-v1").Split('\n');
        if (values.Length != 2 || (values[0] != "-" && !ValidIdentity(values[0])) || !ValidIdentity(values[1]))
            throw new SecurityException("安装恢复缺少有效的目录身份证据。");
        return values;
    }

    private static bool ValidIdentity(string value) { return Regex.IsMatch(value, @"\A[A-F0-9]{24}\z"); }

    private static string ReadIdentityRecord(string work, string name)
    {
        using (DirectoryLease.Open(work))
        using (var input = new FileStream(DirectoryLease.OpenObject(Path.Combine(work, name), false), FileAccess.Read))
        using (var text = new StreamReader(input, new UTF8Encoding(false, true))) {
            if (input.Length > 64) throw new SecurityException("安装目录身份证据无效。");
            return text.ReadToEnd();
        }
    }

    private static string[] ReadDestination(string work)
    {
        var file = Path.Combine(work, DestinationFile);
        try
        {
            if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new SecurityException("安装目标记录类型无效。");
        }
        catch (FileNotFoundException) { return null; } // Legacy journals used the default install location.
        using (var stream = new FileStream(DirectoryLease.OpenObject(file, false), FileAccess.Read))
        using (var reader = new StreamReader(stream, new UTF8Encoding(false, true)))
        {
            if (stream.Length > 4096) throw new SecurityException("安装目标记录过大。");
            var fields = reader.ReadToEnd().Split('\n');
            if (fields.Length != 2 || (fields[1] != "" && !Regex.IsMatch(fields[1], @"\A[a-f0-9]{32}\z")))
                throw new SecurityException("安装目标记录无效。");
            return fields;
        }
    }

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
            { "1.0.3", new[] { "3DEBA11B5560CBC5924F544454A4D5D46D52ADADFF50683FD8BA19E8FC313875", "100B896395A0E728280BA2AEDCC6B492CD4FB21E064B46E09A5547A21F4F20C3" } }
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

    private static Form InstallWindow(string title, int height)
    {
        return new Form {
            Text = "澈知科技", AccessibleName = title, StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(500, height), Padding = new Padding(20, 12, 20, 20),
            AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi,
            BackColor = Color.FromArgb(247, 248, 255), ForeColor = Color.FromArgb(23, 30, 54),
            Font = new Font("Microsoft YaHei UI", 10F), FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false
        };
    }

    private static Label InstallHeading(string title)
    {
        return new Label { Dock = DockStyle.Top, Height = 46, Text = title,
            Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
    }

    private static bool ConfirmInstallation(string title, string root, Version installed, bool repairing)
    {
        using (var window = InstallWindow(title, 285)) {
            var card = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Color.White, Padding = new Padding(18) };
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            card.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "安装位置", TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            card.Controls.Add(new TextBox { Text = root, ReadOnly = true, Dock = DockStyle.Fill,
                Multiline = true, ScrollBars = ScrollBars.Vertical, TabStop = false }, 0, 1);
            string details = installed == null ? "安装完成后，可从开始菜单打开澈知科技。" :
                (repairing ? "将修复当前安装。" : "当前版本 " + installed + "。") + "将保留原安装以供恢复。";
            card.Controls.Add(new Label { Text = details, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 2);
            var apply = new Button { Text = repairing ? "修复" : installed == null ? "安装" : "更新", DialogResult = DialogResult.OK,
                AutoSize = true, MinimumSize = new Size(94, 36), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(55, 126, 245), ForeColor = Color.White };
            apply.FlatAppearance.BorderSize = 0;
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(94, 36) };
            var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true, Padding = new Padding(0, 10, 0, 0) };
            footer.Controls.Add(apply);
            footer.Controls.Add(cancel);
            window.Controls.Add(card);
            window.Controls.Add(footer);
            window.Controls.Add(InstallHeading(title));
            window.AcceptButton = apply;
            window.CancelButton = cancel;
            window.ActiveControl = cancel;
            return window.ShowDialog() == DialogResult.OK;
        }
    }

    private sealed class InstallMeter : Control
    {
        private int pulse = 24;
        internal bool Complete;
        internal bool Restoring;

        internal InstallMeter() { DoubleBuffered = true; AccessibleRole = AccessibleRole.ProgressBar; AccessibleName = "安装阶段进度"; }

        internal void Animate() { pulse = (pulse + 3) % 134; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            int height = Math.Max(6, Font.Height / 2);
            var track = new Rectangle(0, (Height - height) / 2, Width, height);
            using (var pale = new SolidBrush(Color.FromArgb(225, 233, 250))) e.Graphics.FillRectangle(pale, track);
            var band = Complete ? track : Rectangle.Intersect(track,
                new Rectangle(Math.Min(pulse, 134 - pulse) * Width / 100, track.Y, Width / 3, height));
            using (var fill = new SolidBrush(Restoring ? Color.FromArgb(181, 105, 32) : Color.FromArgb(55, 126, 245)))
                if (!band.IsEmpty) e.Graphics.FillRectangle(fill, band);
        }
    }

    internal static void ShowInstallProgress(string title, Action<Action<string>> install, bool standaloneRecovery = false)
    {
        Exception error = null;
        bool finished = false;
        using (var window = InstallWindow(title, 283))
        using (var icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
        using (var emblem = icon == null ? null : icon.ToBitmap())
        using (var animation = new System.Windows.Forms.Timer { Interval = 35 })
        {
            window.ControlBox = false;
            if (icon != null) window.Icon = icon;
            var header = new TableLayoutPanel { Dock = DockStyle.Top, Height = 60, ColumnCount = 2, RowCount = 1 };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.Controls.Add(new PictureBox { Image = emblem, Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.CenterImage }, 0, 0);
            var heading = InstallHeading(title);
            heading.Dock = DockStyle.Fill;
            header.Controls.Add(heading, 1, 0);
            var card = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                BackColor = Color.White, Padding = new Padding(18), Margin = Padding.Empty };
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
            card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
            string[] names = { "准备", "安装", "核验", "完成" };
            var stages = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = names.Length, RowCount = 1, Margin = Padding.Empty };
            var labels = new Label[names.Length];
            for (int i = 0; i < names.Length; i++) {
                stages.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
                labels[i] = new Label { Text = names[i], Dock = DockStyle.Fill, Margin = new Padding(0, 0, 6, 3), TextAlign = ContentAlignment.MiddleCenter };
                stages.Controls.Add(labels[i], i, 0);
            }
            var detail = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            var bar = new InstallMeter { Dock = DockStyle.Fill };
            var note = new Label { Dock = DockStyle.Fill, ForeColor = Color.FromArgb(77, 94, 131), Text = "请保持澈知科技关闭，直到安装完成。",
                TextAlign = ContentAlignment.MiddleLeft };
            card.Controls.Add(stages, 0, 0);
            card.Controls.Add(detail, 0, 1);
            card.Controls.Add(bar, 0, 2);
            card.Controls.Add(note, 0, 3);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(0, 8, 0, 0), Visible = false };
            var close = new Button { Text = "完成", MinimumSize = new Size(94, 34), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(55, 126, 245), ForeColor = Color.White };
            close.FlatAppearance.BorderSize = 0;
            close.Click += delegate { window.Close(); };
            footer.Controls.Add(close);
            window.Controls.Add(card);
            window.Controls.Add(footer);
            window.Controls.Add(header);
            Action<string, int, bool> render = (text, active, restoring) => {
                detail.Text = text;
                bar.Restoring = restoring;
                bar.Invalidate();
                for (int i = 0; i < labels.Length; i++) {
                    labels[i].BackColor = i == active ? Color.FromArgb(55, 126, 245) : Color.FromArgb(235, 240, 253);
                    labels[i].ForeColor = i == active ? Color.White : Color.FromArgb(52, 71, 109);
                }
            };
            render(standaloneRecovery ? "正在准备恢复" : "正在准备安装", standaloneRecovery ? -1 : 0, standaloneRecovery);
            animation.Tick += delegate { bar.Animate(); };
            window.FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (!finished) e.Cancel = true;
            };
            window.Shown += async delegate {
                animation.Start();
                var progress = new Progress<string>(stage => {
                    if (finished) return;
                    int step = stage == ApplyingFiles ? 1 : stage == VerifyingFiles ? 2 : stage == FinalizingFiles ? 3 : 0;
                    bool restoring = standaloneRecovery || stage == RestoringFiles;
                    render(stage, restoring ? -1 : step, restoring);
                });
                try {
                    await Task.Run(() => install(((IProgress<string>)progress).Report));
                    finished = true;
                    bar.Complete = true;
                    render(standaloneRecovery ? "已恢复安装前的状态" : "安装完成", standaloneRecovery ? -1 : 3, false);
                    note.Text = standaloneRecovery ? "如需升级，请重新运行安装包。" : "可从开始菜单打开澈知科技。";
                    footer.Visible = true;
                    window.AcceptButton = close;
                    close.Focus();
                } catch (Exception ex) { error = ex; finished = true; window.Close(); }
                finally { animation.Stop(); }
            };
            Application.Run(window);
        }
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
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
            if (!ShouldInstall(installed, target, repairing && !damaged && IsHealthy(root)))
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
