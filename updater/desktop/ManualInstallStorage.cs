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
}
