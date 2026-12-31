using System;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;

// Journal data only. Directory leases, canonicalization and ACL checks stay at the I/O boundary.
internal sealed class ManualDestination
{
    internal const string FileName = "destination.txt";
    internal readonly string Root, BackupId;

    internal ManualDestination(string root, string id)
    {
        if (String.IsNullOrEmpty(root) || root.IndexOfAny(new[] { '\n', '\r' }) >= 0 ||
            (id != "" && !Regex.IsMatch(id, @"\A[a-f0-9]{32}\z")))
            throw new SecurityException("安装目标记录无效。");
        Root = root;
        BackupId = id;
    }

    internal static ManualDestination Parse(string record)
    {
        var fields = record.Split('\n');
        if (fields.Length != 2) throw new SecurityException("安装目标记录无效。");
        return new ManualDestination(fields[0], fields[1]);
    }

    internal string Serialize() { return Root + "\n" + BackupId; }
    internal string[] Fields() { return new[] { Root, BackupId }; }

    internal void Validate(string root, bool sameVolume)
    {
        if (!String.Equals(Root, root, StringComparison.OrdinalIgnoreCase) || (BackupId == "") != sameVolume)
            throw new SecurityException("恢复目标与原安装记录不一致。");
    }

    internal string BackupPath(string work, string product)
    {
        return BackupId == "" ? work : Path.Combine(Path.GetDirectoryName(Root), "." + product + "-rollback-" + BackupId);
    }
}

internal sealed class ManualTransaction
{
    internal readonly ManualDestination Destination;
    internal readonly Version Installed;
    internal readonly bool Damaged;

    private ManualTransaction(ManualDestination destination, Version installed, bool damaged)
    {
        Destination = destination;
        Installed = installed;
        Damaged = damaged;
    }

    internal static ManualTransaction Create(string root, bool sameVolume, Version installed, bool damaged)
    {
        var destination = new ManualDestination(root, sameVolume ? "" : Guid.NewGuid().ToString("N"));
        return new ManualTransaction(destination, installed, installed != null && damaged);
    }

    internal string Marker
    {
        get { return Installed == null ? "fresh" : (Damaged ? "damaged:" : "") + Installed.ToString(); }
    }

    internal static ManualTransaction Recover(ManualDestination destination, string saved)
    {
        bool damaged = saved.StartsWith("damaged:", StringComparison.Ordinal);
        if (damaged) saved = saved.Substring("damaged:".Length);
        Version installed = null;
        if (saved != "fresh" &&
            (!Regex.IsMatch(saved, @"\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z") ||
             !Version.TryParse(saved, out installed)))
            throw new SecurityException("手动安装恢复版本无效。");

        if (damaged && installed == null)
            throw new SecurityException("手动修复记录缺少原版本。");
        return new ManualTransaction(destination, installed, damaged);
    }
}
