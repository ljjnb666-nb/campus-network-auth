using System;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

internal static class DesktopUpdateLease
{
#if CHEZHI_PUBLIC_FIRST_INSTALL
    internal const string RootName = "CheZhiCampusPublic.Update.Transactions";
#else
    internal const string RootName = "CheZhi.Update.Transactions";
#endif
    private const string LockName = "desktop-install.lock";
    internal const string ManualDirectory = "manual-install";
    internal const string ManualPending = "pending";
    private static readonly SecurityIdentifier SystemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdentity
    {
        internal uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileIdentity info);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr Descriptor;
        internal int Inheritable;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, ref SecurityAttributes security,
        uint disposition, uint flags, IntPtr template);

    private static void Protect(FileSystemSecurity acl, SecurityIdentifier user, InheritanceFlags inheritance)
    {
        acl.SetOwner(user);
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { user, SystemSid })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
    }

    private static void Verify(FileSystemSecurity acl, SecurityIdentifier user, InheritanceFlags inheritance)
    {
        if (!user.Equals(acl.GetOwner(typeof(SecurityIdentifier))) || !acl.AreAccessRulesProtected)
            throw new SecurityException("Unexpected update directory ownership or inheritance.");
        bool own = false, system = false;
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (rules.Count != 2) throw new SecurityException("Unexpected update permissions.");
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.IsInherited || rule.AccessControlType != AccessControlType.Allow ||
                rule.FileSystemRights != FileSystemRights.FullControl || rule.InheritanceFlags != inheritance ||
                rule.PropagationFlags != PropagationFlags.None) throw new SecurityException("Unexpected update access rule.");
            own |= user.Equals(rule.IdentityReference);
            system |= SystemSid.Equals(rule.IdentityReference);
        }
        if (!own || !system) throw new SecurityException("Unexpected update principals.");
    }

    internal static FileStream TryAcquireDefault()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (String.IsNullOrEmpty(local)) throw new IOException("Windows LocalAppData is unavailable.");
        return TryAcquire(Path.Combine(local, RootName));
    }

    internal static bool NeedsRecoveryDefault()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (String.IsNullOrEmpty(local)) throw new IOException("Windows LocalAppData is unavailable.");
        return NeedsRecovery(Path.Combine(local, RootName));
    }

    internal static bool NeedsManualRecoveryDefault()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (String.IsNullOrEmpty(local)) throw new IOException("Windows LocalAppData is unavailable.");
        var journal = Path.Combine(local, RootName, "worker", ManualDirectory);
        return HasManualRecovery(journal);
    }

    internal static bool HasManualRecovery(string journal)
    {
        try
        {
            if ((File.GetAttributes(journal) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                (File.GetAttributes(Path.Combine(journal, ManualPending)) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new SecurityException("Invalid manual installation recovery marker.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static string PrepareWorkerDirectory()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (String.IsNullOrEmpty(local)) throw new IOException("Windows LocalAppData is unavailable.");
        return PrepareWorkerDirectory(Path.Combine(local, RootName));
    }

    internal static void PreparePrivateBackupDirectory(string path, bool create)
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            const InheritanceFlags flags = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var directory = new DirectoryInfo(path);
            if (create)
            {
                if (directory.Exists) throw new IOException("安装备份目录已存在。");
                var acl = new DirectorySecurity();
                Protect(acl, identity.User, flags);
                directory.Create(acl);
            }
            directory.Refresh();
            if ((directory.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new SecurityException("安装备份目录类型无效。");
            Verify(directory.GetAccessControl(), identity.User, flags);
        }
    }

    internal static string PrepareWorkerDirectory(string root)
    {
        var user = WindowsIdentity.GetCurrent();
        using (user)
        {
            const InheritanceFlags flags = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var acl = new DirectorySecurity();
            Protect(acl, user.User, flags);
            var directory = new DirectoryInfo(Path.Combine(root, "worker"));
            for (var parent = directory.Parent; parent != null; parent = parent.Parent)
                if (!parent.Exists || (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new SecurityException("Unexpected parent of update worker.");
            Verify(directory.Parent.GetAccessControl(), user.User, flags);
            directory.Create(acl);
            directory.Refresh();
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new SecurityException("Unexpected update worker link.");
            Verify(directory.GetAccessControl(), user.User, flags);
            return directory.FullName;
        }
    }

    internal static bool NeedsRecovery(string root)
    {
        return FindRecovery(root) != null;
    }

    internal static string FindRecovery(string root)
    {
        string pendingJournal = null;
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "transaction-*"))
        {
            var type = File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint);
            if (type != FileAttributes.Directory) throw new SecurityException("Invalid transaction directory.");
            bool pending = HasMarker(path, "pending");
            bool committed = HasMarker(path, "committed");
            bool restored = HasMarker(path, "restored");
            if ((committed && restored) || (!pending && (committed || restored)))
                throw new SecurityException("Invalid transaction state.");
            if (pending && !committed && !restored)
            {
                if (pendingJournal != null) throw new SecurityException("Multiple transactions need recovery.");
                using (var identity = WindowsIdentity.GetCurrent())
                    Verify(Directory.GetAccessControl(path), identity.User, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
                pendingJournal = path;
            }
        }
        return pendingJournal;
    }

    private static bool HasMarker(string root, string name)
    {
        var marker = new FileInfo(Path.Combine(root, name));
        try {
            if ((File.GetAttributes(marker.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || marker.Length != 0)
                throw new SecurityException("Invalid transaction marker.");
            return true;
        } catch (FileNotFoundException) { return false; }
    }

    internal static FileStream TryAcquire(string root)
    {
        SecurityIdentifier user;
        using (var identity = WindowsIdentity.GetCurrent()) user = identity.User;
        if (user == null) throw new SecurityException("Windows identity is unavailable.");
        var directoryACL = new DirectorySecurity();
        const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        Protect(directoryACL, user, inheritance);
        var directory = new DirectoryInfo(root);
        for (var parent = directory.Parent; parent != null; parent = parent.Parent)
            if (!parent.Exists || (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new SecurityException("Unexpected parent of update directory.");
        directory.Create(directoryACL);
        directory.Refresh();
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new SecurityException("Unexpected update directory link.");
        Verify(directory.GetAccessControl(), user, inheritance);

        var fileACL = new FileSecurity();
        Protect(fileACL, user, InheritanceFlags.None);
        SafeFileHandle handle;
        int error;
        var pinned = GCHandle.Alloc(fileACL.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
        try {
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf(typeof(SecurityAttributes)), Descriptor = pinned.AddrOfPinnedObject() };
            const uint readWrite = 0xc0000000, openAlways = 4, openReparsePoint = 0x00200000;
            handle = CreateFileW(Path.Combine(root, LockName), readWrite, 0, ref attributes, openAlways, openReparsePoint, IntPtr.Zero);
            error = Marshal.GetLastWin32Error();
        } finally { pinned.Free(); }
        if (handle.IsInvalid) {
            handle.Dispose();
            if (error == 32) return null;
            throw new Win32Exception(error);
        }
        FileStream lease = null;
        try {
            FileIdentity actual;
            if (!GetFileInformationByHandle(handle, out actual) || actual.Links != 1 ||
                (actual.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new SecurityException("Unexpected desktop update lock identity.");
            lease = new FileStream(handle, FileAccess.ReadWrite);
            Verify(lease.GetAccessControl(), user, InheritanceFlags.None);
            return lease;
        } catch {
            if (lease != null) lease.Dispose(); else handle.Dispose();
            throw;
        }
    }
}
