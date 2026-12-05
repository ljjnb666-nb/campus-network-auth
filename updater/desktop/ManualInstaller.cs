using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Xml;

internal static class ManualInstaller
{
    internal const string Product = "CheZhiCampus";
    private const string MainExe = "CheZhi-LicensedCandidate.exe";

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

    private static void RunSetup(string setup)
    {
        using (var input = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var exitCode = ManualInstallerProcess.Run(setup);
            if (exitCode != 0)
                throw new IOException("Velopack 安装未完成，退出码：" + exitCode + "。");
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

    internal static void ApplySetup(string worker, string root, Version installed, Version target, Stream resource, Action<string> launch)
    {
        var work = Path.Combine(worker, DesktopUpdateLease.ManualDirectory);
        if (DesktopUpdateLease.HasManualRecovery(work))
            throw new IOException("已有未完成的手动安装。");
        if (Directory.Exists(work))
            Directory.Move(work, Path.Combine(worker, "manual-preparation-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(work);
        var setup = Path.Combine(work, "VelopackSetup.exe");
        using (var output = new FileStream(setup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            resource.CopyTo(output);
            output.Flush(true);
        }
        var pending = Path.Combine(work, DesktopUpdateLease.ManualPending);
        var preparation = Path.Combine(work, "preparing");
        using (var output = new FileStream(preparation, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var data = System.Text.Encoding.ASCII.GetBytes(installed == null ? "fresh" : installed.ToString());
            output.Write(data, 0, data.Length);
            output.Flush(true);
        }
        File.Move(preparation, pending);
        try
        {
            if (installed != null)
                Directory.Move(root, Path.Combine(work, "previous"));
            launch(setup);
            if (ReadInstalledVersion(root) != target || !IsHealthy(root))
                throw new IOException("安装结果未通过版本和文件校验。");
        }
        catch (Exception failure)
        {
            try { RestoreInterrupted(worker, root); }
            catch (Exception recovery)
            {
                throw new IOException(failure.Message + " 恢复尚未完成：" + recovery.Message,
                    new AggregateException(failure, recovery));
            }
            throw;
        }
        RetireJournal(worker, work);
    }

    internal static void RestoreInterrupted(string worker, string root)
    {
        var work = Path.Combine(worker, DesktopUpdateLease.ManualDirectory);
        if (!DesktopUpdateLease.HasManualRecovery(work)) return;
        var pending = Path.Combine(work, DesktopUpdateLease.ManualPending);
        var marker = new FileInfo(pending);
        if (marker.Length == 0 || marker.Length > 17)
            throw new SecurityException("手动安装恢复记录无效。");
        string saved = File.ReadAllText(pending);
        Version installed = null;
        if (saved != "fresh" &&
            (!Regex.IsMatch(saved, @"\A(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z") ||
             !Version.TryParse(saved, out installed)))
            throw new SecurityException("手动安装恢复版本无效。");

        // Do not move any installation files until the previous Setup image is no longer in use.
        var image = Path.Combine(work, "VelopackSetup.exe");
        if ((File.GetAttributes(image) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new SecurityException("手动安装恢复文件类型无效。");
        using (var setup = new FileStream(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var previous = Path.Combine(work, "previous");
            if (installed != null && !Directory.Exists(previous))
            {
                if (ReadInstalledVersion(root) != installed)
                    throw new IOException("无法确认需要恢复的旧版，保留现有文件。");
            }
            else
            {
                if (installed != null && ReadInstalledVersion(previous) != installed)
                    throw new IOException("旧版备份未通过版本校验。");
                if (Directory.Exists(root))
                {
                    if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                        throw new SecurityException("待恢复安装目录类型无效。");
                    Directory.Move(root, Path.Combine(work, "interrupted-" + Guid.NewGuid().ToString("N")));
                }
                if (installed != null) Directory.Move(previous, root);
            }
        }
        RetireJournal(worker, work);
    }

    private static void RetireJournal(string worker, string work)
    {
        // A shell or scanner can hold the Setup directory after the process exits.
        // Commit by renaming the marker inside that directory before archiving it.
        File.Move(Path.Combine(work, DesktopUpdateLease.ManualPending), Path.Combine(work, "finished"));
        var retired = Path.Combine(worker, "manual-history-" + Guid.NewGuid().ToString("N"));
        try { Directory.Move(work, retired); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        // The archived files may be needed if Windows or the disk failed during
        // Setup. Keep the installations and only remove our temporary executable.
        try { File.Delete(Path.Combine(retired, "VelopackSetup.exe")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [STAThread]
    private static int Main()
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(local)) throw new IOException("无法定位当前用户的安装目录。");
            var root = Path.Combine(local, Product);
            if (DesktopUpdateLease.NeedsManualRecoveryDefault())
            {
                using (LockDesktop())
                    RestoreInterrupted(DesktopUpdateLease.PrepareWorkerDirectory(), root);
                MessageBox.Show("已恢复中断前的安装状态。如需升级，请重新运行安装包。", Product);
                return 1;
            }
            var target = Version.Parse(ManualInstallerBuild.Version);
            var installed = ReadInstalledVersion(root);
            var repairing = installed == target;
            if (!ShouldInstall(installed, target, repairing && IsHealthy(root)))
            {
                MessageBox.Show("已安装 " + target + "，无需重复安装。", Product);
                return 0;
            }
            var prompt = installed == null ? "安装 " + target + "？" :
                repairing ? "检测到安装文件缺失或损坏。修复 " + target + "？" :
                "从 " + installed + " 升级到 " + target + "？";
            if (MessageBox.Show(prompt, Product, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK)
                return 0;
            using (var identity = WindowsIdentity.GetCurrent())
            {
                bool created;
                using (var instance = new Mutex(false, @"Local\CheZhiCampus-" + identity.User.Value + "-instance", out created))
                {
                    if (!created) throw new InvalidOperationException("客户端仍在运行，请正常退出后重试。");
                    using (LockDesktop())
                    {
                        if (!Object.Equals(installed, ReadInstalledVersion(root)))
                            throw new InvalidOperationException("安装状态已变化，请重新运行安装包。");
                        using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("VelopackSetup"))
                            ApplySetup(DesktopUpdateLease.PrepareWorkerDirectory(), root, installed, target, resource, RunSetup);
                    }
                }
            }
            MessageBox.Show((repairing ? "已修复 " : "已安装 ") + target + "。可从开始菜单打开客户端。", Product);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, Product, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}
