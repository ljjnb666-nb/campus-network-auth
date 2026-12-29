using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using Microsoft.Win32;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("澈知科技")]
[assembly: AssemblyProduct("澈知科技校园网连接")]
[assembly: AssemblyDescription("校园网认证客户端（含 Windows 移动热点设置入口）")]
[assembly: AssemblyCompany("澈知科技")]
[assembly: AssemblyVersion("1.2.0.0")]
#if CHEZHI_UPDATE_PREVIEW
[assembly: AssemblyFileVersion(UpdateBuildInfo.Version + ".0")]
[assembly: AssemblyInformationalVersion(UpdateBuildInfo.Version)]
#elif CHEZHI_LOCAL_PORTABLE_V1
[assembly: AssemblyFileVersion(LocalPortableVersion.Display + ".0")]
[assembly: AssemblyInformationalVersion(LocalPortableVersion.Display + ".0")]
#else
[assembly: AssemblyFileVersion("1.2.0.0")]
#endif

#if CHEZHI_LOCAL_PORTABLE_V1
internal static class LocalPortableVersion
{
    internal const string Display = "1.0.0";
}
#endif

internal static class Program
{
    private const string ServiceName = "ESurfingSvr";
    private const string OfficialExe = @"C:\Program Files (x86)\Chinatelecom_GDPortal\ESurfingClient.exe";
    private const string CoreResource = "Chezhi.AuthCore";
    private const string LicenseResource = "Chezhi.Licenses";
#if CHEZHI_LICENSED
    private const string LicenseRequiredMessage = "Software authorization required.";
#endif
    private const string CoreHash = "7AA893C569CB9C714539F1430352CB8404C2900D9C7F87734D384DD24B57397F";
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private const string CredentialFileName = "credentials.v1.dat";
    private static string tempDir;
    private static string corePath;

#if CHEZHI_AUTHORIZATION_ONLY_TRIAL && CHEZHI_LICENSED
    internal sealed class AuthorizationOnlyWindow : Form
    {
        private readonly DesktopLicenseGate gate;
        private readonly Label status = new Label();
        private readonly Button verify = new Button { Text = "重新核验授权", AutoSize = true, Enabled = false };
        private readonly Button checkLease = new Button { Text = "检查已保存的离线授权", AutoSize = true, Enabled = false };

        internal AuthorizationOnlyWindow(DesktopLicenseGate gate)
        {
            this.gate = gate;
            Text = "澈知科技 - 仅软件授权";
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(570, 180);
            MinimumSize = new Size(450, 200);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(16) };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            status.Dock = DockStyle.Fill;
            status.Text = "正在核验已保存的授权……";
            layout.Controls.Add(status, 0, 0);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            actions.Controls.Add(verify);
            actions.Controls.Add(checkLease);
            layout.Controls.Add(actions, 0, 1);
            Controls.Add(layout);

            Shown += async delegate { await VerifySavedAsync(false); };
            verify.Click += async delegate { await VerifySavedAsync(true); };
            checkLease.Click += async delegate {
                await RunCheckAsync(async delegate { await gate.ManageOfflineAsync(this, 2); });
            };
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (gate.Busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            };
        }

        private Task VerifySavedAsync(bool refresh)
        {
            return RunCheckAsync(async delegate {
                if (refresh) gate.Invalidate();
                await gate.VerifyAsync(this, false);
                if (gate.CanRetrySavedVerification && gate.DeferFailedAutomaticLease())
                    await gate.VerifyAsync(this, false, allowAutomaticLease: false);
            });
        }

        private async Task RunCheckAsync(Func<Task> check)
        {
            if (gate.Busy) return;
            verify.Enabled = checkLease.Enabled = false;
            status.Text = "正在核验授权……";
            try { await check(); }
            finally
            {
                if (!IsDisposed && !Disposing)
                {
                    status.Text = gate.Message;
                    verify.Enabled = checkLease.Enabled = true;
                }
            }
        }
    }
#endif

    [STAThread]
    private static int Main(string[] args)
    {
        string updateNonce = null;
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL && CHEZHI_LICENSED
        bool authorizationOnly = args.Length == 1 && args[0] == "--authorization-only";
        bool skipStartupAutoConnect = args.Length == 1 && args[0] == "--skip-startup-auto-connect";
#endif
#if CHEZHI_VELOPACK
        updateNonce = DesktopUpdateHealth.GetNonce(args);
        // Fast hooks run inside Velopack's installation operation. Ordinary
        // startup takes the desktop lease before Velopack cache housekeeping.
        if (args.Length == 2 && (args[0] == "--veloapp-install" || args[0] == "--veloapp-updated" ||
            args[0] == "--veloapp-obsolete" || args[0] == "--veloapp-uninstall"))
        {
            if (args[0] == "--veloapp-uninstall")
                try { MainWindow.ChangeLogin(false); } catch (Exception) { }
            Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
            return 2;
        }
#endif
        if (args.Length == 1 && args[0] == "--admin-prepare")
        {
#if CHEZHI_LICENSED
            // Licensed requests require the current user's pending journal operation.
            return 28;
#else
            return ChangeService(true);
#endif
        }
#if CHEZHI_LICENSED && !CHEZHI_LICENSED_TEST && !CHEZHI_LICENSE_UI_TEST
        if (args.Length == 3 && args[0] == "--admin-prepare")
            return ChangeService(true, args[1], args[2]);
#endif
#if CHEZHI_LICENSED && CHEZHI_LICENSED_TEST
        // The isolated fixture has exactly one test entrypoint.
        // It cannot restore a service, run legacy probes, or open the
        // production startup path. The prepare refusal above is retained.
        if (args.Length == 1 && args[0] == "--self-test-license-boundary") return LicensedBoundaryTests();
        return 2;
#else
        if (args.Length == 1 && args[0] == "--admin-restore") return ChangeService(false);
#if CHEZHI_LICENSED
        // Production-shaped candidate accepts no offline self-test commands.
        if (args.Length != 0 && updateNonce == null
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL
            && !authorizationOnly && !skipStartupAutoConnect
#endif
            ) return 2;
#endif
#endif
        if (args.Length == 1 && args[0] == "--self-test-logic") return LogicTests();
        if (args.Length == 2 && args[0] == "--self-test-boot-sequence")
        {
            long expected;
            return Int64.TryParse(args[1], out expected) && expected > 0 && ReadBootSequence() == expected ? 0 : 1;
        }
        if (args.Length == 2 && args[0] == "--self-test-service-gate")
        {
            Guid id;
            if (!Guid.TryParse(args[1], out id)) return 2;
            return WithServiceMutationGate(@"Local\CheZhiTest-" + id.ToString("N"), delegate { return 0; });
        }
        if (args.Length == 2 && args[0] == "--self-test-signature") return SignatureTests(args[1]);
        if (args.Length == 1 && args[0] == "--self-test-core") return CoreTest(false);
        if (args.Length == 1 && args[0] == "--self-test-native-input") return NativeInputTests();
        if (args.Length == 1 && args[0] == "--self-test-native-net") return NativeNetTests();
        if (args.Length == 1 && args[0] == "--self-test-stop") return CoreTest(true);
        if (args.Length == 1 && args[0] == "--self-test-resources") return ResourceTests();
        if (args.Length == 1 && args[0] == "--self-test-observe") return ObserveTests();
        if (args.Length == 1 && args[0] == "--self-test-credentials") return CredentialTests();
        if (args.Length == 1 && args[0] == "--self-test-ui") return UiTests();
        if (args.Length == 1 && args[0] == "--self-test-app-lifecycle") return ApplicationLifecycleTests();
        if (args.Length == 1 && args[0] == "--self-test-ui-stress") return ApplicationLifecycleTests(true);
        if (args.Length == 1 && args[0] == "--self-test-stub") return StubTestChild();
        if (args.Length == 2 && args[0] == "--self-test-credential-read") return CredentialReadTest(args[1]);
        if (args.Length != 0 && updateNonce == null
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL && CHEZHI_LICENSED
            && !authorizationOnly && !skipStartupAutoConnect
#endif
            ) return 2;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string identity = WindowsIdentity.GetCurrent().User.Value;
        string mutexName = @"Local\CheZhiCampus-" + identity + "-instance";
#if CHEZHI_PUBLIC_FIRST_INSTALL
        // Keep the shared exclusion mutex for the campus service, but never signal the daily edition.
        string eventName = @"Local\CheZhiCampusPublic-" + identity + "-show";
#else
        string eventName = @"Local\CheZhiCampus-" + identity + "-show";
#endif
        bool created;
        using (var mutex = new System.Threading.Mutex(false, mutexName, out created))
        {
            if (!created)
            {
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL && CHEZHI_LICENSED
                if (authorizationOnly || skipStartupAutoConnect) return 1;
#endif
                if (updateNonce != null) return 1;
                if (!SignalExistingWindow(eventName))
                    DialogUI.Show("澈知科技已在运行，请到系统托盘双击图标打开。", "澈知科技", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL && CHEZHI_LICENSED && !CHEZHI_LICENSE_UI_TEST
            // The trial has no MainWindow, campus core, service or update startup.
            if (authorizationOnly)
            {
                using (var gate = new DesktopLicenseGate())
                using (var window = new AuthorizationOnlyWindow(gate))
                    Application.Run(window);
                return 0;
            }
#endif
#if CHEZHI_VELOPACK
            FileStream updateLease;
            try { updateLease = DesktopUpdateLease.TryAcquireDefault(); }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException || e is System.ComponentModel.Win32Exception)) throw;
                if (updateNonce != null) return 1;
                DialogUI.Show("无法验证更新目录权限，请检查 Windows 用户配置。", "澈知科技", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            if (updateLease == null)
            {
                // Do not hold the versioned executable open while asking
                // the user to dismiss a dialog owned by a racing launch.
                return 1;
            }
            using (updateLease)
#endif
            using (var showEvent = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, eventName))
            using (var shutdown = new System.Threading.ManualResetEvent(false))
            {
        try
        {
#if CHEZHI_VELOPACK
            if (DesktopUpdateLease.NeedsManualRecoveryDefault())
            {
                if (updateNonce == null)
                    DialogUI.Show("手动安装尚未完成。请重新运行安装包以恢复原安装。", "澈知科技", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
            if (updateNonce == null && DesktopUpdateLease.NeedsRecoveryDefault())
            {
#if CHEZHI_DESKTOP_HANDOFF
                try { DesktopInstallHandoff.RecoverAtStartupAsync().GetAwaiter().GetResult(); }
                catch (DesktopUpdatePermissionsException) {
                    DialogUI.Show("安装位置的权限不安全。已保留恢复记录，请联系支持核对目录权限。",
                        "澈知科技", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                return 0;
#else
                return 1;
#endif
            }
            Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
#endif
#if CHEZHI_VELOPACK && CHEZHI_LICENSED
            if (updateNonce != null) DesktopLicenseGate.CheckStartupSdk();
#endif
            ExtractCore();
            using (var window = new MainWindow(
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL && CHEZHI_LICENSED
                skipStartupAutoConnect: skipStartupAutoConnect
#endif
                ))
            {
                var handle = window.Handle;
#if CHEZHI_VELOPACK
                if (updateNonce != null && !DesktopUpdateHealth.WaitForCommit(UpdateBuildInfo.Version, updateNonce))
                    return 1;
#endif
                var listener = new System.Threading.Thread(delegate() {
                    var handles = new System.Threading.WaitHandle[] { showEvent, shutdown };
                    while (System.Threading.WaitHandle.WaitAny(handles) == 0)
                    {
                        try { if (!window.IsDisposed) window.BeginInvoke((Action)window.ShowFromTray); }
                        catch (ObjectDisposedException) { }
                        catch (InvalidOperationException) { }
                    }
                });
                listener.IsBackground = true;
                listener.Start();
                try { Application.Run(window); }
                finally { shutdown.Set(); listener.Join(2000); }
            }
            return 0;
        }
        catch (Exception)
        {
            if (updateNonce != null) return 1;
            DialogUI.Show("程序初始化失败，请确认临时文件目录可用后重试。", "澈知科技", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally { CleanupCore(); }
            }
        }
    }

    private static bool SignalExistingWindow(string eventName)
    {
        for (int i = 0; i < 40; i++)
        {
            try { using (var existing = System.Threading.EventWaitHandle.OpenExisting(eventName)) { existing.Set(); return true; } }
            catch (System.Threading.WaitHandleCannotBeOpenedException) { System.Threading.Thread.Sleep(50); }
            catch (UnauthorizedAccessException) { return false; }
        }
        return false;
    }

    private static void ExtractCore()
    {
        if (corePath != null) return;
        string root = Path.GetFullPath(Path.GetTempPath());
        string dir = Path.Combine(root, "Chezhi-" + Guid.NewGuid().ToString("N"));
        var current = WindowsIdentity.GetCurrent().User;
        if (current == null) throw new InvalidOperationException("No user identity.");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        acl.AddAccessRule(new FileSystemAccessRule(current, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(dir, acl);
        tempDir = dir;
        corePath = Path.Combine(dir, "ESurfingClient.exe");
        using (Stream input = Assembly.GetExecutingAssembly().GetManifestResourceStream(CoreResource))
        {
            if (input == null) throw new InvalidDataException("Missing core.");
            using (var output = new FileStream(corePath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) input.CopyTo(output);
        }
        VerifyCore();
    }

    private static FileStream OpenVerifiedCore()
    {
        if ((File.GetAttributes(tempDir) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(corePath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected core reparse point.");
        var stream = new FileStream(corePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            using (var sha = SHA256.Create())
            {
                string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                if (!String.Equals(actual, CoreHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Core integrity check failed.");
            }
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static void VerifyCore()
    {
        using (OpenVerifiedCore()) { }
    }

    private static void CleanupCore()
    {
        // Only clean the directory allocated by this execution. Never recursively
        // delete arbitrary temp folders selected by a name prefix.
        if (tempDir != null) CleanupOwnedCoreDirectory(tempDir);
        corePath = null; tempDir = null;
    }

    private static void CleanupOwnedCoreDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            string file = Path.Combine(dir, "ESurfingClient.exe");
            if (File.Exists(file))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return;
                File.Delete(file);
            }
            // Unknown contents must be preserved. A locked executable is also left alone.
            Directory.Delete(dir, false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool CleanupScopeInvariants()
    {
        string root = Path.Combine(Path.GetTempPath(), "ChezhiCleanupTest-" + Guid.NewGuid().ToString("N"));
        string owned = Path.Combine(root, "Chezhi-" + Guid.NewGuid().ToString("N"));
        string other = Path.Combine(root, "Chezhi-other");
        try
        {
            Directory.CreateDirectory(owned); Directory.CreateDirectory(other);
            string known = Path.Combine(owned, "ESurfingClient.exe");
            string unknown = Path.Combine(owned, "keep.txt");
            string unrelated = Path.Combine(other, "keep.txt");
            File.WriteAllText(known, "test"); File.WriteAllText(unknown, "preserve"); File.WriteAllText(unrelated, "preserve");
            CleanupOwnedCoreDirectory(owned);
            bool ok = !File.Exists(known) && File.Exists(unknown) && File.Exists(unrelated);
            File.Delete(unknown);
            CleanupOwnedCoreDirectory(owned);
            ok &= !Directory.Exists(owned) && File.Exists(unrelated);
            Console.WriteLine(ok ? "CLEANUP_SCOPE_PASS" : "CLEANUP_SCOPE_FAIL");
            return ok;
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static int ClientCount() { bool visible; return ReadClients(out visible); }

    private static int ReadClients(out bool visible)
    {
        visible = false;
        // At handoff no live owned core is permitted; count even stale extracted cores.
        Process[] matches = Process.GetProcessesByName("ESurfingClient");
        try
        {
            int count = 0;
            foreach (Process process in matches)
            {
                try { if (process.HasExited) continue; } catch { count++; continue; }
                count++;
                // The window alone is not proof of official identity.
                try
                {
                    if (process.MainWindowHandle != IntPtr.Zero &&
                        ServiceIdentity.VerifyExpectedService(process.MainModule.FileName)) visible = true;
                }
                catch { }
            }
            return count;
        }
        finally { foreach (Process process in matches) process.Dispose(); }
    }

    private static bool CanConnect(ServiceControllerStatus service, int count)
    { return service == ServiceControllerStatus.Stopped && count == 0; }

    private sealed class HandoffObservation
    {
        internal readonly ConnectionStates.ServiceState Service;
        internal readonly int Clients;
        internal readonly bool VisibleClient;
        internal HandoffObservation(ConnectionStates.ServiceState service, int clients, bool visible = false) { Service = service; Clients = clients; VisibleClient = visible; }
        internal ConnectionStates.HandoffDecision Decide(ConnectionStates.HandoffIntent intent)
        { return ConnectionStates.DecideHandoff(intent, Service, Clients, VisibleClient); }
    }
    private static ConnectionStates.ServiceState MapServiceState(string value)
    {
        switch (value)
        {
            case "Running": return ConnectionStates.ServiceState.Running;
            case "Stopped": return ConnectionStates.ServiceState.Stopped;
            case "NotInstalled": return ConnectionStates.ServiceState.NotInstalled;
            case "StartPending": case "StopPending": case "PausePending": case "ContinuePending":
                return ConnectionStates.ServiceState.Transitioning;
            default: return ConnectionStates.ServiceState.Unknown;
        }
    }
    private static HandoffObservation ObserveHandoff()
    {
        try { bool visible; int count = ReadClients(out visible); return new HandoffObservation(MapServiceState(CurrentServiceState()), count, visible); }
        catch { return new HandoffObservation(ConnectionStates.ServiceState.Unknown, -1); }
    }
    private static string HandoffMessage(ConnectionStates.HandoffDecision decision)
    {
        switch (decision)
        {
            case ConnectionStates.HandoffDecision.WaitForClient: return "仍检测到天翼或旧认证进程。请在客户端断开并退出；程序不会强制结束进程。";
            case ConnectionStates.HandoffDecision.WaitForService: return "天翼服务正在切换，请等待系统完成后重试。";
            case ConnectionStates.HandoffDecision.NeedStopService:
#if CHEZHI_LICENSED
                return "天翼后台服务仍在运行。点「立即连接」可在管理员确认后停止服务并继续连接。";
#else
                return "天翼客户端已退出，后台服务仍运行。请授权准备连接。";
#endif
            case ConnectionStates.HandoffDecision.NeedStartService: return "天翼服务已停止，需要授权恢复。";
            case ConnectionStates.HandoffDecision.ExistingClient: return "检测到现有天翼或同名认证进程；未重复启动，请检查天翼窗口或托盘。";
            default: return "暂时无法确认天翼服务或进程状态，未执行切换。";
        }
    }
    private static string CheckBeforeConnect()
    {
        var decision = ObserveHandoff().Decide(ConnectionStates.HandoffIntent.Connect);
        return decision == ConnectionStates.HandoffDecision.Ready ? null : HandoffMessage(decision);
    }

    private static void QueryService(out int count, out string path)
    {
        count = 0;
        path = null;
        using (var query = new ManagementObjectSearcher("SELECT PathName FROM Win32_Service WHERE Name='ESurfingSvr'"))
        {
            query.Options.Timeout = TimeSpan.FromSeconds(5); // WMI 冷启动可达数秒, 不设限会卡 UI 线程
            using (ManagementObjectCollection rows = query.Get())
            {
                foreach (ManagementObject row in rows)
                    using (row) { count++; path = Convert.ToString(row["PathName"]); }
            }
        }
    }

    private static bool ServiceInstalled()
    {
        int count;
        string path;
        QueryService(out count, out path);
        return count > 0;
    }

    // 服务事务记录用：当前服务状态快照（读不到=unknown）
    private static string CurrentServiceState()
    {
        try
        {
            using (var service = new ServiceController(ServiceName))
            {
                service.Refresh();
                return service.Status.ToString();
            }
        }
        catch { try { if (!ServiceInstalled()) return "NotInstalled"; } catch { } return "unknown"; }
    }

    // Resolve the executable token without silently truncating a service path
    // at the first space. Privileged actions must reject ambiguous unquoted
    // paths rather than assume Windows would launch the intended executable.
    private static string ParseServiceImage(string command, out string reason)
    {
        reason = "path_unresolved";
        if (String.IsNullOrWhiteSpace(command)) return null;
        string raw = Environment.ExpandEnvironmentVariables(command.Trim());
        string path;
        if (raw[0] == '"')
        {
            int end = raw.IndexOf('"', 1);
            if (end <= 1 || (end + 1 < raw.Length && !Char.IsWhiteSpace(raw[end + 1]))) return null;
            path = raw.Substring(1, end - 1);
        }
        else
        {
            int end = raw.IndexOf("ESurfingSvr.exe", StringComparison.OrdinalIgnoreCase);
            if (end < 0) return null;
            end += "ESurfingSvr.exe".Length;
            if (end < raw.Length && !Char.IsWhiteSpace(raw[end])) return null;
            path = raw.Substring(0, end);
            if (path.Any(Char.IsWhiteSpace))
            {
                reason = "unquoted_service_path";
                return null;
            }
        }
        // Absolute local drive paths only: no relative, UNC or device paths.
        if (path.Length < 4 || !Char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.IndexOfAny(new[] { '"', '\r', '\n', '\0', '%' }) >= 0) return null;
        try
        {
            path = Path.GetFullPath(path);
            if (!String.Equals(Path.GetFileName(path), "ESurfingSvr.exe", StringComparison.OrdinalIgnoreCase)) return null;
        }
        catch { return null; }
        reason = "resolved";
        return path;
    }

    private static string ServiceExePath(out string reason)
    {
        int count;
        string path;
        QueryService(out count, out path);
        reason = count == 0 ? "service_missing" : "path_unresolved";
        return count == 1 ? ParseServiceImage(path, out reason) : null;
    }

    private static string ServiceExePath()
    {
        string reason;
        return ServiceExePath(out reason);
    }

    private static string ServiceVerificationReason()
    {
        try
        {
            string reason;
            string path = ServiceExePath(out reason);
            return path == null ? reason : ServiceIdentity.VerificationReason(path);
        }
        catch { return "path_unresolved"; }
    }

    private static bool IsExpectedService()
    {
        // A14：文件名匹配 + Authenticode 签名链验证 + 签名者厂商核对（电信系）。
        // 任一不满足即身份不符，提权子进程 fail-closed（guard 21 拒绝操作）。
        string path = ServiceExePath();
        return path != null && ServiceIdentity.VerifyExpectedService(path);
    }

    // 优先从天翼服务所在目录找原客户端 (用户可能装在任意位置), 再兜底官方默认路径
    private static string FindOfficialClient()
    {
        try
        {
            string serviceExe = ServiceExePath();
            if (serviceExe != null)
            {
                string candidate = Path.Combine(Path.GetDirectoryName(serviceExe), "ESurfingClient.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return File.Exists(OfficialExe) ? OfficialExe : null;
    }

    private enum DirectAdapterState { Idle, Active, Unknown }

    private static string HotspotStatusText(uint? clients, bool upstreamOff, DirectAdapterState direct)
    {
        if (clients.HasValue) return "热点 " + clients.Value + " 台";
        return upstreamOff && direct == DirectAdapterState.Idle ? "热点已关闭" : "热点状态未知";
    }

    private static DirectAdapterState DirectAdaptersState()
    {
        try
        {
            NetworkInterface[] interfaces = null;
            var overall = DirectAdapterState.Idle;
            using (var query = new ManagementObjectSearcher("SELECT Name, InterfaceIndex, NetConnectionStatus FROM Win32_NetworkAdapter WHERE Name LIKE '%Wi-Fi Direct%'"))
            {
                query.Options.Timeout = TimeSpan.FromSeconds(5);
                using (ManagementObjectCollection rows = query.Get())
                {
                    foreach (ManagementObject row in rows)
                    using (row)
                    {
                        int? legacy = row["NetConnectionStatus"] == null ? (int?)null : Convert.ToInt32(row["NetConnectionStatus"]);
                        OperationalStatus? current = null;
                        if (!legacy.HasValue && row["InterfaceIndex"] != null)
                        {
                            if (interfaces == null) interfaces = NetworkInterface.GetAllNetworkInterfaces();
                            current = MatchingDirectAdapterStatus(interfaces, Convert.ToInt32(row["InterfaceIndex"]), row["Name"] as string);
                        }
                        var state = ClassifyDirectAdapter(legacy, current);
                        if (state == DirectAdapterState.Active) return state;
                        if (state == DirectAdapterState.Unknown) overall = state;
                    }
                }
            }
            return overall;
        }
        catch { return DirectAdapterState.Unknown; }
    }

    private static OperationalStatus? MatchingDirectAdapterStatus(NetworkInterface[] interfaces, int index, string description)
    {
        if (index <= 0 || String.IsNullOrEmpty(description)) return null;
        OperationalStatus? result = null;
        foreach (var adapter in interfaces)
        {
            if (!String.Equals(adapter.Description, description, StringComparison.OrdinalIgnoreCase)) continue;
            var properties = adapter.GetIPProperties();
            var ipv4 = properties.GetIPv4Properties();
            var ipv6 = properties.GetIPv6Properties();
            if ((ipv4 == null || ipv4.Index != index) && (ipv6 == null || ipv6.Index != index)) continue;
            if (result.HasValue) return null;
            result = adapter.OperationalStatus;
        }
        return result;
    }

    private static DirectAdapterState ClassifyDirectAdapter(int? legacy, OperationalStatus? current)
    {
        switch (legacy)
        {
            case 0: case 4: case 5: case 6: case 7: return DirectAdapterState.Idle;
            case 1: case 2: case 3: case 8: case 9: case 10: case 11: case 12: return DirectAdapterState.Active;
            case null:
                if (current == OperationalStatus.Down || current == OperationalStatus.NotPresent) return DirectAdapterState.Idle;
                if (current == OperationalStatus.Up) return DirectAdapterState.Active;
                break;
        }
        return DirectAdapterState.Unknown;
    }

    private static int ServiceGuard(bool identityOk, int clients, bool directIdle, ServiceControllerStatus state, bool canStop, bool prepare)
    {
        if (!identityOk) return 21;
        if (clients != 0) return 22;
        if (!directIdle) return 23;
        if (prepare && state == ServiceControllerStatus.Stopped) return 0;
        if (!prepare && state == ServiceControllerStatus.Running) return 0;
        if (prepare && (state != ServiceControllerStatus.Running || !canStop)) return 24;
        if (!prepare && state != ServiceControllerStatus.Stopped) return 24;
        return 0;
    }

    // Only invoked in an explicitly elevated child after the user clicks a service action.
    // Fail closed if the original service identity, other client processes, or Wi-Fi Direct state cannot be checked.
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr bytesRead);

    // KUSER_SHARED_DATA.BootId is a loader-incremented sequence, NOT the
    // BCD BootIdentifier GUID. The Windows 10+ user-mode mapping is read-only.
    // ReadProcessMemory avoids an unsafe pointer dereference if the layout is unavailable.
    // https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddk/ns-ntddk-kuser_shared_data
    // https://geoffchappell.com/studies/windows/km/ntoskrnl/inc/api/ntexapi_x/kuser_shared_data/index.htm
    private static long ReadBootSequence()
    {
        try
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || Environment.OSVersion.Version.Major != 10) return 0;
            using (Process self = Process.GetCurrentProcess())
            {
                byte[] buffer = new byte[4];
                UIntPtr read;
                if (!ReadProcessMemory(self.Handle, new IntPtr(0x7ffe02c4), buffer, new UIntPtr(4U), out read) ||
                    read.ToUInt64() != 4) return 0;
                return BitConverter.ToUInt32(buffer, 0);
            }
        }
        catch { return 0; }
    }

    private sealed class BootEvidence
    {
        internal readonly long Ticks, Sequence;
        internal BootEvidence(long ticks, long sequence) { Ticks = ticks; Sequence = sequence; }
    }

    private static BootEvidence ReadBootEvidence()
    {
        long sequence = ReadBootSequence();
        long ticks = ReadBootTicks();
        return sequence > 0 && ticks > 0 && sequence == ReadBootSequence() ? new BootEvidence(ticks, sequence) : null;
    }

    private static bool BootSequenceInvariants()
    {
        long sequence = ReadBootSequence();
        if (sequence <= 0 || sequence != ReadBootSequence())
        { Console.WriteLine("BOOT_SEQUENCE_UNAVAILABLE"); return false; }
        var start = new ProcessStartInfo {
            FileName = Application.ExecutablePath,
            Arguments = "--self-test-boot-sequence " + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            UseShellExecute = false, CreateNoWindow = true
        };
        using (var child = Process.Start(start))
        {
            if (child == null || !child.WaitForExit(10000) || child.ExitCode != 0)
            { Console.WriteLine("BOOT_SEQUENCE_CROSS_PROCESS_FAIL"); return false; }
        }
        var evidence = ReadBootEvidence();
        bool ok = evidence != null && evidence.Sequence == sequence && evidence.Ticks > 0;
        Console.WriteLine(ok ? "BOOT_SEQUENCE_PASS" : "BOOT_SEQUENCE_EVIDENCE_FAIL");
        return ok;
    }

    private static long ReadBootTicks()
    {
        try
        {
            using (var query = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
            using (var results = query.Get())
            {
                long ticks = 0; int count = 0;
                foreach (ManagementObject item in results)
                using (item)
                {
                    count++;
                    var value = item["LastBootUpTime"] as string;
                    if (String.IsNullOrEmpty(value)) return 0;
                    ticks = ManagementDateTimeConverter.ToDateTime(value).ToUniversalTime().Ticks;
                }
                return count == 1 && ticks <= DateTime.UtcNow.Ticks ? ticks : 0;
            }
        }
        catch { return 0; }
    }

    private static int ChangeService(bool prepare, string operation = null, string userSid = null)
    {
#if CHEZHI_LICENSED
        Guid request;
        if (prepare && (operation == null || !Guid.TryParseExact(operation, "N", out request) || request == Guid.Empty ||
            String.IsNullOrEmpty(userSid) || userSid.Length > 184)) return 28;
#endif
        try
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                if (!(new WindowsPrincipal(identity)).IsInRole(WindowsBuiltInRole.Administrator)) return 20;
#if CHEZHI_LICENSED
                if (prepare && (identity.User == null || userSid != identity.User.Value)) return 29;
#endif
            }
            return WithServiceMutationGate(@"Global\CheZhiCampus-ServiceMutation-v1", () => ChangeServiceUnderGate(prepare, operation));
        }
        catch { return 25; }
    }

    private static int WithServiceMutationGate(string name, Func<int> operation)
    {
        try
        {
            using (var gate = new System.Threading.Mutex(false, name))
            {
                bool owned = false;
                try
                {
                    try { owned = gate.WaitOne(0); }
                    catch (System.Threading.AbandonedMutexException) { owned = true; return 27; }
                    if (!owned) return 27;
                    return operation();
                }
                finally { if (owned) gate.ReleaseMutex(); }
            }
        }
        catch { return 27; }
    }

    private static bool OperationPermissionInvariants()
    {
        bool ok = true;
        // Exhaust all combinations of the eight ownership inputs, including inconsistent snapshots.
        for (int mask = 0; mask < 256; mask++)
        {
            bool service = (mask & 1) != 0, check = (mask & 2) != 0, retry = (mask & 4) != 0,
                core = (mask & 8) != 0, stopping = (mask & 16) != 0, force = (mask & 32) != 0,
                exiting = (mask & 64) != 0, cancelled = (mask & 128) != 0;
            var rights = ConnectionStates.DecideOperations(service, check, retry, core, stopping, force, exiting, cancelled);
            bool idle = !service && !check && !retry && !core && !stopping && !exiting;
            ok &= rights.CanConnect == idle && rights.CanSwitch == idle && rights.CanRecover == idle;
            if (service) ok &= rights.Stop == ConnectionStates.StopIntent.None;
            if (rights.Stop == ConnectionStates.StopIntent.ForceCore) ok &= core && stopping && force && !service;
            if (rights.Stop == ConnectionStates.StopIntent.CancelConnection) ok &= check && !cancelled && !service && !core && !exiting;
            if (rights.CanPrepareForConnection) ok &= check && !cancelled && !service && !core && !exiting;
            if (rights.Stop == ConnectionStates.StopIntent.CancelRetry) ok &= retry && !check && !core && !service && !exiting;
        }
        Console.WriteLine(ok ? "OPERATION_MATRIX_PASS cases=256" : "OPERATION_MATRIX_FAIL");
        return ok;
    }

    private static bool ServiceGateInvariants()
    {
        Guid id = Guid.NewGuid();
        string name = @"Local\CheZhiTest-" + id.ToString("N");
        Func<int> launch = delegate {
            using (Process child = Process.Start(new ProcessStartInfo { FileName = Application.ExecutablePath,
                Arguments = "--self-test-service-gate " + id.ToString("N"), UseShellExecute = false, CreateNoWindow = true }))
            {
                if (child == null) return -1;
                if (!child.WaitForExit(5000)) { child.Kill(); child.WaitForExit(5000); return -1; }
                return child.ExitCode;
            }
        };
        bool ok = WithServiceMutationGate(name, launch) == 27 && launch() == 0;
        Console.WriteLine(ok ? "SERVICE_GATE_PASS" : "SERVICE_GATE_FAIL");
        return ok;
    }

    private static int ChangeServiceUnderGate(bool prepare, string operation = null)
    {
#if CHEZHI_LICENSED
        if (prepare && !MatchesServiceStopRequest(operation)) return 28;
#endif
        try
        {
            if (!ServiceInstalled())
            {
                // 没装天翼客户端就没有后台服务: “准备连接”无事可做直接成功, “恢复天翼”无从恢复
                return prepare ? 0 : 26;
            }
            string verifiedPath = ServiceExePath();
            bool identityOk = verifiedPath != null && VerifyServiceMutationIdentity(verifiedPath, prepare);
            int clients = ClientCount();
            DirectAdapterState direct = DirectAdaptersState();
            using (var service = new ServiceController(ServiceName))
            {
                service.Refresh();
                ServiceControllerStatus current = service.Status;
                bool canStop = current == ServiceControllerStatus.Running && service.CanStop;
                int guard = ServiceGuard(identityOk, clients, direct == DirectAdapterState.Idle, current, canStop, prepare);
                if (guard == 23 && direct == DirectAdapterState.Unknown) return 33;
                if (guard != 0) return guard;
#if CHEZHI_LICENSED
                if (prepare && !AuthorizeServiceStop()) return 28;
#endif
                // Narrow the external race window without claiming atomic SCM identity binding.
                if (!String.Equals(verifiedPath, ServiceExePath(), StringComparison.OrdinalIgnoreCase) ||
                    !VerifyServiceMutationIdentity(verifiedPath, prepare)) return 21;
                if (ClientCount() != 0) return 22;
                direct = DirectAdaptersState();
                if (direct != DirectAdapterState.Idle) return direct == DirectAdapterState.Active ? 23 : 33;
                service.Refresh();
                if (service.Status != current) return 24;
                if (prepare)
                {
                    if (current == ServiceControllerStatus.Stopped) return 0;
#if CHEZHI_LICENSED
                    if (!MatchesServiceStopRequest(operation)) return 28;
                    int stopResult = RequestServiceStop();
                    if (stopResult != 0) return stopResult;
#else
                    service.Stop();
#endif
                    service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
                else
                {
                    if (current == ServiceControllerStatus.Running) return 0;
                    service.Start();
                    service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                }
            }
            return 10; // confirmed change, distinct from idempotent no-op
        }
        catch (System.ServiceProcess.TimeoutException) { return 31; }
        catch (Win32Exception error) { return error.NativeErrorCode == 5 ? 32 : 25; }
        catch { return 25; }
    }

    private static bool VerifyServiceMutationIdentity(string servicePath, bool prepare)
    {
#if CHEZHI_LICENSED
        if (prepare) return ServiceIdentity.VerifyExpectedServiceForStop(servicePath);
#endif
        return ServiceIdentity.VerifyExpectedService(servicePath);
    }

#if CHEZHI_LICENSED
    private static bool MatchesServiceStopRequest(string operation)
    {
#if CHEZHI_LICENSE_UI_TEST || CHEZHI_LICENSED_TEST
        return false;
#else
        if (operation == null) return false;
        var journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
        return journal.MatchesPendingPrepare(operation, ReadBootSequence(), DateTime.UtcNow);
#endif
    }

    private static bool AuthorizeServiceStop()
    {
#if CHEZHI_LICENSE_UI_TEST || CHEZHI_LICENSED_TEST
        return false;
#else
        using (var gate = new DesktopLicenseGate()) return gate.HasSavedServiceAuthorization();
#endif
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeServiceStatus
    {
        internal uint Type, State, ControlsAccepted, Win32ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    }

    private sealed class NativeServiceHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public NativeServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() { return CloseServiceHandle(handle); }
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern NativeServiceHandle OpenSCManager(string machine, string database, uint access);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern NativeServiceHandle OpenService(NativeServiceHandle manager, string service, uint access);

    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ControlService(NativeServiceHandle service, uint control, out NativeServiceStatus status);

    private static int RequestServiceStop()
    {
        const uint ConnectToScm = 0x0001, StopAccess = 0x0020, ServiceControlStop = 1;
        using (var manager = OpenSCManager(null, null, ConnectToScm))
        {
            if (manager.IsInvalid) return ServiceStopError(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            using (var service = OpenService(manager, ServiceName, StopAccess))
            {
                if (service.IsInvalid) return ServiceStopError(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                NativeServiceStatus status;
                return ControlService(service, ServiceControlStop, out status) ? 0 :
                    ServiceStopError(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            }
        }
    }

    private static int ServiceStopError(int error)
    {
        switch (error)
        {
            case 5: return 32;
            case 1051: return 30;
            case 1053: return 31;
            case 1061: return 24;
            default: return 25;
        }
    }
#endif

        private static string ServiceError(int code)
        {
            switch (code)
            {
                case 20: return "未获得管理员权限，操作已取消。";
                case 21: return "天翼服务文件路径或数字签名身份未通过验证；未执行切换。请核对官方客户端。";
                case 26: return "未安装天翼后台服务，请检查官方客户端安装。";
                case 27: return "另一个服务切换正在执行，或无法确认切换互斥状态；未执行新的服务修改。";
                case 28: return "服务切换请求或本机离线授权未通过复验。请联网核验已保存的卡密和离线授权后重试。";
                case 29: return "管理员确认使用了不同的 Windows 账号。切换需要当前持有离线授权的账号完成提权。";
                case 30: return "有其他正在运行的服务依赖天翼服务，Windows 拒绝停止。";
                case 31: return "Windows 未在规定时间内确认服务切换，请核对服务状态后重试。";
                case 32: return "Windows 拒绝访问天翼服务。请核对该账号的服务控制权限（错误 5）。";
                case 22: return "仍有天翼客户端或认证进程在运行，请先断开并完全退出。";
                case 23: return "Windows 检测到移动热点或 Wi-Fi Direct 连接仍在使用，请先关闭热点或断开无线投屏。";
                case 33: return "Windows 未能确认 Wi-Fi Direct 网卡已断开，已暂停天翼服务切换。";
                case 24: return "天翼服务正在切换中，请稍后再试。";
                default: return "操作未完成，请检查服务状态后重试。";
            }
        }

    // Parse only the authenticated child pipe's allowlisted protocol fields.
    // Never retain arbitrary JSON strings in diagnostics.
    private static string ParseCoreEvent(string line, int expectedPid)
    {
        const string prefix = "EPHEMERAL_EVENT ";
        if (String.IsNullOrEmpty(line) || line.Length > 512 || !line.StartsWith(prefix, StringComparison.Ordinal)) return null;
        try
        {
            var obj = new JavaScriptSerializer { MaxJsonLength = 512, RecursionLimit = 4 }
                .DeserializeObject(line.Substring(prefix.Length)) as System.Collections.Generic.Dictionary<string, object>;
            if (obj == null || obj.Count != 5 || !obj.ContainsKey("v") || !obj.ContainsKey("pid") ||
                !obj.ContainsKey("event") || !obj.ContainsKey("code") || !obj.ContainsKey("error") ||
                !(obj["v"] is int) || (int)obj["v"] != 1 || !(obj["pid"] is int) ||
                (int)obj["pid"] != expectedPid || !(obj["code"] is int) ||
                !String.Equals(obj["error"] as string, "unknown", StringComparison.Ordinal)) return null;
            string ev = obj["event"] as string;
            int code = (int)obj["code"];
            switch (ev)
            {
                case "auth_ok": case "wait_network": case "online": case "stop_accepted": case "stop_channel_failed":
                case "network_online": case "network_required": case "network_unknown": case "auth_start": case "probe_ready":
                    return code == 0 ? ev : null;
                case "auth_failed": case "core_failed": return code != 0 ? ev : null;
                case "auth_retry_wait": return code > 0 && code <= 35 ? ev + ":" + code.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                case "network_retry_exhausted": return code == 1 || code == 2 ? ev : null;
                case "test_crash": return code == 3 ? ev : null;
                case "exit": return ev;
                default: return null;
            }
        }
        catch { return null; }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Process, Task> CoreReaders =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Process, Task>();

    // A fixed-size reader enforces the bound before a complete line is allocated.
    private static void ReadBoundedEvents(TextReader reader, Action<string> receive)
    {
        char[] buffer = new char[256];
        var line = new StringBuilder(512);
        bool oversized = false;
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < count; i++)
            {
                char ch = buffer[i];
                if (ch == '\n')
                {
                    if (!oversized && receive != null) receive(line.ToString().TrimEnd('\r'));
                    line.Length = 0; oversized = false;
                }
                else if (!oversized)
                {
                    if (line.Length == 512) { line.Length = 0; oversized = true; }
                    else line.Append(ch);
                }
            }
        }
        // Incomplete final records are deliberately ignored.
    }

    private static string ValidateAuthInput(string username, string password, int channel)
    {
        if (String.IsNullOrEmpty(username) || String.IsNullOrEmpty(password)) return "请输入校园网账号和密码。";
        if (channel < 1 || channel > 5) return "请选择有效的设备类型。";
        if (username.IndexOf('\0') >= 0 || password.IndexOf('\0') >= 0) return "账号或密码含无效字符。";
        try
        {
            if (Utf8.GetByteCount(username) >= 16 || Utf8.GetByteCount(password) >= 128)
                return "账号需少于 16 字节、密码需少于 128 字节。";
            return null;
        }
        catch (EncoderFallbackException) { return "账号或密码含无效字符。"; }
    }

    private static Process LaunchCore(string mode, string username, string password, int channel, Action<Process, string> status,
        Action<Stream, Stream, Stream> captureStreams = null, Func<bool> licenseAdmission = null)
    {
#if CHEZHI_LICENSED
        if (mode == "--ephemeral-auth" && (licenseAdmission == null || !licenseAdmission()))
            throw new InvalidOperationException(LicenseRequiredMessage);
#endif
        string invalid = ValidateAuthInput(username, password, channel);
        if (invalid != null) throw new ArgumentException(invalid);
        string json = new JavaScriptSerializer().Serialize(new { username = username, password = password, channel = channel });
        if (Utf8.GetByteCount(json) + 1 >= 4096) throw new ArgumentException("输入过长，请检查账号和密码。");
        var si = new ProcessStartInfo {
            FileName = corePath, Arguments = mode, WorkingDirectory = tempDir,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        var p = new Process { StartInfo = si, EnableRaisingEvents = true };
        bool started = false;
        try
        {
        // Hold the verified file open without write/delete sharing until
        // CreateProcess returns; do not release it between hashing and launch.
        using (OpenVerifiedCore())
        {
#if CHEZHI_LICENSED
            if (mode == "--ephemeral-auth" && (licenseAdmission == null || !licenseAdmission()))
                throw new InvalidOperationException(LicenseRequiredMessage);
#endif
            if (!p.Start()) throw new InvalidOperationException("Core failed to start.");
            started = true;
        }
        int pid = p.Id;
        StreamReader errors = p.StandardError;
        StreamReader output = p.StandardOutput;
        if (captureStreams != null) captureStreams(p.StandardInput.BaseStream, output.BaseStream, errors.BaseStream);
        Task stderrTask = Task.Run(delegate {
            using (errors)
                ReadBoundedEvents(errors, delegate(string line) {
                    string ev = ParseCoreEvent(line, pid);
                    if (ev != null && status != null) status(p, ev);
                });
        });
        Task stdoutTask = Task.Run(delegate {
            using (output)
            {
                char[] buffer = new char[256];
                while (output.Read(buffer, 0, buffer.Length) > 0) { }
            }
        });
        CoreReaders.Add(p, Task.WhenAll(stderrTask, stdoutTask));

            byte[] bytes = Utf8.GetBytes(json + "\n");
            try { p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length); p.StandardInput.BaseStream.Flush(); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        catch
        {
            if (started) ReapOfflineOrFailedCore(p);
            else p.Dispose();
            throw;
        }
        return p;
    }

    private static bool DrainCoreReaders(Process p, int timeoutMs)
    {
        Task readers;
        if (!CoreReaders.TryGetValue(p, out readers)) return false;
        try { return readers.Wait(timeoutMs); }
        catch (AggregateException) { return false; }
        finally
        {
            if (readers.IsCompleted)
            {
                CoreReaders.Remove(p);
                try { if (p.HasExited) p.StandardInput.Dispose(); } catch { }
            }
        }
    }

    // For a failed launch or an explicitly offline test only; never use this
    // to terminate another client or a privileged service helper.
    private static void ReapOfflineOrFailedCore(Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                try { p.StandardInput.Close(); } catch { }
                if (!p.WaitForExit(5000))
                {
                    p.Kill();
                    p.WaitForExit(5000);
                }
            }
            DrainCoreReaders(p, 5000);
        }
        catch { }
        finally { DisposeCoreProcess(p); }
    }

    private static void DisposeCoreProcess(Process p)
    {
        if (p == null) return;
        // The caller owns redirected streams once it obtains them. Closing
        // stdin also signals EOF if Windows is shutting down.
        try { p.StandardInput.Dispose(); } catch { }
        try { if (p.HasExited) p.StandardOutput.Dispose(); } catch { }
        try { if (p.HasExited) p.StandardError.Dispose(); } catch { }
        p.Dispose();
    }

    private static int SampleHandles(int cycle)
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        using (Process self = Process.GetCurrentProcess())
        {
            int count = self.HandleCount;
            Console.WriteLine("RESOURCE_SAMPLE cycle=" + cycle + " handles=" + count +
                " private_bytes=" + self.PrivateMemorySize64 + " threads=" + self.Threads.Count);
            return count;
        }
    }

    private static int ResourceTests()
    {
        try
        {
            ExtractCore();
            using (OpenVerifiedCore())
            {
                bool writeDenied = false, deleteDenied = false;
                try { using (var writer = new FileStream(corePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } }
                catch (IOException) { writeDenied = true; }
                catch (UnauthorizedAccessException) { writeDenied = true; }
                try { File.Move(corePath, corePath + ".moved"); }
                catch (IOException) { deleteDenied = true; }
                catch (UnauthorizedAccessException) { deleteDenied = true; }
                if (!deleteDenied) File.Move(corePath + ".moved", corePath);
                if (!writeDenied || !deleteDenied) return 1;
            }
            Console.WriteLine("CORE_INTEGRITY_HANDLE_PASS");
            const int warmup = 10, measured = 100, budget = 32;
            int baseline = SampleHandles(-warmup), warm = 0, high = 0, finalCount = 0;
            int completed = 0;
            for (int cycle = 0; cycle < warmup + measured; cycle++)
            {
                Process child = null;
                try
                {
                    bool probe = cycle % 3 == 0;
                    using (var accepted = new System.Threading.ManualResetEvent(false))
                    {
                        Stream input = null, output = null, errors = null;
                        child = LaunchCore(probe ? "--ephemeral-probe" : "--ephemeral-check",
                            "dummy-user", "dummy-pass", 1, delegate(Process sender, string value) {
                                if (value == "stop_accepted") accepted.Set();
                            }, delegate(Stream i, Stream o, Stream e) { input = i; output = o; errors = e; });
                        // Capture before readers start: fast check mode can exit before LaunchCore returns.
                        if (probe && (!RequestStop(child) || !accepted.WaitOne(5000))) return 1;
                        if (!child.WaitForExit(10000) || child.ExitCode != 0 || !DrainCoreReaders(child, 5000)) return 1;
                        Task leftover;
                        if (CoreReaders.TryGetValue(child, out leftover) || input.CanWrite || output.CanRead || errors.CanRead)
                        {
                            Console.WriteLine("RESOURCE_STREAM_OPEN cycle=" + cycle);
                            return 1;
                        }
                    }
                    completed++;
                }
                finally { if (child != null) ReapOfflineOrFailedCore(child); }
                int progress = cycle + 1 - warmup;
                if (progress == 0) { warm = SampleHandles(0); high = warm; }
                else if (progress > 0 && progress % 25 == 0)
                {
                    finalCount = SampleHandles(progress);
                    high = Math.Max(high, finalCount);
                }
            }
            Console.WriteLine("RESOURCE_CYCLES=" + completed + " HANDLE_BASELINE=" + baseline +
                " HANDLE_WARM=" + warm + " HANDLE_FINAL=" + finalCount + " HANDLE_HIGH=" + high);
            // Bound post-warmup handle growth, not initial CLR allocations.
            if (high - warm > budget)
            {
                Console.WriteLine("CORE_RESOURCE_HANDLE_GROWTH_FAIL budget=" + budget);
                return 1;
            }
            Console.WriteLine("CORE_RESOURCE_PASS");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("CORE_RESOURCE_FAIL " + e.GetType().Name); return 1; }
        finally { CleanupCore(); }
    }

    private static bool RequestStop(Process p)
    {
        if (p == null || p.HasExited) return false;
        try
        {
            byte[] bytes = Encoding.ASCII.GetBytes("STOP\n");
            p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            p.StandardInput.BaseStream.Flush();
            return true;
        }
        catch (Exception e)
        {
            if (!(e is IOException) && !(e is ObjectDisposedException) && !(e is InvalidOperationException)) throw;
            try { p.StandardInput.Close(); } catch { }
            return false;
        }
    }

    private static int LogicTests()
    {
        bool ok = CanConnect(ServiceControllerStatus.Stopped, 0)
            && !CanConnect(ServiceControllerStatus.Stopped, 1)
            && !CanConnect(ServiceControllerStatus.Running, 0)
            && !CanConnect(ServiceControllerStatus.StopPending, 0)
            && ServiceError(22).Contains("认证进程")
            && ServiceError(23).Contains("热点")
            && ServiceGuard(false, 0, true, ServiceControllerStatus.Running, true, true) == 21
            && ServiceGuard(true, 1, true, ServiceControllerStatus.Running, true, true) == 22
            && ServiceGuard(true, 0, false, ServiceControllerStatus.Stopped, false, false) == 23
            && ServiceGuard(true, 0, true, ServiceControllerStatus.StopPending, false, true) == 24
            && ServiceGuard(true, 0, true, ServiceControllerStatus.Running, false, true) == 24
            && ServiceGuard(true, 0, true, ServiceControllerStatus.Running, true, true) == 0
            && ServiceGuard(true, 0, true, ServiceControllerStatus.Stopped, false, false) == 0
            && ValidateAuthInput("a", "b", 1) == null
            && ValidateAuthInput(new string('a', 16), "b", 1) != null
            && ValidateAuthInput("a", new string('b', 128), 1) != null
            && ValidateAuthInput("a", "b", 0) != null
            && ValidateAuthInput("a", "b\0", 1) != null
            && OperationPermissionInvariants() && ServiceGateInvariants() && CleanupScopeInvariants() && ServicePathInvariants() && HandoffInvariants() && StateMachineInvariants() && CoreEventInvariants() && ServiceJournal.SelfTest() && BootSequenceInvariants() && ServiceIdentity.NativeLayoutIsValid() && ServiceIdentity.IsKnownPublisher("中数通信息有限公司", "")
            && ServiceIdentity.DescribeTrustFailure(unchecked((int)0x800B0101)) == "signature_certificate_time_invalid"
            && ServiceIdentity.DescribeTrustFailure(unchecked((int)0x800B010A)) == "signature_chain_untrusted"
            && ServiceIdentity.DescribeTrustFailure(unchecked((int)0x80096010)) == "signature_digest_mismatch"
            && ServiceIdentity.DescribeTrustFailure(null) == "signature_unavailable"
            && ReviewedServiceStopInvariants()
            && ClassifyDirectAdapter(null, OperationalStatus.Down) == DirectAdapterState.Idle
            && ClassifyDirectAdapter(null, OperationalStatus.Up) == DirectAdapterState.Active
            && ClassifyDirectAdapter(null, null) == DirectAdapterState.Unknown
            && ClassifyDirectAdapter(null, OperationalStatus.Dormant) == DirectAdapterState.Unknown
            && ClassifyDirectAdapter(2, OperationalStatus.Down) == DirectAdapterState.Active
            && HotspotStatusText(0, true, DirectAdapterState.Active) == "热点 0 台"
            && HotspotStatusText(null, true, DirectAdapterState.Active) == "热点状态未知"
            && HotspotStatusText(null, true, DirectAdapterState.Unknown) == "热点状态未知"
            && HotspotStatusText(null, true, DirectAdapterState.Idle) == "热点已关闭"
            && HotspotStatusText(null, false, DirectAdapterState.Idle) == "热点状态未知"
            && !ServiceIdentity.IsKnownPublisher("fake telecom", "CN=fake telecom");
        Console.WriteLine(ok ? "LOGIC_PASS" : "LOGIC_FAIL");
        return ok ? 0 : 1;
    }

    private static bool ReviewedServiceStopInvariants()
    {
        const string reviewed = "23B08C4C0CF6BEC198A6DF5C6CF86754BD64260207685F9595B42415B843F97F";
        const int certificateTime = unchecked((int)0x800B0101);
        return ServiceIdentity.IsReviewedLegacyStopDigest(certificateTime, reviewed) &&
            !ServiceIdentity.IsReviewedLegacyStopDigest(certificateTime, new string('0', 64)) &&
            !ServiceIdentity.IsReviewedLegacyStopDigest(unchecked((int)0x80096010), reviewed) &&
            !ServiceIdentity.IsReviewedLegacyStopDigest(unchecked((int)0x800B0109), reviewed) &&
            !ServiceIdentity.IsReviewedLegacyStopDigest(null, reviewed);
    }

    // 状态机不变量（7.2）：合法迁移被接受、非法迁移被拒绝；操作结果不改变连接状态；
    // 任何路径都不能"跳过认证直接变成已认证"；停止/登出后回到 Idle 而非保持已认证。
    private static bool ServicePathInvariants()
    {
        string reason;
        bool ok = ParseServiceImage("\"C:\\Program Files\\Vendor\\ESurfingSvr.exe\" -service", out reason)
            == @"C:\Program Files\Vendor\ESurfingSvr.exe" && reason == "resolved";
        ok &= ParseServiceImage(@"D:\Vendor\ESurfingSvr.exe -service", out reason)
            == @"D:\Vendor\ESurfingSvr.exe" && reason == "resolved";
        ok &= ParseServiceImage(@"C:\Program Files\Vendor\ESurfingSvr.exe -service", out reason) == null
            && reason == "unquoted_service_path";
        ok &= ParseServiceImage("\"C:\\Vendor\\ESurfingSvr.exe\"invalid", out reason) == null;
        ok &= ParseServiceImage(@"C:\Vendor\ESurfingSvr.exe.fake", out reason) == null;
        ok &= ParseServiceImage(@"ESurfingSvr.exe", out reason) == null;
        ok &= ParseServiceImage(@"\\server\share\ESurfingSvr.exe", out reason) == null;
        ok &= ParseServiceImage(@"C:\Vendor\Other.exe -arg ESurfingSvr.exe", out reason) == null;
        Console.WriteLine(ok ? "SERVICE_PATH_PASS" : "SERVICE_PATH_FAIL");
        return ok;
    }

    private static bool HandoffInvariants()
    {
        var c = ConnectionStates.HandoffIntent.Connect;
        var p = ConnectionStates.HandoffIntent.Prepare;
        var r = ConnectionStates.HandoffIntent.Restore;
        var running = ConnectionStates.ServiceState.Running;
        var stopped = ConnectionStates.ServiceState.Stopped;
        var absent = ConnectionStates.ServiceState.NotInstalled;
        var moving = ConnectionStates.ServiceState.Transitioning;
        var unknown = ConnectionStates.ServiceState.Unknown;
        bool ok = true;
        foreach (var intent in new[] { c, p, r })
        {
            ok &= ConnectionStates.DecideHandoff(intent, unknown, 0) == ConnectionStates.HandoffDecision.BlockUnknown;
            ok &= ConnectionStates.DecideHandoff(intent, running, -1) == ConnectionStates.HandoffDecision.BlockUnknown;
            ok &= ConnectionStates.DecideHandoff(intent, moving, 0) == ConnectionStates.HandoffDecision.WaitForService;
            ok &= ConnectionStates.DecideHandoff(intent, stopped, 1) == ConnectionStates.HandoffDecision.WaitForClient;
        }
        ok &= ConnectionStates.DecideHandoff(c, running, 1) == ConnectionStates.HandoffDecision.WaitForClient;
        ok &= ConnectionStates.DecideHandoff(c, running, 0) == ConnectionStates.HandoffDecision.NeedStopService;
        ok &= ConnectionStates.DecideHandoff(c, stopped, 0) == ConnectionStates.HandoffDecision.Ready;
        ok &= ConnectionStates.DecideHandoff(p, stopped, 0) == ConnectionStates.HandoffDecision.Ready;
        ok &= ConnectionStates.DecideHandoff(p, absent, 0) == ConnectionStates.HandoffDecision.Ready;
        ok &= ConnectionStates.DecideHandoff(r, running, 0) == ConnectionStates.HandoffDecision.LaunchClient;
        ok &= ConnectionStates.DecideHandoff(r, running, 1, true) == ConnectionStates.HandoffDecision.ExistingClient;
        ok &= ConnectionStates.DecideHandoff(r, running, 1, false) == ConnectionStates.HandoffDecision.WaitForClient;
        ok &= ConnectionStates.DecideHandoff(r, stopped, 0) == ConnectionStates.HandoffDecision.NeedStartService;
        var model = new ConnectionState();
        foreach (ConnectionStates.HandoffState phase in Enum.GetValues(typeof(ConnectionStates.HandoffState)))
        { model.SetHandoff(phase); ok &= model.Auth == ConnectionStates.AuthState.Idle && model.PillText != "认证失败"; }
        Console.WriteLine(ok ? "HANDOFF_PASS" : "HANDOFF_FAIL");
        return ok;
    }

    private static int SignatureTests(string signedPath)
    {
        // Read-only verification of an external signed fixture, never execute it.
        string dir = Path.Combine(Path.GetTempPath(), "ChezhiSignatureTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            if (!ServiceIdentity.NativeLayoutIsValid()) { Console.WriteLine("SIGNATURE_LAYOUT_FAIL"); return 1; }
            if (!ServiceIdentity.HasValidSignature(signedPath)) { Console.WriteLine("SIGNATURE_VALID_FIXTURE_FAIL"); return 1; }
            string damaged = Path.Combine(dir, "damaged.exe");
            File.Copy(signedPath, damaged);
            using (var fs = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (fs.Length < 128) return 1;
                fs.Position = 64;
                int original = fs.ReadByte();
                fs.Position = 64; fs.WriteByte((byte)(original ^ 1));
            }
            string unsigned = Path.Combine(dir, "unsigned.txt");
            File.WriteAllText(unsigned, "unsigned fixture");
            if (ServiceIdentity.HasValidSignature(damaged)) { Console.WriteLine("SIGNATURE_TAMPERED_ACCEPTED"); return 1; }
            if (ServiceIdentity.HasValidSignature(unsigned)) { Console.WriteLine("SIGNATURE_UNSIGNED_ACCEPTED"); return 1; }
            if (!ServiceIdentity.HasValidSignature(signedPath)) { Console.WriteLine("SIGNATURE_REPEAT_FAIL"); return 1; }
            Console.WriteLine("SIGNATURE_PASS");
            return 0;
        }
        catch { return 1; }
        finally { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
    }

    private static bool CoreEventInvariants()
    {
        string valid = "EPHEMERAL_EVENT {\"v\":1,\"pid\":42,\"event\":\"auth_ok\",\"code\":0,\"error\":\"unknown\"}";
        return ParseCoreEvent(valid, 42) == "auth_ok" && ParseCoreEvent(valid, 43) == null
            && ParseCoreEvent(valid.Replace("\"v\":1", "\"v\":2"), 42) == null
            && ParseCoreEvent(valid.Replace("unknown", "secret"), 42) == null
            && ParseCoreEvent(valid.Replace("auth_ok", "secret"), 42) == null
            && ParseCoreEvent(valid.Replace("auth_ok", "auth_retry_wait"), 42) == null
            && ParseCoreEvent(valid.Replace("auth_ok", "auth_retry_wait").Replace("\"code\":0", "\"code\":3"), 42) == "auth_retry_wait:3"
            && ParseCoreEvent(valid.Replace("auth_ok", "auth_retry_wait").Replace("\"code\":0", "\"code\":36"), 42) == null
            && ParseCoreEvent(valid.Replace("\"code\":0", "\"code\":\"0\""), 42) == null
            && ParseCoreEvent(valid + new string('x', 512), 42) == null
            && ParseCoreEvent("EPHEMERAL_AUTH_OK", 42) == null && BoundedReaderInvariants();
    }

    private static bool BoundedReaderInvariants()
    {
        var lines = new List<string>();
        using (var reader = new StringReader(new string('x', 65536) + "\nvalid\r\npartial"))
            ReadBoundedEvents(reader, lines.Add);
        return lines.Count == 1 && lines[0] == "valid";
    }

    private static bool StateMachineInvariants()
    {
        var m = new ConnectionState();
        bool ok = true;

        // 正常链路：Idle → Authenticating → Authenticated → LoggingOut → Idle
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticating, "connect");
        ok &= m.Auth == ConnectionStates.AuthState.Authenticating;
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticated, "auth_ok");
        ok &= m.PillText == "已认证";
        ok &= m.TrySetAuth(ConnectionStates.AuthState.LoggingOut, "stop_accepted");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Idle, "exited");
        ok &= m.PillText == "未连接";

        // 非法迁移：Idle 不能直接跳到"已认证"（未认证不得显示已连接）
        ok &= !m.TrySetAuth(ConnectionStates.AuthState.Authenticated, "short-circuit");
        ok &= m.Auth == ConnectionStates.AuthState.Idle;
        // 已认证态不能"不经停止直接回等待网络"（须先停止/失败）
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticating, "retry") && m.TrySetAuth(ConnectionStates.AuthState.Authenticated, "ok");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.WaitingForNetwork, "network-lost");
        ok &= !m.TrySetAuth(ConnectionStates.AuthState.RetryScheduled, "invalid-direct-retry");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticated, "auth-after-wait");

        // 失败链路：Authenticating → Failed →（重新认证）Authenticating
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Failed, "auth_failed");
        ok &= m.PillText == "认证失败";
        m.Failure = ConnectionStates.FailureKind.Network;
        ok &= m.PillText == "网络异常";
        m.Failure = ConnectionStates.FailureKind.Runtime;
        ok &= m.PillText == "运行中断";
        m.Failure = ConnectionStates.FailureKind.Authentication;
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticating, "manual-retry");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.WaitingForNetwork, "wait");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.AuthenticatedBySession, "online");
        m.SetNetwork(ConnectionStates.NetworkState.InternetAvailable);
        ok &= m.PillText == "已联网";
        m.SetNetwork(ConnectionStates.NetworkState.Unknown);
        ok &= m.PillText == "网络待确认";

        // 操作结果不变量：保存/删除/服务切换成功不得改变连接状态
        ConnectionStates.AuthState before = m.Auth;
        m.RecordOperation(ConnectionStates.OpResult.Success, "save-credentials");
        m.RecordOperation(ConnectionStates.OpResult.Success, "forget-credentials");
        m.RecordOperation(ConnectionStates.OpResult.Warning, "service-transition");
        ok &= m.Auth == before;

        // 非法迁移必须被记录（供诊断）
        ok &= m.RejectedTransitions.Count >= 2;
        return ok;
    }

    private static int ObserveTests()
    {
        try
        {
            Console.WriteLine("ServiceInstalled=" + ServiceInstalled());
            Console.WriteLine("ServiceIdentity=" + IsExpectedService());
            Console.WriteLine("OtherClients=" + ClientCount());
            var direct = DirectAdaptersState();
            Console.WriteLine("DirectIdle=" + (direct == DirectAdapterState.Idle));
            Console.WriteLine("DirectState=" + direct);
            Console.WriteLine("ConnectAllowed=" + (CheckBeforeConnect() == null));
            return 0;
        }
        catch (Exception e) { Console.WriteLine("OBSERVE_ERROR " + e.GetType().Name); return 1; }
    }

    private static SavedCredential DummyCredential(string fixtureDirectory)
    {
        // Derive non-secret test data from this test's unique temporary directory.
        // Reproduce the same sample across the offline child process and UI reload.
        string sample = Path.GetFileName(Path.GetFullPath(fixtureDirectory));
        if (string.IsNullOrEmpty(sample)) throw new ArgumentException("Missing fixture directory");
        string sampleText = string.Format("synthetic:{0}:\"\\中文", sample);
        return new SavedCredential { Username = "测试12", Password = sampleText, Channel = 3 };
    }

    private static bool SameCredential(SavedCredential a, SavedCredential b)
    {
        return a != null && b != null && a.Username == b.Username && a.Password == b.Password && a.Channel == b.Channel;
    }

    private static int CredentialReadTest(string dir)
    {
        try { return SameCredential(new CredentialStore(dir).Load(), DummyCredential(dir)) ? 0 : 1; }
        catch { return 1; }
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length) return false;
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) j++;
            if (j == needle.Length) return true;
        }
        return false;
    }

    private static int CredentialTests()
    {
        string dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "ChezhiCredTest-" + Guid.NewGuid().ToString("N"));
        var store = new CredentialStore(dir);
        try
        {
            SavedCredential value = DummyCredential(dir);
            store.Save(value);
            byte[] bytes = File.ReadAllBytes(store.FilePath);
            if (ContainsBytes(bytes, Encoding.UTF8.GetBytes(value.Username)) ||
                ContainsBytes(bytes, Encoding.UTF8.GetBytes(value.Password)) ||
                ContainsBytes(bytes, Encoding.Unicode.GetBytes(value.Username)) ||
                ContainsBytes(bytes, Encoding.Unicode.GetBytes(value.Password)) ||
                !SameCredential(store.Load(), value)) return 1;
            var start = new ProcessStartInfo {
                FileName = Application.ExecutablePath,
                Arguments = "--self-test-credential-read \"" + dir + "\"",
                UseShellExecute = false, CreateNoWindow = true
            };
            using (var child = Process.Start(start))
            {
                if (child == null || !child.WaitForExit(10000) || child.ExitCode != 0) return 1;
            }
            value.Password = "another-dummy-password";
            store.Save(value);
            if (!SameCredential(store.Load(), value)) return 1;
            using (var heldLease = new FileStream(store.LeasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                bool busy = false;
                try { store.Load(); } catch (CredentialStoreBusyException) { busy = true; }
                if (!busy) return 1;
            }
            if (!SameCredential(store.Load(), value)) return 1;
            byte[] invalid = Encoding.ASCII.GetBytes("UNKNOWN-RECORD");
            File.WriteAllBytes(store.FilePath, invalid);
            bool refused = false;
            try { store.Save(value); } catch { refused = true; }
            if (!refused || !File.ReadAllBytes(store.FilePath).SequenceEqual(invalid)) return 1;
            refused = false;
            try { store.Forget(); } catch (InvalidDataException) { refused = true; }
            if (!refused || !File.ReadAllBytes(store.FilePath).SequenceEqual(invalid)) return 1;
            File.WriteAllBytes(store.FilePath, Encoding.ASCII.GetBytes("CZT1"));
            store.Forget();
            if (store.Load() != null) return 1;
            File.WriteAllBytes(store.FilePath, new byte[65537]);
            refused = false;
            try { store.Load(); } catch (InvalidDataException) { refused = true; }
            if (!refused || new FileInfo(store.FilePath).Length != 65537) return 1;
            using (var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                refused = false;
                try { store.Load(); } catch (IOException) { refused = true; }
                if (!refused) return 1;
            }
            File.Delete(store.FilePath);
            if (store.Load() != null) return 1;
            // Derive the deliberately invalid value from the existing offline
            // fixture, never from a real credential.
            value.Password = DummyCredential(dir).Password + '\0';
            refused = false;
            try { store.Save(value); } catch (InvalidDataException) { refused = true; }
            if (!refused || File.Exists(store.FilePath)) return 1;
            Console.WriteLine("CREDENTIAL_BOUNDED_READ_PASS");
            Console.WriteLine("CREDENTIALS_PASS");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("CREDENTIALS_ERROR " + e.GetType().Name); return 1; }
        finally
        {
            try { if (File.Exists(store.FilePath)) File.Delete(store.FilePath); } catch { }
            try { File.Delete(store.LeasePath); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, false); } catch { }
        }
    }

#if CHEZHI_LICENSED && CHEZHI_LICENSED_TEST
    // Negative-only fixture: no trusted DLL, card, CNG, service or network
    // calls. Never built into the production-shaped candidate.
    private static int LicensedBoundaryTests()
    {
        string dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "ChezhiLicenseUi-" + Guid.NewGuid().ToString("N"));
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Each independent prepare boundary must deny before SCM/WMI.
            // This fixture must never exercise restore or real service mutation.
            if (ChangeService(true) != 28 || ChangeServiceUnderGate(true) != 28) return 1;
            bool denied = false;
            try { LaunchCore("--ephemeral-auth", "dummy-user", "dummy-pass", 1, null); }
            catch (InvalidOperationException ex) { denied = ex.Message == LicenseRequiredMessage; }
            if (!denied || corePath != null) return 1;
            using (var window = new MainWindow(dir, true))
            {
#if CHEZHI_DESKTOP_HANDOFF
                if (!window.CheckUpdateAdmissionForTest()) return 1;
#if CHEZHI_UPDATE_NATIVE_PROBE
                if (!window.CheckNativeCoreUpdateRefusalForTest()) return 1;
#endif
#endif
                window.Show(); Application.DoEvents();
                if (!window.CheckLicensedBoundaryForTest()) return 1;
                window.Dispose();
                if (!window.CheckDisposedResourcesForTest()) return 1;
            }
            return 0;
        }
        catch { return 1; }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
#endif

#if CHEZHI_LICENSED && CHEZHI_LICENSE_UI_TEST
#if NATIVE_CORE_UPGRADE_FIXTURE
    internal static int RunInstalledUpdateWindowFixture(string root, Func<Form, int> receipt)
    {
        Guid id = Guid.Parse(File.ReadAllText(Path.Combine(root, "profile-id.txt")));
        string credentials = Path.Combine(root, "campus-credentials-fixture");
        using (var window = new MainWindow(credentials, true, licenseFixture: id))
        {
            int result = 32;
            window.Shown += async delegate {
                try
                {
                    if (await window.CheckInstalledUpdateWindowFixture())
                        result = receipt(window);
                }
                catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
                finally { Application.ExitThread(); }
            };
            Application.Run(window);
            window.Dispose();
            return window.CheckDisposedResourcesForTest() && corePath == null ? result : 32;
        }
    }
#endif

    internal static async Task CheckOnlineMainWindowFixture(Guid id, string card, string offlineMode)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ChezhiOnlineMainWindow-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var window = new MainWindow(dir, true, skipStartupAutoConnect: true, licenseFixture: id))
            {
                window.Show();
                await window.CheckOnlineLicenseForTest(card);
#if CHEZHI_LOCAL_PORTABLE_V1
                window.CheckLocalPortableVersionForTest();
#endif
                window.Dispose();
                if (!window.CheckDisposedResourcesForTest() || corePath != null)
                    throw new InvalidOperationException("Online main-window fixture cleanup failed.");
            }
            using (var reopened = new MainWindow(dir, true, skipStartupAutoConnect: true, licenseFixture: id))
            {
                reopened.Show();
                File.WriteAllText(offlineMode, "unavailable");
                try { await reopened.CheckSavedStartupWithoutNetworkForTest(); }
                finally { File.Delete(offlineMode); }
                // Preserve the same window and its native transport backoff.
                await Task.Delay(5100);
                await reopened.CheckSavedStartupAutomaticRecoveryForTest();
                await reopened.CheckSavedStartupAuthorizationForTest();
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
#endif

    private static int UiTests()
    {
        string dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "ChezhiUiTest-" + Guid.NewGuid().ToString("N"));
        var store = new CredentialStore(dir);
        try
        {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            using (var first = new MainWindow(dir, true))
            {
                first.Show(); Application.DoEvents();
                if (!first.CheckAdaptiveLayoutForTest()) return 1;
                first.ShowPreferences(); // Offline layout check only; never persist preferences.
                if (!first.CheckNetworkMetricsForTest()) return 1;
                using (var recovery = new MainWindow(dir, true))
                {
                    recovery.Show(); Application.DoEvents();
                    if (!recovery.CheckRecoveryProjection()) return 1;
                }
                if (!first.CheckHandoffCancellationForTest()) return 1;
                if (!first.CheckOperationProjectionForTest()) return 1;
                if (!first.CheckCredentialSaveOrderingForTest()) return 1;
                if (!first.CheckTrayAndSaveForTest()) return 1;
            }
            using (var second = new MainWindow(dir, true))
            {
                second.Show(); Application.DoEvents();
                if (!second.CheckCredentialReloadForTest()) return 1;
            }
            // P10/A06：崩溃注入——核心崩溃钩子模式下验证"有界自动恢复"被正确调度
            using (var third = new MainWindow(dir, true))
            {
                third.Show(); Application.DoEvents();
                if (!third.CheckAutoRetryForTest()) return 1;
            }
            using (var fourth = new MainWindow(dir, true))
            {
                fourth.Show(); Application.DoEvents();
                if (!fourth.CheckCoreEventLifecycleForTest()) return 1;
            }
            using (var fifth = new MainWindow(dir, true))
            {
                fifth.Show(); Application.DoEvents();
                if (!fifth.CheckServiceRecoveryForTest(dir)) return 1;
            }
            // Repeated direct Dispose must clean resources even without FormClosed.
            for (int i = 0; i < 5; i++)
            {
                var window = new MainWindow(dir, true);
                window.Show(); Application.DoEvents();
                window.Dispose();
                if (!window.CheckDisposedResourcesForTest()) return 1;
                window.Dispose();
            }
            Console.WriteLine("UI_DISPOSE_PASS");
            Console.WriteLine("UI_TRAY_PASS");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("UI_TEST_ERROR " + e.GetType().Name); return 1; }
        finally
        {
            CleanupCore(); // 崩溃注入测试释放过核心，统一清理
            try { if (File.Exists(store.FilePath)) File.Delete(store.FilePath); } catch { }
            try { File.Delete(store.LeasePath); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, false); } catch { }
        }
    }

    private static int ApplicationLifecycleTests(bool uiStress = false)
    {
        string dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), (uiStress ? "ChezhiUiStress-" : "ChezhiAppLifecycle-") + Guid.NewGuid().ToString("N"));
        int result = 1;
        try
        {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            Control.CheckForIllegalCrossThreadCalls = true;
            using (var window = new MainWindow(dir, true))
            {
                window.Shown += async delegate {
                    try
                    {
                        // A dedicated, real WinForms message loop owns all UI continuations.
                        if (!(System.Threading.SynchronizationContext.Current is WindowsFormsSynchronizationContext))
                            throw new InvalidOperationException("Missing WinForms synchronization context.");
                        bool ok = uiStress ? await window.CheckUiStressForTestAsync() : await window.CheckRepeatedApplicationLifecycleForTestAsync();
                        result = ok ? 0 : 1;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("APP_LIFECYCLE_ERROR " + ex.GetType().Name + "\n" + ex.StackTrace);
                    }
                    finally { Application.ExitThread(); }
                };
                Application.Run(window);
            }
            return result;
        }
        catch (Exception ex) { Console.WriteLine("APP_LIFECYCLE_HOST_ERROR " + ex.GetType().Name + "\n" + ex.StackTrace); return 1; }
        finally
        {
            CleanupCore();
            try { File.Delete(new CredentialStore(dir).LeasePath); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, false); } catch { }
        }
    }

    private static int StubTestChild()
    {
        string line;
        while ((line = Console.ReadLine()) != null) if (line == "STOP") return 0;
        return 0;
    }

    private static int NativeNetTests()
    {
        try
        {
            ExtractCore();
            using (var child = new Process { StartInfo = new ProcessStartInfo {
                FileName = corePath, Arguments = "--self-test-net-resources", WorkingDirectory = tempDir,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true } })
            {
                bool started = false;
                try
                {
                    using (OpenVerifiedCore()) { started = child.Start(); }
                    if (!started) return 1;
                    var output = child.StandardOutput.ReadToEndAsync();
                    var errors = child.StandardError.ReadToEndAsync();
                    if (!child.WaitForExit(10000) || !Task.WaitAll(new Task[] { output, errors }, 5000)) return 1;
                    bool ok = child.ExitCode == 0 && errors.Result.Contains("NATIVE_NET_RESOURCE_PASS");
                    Console.WriteLine(ok ? "NATIVE_NET_RESOURCE_PASS" : "NATIVE_NET_RESOURCE_FAIL exit=" + child.ExitCode);
                    return ok ? 0 : 1;
                }
                finally
                {
                    if (started && !child.HasExited) { child.Kill(); child.WaitForExit(5000); }
                }
            }
        }
        catch (Exception ex) { Console.WriteLine("NATIVE_NET_RESOURCE_ERROR " + ex.GetType().Name); return 1; }
        finally { CleanupCore(); }
    }

    private static int NativeInputTests()
    {
        // Raw bytes exercise the native parser, bypassing GUI validation.
        // Every child is explicitly --ephemeral-check, never network auth.
        try
        {
            ExtractCore();
            string valid = new JavaScriptSerializer().Serialize(new { username = "dummy-user", password = "dummy-pass", channel = 1 });
            var cases = new List<KeyValuePair<byte[], bool>>();
            Action<string, bool> add = (value, ok) => cases.Add(new KeyValuePair<byte[], bool>(Utf8.GetBytes(value), ok));
            add(valid + "\n", true);
            add(valid + " \t\r\n", true);
            add(valid + " {}\n", false);
            add(valid.TrimEnd('}') + ",\"username\":\"duplicate\"}\n", false);
            add(valid.TrimEnd('}') + ",\"extra\":0}\n", false);
            add(valid.Replace("\"username\"", "\"Username\"") + "\n", false);
            add(valid.Replace("dummy-pass", "dummy-pass\\u0000suffix") + "\n", false);
            add(valid.Replace("dummy-pass", "dummy-pass\\\\u0000") + "\n", true);
            add(valid.Replace("dummy-pass", "dummy-pass\0suffix") + "\n", false);
            add(valid.Replace("dummy-pass", "dummy-pass\t") + "\n", false);
            add(valid.Replace("dummy-pass", "dummy-pass\\q") + "\n", false);
            add(valid.Replace("dummy-user", "测试12") + "\n", true);
            add(valid.Replace("dummy-user", new string('a', 16)) + "\n", false);
            add(valid.Replace("dummy-pass", new string('b', 128)) + "\n", false);
            add(valid.Replace("\"channel\":1", "\"channel\":1.5") + "\n", false);
            add(valid.Replace("\"channel\":1", "\"channel\":6") + "\n", false);
            add(valid, false);
            add(valid + new string(' ', 4096) + "\n", false);
            byte[] invalidUtf8 = Utf8.GetBytes(valid + "\n");
            int offset = Array.IndexOf(invalidUtf8, (byte)'d');
            invalidUtf8[offset] = 0xff;
            cases.Add(new KeyValuePair<byte[], bool>(invalidUtf8, false));
            int index = 0;
            foreach (var fixture in cases)
            {
                using (var child = new Process { StartInfo = new ProcessStartInfo {
                    FileName = corePath, Arguments = "--ephemeral-check", WorkingDirectory = tempDir,
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true } })
                {
                    bool started = false;
                    try
                    {
                        using (OpenVerifiedCore()) { started = child.Start(); }
                        if (!started) return 1;
                        var output = child.StandardOutput.ReadToEndAsync();
                        var errors = child.StandardError.ReadToEndAsync();
                        try { child.StandardInput.BaseStream.Write(fixture.Key, 0, fixture.Key.Length); }
                        catch (IOException) { } // an invalid frame may be rejected before the write completes
                        try { child.StandardInput.Close(); } catch (IOException) { }
                        if (!child.WaitForExit(10000) || !Task.WaitAll(new Task[] { output, errors }, 5000)) return 1;
                        if (child.ExitCode != (fixture.Value ? 0 : 1) ||
                            (errors.Result.Contains("EPHEMERAL_CONFIG_OK") != fixture.Value) ||
                            output.Result.Contains("dummy-pass") || errors.Result.Contains("dummy-pass"))
                        {
                            Console.WriteLine("NATIVE_INPUT_FAIL case=" + index + " exit=" + child.ExitCode + " expected_valid=" + fixture.Value);
                            return 1;
                        }
                    }
                    finally
                    {
                        if (started && !child.HasExited) { child.Kill(); child.WaitForExit(5000); }
                    }
                }
                index++;
            }
            Console.WriteLine("NATIVE_INPUT_PASS cases=" + index);
            return 0;
        }
        catch (Exception ex) { Console.WriteLine("NATIVE_INPUT_ERROR " + ex.GetType().Name); return 1; }
        finally { CleanupCore(); }
    }

    private static int CoreTest(bool stop)
    {
        Process p = null;
        try
        {
            ExtractCore();
            var accepted = new System.Threading.ManualResetEvent(false);
            // 结构化事件（协议 v1）端到端断言：probe 模式必须至少收到一行 EPHEMERAL_EVENT
            var sawEvent = new System.Threading.ManualResetEvent(false);
            p = LaunchCore(stop ? "--ephemeral-probe" : "--ephemeral-check", "dummy-user", "dummy-pass", 1,
                delegate(Process sender, string value)
                {
                    if (value == "stop_accepted") { accepted.Set(); sawEvent.Set(); }
                });
            bool ok;
            if (stop)
            {
                System.Threading.Thread.Sleep(500);
                ok = !p.HasExited && RequestStop(p) && accepted.WaitOne(5000) && sawEvent.WaitOne(5000) && p.WaitForExit(5000) && p.ExitCode == 0;
            }
            else ok = p.WaitForExit(10000) && p.ExitCode == 0;
            Console.WriteLine(ok ? (stop ? "STOP_PASS" : "CORE_PASS") : "CORE_FAIL");
            return ok ? 0 : 1;
        }
        catch (Exception e) { Console.WriteLine("CORE_ERROR " + e.GetType().Name); return 1; }
        finally
        {
            if (p != null) ReapOfflineOrFailedCore(p);
            CleanupCore();
        }
    }

    internal static class DialogUI
    {
        internal static Button ActionButton(string caption, bool primary=false, DialogResult result=DialogResult.None)
        {
            return new MainWindow.ModernButton {
                Text=caption, DialogResult=result, CornerRadius=10,
                Kind=primary ? MainWindow.ButtonKind.Primary : MainWindow.ButtonKind.Normal,
                Size=new Size(104,38), Margin=new Padding(8,0,0,4)
            };
        }

        internal static CheckBox RememberSwitch()
        {
            return new MainWindow.PreferenceSwitch { Dock=DockStyle.Top, Height=40, BackColor=Color.White };
        }

        internal static Control CardField(TextBox input)
        {
            input.BorderStyle=BorderStyle.None;
            input.Font=new Font("Microsoft YaHei UI",11F);
            input.AccessibleName="授权卡密";
            return new MainWindow.InputContainer(input) {
                Dock=DockStyle.Top, Height=46, Padding=new Padding(12,4,12,4), Margin=new Padding(0,6,0,6) };
        }

        // Keep the scroll style fixed while WinForms creates the native window.
        // RichEdit shows its vertical scroll bar only when the content overflows.
        internal static RichTextBox Reading(string value)
        {
            return new RichTextBox {
                DetectUrls=false, ReadOnly=true, Multiline=true, BorderStyle=BorderStyle.None,
                BackColor=Color.White, ForeColor=Color.FromArgb(50,62,90), Dock=DockStyle.Fill,
                ScrollBars=RichTextBoxScrollBars.Vertical, WordWrap=true, TabStop=false,
                Margin=Padding.Empty, Text=value ?? "" };
        }

        internal static void Frame(Form form, string heading, int width, int height, Control content, params Button[] actions)
        {
            form.SuspendLayout();
            form.AutoScaleDimensions=new SizeF(96,96);
            form.AutoScaleMode=AutoScaleMode.Dpi;
            form.Text="澈知科技";
            form.AccessibleName=heading;
            form.ShowIcon=false;
            form.ShowInTaskbar=false;
            form.MinimizeBox=form.MaximizeBox=false;
            form.StartPosition=FormStartPosition.CenterParent;
            form.Font=new Font("Microsoft YaHei UI",10F);
            form.BackColor=Color.FromArgb(247,248,255);
            form.ForeColor=Color.FromArgb(23,30,54);
            form.ClientSize=new Size(width,height);
            form.Padding=new Padding(20,12,20,16);
            var title=new Label { Text=heading, Dock=DockStyle.Top, Height=46, TextAlign=ContentAlignment.MiddleLeft,
                Font=new Font("Microsoft YaHei UI",14F,FontStyle.Bold), AutoEllipsis=true };
            var footer=new FlowLayoutPanel { Dock=DockStyle.Bottom, FlowDirection=FlowDirection.RightToLeft,
                AutoSize=true, AutoSizeMode=AutoSizeMode.GrowAndShrink, Padding=new Padding(0,14,0,0) };
            foreach(Button button in actions) footer.Controls.Add(button);
            var card=new MainWindow.ModernCard { Dock=DockStyle.Fill, Padding=new Padding(18), BackColor=Color.White };
            content.Dock=DockStyle.Fill;
            card.Controls.Add(content);
            form.Controls.Add(card);
            form.Controls.Add(footer);
            form.Controls.Add(title);
            form.ResumeLayout(true);
            form.Load+=delegate {
                Size limit=Screen.FromControl(form).WorkingArea.Size;
                form.Size=new Size(Math.Min(limit.Width,form.Width),Math.Min(limit.Height,form.Height));
                form.MinimumSize=new Size((int)(form.Width*0.9),(int)(form.Height*0.9));
            };
        }

        internal static DialogResult Show(string text,string title,MessageBoxButtons buttons,MessageBoxIcon icon)
        {
            return Show(null,text,title,buttons,icon);
        }

        internal static DialogResult Show(IWin32Window owner,string text,string title,MessageBoxButtons buttons,
            MessageBoxIcon icon,MessageBoxDefaultButton defaultButton=MessageBoxDefaultButton.Button1,string confirm=null)
        {
            bool yesNo=buttons==MessageBoxButtons.YesNo;
            bool choice=yesNo || buttons==MessageBoxButtons.OKCancel;
            bool warning=icon==MessageBoxIcon.Warning || icon==MessageBoxIcon.Error;
            using(var form=new Form())
            {
                var accept=ActionButton(confirm ?? (choice ? "继续" : "确定"),true,yesNo ? DialogResult.Yes : DialogResult.OK);
                if(warning && choice) ((MainWindow.ModernButton)accept).Kind=MainWindow.ButtonKind.DangerFilled;
                var cancel=choice ? ActionButton("取消",false,yesNo ? DialogResult.No : DialogResult.Cancel) : accept;
                var body=Reading(text);
                using(var font=new Font("Microsoft YaHei UI",10F))
                using(var g=Graphics.FromHwnd(IntPtr.Zero))
                {
                    int lines=TextRenderer.MeasureText(g,body.Text,font,new Size((int)(365*g.DpiX/96),Int32.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl).Height;
                    int h=Math.Max(195,Math.Min(470,170+(int)Math.Ceiling(lines*96/g.DpiY)));
                    body.TabStop=h==470;
                    Frame(form,title,478,h,body,choice ? new[]{accept,cancel} : new[]{accept});
                }
                if(owner==null) { form.StartPosition=FormStartPosition.CenterScreen; form.ShowInTaskbar=true; }
                form.FormBorderStyle=FormBorderStyle.FixedDialog;
                form.CancelButton=cancel;
                form.AcceptButton=defaultButton==MessageBoxDefaultButton.Button2 || (choice && warning) ? cancel : accept;
                form.ActiveControl=(Control)form.AcceptButton;
                form.Shown+=delegate { ((Control)form.AcceptButton).Focus(); };
                var result=form.ShowDialog(owner);
                return result==DialogResult.Cancel ? cancel.DialogResult : result;
            }
        }

        internal static DialogResult Document(IWin32Window owner,string heading,string text,bool save)
        {
            using(var form=new Form())
            {
                var close=ActionButton(save ? "取消" : "关闭",!save,DialogResult.Cancel);
                var actions=save ? new[]{ActionButton("保存诊断文件",true,DialogResult.OK),close} : new[]{close};
                var body=Reading(text);
                body.TabStop=true;
                Frame(form,heading,save ? 620 : 720,save ? 480 : 580,body,actions);
                form.CancelButton=close;
                form.Shown+=delegate { body.Select(0,0); };
                return form.ShowDialog(owner);
            }
        }
    }


    internal sealed class MainWindow : Form
    {
        private static readonly Color FormBgColor = Color.FromArgb(247, 248, 255);
        private static readonly Color CardBgColor = Color.White;

        private readonly TextBox account = new TextBox();
        private readonly TextBox password = new TextBox();
        private readonly AdaptiveDeviceCombo channel = new AdaptiveDeviceCombo();
        private readonly CheckBox remember = new PreferenceSwitch();
        private readonly ModernButton connect = new ModernButton();
        private readonly ModernButton stop = new ModernButton();
        private readonly ModernButton save = new ModernButton();
        private readonly ModernButton reveal = new ModernButton();
        private readonly ModernButton prepare = new ModernButton();
        private readonly ModernButton restore = new ModernButton();
        private readonly ModernButton hotspot = new ModernButton();
        private readonly Label status = new Label();
        private readonly Timer timer = new Timer();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
        private ToolStripItem trayStop, trayRecover;
        private readonly CredentialStore credentials;
        private readonly System.Threading.SemaphoreSlim credentialQueue = new System.Threading.SemaphoreSlim(1, 1);
        private int autoSaveGeneration, credentialChanges, loadedAtChange;
        private bool loadingCredentials;
        private async Task RunCredentialWriteAsync(Action action)
        {
            await credentialQueue.WaitAsync();
            try { await Task.Run(action); }
            finally { credentialQueue.Release(); }
        }
        private async Task LoadAccountAsync()
        {
            if (credentials == null) return;
            int snapshot = credentialChanges;
            try
            {
                SavedCredential saved = isSelfTest ? credentials.Load() : await Task.Run(() => credentials.Load());
                if (resourcesDisposed || exitRequested || snapshot != credentialChanges || saved == null) return;
                account.Text = saved.Username; password.Text = saved.Password;
                channel.SelectedIndex = saved.Channel - 1; loadedCredential = true;
                remember.Checked = true;
                loadedAtChange = credentialChanges;
            }
            catch (CredentialStoreBusyException) { credentialLoadError = "保存的账号正在被另一个操作使用，请稍后重新打开程序。"; }
            catch { credentialLoadError = "读取已保存的账号失败，原记录未改动。请确认 Windows 用户。"; }
        }
        private readonly ConnectionState state = new ConnectionState();
        private readonly bool isSelfTest;
#if CHEZHI_LICENSED
#if CHEZHI_LICENSE_UI_TEST
        private readonly DesktopLicenseGate licenseGate;
#else
        private readonly DesktopLicenseGate licenseGate = new DesktopLicenseGate();
#endif
        private bool licenseManagementPending, authorizationLocked;
        private Action refreshLicensePage;
        private ToolStripItem trayLicenseReplace, trayLicenseForget, trayLicenseActivate;
#endif
        private Icon appIcon;
        private bool resourcesDisposed;
        // 核心结构化事件归档（EPHEMERAL_EVENT v1，协议见 docs/EphemeralExperimental.md）：
        // 环形上限 200 条，供诊断导出；畸形/超长行截断后原样保留，永不影响 UI 流程。
        private readonly List<string> coreEvents = new List<string>();
        private string credentialLoadError;
        private bool loadedCredential;
        private Process running;
        private bool stopping, closingAfterStop, serviceBusy, exitRequested;
#if CHEZHI_UPDATE_PREVIEW
        private readonly UpdatePolicyLease releasePolicy = new UpdatePolicyLease();
        private int updateQueryGeneration;
#endif
        // —— 有界自动恢复（A06，不变量：用户主动停止/退出后绝不自动重启）——
        private bool userStopped;      // 用户主动停止或退出：取消一切待执行重试
        private bool runSawProgress;   // 本轮核心是否到达过"等待网络/认证成功/已联网"（未到达即失败=疑似凭据问题，不自动重试）
        private bool runtimeFailureSeen;
        private bool authFailureSeen;  // 本轮收到过 AUTH_FAILED（受控失败，退出不算崩溃，也不自动重试）
        private int autoRetryCount;   // 自动重试计数（每次用户发起的连接最多 2 次：10s、40s 指数退避）
        private readonly Timer retryTimer = new Timer();
        private sealed class AuthTask
        {
            internal readonly string Username, Password;
            internal readonly int Channel;
            internal readonly bool Remember;
            internal AuthTask(string username, string password, int channel, bool remember)
            { Username = username; Password = password; Channel = channel; Remember = remember; }
        }
        private AuthTask activeTask;
        private bool connectCheckPending, retryEligible, rememberRevoked;
        private Func<HandoffObservation> observeHandoff = ObserveHandoff;
        private bool offlineLifecycleProbe;
        private bool powerSuspended;
        private int networkEvidenceEpoch, networkChangeQueued;
        private bool addressEventsSubscribed, availabilityEventsSubscribed;
        private const long NetworkEvidenceTtlMs = 45000;
        private bool offlineProbeReady, offlineProbeStopAccepted, lastCoreReadersDrained;
        private long lastNetworkEvidence;
        private readonly Stopwatch evidenceClock = Stopwatch.StartNew();
        private int taskGeneration;
        private Process completedProcess;
        private Stopwatch grace;
        private readonly ToolTip tips = new ToolTip();
        private readonly Timer animTimer = new Timer();
        private readonly Timer evidenceTimer = new Timer();
        private readonly Timer metricsTimer = new Timer();
        private readonly Label downloadRate = CreateMetricLabel("下行");
        private readonly Label uploadRate = CreateMetricLabel("上行");
        private readonly Label gatewayLatency = CreateMetricLabel("网关延迟");
        private LinkSample previousLinkSample;
        private bool samplingLink;
        private int metricsGeneration;
        private long lastGatewayProbe;
        private readonly StatusDot dot = new StatusDot();
        private readonly StatusPill statusPill = new StatusPill();
        private readonly StatusCard statusCard = new StatusCard();
        private readonly TableLayoutPanel statusRow = new TableLayoutPanel();
        private Action reflowLayout;
        private bool layoutBusy, layoutRefreshQueued;
        private Panel scrollRoot;
        private TableLayoutPanel mainLayout;

        // 状态指示配色: 灰=空闲/提示, 蓝=进行中, 绿=成功, 橙=需注意, 红=失败
        private static readonly Color ToneInfo = Color.FromArgb(100, 116, 139);
        private static readonly Color ToneBusy = Color.FromArgb(30, 96, 213);
        private static readonly Color ToneOk = Color.FromArgb(22, 163, 74);
        private static readonly Color ToneWarn = Color.FromArgb(217, 119, 6);
        private static readonly Color ToneFail = Color.FromArgb(220, 38, 38);

        private readonly bool skipStartupAutoConnect;

        internal MainWindow(string credentialDirectory = null, bool selfTest = false, bool skipStartupAutoConnect = false
#if CHEZHI_LICENSED && CHEZHI_LICENSE_UI_TEST
            , Guid? licenseFixture = null
#endif
            )
        {
#if CHEZHI_LICENSED && CHEZHI_LICENSE_UI_TEST
            if (!selfTest || !licenseFixture.HasValue || licenseFixture.Value == Guid.Empty)
                throw new InvalidOperationException("Online UI fixture requires isolated self-test identity.");
            licenseGate = new DesktopLicenseGate(licenseFixture.Value);
#endif
            isSelfTest = selfTest;
            this.skipStartupAutoConnect = skipStartupAutoConnect;
            ReadPreferences();
#if CHEZHI_LICENSED
            authorizationLocked = !selfTest;
            // Keep the recovery shell visible during saved-card verification.
#endif
            Text = "澈知科技 - 校园网连接";
            try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            ShowIcon = false;
            StartPosition = FormStartPosition.CenterScreen;
            // All initial dimensions are authored at 96 DPI. Reflow also measures
            // actual font/control metrics, including Windows accessibility text scaling.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle=FormBorderStyle.Sizable;
            ControlBox=MinimizeBox=MaximizeBox=true;
            ClientSize = new Size(1050, 714);
            MinimumSize = new Size(500, 430);
            BackColor = FormBgColor;
            Font = new Font("Microsoft YaHei UI", 9F);
            DoubleBuffered = true;

            var root = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(20, 16, 20, 14), BackColor = FormBgColor };
            scrollRoot = root;
            var layout = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, RowCount = 11, Margin = Padding.Empty, Padding = Padding.Empty, BackColor = FormBgColor, Height = 642 };
            mainLayout = layout;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52)); // Header
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 10)); // Spacer
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 246)); // Auth Card
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 10)); // Spacer
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 88)); // Tool Card
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 10)); // Spacer
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46)); // Status Card
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 10)); // Spacer
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 50)); // Network metrics
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 10)); // Spacer
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24)); // Footer

            // Header: three independent columns. Real labels replace fixed-pixel
            // text drawing, so the title and subtitle cannot overlap.
            var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = FormBgColor };
            header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 126));
            var heading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, BackColor = FormBgColor };
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            heading.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            heading.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            var headingTitle = new Label { Text = "澈知科技", Font = new Font("Microsoft YaHei UI", 14.5F, FontStyle.Bold), ForeColor = Color.FromArgb(17, 24, 39), Dock = DockStyle.Fill, Margin = Padding.Empty, TextAlign = ContentAlignment.BottomLeft };
            var headingSub = new Label { Text = "校园网认证 · 移动热点共享", Font = new Font("Microsoft YaHei UI", 8.5F), ForeColor = Color.FromArgb(100, 116, 139), Dock = DockStyle.Fill, Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleLeft };
            heading.Controls.Add(headingTitle, 0, 0); heading.Controls.Add(headingSub, 0, 1);
            statusPill.Anchor = AnchorStyles.None;
            statusPill.Margin = Padding.Empty;
            statusPill.Font = new Font("Microsoft YaHei UI", 8.5F, FontStyle.Bold);
            header.Controls.Add(heading, 0, 0); header.Controls.Add(statusPill, 1, 0);
            layout.Controls.Add(header, 0, 0);

            // Auth Card
            var authCard = new ModernCard { Dock = DockStyle.Fill, BackColor = CardBgColor, Padding=new Padding(8) };
            var authLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(16, 12, 16, 12), BackColor = CardBgColor, Margin = Padding.Empty };
            authLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            authLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22)); // Card Title
            authLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36)); // Account
            authLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36)); // Password
            authLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36)); // Device
            authLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24)); // Remember
            authLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46)); // Actions

            var authHeader = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = CardBgColor };
            authHeader.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            authHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            authHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
            var authTitle = new Label { Text = "登录信息", Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold), ForeColor = Color.FromArgb(30, 41, 59), TextAlign = ContentAlignment.MiddleLeft, BackColor = CardBgColor };
            var authSubtitle = new Label { Text = "Windows 加密保护", Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei UI", 8F), ForeColor = Color.FromArgb(148, 163, 184), TextAlign = ContentAlignment.MiddleRight, BackColor = CardBgColor };
            authTitle.Margin = Padding.Empty; authSubtitle.Margin = new Padding(8, 0, 0, 0); authSubtitle.AutoSize = false;
            authHeader.Controls.Add(authTitle, 0, 0); authHeader.Controls.Add(authSubtitle, 1, 0);
            authLayout.Controls.Add(authHeader, 0, 0);

            // Account field
            account.BorderStyle = BorderStyle.None; account.Font = new Font("Microsoft YaHei UI", 10F); account.Dock = DockStyle.Fill; account.BackColor = CardBgColor;
            var accountBox = new InputContainer(account) { Dock = DockStyle.Fill, Height = 32, Margin = new Padding(0, 2, 0, 2), Padding = new Padding(10, 3, 10, 3), BackColor = CardBgColor };
            AddField(authLayout, "账号", accountBox, 1);

            // Password field
            password.UseSystemPasswordChar = true; password.BorderStyle = BorderStyle.None; password.Font = new Font("Microsoft YaHei UI", 10F); password.Anchor = AnchorStyles.Left | AnchorStyles.Right; password.Margin = new Padding(0, 0, 4, 0); password.BackColor = CardBgColor;
            reveal.Text = "显示"; reveal.Kind = ButtonKind.Inline; reveal.CornerRadius = 8; reveal.Font = new Font("Microsoft YaHei UI", 8.5F); reveal.Dock = DockStyle.Fill; reveal.Margin = new Padding(2, 1, 0, 1);
            var passInner = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = CardBgColor };
            passInner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            passInner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            passInner.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
            passInner.Controls.Add(password, 0, 0); passInner.Controls.Add(reveal, 1, 0);
            var passwordBox = new InputContainer(passInner) { Dock = DockStyle.Fill, Height = 32, Margin = new Padding(0, 2, 0, 2), Padding = new Padding(10, 3, 8, 3), BackColor = CardBgColor };
            AddField(authLayout, "密码", passwordBox, 2);

            // Channel field
            // Keep native selection, keyboard and accessibility semantics. The fixed
            // owner-drawn items have a measured height instead of OS default metrics.
            channel.Font = account.Font;
            channel.Items.AddRange(new object[] { "Windows", "Linux", "Android", "iOS", "macOS" }); channel.SelectedIndex = 0;
            var channelBox = new InputContainer(channel) { Dock = DockStyle.Fill, Height = 32, Margin = new Padding(0, 2, 0, 2), Padding = new Padding(10, 4, 10, 4), BackColor = CardBgColor };
            AddField(authLayout, "设备类型", channelBox, 3);

            // 记住账号密码：仅用户明确勾选后才持久化（连接成功后写入）；默认不勾选。
            // 勾选状态与本地已有记录保持一致；取消勾选不会删除已有记录（用托盘菜单清除）。
            remember.Text = "记住账号和密码（仅当前 Windows 用户可读）";
            remember.AutoSize = false; remember.Dock = DockStyle.Fill; remember.Margin = Padding.Empty;
            remember.ForeColor = Color.FromArgb(71, 85, 105); remember.BackColor = CardBgColor;
            remember.TextAlign = ContentAlignment.MiddleLeft; remember.Cursor = Cursors.Hand;
            tips.SetToolTip(remember, "使用 DPAPI 加密。不勾选时凭据只在内存中使用，连接成功也不会写入磁盘。");
            authLayout.Controls.Add(remember, 0, 4);

            // Connection action buttons row
            var actionGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 6, 0, 0), BackColor = CardBgColor };
            actionGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            actionGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
            actionGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
            actionGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
            ConfigureButton(connect, "立即连接", ButtonKind.Primary);
            connect.CornerRadius = 6; connect.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold); connect.Dock = DockStyle.Fill; connect.Margin = new Padding(0, 0, 8, 0);
            ConfigureButton(stop, "停止认证", ButtonKind.Danger);
            stop.CornerRadius = 6; stop.Dock = DockStyle.Fill; stop.Margin = new Padding(0, 0, 8, 0); stop.Enabled = false;
            ConfigureButton(save, "保存账号", ButtonKind.Normal);
            save.CornerRadius = 6; save.Dock = DockStyle.Fill; save.Margin = Padding.Empty;
            actionGrid.Controls.Add(connect, 0, 0); actionGrid.Controls.Add(stop, 1, 0); actionGrid.Controls.Add(save, 2, 0);
            authLayout.Controls.Add(actionGrid, 0, 5);
            authCard.Controls.Add(authLayout);
            layout.Controls.Add(authCard, 0, 2);

            // Tool Card
            var toolCard = new ModernCard { Dock = DockStyle.Fill, BackColor = CardBgColor, Padding=new Padding(8) };
            var toolLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(16, 10, 16, 10), BackColor = CardBgColor, Margin = Padding.Empty };
            toolLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            toolLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 20)); // Title
            toolLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38)); // Buttons

            var toolHeader = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = CardBgColor };
            toolHeader.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            toolHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            toolHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 156));
            var toolTitle = new Label { Text = "快捷操作", Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold), ForeColor = Color.FromArgb(30, 41, 59), TextAlign = ContentAlignment.MiddleLeft, BackColor = CardBgColor };
            var toolSubtitle = new Label { Text = "服务切换 · 网络共享", Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei UI", 8F), ForeColor = Color.FromArgb(148, 163, 184), TextAlign = ContentAlignment.MiddleRight, BackColor = CardBgColor };
            toolTitle.Margin = Padding.Empty; toolSubtitle.Margin = new Padding(8, 0, 0, 0); toolSubtitle.AutoSize = false;
            toolHeader.Controls.Add(toolTitle, 0, 0); toolHeader.Controls.Add(toolSubtitle, 1, 0);
            toolLayout.Controls.Add(toolHeader, 0, 0);

            var toolGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 4, 0, 0), BackColor = CardBgColor };
            toolGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            toolGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            toolGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            toolGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34f));
            ConfigureButton(prepare, "准备连接", ButtonKind.Normal); prepare.CornerRadius = 6; prepare.Dock = DockStyle.Fill; prepare.Margin = new Padding(0, 0, 8, 0);
            ConfigureButton(restore, "恢复天翼", ButtonKind.Normal); restore.CornerRadius = 6; restore.Dock = DockStyle.Fill; restore.Margin = new Padding(0, 0, 8, 0);
            ConfigureButton(hotspot, "热点设置", ButtonKind.Normal); hotspot.CornerRadius = 6; hotspot.Dock = DockStyle.Fill; hotspot.Margin = Padding.Empty;
            toolGrid.Controls.Add(prepare, 0, 0); toolGrid.Controls.Add(restore, 1, 0); toolGrid.Controls.Add(hotspot, 2, 0);
            toolLayout.Controls.Add(toolGrid, 0, 1);
            toolCard.Controls.Add(toolLayout);
            layout.Controls.Add(toolCard, 0, 4);

            // Status Card
            statusCard.Dock = DockStyle.Fill;
            status.Text = "输入校园网账号和密码，点击“立即连接”即可。";
            status.Dock = DockStyle.Fill; status.ForeColor = Color.FromArgb(51, 65, 85); status.AutoEllipsis = false; status.Margin = Padding.Empty; status.TextAlign = ContentAlignment.MiddleLeft; status.Font = new Font("Microsoft YaHei UI", 9F);
            statusRow.Dock = DockStyle.Fill; statusRow.ColumnCount = 2; statusRow.RowCount = 1; statusRow.Margin = Padding.Empty; statusRow.Padding = new Padding(10, 0, 10, 0);
            statusRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 28));
            statusRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            dot.Size = new Size(18, 18); dot.Margin = Padding.Empty; dot.Anchor = AnchorStyles.None;
            statusRow.Controls.Add(dot, 0, 0); statusRow.Controls.Add(status, 1, 0);
            statusCard.Controls.Add(statusRow);
            statusCard.SetTone(ToneInfo);
            layout.Controls.Add(statusCard, 0, 6);

            var metricRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
                Margin = Padding.Empty, BackColor = CardBgColor };
            foreach (Label metric in new[] { downloadRate, uploadRate, gatewayLatency })
            {
                metricRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3F));
                metricRow.Controls.Add(metric, metricRow.ColumnStyles.Count - 1, 0);
            }
            metricRow.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var dashboard = new TableLayoutPanel { Dock=DockStyle.Fill, RowCount=3, ColumnCount=1, Margin=Padding.Empty, BackColor=CardBgColor };
            dashboard.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
            dashboard.RowStyles.Add(new RowStyle(SizeType.Absolute,48));
            dashboard.RowStyles.Add(new RowStyle(SizeType.Absolute,42));
            dashboard.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            downloadRate.ForeColor = ToneBusy; uploadRate.ForeColor = Color.FromArgb(135,75,240);
            totals.Text = "在线 —    ·    今日下载 —   上传 —    ·    热点待检查";
            dashboard.Controls.Add(metricRow,0,0); dashboard.Controls.Add(graph,0,1); dashboard.Controls.Add(totals,0,2);
            layout.Controls.Add(dashboard, 0, 8);
            tips.SetToolTip(graph,"最近 60 秒 · 蓝色为下行，紫色为上行。切换网卡后重置。");
            tips.SetToolTip(totals,"按默认网卡估算，包含其他应用流量。点击查看本次连接统计和网络诊断。");
            tips.SetToolTip(downloadRate, "当前默认网卡每秒接收的数据量");
            tips.SetToolTip(uploadRate, "当前默认网卡每秒发送的数据量");
            tips.SetToolTip(gatewayLatency, "到当前 IPv4 默认网关的往返时间。网关不回应时显示“—”。");

            // Footer
            var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty, Padding = new Padding(4, 0, 4, 0), BackColor = FormBgColor };
            footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 85));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 85));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 85));
            var about = new LinkLabel { Text = "说明与许可", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, LinkColor = Color.FromArgb(37, 99, 235), ActiveLinkColor = Color.FromArgb(29, 78, 216), LinkBehavior = LinkBehavior.HoverUnderline, BackColor = FormBgColor };
            var exit = new LinkLabel { Text = "退出程序", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, LinkColor = Color.FromArgb(100, 116, 139), ActiveLinkColor = Color.FromArgb(220, 38, 38), LinkBehavior = LinkBehavior.HoverUnderline, BackColor = FormBgColor };
            var settings = new LinkLabel { Text="设置",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,LinkColor=about.LinkColor, LinkBehavior=about.LinkBehavior };
            var diagnose = new LinkLabel { Text="网络诊断",Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter,LinkColor=about.LinkColor, LinkBehavior=about.LinkBehavior };
            settings.LinkClicked += delegate { ShowPreferences(); };
            diagnose.LinkClicked += delegate { ShowNetworkPanel(); };
            totals.Cursor=Cursors.Hand;
            totals.Click += delegate { ShowNetworkPanel(); };
            footer.Controls.Add(about, 0, 0); footer.Controls.Add(diagnose,1,0);
            footer.Controls.Add(settings,2,0); footer.Controls.Add(exit, 3, 0);
            layout.Controls.Add(footer, 0, 10);

            // Keep the complete operation view and its scroll targets unchanged.
            var accountHelp=SupportArea();
            var hotspotHelp=SupportArea();
            var security=new PageGroup(accountHelp,"");
            var storeAccount=PageButton("保存账号",SaveAccountClicked,true);
            save.EnabledChanged+=delegate { storeAccount.Enabled=save.Enabled; };
            security.Add("保存登录信息","使用当前 Windows 用户加密保存。仅本次使用可跳过。",storeAccount);
            security.Add("清除本机记录","取消勾选不会清除记录。清除后不影响当前连接。",
                PageButton("清除记录",ForgetCredentials));
            var sharing=new PageGroup(hotspotHelp,"",true);
            hotspotReading=sharing.Add("Windows 移动热点",hotspotSummary);
            var recovery=new PageGroup(hotspotHelp,"");
            recovery.Add("开启热点前","电脑联网后再开启共享，请遵守校园网使用规则。");
            recovery.Add("切回天翼","先关闭移动热点并停止认证，再选择上方的“恢复天翼”。");
            recoverEntry=PageButton("核对操作",delegate {
                RefreshOperationPermissions();
                if(trayRecover!=null && trayRecover.Enabled) trayRecover.PerformClick();
            });
            recovery.Add("核对服务状态","若服务切换被意外打断，请先核对上次操作。",recoverEntry);
            root.Controls.Add(accountHelp);
            root.Controls.Add(hotspotHelp);
            root.Controls.Add(layout);
            Controls.Add(root);
            // Measure the real text and native inputs after the handle exists. Row
            // heights include margins/padding, instead of assuming a fixed font.
            reflowLayout = delegate {
                if (layoutBusy || IsDisposed || !IsHandleCreated) return;
                layoutBusy = true;
                root.SuspendLayout(); layout.SuspendLayout(); authLayout.SuspendLayout(); toolLayout.SuspendLayout();
                try
                {
                    using (Graphics g = CreateGraphics())
                    {
                        Func<int, int> px = value => Math.Max(1, (int)Math.Ceiling(value * g.DpiY / 96F));
                        int available = Math.Max(1, root.ClientSize.Width - root.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
                        int innerWidth = Math.Max(px(120), available - authCard.Padding.Horizontal - authLayout.Padding.Horizontal - px(6));
                        int labelWidth = px(88);
                        foreach (Control row in authLayout.Controls)
                        {
                            var rowTable = row as TableLayoutPanel;
                            if (rowTable == null || !(rowTable.GetControlFromPosition(0, 0) is Label) ||
                                !(rowTable.GetControlFromPosition(1, 0) is InputContainer)) continue;
                            Label fieldLabel = (Label)rowTable.GetControlFromPosition(0, 0);
                            labelWidth = Math.Max(labelWidth, MeasureLine(g, fieldLabel.Text, fieldLabel.Font).Width + px(12));
                        }
                        foreach (Control row in authLayout.Controls)
                        {
                            var rowTable = row as TableLayoutPanel;
                            if (rowTable != null && rowTable.GetControlFromPosition(1, 0) is InputContainer)
                                rowTable.ColumnStyles[0].Width = labelWidth;
                        }

                        int pillWidth = Math.Max(px(116), Math.Max(MeasureLine(g, "已联网", statusPill.Font).Width, MeasureLine(g, "等待天翼退出", statusPill.Font).Width) + px(36));
                        header.ColumnStyles[1].Width = pillWidth + px(8);
                        statusPill.Size = new Size(pillWidth, Math.Max(px(30), MeasureLine(g, "已联网", statusPill.Font).Height + px(8)));
                        int headingWidth = Math.Max(px(80), available - pillWidth - px(8));
                        int titleHeight = MeasureWrapped(g, headingTitle.Text, headingTitle.Font, headingWidth) + px(5);
                        int subHeight = MeasureWrapped(g, headingSub.Text, headingSub.Font, headingWidth) + px(5);
                        heading.RowStyles[0].Height = titleHeight; heading.RowStyles[1].Height = subHeight;
                        layout.RowStyles[0].Height = Math.Max(px(62), Math.Max(titleHeight + subHeight + px(4), statusPill.Height + px(8)));

                        int authSubtitleWidth = Math.Min(innerWidth / 2, MeasureLine(g, authSubtitle.Text, authSubtitle.Font).Width + px(12));
                        authHeader.ColumnStyles[1].Width = authSubtitleWidth;
                        int authTitleHeight = Math.Max(MeasureWrapped(g, authTitle.Text, authTitle.Font, Math.Max(px(60), innerWidth - authSubtitleWidth)),
                            MeasureWrapped(g, authSubtitle.Text, authSubtitle.Font, Math.Max(px(60), authSubtitleWidth - authSubtitle.Margin.Horizontal))) + px(12);
                        channel.ApplyItemMetrics(g);
                        int fieldHeight = Math.Max(px(44), Math.Max(account.PreferredHeight + accountBox.Padding.Vertical,
                            Math.Max(password.PreferredHeight + passwordBox.Padding.Vertical + px(8),
                            Math.Max(channel.PreferredHeight, channel.Height) + channelBox.Padding.Vertical)) + px(10));
                        passInner.ColumnStyles[1].Width = Math.Max(px(62), MeasureLine(g, "隐藏", reveal.Font).Width + px(20));
                        int rememberHeight = Math.Max(px(32), MeasureWrapped(g, remember.Text, remember.Font, Math.Max(px(60), innerWidth - px(62))) + px(12));
                        int actionButtonHeight = Math.Max(px(48), Math.Max(MeasureLine(g, "立即连接", connect.Font).Height,
                            Math.Max(MeasureLine(g, "正在停止…", stop.Font).Height, MeasureLine(g, "保存账号", save.Font).Height)) + px(20));
                        int actionHeight = ReflowButtonGroup(actionGrid, new[] { connect, stop, save },
                            new[] { "立即连接", "正在停止…", "保存账号" }, new[] { 44F, 28F, 28F },
                            g, innerWidth, actionButtonHeight, px(12)) + actionGrid.Margin.Vertical;
                        authLayout.RowStyles[0].Height = authTitleHeight;
                        for (int i = 1; i <= 3; i++) authLayout.RowStyles[i].Height = fieldHeight;
                        authLayout.RowStyles[4].Height = rememberHeight;
                        actionGrid.Visible=workspace==Workspace.All;
                        if(workspace!=Workspace.All) actionHeight=0;
                        authLayout.RowStyles[5].Height = actionHeight;
                        layout.RowStyles[2].Height = authTitleHeight + fieldHeight * 3 + rememberHeight + actionHeight + authLayout.Padding.Vertical + authCard.Padding.Vertical + authCard.Margin.Vertical + px(4);

                        int toolInnerWidth = Math.Max(px(120), available - toolCard.Padding.Horizontal - toolLayout.Padding.Horizontal - toolCard.Margin.Horizontal);
                        int toolSubtitleWidth = Math.Min(toolInnerWidth / 2, MeasureLine(g, toolSubtitle.Text, toolSubtitle.Font).Width + px(12));
                        toolHeader.ColumnStyles[1].Width = toolSubtitleWidth;
                        int toolTitleHeight = Math.Max(MeasureWrapped(g, toolTitle.Text, toolTitle.Font, Math.Max(px(60), toolInnerWidth - toolSubtitleWidth)),
                            MeasureWrapped(g, toolSubtitle.Text, toolSubtitle.Font, Math.Max(px(60), toolSubtitleWidth - toolSubtitle.Margin.Horizontal))) + px(12);
                        int toolButtonHeight = ReflowButtonGroup(toolGrid, new[] { prepare, restore, hotspot },
                            new[] { "准备连接", "恢复天翼", "热点设置" }, new[] { 33.33F, 33.33F, 33.34F },
                            g, toolInnerWidth, Math.Max(px(42), Math.Max(MeasureLine(g, "准备连接", prepare.Font).Height,
                                Math.Max(MeasureLine(g, "恢复天翼", restore.Font).Height, MeasureLine(g, "热点设置", hotspot.Font).Height)) + px(16)),
                            px(12)) + toolGrid.Margin.Vertical;
                        toolLayout.RowStyles[0].Height = toolTitleHeight;
                        toolLayout.RowStyles[1].Height = toolButtonHeight;
                        layout.RowStyles[4].Height = toolTitleHeight + toolButtonHeight + toolLayout.Padding.Vertical + toolCard.Padding.Vertical + toolCard.Margin.Vertical + px(4);
                        statusRow.ColumnStyles[0].Width = px(28);
                        dot.Size = new Size(px(18), px(18));
                        layout.RowStyles[6].Height = Math.Max(px(52), MeasureWrapped(g, status.Text, status.Font,
                            Math.Max(px(80), available - statusRow.Padding.Horizontal - px(36))) + px(18) + statusCard.Margin.Vertical);
                        footer.ColumnStyles[1].Width = MeasureLine(g, diagnose.Text, diagnose.Font).Width + px(12);
                        footer.ColumnStyles[2].Width = MeasureLine(g, settings.Text, settings.Font).Width + px(12);
                        footer.ColumnStyles[3].Width = MeasureLine(g, exit.Text, exit.Font).Width + px(12);
                        dashboard.RowStyles[0].Height = Math.Max(px(48), 2 * MeasureLine(g, "网关延迟", gatewayLatency.Font).Height + px(10));
                        graph.Visible = chartEnabled;
                        dashboard.RowStyles[1].Height = chartEnabled ? px(42) : 0;
                        layout.RowStyles[8].Height = dashboard.RowStyles[0].Height + dashboard.RowStyles[1].Height +
                            MeasureWrapped(g, "在线 100:59:59    ·    今日下载 999.9 GB   上传 999.9 GB    ·    热点状态未知",totals.Font,available) + px(14);
                        layout.RowStyles[10].Height = Math.Max(px(30), Math.Max(
                            MeasureWrapped(g, about.Text, about.Font, Math.Max(1, available - footer.Padding.Horizontal -
                                (int)(footer.ColumnStyles[1].Width+footer.ColumnStyles[2].Width+footer.ColumnStyles[3].Width) - about.Margin.Horizontal)),
                            MeasureWrapped(g, exit.Text, exit.Font, Math.Max(1, (int)footer.ColumnStyles[3].Width - exit.Margin.Horizontal))) + px(12));
                        for (int i = 1; i < 10; i += 2) layout.RowStyles[i].Height = px(12);
                        if(workspace!=Workspace.Home)
                        {
                            bool all=workspace==Workspace.All;
                            bool showAccount=all || workspace==Workspace.Account;
                            bool showTools=all || workspace==Workspace.Hotspot;
                            headingTitle.Text=all ? "全部操作" : showAccount ? "校园网账号" : "移动热点";
                            headingSub.Text=all ? "校园网认证 · 移动热点共享" : showAccount ? "连接前填写账号和密码" : "Windows 网络共享";
                            authCard.Visible=showAccount; toolCard.Visible=showTools;
                            dashboard.Visible=all; footer.Visible=all;
                            accountHelp.Visible=workspace==Workspace.Account;
                            hotspotHelp.Visible=workspace==Workspace.Hotspot;
                            if(!showAccount) layout.RowStyles[1].Height=layout.RowStyles[2].Height=0;
                            if(!showTools) layout.RowStyles[3].Height=layout.RowStyles[4].Height=0;
                            if(!all) for(int i=7;i<=10;i++) layout.RowStyles[i].Height=0;
                        }
                        int total = 0;
                        foreach (RowStyle style in layout.RowStyles) total += (int)Math.Ceiling(style.Height);
                        layout.Height = total;
                        root.AutoScrollMinSize = new Size(0, total + root.Padding.Vertical);
                    }
                }
                finally
                {
                    toolLayout.ResumeLayout(true); authLayout.ResumeLayout(true); layout.ResumeLayout(true); root.ResumeLayout(true); layoutBusy = false;
                }
            };
            root.SizeChanged += delegate { if(!restoringWindow) RefreshAdaptiveLayout(); };
            status.TextChanged += delegate { RefreshAdaptiveLayout(); };
            foreach (Control control in Descendants(layout))
                if (control is Label || control is Button || control is CheckBox || control is TextBox ||
                    control is ComboBox || control is StatusPill)
                    control.FontChanged += delegate { QueueAdaptiveLayout(); };
            connect.TextChanged += delegate { QueueAdaptiveLayout(); };
            stop.TextChanged += delegate { QueueAdaptiveLayout(); };
            AcceptButton = connect;

            try
            {
                credentials = new CredentialStore(credentialDirectory ?? CredentialStore.DefaultDirectory());
            }
            catch { credentialLoadError = "无法访问账号存储目录。"; }
            if (isSelfTest) LoadAccountAsync().GetAwaiter().GetResult();
            else loadingCredentials = true;
            account.TextChanged += delegate { credentialChanges++; };
            password.TextChanged += delegate { credentialChanges++; };
            channel.SelectedIndexChanged += delegate { credentialChanges++; };

            tray.Icon = appIcon != null ? appIcon : SystemIcons.Application; // 复用同一个 Icon, 关闭时统一释放
            tray.Text = "澈知科技 - 校园网";
            trayMenu.Items.Add("打开主窗口", null, delegate { ShowFromTray(); });
            trayStop = trayMenu.Items.Add("停止认证", null, delegate { ShowFromTray(); StopClicked(stop, EventArgs.Empty); });
            trayMenu.Items.Add("清除已保存账号", null, delegate { ShowFromTray(); ForgetCredentials(); });
#if CHEZHI_LICENSED
            trayMenu.Items.Add("查看授权状态", null, delegate {
                ShowFromTray();
                DialogUI.Show(this, licenseGate.Message, "软件授权", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
            var offlineLicense = new ToolStripMenuItem("离线授权");
            offlineLicense.DropDownItems.Add("导出离线申请", null, async delegate { ShowFromTray(); await ManageOfflineLicenseAsync(0); });
            offlineLicense.DropDownItems.Add("导入离线授权", null, async delegate { ShowFromTray(); await ManageOfflineLicenseAsync(1); });
            offlineLicense.DropDownItems.Add("检查已保存的离线授权", null, async delegate { ShowFromTray(); await ManageOfflineLicenseAsync(2); });
            offlineLicense.DropDownItems.Add("核对离线授权与卡密", null, async delegate { ShowFromTray(); await ManageOfflineLicenseAsync(3); });
            trayMenu.Items.Add(offlineLicense);
            trayLicenseActivate = trayMenu.Items.Add("激活软件", null, async delegate {
                await RunAuthorizationEntryAsync(true);
            });
            trayLicenseReplace = trayMenu.Items.Add("更换授权卡密", null, async delegate {
                ShowFromTray(); await ManageLicenseAsync(false);
            });
            trayLicenseForget = trayMenu.Items.Add("清除已保存授权卡密", null, async delegate {
                ShowFromTray(); await ManageLicenseAsync(true);
            });
#endif
            trayMenu.Items.Add("导出诊断信息", null, delegate { ShowFromTray(); ExportDiagnostics(); });
            trayRecover = trayMenu.Items.Add("核对遗留服务事务", null, async delegate { ShowFromTray(); await RecoverInterruptedJournalAsync(); });
            trayMenu.Opening += delegate { RefreshOperationPermissions(); };
            trayMenu.Items.Add(new ToolStripSeparator());
#if CHEZHI_UPDATE_PREVIEW
#if CHEZHI_PUBLIC_FIRST_INSTALL
            if (!isSelfTest)
            {
                var toggle = new ToolStripMenuItem("自动检查更新") {
                    Checked = PublicUpdatesEnabled, Enabled = UpdateBuildInfo.PublicUpdatesConfigured,
                    ToolTipText = "发现新版本时通知，下载与安装需确认。"
                };
                toggle.Click += delegate
                {
                    bool enabled = !PublicUpdatesEnabled;
                    if (SetPublicUpdatesEnabled(enabled) && enabled) CheckStartupUpdate();
                    toggle.Checked = PublicUpdatesEnabled;
                };
                trayMenu.Items.Add(toggle);
                trayMenu.Opening += delegate { toggle.Checked = PublicUpdatesEnabled; };
                trayMenu.Items.Add("检查更新", null, delegate { ShowPublicUpdatePanel(); });
                tray.BalloonTipClicked += delegate {
                    if (tray.BalloonTipTitle == "澈知科技有新版本") ShowPublicUpdatePanel();
                };
            }
#else
            if (!isSelfTest) trayMenu.Items.Add("检查更新", null, delegate {
#if CHEZHI_DESKTOP_HANDOFF
                using (var updates = new UpdatePanel(null, ObserveReleaseOffer,
                    DesktopInstallHandoff.IsInstalled() ? (Func<UpdatePanel.Offer, Task<bool>>)(offer => PrepareUpdateHandoffAsync(offer)) : null))
                    if (updates.ShowDialog(this) == DialogResult.OK) CloseForUpdate();
#else
                using (var updates = new UpdatePanel(null, ObserveReleaseOffer)) updates.ShowDialog(this);
#endif
            });
#endif
#endif
            trayMenu.Items.Add("退出程序", null, delegate { ShowFromTray(); exitRequested = true; Close(); });
            tray.ContextMenuStrip = trayMenu;
            tray.DoubleClick += delegate { ShowFromTray(); };
#if CHEZHI_LICENSED
            tray.Visible = !authorizationLocked;
#else
            tray.Visible = true;
#endif

            tips.AutoPopDelay = 6000; tips.InitialDelay = 400; tips.ReshowDelay = 150;
            tips.SetToolTip(account, "校园网账号，通常是学号或手机号");
            tips.SetToolTip(password, "校园网密码；保存时用 Windows 账户加密，仅本人可读");
            tips.SetToolTip(reveal, "显示或隐藏密码");
            tips.SetToolTip(channel, "选择正在认证的设备类型，电脑选 Windows 即可");
            tips.SetToolTip(connect, "连接校园网（按回车同样有效）");
            tips.SetToolTip(stop, "让认证程序登出并退出");
            tips.SetToolTip(save, "加密保存账号和密码");
            tips.SetToolTip(prepare, "停用天翼后台服务，切换为本程序认证（需管理员确认）");
            tips.SetToolTip(restore, "重新启用天翼后台服务并打开官方客户端");
            tips.SetToolTip(hotspot, "打开 Windows 移动热点设置");

            animTimer.Interval = 50;
            animTimer.Tick += delegate
            {
                if (dot.IsDisposed) { animTimer.Stop(); return; }
                double phase = (Environment.TickCount % 1400) / 1400.0 * 2.0 * Math.PI;
                dot.SetPulse((float)(0.5 + 0.5 * Math.Sin(phase)));
            };

            connect.Click += ConnectClicked;
            stop.Click += StopClicked;
            retryTimer.Tick += RetryTimerTick;
            remember.CheckedChanged += delegate {
                credentialChanges++;
                if (!remember.Checked)
                {
                    System.Threading.Interlocked.Increment(ref autoSaveGeneration);
                    if (activeTask != null) rememberRevoked = true;
                }
            };
            // 现有核心负责恢复会话，已确认的网络故障重试等到系统唤醒后继续。
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            // 锁屏即自动遮罩密码（A19/6.2：失焦/锁屏后的密码暴露面收敛）
            SystemEvents.SessionSwitch += OnSessionSwitch;
            AcceptButton = connect; // 回车=立即连接（连接中自动失效，因按钮禁用）
            save.Click += delegate { SaveAccountClicked(); };
            reveal.Click += delegate {
                password.UseSystemPasswordChar = !password.UseSystemPasswordChar;
                reveal.Text = password.UseSystemPasswordChar ? "显示" : "隐藏";
            };
            prepare.Click += async delegate { await RunServiceAction(true); };
            restore.Click += async delegate { await RunServiceAction(false); };
            hotspot.Click += delegate {
                try { Process.Start(new ProcessStartInfo { FileName = "ms-settings:network-mobilehotspot", UseShellExecute = true }); }
                catch { SetStatus("打不开热点设置，请手动前往：Windows 设置 → 网络和 Internet → 移动热点。", ToneWarn); }
            };
            about.LinkClicked += delegate { ShowAbout(); };
            exit.LinkClicked += delegate { exitRequested = true; Close(); };
            Shown += async delegate {
                if (!isSelfTest)
                {
                    SetStatus("正在读取本机账号…", ToneInfo);
                    await LoadAccountAsync();
                    if (resourcesDisposed || exitRequested) return;
                    loadingCredentials = false;
                    RefreshOperationPermissions();
                }
                // A11：WMI 检查（冷启动可达数秒）移出 UI 线程，先给即时提示
                if (credentialLoadError != null) SetStatus(credentialLoadError, ToneWarn);
                else if (loadedCredential) SetStatus("已载入保存的账号，正在检查天翼服务状态……", ToneOk);
                else SetStatus("正在检查天翼服务状态……", ToneInfo);
                if (!isSelfTest)
                {
#if CHEZHI_LICENSED
                    await RunAuthorizationEntryAsync(true);
                    if (IsDisposed || Disposing || resourcesDisposed || exitRequested) return;
#endif
                    SubscribeNetworkChanges(); RunStartupChecksAsync();
                }
#if CHEZHI_UPDATE_PREVIEW
                if (!isSelfTest)
                {
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    publicUpdateTimer.Interval = (int)TimeSpan.FromHours(6).TotalMilliseconds;
                    publicUpdateTimer.Tick += delegate { CheckStartupUpdate(); };
                    if (UpdateBuildInfo.PublicUpdatesConfigured) publicUpdateTimer.Start();
#endif
                    CheckStartupUpdate();
                }
#endif
            };
            evidenceTimer.Interval = 5000;
            evidenceTimer.Tick += async delegate {
                if (IsDisposed || Disposing) return;
                // Expiry must not wait behind a slow WMI/SCM observation.
                ExpireNetworkEvidence(evidenceClock.ElapsedMilliseconds);
#if CHEZHI_LICENSED
                if (!isSelfTest) await RecheckLicenseEvidenceAsync();
                if (IsDisposed || Disposing || resourcesDisposed) return;
                if (refreshLicensePage != null) refreshLicensePage();
#endif
                if (pendingServiceChild != null) await PollTimedOutServiceAsync();
                else if (!isSelfTest && !serviceBusy && !connectCheckPending && !retryTimer.Enabled && activeTask == null)
                {
                    if (ForegroundMetrics || evidenceClock.ElapsedMilliseconds-lastIdleSample>=30000)
                    {
                        lastIdleSample=evidenceClock.ElapsedMilliseconds;
                        await RunPreConnectCheckAsync(false,true);
                    }
                }
                if (!isSelfTest && !ForegroundMetrics && !powerSuspended && !samplingLink &&
                    evidenceClock.ElapsedMilliseconds-lastTrafficPoll >= 15000)
                    await ReadBackgroundTraffic();
            };
            evidenceTimer.Start();
            if (!isSelfTest)
            {
                metricsTimer.Interval = 1000;
                metricsTimer.Tick += async delegate { await RefreshLinkMetricsAsync(); };
                VisibleChanged += delegate { SyncSampling(); };
                Resize += delegate {
                    if (ForegroundMetrics != metricsTimer.Enabled) SyncSampling();
                };
            }
            timer.Interval = 1000;
            timer.Tick += delegate {
                if (stopping && running != null && !running.HasExited && grace.Elapsed.TotalSeconds >= 100)
                {
                    timer.Stop(); RefreshOperationPermissions();
                    SetStatus("等待停止已超过 100 秒。可点“强制结束”，服务器上的会话可能稍后才释放。", ToneFail);
                }
            };
            BuildWorkspace(dashboard);
            FormClosing += OnClosing;
            RefreshOperationPermissions();
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing && !resourcesDisposed)
                {
                    resourcesDisposed = true;
#if CHEZHI_LICENSED
                    licenseGate.Dispose();
#endif
                    userStopped = true; taskGeneration++; activeTask = null;
                    idleCheckLifetime.Cancel();
                    idleCheckLifetime.Dispose();
                    SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                    SystemEvents.SessionSwitch -= OnSessionSwitch;
                    UnsubscribeNetworkChanges();
                    timer.Stop(); animTimer.Stop(); retryTimer.Stop(); evidenceTimer.Stop();
                    timer.Dispose(); animTimer.Dispose(); retryTimer.Dispose(); evidenceTimer.Dispose();
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    publicUpdateTimer.Dispose();
#endif
                    metricsTimer.Dispose(); SaveCounters();
                    password.Clear(); tray.Visible = false; tray.Dispose(); trayMenu.Dispose(); tips.Dispose();
                    if (running != null) DisposeCoreProcess(running);
                    if (pendingServiceChild != null) pendingServiceChild.Dispose();
                    if (appIcon != null) { appIcon.Dispose(); appIcon = null; }
                }
            }
            finally { base.Dispose(disposing); }
        }

        private static Label CreateMetricLabel(string caption)
        {
            return new Label { Dock = DockStyle.Fill, Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleCenter,
                Text = caption + "\r\n—", ForeColor = Color.FromArgb(51, 65, 85) };
        }

        private sealed class LinkSample
        {
            internal string Route;
            internal long Timestamp, Received, Sent;
            internal bool ProbedGateway;
            internal long? LatencyMs, RemoteMs;
            internal bool InSession;
            internal NetworkInterface Adapter;
            internal System.Net.IPAddress Gateway;
            internal uint Index;
        }

        [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
        private static extern uint GetBestInterface(uint destination, out uint index);

#if CHEZHI_PUBLIC_FIRST_INSTALL
        private const string PrefPath = @"Software\CheZhiTech\CampusPublic\Desktop";
#else
        private const string PrefPath = @"Software\CheZhiTech\Campus\Desktop";
#endif
        private bool publicPing, autoConnect, chartEnabled = true, reconnect = true;
        private long lastIdleSample = -30000, lastHotspotSample = -15000;
        private readonly ThroughputGraph graph = new ThroughputGraph();
        private readonly Label totals = CreateMetricLabel("流量");
        private readonly Stopwatch onlineClock = new Stopwatch();
        private long downToday, upToday, downSession, upSession;
        private DateTime trafficDay = DateTime.Today;
        private long lastCounterSave;
        private bool collectingSession;
        private Label hotspotReading;
        private Button recoverEntry;
        private string hotspotSummary = "热点待检查";
        private static FlowLayoutPanel SupportArea()
        {
            return new FlowLayoutPanel {Dock=DockStyle.Top,Visible=false,AutoSize=true,
                AutoSizeMode=AutoSizeMode.GrowAndShrink,FlowDirection=FlowDirection.TopDown,
                WrapContents=false,BackColor=FormBgColor,Padding=new Padding(0,10,0,0)};
        }
        private sealed class ThroughputGraph : Control
        {
            private const int Capacity = 60;
            private readonly Queue<PointF> samples = new Queue<PointF>(Capacity);
            private readonly GraphicsPath stroke = new GraphicsPath();
            private readonly Pen grid = new Pen(Color.FromArgb(226,232,240));
            private readonly Pen download = new Pen(ToneBusy, 2);
            private LinearGradientBrush downArea,upArea;
            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                if(downArea!=null) downArea.Dispose();
                if(upArea!=null) upArea.Dispose();
                var end=new Point(0,Math.Max(1,Height));
                downArea=new LinearGradientBrush(Point.Empty,end,Color.FromArgb(90,41,134,255),Color.FromArgb(6,41,134,255));
                upArea=new LinearGradientBrush(Point.Empty,end,Color.FromArgb(110,144,72,245),Color.FromArgb(10,144,72,245));
            }
            private readonly Pen upload = new Pen(Color.FromArgb(135,75,240), 2);
            protected override void Dispose(bool disposing)
            {
                if (disposing) { stroke.Dispose(); grid.Dispose(); if(downArea!=null) downArea.Dispose(); if(upArea!=null) upArea.Dispose(); download.Dispose(); upload.Dispose(); }
                base.Dispose(disposing);
            }
            internal ThroughputGraph()
            {
                DoubleBuffered = true; Dock = DockStyle.Fill; Margin = new Padding(16, 0, 16, 0);
                AccessibleName = "最近 60 秒的下载和上传速率";
            }
            internal void ResetGraph() { samples.Clear(); Invalidate(); }
            internal void Push(double down, double up)
            {
                if (samples.Count == Capacity) samples.Dequeue();
                samples.Enqueue(new PointF((float)down, (float)up)); Invalidate();
            }
            internal bool CheckDrawingForTest()
            {
                using (var bitmap = new Bitmap(512,60))
                using (var graphics = Graphics.FromImage(bitmap))
                using (var args = new PaintEventArgs(graphics,new Rectangle(0,0,512,60)))
                {
                    Size = bitmap.Size;
                    for (int i=0;i<Capacity+1;i++) { Push(i,i%7); OnPaint(args); }
                    if (samples.Count!=Capacity || samples.Peek().X!=1) return false;
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    for (int i=0;i<100;i++) { Push(i%11,i%7); OnPaint(args); }
                    long bytes = GC.GetAllocatedBytesForCurrentThread()-before;
                    Console.WriteLine("GRAPH_PAINT frames=100 managed_bytes="+bytes);
                    ResetGraph();
                    graphics.Clear(Color.White);
                    OnPaint(args);
                    return bytes<=65536 && samples.Count==0 && bitmap.GetPixel(0,15).ToArgb()==Color.White.ToArgb();
                }
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (Width < 5 || Height < 5 || downArea==null) return;
                if (samples.Count < 2)
                {
                    if (Height > 72)
                    {
                        for(int row=1;row<=3;row++) e.Graphics.DrawLine(grid,0,Height*row/4,Width,Height*row/4);
                        e.Graphics.FillRectangle(Brushes.White,Width/2-85,Height/2-17,170,34);
                        TextRenderer.DrawText(e.Graphics,"等待网速采样…",Font,ClientRectangle,ToneInfo,
                            TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
                    }
                    return;
                }
                float peak = 1;
                foreach (var sample in samples) peak = Math.Max(peak, Math.Max(sample.X, sample.Y));
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                for (int n=1;n<=3;n++) e.Graphics.DrawLine(grid,0,n*Height/4,Width,n*Height/4);
                for (int line=0;line<2;line++)
                {
                    stroke.Reset();
                    int first = Capacity - samples.Count;
                    int slot = first;
                    PointF previous = PointF.Empty;
                    foreach (var sample in samples)
                    {
                        var point = new PointF(slot*(Width-1)/(float)(Capacity-1),
                            Height-2-(Height-4)*(line==0 ? sample.X : sample.Y)/peak);
                        if (slot > first)
                            stroke.AddLine(previous,point);
                        previous = point;
                        slot++;
                    }
                    e.Graphics.DrawPath(line==0 ? download : upload,stroke);
                    stroke.AddLine(previous.X,previous.Y,previous.X,Height);
                    stroke.AddLine(previous.X,Height,first*(Width-1)/(float)(Capacity-1),Height);
                    stroke.CloseFigure();
                    e.Graphics.FillPath(line==0 ? downArea : upArea,stroke);
                }
            }
        }

        private bool ForegroundMetrics { get { return Visible && WindowState != FormWindowState.Minimized && !powerSuspended; } }
        private void SyncSampling()
        {
            if (resourcesDisposed || isSelfTest) return;
            metricsTimer.Stop();
            if (!ForegroundMetrics) { ResetLinkMetrics(); animTimer.Stop(); return; }
            metricsTimer.Start();
            if (pulseRequested) animTimer.Start();
            if (activeTask == null && !loadingCredentials) RefreshIdleOnShow();
        }
        private async void RefreshIdleOnShow()
        {
            if (!resourcesDisposed && !isSelfTest) await RunPreConnectCheckAsync(false,true);
        }
        private bool pulseRequested;
        private static string Latency(long? ms)
        {
            return !ms.HasValue ? "—" : ms.Value == 0 ? "<1 ms" : ms.Value + " ms";
        }
        private static string Bytes(long value)
        {
            return FormatRate(0, value, 1).Replace("/s","");
        }
        private void StartCounting()
        {
            if (collectingSession) return;
            collectingSession = true; downSession = upSession = 0;
            if (trafficBaseline != null) trafficBaseline.InSession=false;
            onlineClock.Restart();
        }
        private void EndCounting()
        {
            collectingSession = false; onlineClock.Reset();
        }
        private void RecordTraffic(LinkSample current)
        {
            DateTime today = DateTime.Today;
            bool rollover = trafficDay != today;
            if (rollover) { trafficDay = today; downToday = upToday = 0; }
            var prev = trafficBaseline;
            trafficBaseline = current;
            if (prev == null || prev.Route != current.Route || current.Received < prev.Received || current.Sent < prev.Sent) return;
            long down = current.Received-prev.Received, up = current.Sent-prev.Sent;
            if (!rollover) { downToday += down; upToday += up; }
            if (collectingSession && prev.InSession) { downSession += down; upSession += up; }
            if (!isSelfTest && evidenceClock.ElapsedMilliseconds-lastCounterSave >= 60000) SaveCounters();
        }
        private LinkSample trafficBaseline;
        private void SaveCounters()
        {
            if (isSelfTest) return;
            lastCounterSave = evidenceClock.ElapsedMilliseconds;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(PrefPath))
                    key.SetValue("Daily", trafficDay.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture)+"|"+downToday+"|"+upToday);
            }
            catch (Exception) { ArchiveCoreEvent("traffic_save_failed"); }
        }
        private void ReadPreferences()
        {
            if (isSelfTest) return;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(PrefPath))
                {
                    if (key==null) return;
                    publicPing = Object.Equals(key.GetValue("PublicPing"),1);
                    autoConnect = Object.Equals(key.GetValue("AutoConnect"),1);
                    chartEnabled = !Object.Equals(key.GetValue("Chart"),0);
                    reconnect = !Object.Equals(key.GetValue("Reconnect"),0);
                    string[] saved = Convert.ToString(key.GetValue("Daily","")).Split('|');
                    long down, up;
                    if (saved.Length==3 && saved[0]==trafficDay.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture)
                        && long.TryParse(saved[1],out down) && long.TryParse(saved[2],out up)
                        && down>=0 && up>=0 && down<long.MaxValue/2 && up<long.MaxValue/2)
                    { downToday=down; upToday=up; }
                }
            }
            catch (Exception) { ArchiveCoreEvent("preferences_read_failed"); }
        }

        private static string ReadHotspot()
        {
            try
            {
                const string winrt = ", Windows, ContentType=WindowsRuntime";
                Type network = Type.GetType("Windows.Networking.Connectivity.NetworkInformation" + winrt, true);
                Type profileType = Type.GetType("Windows.Networking.Connectivity.ConnectionProfile" + winrt, true);
                Type adapterType = Type.GetType("Windows.Networking.Connectivity.NetworkAdapter" + winrt, true);
                Type manager = Type.GetType("Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager" + winrt, true);
                var create = manager.GetMethods().First(m=>m.Name=="CreateFromConnectionProfile" && m.GetParameters().Length==1);
                var getAdapter = profileType.GetProperty("NetworkAdapter");
                var getIanaType = adapterType.GetProperty("IanaInterfaceType");
                var getMode = manager.GetProperty("TetheringOperationalState");
                bool upstreamOff = false, transitioning = false;
                var profiles = (System.Collections.IEnumerable)network.GetMethod("GetConnectionProfiles").Invoke(null, null);
                // The preferred Internet profile can be a TUN even while Windows shares Ethernet.
                // A confirmed On wins across profiles, regardless of their Internet reachability.
                foreach (object profile in profiles)
                {
                    try
                    {
                        object instance = create.Invoke(null, new[] { profile });
                        string mode = getMode.GetValue(instance, null).ToString();
                        if (mode == "On")
                        {
                            try
                            {
                                uint clients = Convert.ToUInt32(manager.GetProperty("ClientCount").GetValue(instance, null));
                                return HotspotStatusText(clients, false, DirectAdapterState.Unknown);
                            }
                            catch (Exception) { return "热点已开启"; }
                        }
                        object adapter = getAdapter.GetValue(profile, null);
                        if (adapter == null) continue;
                        uint ianaType = Convert.ToUInt32(getIanaType.GetValue(adapter, null));
                        if (mode == "Off" && (ianaType == 6 || ianaType == 71)) upstreamOff = true;
                        if (mode == "InTransition") transitioning = true;
                    }
                    catch (Exception) { }
                }
                if (!transitioning && upstreamOff) return HotspotStatusText(null, true, DirectAdaptersState());
            }
            catch (Exception) { }
            return "热点状态未知";
        }

        private static long? ProbeAddress(System.Net.IPAddress address)
        {
            if (address==null) return null;
            try
            {
                using (var ping = new Ping())
                {
                    PingReply reply = ping.Send(address,650);
                    if (reply.Status==IPStatus.Success) return reply.RoundtripTime;
                }
            }
            catch (PingException) { }
            catch (System.Net.Sockets.SocketException) { }
            catch (InvalidOperationException) { }
            return null;
        }

        private static LinkSample ReadDefaultLink(LinkSample previous, bool probe, bool remote)
        {
            try
            {
                uint index;
                if (GetBestInterface(0, out index) != 0) return null;
                if (!probe && previous!=null && previous.Index==index && previous.Adapter!=null)
                    return ReadCounters(previous.Adapter,index,previous.Gateway,previous.Route);
                foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                {
                    try
                    {
                        if (adapter.OperationalStatus!=OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4)) continue;
                        var props = adapter.GetIPProperties();
                        var ipv4 = props.GetIPv4Properties();
                        if (ipv4==null || ipv4.Index!=index) continue;
                        var gateway = props.GatewayAddresses.Select(x=>x.Address).FirstOrDefault(address =>
                            address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork &&
                            !address.Equals(System.Net.IPAddress.Any));
                        var sample = ReadCounters(adapter,index,gateway,adapter.Id+"|"+gateway);
                        sample.ProbedGateway = probe;
                        if (probe)
                        {
                            sample.LatencyMs = ProbeAddress(gateway);
                            if (remote) sample.RemoteMs = ProbeAddress(System.Net.IPAddress.Parse("223.5.5.5"));
                        }
                        return sample;
                    }
                    catch (NetworkInformationException) { }
                    catch (NotSupportedException) { }
                    catch (InvalidOperationException) { }
                }
            }
            catch (Exception) { }
            return null;
        }
        private static LinkSample ReadCounters(NetworkInterface adapter,uint index,System.Net.IPAddress gateway,string route)
        {
            var counters = adapter.GetIPStatistics();
            return new LinkSample { Route = route, Timestamp=Stopwatch.GetTimestamp(),
                Index=index, Adapter=adapter, Gateway=gateway, Received=counters.BytesReceived, Sent=counters.BytesSent };
        }

        private static string FormatRate(long before, long after, double seconds)
        {
            if (before < 0 || after < before || seconds <= 0 || seconds > 5) return "—";
            double rate = (after - before) / seconds;
            string[] units = { "B/s", "KB/s", "MB/s", "GB/s", "TB/s" };
            int unit = 0;
            while (rate >= 1000 && unit < units.Length - 1) { rate /= 1000; unit++; }
            return rate.ToString(unit == 0 ? "0" : "0.0") + " " + units[unit];
        }

        internal bool CheckRecoveryProjection()
        {
            using (var sender = Process.GetCurrentProcess())
            {
                running = sender;
                try
                {
                    Action<string> send = token => { OnCoreStatus(sender, token); Application.DoEvents(); };
                    send("auth_start"); send("auth_ok"); send("network_online");
                    send("network_unknown"); send("network_online");
                    if (state.Auth != ConnectionStates.AuthState.Authenticated || !status.Text.Contains("互联网可达"))
                    { Console.WriteLine("RECOVERY_LOST_AUTH"); return false; }
                    send("network_required"); send("network_online");
                    const string expectedSession = "网络连接正常，已自动沿用现有校园网会话。";
                    if (state.Auth != ConnectionStates.AuthState.AuthenticatedBySession ||
                        state.PillText != "已联网" || status.Text != expectedSession) return false;
                    ExpireNetworkEvidence(lastNetworkEvidence + NetworkEvidenceTtlMs);
                    if (state.Network != ConnectionStates.NetworkState.Unknown) return false;
                    send("network_online");
                    if (state.Network != ConnectionStates.NetworkState.InternetAvailable ||
                        state.PillText != "已联网" || status.Text != expectedSession) return false;
                    send("network_required"); send("online");
                    if (state.Auth != ConnectionStates.AuthState.AuthenticatedBySession ||
                        state.PillText != "已联网" || status.Text != expectedSession) return false;
                    SetStatus("保存失败", ToneFail); send("network_online");
                    if (status.Text != "保存失败") return false;
                    long before = heartbeatCount; int count = coreEvents.Count;
                    for (int i=0; i<220; i++) ArchiveCoreEvent("network_online");
                    if (coreEvents.Count != count || heartbeatCount != before + 220 || !coreEvents[coreEvents.Count-1].Contains("×")) return false;
                    Console.WriteLine("RECOVERY_PROJECTION_PASS");
                    return true;
                }
                finally { running = null; }
            }
        }

        internal bool CheckNetworkMetricsForTest()
        {
            using (var chart = new ThroughputGraph())
                if (!chart.CheckDrawingForTest()) return false;
            bool ok = FormatRate(1000, 3000, 2) == 1.0.ToString("0.0") + " KB/s" &&
                FormatRate(1000, 1000, 1) == "0 B/s" && FormatRate(1000, 10, 1) == "—" &&
                FormatRate(1000, 3000, 0) == "—" && FormatRate(1000, 3000, 6) == "—" &&
                downloadRate.Text == "下行\r\n—" && uploadRate.Text == "上行\r\n—" &&
                gatewayLatency.Text == "网关延迟\r\n—" && !metricsTimer.Enabled;
            if (!ok || Latency(0)!="<1 ms" || Latency(null)!="—" || Latency(31)!="31 ms") return false;
            StartCounting();
            RecordTraffic(new LinkSample { Route="test", Received=100, Sent=200, InSession=true });
            RecordTraffic(new LinkSample { Route="test", Received=350, Sent=280, InSession=true });
            RecordTraffic(new LinkSample { Route="other", Received=30000, Sent=1230, InSession=true });
            RecordTraffic(new LinkSample { Route="other", Received=0, Sent=0, InSession=true });
            if (downToday!=250 || upToday!=80 || downSession!=250 || upSession!=80) return false;
            trafficDay=DateTime.Today.AddDays(-1);
            RecordTraffic(new LinkSample { Route="other", Received=30, Sent=14, InSession=true });
            EndCounting();
            if (downToday!=0 || upToday!=0 || downSession!=280 || upSession!=94) return false;
            trafficBaseline=null;
            Console.WriteLine("NETWORK_METRICS_PASS");
            return ok;
        }

        private void ResetLinkMetrics()
        {
            metricsGeneration++;
            graph.ResetGraph();
            previousLinkSample = null;
            lastGatewayProbe = 0;
            downloadRate.Text = "下行\r\n—";
            uploadRate.Text = "上行\r\n—";
            gatewayLatency.Text = (publicPing ? "公网延迟" : "网关延迟")+"\r\n—";
            sessionTime.Text="—"; hotspotValue.Text="待检查";
            daily.Text="今日下载  "+Bytes(downToday)+"    上传 "+Bytes(upToday);
            totals.Text = "在线 —    ·    今日下载 " + Bytes(downToday)+"   上传 "+Bytes(upToday)+"    ·    热点待检查";
        }

        private long lastTrafficPoll;
        private async Task ReadBackgroundTraffic()
        {
            lastTrafficPoll=evidenceClock.ElapsedMilliseconds;
            int generation=metricsGeneration;
            samplingLink=true;
            try
            {
                var current=await Task.Run(()=>ReadDefaultLink(null,false,false));
                if (resourcesDisposed || powerSuspended || generation!=metricsGeneration || current==null) return;
                current.InSession=collectingSession;
                RecordTraffic(current);
            }
            finally { samplingLink=false; }
        }
        private bool readingHotspot;
        private async void RefreshHotspotAsync()
        {
            if (readingHotspot || isSelfTest) return;
            readingHotspot = true;
            lastHotspotSample = evidenceClock.ElapsedMilliseconds;
            int epoch = System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0);
            try {
                string summary = await Task.Run((Func<string>)ReadHotspot);
                if (resourcesDisposed || hotspotReading.IsDisposed ||
                    epoch != System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0)) return;
                hotspotSummary = summary;
                hotspotReading.Text = summary;
            }
            finally { readingHotspot = false; }
        }
        private async Task RefreshLinkMetricsAsync()
        {
            if (samplingLink || resourcesDisposed || !ForegroundMetrics) return;
            samplingLink = true;
            int generation = metricsGeneration;
            var previous = previousLinkSample;
            bool probe = previous == null || evidenceClock.ElapsedMilliseconds - lastGatewayProbe >= 5000;
            bool remote = publicPing && state.Network == ConnectionStates.NetworkState.InternetAvailable;
            if (evidenceClock.ElapsedMilliseconds - lastHotspotSample >= 15000) RefreshHotspotAsync();
            try
            {
                LinkSample current = await Task.Run(() => ReadDefaultLink(previous, probe, remote));
                if (resourcesDisposed || generation != metricsGeneration || powerSuspended) return;
                if (current == null) { ResetLinkMetrics(); trafficBaseline=null; return; }
                if (previous != null && previous.Route != current.Route && !current.ProbedGateway)
                {
                    gatewayLatency.Text=(publicPing ? "公网延迟" : "网关延迟")+"\r\n—";
                    lastGatewayProbe=-5000;
                }
                current.InSession = collectingSession;
                RecordTraffic(current);
                bool sameRoute = previous != null && previous.Route == current.Route;
                double seconds = sameRoute ? (current.Timestamp - previous.Timestamp) / (double)Stopwatch.Frequency : 0;
                downloadRate.Text = "下行\r\n" + (sameRoute ? FormatRate(previous.Received, current.Received, seconds) : "—");
                uploadRate.Text = "上行\r\n" + (sameRoute ? FormatRate(previous.Sent, current.Sent, seconds) : "—");
                if (chartEnabled && seconds>0 && seconds<2 && previous.Received<=current.Received && previous.Sent<=current.Sent)
                    graph.Push((current.Received-previous.Received)/seconds,(current.Sent-previous.Sent)/seconds);
                else graph.ResetGraph();
                TimeSpan elapsed = onlineClock.Elapsed;
                string time = collectingSession ? ((int)elapsed.TotalHours).ToString("00")+elapsed.ToString(@"\:mm\:ss") : "—";
                sessionTime.Text=time; hotspotValue.Text=hotspotSummary.Replace("热点","").Trim();
                daily.Text="今日下载  "+Bytes(downToday)+"    上传 "+Bytes(upToday);
                totals.Text = "在线 " + time + "    ·    今日下载 " + Bytes(downToday) + "   上传 " + Bytes(upToday) + "    ·    " + hotspotSummary;
                if (current.ProbedGateway)
                {
                    lastGatewayProbe = evidenceClock.ElapsedMilliseconds;
                    gatewayLatency.Text = (publicPing ? "公网延迟" : "网关延迟") + "\r\n" + Latency(publicPing ? current.RemoteMs : current.LatencyMs);
                    tips.SetToolTip(gatewayLatency, "默认网关 " + Latency(current.LatencyMs) + (publicPing ? "。公网测量目标为 223.5.5.5。" : "。可在设置中启用公网延迟。") + " 无响应显示 —。");
                }
                previousLinkSample = current;
            }
            finally { samplingLink = false; }
        }

        private static Size MeasureLine(Graphics graphics, string value, Font font)
        {
            return TextRenderer.MeasureText(graphics, value ?? "", font, new Size(32767, 32767),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        private static int MeasureWrapped(Graphics graphics, string value, Font font, int width)
        {
            return TextRenderer.MeasureText(graphics, value ?? "", font, new Size(Math.Max(1, width), 32767),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        }

        // Use a full-width vertical group only when the regular columns cannot
        // fit the actual font metrics. No controls are recreated during reflow.
        private static int ReflowButtonGroup(TableLayoutPanel grid, ModernButton[] buttons,
            string[] longestLabels, float[] weights, Graphics graphics, int available, int height, int padding)
        {
            bool stacked = false;
            for (int i = 0; i < buttons.Length; i++)
            {
                int needed = Math.Max(MeasureLine(graphics, buttons[i].Text, buttons[i].Font).Width,
                    MeasureLine(graphics, longestLabels[i], buttons[i].Font).Width) + padding * 2 +
                    (i == buttons.Length - 1 ? 0 : 8); // use the target horizontal margin, not the previous mode
                if (available * weights[i] / 100F < needed) stacked = true;
            }
            int rows = stacked ? buttons.Length : 1, columns = stacked ? 1 : buttons.Length;
            if (grid.RowCount != rows || grid.ColumnCount != columns)
            {
                grid.SuspendLayout();
                try
                {
                    grid.Controls.Clear();
                    grid.RowStyles.Clear(); grid.ColumnStyles.Clear();
                    grid.RowCount = rows; grid.ColumnCount = columns;
                    for (int i = 0; i < rows; i++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100F / rows));
                    for (int i = 0; i < columns; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, stacked ? 100F : weights[i]));
                    for (int i = 0; i < buttons.Length; i++) grid.Controls.Add(buttons[i], stacked ? 0 : i, stacked ? i : 0);
                }
                finally { grid.ResumeLayout(true); }
            }
            // Include a vertical gap in stacked mode; retain a stable horizontal margin.
            for (int i = 0; i < buttons.Length; i++)
                buttons[i].Margin = stacked ? new Padding(0, 0, 0, i == buttons.Length - 1 ? 0 : padding / 2) :
                    new Padding(0, 0, i == buttons.Length - 1 ? 0 : 8, 0);
            return rows * (height + (stacked ? padding / 2 : 0));
        }

        private void QueueAdaptiveLayout()
        {
            if (restoringWindow || iconic || layoutRefreshQueued || IsDisposed || Disposing || resourcesDisposed || !IsHandleCreated) return;
            layoutRefreshQueued = true;
            try { BeginInvoke((Action)delegate { layoutRefreshQueued = false; RefreshAdaptiveLayout(); }); }
            catch (InvalidOperationException) { layoutRefreshQueued = false; }
        }

        private void RefreshAdaptiveLayout()
        {
            if (!iconic && !IsDisposed && !Disposing && !resourcesDisposed && reflowLayout != null) reflowLayout();
        }


        // The home page projects the existing controls and domain state. It never
        // owns credentials, starts a second sampler or grants operation rights.
        private enum Workspace { Home, Account, Hotspot, All }
        private Workspace workspace;
        private sealed class WorkspaceSurface : Panel
        {
            internal WorkspaceSurface() { DoubleBuffered = true; ResizeRedraw = true; }
        }
        private readonly Panel home = new WorkspaceSurface { Dock=DockStyle.Fill, AutoScroll=true, BackColor=FormBgColor };
        // Buffer nested child windows only on the detail pages. The main form's
        // DoubleBuffered flag does not cover their native paint operations.
        private sealed class DetailHost : Panel
        {
            protected override CreateParams CreateParams
            {
                get
                {
                    const int WS_EX_COMPOSITED=0x02000000;
                    var cp=base.CreateParams;
                    cp.ExStyle|=WS_EX_COMPOSITED;
                    return cp;
                }
            }
        }
        private readonly Panel detail=new DetailHost {Dock=DockStyle.Fill,Visible=false,BackColor=FormBgColor};
        private readonly Panel rail = new Panel { Dock=DockStyle.Left, AutoScroll=false, BackColor=Color.FromArgb(218,224,255) };
        private readonly ModernButton mainAction = new ModernButton { CornerRadius=18 };
        private readonly Label connectionTitle = HomeLabel("",17,true);
        private readonly Label connectionDetail = HomeLabel("",10,false);
        private readonly Label sessionTime = HomeLabel("—",14,true);
        private readonly Label latency = HomeLabel("—",14,true);
        private readonly Label latencyTitle = HomeLabel("网关延迟",9,false);
        private readonly Label hotspotValue = HomeLabel("待检查",13,true);
        private sealed class SpeedReading : Control
        {
            private readonly bool upload;
            private readonly Font compactFont=new Font("Microsoft YaHei UI",10,FontStyle.Bold);
            internal SpeedReading(bool up)
            {
                upload=up;
                DoubleBuffered=true;
                ResizeRedraw=true;
                Text="—";
                AccessibleName=up ? "上传速度" : "下载速度";
                Font=new Font("Microsoft YaHei UI",13,FontStyle.Bold);
            }
            protected override void Dispose(bool disposing)
            {
                if(disposing) compactFont.Dispose();
                base.Dispose(disposing);
            }
            protected override void OnTextChanged(EventArgs e)
            {
                base.OnTextChanged(e); Invalidate();
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g=e.Graphics;
                string caption=upload ? "上传 " : "下载 ";
                // Both columns use the same width budget, independent of the live rates.
                Font face=TextRenderer.MeasureText(g,"下载 ",Font).Width+
                    TextRenderer.MeasureText(g,"1000.0 MB/s",Font).Width <= Width ? Font : compactFont;
                int label=TextRenderer.MeasureText(g,caption,face).Width;
                int value=TextRenderer.MeasureText(g,Text,face).Width;
                int x=Math.Max(0,(Width-label-value)/2);
                const TextFormatFlags flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine;
                TextRenderer.DrawText(g,caption,face,new Rectangle(x,0,label,Height),ForeColor,flags);
                x+=label;
                TextRenderer.DrawText(g,Text,face,new Rectangle(x,0,Math.Max(1,Width-x),Height),
                    Color.FromArgb(23,30,54),flags);
            }
        }
        private readonly SpeedReading received=new SpeedReading(false);
        private readonly SpeedReading sent=new SpeedReading(true);
        private readonly Label daily = HomeLabel("今日流量　—",10,false);
        private readonly Label pageTitle = HomeLabel("网络连接",18,true);
        private readonly Label chartTitle = HomeLabel("实时网速",10,true);
        private readonly Label chartPeriod = HomeLabel("最近 60 秒",9,false);
        private readonly Label[] railSections={
            HomeLabel("校园网络",9,false),HomeLabel("工具与授权",9,false),HomeLabel("应用",9,false)
        };
        private readonly Panel railFooter=new Panel {Dock=DockStyle.Bottom};
        private readonly Label railState=HomeLabel("未连接",10,true);
        private readonly Label railVersion=HomeLabel("",9,false);
        private readonly Label railIndicator=HomeLabel("●",12,true);
        private readonly Panel railRule=new Panel {BackColor=Color.FromArgb(189,200,232)};
        private readonly NavigationButton[] navigation = new NavigationButton[7];
        private TableLayoutPanel graphHost;
        private ModernCard speedCard, connectionCard;
        private bool placingHome;

        private static Label HomeLabel(string text, float size, bool bold)
        {
            return new Label { Text=text, AutoSize=false, UseMnemonic=false, TextAlign=ContentAlignment.MiddleLeft,
                ForeColor=bold ? Color.FromArgb(23,30,54) : Color.FromArgb(85,99,125),
                Font=new Font("Microsoft YaHei UI",size,bold ? FontStyle.Bold : FontStyle.Regular) };
        }

        private sealed class NavigationButton : Button
        {
            internal bool Selected;
            internal string Glyph;
            internal bool Compact;
            private readonly Font symbol=new Font("Segoe MDL2 Assets",14);
            internal NavigationButton()
            {
                FlatStyle=FlatStyle.Flat; FlatAppearance.BorderSize=0; Cursor=Cursors.Hand;
                Font=new Font("Microsoft YaHei UI",10.5F);
                SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,true);
            }
            protected override void Dispose(bool disposing)
            {
                if(disposing) symbol.Dispose();
                base.Dispose(disposing);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g=e.Graphics;
                g.Clear(Parent.BackColor); g.SmoothingMode=SmoothingMode.AntiAlias;
                int pad=Math.Max(2,Height/3);
                if(Selected || ClientRectangle.Contains(PointToClient(Cursor.Position)) || Focused)
                    using(var path=CreateRoundedPath(new Rectangle(0,0,Width-1,Height-1),Height/4))
                    using(var brush=new SolidBrush(Selected ? Color.FromArgb(60,133,255) : Color.FromArgb(241,246,255)))
                        g.FillPath(brush,path);
                var color=Selected ? Color.White : Color.FromArgb(43,57,87);
                const TextFormatFlags style=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix;
                TextRenderer.DrawText(g,Glyph,symbol,new Rectangle(0,0,Compact ? Width : pad*3,Height),color,style|TextFormatFlags.HorizontalCenter);
                if(!Compact) TextRenderer.DrawText(g,Text,Font,new Rectangle(pad*3,0,Width-pad*3,Height),color,style);
                if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-4,-4));
            }
        }

        private void BuildWorkspace(TableLayoutPanel dashboard)
        {
            graphHost=dashboard;
            Controls.Add(home);
            Controls.Add(detail);
            detail.SizeChanged+=delegate { if(!restoringWindow) SizeDetail(null,EventArgs.Empty); };
            Controls.Add(rail);
            var brand=HomeLabel("澈知",16,true);
            var logo=new HeaderPanel {Dock=DockStyle.None};
            rail.Controls.AddRange(new Control[]{logo,brand});
            rail.Controls.AddRange(railSections);
            rail.Controls.Add(railFooter);
            railFooter.Controls.AddRange(new Control[]{railRule,railIndicator,railState,railVersion});
            railIndicator.TextAlign=ContentAlignment.MiddleCenter;
            railVersion.Text="版本  "+BuildLabel.Split(' ')[0];
            string[] names={"网络连接","校园网账号","移动热点","网络诊断","软件授权","偏好设置","关于澈知"};
            string[] glyphs={"\uE701","\uE77B","\uE968","\uE9D9","\uEA18","\uE713","\uE946"};
            for(int i=0;i<names.Length;i++)
            {
                int index=i;
                var button=new NavigationButton {Text=names[i], Glyph=glyphs[i], AccessibleName=names[i]};
                button.Click+=delegate {
                    switch(index)
                    {
                        case 0: Navigate(Workspace.Home); break;
                        case 1: Navigate(Workspace.Account); break;
                        case 2: Navigate(Workspace.Hotspot); break;
                        case 3: ShowNetworkPanel(); break;
                        case 4: ShowLicenseCenter(); break;
                        case 5: ShowPreferencesPage(false); break;
                        case 6: ShowAboutPage(); break;
                    }
                };
                navigation[i]=button; rail.Controls.Add(button); tips.SetToolTip(button,names[i]);
            }
            trayMenu.Items.Insert(trayMenu.Items.Count-1,new ToolStripMenuItem("全部操作",null,delegate {ShowFromTray(); Navigate(Workspace.All);}));
            connectionCard=new ModernCard {BackColor=Color.FromArgb(237,244,255)};
            speedCard=new ModernCard {BackColor=Color.White};
            var flowRule=new Panel {BackColor=Color.FromArgb(232,235,245)};
            speedCard.Controls.Add(flowRule);
            var duration=HomeLabel("在线时长",9,false);
            var hotspotTitle=HomeLabel("移动热点",9,false);
            var splitOne=new Panel {BackColor=Color.FromArgb(217,226,243)};
            var splitTwo=new Panel {BackColor=splitOne.BackColor};
            connectionCard.Controls.AddRange(new Control[]{splitOne,splitTwo});
            var rule=new Panel {BackColor=Color.FromArgb(215,227,247)};
            mainAction.Click+=delegate {
                if(stop.Enabled) { StopClicked(stop,EventArgs.Empty); return; }
                if(!connect.Enabled) return;
#if CHEZHI_LICENSED
                if(authorizationLocked) { ConnectClicked(connect,EventArgs.Empty); return; }
#endif
                if(String.IsNullOrWhiteSpace(account.Text) || password.TextLength==0)
                {
                    Navigate(Workspace.Account);
                    if(account.TextLength==0) account.Focus(); else password.Focus();
                    return;
                }
                ConnectClicked(connect,EventArgs.Empty);
            };
            home.Controls.AddRange(new Control[]{pageTitle,connectionCard,speedCard});
            connectionCard.Controls.AddRange(new Control[]{connectionTitle,connectionDetail,mainAction,rule,
                duration,sessionTime,latencyTitle,latency,hotspotTitle,hotspotValue});
            speedCard.Controls.AddRange(new Control[]{chartTitle,chartPeriod,received,sent,daily});
            chartPeriod.TextAlign=ContentAlignment.MiddleRight;
            received.ForeColor=ToneBusy; sent.ForeColor=Color.FromArgb(135,75,240);
            foreach(Control c in new Control[]{connect,stop})
            {
                c.EnabledChanged+=delegate { SyncMainAction(); };
                c.TextChanged+=delegate { SyncMainAction(); };
            }
            status.TextChanged+=delegate { connectionDetail.Text=status.Text; PlaceHome(); };
            connectionDetail.Text=status.Text;
            gatewayLatency.TextChanged+=delegate {
                latencyTitle.Text=publicPing ? "公网延迟" : "网关延迟";
                latency.Text=gatewayLatency.Text.Split('\n').Last();
            };
            downloadRate.TextChanged+=delegate { received.Text=downloadRate.Text.Split('\n').Last(); };
            uploadRate.TextChanged+=delegate { sent.Text=uploadRate.Text.Split('\n').Last(); };
            arrangeCards=delegate(Graphics graphics,Func<int,int> px,int w,int header) {
                bool compact=w<px(525) || home.ClientSize.Height<px(440);
                int pad=px(compact ? 14 : 24), gap=px(compact ? 9 : 14), inner=w-2*pad;
                int left=pad;
                bool narrow=inner<px(410);
                int action=Math.Max(px(110),MeasureLine(graphics,mainAction.Text,mainAction.Font).Width+px(40)), textWidth=w-left-pad-(narrow ? 0 : action+gap);
                int titleHeight=Math.Max(px(35),MeasureWrapped(graphics,connectionTitle.Text,connectionTitle.Font,Math.Max(1,textWidth))+px(3));
                int detailHeight=Math.Max(px(22),MeasureWrapped(graphics,connectionDetail.Text,connectionDetail.Font,Math.Max(1,textWidth))+px(4));
                int extra=narrow ? 0 : Math.Max(0,Math.Min(px(10),(home.ClientSize.Height-px(640))/6));
                int start=pad+extra;
                int top=start+titleHeight+detailHeight;
                connectionTitle.SetBounds(left,start,textWidth,titleHeight);
                connectionDetail.SetBounds(left,start+titleHeight,textWidth,detailHeight);
                mainAction.SetBounds(narrow ? pad : w-pad-action,narrow ? top+gap : start+(top-start-px(44))/2,narrow ? inner : action,px(44));
                if(narrow) top+=gap+px(44);
                top+=px(compact ? 10 : 24)+extra; rule.SetBounds(pad,top,inner,1); top+=gap+extra/2;
                int col=inner/3;
                int inset=narrow ? 0 : col/5;
                if(col<px(110))
                {
                    // Long times and latency values need the full row in compact mode.
                    splitOne.Visible=splitTwo.Visible=false;
                    int row=px(29), label=px(110);
                    duration.SetBounds(pad,top,label,row);
                    sessionTime.SetBounds(pad+label,top,inner-label,row);
                    latencyTitle.SetBounds(pad,top+row,label,row);
                    latency.SetBounds(pad+label,top+row,inner-label,row);
                    hotspotTitle.SetBounds(pad,top+2*row,label,row);
                    hotspotValue.SetBounds(pad+label,top+2*row,inner-label,row);
                    connectionCard.Size=new Size(w,top+3*row+pad);
                }
                else
                {
                    splitOne.Visible=splitTwo.Visible=true;
                    splitOne.SetBounds(pad+col,top,1,px(60));
                    splitTwo.SetBounds(pad+2*col,top,1,px(60));
                    duration.SetBounds(pad,top,col,px(25)); sessionTime.SetBounds(pad,top+px(25),col,px(37));
                    latencyTitle.SetBounds(pad+col+inset,top,col-inset,px(25)); latency.SetBounds(pad+col+inset,top+px(25),col-inset,px(37));
                    hotspotTitle.SetBounds(pad+2*col+inset,top,col-inset,px(25)); hotspotValue.SetBounds(pad+2*col+inset,top+px(25),col-inset,px(37));
                    connectionCard.Size=new Size(w,top+px(62)+pad+extra);
                }
                int rates=narrow ? px(88) : px(54);
                int topBand=px(31);
                chartTitle.SetBounds(pad,px(8),inner/2,px(24));
                chartPeriod.SetBounds(pad+inner/2,px(8),inner/2,px(24));
                chartPeriod.Text=chartEnabled ? "最近 60 秒" : "曲线已关闭";
                received.SetBounds(pad,topBand,narrow ? inner : inner/2,narrow ? rates/2 : rates);
                sent.SetBounds(narrow ? pad : pad+inner/2,topBand+(narrow ? rates/2 : 0),narrow ? inner : inner/2,narrow ? rates/2 : rates);
                rates+=topBand-px(10);
                int footer=Math.Max(px(32),MeasureWrapped(graphics,daily.Text,daily.Font,inner)+px(6));
                // Share the same bottom inset as the sidebar and the detail pages.
                int insetBottom=px(8);
                int reserved=header+px(14)+connectionCard.Height+rates+gap*2+footer+px(6)+insetBottom;
                int chart=chartEnabled ? Math.Max(px(56),home.ClientSize.Height-reserved) : 0;
                graph.Visible=chartEnabled;
                graph.SetBounds(pad,rates+gap,inner,chart);
                int bottom=rates+chart+gap*2;
                flowRule.SetBounds(pad,bottom-gap/2,inner,1);
                daily.SetBounds(pad,bottom,inner,footer);
                speedCard.Size=new Size(w,bottom+footer+px(6));

            };
            Resize+=delegate { if(!restoringWindow) LayoutRail(); };
            home.ClientSizeChanged+=delegate { if(!restoringWindow && !iconic) PlaceHome(); };
            home.VisibleChanged+=delegate { if(!restoringWindow) PlaceHome(); };
            LayoutRail(); Navigate(Workspace.Home); UpdateConnectionPill();
        }

        private bool arrangingRail;
        private void LayoutRail()
        {
            if(iconic || arrangingRail || resourcesDisposed || WindowState==FormWindowState.Minimized) return;
            arrangingRail=true;
            try { ArrangeNavigation(); }
            finally { arrangingRail=false; }
        }

        private void ArrangeNavigation()
        {
            if(rail.IsDisposed || navigation[0]==null) return;
            using(var g=CreateGraphics())
            {
                Func<int,int> px=n=>(int)Math.Ceiling(n*g.DpiX/96f);
                bool compact=ClientSize.Width<px(810);
                bool horizontal=ClientSize.Width<px(640) || ClientSize.Height<px(423);
                bool footer=!horizontal && !compact && ClientSize.Height>=px(476);
                bool groups=footer && ClientSize.Height>=px(554);
                foreach(var label in railSections) label.Visible=groups;
                railFooter.Visible=footer;
                rail.Dock=horizontal ? DockStyle.Top : DockStyle.Left;
                if(horizontal)
                {
                    rail.Height=px(50);
                    rail.Controls[0].Visible=rail.Controls[1].Visible=false;
                    int slot=rail.ClientSize.Width/navigation.Length;
                    for(int i=0;i<navigation.Length;i++)
                    {
                        navigation[i].Compact=true;
                        navigation[i].SetBounds(i*slot+2,px(4),slot-4,px(42));
                        navigation[i].Invalidate();
                    }
                    return;
                }
                rail.Controls[0].Visible=true;
                rail.Width=px(compact ? 64 : 192);
                int h=ClientSize.Height;
                int width=rail.ClientSize.Width;
                int top=h<px(520) ? px(66) : px(82);
                railFooter.Height=px(55);
                int bottom=h-(footer ? railFooter.Height : px(10));
                rail.Controls[0].SetBounds(px(compact ? 11 : 22),(top-px(46))/2,px(48),px(48));
                rail.Controls[1].Visible=!compact;
                rail.Controls[1].SetBounds(px(77),(top-px(46))/2,px(110),px(48));
                if(footer)
                {
                    railRule.SetBounds(px(16),0,width-px(32),1);
                    railIndicator.SetBounds(px(15),px(5),px(24),px(24));
                    railState.SetBounds(px(42),px(5),width-px(46),px(24));
                    railVersion.SetBounds(px(42),railFooter.Height-px(25),width-px(46),px(21));
                }
                // Distribute spare height across groups, keeping the last item
                // immediately above the status strip even on a maximized screen.
                int caption=groups ? px(26) : 0;
                int space=bottom-top-3*caption;
                int step=Math.Min(px(66),space/7);
                int between=(space-step*7)/2;
                int height=Math.Min(px(51),step-px(4));
                int y=top;
                for(int i=0;i<navigation.Length;i++)
                {
                    if(i==0 || i==3 || i==5)
                    {
                        if(i!=0) y+=between;
                        if(groups)
                        {
                            int group=i==0 ? 0 : i==3 ? 1 : 2;
                            railSections[group].SetBounds(px(22),y,width-px(30),caption);
                            y+=caption;
                        }
                    }
                    var b=navigation[i];
                    b.Compact=compact;
                    b.SetBounds(px(9),y+(step-height)/2,width-px(18),height);
                    b.Invalidate();
                    y+=step;
                }
            }
        }
        private Action<Graphics,Func<int,int>,int,int> arrangeCards;
        private void PlaceHome(bool beforeShow=false)
        {
            if(iconic || placingHome || arrangeCards==null || workspace!=Workspace.Home || resourcesDisposed || (!beforeShow && !home.Visible)) return;
            placingHome=true;
            try
            {
                using(var g=home.CreateGraphics())
                {
                    Func<int,int> px=n=>(int)Math.Ceiling(n*g.DpiX/96f);
                    // A scrollbar can change both the usable width and the scroll
                    // origin during this layout. Reconcile before painting the frame.
                    for (int pass = 0; pass < 3; pass++) {
                        Size viewport = home.ClientSize;
                        Point origin=home.AutoScrollPosition;
                        bool small=viewport.Width<px(560) || viewport.Height<px(440);
                        int pad=px(small ? 12 : 22), width=Math.Max(1,viewport.Width-pad*2);
                        int heading = Math.Max(px(42), pageTitle.Font.Height);
                        int header=Math.Max(px(small ? 51 : 69), heading + px(8));
                        pageTitle.SetBounds(origin.X+pad,origin.Y+(header-heading)/2,width,heading);
                        arrangeCards(g,px,width,header);
                        connectionCard.Location=new Point(origin.X+pad,origin.Y+header);
                        speedCard.Location=new Point(origin.X+pad,connectionCard.Bottom+px(14));
                        home.AutoScrollMinSize=new Size(0,speedCard.Bottom-origin.Y+px(8));
                        home.PerformLayout();
                        if (viewport == home.ClientSize && origin == home.AutoScrollPosition) break;
                    }
                }
            }
            finally { placingHome=false; }
        }

        private void SyncMainAction()
        {
            var source=stop.Enabled ? stop : connect;
            mainAction.Text=source.Text;
            mainAction.Enabled=source.Enabled;
            mainAction.Kind=source==stop && source.Kind==ButtonKind.Danger ? ButtonKind.Normal : source.Kind;
            PlaceHome();
        }

        private void Navigate(Workspace page)
        {
            workspace=page;
            password.UseSystemPasswordChar=true; reveal.Text="显示";
            bool overview=page==Workspace.Home;
            // Keep a destination visible before retiring the previous surface.
            if(overview) { home.Show(); scrollRoot.Hide(); }
            else { scrollRoot.Show(); home.Hide(); }
            detail.Hide();
            DisposeDetailContent(detail.Controls.Cast<Control>().ToArray());
            if(overview)
            {
                graph.Dock=DockStyle.None;
                if(graph.Parent!=speedCard) speedCard.Controls.Add(graph);
            }
            else if(graph.Parent!=graphHost)
            {
                graph.Dock=DockStyle.Fill; graphHost.Controls.Add(graph,0,1);
            }
            AcceptButton=page==Workspace.All ? connect : null;
            for(int i=0;i<navigation.Length;i++)
            {
                navigation[i].Selected=i==(int)page && page!=Workspace.All;
                navigation[i].Invalidate();
            }
            SyncMainAction();
            scrollRoot.AutoScrollPosition=Point.Empty; home.AutoScrollPosition=Point.Empty;
            RefreshAdaptiveLayout(); PlaceHome();
        }

        private void DisposeDetailContent(Control[] previous)
        {
#if CHEZHI_LICENSED
            refreshLicensePage=null;
#endif
            foreach(Control control in previous) control.Dispose();
        }

        private void SizeDetail(object sender,EventArgs args)
        {
            if(iconic || detail.Controls.Count<2 || resourcesDisposed || (!detail.Visible && !restoringWindow)) return;
            using(var g=detail.CreateGraphics())
            {
                float scale=g.DpiX/96f;
                bool compact=detail.Width<550*scale || detail.Height<440*scale;
                int pad=(int)Math.Ceiling((compact ? 10 : 20)*scale);
                detail.Padding=new Padding(pad,0,pad,(int)Math.Ceiling(10*scale));
                foreach(Control c in detail.Controls)
                    if(c is Label) c.Height=Math.Max((int)Math.Ceiling((compact ? 47 : 62)*scale), c.Font.Height + pad);
            }
        }

        private void ShowDetail(Form page,int index)
        {
            password.UseSystemPasswordChar=true;
            reveal.Text="显示";
            AcceptButton=null;
            for(int i=0;i<navigation.Length;i++)
            {
                navigation[i].Selected=i==index;
                navigation[i].Invalidate();
            }
            var heading=HomeLabel(navigation[index].Text,18,true);
            heading.Dock=DockStyle.Top;

            page.TopLevel=false;
            page.FormBorderStyle=FormBorderStyle.None;
            page.MinimumSize=Size.Empty;
            page.Dock=DockStyle.Fill;
            page.BackColor=FormBgColor;
            // Keep the host shown across detail-to-detail navigation. Batch
            // docking so no intermediate layout presents an empty header/body.
            var previous=detail.Controls.Cast<Control>().ToArray();
            detail.SuspendLayout();
            try
            {
                detail.Controls.Add(page);
                detail.Controls.Add(heading);
                detail.Show();
                SizeDetail(null,EventArgs.Empty);
                // Docking is suspended. Give the incoming HWND its final bounds
                // behind the outgoing controls before retiring those controls.
                Rectangle area=detail.DisplayRectangle;
                heading.SetBounds(area.X,area.Y,area.Width,heading.Height);
                page.SetBounds(area.X,heading.Bottom,area.Width,Math.Max(0,area.Height-heading.Height));
                page.Show();
                DisposeDetailContent(previous);
            }
            finally { detail.ResumeLayout(true); }
            home.Hide(); scrollRoot.Hide();
        }

#if CHEZHI_LICENSED
        private Button LicenseAction(string caption, Func<Task> execute)
        {
            return PageButton(caption, async delegate {
                if (resourcesDisposed || IsDisposed || Disposing || exitRequested || powerSuspended) return;
                if (!licenseManagementPending && LicenseManagementContextValid())
                {
                    await execute();
                    return;
                }

                var intent = CurrentPermissions().Stop;
                if (!licenseManagementPending && !licenseGate.Busy && !stopping &&
                    (intent == ConnectionStates.StopIntent.StopCore ||
                     intent == ConnectionStates.StopIntent.CancelConnection ||
                     intent == ConnectionStates.StopIntent.CancelRetry))
                {
#if CHEZHI_LICENSED_TEST
                    // Simulate declining the stop prompt without interrupting a real session.
                    if (isSelfTest && licenseClickProbe != null) { licenseClickProbe("confirm:" + caption); return; }
#endif
                    int generation = taskGeneration;
                    string prompt = "“" + caption + "”需要先停止校园网认证，网络和热点可能中断。\n" +
                        "停止后，请在此页再次点击“" + caption + "”。\n\n现在停止认证吗？";
                    if (DialogUI.Show(this, prompt, "软件授权", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,"停止认证") == DialogResult.Yes &&
                        !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested && !powerSuspended &&
                        !licenseManagementPending && !licenseGate.Busy && generation == taskGeneration &&
                        CurrentPermissions().Stop == intent)
                        StopClicked(stop, EventArgs.Empty);
                    return;
                }
                DialogUI.Show(this, stopping ? "正在停止认证，请在停止后重试。" :
                    serviceBusy ? "正在切换系统服务，请稍后重试。" :
                    licenseManagementPending || licenseGate.Busy ? "正在处理授权，请稍后重试。" :
                    "连接状态正在变化，请稍后重试。", "软件授权", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
        }
#endif
        private void ShowLicenseCenter()
        {
            FlowLayoutPanel body;
            var dialog=DetailPanel("软件授权",out body);
#if CHEZHI_LICENSED
            RefreshOperationPermissions();
            var online=new PageGroup(body,"本机授权",true);
            var activate=PageButton(trayLicenseActivate.Text,async delegate { await RunAuthorizationEntryAsync(true); });
            var summary=online.Add("授权状态",licenseGate.DisplaySummary ?? licenseGate.Message,activate);
            var cards=new PageGroup(body,"卡密管理");
            cards.Add("更换卡密","使用新卡密重新验证这台电脑。",LicenseAction("更换卡密",() => ManageLicenseAsync(false)));
            cards.Add("清除保存记录","移除本机保存的卡密，保留设备身份。",LicenseAction("清除卡密",() => ManageLicenseAsync(true)));
            var offline=new PageGroup(body,"离线授权");
            offline.Add("导出设备申请","通过可联网的设备将申请文件交给客服。",LicenseAction("导出申请",() => ManageOfflineLicenseAsync(0)));
            offline.Add("导入授权文件","在发起申请的电脑上导入客服签发的文件。",LicenseAction("导入文件",() => ManageOfflineLicenseAsync(1)));
            offline.Add("检查有效期","离线授权只验证软件使用权，校园网需单独认证。",LicenseAction("检查授权",() => ManageOfflineLicenseAsync(2)));
            offline.Add("核对卡密","确认卡密与已保存的离线授权一致。",LicenseAction("核对卡密",() => ManageOfflineLicenseAsync(3)));
#else
            new PageGroup(body,"本机授权",true).Add("当前构建未启用卡密授权","请使用授权版客户端管理卡密和离线授权。");
#endif
            ShowDetail(dialog,4);
#if CHEZHI_LICENSED
            refreshLicensePage=delegate {
                activate.Text=trayLicenseActivate.Text;
                activate.Enabled=trayLicenseActivate.Enabled && !loadingCredentials;
                summary.Text=licenseGate.DisplaySummary ?? licenseGate.Message;
            };
            refreshLicensePage();
#endif
        }


        private void FitInitialWindow()
        {
            RefreshAdaptiveLayout();
            Rectangle work = Screen.FromControl(this).WorkingArea;
            int height = Math.Min(work.Height, Height);
            int width = Math.Min(work.Width, Width);
            Size = new Size(width, height);
            Location = new Point(work.Left + Math.Max(0, (work.Width - Width) / 2),
                work.Top + Math.Max(0, (work.Height - Height) / 2));
        }

        private bool iconic, restoringWindow;
        private bool initialFramePrepared;
        private FormWindowState lastOpenState=FormWindowState.Normal;

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (initialFramePrepared) return;
            FitInitialWindow();
            ArrangeRestoredPage();
            initialFramePrepared = true;
        }

        protected override void OnShown(EventArgs e)
        {
            PresentRestoredPage();
            base.OnShown(e);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, uint flags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int command);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct NativeWindowRect
        {
            internal int Left, Top, Right, Bottom;
            internal Rectangle Bounds { get { return Rectangle.FromLTRB(Left, Top, Right, Bottom); } }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out NativeWindowRect bounds);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);

        private void ArrangeRestoredPage()
        {
            LayoutRail();
            // Visible includes ancestor visibility. While hidden, the existing
            // detail children identify the page without rebuilding its controls.
            if(detail.Controls.Count!=0) SizeDetail(null,EventArgs.Empty);
            else if(workspace==Workspace.Home) PlaceHome(true);
            else RefreshAdaptiveLayout();
        }

        private void PresentRestoredPage()
        {
            if(!IsHandleCreated || IsDisposed || Disposing || !Visible || iconic) return;
            // Finish painting native children too, without a separate erase pass.
            const uint RDW_INVALIDATE=1, RDW_NOERASE=32, RDW_ALLCHILDREN=128, RDW_UPDATENOW=256;
            if(!RedrawWindow(Handle,IntPtr.Zero,IntPtr.Zero,RDW_INVALIDATE|RDW_NOERASE|RDW_ALLCHILDREN|RDW_UPDATENOW))
                Invalidate(true);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_DPICHANGED=0x02E0, WM_SIZE=5, SIZE_RESTORED=0, SIZE_MINIMIZED=1, SIZE_MAXIMIZED=2;
            const int WM_WINDOWPOSCHANGED = 0x0047;
            NativeWindowRect nativeRestore;
            if (m.Msg == WM_WINDOWPOSCHANGED && initialFramePrepared && Visible && !restoringWindow && !Disposing &&
                !resourcesDisposed && (iconic || lastOpenState == FormWindowState.Maximized) &&
                !IsIconic(m.HWnd) && !IsZoomed(m.HWnd) && GetWindowRect(m.HWnd, out nativeRestore))
            {
                // WinForms can reapply its saved client size after Windows has
                // restored the outer rectangle, using different frame metrics.
                // Keep the placement just applied by Windows and present once.
                restoringWindow = true;
                try
                {
                    base.WndProc(ref m);
                    if (WindowState == FormWindowState.Normal && Bounds != nativeRestore.Bounds)
                        Bounds = nativeRestore.Bounds;
                    ArrangeRestoredPage();
                    PresentRestoredPage();
                }
                finally { restoringWindow = false; }
                return;
            }
            if(m.Msg==WM_SIZE)
            {
                int size=m.WParam.ToInt32();
                bool restore=iconic && (size==SIZE_RESTORED || size==SIZE_MAXIMIZED);
                if(size==SIZE_MINIMIZED) iconic=true;
                else if(size==SIZE_RESTORED || size==SIZE_MAXIMIZED)
                {
                    iconic=false;
                    lastOpenState=size==SIZE_MAXIMIZED ? FormWindowState.Maximized : FormWindowState.Normal;
                }
                bool layoutFrame = size==SIZE_RESTORED || size==SIZE_MAXIMIZED;
                if(layoutFrame && !restoringWindow && initialFramePrepared && Visible && !Disposing && !resourcesDisposed)
                {
                    // Let Windows restore the saved bounds/maximized state first.
                    restoringWindow=true;
                    try
                    {
                        base.WndProc(ref m);
                        ArrangeRestoredPage();
                        if (restore) PresentRestoredPage();
                        else Invalidate(true);
                    }
                    finally { restoringWindow=false; }
                    return;
                }
            }
            if (m.Msg == WM_DPICHANGED && !restoringWindow && !iconic && IsHandleCreated && !IsDisposed && !Disposing && !resourcesDisposed)
            {
                restoringWindow = true;
                try { base.WndProc(ref m); ArrangeRestoredPage(); PresentRestoredPage(); }
                finally { restoringWindow = false; }
                return;
            }
            base.WndProc(ref m);
        }

        internal void ShowFromTray()
        {
            if (IsDisposed || Disposing || restoringWindow) return;
#if CHEZHI_LICENSED
            if (exitRequested) return;
#endif
            if(Visible)
            {
                const int SW_RESTORE=9;
                if(WindowState==FormWindowState.Minimized) ShowWindow(Handle,SW_RESTORE);
                else Activate();
                return;
            }
            restoringWindow=true;
            try
            {
                if(WindowState==FormWindowState.Minimized) WindowState=lastOpenState;
                iconic=false;
                ArrangeRestoredPage();
                Size prepared=ClientSize;
                Show();
                // Windows may move a maximized window to a different monitor.
                if(ClientSize!=prepared) ArrangeRestoredPage();
                PresentRestoredPage();
            }
            finally { restoringWindow=false; }
        }

        private void HideToTray()
        {
            password.UseSystemPasswordChar = true; reveal.Text = "显示";
            Hide();
            if (!isSelfTest) try { tray.ShowBalloonTip(1500, "澈知科技", "已最小化到托盘，程序仍在运行；双击图标可重新打开。", ToolTipIcon.Info); } catch { }
        }

        internal bool CheckAdaptiveLayoutForTest()
        {
            if(FormBorderStyle!=FormBorderStyle.Sizable || !ControlBox || !MinimizeBox || !MaximizeBox ||
                Region!=null || rail.Controls.OfType<Button>().Count()!=navigation.Length) return false;
            Console.WriteLine("WINDOW_NATIVE_CAPTION_PASS");
            using(var g=statusPill.CreateGraphics())
            {
                var shortBadge=statusPill.BadgeBounds(g,"已认证");
                var longBadge=statusPill.BadgeBounds(g,"等待天翼退出");
                if(shortBadge.Width>=longBadge.Width || shortBadge.Right!=longBadge.Right ||
                    !statusPill.ClientRectangle.Contains(longBadge)) return false;
                Console.WriteLine("STATUS_BADGE_PASS short="+shortBadge.Width+" long="+longBadge.Width);
            }
            if(navigation.Length!=7 || navigation[6].Text!="关于澈知") return false;
            if(railVersion.Visible && (navigation[6].Bottom>railFooter.Top || railFooter.Bottom!=rail.ClientSize.Height ||
                railVersion.Bottom>railFooter.Height || railFooter.Height-railVersion.Bottom>railVersion.Font.Height/2)) return false;
            foreach(int section in new[]{3,4,5,6})
            {
                navigation[section].PerformClick();
                Application.DoEvents();
                if(!detail.Visible || !navigation[section].Selected || home.Visible || scrollRoot.Visible) return false;
                Navigate(Workspace.Home);
            }
            foreach(var page in new[]{Workspace.Home,Workspace.Account,Workspace.Hotspot,Workspace.Home,Workspace.All})
            {
                Navigate(page); Application.DoEvents();
                if(page==Workspace.Home && (!mainAction.Visible || graph.Parent!=speedCard ||
                    connectionCard.Bottom>speedCard.Top || mainAction.Enabled!=(stop.Enabled || connect.Enabled))) return false;
                if(page==Workspace.Account && (!account.Visible || !password.Visible || prepare.Visible ||
                    connect.Visible || stop.Visible || save.Visible)) return false;
                if(page==Workspace.Hotspot && (!hotspot.Visible || !restore.Visible || account.Visible)) return false;
            }
            Size original = Size;
            var fonts = new Dictionary<Control, Font>();
            var enlarged = new List<Font>();
            string oldStatus = status.Text, oldConnect = connect.Text, oldStop = stop.Text;
            int oldChannel = channel.SelectedIndex;
            int cases = 0;
            try
            {
                RefreshAdaptiveLayout(); Application.DoEvents();
                if (!CheckLayoutBounds(mainLayout, "normal")) return false;
                foreach (Control c in Descendants(mainLayout))
                {
                    if (!(c is Label || c is Button || c is CheckBox || c is TextBox || c is ComboBox || c is StatusPill)) continue;
                    fonts[c] = c.Font;
                }
                float[] scales = { 1F, 1.25F, 1.5F, 2F };
                Size[] sizes = { MinimumSize, new Size(Math.Max(MinimumSize.Width, 620), Math.Max(MinimumSize.Height, 540)),
                    new Size(Math.Max(MinimumSize.Width, 820), Math.Max(MinimumSize.Height, 720)) };
                string[] messages = { "输入校园网账号和密码，点击“立即连接”即可。",
                    "正在等待接入校园网，请检查电脑的 Wi-Fi 或网线连接；如遇网络异常，可停止并重新连接。",
                    "系统服务正在切换。请不要关闭程序或重复连接，等待服务实际状态确认及事务记录保存完成后再重新选择操作。" };
                foreach (float scale in scales)
                {
                    foreach (var item in fonts)
                    {
                        var f = new Font(item.Value.FontFamily, item.Value.Size * scale, item.Value.Style);
                        enlarged.Add(f); item.Key.Font = f;
                    }
                    foreach (Size size in sizes)
                    {
                        Size = size;
                        for (int variant = 0; variant < messages.Length; variant++)
                        {
                            status.Text = messages[variant];
                            connect.Text = variant == 0 ? "立即连接" : "连接中…";
                            stop.Text = variant == 0 ? "停止认证" : variant == 1 ? "正在停止…" : "强制结束";
                            RefreshAdaptiveLayout(); Application.DoEvents();
                            string stage = "scale=" + scale.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                                " size=" + Size + " variant=" + variant;
                            if (!CheckLayoutBounds(mainLayout, stage) || !CheckTableOverlap(mainLayout, stage)) return false;
                            if (channel.Items.Count != 5 || channel.SelectedIndex != oldChannel)
                            { Console.WriteLine("UI_LAYOUT_CHANNEL_SELECTION_CHANGED " + stage); return false; }
                            cases++;
                        }
                    }
                }
                Console.WriteLine("UI_LAYOUT_MATRIX_PASS cases=" + cases + " font_scales=4 window_sizes=3 status_variants=3");
                Console.WriteLine("UI_LAYOUT_PASS");
                return true;
            }
            finally
            {
                foreach (var item in fonts) item.Key.Font = item.Value;
                foreach (Font font in enlarged) font.Dispose();
                status.Text = oldStatus; connect.Text = oldConnect; stop.Text = oldStop; Size = original;
                RefreshAdaptiveLayout(); Application.DoEvents();
            }
        }

        internal int CheckDynamicLayoutForTest(Action<string> capture, Action<string> trace = null)
        {
            var original = Bounds;
            int frames = 0;
            const int WM_ENTERSIZEMOVE = 0x0231, WM_EXITSIZEMOVE = 0x0232, WM_SYSCOMMAND = 0x0112;
            const int SC_MAXIMIZE = 0xf030, SC_RESTORE = 0xf120, SC_MINIMIZE = 0xf020;
            const uint SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
            try
            {
                foreach (int page in new[] { 0, 1, 2, 3, 4, 5, 6, 7 })
                {
                    if (page == 7) Navigate(Workspace.All); else navigation[page].PerformClick();
                    // Exercise the outer-window geometry used during a caption resize.
                    SendMessage(Handle, WM_ENTERSIZEMOVE, IntPtr.Zero, IntPtr.Zero);
                    try {
                        for (int frame = 0; frame <= 12; frame++)
                        {
                            int step = Math.Min(frame, 12 - frame);
                            if (!SetWindowPos(Handle, IntPtr.Zero, 0, 0, MinimumSize.Width + step * 53,
                                MinimumSize.Height + step * 34, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE))
                                throw new InvalidOperationException("Native resize request failed.");
                            // Inspect geometry before pumping the next message, as a
                            // normal WM_SIZE can be followed immediately by painting.
                            if (home.Visible && (connectionCard.Bottom > speedCard.Top || connectionCard.Right > home.ClientSize.Width))
                                throw new InvalidOperationException("Home resize frame has stale bounds.");
                            if (detail.Visible && (detail.Controls.Count != 2 || detail.Controls.Cast<Control>().Any(c => c.Width <= 0 || c.Height <= 0)))
                                throw new InvalidOperationException("Detail resize frame lost its body or heading.");
                            if (scrollRoot.Visible && (!CheckLayoutBounds(mainLayout, "dynamic", visibleOnly: true) || !CheckTableOverlap(mainLayout, "dynamic")))
                                throw new InvalidOperationException("Account and tool controls overlap during resize.");
                            if (frame == 3 && (page == 0 || page == 5 || page == 7)) capture("resize-page-" + page);
                            if (frame == 0 && detail.Visible) {
                                var body = detail.Controls.OfType<Form>().Single().Controls.OfType<FlowLayoutPanel>().First(c => c.AutoScroll);
                                var action = Descendants(body).OfType<Button>().LastOrDefault(c => c.Visible);
                                if (action != null) {
                                    body.ScrollControlIntoView(action);
                                    Rectangle control = body.RectangleToClient(action.RectangleToScreen(action.ClientRectangle));
                                    Rectangle viewport = body.ClientRectangle;
                                    viewport.Inflate(2, 2);
                                    if (!viewport.Contains(control)) throw new InvalidOperationException("Detail action is unreachable after resize.");
                                    body.AutoScrollPosition = Point.Empty;
                                }
                            }
                            Application.DoEvents();
                            frames++;
                        }
                    } finally { SendMessage(Handle, WM_EXITSIZEMOVE, IntPtr.Zero, IntPtr.Zero); }
                }
                navigation[0].PerformClick();
                Rectangle normal = Bounds;
                for (int cycle = 0; cycle < 3; cycle++) {
                    if (trace != null) trace("cycle-" + cycle + "-normal");
                    SendMessage(Handle, WM_SYSCOMMAND, (IntPtr)SC_MAXIMIZE, IntPtr.Zero);
                    Application.DoEvents();
                    if (trace != null) trace("cycle-" + cycle + "-maximized");
                    if (WindowState != FormWindowState.Maximized || RestoreBounds != normal)
                        throw new InvalidOperationException("Native maximize did not preserve normal bounds.");
                    SendMessage(Handle, WM_SYSCOMMAND, (IntPtr)SC_RESTORE, IntPtr.Zero);
                    Application.DoEvents();
                    if (trace != null) trace("cycle-" + cycle + "-restored");
                    if (WindowState != FormWindowState.Normal || Bounds != normal)
                        throw new InvalidOperationException("Repeated maximize/restore moved the window.");
                    SendMessage(Handle, WM_SYSCOMMAND, (IntPtr)SC_MINIMIZE, IntPtr.Zero);
                    if (WindowState != FormWindowState.Minimized) throw new InvalidOperationException("Native minimize did not take effect.");
                    ShowFromTray(); Application.DoEvents();
                    if (trace != null) trace("cycle-" + cycle + "-taskbar-restore");
                    if (WindowState != FormWindowState.Normal || Bounds != normal)
                        throw new InvalidOperationException("Minimize and restore changed normal bounds.");
                    Close();
                    if (Visible) throw new InvalidOperationException("The window did not hide to tray.");
                    ShowFromTray(); Application.DoEvents();
                    if (trace != null) trace("cycle-" + cycle + "-tray-reopen");
                    if (!Visible || Bounds != normal) throw new InvalidOperationException("Tray reopening changed normal bounds.");
                }
                return frames;
            }
            finally { WindowState = FormWindowState.Normal; Bounds = original; }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetGuiResources(IntPtr process, uint flags);

        private static int[] SampleUiResources(int cycle)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            using (Process self = Process.GetCurrentProcess())
            {
                int gdi = checked((int)GetGuiResources(self.Handle, 0));
                int user = checked((int)GetGuiResources(self.Handle, 1));
                int handles = self.HandleCount;
                Console.WriteLine("UI_RESOURCE_SAMPLE cycle=" + cycle + " gdi=" + gdi +
                    " user=" + user + " handles=" + handles + " private_bytes=" + self.PrivateMemorySize64);
                return new[] { gdi, user, handles };
            }
        }

        private async Task<bool> CheckScrollReachabilityForTestAsync(string stage)
        {
            // Scroll only through the existing native WinForms scroll container.
            // No control is clicked and no real network or service action is executed.
            var targets = new List<Control> { account, password, reveal, channel, remember, connect, stop, save, prepare,
                restore, hotspot, downloadRate, uploadRate, gatewayLatency, totals };
            targets.AddRange(Descendants(mainLayout).Where(c => c is LinkLabel));
            scrollRoot.AutoScrollPosition = Point.Empty;
            foreach (Control target in targets)
            {
                scrollRoot.ScrollControlIntoView(target);
                await FlushUiEventsForTest();
                Rectangle actual = scrollRoot.RectangleToClient(target.RectangleToScreen(target.ClientRectangle));
                Rectangle visible = scrollRoot.ClientRectangle;
                visible.Inflate(2, 2); // same rounding allowance as the existing layout checks
                if (!target.Visible || !visible.Contains(actual))
                {
                    Console.WriteLine("UI_SCROLL_UNREACHABLE " + stage + " control=" + target.GetType().Name +
                        " bounds=" + actual + " viewport=" + scrollRoot.ClientRectangle +
                        " scroll=" + scrollRoot.AutoScrollPosition);
                    return false;
                }
            }
            scrollRoot.AutoScrollPosition = Point.Empty;
            return targets.Count == 19;
        }

        internal async Task<bool> CheckUiStressForTestAsync()
        {
            Navigate(Workspace.All);
            if (!isSelfTest || InvokeRequired) return false;
            int thread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            const int warmup = 10, measured = 100;
            // Sample the same live window after warm-up; these budgets allow
            // bounded framework caching without accepting unbounded growth.
            int[] limits = { 32, 32, 64 };
            int[] warm = null, high = null, final = null;
            var original = new Dictionary<Control, Font>();
            var large = new Dictionary<Control, Font>();
            Size originalSize = Size;
            string originalStatus = status.Text;
            int originalChannel = channel.SelectedIndex;
            int scrollChecks = 0, trayCycles = 0;
            try
            {
                foreach (Control c in Descendants(mainLayout))
                {
                    if (!(c is Label || c is Button || c is CheckBox || c is TextBox || c is ComboBox || c is StatusPill)) continue;
                    original[c] = c.Font;
                    large[c] = new Font(c.Font.FontFamily, c.Font.Size * 2F, c.Font.Style);
                }
                account.Text = "offline-user"; password.Text = "offline-pass";
                remember.Checked = false;
                for (int cycle = 0; cycle < warmup + measured; cycle++)
                {
                    bool compact = cycle % 2 == 0;
                    foreach (var entry in original) entry.Key.Font = compact ? large[entry.Key] : entry.Value;
                    Size = compact ? MinimumSize : new Size(Math.Max(MinimumSize.Width, 820), Math.Max(MinimumSize.Height, 720));
                    channel.SelectedIndex = cycle % channel.Items.Count;
                    int selected = channel.SelectedIndex;
                    status.Text = compact ? "系统服务正在切换。请不要关闭程序或重复连接，等待服务实际状态确认及事务记录保存完成后再重新选择操作。" :
                        "输入校园网账号和密码，点击“立即连接”即可。";
                    if (cycle % 5 == 0)
                    {
                        password.UseSystemPasswordChar = false;
                        HideToTray();
                        await FlushUiEventsForTest();
                        if (Visible || !password.UseSystemPasswordChar) return false;
                        ShowFromTray();
                        trayCycles++;
                    }
                    RefreshAdaptiveLayout();
                    await FlushUiEventsForTest();
                    if (InvokeRequired || thread != System.Threading.Thread.CurrentThread.ManagedThreadId) return false;
                    string stage = "stress_cycle=" + cycle + " compact=" + compact;
                    if (!CheckLayoutBounds(mainLayout, stage) || !CheckTableOverlap(mainLayout, stage) ||
                        !Visible || channel.SelectedIndex != selected || channel.Items.Count != 5 ||
                        account.Text != "offline-user" || password.Text != "offline-pass" ||
                        state.Auth != ConnectionStates.AuthState.Idle || running != null || activeTask != null ||
                        !connect.Enabled || stop.Enabled || !prepare.Enabled || !restore.Enabled)
                    { Console.WriteLine("UI_STRESS_INVARIANT_FAIL " + stage); return false; }
                    if (compact)
                    {
                        if (!await CheckScrollReachabilityForTestAsync(stage)) return false;
                        scrollChecks += 19;
                    }
                    graph.Push(cycle % 11, cycle % 7);
                    // Exercise actual drawing, not only geometry. The bitmap is owned
                    // by this iteration and disposed before sampling.
                    using (var bitmap = new Bitmap(Math.Max(1, ClientSize.Width), Math.Max(1, ClientSize.Height)))
                        DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                    int progress = cycle + 1 - warmup;
                    if (progress == 0)
                    {
                        warm = SampleUiResources(0);
                        if (warm[0] <= 0 || warm[1] <= 0 || warm[2] <= 0) return false;
                        high = (int[])warm.Clone();
                    }
                    else if (progress > 0 && progress % 10 == 0)
                    {
                        final = SampleUiResources(progress);
                        for (int i = 0; i < high.Length; i++)
                        {
                            if (final[i] <= 0) return false;
                            high[i] = Math.Max(high[i], final[i]);
                            if (high[i] - warm[i] > limits[i])
                            { Console.WriteLine("UI_RESOURCE_GROWTH_FAIL metric=" + i + " warm=" + warm[i] + " high=" + high[i] + " budget=" + limits[i]); return false; }
                        }
                    }
                }
                if (final == null || scrollChecks != 1045 || trayCycles != 22) return false;
                Console.WriteLine("UI_SCROLL_PASS checks=" + scrollChecks + " compact_cycles=55");
                Console.WriteLine("UI_STRESS_PASS warmup=10 measured=100 tray_cycles=" + trayCycles +
                    " gdi_warm=" + warm[0] + " gdi_final=" + final[0] + " gdi_high=" + high[0] +
                    " user_warm=" + warm[1] + " user_final=" + final[1] + " user_high=" + high[1] +
                    " handles_warm=" + warm[2] + " handles_final=" + final[2] + " handles_high=" + high[2]);
                return true;
            }
            finally
            {
                foreach (var entry in original) entry.Key.Font = entry.Value;
                foreach (Font font in large.Values) font.Dispose();
                channel.SelectedIndex = originalChannel;
                account.Clear(); password.Clear();
                status.Text = originalStatus; Size = originalSize;
                scrollRoot.AutoScrollPosition = Point.Empty;
                RefreshAdaptiveLayout();
            }
        }

        private static bool CheckTableOverlap(Control parent, string stage)
        {
            foreach (Control c in Descendants(parent))
            {
                var table = c as TableLayoutPanel;
                if (table == null) continue;
                for (int i = 0; i < table.Controls.Count; i++)
                    for (int j = i + 1; j < table.Controls.Count; j++)
                    {
                        Control first = table.Controls[i], second = table.Controls[j];
                        if (!first.Visible || !second.Visible) continue;
                        Rectangle overlap = Rectangle.Intersect(first.Bounds, second.Bounds);
                        if (overlap.Width > 2 && overlap.Height > 2)
                        {
                            Console.WriteLine("UI_LAYOUT_OVERLAP " + stage + " " + first.GetType().Name + " " + second.GetType().Name);
                            return false;
                        }
                    }
            }
            return true;
        }

        private static IEnumerable<Control> Descendants(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                yield return child;
                foreach (Control descendant in Descendants(child)) yield return descendant;
            }
        }

        private bool CheckLayoutBounds(Control parent, string stage, bool visibleOnly = false)
        {
            using (Graphics g = CreateGraphics())
            {
                foreach (Control c in Descendants(parent))
                {
                    if (visibleOnly && !c.Visible) continue;
                    if (c.Width <= 0 || c.Height <= 0) { Console.WriteLine("UI_LAYOUT_EMPTY " + c.GetType().Name); return false; }
                    var label = c as Label;
                    if (label != null && label.Text.Length > 0)
                    {
                        int h = MeasureWrapped(g, label.Text, label.Font, Math.Max(1, label.ClientSize.Width - label.Padding.Horizontal));
                        if (h > label.ClientSize.Height + 2)
                        { Console.WriteLine("UI_LAYOUT_LABEL_CLIPPED " + stage + " " + label.Text + " " + h + "/" + label.Height + " width=" + label.Width); return false; }
                    }
                    var check = c as CheckBox;
                    if (check != null && check.Height < MeasureWrapped(g, check.Text, check.Font,
                        Math.Max(1, check.ClientSize.Width - (int)((check is PreferenceSwitch ? 62 : 28) * g.DpiX / 96F))))
                    { Console.WriteLine("UI_LAYOUT_CHECKBOX_CLIPPED"); return false; }
                    var button = c as ModernButton;
                    if (button != null && (MeasureLine(g, button.Text, button.Font).Width > button.ClientSize.Width || MeasureLine(g, button.Text, button.Font).Height > button.ClientSize.Height))
                    { Console.WriteLine("UI_LAYOUT_BUTTON_CLIPPED " + stage + " " + button.Text + " " + button.Size); return false; }
                    var input = c as TextBox;
                    if (input != null && input.Height < input.PreferredHeight)
                    { Console.WriteLine("UI_LAYOUT_INPUT_CLIPPED"); return false; }
                    var combo = c as ComboBox;
                    if (combo != null)
                    {
                        int textHeight = 0;
                        foreach (object item in combo.Items)
                            textHeight = Math.Max(textHeight, MeasureLine(g, combo.GetItemText(item), combo.Font).Height);
                        var adaptive = combo as AdaptiveDeviceCombo;
                        int nativeSelection = adaptive == null ? -1 : adaptive.ReadNativeItemHeight(-1);
                        int nativeList = adaptive == null ? -1 : adaptive.ReadNativeItemHeight(0);
                        if (combo.Height < combo.PreferredHeight || combo.ClientSize.Height < textHeight ||
                            combo.ItemHeight < textHeight || nativeSelection < textHeight || nativeList < textHeight)
                        {
                            Console.WriteLine("UI_LAYOUT_COMBO_CLIPPED " + stage +
                                " actual=" + combo.Height + " preferred=" + combo.PreferredHeight +
                                " itemHeight=" + combo.ItemHeight + " textHeight=" + textHeight +
                                " nativeSelection=" + nativeSelection + " nativeList=" + nativeList +
                                " client=" + combo.ClientSize + " font=" + combo.Font.Size +
                                " formatting=" + combo.FormattingEnabled + " dpi=" + g.DpiY);
                            return false;
                        }
                    }
                    var pill = c as StatusPill;
                    if (pill != null && (MeasureLine(g, "等待天翼退出", pill.Font).Width + (int)Math.Ceiling(30 * g.DpiX / 96F) > pill.ClientSize.Width ||
                        MeasureLine(g, "等待天翼退出", pill.Font).Height > pill.ClientSize.Height))
                    { Console.WriteLine("UI_LAYOUT_PILL_CLIPPED " + stage); return false; }
                    if (c.Parent != null && c.Parent != scrollRoot &&
                        (c.Left < -2 || c.Top < -2 || c.Right > c.Parent.ClientSize.Width + 2 || c.Bottom > c.Parent.ClientSize.Height + 2))
                    { Console.WriteLine("UI_LAYOUT_OUTSIDE " + stage + " " + c.GetType().Name + " child=" + c.Bounds + " parent=" + c.Parent.GetType().Name + " size=" + c.Parent.ClientSize); return false; }
                }
            }
            return true;
        }

        internal bool CheckOperationProjectionForTest()
        {
            bool ok = true;
            // Idle -> pending connect -> cancellation -> service ownership -> idle.
            Action<bool, bool, bool, string> check = delegate(bool allow, bool canStop, bool recover, string label) {
                RefreshOperationPermissions();
                ok &= connect.Enabled == allow && prepare.Enabled == allow && restore.Enabled == allow &&
                    stop.Enabled == canStop && trayStop.Enabled == canStop && trayRecover.Enabled == recover &&
                    stop.Text == label && trayStop.Text == label;
            };
            userStopped = false;
            check(true, false, true, "停止认证");
            connectCheckPending = true;
            check(false, true, false, "取消连接");
            serviceBusy = true;
            check(false, false, false, "停止认证");
            serviceBusy = false; userStopped = true;
            check(false, false, false, "停止认证");
            connectCheckPending = false;
            check(true, false, true, "停止认证");
            retryTimer.Start();
            check(false, true, false, "取消重试");
            retryTimer.Stop();
            check(true, false, true, "停止认证");
            Console.WriteLine(ok ? "UI_OPERATION_PASS" : "UI_OPERATION_FAIL");
            return ok;
        }

        internal bool CheckHandoffCancellationForTest()
        {
            // Exercise the actual asynchronous preflight with injected observations.
            // Never invoke authentication, elevation, or a real network operation.
            account.Text = "test-user"; password.Text = "test-password";
            activeTask = new AuthTask(account.Text, password.Text, 1, false);
            userStopped = false;
            int generation = ++taskGeneration;
            observeHandoff = delegate { return new HandoffObservation(ConnectionStates.ServiceState.Running, 1); };
            Task work = CheckAndStartAsync(generation);
            var clock = Stopwatch.StartNew();
            while (state.Handoff != ConnectionStates.HandoffState.WaitingForClient && !work.IsCompleted && clock.ElapsedMilliseconds < 3000)
            { Application.DoEvents(); System.Threading.Thread.Sleep(20); }
            bool ok = state.Handoff == ConnectionStates.HandoffState.WaitingForClient && !connect.Enabled && stop.Enabled;
            BeginStop();
            observeHandoff = delegate { return new HandoffObservation(ConnectionStates.ServiceState.Stopped, 0); };
            while (!work.IsCompleted && clock.ElapsedMilliseconds < 6000)
            { Application.DoEvents(); System.Threading.Thread.Sleep(20); }
            ok &= work.Status == TaskStatus.RanToCompletion && running == null && activeTask == null &&
                state.Auth == ConnectionStates.AuthState.Idle && state.Handoff == ConnectionStates.HandoffState.None &&
                connect.Enabled && !stop.Enabled && prepare.Enabled && restore.Enabled;
            observeHandoff = ObserveHandoff;
            Console.WriteLine(ok ? "HANDOFF_CANCEL_PASS" : "HANDOFF_CANCEL_FAIL");
            return ok;
        }

        internal bool CheckCredentialSaveOrderingForTest()
        {
            try
            {
                account.Text = "old-user"; password.Text = "old-password"; channel.SelectedIndex = 0;
                remember.Checked = true; rememberRevoked = false; savedAfterAuth = false;
                activeTask = new AuthTask(account.Text, password.Text, 1, true);
                account.Text = "new-user"; password.Text = "new-password";
                if (!SaveCredentials(false)) return false;
                SaveAfterAuth();
                var saved = credentials.Load();
                bool ok = saved != null && saved.Username == "new-user" && saved.Password == "new-password";
                // The commit guard must preserve the previous encrypted record on revocation.
                credentials.Save(DummyCredential(Path.GetDirectoryName(credentials.FilePath)), () => false);
                var preserved = credentials.Load();
                ok = ok && preserved!=null && preserved.Username=="new-user" && preserved.Password=="new-password";
                Console.WriteLine(ok ? "CREDENTIAL_ORDER_PASS" : "CREDENTIAL_ORDER_FAIL");
                return ok;
            }
            finally { activeTask = null; rememberRevoked = false; savedAfterAuth = false; }
        }

        private static Process StartOfflineStub()
        {
            return Process.Start(new ProcessStartInfo { FileName = Application.ExecutablePath,
                Arguments = "--self-test-stub", UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true });
        }

        private static bool PumpTaskForTest(Task task, int timeoutMs)
        {
            var clock = Stopwatch.StartNew();
            while (!task.IsCompleted && clock.ElapsedMilliseconds < timeoutMs)
            { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
            Application.DoEvents();
            return task.Status == TaskStatus.RanToCompletion;
        }

        internal bool CheckCoreEventLifecycleForTest()
        {
            Process stub = StartOfflineStub();
            if (stub == null) return false;
            try
            {
                running = stub; completedProcess = null;
                activeTask = new AuthTask("dummy-user", "dummy-pass", 1, false);
                userStopped = false; stopping = false; authFailureSeen = false; retryEligible = false;
                state.SetCore(ConnectionStates.CoreState.Running);
                SetAuthState(ConnectionStates.AuthState.Authenticating, "test", ToneInfo);
                OnCoreStatus(stub, "stop_accepted"); Application.DoEvents();
                bool ok = state.Auth == ConnectionStates.AuthState.Authenticating;
                OnCoreStatus(stub, "auth_ok"); Application.DoEvents();
                OnCoreStatus(stub, "network_online"); Application.DoEvents();
                OnCoreStatus(stub, "auth_ok"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.Authenticated &&
                    state.Network == ConnectionStates.NetworkState.InternetAvailable;
                OnCoreStatus(stub, "auth_failed"); Application.DoEvents();
                OnCoreStatus(stub, "network_online"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.Failed && state.Network == ConnectionStates.NetworkState.Unknown;
                BeginStop();
                ok &= userStopped && state.Auth == ConnectionStates.AuthState.LoggingOut;
                OnCoreStatus(stub, "auth_ok"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.LoggingOut;
                if (!stub.WaitForExit(5000)) return false;
                OnCoreExit(stub);
                OnCoreExit(stub);
                OnCoreStatus(stub, "network_online"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.Idle && state.Network == ConnectionStates.NetworkState.Unknown &&
                    activeTask == null && !retryTimer.Enabled && connect.Enabled && prepare.Enabled && restore.Enabled;
                Console.WriteLine(ok ? "CORE_LIFECYCLE_PASS" : "CORE_LIFECYCLE_FAIL");
                return ok;
            }
            finally
            {
                running = null; completedProcess = null;
                try { if (!stub.HasExited) { RequestStop(stub); if (!stub.WaitForExit(5000)) stub.Kill(); } } catch { }
                stub.Dispose();
            }
        }

        private Task FlushUiEventsForTest()
        {
            var done = new TaskCompletionSource<bool>();
            BeginInvoke((Action)delegate { done.SetResult(true); });
            return done.Task;
        }

        internal async Task<bool> CheckRepeatedApplicationLifecycleForTestAsync()
        {
            if (!isSelfTest || InvokeRequired) return false;
            int uiThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            ExtractCore();
            const int seed = 20261125, cycles = 100;
            var random = new Random(seed);
            var scenarios = new List<int>();
            // Exactly 20 of each scenario, shuffled deterministically.
            for (int i = 0; i < cycles; i++) scenarios.Add(i % 5);
            for (int i = scenarios.Count - 1; i > 0; i--)
            {
                int k = random.Next(i + 1), temp = scenarios[i]; scenarios[i] = scenarios[k]; scenarios[k] = temp;
            }
            Process previous = null;
            int completed = 0;
            offlineLifecycleProbe = true;
            try
            {
                remember.Checked = false;
                account.Text = "offline-user"; password.Text = "offline-pass"; channel.SelectedIndex = 0;
                for (int cycle = 0; cycle < cycles; cycle++)
                {
                    int scenario = scenarios[cycle];
                    observeHandoff = delegate { return new HandoffObservation(ConnectionStates.ServiceState.Stopped, 0); };
                    // Same awaited command as the actual click handler, not a second test-only implementation.
                    Task command = ConnectCommandAsync();
                    if (await Task.WhenAny(command, Task.Delay(5000)) != command)
                    { Console.WriteLine("APP_COMMAND_TIMEOUT cycle=" + cycle); return false; }
                    await command; // observe the original exception, if any
                    if (InvokeRequired || uiThread != System.Threading.Thread.CurrentThread.ManagedThreadId)
                        throw new InvalidOperationException("Lifecycle continuation left UI thread.");
                    var clock = Stopwatch.StartNew();
                    while (!offlineProbeReady && clock.ElapsedMilliseconds < 5000)
                    {
                        if (running == null || Object.ReferenceEquals(running, completedProcess) || running.HasExited) break;
                        await Task.Delay(10);
                    }
                    await FlushUiEventsForTest();
                    Process child = running;
                    if (connectCheckPending || !offlineProbeReady || child == null || Object.ReferenceEquals(child, completedProcess) ||
                        Object.ReferenceEquals(child, previous) || child.HasExited ||
                        state.Auth != ConnectionStates.AuthState.Authenticating || connect.Enabled || !stop.Enabled ||
                        prepare.Enabled || restore.Enabled || trayRecover.Enabled)
                    {
                        Console.WriteLine("APP_CYCLE_START_FAIL cycle=" + cycle + " scenario=" + scenario +
                            " pending=" + connectCheckPending + " ready=" + offlineProbeReady +
                            " missing=" + (child == null) + " completed=" + Object.ReferenceEquals(child, completedProcess) +
                            " previous=" + Object.ReferenceEquals(child, previous) + " exited=" + (child != null && child.HasExited) +
                            " code=" + (child != null && child.HasExited ? child.ExitCode : -999) +
                            " auth=" + state.Auth + " core=" + state.Core + " phase=" + CurrentPermissions().Phase +
                            " connect=" + connect.Enabled + " stop=" + stop.Enabled + " prepare=" + prepare.Enabled +
                            " restore=" + restore.Enabled + " recover=" + trayRecover.Enabled);
                        return false;
                    }
                    // The real probe never authenticates. The events below simulate the UI's
                    // validated protocol messages, not a successful network connection.
                    if (previous != null)
                    {
                        OnCoreStatus(previous, "auth_failed");
                        OnCoreStatus(previous, "network_online");
                        OnCoreExit(previous);
                        await FlushUiEventsForTest();
                        if (state.Auth != ConnectionStates.AuthState.Authenticating ||
                            state.Network != ConnectionStates.NetworkState.Unknown) return false;
                    }
                    string[] events;
                    ConnectionStates.AuthState expected;
                    ConnectionStates.NetworkState expectedNetwork;
                    switch (scenario)
                    {
                        case 0:
                            events = new[] { "auth_ok", "network_online", "auth_ok" };
                            expected = ConnectionStates.AuthState.Authenticated;
                            expectedNetwork = ConnectionStates.NetworkState.InternetAvailable;
                            break;
                        case 1:
                            events = new[] { "wait_network", "online", "network_required" };
                            expected = ConnectionStates.AuthState.WaitingForNetwork;
                            expectedNetwork = ConnectionStates.NetworkState.AuthenticationRequired;
                            break;
                        case 2:
                            events = new[] { "auth_failed", "network_online", "auth_ok" };
                            expected = ConnectionStates.AuthState.Failed;
                            expectedNetwork = ConnectionStates.NetworkState.Unknown;
                            break;
                        case 3:
                            events = new[] { "core_failed", "network_online", "auth_start", "network_retry_exhausted" };
                            expected = ConnectionStates.AuthState.Failed;
                            expectedNetwork = ConnectionStates.NetworkState.Unknown;
                            break;
                        default:
                            events = new[] { "auth_ok", "network_online", "network_retry_exhausted", "network_online" };
                            expected = ConnectionStates.AuthState.Failed;
                            expectedNetwork = ConnectionStates.NetworkState.Unknown;
                            break;
                    }
                    foreach (string token in events) OnCoreStatus(child, token);
                    await FlushUiEventsForTest();
                    if (state.Auth != expected || state.Network != expectedNetwork ||
                        (scenario == 2 && state.Failure != ConnectionStates.FailureKind.Authentication) ||
                        (scenario == 3 && (state.Failure != ConnectionStates.FailureKind.Runtime || retryEligible)) ||
                        (scenario == 4 && (state.Failure != ConnectionStates.FailureKind.Network || !retryEligible)))
                    { Console.WriteLine("APP_CYCLE_EVENT_FAIL cycle=" + cycle + " scenario=" + scenario + " auth=" + state.Auth + " network=" + state.Network); return false; }
                    if (scenario == 0)
                    {
                        // A power notification invalidates already queued positive network evidence.
                        OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Suspend));
                        OnCoreStatus(child, "network_online");
                        await FlushUiEventsForTest();
                        if (!powerSuspended || state.Auth != ConnectionStates.AuthState.Authenticated ||
                            state.Network != ConnectionStates.NetworkState.Unknown || !Object.ReferenceEquals(running, child) || retryTimer.Enabled)
                            return false;
                        OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Resume));
                        await FlushUiEventsForTest();
                        if (powerSuspended || state.Network != ConnectionStates.NetworkState.Unknown || !Object.ReferenceEquals(running, child))
                            return false;
                        OnCoreStatus(child, "network_online");
                        await FlushUiEventsForTest();
                        if (state.Network != ConnectionStates.NetworkState.InternetAvailable) return false;

                        int generationBeforeNetwork = taskGeneration;
                        // Queue a positive event first, then invalidate it with actual callback entry points.
                        OnCoreStatus(child, "network_online");
                        for (int burst = 0; burst < 16; burst++)
                        {
                            OnNetworkAddressChanged(this, EventArgs.Empty);
                            OnNetworkAvailabilityChanged(this, null);
                        }
                        await FlushUiEventsForTest();
                        if (networkChangeQueued != 0 || state.Network != ConnectionStates.NetworkState.Unknown ||
                            state.Auth != ConnectionStates.AuthState.Authenticated || !Object.ReferenceEquals(child, running) ||
                            taskGeneration != generationBeforeNetwork || retryTimer.Enabled) return false;
                        OnCoreStatus(child, "network_online");
                        await FlushUiEventsForTest();
                        if (state.Network != ConnectionStates.NetworkState.InternetAvailable) return false;
                        long stamp = lastNetworkEvidence;
                        ExpireNetworkEvidence(stamp + NetworkEvidenceTtlMs - 1);
                        if (state.Network != ConnectionStates.NetworkState.InternetAvailable) return false;
                        ExpireNetworkEvidence(stamp + NetworkEvidenceTtlMs);
                        if (state.Network != ConnectionStates.NetworkState.Unknown ||
                            state.Auth != ConnectionStates.AuthState.Authenticated || retryTimer.Enabled) return false;
                    }
                    StopClicked(stop, EventArgs.Empty);
                    OnCoreStatus(child, "auth_ok"); OnCoreStatus(child, "network_online");
                    // Exercise the real process Exited callback and reader drain, not a synthetic exit.
                    clock.Restart();
                    while (!Object.ReferenceEquals(completedProcess, child) && clock.ElapsedMilliseconds < 10000)
                        await Task.Delay(10);
                    await FlushUiEventsForTest();
                    if (!Object.ReferenceEquals(completedProcess, child) || !child.HasExited || child.ExitCode != 0 ||
                        !lastCoreReadersDrained || !offlineProbeStopAccepted ||
                        state.Auth != ConnectionStates.AuthState.Idle || state.Network != ConnectionStates.NetworkState.Unknown ||
                        activeTask != null || retryTimer.Enabled || stopping || !connect.Enabled || !prepare.Enabled ||
                        !restore.Enabled || stop.Enabled || trayStop.Enabled || !trayRecover.Enabled)
                    {
                        Console.WriteLine("APP_CYCLE_STOP_FAIL cycle=" + cycle + " scenario=" + scenario +
                            " drain=" + lastCoreReadersDrained + " ack=" + offlineProbeStopAccepted +
                            " exited=" + child.HasExited + " auth=" + state.Auth + " network=" + state.Network +
                            " phase=" + CurrentPermissions().Phase + " retry=" + retryTimer.Enabled);
                        return false;
                    }
                    previous = child;
                    completed++;
                    if (completed % 20 == 0) Console.WriteLine("APP_LIFECYCLE_PROGRESS=" + completed);
                }
                Console.WriteLine("APP_LIFECYCLE_PASS cycles=" + completed + " seed=" + seed + " ready_ack_drain=100");
                if (!await CheckPowerCancellationForTestAsync()) return false;
                Console.WriteLine("POWER_TRANSITION_PASS active_cycles=20 pending_connect=1 pending_service=1 idle=1");
                if (!await CheckPowerRetryForTestAsync()) return false;
                Console.WriteLine("POWER_RETRY_PASS paused_retry=1 suspended_failure=1 duplicate_resume=1 stop=1 unknown_failure=1");
                if (!await CheckNetworkObservationRaceForTestAsync()) return false;
                Console.WriteLine("NETWORK_CHANGE_PASS active_cycles=20 burst_per_cycle=32 expiry_boundaries=40 service_wait=1 stale_idle=1");
                return true;
            }
            finally
            {
                offlineLifecycleProbe = false; observeHandoff = ObserveHandoff;
                userStopped = true; taskGeneration++; retryTimer.Stop(); activeTask = null;
                if (running != null)
                {
                    Process owned = running;
                    running = null; completedProcess = null;
                    ReapOfflineOrFailedCore(owned);
                }
            }
        }

        private async Task<bool> CheckPowerCancellationForTestAsync()
        {
            if (!isSelfTest) return false;
            // Both paths remain offline: the observation keeps the real service action
            // in its waiting phase and cannot reach an elevation prompt.
            observeHandoff = delegate { return new HandoffObservation(ConnectionStates.ServiceState.Running, 1); };
            Task connectWork = ConnectCommandAsync();
            var clock = Stopwatch.StartNew();
            while (state.Handoff != ConnectionStates.HandoffState.WaitingForClient && !connectWork.IsCompleted &&
                clock.ElapsedMilliseconds < 3000) await Task.Delay(10);
            if (!connectCheckPending || state.Handoff != ConnectionStates.HandoffState.WaitingForClient) return false;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Suspend));
            await FlushUiEventsForTest();
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Resume));
            await FlushUiEventsForTest();
            if (await Task.WhenAny(connectWork, Task.Delay(5000)) != connectWork) return false;
            await connectWork;
            if (connectCheckPending || activeTask != null || retryTimer.Enabled || !connect.Enabled ||
                state.Auth != ConnectionStates.AuthState.Idle) return false;

            Task<bool> serviceWork = RunServiceAction(true);
            clock.Restart();
            while (state.Handoff != ConnectionStates.HandoffState.WaitingForClient && !serviceWork.IsCompleted &&
                clock.ElapsedMilliseconds < 3000) await Task.Delay(10);
            if (!serviceBusy || state.Handoff != ConnectionStates.HandoffState.WaitingForClient) return false;
            int serviceGeneration = taskGeneration;
            OnNetworkAddressChanged(this, EventArgs.Empty);
            await FlushUiEventsForTest();
            if (!serviceBusy || taskGeneration != serviceGeneration || serviceWork.IsCompleted ||
                connect.Enabled || prepare.Enabled || restore.Enabled) return false;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Suspend));
            await FlushUiEventsForTest();
            if (!serviceBusy || connect.Enabled || prepare.Enabled || restore.Enabled) return false;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Resume));
            await FlushUiEventsForTest();
            if (await Task.WhenAny(serviceWork, Task.Delay(5000)) != serviceWork || await serviceWork) return false;
            if (serviceBusy || activeTask != null || !connect.Enabled || pendingServiceChild != null) return false;
            Process previous = running;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Suspend));
            await FlushUiEventsForTest();
            if (connect.Enabled || prepare.Enabled || restore.Enabled || stop.Enabled) return false;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Resume));
            await FlushUiEventsForTest();
            return !powerSuspended && Object.ReferenceEquals(previous, running) && activeTask == null &&
                !retryTimer.Enabled && connect.Enabled && !stop.Enabled;
        }

        private async Task<bool> CheckPowerRetryForTestAsync()
        {
            var task = new AuthTask("dummy-user", "dummy-pass", 1, false);
            try
            {
                userStopped = false;
                authFailureSeen = false;
                retryEligible = true;
                autoRetryCount = 0;
                activeTask = task;
                SetAuthState(ConnectionStates.AuthState.Authenticating, "", ToneInfo);
                SetAuthState(ConnectionStates.AuthState.Failed, "", ToneWarn);
                ScheduleAutoRetry();
                if (!retryTimer.Enabled || autoRetryCount != 1) return false;

                await ApplyPowerTransitionAsync(true);
                if (retryTimer.Enabled || !Object.ReferenceEquals(activeTask, task) || userStopped) return false;
                await ApplyPowerTransitionAsync(false);
                await ApplyPowerTransitionAsync(false);
                if (!retryTimer.Enabled || retryTimer.Interval != 10000 || autoRetryCount != 1) return false;
                BeginStop();
                if (activeTask != null || retryTimer.Enabled || !userStopped) return false;

                userStopped = false;
                activeTask = task;
                SetAuthState(ConnectionStates.AuthState.Authenticating, "", ToneInfo);
                await ApplyPowerTransitionAsync(true);
                SetAuthState(ConnectionStates.AuthState.Failed, "", ToneWarn);
                ScheduleAutoRetry();
                if (retryTimer.Enabled || autoRetryCount != 2 || !Object.ReferenceEquals(activeTask, task)) return false;
                await ApplyPowerTransitionAsync(false);
                if (!retryTimer.Enabled || retryTimer.Interval != 40000 || autoRetryCount != 2) return false;
                BeginStop();

                userStopped = false;
                retryEligible = false;
                activeTask = task;
                await ApplyPowerTransitionAsync(true);
                ScheduleAutoRetry();
                await ApplyPowerTransitionAsync(false);
                return !retryTimer.Enabled && activeTask == null && autoRetryCount == 2;
            }
            finally
            {
                retryTimer.Stop(); activeTask = null; autoRetryCount = 0; retryEligible = false;
                powerSuspended = false;
                state.TrySetAuth(ConnectionStates.AuthState.Idle, "offline power test cleanup");
                RefreshOperationPermissions();
            }
        }

        private async Task<bool> CheckNetworkObservationRaceForTestAsync()
        {
            // Deterministically delay the idle observation across an interface change.
            if (!isSelfTest || !CurrentPermissions().CanConnect) return false;
            // Task gates have no disposable handles that could be closed while
            // the observer is still using them. Keep cleanup C# 5 compatible.
            var entered = new TaskCompletionSource<bool>();
            var release = new TaskCompletionSource<bool>();
            state.SetService(ConnectionStates.ServiceState.Stopped);
            observeHandoff = delegate {
                entered.TrySetResult(true);
                if (!release.Task.Wait(5000)) throw new System.TimeoutException();
                return new HandoffObservation(ConnectionStates.ServiceState.Running, 1);
            };
            try
            {
                Task work = RunPreConnectCheckAsync(false, true);
                bool enteredInTime = false;
                try
                {
                    enteredInTime = await Task.WhenAny(entered.Task, Task.Delay(3000)) == entered.Task;
                    if (enteredInTime)
                    {
                        OnNetworkAddressChanged(this, EventArgs.Empty);
                        await FlushUiEventsForTest();
                    }
                }
                finally
                {
                    // Signal on every path. Awaiting in finally is unsupported
                    // by the .NET Framework C# 5 compiler used by this project.
                    release.TrySetResult(true);
                }
                if (await Task.WhenAny(work, Task.Delay(5000)) != work)
                {
                    Console.WriteLine("NETWORK_OBSERVATION_TIMEOUT");
                    return false;
                }
                await work;
                if (!enteredInTime || state.Service != ConnectionStates.ServiceState.Stopped ||
                    lastIdleObservation != null || checkingBlocked)
                {
                    Console.WriteLine("NETWORK_STALE_OBSERVATION_FAIL entered=" + enteredInTime +
                        " service=" + state.Service + " cached=" + (lastIdleObservation != null) + " busy=" + checkingBlocked);
                    return false;
                }
                observeHandoff = delegate { return new HandoffObservation(ConnectionStates.ServiceState.Running, 1); };
                await RunPreConnectCheckAsync(false, true);
                bool ok = state.Service == ConnectionStates.ServiceState.Running && lastIdleObservation != null &&
                    !checkingBlocked && CurrentPermissions().CanConnect;
                if (!ok) Console.WriteLine("NETWORK_FRESH_OBSERVATION_FAIL service=" + state.Service +
                    " cached=" + (lastIdleObservation != null) + " busy=" + checkingBlocked);
                return ok;
            }
            finally
            {
                release.TrySetResult(true);
                observeHandoff = ObserveHandoff;
            }
        }

        internal bool CheckServiceRecoveryForTest(string dir)
        {
            string path = Path.Combine(dir, "service-test-" + Guid.NewGuid().ToString("N") + ".json");
            Process stub = StartOfflineStub();
            if (stub == null) return false;
            try
            {
                var journal = ServiceJournal.Load(path);
                journal.Begin("prepare", "Running");
                // Inject the same ownership transfer state as a timed-out helper.
                pendingServiceChild = stub; pendingServiceJournal = journal; serviceBusy = true;
                RefreshOperationPermissions();
                readServiceState = delegate { return "StopPending"; };
                if (!PumpTaskForTest(PollTimedOutServiceAsync(), 3000) || !serviceBusy) return false;
                Task<bool> conflicting = RunServiceAction(false);
                if (!PumpTaskForTest(conflicting, 3000) || conflicting.Result) return false;
                if (!RequestStop(stub) || !stub.WaitForExit(5000)) return false;
                if (!PumpTaskForTest(PollTimedOutServiceAsync(), 3000) || !serviceBusy || !ServiceJournal.Load(path).HasPending) return false;
                readServiceState = delegate { return "Stopped"; };
                using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (!PumpTaskForTest(PollTimedOutServiceAsync(), 3000) || !serviceBusy || !journal.HasPending) return false;
                }
                if (!PumpTaskForTest(PollTimedOutServiceAsync(), 3000)) return false;
                bool ok = !serviceBusy && pendingServiceChild == null && !ServiceJournal.Load(path).HasPending &&
                    connect.Enabled && prepare.Enabled && restore.Enabled && running == null && activeTask == null &&
                    ServiceJournal.Load(path).Result == "failed:unknown" && !ServiceJournal.Load(path).HasConfirmedOutcome;
                Console.WriteLine(ok ? "SERVICE_RECOVERY_PASS" : "SERVICE_RECOVERY_FAIL");
                return ok;
            }
            finally
            {
                if (Object.ReferenceEquals(pendingServiceChild, stub))
                {
                    pendingServiceChild = null; pendingServiceJournal = null; serviceBusy = false;
                    try { if (!stub.HasExited) { RequestStop(stub); if (!stub.WaitForExit(5000)) stub.Kill(); } } catch { }
                    stub.Dispose();
                }
                readServiceState = CurrentServiceState;
                try { File.Delete(path); File.Delete(path + ".lock"); } catch { }
            }
        }

#if CHEZHI_LICENSED && CHEZHI_LICENSED_TEST
        private Action<string> licenseClickProbe;

        private bool CheckLicensePageForTest()
        {
            bool previousStopped = userStopped;
            userStopped = false;
            connectCheckPending = true;
            RefreshOperationPermissions();
            navigation[4].PerformClick();
            string observed = null;
            licenseClickProbe = delegate(string action) { observed = action; };
            try
            {
                string[] captions = { "更换卡密", "清除卡密", "导出申请", "导入文件", "检查授权", "核对卡密" };
                string[] expected = { "replace", "forget", "offline0", "offline1", "offline2", "offline3" };
                if (trayLicenseReplace.Enabled || trayLicenseForget.Enabled) return false;
                foreach (string caption in captions)
                {
                    Descendants(detail).OfType<Button>().Single(b => b.Text == caption).PerformClick();
                    if (observed != "confirm:" + caption || userStopped || !navigation[4].Selected) return false;
                }
                connectCheckPending = false;
                RefreshOperationPermissions();
                for (int i = 0; i < captions.Length; i++)
                {
                    var button = Descendants(detail).OfType<Button>().Single(b => b.Text == captions[i]);
                    observed = null;
                    button.PerformClick();
                    if (observed != expected[i] || !detail.Visible || !navigation[4].Selected || home.Visible)
                        return false;
                }
                return true;
            }
            finally
            {
                licenseClickProbe = null;
                connectCheckPending = false;
                userStopped = previousStopped;
                RefreshOperationPermissions();
                Navigate(Workspace.Home);
            }
        }

        internal bool CheckLicensedBoundaryForTest()
        {
            if (!isSelfTest || licenseGate.Allowed || licenseGate.Busy ||
                !CurrentPermissions().CanSwitch || !restore.Enabled) return false;
            if (!LicenseManagementContextValid()) return false;
            if (!CheckLicensePageForTest() || refreshLicensePage != null) return false;
            licenseManagementPending = true;
            RefreshOperationPermissions();
            if (connect.Enabled || prepare.Enabled || !restore.Enabled ||
                trayLicenseReplace.Enabled || trayLicenseForget.Enabled) return false;
            if (!PumpTaskForTest(ConnectCommandAsync(), 3000) || activeTask != null || running != null) return false;
            licenseManagementPending = false;
            RefreshOperationPermissions();
            if (!trayLicenseReplace.Enabled || !trayLicenseForget.Enabled) return false;
            powerSuspended = true;
            if (LicenseManagementContextValid()) return false;
            RefreshOperationPermissions();
            if (trayLicenseReplace.Enabled || trayLicenseForget.Enabled) return false;
            powerSuspended = false;
            RefreshOperationPermissions();
            activeTask = new AuthTask("dummy-user", "dummy-pass", 1, false);
            userStopped = false;
            bool denied = false;
            try { StartAuthProcess(); }
            catch (InvalidOperationException ex) { denied = ex.Message == LicenseRequiredMessage; }
            if (!denied || running != null || corePath != null) return false;
            // Real stop/cancel path must work without licensing.
            connectCheckPending = true;
            RefreshOperationPermissions();
            if (!stop.Enabled) return false;
            BeginStop();
            connectCheckPending = false;
            RefreshOperationPermissions();
            if (!userStopped || activeTask != null || running != null || !restore.Enabled || licenseGate.Allowed)
                return false;
            // Closing to tray must not dispose the form or start a process.
            Close(); Application.DoEvents();
            if (Visible || IsDisposed || running != null) return false;
            ShowFromTray(); Application.DoEvents();
            return Visible && !licenseGate.Allowed && restore.Enabled;
        }
#endif

#if CHEZHI_LICENSED && CHEZHI_LICENSE_UI_TEST
        // Real MainWindow, real gate and signed loopback authorization;
        // retain the existing self-test prohibition on actual authentication.
        private void RequireFixture(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
        }
#if NATIVE_CORE_UPGRADE_FIXTURE
        internal async Task<bool> CheckInstalledUpdateWindowFixture()
        {
            return isSelfTest && loadedCredential && !licenseGate.Allowed &&
                await licenseGate.VerifyAsync(this, false) && licenseGate.Allowed &&
                licenseGate.FixtureDialogCount == 0 && CheckNativeCoreUpdateRefusalForTest();
        }
#endif
        internal async Task CheckOnlineLicenseForTest(string card)
        {
            RequireFixture(isSelfTest && !licenseGate.Allowed && running == null && corePath == null,
                "main window initial state");
            licenseGate.FixtureCard = card;
            licenseGate.FixtureRemember = true;
            RequireFixture(await RunAuthorizationEntryAsync(true) && licenseGate.Allowed && !authorizationLocked &&
                licenseGate.FixtureDialogCount == 1 && licenseGate.FixtureDefaultRemember,
                "main window startup authorization and default remember");
            int startupDialogs = licenseGate.FixtureDialogCount;
            RequireFixture(await RunAuthorizationEntryAsync(true) && licenseGate.Allowed &&
                licenseGate.FixtureDialogCount == startupDialogs && !authorizationLocked,
                "startup silent recheck displayed a second activation dialog");
            activeTask = new AuthTask("dummy-user", "dummy-pass", 1, false);
            userStopped = false;
            bool offlineDenied = false;
            try { StartAuthProcess(); }
            catch (InvalidOperationException ex) { offlineDenied = ex.Message == "Offline test cannot authenticate."; }
            RequireFixture(offlineDenied && running == null && corePath == null,
                "positive authorization did not reach offline safety boundary");
            connectCheckPending = true;
            RefreshOperationPermissions();
            RequireFixture(stop.Enabled, "cancel not available");
            BeginStop();
            connectCheckPending = false;
            RefreshOperationPermissions();
            RequireFixture(!licenseGate.Allowed && userStopped && activeTask == null && restore.Enabled,
                "main window cancellation failed to invalidate authorization");
            activeTask = new AuthTask("dummy-user", "dummy-pass", 1, false);
            userStopped = false;
            bool denied = false;
            try { StartAuthProcess(); }
            catch (InvalidOperationException ex) { denied = ex.Message == LicenseRequiredMessage; }
            RequireFixture(denied && running == null && corePath == null,
                "invalidated main window admission");
            activeTask = null;
            RequireFixture(await licenseGate.VerifyAsync(this, false) && licenseGate.Allowed,
                "main window fresh online verification");
            await ApplyPowerTransitionAsync(true);
            RequireFixture(!licenseGate.Allowed && powerSuspended && !connect.Enabled,
                "main window suspend did not invalidate");
            await ApplyPowerTransitionAsync(false);
            RequireFixture(!licenseGate.Allowed && !powerSuspended && restore.Enabled,
                "main window resume restored stale authorization");
            RequireFixture(await licenseGate.VerifyAsync(this, false) && licenseGate.Allowed,
                "main window verification after resume");
            Close();
            RequireFixture(!Visible && !IsDisposed && licenseGate.Allowed && running == null,
                "tray close changed authorized idle context");
            ShowFromTray();
            RequireFixture(Visible && licenseGate.Allowed, "tray reopen lost authorized idle context");
            Console.WriteLine("PASS real MainWindow authorization, offline safety boundary, stop invalidation, suspend/resume and tray");
            licenseGate.FixtureCard = "AAAAA-AAAAA-AAAAA-AAAAA-AAAAA";
            RequireFixture(!await licenseGate.VerifyAsync(this, true, true) && licenseGate.RequiresReactivation,
                "fixture authoritative denial missing");
            licenseGate.FixtureCancel = true;
            // Pending retry is canceled before entering activation; no
            // actual campus authentication in this hosted fixture.
            activeTask = new AuthTask("dummy-user", "dummy-pass", 1, false);
            userStopped = false;
            await HandleAuthorizationRejectionAsync();
            RequireFixture(userStopped && activeTask == null && !retryTimer.Enabled &&
                !authorizationLocked && licenseGate.RequiresReactivation,
                "denial did not cancel scheduled connection");
            await HandleAuthorizationRejectionAsync();
            RequireFixture(authorizationLocked && !prepare.Enabled &&
                restore.Enabled && connect.Text == "激活软件" && !licenseGate.Allowed,
                "denied authorization did not enter recovery-only mode");
            string recoveryStatus = status.Text;
            var priorObserver = observeHandoff;
            try
            {
                observeHandoff = delegate { return new HandoffObservation(ConnectionStates.ServiceState.Running, 1); };
                await RunPreConnectCheckAsync(false);
                await RunPreConnectCheckAsync(false, true);
                RequireFixture(status.Text == recoveryStatus && connect.Text == "激活软件" && restore.Enabled,
                    "campus network checks replaced the authorization recovery status");
            }
            finally { observeHandoff = priorObserver; }
            Console.WriteLine("PASS authoritative denial returned to activation, cancellation kept recovery-only access");
        }
        internal async Task CheckSavedStartupAuthorizationForTest()
        {
            int attempts = 0;
            licenseGate.FixtureUntrustedResponses = 1;
            licenseGate.FixtureAfterDispatch = delegate { attempts++; };
            try
            {
                RequireFixture(await RunAuthorizationEntryAsync(true) && licenseGate.Allowed &&
                    licenseGate.FixtureDialogCount == 0 && !authorizationLocked && connect.Text == "立即连接" && attempts == 2 &&
                    licenseGate.FixtureUntrustedResponses == 0,
                    "fresh MainWindow did not retry one untrusted response with the saved card");
            }
            finally { licenseGate.FixtureAfterDispatch = null; }
            Console.WriteLine("PASS fresh MainWindow reused verified DPAPI card and retried once without activation dialog");
            licenseGate.FixtureAutomaticLease = true;
            licenseGate.FixtureUntrustedResponses = 1;
            RequireFixture(!await licenseGate.VerifyAsync(this, false) && !licenseGate.Allowed &&
                licenseGate.Message.Contains("L13"), "failed lease response granted access or lost its diagnostic");
            RequireFixture(licenseGate.DeferFailedAutomaticLease() &&
                await licenseGate.VerifyAsync(this, false, allowAutomaticLease: false) &&
                licenseGate.Allowed && licenseGate.Message.Contains("暂未取得离线授权") &&
                licenseGate.FixtureDialogCount == 0,
                "explicit retry did not obtain a new independent online result or overstated offline status");
            Console.WriteLine("PASS failed automatic lease stayed blocked until explicit independent online verification");
        }

        internal async Task CheckSavedStartupAutomaticRecoveryForTest()
        {
            licenseGate.FixtureSavedRecoveryDue();
            await RecheckLicenseEvidenceAsync();
            RequireFixture(!authorizationLocked && licenseGate.Allowed && running == null && corePath == null &&
                connect.Text == "立即连接" && licenseGate.FixtureDialogCount == 0,
                "timer did not restore the verified window without dialog or automatic connection");
            Console.WriteLine("PASS saved-card startup window recovered when the endpoint returned without an interface change");
        }

        internal async Task CheckSavedStartupWithoutNetworkForTest()
        {
            licenseGate.FixtureCancel = true;
            RequireFixture(!await RunAuthorizationEntryAsync(true) && !licenseGate.Allowed && authorizationLocked &&
                licenseGate.FixtureDialogCount == 0 && !prepare.Enabled && restore.Enabled &&
                connect.Text == "重新核验授权" && status.Text.Contains("当前卡密"),
                "saved card was replaced or protected operations were exposed during a transport outage");
            Console.WriteLine("PASS saved card survived startup outage without activation dialog or offline admission");
        }
#endif

        internal bool CheckDisposedResourcesForTest()
        {
            return IsDisposed && resourcesDisposed && !timer.Enabled && !animTimer.Enabled &&
                !retryTimer.Enabled && !evidenceTimer.Enabled && !metricsTimer.Enabled &&
                !addressEventsSubscribed && !availabilityEventsSubscribed;
        }

        internal bool CheckTrayAndSaveForTest()
        {
            Navigate(Workspace.Account);
            SavedCredential dummy = DummyCredential(Path.GetDirectoryName(credentials.FilePath));
            if (!password.UseSystemPasswordChar || reveal.Text != "显示") return false;
            account.Text = dummy.Username; password.Text = dummy.Password; channel.SelectedIndex = dummy.Channel - 1;
            reveal.PerformClick();
            if (password.UseSystemPasswordChar || reveal.Text != "隐藏") return false;
            if (!SaveCredentials(false)) return false;
            var info = new ProcessStartInfo { FileName = Application.ExecutablePath, Arguments = "--self-test-stub", UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
            Process stub = null;
            try
            {
                stub = Process.Start(info);
                if (stub == null) return false;
                running = stub;
                Close(); Application.DoEvents();
                if (Visible || IsDisposed || !tray.Visible || stub.HasExited || !password.UseSystemPasswordChar || reveal.Text != "显示") return false;
                ShowFromTray(); Application.DoEvents();
                if (!Visible || !tray.Visible || stub.HasExited) return false;
                if (!RequestStop(stub) || !stub.WaitForExit(5000) || stub.ExitCode != 0) return false;
                running = null;
                trayMenu.Items[trayMenu.Items.Count - 1].PerformClick(); Application.DoEvents();
                return IsDisposed;
            }
            finally
            {
                running = null;
                if (stub != null)
                {
                    try { if (!stub.HasExited) { RequestStop(stub); if (!stub.WaitForExit(5000)) stub.Kill(); } } catch { }
                    stub.Dispose();
                }
            }
        }

        internal bool CheckCredentialReloadForTest()
        {
            SavedCredential dummy = DummyCredential(Path.GetDirectoryName(credentials.FilePath));
            bool ok = loadedCredential && account.Text == dummy.Username && password.Text == dummy.Password &&
                channel.SelectedIndex + 1 == dummy.Channel && password.UseSystemPasswordChar && reveal.Text == "显示";
            exitRequested = true; Close(); Application.DoEvents();
            return ok && IsDisposed;
        }

        // P10/A06 崩溃注入验证：以 --ephemeral-crash 钩子启动（发 WAIT_NETWORK 后非零退出），
        // 断言 OnCoreExit 将其判定为崩溃并调度了有界自动重试（第 1/2 次、10 秒档）。
        // 全程离线，无任何网络探测与真实认证。
        internal bool CheckAutoRetryForTest()
        {
            ExtractCore(); // 本测试要真实启动核心（--self-test-ui 主入口不预释放核心）
            account.Text = "retry-user"; password.Text = "retry-pass";
            userStopped = false; runSawProgress = false; authFailureSeen = false; autoRetryCount = 0;
            activeTask = new AuthTask(account.Text, password.Text, channel.SelectedIndex + 1, false);
            StartAuthProcess("--ephemeral-crash");
            if (running == null) return false;
            for (int i = 0; i < 80 && !running.HasExited; i++) { System.Threading.Thread.Sleep(100); Application.DoEvents(); }
            if (!running.HasExited) { userStopped = true; retryTimer.Stop(); return false; }
            // 泵消息让 Exited 回调（BeginInvoke）落地并执行 OnCoreExit → ScheduleAutoRetry
            for (int i = 0; i < 10; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(50); }
            bool ok = autoRetryCount == 1 && retryTimer.Enabled && state.Auth == ConnectionStates.AuthState.RetryScheduled &&
                !connect.Enabled && !prepare.Enabled && !restore.Enabled && stop.Enabled;
            account.Text = "edited-user";
            ok &= activeTask != null && activeTask.Username == "retry-user";
            // 清理：取消重试，模拟用户停止（不变量验证：停止后重试被取消）
            StopClicked(stop, EventArgs.Empty);
            ok &= userStopped && !retryTimer.Enabled && activeTask == null && state.Auth == ConnectionStates.AuthState.Idle;
            RetryTimerTick(null, EventArgs.Empty);
            ok &= running != null && running.HasExited;
            try { if (running != null) { running.Dispose(); running = null; } } catch { }
            exitRequested = true; Close(); Application.DoEvents();
            return ok && IsDisposed && !retryTimer.Enabled;
        }

        private bool SaveCredentials(bool announce)
        {
            if (!isSelfTest) throw new InvalidOperationException();
            Task<bool> op = SaveCredentialsAsync(announce);
            return PumpTaskForTest(op, 5000) && op.Result;
        }

        private async Task<bool> SaveCredentialsAsync(bool announce)
        {
            if (account.Text.Length == 0 || password.Text.Length == 0)
            {
                SetStatus("请输入校园网账号和密码。", ToneWarn);
                if (announce && !isSelfTest) DialogUI.Show(this, status.Text, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            if (credentials == null)
            {
                SetStatus("无法访问 Windows 用户配置目录，未保存账号。", ToneFail);
                if (announce && !isSelfTest) DialogUI.Show(this, status.Text, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            try
            {
                var value = new SavedCredential { Username = account.Text, Password = password.Text, Channel = channel.SelectedIndex + 1 };
                credentialChanges++;
                System.Threading.Interlocked.Increment(ref autoSaveGeneration);
                if (activeTask != null) rememberRevoked = true;
                await RunCredentialWriteAsync(() => credentials.Save(value));
                if (resourcesDisposed) return true;
                credentialLoadError = null; loadedCredential = true;
                if (announce) SetStatus("已加密保存，仅当前 Windows 用户可读取。", ToneOk);
                return true;
            }
            catch (InvalidDataException)
            {
                SetStatus("保存失败：账号过长，或旧记录无法读取（可先用托盘菜单“清除已保存账号”处理）。", ToneFail);
            }
            catch (CredentialStoreBusyException) { SetStatus("保存的账号正在被另一个操作使用，请稍后重试保存。", ToneWarn); }
            catch { SetStatus("加密保存失败，原有记录未改动。", ToneFail); }
            if (announce && !isSelfTest) DialogUI.Show(this, status.Text, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private async void SaveAccountClicked()
        {
            if(!save.Enabled || resourcesDisposed) return;
            save.Enabled=false;
            try { await SaveCredentialsAsync(true); }
            finally { if(!resourcesDisposed) save.Enabled=true; }
        }

        private async void ForgetCredentials()
        {
            if (credentials == null) { SetStatus("无法访问已保存的账号。", ToneWarn); return; }
            if (DialogUI.Show(this, "确定删除已保存的账号和密码？（不影响当前连接）", "清除已保存账号", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, confirm:"清除账号") != DialogResult.Yes) return;
            try
            {
                rememberRevoked = true;
                System.Threading.Interlocked.Increment(ref autoSaveGeneration);
                int version = ++credentialChanges;
                await RunCredentialWriteAsync(() => credentials.Forget());
                if (resourcesDisposed) return;
                loadedCredential = false;
                if (credentialChanges != version) { SetStatus("已删除保存记录，保留当前输入。", ToneOk); return; }
                remember.Checked = false; account.Clear(); password.Clear();
                password.UseSystemPasswordChar = true; reveal.Text = "显示";
                credentialLoadError = null; loadedCredential = false;
                SetStatus("已删除保存的账号密码。", ToneOk);
            }
            catch (CredentialStoreBusyException) { SetStatus("保存的账号正在被另一个操作使用，请稍后重试删除。", ToneWarn); }
            catch { SetStatus("删除失败：无法安全访问保存的账号。", ToneFail); }
        }

        private static void AddField(TableLayoutPanel layout, string text, Control field, int row)
        {
            var rowTable = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = CardBgColor };
            rowTable.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            rowTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88));
            rowTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var label = new Label { Text = text, Dock = DockStyle.Fill, Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(71, 85, 105), Font = new Font("Microsoft YaHei UI", 9.5F), BackColor = CardBgColor };
            field.Dock = DockStyle.Fill;
            rowTable.Controls.Add(label, 0, 0);
            rowTable.Controls.Add(field, 1, 0);
            layout.Controls.Add(rowTable, 0, row);
        }

        internal enum ButtonKind { Primary, Normal, Inline, Danger, DangerFilled }

        private static GraphicsPath CreateRoundedPath(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            if (rect.Width <= 0 || rect.Height <= 0) return path;
            if (radius <= 0)
            {
                path.AddRectangle(rect);
                return path;
            }
            int d = radius * 2;
            if (d > rect.Width) d = rect.Width;
            if (d > rect.Height) d = rect.Height;
            var arc = new Rectangle(rect.X, rect.Y, d, d);
            path.AddArc(arc, 180, 90);
            arc.X = rect.Right - d;
            path.AddArc(arc, 270, 90);
            arc.Y = rect.Bottom - d;
            path.AddArc(arc, 0, 90);
            arc.X = rect.X;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }

        internal sealed class ModernButton : Button
        {
            private bool isHovered;
            private bool isPressed;
            private int cornerRadius = 6;
            private ButtonKind kind = ButtonKind.Normal;

            public ModernButton()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Cursor = Cursors.Hand;
                Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular);
            }

            public ButtonKind Kind
            {
                get { return kind; }
                set { kind = value; Invalidate(); }
            }

            public int CornerRadius
            {
                get { return cornerRadius; }
                set { cornerRadius = value; Invalidate(); }
            }

            protected override void OnMouseEnter(EventArgs e) { isHovered = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { isHovered = false; isPressed = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { isPressed = true; Invalidate(); } base.OnMouseDown(e); }
            protected override void OnMouseUp(MouseEventArgs e) { isPressed = false; Invalidate(); base.OnMouseUp(e); }
            protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : CardBgColor;
                e.Graphics.Clear(parentColor);

                var rect = new Rectangle(0, 0, Width - 1, Height - 1);
                Color back, border, text;
                bool drawBorder = true;

                if (!Enabled)
                {
                    back = Color.FromArgb(243, 244, 246);
                    border = Color.FromArgb(229, 231, 235);
                    text = Color.FromArgb(156, 163, 175);
                }
                else
                {
                    switch (kind)
                    {
                        case ButtonKind.Inline:
                            back = isPressed ? Color.FromArgb(220,233,255) :
                                isHovered || (Focused && ShowFocusCues) ? Color.FromArgb(235,242,255) : parentColor;
                            border = back;
                            drawBorder = false;
                            text = ToneBusy;
                            break;
                        case ButtonKind.Primary:
                            back = isPressed ? Color.FromArgb(23, 78, 174) : (isHovered ? Color.FromArgb(43, 114, 238) : Color.FromArgb(55, 128, 251));
                            border = back;
                            drawBorder = false;
                            text = Color.White;
                            break;
                        case ButtonKind.Danger:
                            back = isPressed ? Color.FromArgb(254, 202, 202) : (isHovered ? Color.FromArgb(254, 226, 226) : Color.FromArgb(255, 245, 245));
                            border = isHovered ? Color.FromArgb(248, 113, 113) : Color.FromArgb(252, 165, 165);
                            text = Color.FromArgb(220, 38, 38);
                            break;
                        case ButtonKind.DangerFilled:
                            back = isPressed ? Color.FromArgb(185, 28, 28) : (isHovered ? Color.FromArgb(239, 68, 68) : Color.FromArgb(220, 38, 38));
                            border = back;
                            drawBorder = false;
                            text = Color.White;
                            break;
                        default: // Normal
                            back = isPressed ? Color.FromArgb(229, 231, 235) : (isHovered ? Color.FromArgb(243, 244, 246) : Color.White);
                            border = isHovered ? Color.FromArgb(148, 163, 184) : Color.FromArgb(209, 213, 219);
                            text = Color.FromArgb(51, 65, 85);
                            break;
                    }
                }

                using (var path = CreateRoundedPath(rect, cornerRadius))
                {
                    using (var brush = new SolidBrush(back)) e.Graphics.FillPath(brush, path);
                    if (drawBorder)
                    {
                        using (var pen = new Pen(border, 1f)) e.Graphics.DrawPath(pen, path);
                    }
                }

                TextRenderer.DrawText(e.Graphics, Text, Font, rect, text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
        }

        internal sealed class ModernCard : Panel
        {
            public ModernCard()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = CardBgColor;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);

                var rect = new Rectangle(0, 0, Width - 1, Height - 1);
                using (var path = CreateRoundedPath(rect, 18))
                {
                    using (var brush = new SolidBrush(BackColor)) e.Graphics.FillPath(brush, path);
                    using (var pen = new Pen(Color.FromArgb(226, 232, 240), 1f)) e.Graphics.DrawPath(pen, path);
                }
            }
        }

        private sealed class AdaptiveDeviceCombo : ComboBox
        {
            private const int CB_GETITEMHEIGHT = 0x0154;

            [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

            internal AdaptiveDeviceCombo()
            {
                FormattingEnabled = true;
                DropDownStyle = ComboBoxStyle.DropDownList;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Cursor = Cursors.Hand;
                BackColor = CardBgColor;
                SelectedIndexChanged += delegate { Invalidate(); };
                DropDown += delegate { Invalidate(); };
                DropDownClosed += delegate { Invalidate(); };
                DrawMode = DrawMode.OwnerDrawFixed;
                AccessibleName = "设备类型";
                MaxDropDownItems = 5;
            }

            internal void ApplyItemMetrics(Graphics graphics)
            {
                int textHeight = MeasureLine(graphics, "Windows", Font).Height;
                foreach (object item in Items)
                    textHeight = Math.Max(textHeight, MeasureLine(graphics, GetItemText(item), Font).Height);
                int padding = Math.Max(4, (int)Math.Ceiling(6 * graphics.DpiY / 96F));
                int needed = textHeight + padding;
                if (ItemHeight != needed) ItemHeight = needed;
                int dropHeight = needed * Math.Max(1, Math.Min(Items.Count, MaxDropDownItems)) + 4;
                if (DropDownHeight != dropHeight) DropDownHeight = dropHeight;
            }

            internal int ReadNativeItemHeight(int index)
            {
                if (!IsHandleCreated) return -1;
                return SendMessage(Handle, CB_GETITEMHEIGHT, new IntPtr(index), IntPtr.Zero).ToInt32();
            }

            // Paint the closed face without the native inner frame. Keep the
            // ComboBox window for selection, keyboard navigation and accessibility.
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(BackColor);
                float scale = g.DpiX / 96f;
                var area = new Rectangle(0,0,Math.Max(1,Width-(int)(25*scale)),Height);
                TextRenderer.DrawText(g,Text,Font,area,Enabled ? ForeColor : SystemColors.GrayText,
                    TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float x=Width-9*scale, y=Height/2f, dy=(DroppedDown ? -2 : 2)*scale;
                using (var pen = new Pen(Focused ? ToneBusy : Color.FromArgb(90,106,134),1.6f*scale))
                {
                    pen.StartCap=pen.EndCap=LineCap.Round;
                    pen.LineJoin=LineJoin.Round;
                    g.DrawLines(pen,new[]{new PointF(x-4*scale,y-dy),new PointF(x,y+dy),new PointF(x+4*scale,y-dy)});
                }
            }

            protected override void OnDrawItem(DrawItemEventArgs e)
            {
                if (e.Index < 0 || e.Index >= Items.Count) return;
                bool selected=(e.State & DrawItemState.Selected)!=0;
                using(var fill=new SolidBrush(selected ? Color.FromArgb(230,239,255) : CardBgColor))
                    e.Graphics.FillRectangle(fill,e.Bounds);
                Rectangle area=e.Bounds;
                area.Inflate(-(int)Math.Ceiling(8*e.Graphics.DpiX/96),0);
                TextRenderer.DrawText(e.Graphics,GetItemText(Items[e.Index]),Font,area,
                    selected ? ToneBusy : ForeColor,TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine);
                base.OnDrawItem(e);
            }
        }

        internal sealed class InputContainer : Panel
        {
            private bool isFocused;
            private bool isHovered;

            public InputContainer(Control child)
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = CardBgColor;
                Controls.Add(child);
                if (child is TextBox || child is ComboBox) { child.Dock = DockStyle.None; child.Anchor = AnchorStyles.Left | AnchorStyles.Right; }
                AttachEvents(child);
            }

            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                if (Controls.Count != 1) return;
                Control child = Controls[0];
                int height = child is TextBox ? ((TextBox)child).PreferredHeight :
                    child is ComboBox ? ((ComboBox)child).PreferredHeight : 0;
                if (height <= 0) return;
                Rectangle area = DisplayRectangle;
                Rectangle bounds = new Rectangle(area.X, area.Y + Math.Max(0, (area.Height - height) / 2),
                    Math.Max(1, area.Width), height);
                if (child.Bounds != bounds) child.Bounds = bounds;
                // Native single-line inputs can impose their own actual height.
                // Center the result after Windows applies that constraint.
                int top = area.Y + Math.Max(0, (area.Height - child.Height) / 2);
                if (child.Top != top) child.Top = top;
            }

            private void AttachEvents(Control c)
            {
                c.MouseEnter += delegate { isHovered = true; Invalidate(); };
                c.MouseLeave += delegate { isHovered = false; Invalidate(); };
                c.Enter += delegate { isFocused = true; Invalidate(); };
                c.Leave += delegate { isFocused = false; Invalidate(); };
                foreach (Control sub in c.Controls) AttachEvents(sub);
            }

            protected override void OnMouseEnter(EventArgs e) { isHovered = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { isHovered = false; Invalidate(); base.OnMouseLeave(e); }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : CardBgColor;
                e.Graphics.Clear(parentColor);

                var rect = new Rectangle(0, 0, Width - 1, Height - 1);
                using (var path = CreateRoundedPath(rect, (int)Math.Round(10 * e.Graphics.DpiX / 96f)))
                {
                    using (var brush = new SolidBrush(CardBgColor)) e.Graphics.FillPath(brush, path);

                    Color border;
                    float penWidth = 1f;
                    if (isFocused) { border = Color.FromArgb(30, 96, 213); penWidth = 1.5f; }
                    else if (isHovered) { border = Color.FromArgb(148, 163, 184); }
                    else { border = Color.FromArgb(216, 225, 242); }

                    using (var pen = new Pen(border, penWidth)) e.Graphics.DrawPath(pen, path);
                }
            }
        }

        private sealed class StatusCard : Panel
        {
            private Color currentTone = ToneInfo;

            public StatusCard()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = FormBgColor;
            }

            public Color GetBgColor()
            {
                if (currentTone == ToneOk) return Color.FromArgb(240, 253, 244);
                if (currentTone == ToneBusy) return Color.FromArgb(239, 246, 255);
                if (currentTone == ToneWarn) return Color.FromArgb(255, 251, 235);
                if (currentTone == ToneFail) return Color.FromArgb(254, 242, 242);
                return Color.FromArgb(248, 250, 252);
            }

            public Color GetBorderColor()
            {
                if (currentTone == ToneOk) return Color.FromArgb(187, 247, 208);
                if (currentTone == ToneBusy) return Color.FromArgb(191, 219, 254);
                if (currentTone == ToneWarn) return Color.FromArgb(253, 230, 138);
                if (currentTone == ToneFail) return Color.FromArgb(254, 202, 202);
                return Color.FromArgb(226, 232, 240);
            }

            public void SetTone(Color tone)
            {
                currentTone = tone;
                Color bg = GetBgColor();
                foreach (Control c in Controls)
                {
                    c.BackColor = bg;
                    foreach (Control sub in c.Controls) sub.BackColor = bg;
                }
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);
                var rect = new Rectangle(0, 0, Width - 1, Height - 1);

                using (var path = CreateRoundedPath(rect, 8))
                {
                    using (var brush = new SolidBrush(GetBgColor())) e.Graphics.FillPath(brush, path);
                    using (var pen = new Pen(GetBorderColor(), 1f)) e.Graphics.DrawPath(pen, path);
                }
            }
        }

        private sealed class StatusPill : Control
        {
            private Color color = ToneInfo;
            private string text = "未连接";

            public StatusPill()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Size = new Size(96, 28);
                BackColor = FormBgColor;
            }

            public void UpdateStatus(string pillText, Color pillColor)
            {
                text = pillText;
                AccessibleName=pillText;
                color = pillColor;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);
                Rectangle capsule=BadgeBounds(e.Graphics,text);
                if(capsule.Width<2 || capsule.Height<2) return;
                using(var path=CreateRoundedPath(capsule,capsule.Height/2))
                using(var fill=new SolidBrush(Color.FromArgb(24,color)))
                using(var border=new Pen(Color.FromArgb(90,color)))
                {
                    e.Graphics.FillPath(fill,path);
                    e.Graphics.DrawPath(border,path);
                }
                int dot=(int)Math.Ceiling(6*e.Graphics.DpiX/96f);
                int gap=(int)Math.Ceiling(6*e.Graphics.DpiX/96f);
                int inset=(int)Math.Ceiling(10*e.Graphics.DpiX/96f);
                using(var brush=new SolidBrush(color))
                    e.Graphics.FillEllipse(brush,capsule.Left+inset,capsule.Top+(capsule.Height-dot)/2,dot,dot);
                var label=Rectangle.FromLTRB(capsule.Left+inset+dot+gap,capsule.Top,capsule.Right-inset,capsule.Bottom);
                TextRenderer.DrawText(e.Graphics,text,Font,label,color,TextFormatFlags.HorizontalCenter |
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            }

            internal Rectangle BadgeBounds(Graphics g,string caption)
            {
                Size measured=TextRenderer.MeasureText(g,caption,Font,new Size(32767,32767),
                    TextFormatFlags.SingleLine|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix);
                int width=Math.Min(Width-2,measured.Width+2*(int)Math.Ceiling(10*g.DpiX/96f)+2*(int)Math.Ceiling(6*g.DpiX/96f));
                int height=Math.Min(Height-2,measured.Height+(int)Math.Ceiling(9*g.DpiY/96f));
                return new Rectangle(Width-width-1,(Height-height)/2,width,height);
            }
        }

        private sealed class HeaderPanel : Panel
        {
            public HeaderPanel()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Height = 52;
                Dock = DockStyle.Fill;
                BackColor = FormBgColor;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);

                int badgeSize = Math.Min(Math.Min(Width, Height) - 2, (int)Math.Round(44 * e.Graphics.DpiY / 96F));
                if (badgeSize < 12) return;
                float scale = badgeSize / 42F;
                int badgeY = (Height - badgeSize) / 2;
                var badgeRect = new Rectangle(0, badgeY, badgeSize, badgeSize);
                using (var path = CreateRoundedPath(badgeRect, Math.Max(1, (int)(10 * scale))))
                using (var brush = new LinearGradientBrush(badgeRect, Color.FromArgb(84,174,255), Color.FromArgb(41,105,255), 45f))
                    e.Graphics.FillPath(brush, path);
                using (var pen = new Pen(Color.White, 2.2f * scale))
                {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                    float cx = badgeRect.X + badgeSize / 2F;
                    float cy = badgeRect.Y + badgeSize / 2F + 7 * scale;
                    using (var dotBrush = new SolidBrush(Color.White)) e.Graphics.FillEllipse(dotBrush, cx - 2 * scale, cy - 2 * scale, 4 * scale, 4 * scale);
                    e.Graphics.DrawArc(pen, cx - 7 * scale, cy - 7 * scale, 14 * scale, 14 * scale, 215, 110);
                    e.Graphics.DrawArc(pen, cx - 13 * scale, cy - 13 * scale, 26 * scale, 26 * scale, 215, 110);
                }

            }
        }

        private static void ApplyButtonLook(Button button, ButtonKind kind)
        {
            var modern = button as ModernButton;
            if (modern != null) { modern.Kind = kind; return; }
            bool enabled = button.Enabled;
            button.FlatStyle = FlatStyle.Flat;
            button.Cursor = enabled ? Cursors.Hand : Cursors.Default;
            button.FlatAppearance.BorderSize = kind == ButtonKind.Primary || kind == ButtonKind.DangerFilled ? 0 : 1;
            if (!enabled)
            {
                button.BackColor = Color.FromArgb(243, 245, 248);
                button.ForeColor = Color.FromArgb(168, 175, 184);
                button.FlatAppearance.BorderColor = Color.FromArgb(226, 232, 240);
                return;
            }
            switch (kind)
            {
                case ButtonKind.Primary:
                    button.BackColor = Color.FromArgb(30, 96, 213);
                    button.ForeColor = Color.White;
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(43, 114, 238);
                    button.FlatAppearance.MouseDownBackColor = Color.FromArgb(23, 78, 174);
                    break;
                case ButtonKind.Danger:
                    button.BackColor = Color.FromArgb(255, 245, 245);
                    button.ForeColor = Color.FromArgb(220, 38, 38);
                    button.FlatAppearance.BorderColor = Color.FromArgb(252, 165, 165);
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(254, 226, 226);
                    button.FlatAppearance.MouseDownBackColor = Color.FromArgb(254, 202, 202);
                    break;
                case ButtonKind.DangerFilled:
                    button.BackColor = Color.FromArgb(220, 38, 38);
                    button.ForeColor = Color.White;
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(239, 68, 68);
                    button.FlatAppearance.MouseDownBackColor = Color.FromArgb(185, 28, 28);
                    break;
                default:
                    button.BackColor = Color.White;
                    button.ForeColor = Color.FromArgb(51, 65, 85);
                    button.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(243, 244, 246);
                    button.FlatAppearance.MouseDownBackColor = Color.FromArgb(229, 231, 235);
                    break;
            }
        }

        private static void ConfigureButton(Button button, string text, ButtonKind kind)
        {
            button.Text = text; button.Height = 36;
            button.Tag = kind;
            var modern = button as ModernButton;
            if (modern != null) modern.Kind = kind;
            else ApplyButtonLook(button, kind);
            button.EnabledChanged += delegate {
                if (modern != null) modern.Kind = (ButtonKind)button.Tag;
                else ApplyButtonLook(button, (ButtonKind)button.Tag);
            };
        }

        // 状态指示点: 底色圆点 + 进行中的呼吸脉冲外环
        private sealed class StatusDot : Control
        {
            private Color color = ToneInfo;
            private float pulse;

            public StatusDot()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Size = new Size(18, 18);
            }

            public void Set(Color value) { color = value; Invalidate(); }
            public void SetPulse(float value) { pulse = value; Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);
                int cx = Width / 2;
                int cy = Height / 2;
                if (pulse > 0f)
                {
                    float radius = 4f + (7f * pulse);
                    using (var ring = new Pen(Color.FromArgb((int)(140 * (1f - pulse)), color), 1.8f))
                        e.Graphics.DrawEllipse(ring, cx - radius, cy - radius, radius * 2, radius * 2);
                }
                using (var brush = new SolidBrush(color))
                    e.Graphics.FillEllipse(brush, cx - 4, cy - 4, 8, 8);
            }
        }

        private void SetStatus(string text, Color tone, bool pulse = false)
        {
            // 展示层：只更新文案/指示点/卡片配色。顶部连接状态 pill 由领域状态驱动
            // （UpdateConnectionPill），操作成功不再被误显示为"已连接"（A03/A13 根因修复）。
            status.Text = text;
            if (!dot.IsDisposed) dot.Set(tone);
            if (statusCard != null && !statusCard.IsDisposed) statusCard.SetTone(tone);
            pulseRequested = pulse;
            if (pulse && ForegroundMetrics) animTimer.Start();
            else
            {
                animTimer.Stop();
                if (!dot.IsDisposed) dot.SetPulse(0);
            }
        }

        // 顶部连接状态 pill 的唯一驱动来源：领域状态快照（禁止从提示颜色推断）
        private void UpdateConnectionPill()
        {
            if (statusPill == null || statusPill.IsDisposed) return;
            ConnectionStates.AuthState a = state.Auth;
            Color pillColor = ToneInfo;
            if (state.PillBusy) pillColor = ToneBusy;
            else if (a == ConnectionStates.AuthState.Authenticated || a == ConnectionStates.AuthState.AuthenticatedBySession)
                pillColor = state.Network == ConnectionStates.NetworkState.InternetAvailable ? ToneOk : ToneWarn;
            else if (a == ConnectionStates.AuthState.Failed) pillColor = ToneFail;
            else if (state.Handoff == ConnectionStates.HandoffState.Blocked || state.Handoff == ConnectionStates.HandoffState.PreparationRequired || state.Handoff == ConnectionStates.HandoffState.LaunchUnconfirmed) pillColor = ToneWarn;
            statusPill.UpdateStatus(state.PillText, pillColor);
            railState.Text=state.PillText;
            railIndicator.ForeColor=pillColor;
            connectionTitle.Text=state.PillText;
            connectionTitle.ForeColor=pillColor==ToneFail || pillColor==ToneWarn ? pillColor : Color.FromArgb(23,30,54);
        }

        private void SetHandoff(ConnectionStates.HandoffState phase, string message, Color tone, bool pulse = false)
        {
            state.SetHandoff(phase); SetStatus(message, tone, pulse); UpdateConnectionPill();
        }
        private bool HandoffCancelled(int generation, bool connectionTask)
        {
            return IsDisposed || Disposing || exitRequested || powerSuspended || generation != taskGeneration ||
                (connectionTask && (userStopped || activeTask == null));
        }
        private async Task<HandoffObservation> WaitForHandoffAsync(ConnectionStates.HandoffIntent intent, int generation, bool connectionTask)
        {
            var clock = Stopwatch.StartNew();
            while (!HandoffCancelled(generation, connectionTask))
            {
                var observation = await Task.Run(observeHandoff);
                if (HandoffCancelled(generation, connectionTask)) return null;
                state.SetService(observation.Service);
                var decision = observation.Decide(intent);
                if (decision != ConnectionStates.HandoffDecision.WaitForClient &&
                    decision != ConnectionStates.HandoffDecision.WaitForService) return observation;
                if (clock.Elapsed.TotalSeconds >= 25) return observation;
                int remaining = Math.Max(1, 25 - (int)clock.Elapsed.TotalSeconds);
                SetHandoff(decision == ConnectionStates.HandoffDecision.WaitForClient ?
                    ConnectionStates.HandoffState.WaitingForClient : ConnectionStates.HandoffState.WaitingForService,
                    (decision == ConnectionStates.HandoffDecision.WaitForClient ?
                        "等待天翼或旧认证进程正常退出（" + observation.Clients + " 个），" : "等待后台服务完成切换，") +
                    "剩余约 " + remaining + " 秒。", ToneBusy, true);
                await Task.Delay(1000);
            }
            return null;
        }

        // 连接状态迁移唯一入口：经迁移表校验，非法迁移拒绝并记录（供诊断/测试）
        private void SetAuthState(ConnectionStates.AuthState next, string text, Color tone, bool pulse = false)
        {
            if (!state.TrySetAuth(next, text)) return;
            SetStatus(text, tone, pulse);
            UpdateConnectionPill();
        }

        private ConnectionStates.OperationPermissions CurrentPermissions()
        {
            bool owned = running != null && !Object.ReferenceEquals(running, completedProcess);
            bool force = stopping && grace != null && grace.Elapsed.TotalSeconds >= 100;
            return ConnectionStates.DecideOperations(serviceBusy, connectCheckPending, retryTimer.Enabled,
                owned, stopping, force, exitRequested || powerSuspended, userStopped);
        }

#if CHEZHI_LICENSED
        // A modal confirmation pumps messages. Reserve the management slot
        // before showing it and recheck the context afterwards.
        private bool LicenseManagementContextValid()
        {
            return !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested &&
                !powerSuspended && !serviceBusy && !connectCheckPending &&
                !retryTimer.Enabled && !stopping && activeTask == null &&
                (running == null || Object.ReferenceEquals(running, completedProcess)) &&
                !licenseGate.Busy;
        }

        private async Task RecheckLicenseEvidenceAsync()
        {
            if (licenseManagementPending || serviceBusy || connectCheckPending || stopping ||
                exitRequested || powerSuspended) return;
            int licenseEpoch = taskGeneration;
            Process licenseProcess = running;
            bool activeSession = activeTask != null && licenseProcess != null &&
                !Object.ReferenceEquals(licenseProcess, completedProcess);
            bool attempted = await licenseGate.RenewIfDueAsync(activeSession || !authorizationLocked);
            if (IsDisposed || Disposing || resourcesDisposed || licenseEpoch != taskGeneration ||
                !Object.ReferenceEquals(running, licenseProcess) || licenseManagementPending || stopping ||
                (activeSession && userStopped) || exitRequested || powerSuspended || serviceBusy || connectCheckPending) return;

            if (licenseGate.Allowed)
            {
                if (attempted && authorizationLocked)
                {
                    // Unlock only after the gate has published fresh verified proof;
                    // do not reconnect automatically or restore a hidden window.
                    authorizationLocked = false;
                    Text = "澈知科技 - 校园网连接";
                    RefreshOperationPermissions();
                    SetStatus(licenseGate.Message, ToneOk);
                }
                return;
            }
            // An authoritative denial uses the graceful core stop flow.
            // Transport failure alone never stops a session.
            if (!authorizationLocked && licenseGate.RequiresReactivation)
                await HandleAuthorizationRejectionAsync();
            else if (attempted)
            {
                RefreshOperationPermissions();
                SetStatus(licenseGate.Message + (activeSession ? " 当前会话暂不强制中断；新连接需重新验证。" : ""), ToneWarn);
            }
        }

        // Own the presentation and management slot until the existing
        // verifier completes. No parallel activation or fresh network start.
        private async Task HandleAuthorizationRejectionAsync()
        {
            if (!licenseGate.RequiresReactivation || authorizationLocked || stopping ||
                serviceBusy || connectCheckPending || exitRequested || powerSuspended) return;
            if ((running != null && !Object.ReferenceEquals(running, completedProcess)) ||
                activeTask != null || retryTimer.Enabled)
            {
                // Cancel all scheduled starts before requesting graceful
                // logout. Do not force-kill or hide the stop/recovery UI.
                // The next evidence tick opens activation after cleanup.
                try { BeginStop(); SetStatus("授权已被拒绝，正在停止认证并清理连接；完成后请重新激活。", ToneWarn, true); }
                catch (Exception) { SetStatus("授权已被拒绝，停止请求未完成，请停止认证或恢复天翼。", ToneFail); }
                return;
            }
            await RunAuthorizationEntryAsync(false);
        }

        private async Task<bool> RunAuthorizationEntryAsync(bool checkSaved)
        {
            if (resourcesDisposed || IsDisposed || Disposing || exitRequested || powerSuspended || loadingCredentials ||
                serviceBusy || connectCheckPending || stopping || licenseManagementPending || licenseGate.Busy) return false;
            licenseManagementPending = true;
            authorizationLocked = true;
            retryTimer.Stop();
            if (running == null || Object.ReferenceEquals(running, completedProcess)) activeTask = null;
            tray.Visible = true;
            if (!Visible && !isSelfTest) ShowFromTray();
            Text = "澈知科技 - 正在核验授权";
            SetStatus(checkSaved ? "正在核验已保存的卡密，请稍候。" : "请完成软件授权，或返回主窗口恢复天翼。", ToneBusy, true);
            RefreshOperationPermissions();
            bool authorized = false;
            try
            {
                if (checkSaved)
                {
                    authorized = await licenseGate.VerifyAsync(this, false);
                    if (!authorized && licenseGate.CanRetrySavedVerification &&
                        !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested && !powerSuspended)
                    {
                        SetStatus("正在重新核验当前卡密，暂缓申请离线授权。", ToneBusy, true);
                        licenseGate.DeferFailedAutomaticLease();
                        authorized = await licenseGate.VerifyAsync(this, false, allowAutomaticLease: false);
                    }
                }
                if (!authorized && checkSaved && (licenseGate.CanRecheckExistingCard || licenseGate.CanRetrySavedVerification))
                {
                    licenseGate.ArmSavedCardStartupRecovery();
                    return false;
                }
                if (!authorized && !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested && !powerSuspended)
                    authorized = await licenseGate.VerifyAsync(this, true, true);
                // A failed attempt returns to the recovery shell. Never loop a modal prompt.
                if (!authorized && licenseGate.CanRecheckExistingCard)
                    licenseGate.ArmSavedCardStartupRecovery();
                return authorized && licenseGate.Allowed;
            }
            finally
            {
                licenseManagementPending = false;
                if (!resourcesDisposed && !IsDisposed && !Disposing)
                {
                    authorizationLocked = !authorized || !licenseGate.Allowed;
                    if (powerSuspended) authorizationLocked = true;
                    tray.Visible = true;
                    RefreshOperationPermissions();
                    if (!exitRequested)
                    {
                        Text = authorizationLocked ? "澈知科技 - 授权恢复" : "澈知科技 - 校园网连接";
                        SetStatus(authorizationLocked ? licenseGate.Message + (licenseGate.CanRecheckExistingCard || licenseGate.CanRetrySavedVerification ?
                            " 可重新核验当前卡密，或在“软件授权”中更换卡密。" :
                            " 仅可激活软件、恢复天翼、停止或退出。") : licenseGate.Message,
                            authorizationLocked ? ToneWarn : ToneOk);
                    }
                }
            }
        }

        private async Task ManageOfflineLicenseAsync(int action)
        {
            if (licenseManagementPending || !LicenseManagementContextValid()) return;
#if CHEZHI_LICENSED_TEST
            if (isSelfTest && licenseClickProbe != null) { licenseClickProbe("offline" + action); return; }
#endif
            licenseManagementPending = true;
            RefreshOperationPermissions();
            try { await licenseGate.ManageOfflineAsync(this, action); }
            finally
            {
                licenseManagementPending = false;
                RefreshOperationPermissions();
            }
        }

        private async Task ManageLicenseAsync(bool forget)
        {
            if (licenseManagementPending || !LicenseManagementContextValid()) return;
#if CHEZHI_LICENSED_TEST
            if (isSelfTest && licenseClickProbe != null) { licenseClickProbe(forget ? "forget" : "replace"); return; }
#endif
            licenseManagementPending = true;
            int generation = ++taskGeneration;
            RefreshOperationPermissions();
            try
            {
                string prompt = forget ? "仅清除本地卡密，不解绑服务器或删除设备密钥。确定？" :
                    licenseGate.Message + "\n\n是否输入或更换授权卡密？";
                if (DialogUI.Show(this, prompt, "软件授权", MessageBoxButtons.YesNo,
                    forget ? MessageBoxIcon.Warning : MessageBoxIcon.Information, confirm:forget ? "清除卡密" : "更换卡密") != DialogResult.Yes) return;
                if (generation != taskGeneration || !LicenseManagementContextValid()) return;
                SetStatus(forget ? "正在清除本机卡密…" : "正在核验新卡密…", ToneBusy,true);
                bool ok = forget ? await licenseGate.ForgetAsync() : await licenseGate.VerifyAsync(this, true, true);
                if (!resourcesDisposed && !IsDisposed && !Disposing && !exitRequested &&
                    !powerSuspended && generation == taskGeneration)
                {
                    authorizationLocked = forget ? (ok || authorizationLocked) : !licenseGate.Allowed;
                    Text = authorizationLocked ? "澈知科技 - 授权恢复" : "澈知科技 - 校园网连接";
                    SetStatus(licenseGate.Message, ok ? (forget ? ToneInfo : ToneOk) : ToneWarn);
                }
            }
            finally
            {
                licenseManagementPending = false;
                RefreshOperationPermissions();
            }
        }
#endif

        private void RefreshOperationPermissions()
        {
            if (IsDisposed || Disposing || resourcesDisposed) return;
            var rights = CurrentPermissions();
            connect.Enabled = rights.CanConnect;
            prepare.Enabled = restore.Enabled = rights.CanSwitch;
#if CHEZHI_LICENSED
            if (authorizationLocked)
            {
                connect.Text = licenseManagementPending ? "核验中…" :
                    (licenseGate.CanRecheckExistingCard || licenseGate.CanRetrySavedVerification ? "重新核验授权" : "激活软件");
                connect.Enabled = !licenseManagementPending && !licenseGate.Busy && !exitRequested && !powerSuspended &&
                    !serviceBusy && !connectCheckPending && !stopping;
                prepare.Enabled = false;
            }
            else if (connect.Text == "激活软件" || connect.Text == "核验中…" || connect.Text == "重新核验授权")
                connect.Text = running != null && !Object.ReferenceEquals(running, completedProcess) ? "运行中…" : "立即连接";
            if (licenseManagementPending || licenseGate.Busy)
            {
                connect.Enabled = false; prepare.Enabled = false;
            }
            if (trayLicenseActivate != null)
            {
                trayLicenseActivate.Text = licenseGate.CanRecheckExistingCard ? "重新核验授权" : "激活软件";
                trayLicenseActivate.Enabled = !licenseManagementPending && !licenseGate.Busy &&
                    !serviceBusy && !connectCheckPending && !stopping && !exitRequested && !powerSuspended;
            }
            bool manage = !licenseManagementPending && LicenseManagementContextValid();
            if (trayLicenseReplace != null) trayLicenseReplace.Enabled = manage;
            if (trayLicenseForget != null) trayLicenseForget.Enabled = manage;
#endif
            if (loadingCredentials) connect.Enabled = prepare.Enabled = false;
            stop.Enabled = rights.Stop != ConnectionStates.StopIntent.None;
            switch (rights.Stop)
            {
                case ConnectionStates.StopIntent.CancelConnection: stop.Text = "取消连接"; break;
                case ConnectionStates.StopIntent.CancelRetry: stop.Text = "取消重试"; break;
                case ConnectionStates.StopIntent.ForceCore: stop.Text = "强制结束"; break;
                default: stop.Text = rights.Phase == ConnectionStates.OperationPhase.Stopping ? "正在停止…" : "停止认证"; break;
            }
            StyleStopArmed(rights.Stop == ConnectionStates.StopIntent.ForceCore);
            SyncMainAction();
            if (trayStop != null) { trayStop.Enabled = stop.Enabled; trayStop.Text = stop.Text; }
            if (trayRecover != null) trayRecover.Enabled = rights.CanRecover;
            if (recoverEntry != null) recoverEntry.Enabled=rights.CanRecover;
#if CHEZHI_LICENSED
            if (refreshLicensePage != null && !resourcesDisposed && !IsDisposed && !Disposing)
                refreshLicensePage();
#endif
        }

        private void StyleStopArmed(bool armed)
        {
            stop.Tag = armed ? ButtonKind.DangerFilled : ButtonKind.Danger;
            var modern = stop as ModernButton;
            if (modern != null) modern.Kind = (ButtonKind)stop.Tag;
            else ApplyButtonLook(stop, (ButtonKind)stop.Tag);
        }

        // A11：环境检查（WMI，冷启动可达数秒）异步化——事件处理与启动检查共用
        private bool checkingBlocked;
        private readonly System.Threading.CancellationTokenSource idleCheckLifetime =
            new System.Threading.CancellationTokenSource();
        private Task<HandoffObservation> idleCheckWorker;
        private HandoffObservation lastIdleObservation;
        private Process pendingServiceChild;
        private ServiceJournal pendingServiceJournal;
        private bool pollingService;
        private Func<string> readServiceState = CurrentServiceState;
        internal static bool ShouldAutoConnectAtStartup(bool enabled, bool skipForThisLaunch)
        { return enabled && !skipForThisLaunch; }

        private async void RunStartupChecksAsync()
        {
            int generation = taskGeneration;
            await RunPreConnectCheckAsync(false);
            if (!HandoffCancelled(generation, false) && !connectCheckPending && !serviceBusy && activeTask == null)
                await PromptPendingServiceRecovery();
#if CHEZHI_LICENSED
            if (authorizationLocked || licenseManagementPending || !licenseGate.Allowed) return;
#endif
            if (ShouldAutoConnectAtStartup(autoConnect, skipStartupAutoConnect) && loadedCredential && loadedAtChange == credentialChanges && remember.Checked && !isSelfTest &&
                !HandoffCancelled(generation,false) && !connectCheckPending && !serviceBusy && activeTask==null &&
                !userStopped && connect.Enabled && Visible)
                await ConnectCommandAsync();
        }
        private bool CanShowIdleEnvironmentStatus()
        {
#if CHEZHI_LICENSED
            return !authorizationLocked && !licenseManagementPending;
#else
            return true;
#endif
        }

        private async Task RunPreConnectCheckAsync(bool showMessage, bool quiet = false)
        {
            if (!CanShowIdleEnvironmentStatus() || resourcesDisposed || checkingBlocked || powerSuspended || serviceBusy || connectCheckPending ||
                retryTimer.Enabled || activeTask != null || (idleCheckWorker != null && !idleCheckWorker.IsCompleted)) return;
            var cancellation = idleCheckLifetime.Token;
            int generation = taskGeneration;
            int observationEpoch = System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0);
            checkingBlocked = true;
            try
            {
                var observer = observeHandoff;
                var worker = Task.Run(() => SampleIdleEnvironment(observer), cancellation);
                idleCheckWorker = worker;
                using (var deadline = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    var timeout = Task.Delay(5000, deadline.Token);
                    if (await Task.WhenAny(worker, timeout) != worker)
                    {
                        if (CanShowIdleEnvironmentStatus() && !cancellation.IsCancellationRequested &&
                            observationEpoch == System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0) &&
                            !HandoffCancelled(generation, false) && !serviceBusy && !connectCheckPending && activeTask == null)
                            SetStatus("环境状态检查超时，请稍后重试。", ToneWarn);
                        return;
                    }
                    deadline.Cancel();
                }
                var observation = await worker;
                if (!CanShowIdleEnvironmentStatus() || cancellation.IsCancellationRequested ||
                    observationEpoch != System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0) ||
                    HandoffCancelled(generation, false) || serviceBusy || connectCheckPending ||
                    (running != null && !Object.ReferenceEquals(running, completedProcess))) return;
                if (observation == null)
                {
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "环境状态检查失败，请稍后重试。", ToneWarn);
                    return;
                }
                state.SetService(observation.Service);
                bool changed = lastIdleObservation == null || lastIdleObservation.Service != observation.Service ||
                    lastIdleObservation.Clients != observation.Clients || lastIdleObservation.VisibleClient != observation.VisibleClient;
                lastIdleObservation = observation;
                if (quiet && (!changed || state.Auth != ConnectionStates.AuthState.Idle)) return;
                if (!JournalAllowsNewAction()) return;
                var decision = observation.Decide(ConnectionStates.HandoffIntent.Connect);
                if (observation.VisibleClient && observation.Service == ConnectionStates.ServiceState.Running)
                {
                    SetHandoff(ConnectionStates.HandoffState.OfficialRunning, "检测到官方天翼窗口；当前认证状态未确认。", ToneInfo);
                    return;
                }
                if (decision != ConnectionStates.HandoffDecision.Ready)
                {
                    string blocked = HandoffMessage(decision);
                    SetHandoff(decision == ConnectionStates.HandoffDecision.NeedStopService ?
                        ConnectionStates.HandoffState.PreparationRequired : ConnectionStates.HandoffState.Blocked, blocked, ToneWarn);
                    if (showMessage) DialogUI.Show(this, blocked, "暂不能连接", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else if (!showMessage)
                {
                    string ready = loadedCredential ? "已载入保存的账号，点击“立即连接”即可。" :
                        "输入校园网账号和密码，点击“立即连接”即可。";
                    SetHandoff(ConnectionStates.HandoffState.Ready, credentialLoadError ?? ready,
                        credentialLoadError == null ? ToneInfo : ToneWarn);
                }
            }
            catch
            {
                if (CanShowIdleEnvironmentStatus() && !cancellation.IsCancellationRequested &&
                    observationEpoch == System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0) &&
                    !HandoffCancelled(generation, false) && !serviceBusy && !connectCheckPending && activeTask == null)
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "环境状态检查失败，请稍后重试。", ToneWarn);
            }
            finally { checkingBlocked = false; }
        }

        private static HandoffObservation SampleIdleEnvironment(Func<HandoffObservation> observer)
        {
            // The UI may stop waiting while the read-only query is still
            // running. Observe its exception here without posting to the UI.
            try { return observer(); }
            catch { return null; }
        }

        private async void ConnectClicked(object sender, EventArgs e)
        {
            await ConnectCommandAsync();
        }

        private readonly Stopwatch connectionClock = new Stopwatch();
        private bool measureFirstOnline;
        private void MarkStage(string phase)
        {
            if (connectionClock.IsRunning)
                ArchiveCoreEvent("连接耗时 +" + connectionClock.ElapsedMilliseconds + " ms  " + phase);
        }

        private async Task ConnectCommandAsync()
        {
#if CHEZHI_LICENSED
            if (loadingCredentials) return;
            if (authorizationLocked) { await RunAuthorizationEntryAsync(true); return; }
#endif
            if (!CurrentPermissions().CanConnect) return;
#if CHEZHI_LICENSED
            if (licenseManagementPending || licenseGate.Busy) { SetStatus("授权操作正在进行，请稍后。", ToneWarn); return; }
#endif
            string invalid = ValidateAuthInput(account.Text, password.Text, channel.SelectedIndex + 1);
            if (invalid != null) { SetStatus(invalid, ToneWarn); return; }
            retryTimer.Stop();
            taskGeneration++;
            activeTask = new AuthTask(account.Text, password.Text, channel.SelectedIndex + 1, remember.Checked);
            userStopped = false; rememberRevoked = false; autoRetryCount = 0;
            await CheckAndStartAsync(taskGeneration);
        }

        private async Task RecoverInterruptedJournalAsync()
        {
            if (isSelfTest || !CurrentPermissions().CanRecover || activeTask != null) return;
            int generation = ++taskGeneration;
            serviceBusy = true; RefreshOperationPermissions();
            try
            {
                var journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
                if (journal.Invalid || !journal.HasPending)
                {
                    SetStatus(journal.Invalid ? "事务记录损坏，不能自动修复；请导出诊断。" : "没有未完成的服务事务。", ToneInfo);
                    return;
                }
                BootEvidence boot = await Task.Run((Func<BootEvidence>)ReadBootEvidence);
                string actual = await Task.Run(readServiceState);
                if (HandoffCancelled(generation, false)) return;
                if (boot == null || !journal.CanResolveAfterRestart(boot.Ticks, boot.Sequence, actual))
                {
                    SetHandoff(ConnectionStates.HandoffState.Blocked, journal.BootTicks == 0 || journal.BootSequence == 0 ?
                        "旧事务缺少启动代次证据，请导出诊断并人工核对；不能自动解除。" :
                        "尚未确认完整重启或服务仍未稳定。请先保存工作，通过 Windows 的重启功能重启后再核对。", ToneWarn);
                    return;
                }
                if (DialogUI.Show(this, "已检测到新的 Windows 启动代次，当前天翼服务状态为 " + actual +
                    "。是否将上次事务记录为结果未知的中断？不会启动/停止服务或自动连接；若服务原本运行，将保留恢复责任。",
                    "核对遗留事务", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                BootEvidence latestBoot = await Task.Run((Func<BootEvidence>)ReadBootEvidence);
                string latestState = await Task.Run(readServiceState);
                if (HandoffCancelled(generation, false)) return;
                if (latestBoot == null || latestBoot.Ticks != boot.Ticks || latestBoot.Sequence != boot.Sequence || latestState != actual)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "核对期间状态变化，未修改记录。", ToneWarn); return; }
                journal.ResolveAfterRestart(latestBoot.Ticks, latestBoot.Sequence, latestState);
                state.SetService(MapServiceState(latestState));
                SetHandoff(ConnectionStates.HandoffState.None, "遗留事务已记录为中断；请重新选择连接或恢复，未自动执行任何网络操作。", ToneInfo);
            }
            catch { if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, "遗留事务核对失败，记录保持原状，请导出诊断。", ToneWarn); }
            finally
            {
                serviceBusy = false;
                RefreshOperationPermissions();
            }
        }

        private bool JournalAllowsNewAction()
        {
            if (isSelfTest) return true;
            var journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
            if (!journal.Invalid && !journal.HasPending) return true;
            SetHandoff(ConnectionStates.HandoffState.Blocked,
                journal.Invalid ? "服务事务记录损坏，请先核对诊断。" :
                "存在上次尚未确认的服务操作；请使用托盘菜单“核对遗留服务事务”。", ToneWarn);
            return false;
        }

        private async Task CheckAndStartAsync(int generation)
        {
            if (activeTask == null || userStopped || serviceBusy || exitRequested || powerSuspended || connectCheckPending) return;
            if (!JournalAllowsNewAction())
            {
                activeTask = null; retryTimer.Stop();
                state.TrySetAuth(ConnectionStates.AuthState.Idle, "unresolved journal");
                UpdateConnectionPill();
                RefreshOperationPermissions();
                return;
            }
            bool automaticRetry = autoRetryCount > 0;
            connectionClock.Restart();
            measureFirstOnline = true;
            MarkStage("开始");
            connectCheckPending = true;
            RefreshOperationPermissions();
            state.TrySetAuth(ConnectionStates.AuthState.Idle, "new preflight");
            SetHandoff(ConnectionStates.HandoffState.Checking, "正在检查天翼服务和残留进程……", ToneInfo, true);
            bool ready = false;
            try
            {
#if CHEZHI_UPDATE_INSTALL && !CHEZHI_PUBLIC_FIRST_INSTALL
                if (!isSelfTest && !automaticRetry)
                {
                    await RefreshReleaseOfferAsync();
                    if (HandoffCancelled(generation, true)) return;
                    string required = releasePolicy.RequiredVersion(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Stopwatch.GetTimestamp());
                    if (required != null)
                    {
                        SetHandoff(ConnectionStates.HandoffState.Blocked, "当前版本低于发布要求。请从托盘检查更新，安装 " + required + " 或更高版本后再连接。", ToneWarn);
                        return;
                    }
                }
#endif
#if CHEZHI_LICENSED
                SetStatus("正在核验软件授权…", ToneBusy, true);
                MarkStage("授权核验");
                if (!await licenseGate.VerifyAsync(this, !automaticRetry) || HandoffCancelled(generation, true))
                {
                    if (!HandoffCancelled(generation, true)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message, ToneWarn);
                    return;
                }
#endif
                MarkStage("环境检查");
                SetStatus("正在检查天翼服务和残留进程…", ToneBusy, true);
                var observation = await WaitForHandoffAsync(ConnectionStates.HandoffIntent.Connect, generation, true);
                if (observation == null || HandoffCancelled(generation, true)) return;
                var decision = observation.Decide(ConnectionStates.HandoffIntent.Connect);
                if (decision == ConnectionStates.HandoffDecision.NeedStopService && !automaticRetry)
                {
                    SetHandoff(ConnectionStates.HandoffState.PreparationRequired, HandoffMessage(decision), ToneWarn);
                    MarkStage("请求切换服务");
                    if (!await RunServiceAction(true, true) || HandoffCancelled(generation, true)) return;
                    observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                    if (HandoffCancelled(generation, true)) return;
                    state.SetService(observation.Service);
                    decision = observation.Decide(ConnectionStates.HandoffIntent.Connect);
                }
                if (decision != ConnectionStates.HandoffDecision.Ready)
                {
                    SetHandoff(decision == ConnectionStates.HandoffDecision.NeedStopService ?
                        ConnectionStates.HandoffState.PreparationRequired : ConnectionStates.HandoffState.Blocked, HandoffMessage(decision), ToneWarn);
                    return;
                }
                if (HandoffCancelled(generation, true)) return;
#if CHEZHI_LICENSED
                SetStatus("启动前正在复核授权和网络环境…", ToneBusy, true);
                MarkStage("启动前复核");
                // Handoff may have interrupted connectivity. Revalidate
                // before launching; never treat a prior grant as offline permission.
                if (!await licenseGate.VerifyAsync(this, false) || HandoffCancelled(generation, true))
                {
                    if (!HandoffCancelled(generation, true)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message + " 可使用恢复天翼功能。", ToneWarn);
                    return;
                }
#endif
#if CHEZHI_LICENSED
                // Authorization awaited network I/O after the previous
                // observation. Re-observe local handoff before launch.
                observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                if (HandoffCancelled(generation, true)) return;
                if (observation.Decide(ConnectionStates.HandoffIntent.Connect) != ConnectionStates.HandoffDecision.Ready || !licenseGate.Allowed)
                {
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "授权或天翼环境已变化，请重新检查；可恢复天翼。", ToneWarn);
                    return;
                }
#endif
                // Keep preflight ownership until the synchronous launch has returned.
                state.SetHandoff(ConnectionStates.HandoffState.None);
                MarkStage("启动认证核心");
                StartAuthProcess(isSelfTest && offlineLifecycleProbe ? "--ephemeral-probe" : "--ephemeral-auth");
                ready = true;
            }
            catch
            {
                if (isSelfTest) throw;
                if (!HandoffCancelled(generation, true)) SetHandoff(ConnectionStates.HandoffState.Blocked, "无法检查天翼环境，请稍后重试。", ToneWarn);
            }
            finally
            {
                connectCheckPending = false;
                if (!IsDisposed && !Disposing)
                {
                    if (!ready || HandoffCancelled(generation, true)) activeTask = null;
                    RefreshOperationPermissions();
                }
            }
        }

        // The actual process always uses the immutable, user-authorized task snapshot.
        private void StartAuthProcess(string mode = "--ephemeral-auth")
        {
            if (activeTask == null || userStopped || serviceBusy || exitRequested || powerSuspended) return;
#if CHEZHI_LICENSED
            if (mode == "--ephemeral-auth" && (authorizationLocked || !licenseGate.Allowed)) throw new InvalidOperationException(LicenseRequiredMessage);
#endif
            if (isSelfTest && mode == "--ephemeral-auth") throw new InvalidOperationException("Offline test cannot authenticate.");
            if (running != null && !Object.ReferenceEquals(running, completedProcess)) return;
            try
            {
                if (running != null) { DisposeCoreProcess(running); running = null; }
                completedProcess = null; EndCounting(); heartbeat = null;
                stopping = false; closingAfterStop = false; savedAfterAuth = false;
                runSawProgress = false; authFailureSeen = false; runtimeFailureSeen = false; retryEligible = false;
                offlineProbeReady = false; offlineProbeStopAccepted = false; lastCoreReadersDrained = false;
                stop.Text = "停止认证"; StyleStopArmed(false); timer.Stop();
#if CHEZHI_LICENSED
                running = LaunchCore(mode, activeTask.Username, activeTask.Password, activeTask.Channel, OnCoreStatus,
                    licenseAdmission: delegate { return !authorizationLocked && licenseGate.Allowed && !userStopped && !exitRequested && !powerSuspended; });
#else
                running = LaunchCore(mode, activeTask.Username, activeTask.Password, activeTask.Channel, OnCoreStatus);
#endif
                password.UseSystemPasswordChar = true; reveal.Text = "显示";
                connect.Text = "连接中…"; RefreshOperationPermissions();
                lastNetworkEvidence = 0;
                state.SetCore(ConnectionStates.CoreState.Running);
                state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                SetAuthState(ConnectionStates.AuthState.Authenticating, "正在连接校园网……", ToneBusy, true);
                Process started = running;
                int completionQueued = 0;
                Action complete = delegate {
                    if (System.Threading.Interlocked.Exchange(ref completionQueued, 1) != 0) return;
                    Task.Run(delegate {
                        // WaitForExit() drains asynchronous output before queuing the terminal event.
                        bool drained = false;
                        try { started.WaitForExit(); drained = DrainCoreReaders(started, 5000); } catch { }
                        if (!IsDisposed && IsHandleCreated) try {
                            BeginInvoke((Action)delegate { if (!Object.ReferenceEquals(running, started) || Object.ReferenceEquals(completedProcess, started)) return; lastCoreReadersDrained = drained; if (!drained) retryEligible = false; OnCoreExit(started); });
                        } catch (InvalidOperationException) { }
                    });
                };
                started.Exited += delegate { complete(); };
                if (started.HasExited) complete();
            }
            catch (Exception ex)
            {
                activeTask = null; state.SetCore(ConnectionStates.CoreState.Exited);
                state.Failure = ConnectionStates.FailureKind.Runtime;
                SetAuthState(ConnectionStates.AuthState.Failed, ex is ArgumentException ? ex.Message : "启动认证失败，请重试。", ToneFail);
                SetStatus(ex is ArgumentException ? ex.Message : "启动认证失败，请重试。", ToneFail);
                connect.Text = "立即连接"; RefreshOperationPermissions();
            }
        }

        // Only an explicit network probe exhaustion event permits automatic recovery.
        // Unknown failures, rejected credentials and arbitrary crashes require manual action.
        private void ScheduleAutoRetry()
        {
            if (!reconnect || userStopped || exitRequested || stopping || activeTask == null ||
                !retryEligible || authFailureSeen || autoRetryCount >= 2) { activeTask = null; return; }
            autoRetryCount++;
            if (powerSuspended)
            {
                SetAuthState(ConnectionStates.AuthState.RetryScheduled, "系统休眠期间网络连接中断，唤醒后将自动重试。", ToneWarn);
                return;
            }
            ArmAutoRetry();
        }

        private void ArmAutoRetry()
        {
            int delay = autoRetryCount == 1 ? 10000 : 40000;
            retryTimer.Stop(); retryTimer.Interval = delay; retryTimer.Start();
            RefreshOperationPermissions();
            SetAuthState(ConnectionStates.AuthState.RetryScheduled, "网络连接中断，" + (delay / 1000) + " 秒后自动重试（第 " + autoRetryCount + "/2 次）。", ToneWarn, true);
        }

        private async void RetryTimerTick(object sender, EventArgs e)
        {
            if (!retryTimer.Enabled) return;
            retryTimer.Stop();
            if (userStopped || exitRequested || powerSuspended || serviceBusy || stopping || activeTask == null ||
                state.Auth != ConnectionStates.AuthState.RetryScheduled || isSelfTest) { RefreshOperationPermissions(); return; }
            await CheckAndStartAsync(taskGeneration);
        }

        private static bool NetworkEvidenceIsFresh(long received, long now)
        {
            return received >= 0 && now >= received && now - received < NetworkEvidenceTtlMs;
        }

        private void ExpireNetworkEvidence(long now)
        {
            if (IsDisposed || Disposing || state.Network != ConnectionStates.NetworkState.InternetAvailable ||
                NetworkEvidenceIsFresh(lastNetworkEvidence, now)) return;
            InvalidateNetworkEvidence("正在重新检测互联网连接，请稍候。");
        }

        private void InvalidateNetworkEvidence(string message)
        {
            bool hadPositiveEvidence = state.Network == ConnectionStates.NetworkState.InternetAvailable;
            state.SetNetwork(ConnectionStates.NetworkState.Unknown);
            UpdateConnectionPill();
            if (hadPositiveEvidence && !serviceBusy && !connectCheckPending && !stopping &&
                !userStopped && !authFailureSeen && !runtimeFailureSeen && !retryEligible &&
                (state.Auth == ConnectionStates.AuthState.Authenticated || state.Auth == ConnectionStates.AuthState.AuthenticatedBySession))
                SetStatus(message, ToneWarn);
        }

        private void SubscribeNetworkChanges()
        {
            // Availability means an interface is available, not internet connectivity.
            // Either notification is only an invalidation hint.
            try
            {
                if (!addressEventsSubscribed)
                { NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged; addressEventsSubscribed = true; }
            }
            catch { } // evidence expiry remains the fallback if Windows subscription fails
            try
            {
                if (!availabilityEventsSubscribed)
                { NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged; availabilityEventsSubscribed = true; }
            }
            catch { }
        }

        private void UnsubscribeNetworkChanges()
        {
            if (addressEventsSubscribed)
            {
                try { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
                addressEventsSubscribed = false;
            }
            if (availabilityEventsSubscribed)
            {
                try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; } catch { }
                availabilityEventsSubscribed = false;
            }
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e) { QueueNetworkChange(); }
        private void OnNetworkAvailabilityChanged(object sender, NetworkAvailabilityEventArgs e) { QueueNetworkChange(); }

        private void QueueNetworkChange()
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            System.Threading.Interlocked.Increment(ref networkEvidenceEpoch);
            // Coalesce a burst of interface notifications into one pending UI callback.
            if (System.Threading.Interlocked.Exchange(ref networkChangeQueued, 1) != 0) return;
            try
            {
                BeginInvoke((Action)delegate {
                    System.Threading.Interlocked.Exchange(ref networkChangeQueued, 0);
                    if (IsDisposed || Disposing || resourcesDisposed) return;
                    lastIdleObservation = null;
                    ResetLinkMetrics(); trafficBaseline = null; lastHotspotSample = -15000;
                    hotspotSummary = "热点待检查";
                    hotspotReading.Text = hotspotSummary;
#if CHEZHI_LICENSED
                    licenseGate.Invalidate(recheckWhenIdle: true, networkChange: true);
#endif
                    InvalidateNetworkEvidence("检测到网络接口变化，当前可达性待重新确认。");
                    // Do not start/restart a core, change a service or revoke an authorized handoff.
                    // Existing retry rules and idle observation timer remain responsible.
                });
            }
            catch (InvalidOperationException) { System.Threading.Interlocked.Exchange(ref networkChangeQueued, 0); }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if ((e.Mode != PowerModes.Suspend && e.Mode != PowerModes.Resume) || IsDisposed || Disposing) return;
            // Invalidate positive events already queued before the notification arrived.
            System.Threading.Interlocked.Increment(ref networkEvidenceEpoch);
            bool suspended = e.Mode == PowerModes.Suspend;
            try
            {
                BeginInvoke((Action)(async delegate {
                    try { await ApplyPowerTransitionAsync(suspended); }
                    catch (Exception error)
                    {
                        // This posted UI callback owns faults escaping the
                        // transition, including faults during form teardown.
                        System.Diagnostics.Trace.TraceError("Power transition failed: {0}", error.GetType().Name);
                    }
                }));
            }
            catch (InvalidOperationException) { }
        }

        private async Task ApplyPowerTransitionAsync(bool suspended)
        {
            if (IsDisposed || Disposing || resourcesDisposed || powerSuspended == suspended) return;
            bool checkIdleEnvironment = false;
            powerSuspended = suspended;
            trafficBaseline = null; SyncSampling();
#if CHEZHI_LICENSED
            licenseGate.Invalidate(recheckWhenIdle: !suspended);
#endif
            taskGeneration++; // revoke stale environment checks and post-service continuation
            lastIdleObservation = null;
            state.SetNetwork(ConnectionStates.NetworkState.Unknown);
            UpdateConnectionPill();
            password.UseSystemPasswordChar = true; reveal.Text = "显示";
            if (serviceBusy)
            {
                // Already-started helpers remain owned and supervised; never clear their journal.
                // A generation change prevents automatically launching a client afterwards.
                if (connectCheckPending) { userStopped = true; activeTask = null; }
                RefreshOperationPermissions();
                return;
            }
            if (!connectCheckPending && activeTask != null && !userStopped && !exitRequested &&
                state.Auth == ConnectionStates.AuthState.RetryScheduled)
            {
                if (suspended)
                {
                    retryTimer.Stop();
                    SetStatus("系统即将休眠，唤醒后继续自动重试。", ToneWarn);
                }
                else ArmAutoRetry();
            }
            else if (connectCheckPending)
            {
                userStopped = true; activeTask = null; retryTimer.Stop();
                state.SetHandoff(ConnectionStates.HandoffState.None);
                SetAuthState(ConnectionStates.AuthState.Idle, "系统电源状态变化，已取消待执行连接或重试，请重新连接。", ToneWarn);
            }
            else if (running != null && !Object.ReferenceEquals(running, completedProcess) && !stopping &&
                !userStopped && !authFailureSeen && !runtimeFailureSeen && !retryEligible)
            {
                // Existing core may continue its own recovery; no new authentication is launched here.
                SetStatus(suspended ? "系统即将休眠，网络可达性待确认。" : "系统已唤醒，网络可达性待确认。", ToneWarn);
            }
            else if (!suspended && state.Auth == ConnectionStates.AuthState.Idle &&
                (running == null || Object.ReferenceEquals(running, completedProcess)))
            {
                SetHandoff(ConnectionStates.HandoffState.None, "系统已唤醒，请按需重新连接。", ToneInfo);
                checkIdleEnvironment = !isSelfTest;
            }
            RefreshOperationPermissions();
            if (checkIdleEnvironment) await RunPreConnectCheckAsync(false);
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason != SessionSwitchReason.SessionLock || IsDisposed) return;
            try { BeginInvoke((Action)delegate {
                password.UseSystemPasswordChar = true; reveal.Text = "显示";
            }); } catch (InvalidOperationException) { }
        }

        // A19：脱敏诊断导出（不含账号/密码/票据；仅状态快照、事件归档与环境摘要）
        private void ExportDiagnostics()
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "CheZhiDiag");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "chezhi-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                var sb = new StringBuilder();
                sb.AppendLine("澈知科技诊断信息（脱敏，不含凭据）");
                sb.AppendLine("生成时间(UTC): " + DateTime.UtcNow.ToString("o"));
                sb.AppendLine("程序版本: " + BuildLabel + " · 提交 " + SourceRevision);
                sb.AppendLine("认证状态: " + state.Auth + "  核心进程: " + state.Core + "  网络: " + state.Network + "  服务: " + state.Service + "  切换: " + state.Handoff);
#if CHEZHI_LICENSED
                sb.AppendLine(licenseGate.DiagnosticSummary);
#endif
                sb.AppendLine("自动恢复: 重试 " + autoRetryCount + "/2, 用户已停止=" + userStopped + ", 本轮曾见网络=" + runSawProgress);
                sb.AppendLine();
                sb.AppendLine("== 非法状态迁移记录（应恒为空） ==");
                foreach (string r in state.RejectedTransitions) sb.AppendLine(r);
                sb.AppendLine();
                sb.AppendLine("== 核心事件归档（最近 " + coreEvents.Count + " 条） ==");
                foreach (string ev in coreEvents) sb.AppendLine(ev);
                sb.AppendLine();
                try
                {
                    var j = ServiceJournal.Load(ServiceJournal.DefaultPath());
                    sb.AppendLine("== 服务事务记录 ==");
                    sb.AppendLine("action=" + (j.Action ?? "无") + " state=" + (j.StateBefore ?? "?") + " result=" + (j.Result ?? "无"));
                }
                catch { sb.AppendLine("== 服务事务记录：读取失败 =="); }
                sb.AppendLine();
                sb.AppendLine("== 环境 ==");
                sb.AppendLine("OS: " + Environment.OSVersion.VersionString);
                using (var g = CreateGraphics()) { sb.AppendLine("DPI: " + g.DpiX); }
                if (DialogUI.Document(this,"诊断预览 · 仅保存到本机",sb.ToString(),true)!=DialogResult.OK) return;
                File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
                SetStatus("诊断信息已导出：" + file, ToneOk);
                DialogUI.Show(this, "诊断信息已导出（不含账号密码）：\r\n" + file, "导出诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { SetStatus("诊断导出失败：" + ex.GetType().Name, ToneFail); }
        }

        // 连接成功后的按需保存：未勾选"记住账号密码"时不写任何持久化凭据；
        // 保存失败只提示，不影响已经成功的连接。
        private bool savedAfterAuth;
        private async void SaveAfterAuth()
        {
            if (savedAfterAuth) return;
            savedAfterAuth = true;
            if (activeTask == null || !activeTask.Remember || rememberRevoked || !remember.Checked || credentials == null) return;
            if (!String.Equals(activeTask.Username, account.Text, StringComparison.Ordinal) ||
                !String.Equals(activeTask.Password, password.Text, StringComparison.Ordinal) ||
                activeTask.Channel != channel.SelectedIndex + 1) return;
            try
            {
                var value = new SavedCredential { Username = activeTask.Username, Password = activeTask.Password, Channel = activeTask.Channel };
                int version = System.Threading.Interlocked.Increment(ref autoSaveGeneration);
                await RunCredentialWriteAsync(() => credentials.Save(value,
                    () => System.Threading.Volatile.Read(ref autoSaveGeneration) == version));
                if (resourcesDisposed || version != autoSaveGeneration) return;
                credentialLoadError = null; loadedCredential = true;
            }
            catch (CredentialStoreBusyException)
            {
                if (resourcesDisposed) return;
                DialogUI.Show(this, "连接成功。另一个操作正在使用保存的账号，请稍后手动保存。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch
            {
                if (resourcesDisposed) return;
                DialogUI.Show(this, "连接成功，但账号密码未能加密保存（可能是本地记录损坏或目录不可写）。\r\n本次连接不受影响；如需保存请先用托盘菜单“清除已保存账号”。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // 归档核心结构化事件（含畸形行防御：截断到 512 字符、环形上限 200 条）
        private string heartbeat, firstHeartbeat;
        private long heartbeatCount;
        private void ArchiveCoreEvent(string line)
        {
            if (String.IsNullOrEmpty(line)) return;
            if (line.Length > 512) line = line.Substring(0, 512);
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            if (line == heartbeat && coreEvents.Count != 0)
            {
                coreEvents[coreEvents.Count-1] = firstHeartbeat + " ~ " + stamp + " " + line + " ×" + (++heartbeatCount);
                return;
            }
            heartbeat = line == "network_online" || line == "network_unknown" || line == "network_required" ? line : null;
            firstHeartbeat = stamp; heartbeatCount = 1;
            coreEvents.Add(stamp + " " + line);
            if (coreEvents.Count > 200) coreEvents.RemoveRange(0, coreEvents.Count - 200);
        }

        private const string SessionOnlineMessage = "网络连接正常，已自动沿用现有校园网会话。";

        private void OnCoreStatus(Process sender, string token)
        {
            if (IsDisposed || !IsHandleCreated) return;
            int observedEpoch = System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0);
            long receivedAt = evidenceClock.ElapsedMilliseconds;
            try { BeginInvoke((Action)delegate {
                if (!Object.ReferenceEquals(running, sender) || Object.ReferenceEquals(completedProcess, sender)) return;
                // ParseCoreEvent already validated the PID, schema, event and code; token is allowlisted.
                ArchiveCoreEvent(token);
                if (token == "probe_ready")
                {
                    if (isSelfTest && offlineLifecycleProbe) offlineProbeReady = true;
                    return;
                }
                if (isSelfTest && offlineLifecycleProbe && stopping && token == "stop_accepted") offlineProbeStopAccepted = true;
                bool stopEvent = token == "stop_accepted" || token == "stop_channel_failed";
                if (stopEvent && !stopping) return;
                if ((stopping || userStopped || authFailureSeen || runtimeFailureSeen || retryEligible) && !stopEvent) return;
                if ((token == "network_online" || token == "online") &&
                    (powerSuspended || observedEpoch != System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0) ||
                        !NetworkEvidenceIsFresh(receivedAt, evidenceClock.ElapsedMilliseconds))) return;
                if (token == "core_failed")
                {
                    runtimeFailureSeen = true;
                    state.Failure = ConnectionStates.FailureKind.Runtime;
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    SetAuthState(ConnectionStates.AuthState.Failed, "认证核心运行中断，正在等待进程退出。", ToneFail);
                    return;
                }
                if (token == "network_retry_exhausted" || (token == "test_crash" && isSelfTest))
                {
                    retryEligible = true;
                    state.Failure = ConnectionStates.FailureKind.Network;
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    SetAuthState(ConnectionStates.AuthState.Failed, "网络探测已耗尽，等待核心退出。", ToneWarn);
                    return;
                }
                if (token == "network_online")
                {
                    StartCounting();
                    if (measureFirstOnline) { MarkStage("首次可达"); measureFirstOnline = false; }
                    bool recovered = state.Network != ConnectionStates.NetworkState.InternetAvailable;
                    lastNetworkEvidence = receivedAt;
                    state.SetNetwork(ConnectionStates.NetworkState.InternetAvailable);
                    UpdateConnectionPill();
                    if (recovered && state.Auth == ConnectionStates.AuthState.Authenticated)
                        SetStatus("认证成功，互联网可达。", ToneOk);
                    else if (recovered && state.Auth == ConnectionStates.AuthState.AuthenticatedBySession)
                        SetStatus(SessionOnlineMessage, ToneOk);
                    else if (state.Auth == ConnectionStates.AuthState.WaitingForNetwork)
                        SetAuthState(ConnectionStates.AuthState.AuthenticatedBySession, SessionOnlineMessage, ToneOk);
                    return;
                }
                if (token == "network_required" || token == "network_unknown")
                {
                    if (token == "network_unknown" && (state.Auth == ConnectionStates.AuthState.Authenticated ||
                        state.Auth == ConnectionStates.AuthState.AuthenticatedBySession))
                    {
                        // An inconclusive probe does not revoke a successful authentication.
                        InvalidateNetworkEvidence("暂时无法确认互联网连接，正在自动复查。");
                        return;
                    }
                    if (token == "network_required") EndCounting();
                    state.SetNetwork(token == "network_required" ? ConnectionStates.NetworkState.AuthenticationRequired : ConnectionStates.NetworkState.Unknown);
                    if (state.Auth == ConnectionStates.AuthState.Authenticated || state.Auth == ConnectionStates.AuthState.AuthenticatedBySession)
                        SetAuthState(ConnectionStates.AuthState.WaitingForNetwork, "网络状态变化，等待重新确认。", ToneWarn, true);
                    UpdateConnectionPill();
                    return;
                }
                if (token == "auth_start")
                {
                    EndCounting();
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    var next = state.Auth == ConnectionStates.AuthState.Authenticated || state.Auth == ConnectionStates.AuthState.AuthenticatedBySession
                        ? ConnectionStates.AuthState.Reauthenticating : ConnectionStates.AuthState.Authenticating;
                    SetAuthState(next, "正在认证……", ToneBusy, true);
                    return;
                }
                const string retryWaitPrefix = "auth_retry_wait:";
                if (token.StartsWith(retryWaitPrefix, StringComparison.Ordinal))
                {
                    SetStatus("暂未完成认证，预计 " + token.Substring(retryWaitPrefix.Length) + " 分钟后自动重试。", ToneWarn);
                    return;
                }
                if (token == "auth_ok")
                {
                    if (state.Auth != ConnectionStates.AuthState.Authenticating && state.Auth != ConnectionStates.AuthState.WaitingForNetwork &&
                        state.Auth != ConnectionStates.AuthState.Reauthenticating) return; // duplicate auth_ok cannot invalidate newer network evidence
                    connect.Text = "运行中…"; runSawProgress = true;
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown); // authentication is not a reachability probe
                    SetAuthState(ConnectionStates.AuthState.Authenticated, "校园网认证成功，正在检测互联网连接。", ToneInfo);
                    MarkStage("认证成功");
                    SaveAfterAuth();
                }
                else if (token == "auth_failed")
                {
                    runSawProgress = true; authFailureSeen = true; retryEligible = false;
                    state.Failure = ConnectionStates.FailureKind.Authentication;
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    SetAuthState(ConnectionStates.AuthState.Failed, "认证失败（原因未知），请检查网络及账号状态。", ToneFail);
                }
                else if (token == "wait_network")
                {
                    runSawProgress = true; state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    SetAuthState(ConnectionStates.AuthState.WaitingForNetwork, "正在等待接入校园网……请确认电脑已连上校园网的 Wi-Fi 或网线。", ToneBusy, true);
                }
                else if (token == "online")
                {
                    StartCounting();
                    if (measureFirstOnline) { MarkStage("首次可达"); measureFirstOnline = false; }
                    lastNetworkEvidence = receivedAt;
                    runSawProgress = true; connect.Text = "运行中…";
                    state.SetNetwork(ConnectionStates.NetworkState.InternetAvailable);
                    UpdateConnectionPill();
                    if (state.Auth == ConnectionStates.AuthState.Authenticated)
                        SetStatus("网络已连通，本程序已完成认证。", ToneOk);
                    else
                        SetAuthState(ConnectionStates.AuthState.AuthenticatedBySession, SessionOnlineMessage, ToneOk);
                    // An existing internet connection does not validate the submitted credentials.
                }
                else if (token == "stop_accepted") SetAuthState(ConnectionStates.AuthState.LoggingOut, "正在退出认证，服务器登出结果待确认。", ToneWarn, true);
                else if (token == "stop_channel_failed") SetStatus("停止指令发送失败，可稍后点“强制结束”。", ToneFail);
            }); } catch (InvalidOperationException) { }
        }

        private void OnCoreExit(Process started)
        {
            if (!Object.ReferenceEquals(running, started) || Object.ReferenceEquals(completedProcess, started)) return;
            completedProcess = started; EndCounting();
            timer.Stop(); stopping = false; connect.Text = "立即连接";
            int code = -1;
            try { code = started.ExitCode; } catch { }
            bool crashed = code != 0 && !authFailureSeen && !userStopped;
            state.SetCore(crashed ? ConnectionStates.CoreState.Crashed : ConnectionStates.CoreState.Exited);
            state.SetNetwork(ConnectionStates.NetworkState.Unknown);
            if (userStopped)
            {
                state.SetHandoff(ConnectionStates.HandoffState.None);
                SetAuthState(ConnectionStates.AuthState.Idle, "认证已停止。服务器会话状态待确认。", ToneInfo);
                activeTask = null;
            }
            else if (authFailureSeen)
            {
                SetAuthState(ConnectionStates.AuthState.Failed, "认证失败，进程已退出；服务器会话状态未知。", ToneFail);
                activeTask = null;
            }
            else if (crashed || (!userStopped && code == 0))
            {
                state.Failure = retryEligible ? ConnectionStates.FailureKind.Network : ConnectionStates.FailureKind.Runtime;
                SetAuthState(ConnectionStates.AuthState.Failed, (retryEligible ? "网络探测失败" : "认证核心运行中断") + "（退出码 " + code + "），服务器会话状态未知。", ToneFail);
                ScheduleAutoRetry();
            }
            else
            {
                SetAuthState(ConnectionStates.AuthState.Idle, "认证已停止。服务器上的会话可能稍后才释放。", ToneWarn);
                activeTask = null;
            }
            RefreshOperationPermissions();
            if (closingAfterStop) { closingAfterStop = false; Close(); }
        }

        private void BeginStop()
        {
            if (serviceBusy) { SetStatus("正在进行系统服务切换，完成后才能停止或退出。", ToneWarn); return; }
            // Cancellation intent is independent of process existence and invalidates outstanding checks.
#if CHEZHI_LICENSED
            licenseGate.Invalidate();
#endif
            userStopped = true; taskGeneration++; retryTimer.Stop(); activeTask = null;
            state.SetNetwork(ConnectionStates.NetworkState.Unknown); UpdateConnectionPill();
            if (running == null || running.HasExited)
            {
                RefreshOperationPermissions();
                state.SetHandoff(ConnectionStates.HandoffState.None);
                SetAuthState(ConnectionStates.AuthState.Idle, "已取消连接或重试。", ToneInfo);
                return;
            }
            if (stopping) return;
            stopping = true; grace = Stopwatch.StartNew(); RefreshOperationPermissions();
            state.SetCore(ConnectionStates.CoreState.Stopping);
            SetAuthState(ConnectionStates.AuthState.LoggingOut, "正在停止认证……", ToneWarn, true);
            timer.Start();
            bool sent = RequestStop(running);
            SetStatus(sent ? "正在停止认证，等待程序清理退出……" : "停止指令未收到确认，继续等待退出……", ToneWarn, true);
        }

        private void StopClicked(object sender, EventArgs e)
        {
            var intent = CurrentPermissions().Stop;
            if (intent == ConnectionStates.StopIntent.None) return;
            if (intent != ConnectionStates.StopIntent.ForceCore) { try { BeginStop(); } catch { SetStatus("停止请求发送失败，窗口将保持开启。", ToneFail); } return; }
            Process target = running;
            if (DialogUI.Show(this, "强制结束可能让服务器会话多保留一会儿，确定立即结束认证进程？", "强制结束", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, confirm:"强制结束") != DialogResult.Yes) return;
            try { if (stopping && target != null && Object.ReferenceEquals(running, target) && !target.HasExited) target.Kill(); }
            catch { SetStatus("结束失败，请保持窗口开启稍后再试。", ToneFail); }
        }

#if CHEZHI_UPDATE_PREVIEW
        private void ObserveReleaseOffer(UpdatePanel.Offer offer)
        {
            updateQueryGeneration++;
            releasePolicy.Observe(offer, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Stopwatch.GetTimestamp());
        }

        private async Task<UpdatePanel.Offer> RefreshReleaseOfferAsync()
        {
            int generation = ++updateQueryGeneration;
            try {
                using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4))) {
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    publicDownload = timeout;
                    UpdatePanel.Offer offer;
                    try { offer = await UpdatePanel.Query(null, null, timeout.Token); }
                    finally { publicDownload = null; }
#else
                    var offer = await UpdatePanel.Query(null, null, timeout.Token);
#endif
                    if (generation != updateQueryGeneration || IsDisposed || Disposing) return null;
                    ObserveReleaseOffer(offer);
                    return offer;
                }
            } catch (IOException) { } catch (System.ComponentModel.Win32Exception) { } catch (OperationCanceledException) { } catch (InvalidOperationException) { } catch (ArgumentException) { }
            return null;
        }

#if CHEZHI_PUBLIC_FIRST_INSTALL
        private readonly Timer publicUpdateTimer = new Timer();
        private bool publicAutomaticUpdateRunning;
        private UpdatePanel publicUpdatePanel;
        // Query cancellation signals the caller and the worker. Only the worker stops the helper.
        private System.Threading.CancellationTokenSource publicDownload;
        private int publicHandoffConsent;
        private int publicAutomaticAttempt;
        private TaskCompletionSource<bool> publicAutomaticCompletion;
        private int publicUpdateConsentGeneration;

        private bool PublicUpdatesEnabled
        {
            get
            {
                if (!UpdateBuildInfo.PublicUpdatesConfigured) return false;
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(PrefPath))
                        return key != null && Object.Equals(key.GetValue("AutomaticUpdates"), 1);
                }
                catch (UnauthorizedAccessException) { return false; }
                catch (System.Security.SecurityException) { return false; }
                catch (IOException) { return false; }
            }
        }

        private bool SetPublicUpdatesEnabled(bool enabled)
        {
            if (!UpdateBuildInfo.PublicUpdatesConfigured) return false;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(PrefPath))
                    key.SetValue("AutomaticUpdates", enabled ? 1 : 0, RegistryValueKind.DWord);
            }
            catch (UnauthorizedAccessException) { SetStatus("无法保存更新设置。", ToneWarn); return false; }
            catch (System.Security.SecurityException) { SetStatus("无法保存更新设置。", ToneWarn); return false; }
            catch (IOException) { SetStatus("无法保存更新设置。", ToneWarn); return false; }
            publicUpdateConsentGeneration++;
            updateQueryGeneration++;
            if (publicUpdatePanel != null) publicUpdatePanel.RevokeConsent();
            if (publicDownload != null) publicDownload.Cancel();
            return true;
        }

        private bool HasPublicUpdateConsent(int generation)
        {
            return generation == publicUpdateConsentGeneration && PublicUpdatesEnabled;
        }

        private bool PublicChoiceValid(int generation)
        {
            return generation == publicUpdateConsentGeneration && DesktopInstallHandoff.IsInstalled();
        }

        private async Task<bool> PreparePublicUpdateAsync(UpdatePanel.Offer offer, int generation)
        {
            Func<bool> allowed = () => PublicChoiceValid(generation) && publicUpdatePanel != null;
            if (!allowed() || !await PrepareUpdateHandoffAsync(offer, allowed)) return false;
            publicHandoffConsent = generation;
            return true;
        }

        private void ShowPublicUpdatePanel()
        {
            if (!UpdateBuildInfo.PublicUpdatesConfigured)
            {
                DialogUI.Show(this, "当前版本 " + UpdateBuildInfo.Version + "，未配置公开更新源。",
                    "软件更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (publicUpdatePanel != null)
            {
                publicUpdatePanel.Activate();
                return;
            }
            // Supersede pending checks, staging and handoff even if this dialog closes immediately.
            publicAutomaticAttempt++;
            updateQueryGeneration++;
            if (publicDownload != null) publicDownload.Cancel();
            if (publicUpdateTimer.Enabled) { publicUpdateTimer.Stop(); publicUpdateTimer.Start(); }
            int consent = publicUpdateConsentGeneration;
            bool installed = DesktopInstallHandoff.IsInstalled();
            using (var updates = new UpdatePanel(null, ObserveReleaseOffer,
                offer => PreparePublicUpdateAsync(offer, consent),
                () => !installed || PublicChoiceValid(consent), checkOnly: !installed,
                priorOperation: publicAutomaticCompletion == null ? null : publicAutomaticCompletion.Task))
            {
                publicUpdatePanel = updates;
                try { if (updates.ShowDialog(this) == DialogResult.OK) CloseForUpdate(); }
                finally { publicUpdatePanel = null; }
            }
        }
#endif

        private async void CheckStartupUpdate()
        {
#if CHEZHI_PUBLIC_FIRST_INSTALL
            if (!PublicUpdatesEnabled || publicAutomaticUpdateRunning || publicUpdatePanel != null) return;
            int attempt = ++publicAutomaticAttempt;
            publicAutomaticCompletion = new TaskCompletionSource<bool>();
            publicAutomaticUpdateRunning = true;
            try
            {
                int consent = publicUpdateConsentGeneration;
                var offer = await RefreshReleaseOfferAsync();
                if (offer == null || attempt != publicAutomaticAttempt || !HasPublicUpdateConsent(consent) || IsDisposed || Disposing) return;
                tray.BalloonTipTitle = "澈知科技有新版本";
                tray.BalloonTipText = "版本 " + offer.version + " · 点击查看更新";
                tray.ShowBalloonTip(4000);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                    ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException ||
                    ex is OperationCanceledException || ex is ArgumentException)) throw;
                if (attempt == publicAutomaticAttempt && !IsDisposed && !Disposing) SetStatus("暂时无法检查更新，可从托盘重试。", ToneWarn);
            }
            finally
            {
                var completed = publicAutomaticCompletion;
                publicAutomaticCompletion = null;
                publicAutomaticUpdateRunning = false;
                completed.SetResult(true);
            }
#else
            var offer = await RefreshReleaseOfferAsync();
            if (offer == null || IsDisposed || Disposing) return;
            tray.BalloonTipTitle = offer.required ? "澈知科技需要更新" : offer.policy == "recommended" ? "澈知科技推荐更新" : "澈知科技有新版本";
            tray.BalloonTipText = "版本 " + offer.version + "。可从托盘菜单查看更新。";
            tray.ShowBalloonTip(4000);
#endif
        }
#endif

#if CHEZHI_DESKTOP_HANDOFF
        private DesktopInstallHandoff updateHandoff;

        private bool IsIdleForUpdate()
        {
            if (IsDisposed || Disposing || serviceBusy || connectCheckPending || activeTask != null ||
                retryTimer.Enabled || stopping || powerSuspended || pendingServiceChild != null ||
                state.Auth != ConnectionStates.AuthState.Idle) return false;
            try { return running == null || running.HasExited; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

#if CHEZHI_LICENSED_TEST
        internal bool CheckUpdateAdmissionForTest()
        {
            if (!isSelfTest || !IsIdleForUpdate()) return false;
            activeTask = new AuthTask("fixture-user", "fixture-only", 1, false);
            try { if (IsIdleForUpdate()) return false; }
            finally { activeTask = null; }
            serviceBusy = true;
            try { if (IsIdleForUpdate()) return false; }
            finally { serviceBusy = false; }
            state.TrySetAuth(ConnectionStates.AuthState.Authenticating, "update fixture");
            state.TrySetAuth(ConnectionStates.AuthState.Authenticated, "update fixture");
            bool refused = state.Auth == ConnectionStates.AuthState.Authenticated && !IsIdleForUpdate();
            state.TrySetAuth(ConnectionStates.AuthState.Idle, "update fixture done");
            return refused && IsIdleForUpdate();
        }

#if CHEZHI_UPDATE_NATIVE_PROBE
        internal bool CheckNativeCoreUpdateRefusalForTest()
        {
            if (!isSelfTest || !IsIdleForUpdate()) return false;
            Process child = null;
            using (var ready = new System.Threading.ManualResetEvent(false))
            using (var stopped = new System.Threading.ManualResetEvent(false))
            {
                try
                {
                    ExtractCore();
                    child = LaunchCore("--ephemeral-probe", "dummy-user", "dummy-pass", 1,
                        delegate(Process sender, string value)
                        {
                            if (value == "probe_ready") ready.Set();
                            if (value == "stop_accepted") stopped.Set();
                        });
                    running = child;
                    if (!ready.WaitOne(5000) || child.HasExited || IsIdleForUpdate()) return false;
                    var refusal = PrepareUpdateHandoffAsync(new UpdatePanel.Offer());
                    if (!refusal.IsCompleted || refusal.GetAwaiter().GetResult() ||
                        updateHandoff != null || child.HasExited) return false;
                    return RequestStop(child) && stopped.WaitOne(5000) && child.WaitForExit(5000) &&
                        child.ExitCode == 0 && IsIdleForUpdate();
                }
                finally
                {
                    running = null;
                    if (child != null) ReapOfflineOrFailedCore(child);
                    CleanupCore();
                }
            }
        }
#endif
#endif

        private async Task<bool> PrepareUpdateHandoffAsync(UpdatePanel.Offer offer, Func<bool> allowed = null)
        {
            if (updateHandoff != null || !IsIdleForUpdate() || exitRequested || (allowed != null && !allowed())) return false;
            DesktopInstallHandoff handoff;
            try { handoff = await DesktopInstallHandoff.PrepareAsync(offer.offer_sha256); }
            catch (DesktopUpdateSpaceException) { throw; }
            catch (DesktopUpdatePermissionsException) { throw; }
            catch (Exception e)
            {
                if (e is IOException || e is InvalidOperationException || e is UnauthorizedAccessException ||
                    e is System.ComponentModel.Win32Exception || e is System.Security.SecurityException) return false;
                throw;
            }
            if (IsIdleForUpdate() && !exitRequested && (allowed == null || allowed()))
            {
                updateHandoff = handoff;
                return true;
            }
            handoff.Dispose();
            return false;
        }

        private void CloseForUpdate()
        {
            if (updateHandoff == null) return;
            exitRequested = true;
            Close();
        }
#endif

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
#if CHEZHI_DESKTOP_HANDOFF
            if (updateHandoff != null)
            {
                var handoff = updateHandoff;
                updateHandoff = null;
                using (handoff)
                {
                    if (e.CloseReason == CloseReason.UserClosing && exitRequested && IsIdleForUpdate()
#if CHEZHI_PUBLIC_FIRST_INSTALL
                        && PublicChoiceValid(publicHandoffConsent)
#endif
                        )
                    {
                        try
                        {
                            handoff.ApproveExit();
                            userStopped = true;
                            taskGeneration++;
                            return;
                        }
                        catch (IOException) { }
                        catch (InvalidOperationException) { }
                    }
                }
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    exitRequested = false;
                    SetStatus("安装交接已取消。请结束认证或服务操作后重试。", ToneWarn);
                    return;
                }
            }
#endif
            if (e.CloseReason == CloseReason.UserClosing && !exitRequested)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            if (e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.TaskManagerClosing)
            {
                userStopped = true; taskGeneration++; retryTimer.Stop(); activeTask = null;
                try { if (running != null && !running.HasExited) RequestStop(running); } catch { }
                return;
            }
            if (serviceBusy) { e.Cancel = true; exitRequested = false; RefreshOperationPermissions(); SetStatus("正在处理服务操作，请稍候……", ToneWarn, true); return; }
            if (running == null || running.HasExited) { userStopped = true; taskGeneration++; retryTimer.Stop(); activeTask = null; return; }
            e.Cancel = true;
            if (!stopping && DialogUI.Show(this, "退出将断开校园网认证，共享的热点也会断网。确定退出？", "退出澈知科技", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, confirm:"退出") != DialogResult.Yes) { exitRequested = false; RefreshOperationPermissions(); return; }
            // 核心可能在确认框期间已自行退出 (确认框会泵消息): 此时无需再等待, 直接放行关闭
            if (running.HasExited) { stopping = false; e.Cancel = false; return; }
            userStopped = true; retryTimer.Stop(); // 确认退出=停止意图：取消待执行的自动重试
            closingAfterStop = true;
            ShowFromTray();
            try { BeginStop(); } catch { exitRequested = false; closingAfterStop = false; RefreshOperationPermissions(); SetStatus("停止请求发送失败，窗口将保持开启。", ToneFail); }
        }

        // A09：程序重启后识别未完成的服务切换，向用户提供"经授权的恢复选项"（不擅自操作服务）
        private async Task PromptPendingServiceRecovery()
        {
            try
            {
                int generation = taskGeneration;
                var journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
                if (journal.Invalid)
                {
                    SetStatus("服务事务记录损坏，请手动核对天翼服务状态。", ToneWarn);
                    return;
                }
                if (journal.HasPending)
                {
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "上次服务事务未完成；请使用托盘菜单“核对遗留服务事务”。", ToneWarn);
                    return;
                }
                if (!journal.NeedsRecovery && !journal.Uncertain) return;
                string actual = await Task.Run((Func<string>)CurrentServiceState);
                if (HandoffCancelled(generation, false) || serviceBusy || connectCheckPending || activeTask != null) return;
                if (actual == "Running") { journal.ReconcileRunning(); return; }
                if (actual != "Stopped" || (!journal.NeedsRecovery && journal.StateBefore != "Running"))
                {
                    SetStatus("上次服务切换结果不确定，请手动核对当前服务状态。", ToneWarn);
                    return;
                }
                SetStatus("天翼后台服务已停止，存在尚未确认的恢复责任。", ToneWarn);
                if (DialogUI.Show(this, "检测到上次操作可能停止了原本运行的天翼服务。是否恢复？（需要管理员确认）",
                    "恢复天翼服务", MessageBoxButtons.YesNo, MessageBoxIcon.Question, confirm:"恢复服务") == DialogResult.Yes)
                    if (!HandoffCancelled(generation, false) && activeTask == null) await RunServiceAction(false);
            }
            catch { if (!IsDisposed) SetStatus("无法读取服务恢复记录，请手动核对。", ToneWarn); }
        }

        private static string IdentityReasonText(string reason)
        {
            switch (reason)
            {
                case "path_unresolved": return "无法解析官方程序路径";
                case "service_missing": return "未找到后台服务";
                case "unquoted_service_path": return "服务路径含空格但未加引号，存在启动歧义；请使用官方安装程序修复";
                case "file_missing": return "文件不存在";
                case "signature_untrusted": return "签名信任验证失败";
                case "signature_certificate_time_invalid": return "天翼签名证书或时间戳不在有效期内（0x800B0101），请核对系统时间并向校园网运营方获取有效签名版本";
                case "signature_chain_untrusted": return "Windows 无法建立受信任的天翼签名证书链";
                case "signature_digest_mismatch": return "天翼文件内容与数字签名不匹配";
                case "publisher_not_allowlisted": return "发布者尚未确认";
                case "signature_unavailable": return "无法读取数字签名";
                default: return "身份检查异常";
            }
        }

        private async Task<bool> LaunchOfficialAsync(int generation)
        {
            if (HandoffCancelled(generation, false)) return false;
            SetHandoff(ConnectionStates.HandoffState.Launching, "正在定位并验证官方天翼客户端……", ToneBusy, true);
            string client = await Task.Run((Func<string>)FindOfficialClient);
            string reason = await Task.Run(() => ServiceIdentity.VerificationReason(client));
            if (HandoffCancelled(generation, false)) return false;
            if (reason != "verified")
            {
                SetHandoff(ConnectionStates.HandoffState.Blocked, "后台服务已检查，但无法自动启动天翼客户端（" + IdentityReasonText(reason) + "）。请从开始菜单手动启动。", ToneWarn);
                return false;
            }
            var observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
            if (HandoffCancelled(generation, false)) return false;
            state.SetService(observation.Service);
            var decision = observation.Decide(ConnectionStates.HandoffIntent.Restore);
            if (decision == ConnectionStates.HandoffDecision.ExistingClient)
            { SetHandoff(ConnectionStates.HandoffState.OfficialRunning, HandoffMessage(decision), ToneInfo); return true; }
            if (decision != ConnectionStates.HandoffDecision.LaunchClient)
            { SetHandoff(ConnectionStates.HandoffState.Blocked, HandoffMessage(decision), ToneWarn); return false; }
            using (Process child = Process.Start(new ProcessStartInfo { FileName = client, WorkingDirectory = Path.GetDirectoryName(client), UseShellExecute = true }))
            {
                if (child == null)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "未能启动官方客户端，请从开始菜单打开。", ToneWarn); return false; }
            }
            // Process.Start returning a handle does not prove the UI appeared.
            var launchClock = Stopwatch.StartNew();
            while (launchClock.Elapsed.TotalSeconds < 8 && !HandoffCancelled(generation, false))
            {
                await Task.Delay(500);
                var current = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                if (HandoffCancelled(generation, false)) return false;
                state.SetService(current.Service);
                if (current.VisibleClient)
                {
                    SetHandoff(ConnectionStates.HandoffState.OfficialRunning, "已检测到经过身份验证的天翼窗口，请在官方客户端登录。", ToneOk);
                    return true;
                }
            }
            if (!HandoffCancelled(generation, false))
                SetHandoff(ConnectionStates.HandoffState.LaunchUnconfirmed,
                    "已发送启动请求，但尚未确认天翼窗口出现；请检查任务栏、托盘或开始菜单。", ToneWarn);
            return false;
        }

        private async Task<bool> RunServiceAction(bool forPrepare, bool fromConnect = false)
        {
            var rights = CurrentPermissions();
            if (exitRequested || (fromConnect ? !rights.CanPrepareForConnection : !rights.CanSwitch)) return false;
#if CHEZHI_LICENSED
            if (forPrepare && (authorizationLocked || licenseManagementPending || licenseGate.Busy)) return false;
#endif
            if (!fromConnect) { taskGeneration++; state.TrySetAuth(ConnectionStates.AuthState.Idle, "handoff request"); }
            if (!JournalAllowsNewAction()) return false;
            int generation = taskGeneration;
            serviceBusy = true; RefreshOperationPermissions();
            ServiceJournal journal = null;
            bool started = false;
            int? code = null;
            try
            {
#if CHEZHI_LICENSED
                if (forPrepare && (!await licenseGate.VerifyAsync(this, !fromConnect) || HandoffCancelled(generation, fromConnect)))
                {
                    if (!HandoffCancelled(generation, fromConnect)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message, ToneWarn);
                    return false;
                }
#endif
                var intent = forPrepare ? ConnectionStates.HandoffIntent.Prepare : ConnectionStates.HandoffIntent.Restore;
                SetHandoff(ConnectionStates.HandoffState.Checking, "正在检查天翼服务与进程……", ToneBusy, true);
                var observation = await WaitForHandoffAsync(intent, generation, fromConnect);
                if (observation == null || HandoffCancelled(generation, fromConnect)) return false;
                var decision = observation.Decide(intent);
                if (decision == ConnectionStates.HandoffDecision.Ready)
                { SetHandoff(ConnectionStates.HandoffState.Ready, "天翼客户端已退出，后台服务无需停止，可以连接。", ToneOk); return true; }
                if (decision == ConnectionStates.HandoffDecision.ExistingClient)
                { SetHandoff(ConnectionStates.HandoffState.OfficialRunning, HandoffMessage(decision), ToneInfo); return true; }
                if (decision == ConnectionStates.HandoffDecision.LaunchClient)
                {
                    if (DialogUI.Show(this, "无需切换后台服务，是否打开官方天翼客户端？", "恢复天翼",
                        MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                    { SetHandoff(ConnectionStates.HandoffState.None, "已取消打开天翼客户端。", ToneInfo); return false; }
                    return await LaunchOfficialAsync(generation);
                }
                if (decision != ConnectionStates.HandoffDecision.NeedStopService && decision != ConnectionStates.HandoffDecision.NeedStartService)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, HandoffMessage(decision), ToneWarn); return false; }
                string instructions = forPrepare
                    ? "天翼客户端已退出，但后台服务仍运行。请确认已断开天翼并关闭移动热点。继续将请求管理员权限停止后台服务。" +
                        (fromConnect ? " 准备成功后将自动继续本次认证。" : "")
                    : "请确认已停止澈知认证并关闭移动热点。继续将请求管理员权限启动天翼后台服务，然后打开官方客户端。";
                if (DialogUI.Show(this, instructions, forPrepare ? "准备连接" : "恢复天翼",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                { SetHandoff(ConnectionStates.HandoffState.None, "已取消服务切换。", ToneInfo); return false; }
                observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                if (HandoffCancelled(generation, fromConnect)) return false;
                state.SetService(observation.Service);
                if (observation.Decide(intent) != decision)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "确认期间天翼状态发生变化，未执行切换，请重试。", ToneWarn); return false; }
                string before = observation.Service == ConnectionStates.ServiceState.Running ? "Running" : "Stopped";
                journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
                if (journal.Invalid)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "服务事务记录损坏，需先人工核对，未执行切换。", ToneWarn); return false; }
                BootEvidence boot = await Task.Run((Func<BootEvidence>)ReadBootEvidence);
                if (HandoffCancelled(generation, fromConnect)) return false;
                if (boot == null)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "无法读取 Windows 启动代次，未执行服务切换。", ToneWarn); return false; }
#if CHEZHI_LICENSED
                if (forPrepare && (!await licenseGate.VerifyAsync(this, false) || HandoffCancelled(generation, fromConnect)))
                {
                    if (!HandoffCancelled(generation, fromConnect)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message, ToneWarn);
                    return false;
                }
                // Re-observe after the asynchronous license exchange.
                if (forPrepare)
                {
                    bool validated = await licenseGate.VerifyServiceAuthorizationAsync();
                    if (HandoffCancelled(generation, fromConnect)) return false;
                    if (!validated)
                    {
                        SetHandoff(ConnectionStates.HandoffState.Blocked,
                            "切换天翼服务需要当前卡密的有效离线授权。请联网核验并保存当前卡密后重试。", ToneWarn);
                        return false;
                    }
                    observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                    if (HandoffCancelled(generation, fromConnect) || observation.Decide(intent) != decision || !licenseGate.Allowed)
                        return false;
                }
#endif
                journal.Begin(forPrepare ? "prepare" : "restore", before, boot.Ticks, boot.Sequence);
                state.SetService(ConnectionStates.ServiceState.Transitioning);
                SetHandoff(forPrepare ? ConnectionStates.HandoffState.Preparing : ConnectionStates.HandoffState.Restoring, "请在弹出的管理员确认窗口中操作……", ToneBusy, true);
                string arguments = forPrepare ? "--admin-prepare" : "--admin-restore";
#if CHEZHI_LICENSED
                if (forPrepare)
                {
                    using (var identity = WindowsIdentity.GetCurrent())
                        arguments += " " + journal.OperationId + " " + identity.User.Value;
                }
#endif
                var info = new ProcessStartInfo { FileName = Application.ExecutablePath, Arguments = arguments, UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                Process child = Process.Start(info);
                if (child == null) throw new InvalidOperationException();
                started = true;
                bool transferred = false;
                string actual = null;
                try
                {
                    bool exited = await Task.Run(() => child.WaitForExit(60000));
                    if (!exited)
                    {
                        pendingServiceChild = child; pendingServiceJournal = journal; transferred = true;
                        if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked,
                            "服务操作超时，结果待确认。已取消后续自动连接或启动，程序将继续只读检查。", ToneWarn);
                        return false;
                    }
                    code = child.ExitCode;
                    string observed = await Task.Run(readServiceState);
                    if (MapServiceState(observed) == ConnectionStates.ServiceState.Unknown || MapServiceState(observed) == ConnectionStates.ServiceState.Transitioning)
                    {
                        pendingServiceChild = child; pendingServiceJournal = journal; transferred = true;
                        SetHandoff(ConnectionStates.HandoffState.Blocked, "服务操作已退出，但实际服务状态仍待确认；不会自动继续。", ToneWarn);
                        return false;
                    }
                    journal.Complete(code, observed, false);
                    actual = observed;
                }
                catch
                {
                    pendingServiceChild = child; pendingServiceJournal = journal; transferred = true;
                    throw;
                }
                finally { if (!transferred) child.Dispose(); }
                if (HandoffCancelled(generation, fromConnect)) return false;
                state.SetService(MapServiceState(actual));
                bool expected = forPrepare ? actual == "Stopped" || actual == "NotInstalled" : actual == "Running";
                if (journal.HasConfirmedOutcome && expected)
                {
                    if (forPrepare)
                    { SetHandoff(ConnectionStates.HandoffState.Ready, "准备完成，可以连接校园网。", ToneOk); return true; }
                    return await LaunchOfficialAsync(generation);
                }
                string failure = code == 0 || code == 10 ? "服务操作返回成功，但事务结果或实际状态未得到确认，请核对后重新选择操作。" : ServiceError(code ?? 25);
                if (code == 21)
                {
                    string reason = await Task.Run((Func<string>)ServiceVerificationReason);
                    if (HandoffCancelled(generation, fromConnect)) return false;
                    failure += " 当前只读检查：" + IdentityReasonText(reason) + "。";
                }
                SetHandoff(ConnectionStates.HandoffState.Blocked, failure, ToneWarn);
                return false;
            }
            catch (Win32Exception e)
            {
                if (!started && journal != null && journal.HasPending && e.NativeErrorCode == 1223)
                    try { journal.Complete(null, "unknown", true); } catch { }
                state.SetService(ConnectionStates.ServiceState.Unknown);
                if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, e.NativeErrorCode == 1223 ? "已取消管理员授权。" : "无法启动管理员操作或官方客户端，请重试。", ToneWarn);
                return false;
            }
            catch
            {
                state.SetService(ConnectionStates.ServiceState.Unknown);
                if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, "操作结果未知，请检查服务状态。", ToneWarn);
                return false;
            }
            finally
            {
                serviceBusy = pendingServiceChild != null;
                if (!serviceBusy && !IsDisposed && !Disposing && !exitRequested && generation != taskGeneration)
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "系统状态已变化，服务操作后续步骤已取消；请重新检查。", ToneWarn);
                RefreshOperationPermissions();
            }
        }

        private async Task PollTimedOutServiceAsync()
        {
            if (pollingService || pendingServiceChild == null || IsDisposed || Disposing) return;
            Process child = pendingServiceChild;
            pollingService = true;
            try
            {
                if (!child.HasExited) return;
                int code = child.ExitCode;
                string actual = await Task.Run(readServiceState);
                if (IsDisposed || Disposing) return;
                // A terminated helper is not proof that an SCM transition has settled.
                var observed = MapServiceState(actual);
                if (observed == ConnectionStates.ServiceState.Unknown || observed == ConnectionStates.ServiceState.Transitioning) return;
                pendingServiceJournal.Complete(code, actual, false);
                state.SetService(MapServiceState(actual));
                SetHandoff(ConnectionStates.HandoffState.Blocked,
                    "超时服务操作已结束（" + actual + "），请重新选择准备、连接或恢复；不会自动继续。", ToneWarn);
            }
            catch
            {
                if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, "服务操作结果仍无法确认；已保留事务记录。", ToneWarn);
                return;
            }
            finally { pollingService = false; }
            if (!IsDisposed && !Disposing && Object.ReferenceEquals(pendingServiceChild, child))
            {
                pendingServiceChild = null; pendingServiceJournal = null; child.Dispose();
                serviceBusy = false; RefreshOperationPermissions();
            }
        }

        private static string SourceRevision
        {
            get
            {
                var metadata = Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute),false).Cast<AssemblyMetadataAttribute>().FirstOrDefault(item => item.Key=="SourceCommit");
                return metadata!=null && metadata.Value!=null && metadata.Value.Length==40 ?
                    metadata.Value.Substring(0,10) : "未标记";
            }
        }
        private static string BuildLabel
        {
            get
            {
#if CHEZHI_UPDATE_PREVIEW
                string version = UpdateBuildInfo.Version;
#elif CHEZHI_LOCAL_PORTABLE_V1
                string version = LocalPortableVersion.Display;
#else
                string version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
#endif
#if CHEZHI_LICENSED
                return version + " · 授权候选版 · 核心 " + CoreHash.Substring(0, 10);
#else
                return version + " · 源码构建 · 核心 " + CoreHash.Substring(0, 10);
#endif
            }
        }

        private const string LoginPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
#if CHEZHI_PUBLIC_FIRST_INSTALL
        private const string LoginName = "CheZhiCampusPublic";
#else
        private const string LoginName = "CheZhiCampus";
#endif
        private static string LoginCommand { get { return "\"" + Application.ExecutablePath + "\""; } }
        private static bool LoginEnabled()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(LoginPath))
                return key != null && String.Equals(key.GetValue(LoginName) as string, LoginCommand, StringComparison.OrdinalIgnoreCase);
        }
        internal static void ChangeLogin(bool enable)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(LoginPath))
            {
                if (enable) key.SetValue(LoginName,LoginCommand);
                else if (LoginEnabled()) key.DeleteValue(LoginName,false);
            }
        }

        // A group owns its controls. Text reflows before the action moves below
        // it, keeping long authorization dates and diagnostic results readable.
        private sealed class PageGroup : Panel
        {
            private sealed class Entry
            {
                internal Label Title, Description;
                internal Control Action;
                internal int Top;
            }
            private readonly List<Entry> rows=new List<Entry>();
            private readonly Label heading;
            private bool arranging;
            private readonly bool hero;
            private readonly bool pair;

            internal PageGroup(FlowLayoutPanel body,string title,bool featured=false,bool pairColumns=false)
            {
                DoubleBuffered=true;
                ResizeRedraw=true;
                hero=featured; pair=pairColumns;
                Margin=new Padding(2,1,2,10);
                BackColor=featured ? Color.FromArgb(235,242,255) : Color.White;
                heading=HomeLabel(title,featured ? 16 : 11,true);
                Controls.Add(heading);
                body.Controls.Add(this);
                body.ClientSizeChanged+=ResizeToBody;
                ResizeToBody(body,EventArgs.Empty);
            }

            private void ResizeToBody(object sender,EventArgs args)
            {
                if(IsDisposed || Disposing) return;
                var body=(FlowLayoutPanel)sender;
                int gutter=body.AutoScroll && !body.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
                Width=Math.Max(140,body.ClientSize.Width-body.Padding.Horizontal-Margin.Horizontal-gutter-2);
                Arrange();
            }

            internal Label Add(string title,string description,Control action=null)
            {
                var entry=new Entry {
                    Title=HomeLabel(title,10,true),Description=HomeLabel(description,9,false),
                    Action=action
                };
                rows.Add(entry);
                Controls.AddRange(new Control[]{entry.Title,entry.Description});
                if(action!=null)
                {
                    action.AutoSize=false;
                    Controls.Add(action);
                }
                entry.Description.TextChanged+=delegate { Arrange(); };
                Arrange();
                return entry.Description;
            }

            private void Arrange()
            {
                if(arranging || Width<120 || IsDisposed || Disposing) return;
                arranging=true;
                SuspendLayout();
                try
                {
                    using(var g=CreateGraphics())
                    {
                        Func<int,int> px=n=>(int)Math.Ceiling(n*g.DpiY/96f);
                        int pad=px(Width<px(480) ? 12 : 18), gap=px(11), width=Width-2*pad;
                        int y=px(7);
                        if(heading.Text.Length>0)
                        {
                            int h=MeasureWrapped(g,heading.Text,heading.Font,width)+px(7);
                            heading.SetBounds(pad,y,width,h);
                            y+=h;
                        }
                        else heading.Visible=false;
                        bool columns=rows.Count==2 && (pair ? width>=px(490) :
                            width>=px(835) && Parent.ClientSize.Height<px(660));
                        int cell=columns ? (width-gap)/2 : width;
                        int rowBottom=y;
                        foreach(var row in rows)
                        {
                            row.Top=y;
                            int left=pad+(columns && row!=rows[0] ? cell+gap : 0);
                            int right=left+cell;
                            var button=row.Action;
                            int actionWidth=button==null ? 0 : button is CheckBox ? px(52) :
                                Math.Min(width,Math.Max(px(88),MeasureLine(g,button.Text,button.Font).Width+px(28)));
                            bool stack=button!=null && right-left-actionWidth<px(145);
                            int textWidth=Math.Max(1,right-left-(stack || button==null ? 0 : actionWidth+gap));
                            int measuredWidth=Math.Max(1,textWidth-px(10));
                            int th=Math.Max(row.Title.GetPreferredSize(new Size(measuredWidth,0)).Height,
                                MeasureWrapped(g,row.Title.Text,row.Title.Font,measuredWidth))+px(3);
                            int dh=row.Description.Text.Length==0 ? 0 :
                                Math.Max(row.Description.GetPreferredSize(new Size(measuredWidth,0)).Height,
                                    MeasureWrapped(g,row.Description.Text,row.Description.Font,measuredWidth))+px(4);
                            int ah=button==null ? 0 : Math.Max(px(35),button.Font.Height+px(12));
                            int breathing=Math.Min(px(16),Math.Max(0,(Parent.ClientSize.Height-px(525))/10));
                            int h=Math.Max(th+dh,stack ? 0 : ah)+px(14)+breathing;
                            int top=y+(h-th-dh)/2;
                            row.Title.SetBounds(left,top,textWidth,th);
                            row.Description.SetBounds(left,top+th,textWidth,dh);
                            if(button!=null)
                                button.SetBounds(stack ? left : right-actionWidth,stack ? y+h : y+(h-ah)/2,
                                    stack ? Math.Min(actionWidth,right-left) : actionWidth,ah);
                            rowBottom=Math.Max(rowBottom,y+h+(stack ? ah+gap : 0));
                            if(!columns) y=rowBottom;
                        }
                        Height=rowBottom+px(7);
                    }
                }
                finally { ResumeLayout(false); arranging=false; }
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g=e.Graphics;
                g.Clear(FormBgColor);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                using(var path=CreateRoundedPath(new Rectangle(0,0,Width-1,Height-1),18))
                using(var fill=new SolidBrush(BackColor))
                using(var line=new Pen(hero ? Color.FromArgb(213,228,250) : Color.FromArgb(227,232,243)))
                {
                    g.FillPath(fill,path); g.DrawPath(line,path);
                    foreach(var row in rows)
                    {
                        if(row==rows[0]) continue;
                        if(row.Top==rows[0].Top) g.DrawLine(line,Width/2,row.Top+5,Width/2,Height-14);
                        else g.DrawLine(line,row.Title.Left,row.Top,Width-20,row.Top);
                    }
                }
            }
        }


        private static ModernButton PageButton(string caption,Action click,bool primary=false)
        {
            var button=new ModernButton { Text=caption, CornerRadius=10,
                Kind=primary ? ButtonKind.Primary : ButtonKind.Normal };
            button.Click+=delegate { click(); };
            return button;
        }

        private static Button PanelButton(string caption)
        {
            return new ModernButton { CornerRadius=10, Kind=caption=="保存设置" ? ButtonKind.Primary : ButtonKind.Normal, Text=caption, AutoSize=true, Padding=new Padding(10,5,10,5), Margin=new Padding(0,6,10,6), UseVisualStyleBackColor=true };
        }
        private static Form DetailPanel(string title, out FlowLayoutPanel body)
        {
            var window = new Form { Text=title, AutoScaleDimensions=new SizeF(96,96), AutoScaleMode=AutoScaleMode.Dpi, Font=new Font("Microsoft YaHei UI",10F),
                StartPosition=FormStartPosition.CenterParent, ClientSize=new Size(535,480),
                MinimumSize=new Size(360,300), BackColor=FormBgColor, MinimizeBox=false, ShowInTaskbar=false };
            body = new FlowLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(0,1,3,6), AutoScroll=true,
                FlowDirection=FlowDirection.TopDown, WrapContents=false };
            var content=body;
            bool pending=false;
            content.ClientSizeChanged+=delegate {
                if(pending || !content.IsHandleCreated || content.Disposing || content.IsDisposed) return;
                pending=true;
                content.BeginInvoke((MethodInvoker)delegate {
                    pending=false;
                    if(!content.IsDisposed && !content.Disposing) content.PerformLayout();
                });
            };
            window.Controls.Add(body);
            return window;
        }
        internal sealed class PreferenceSwitch : CheckBox
        {
            internal PreferenceSwitch()
            {
                SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
                Cursor=Cursors.Hand;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g=e.Graphics;
                g.Clear(BackColor);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                int h=(int)Math.Ceiling(25*g.DpiY/96),w=h*7/4;
                int x=Width-w-3,y=(Height-h)/2;
                if (!String.IsNullOrEmpty(Text))
                {
                    int width=Math.Max(1,x-(int)Math.Ceiling(10*g.DpiX/96));
                    int lines=MeasureWrapped(g,Text,Font,width);
                    TextRenderer.DrawText(g,Text,Font,new Rectangle(0,Math.Max(0,(Height-lines)/2),width,lines),
                        Enabled ? ForeColor : SystemColors.GrayText,TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix);
                }
                using(var track=CreateRoundedPath(new Rectangle(x,y,w,h),h/2))
                using(var fill=new SolidBrush(Checked ? Color.FromArgb(46,201,95) : Color.FromArgb(205,212,226)))
                    g.FillPath(fill,track);
                g.FillEllipse(Brushes.White,Checked ? x+w-h+2 : x+2,y+2,h-4,h-4);

                if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,ClientRectangle);
            }
        }

        private static CheckBox Option(PageGroup group,string title,string hint,bool value)
        {
            var check=new PreferenceSwitch { AccessibleName=title, Checked=value };
            group.Add(title,hint,check);
            return check;
        }

        private static void CheckSettingsLayout(Form dialog, FlowLayoutPanel body, Button apply)
        {
            dialog.Show();
            int cases=0;
            foreach (float scale in new float[] { 1F, 1.5F, 2F })
            {
                Font original=dialog.Font;
                using (var font=new Font(original.FontFamily, original.Size*scale, original.Style))
                {
                    dialog.Font=font;
                    foreach (var size in new[] { new Size(535,480), new Size(360,300), new Size(720,620) })
                    {
                        dialog.ClientSize=size;
                        Application.DoEvents();
                        Rectangle before=apply.Parent.RectangleToScreen(apply.Bounds);
                        foreach (int position in new[] { 0, body.VerticalScroll.Maximum })
                        {
                            body.AutoScrollPosition=new Point(0,position);
                            Application.DoEvents();
                            var bounds=apply.Parent.RectangleToScreen(apply.Bounds);
                            if (!apply.Visible || !apply.Enabled || bounds!=before ||
                                !dialog.RectangleToScreen(dialog.ClientRectangle).Contains(bounds) ||
                                !apply.Parent.RectangleToScreen(apply.Parent.ClientRectangle).Contains(bounds) ||
                                bounds.Top<body.RectangleToScreen(body.ClientRectangle).Bottom ||
                                (position>0 && body.Controls[body.Controls.Count-2].Bottom>body.ClientSize.Height) ||
                                bounds.Height<apply.GetPreferredSize(Size.Empty).Height || body.Height<=0)
                            {
                                Console.WriteLine("SETTINGS_LAYOUT_FAIL case={0} scale={1} scroll={2} client={3} body={4} last={5} before={6} save={7} preferred={8} footer={9}",
                                    cases,scale,position,dialog.ClientSize,body.ClientRectangle,body.Controls[body.Controls.Count-2].Bounds,
                                    before,bounds,apply.GetPreferredSize(Size.Empty),apply.Parent.ClientRectangle);
                                throw new InvalidOperationException("Settings save control clipped or scrolled.");
                            }
                            cases++;
                        }
                    }
                    dialog.Font=original;
                }
            }
            dialog.Hide();
            Console.WriteLine("SETTINGS_SAVE_VISIBLE_PASS cases="+cases);
        }

        internal void ShowPreferences() { ShowPreferencesPage(isSelfTest); }

        private void ShowPreferencesPage(bool checkLayout)
        {
            FlowLayoutPanel body;
            var dialog=DetailPanel("偏好设置",out body);

            bool startup=false;
            try { if (!isSelfTest) startup=LoginEnabled(); } catch (Exception) { }
            var startupGroup=new PageGroup(body,"启动与连接");
            var login=Option(startupGroup,"登录时启动","登录 Windows 后打开澈知。",startup);
            var auto=Option(startupGroup,"自动连接","启动后使用已保存的账号。切换服务仍需确认。",autoConnect);
            var retry=Option(startupGroup,"断线重试","网络探测失败后最多重试两次。",reconnect);
            var display=new PageGroup(body,"网络显示");
            var chart=Option(display,"实时网速","在主页显示最近 60 秒的上传和下载曲线。",chartEnabled);
            var latency=Option(display,"公网延迟","联网时每 5 秒探测 223.5.5.5，关闭后显示网关延迟。",publicPing);
#if CHEZHI_PUBLIC_FIRST_INSTALL
            var updatesGroup=new PageGroup(body,"软件更新");
            bool initialUpdates=!isSelfTest && PublicUpdatesEnabled;
            int settingsUpdateGeneration=publicUpdateConsentGeneration;
            var automaticUpdates=Option(updatesGroup,"自动检查更新","发现新版本时通知。下载与安装由你确认。",initialUpdates);
            automaticUpdates.Enabled=UpdateBuildInfo.PublicUpdatesConfigured;
#endif
#if CHEZHI_LICENSED
            string summary=isSelfTest ? null : licenseGate.DisplaySummary;
#else
            string summary=null;
#endif
            if (isSelfTest)
                summary="在线核验已通过。卡密实际有效期：永久有效。\r\n离线授权至 2026-12-19 12:18（剩余约 163 小时 36 分钟）";
            if(!String.IsNullOrEmpty(summary))
            {
                var authorization=new PageGroup(body,"");
                authorization.Add("自动连接所需授权",summary);
            }
            // Recalculate the scroll range after wrapped controls finish resizing.
            body.Controls.Add(new Panel { Size=new Size(1,body.Padding.Bottom+10), Margin=Padding.Empty });
            var apply=PanelButton("保存设置");
            var cancel=PanelButton("取消");
            cancel.Click+=delegate {Navigate(Workspace.Home);};
            var footer=new FlowLayoutPanel { Dock=DockStyle.Bottom, AutoSize=true,
                AutoSizeMode=AutoSizeMode.GrowAndShrink, WrapContents=false, Padding=new Padding(20,4,12,6) };
            footer.FlowDirection=FlowDirection.RightToLeft;
            footer.Controls.Add(apply); footer.Controls.Add(cancel);
            dialog.Controls.Add(footer);
            if (checkLayout) { using(dialog) CheckSettingsLayout(dialog,body,apply); return; }
            apply.Click+=delegate {
                if(resourcesDisposed || isSelfTest) return;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                if (automaticUpdates.Checked!=initialUpdates &&
                    settingsUpdateGeneration!=publicUpdateConsentGeneration)
                {
                    initialUpdates=PublicUpdatesEnabled;
                    automaticUpdates.Checked=initialUpdates;
                    settingsUpdateGeneration=publicUpdateConsentGeneration;
                    DialogUI.Show(this,"更新检查设置已在其他入口更改。已显示最新值，请核对后再保存。",
                        "设置",MessageBoxButtons.OK,MessageBoxIcon.Information);
                    return;
                }
#endif
                try
                {
                    if (login.Checked!=startup) ChangeLogin(login.Checked);
                    using (var key=Registry.CurrentUser.CreateSubKey(PrefPath))
                    {
                        key.SetValue("PublicPing",latency.Checked?1:0);
                        key.SetValue("Chart",chart.Checked?1:0);
                        key.SetValue("Reconnect",retry.Checked?1:0);
                        key.SetValue("AutoConnect",auto.Checked?1:0);
                    }
                    publicPing=latency.Checked; chartEnabled=chart.Checked; reconnect=retry.Checked; autoConnect=auto.Checked;
                    if (!reconnect && state.Auth==ConnectionStates.AuthState.RetryScheduled) BeginStop();
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    bool updatesChanged=automaticUpdates.Checked!=initialUpdates &&
                        automaticUpdates.Checked!=PublicUpdatesEnabled;
                    if (updatesChanged && !SetPublicUpdatesEnabled(automaticUpdates.Checked))
                        throw new IOException("无法保存更新设置。");
#endif
                    ResetLinkMetrics(); Navigate(Workspace.Home);
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    if (updatesChanged && PublicUpdatesEnabled) CheckStartupUpdate();
#endif
                }
                catch (Exception) { DialogUI.Show(this,"部分设置未能保存，请重新打开设置核对。","设置",MessageBoxButtons.OK,MessageBoxIcon.Warning); }
            };
            ShowDetail(dialog,5);
        }

        private static string MonitorSummary()
        {
            try
            {
                using (var key=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\CheZhiTech\HotspotDnsMonitor"))
                {
                    if (key==null) return "未检测到热点 DNS 监控配置";
                    var outcome=key.GetValue("LastOutcome") as string;
                    string text;
                    switch (outcome)
                    {
                        case "healthy": text="已匹配，解析正常"; break;
                        case "recovered": text="已恢复"; break;
                        case "hotspot-not-enrolled": text="热点或上游与登记不符"; break;
                        case "hotspot-inactive-or-unsupported": text="未开启或不支持"; break;
                        case "upstream-unavailable": text="上游解析异常"; break;
                        case "automatic-repair-already-attempted": case "automatic-repair-cooldown": text="已尝试恢复，等待复查"; break;
                        case null: return "检测到监控配置，尚无新版检查记录";
                        default: text="未确认恢复，请检查热点"; break;
                    }
                    DateTimeOffset time,repair;
                    string stamp=DateTimeOffset.TryParse(key.GetValue("LastCheckUtc") as string,out time) ?
                        time.LocalDateTime.ToString("MM-dd HH:mm") : "时间未知";
                    return "热点 DNS 上次检查 "+stamp+" · "+text+
                        (DateTimeOffset.TryParse(key.GetValue("LastAttemptUtc") as string,out repair) ?
                        "\r\n上次尝试恢复 "+repair.LocalDateTime.ToString("MM-dd HH:mm") : "");
                }
            }
            catch (Exception) { return "无法读取热点监控状态"; }
        }
        private static string CheckNetworkNow()
        {
            var link=ReadDefaultLink(null,true,false);
            string lines = "未读到默认 IPv4 路由";
            if (link != null)
            {
                var type = link.Adapter.NetworkInterfaceType;
                const int proprietaryVirtualIanaType = 53;
                string kind = type == NetworkInterfaceType.Tunnel || (int)type == proprietaryVirtualIanaType
                    ? "虚拟接口" : "接口";
                lines = "默认 IPv4 路由 · " + kind + " " + link.Index + "，网关延迟 " + Latency(link.LatencyMs);
            }
            try
            {
                var query=System.Net.Dns.GetHostAddressesAsync("www.apple.com.cn");
                if (query.Wait(3000))
                    lines+=query.Result.Length>0?"\r\n电脑 DNS 解析成功":"\r\n电脑 DNS 未返回地址";
                else
                {
                    ObserveDnsAsync(query);
                    lines+="\r\n电脑 DNS 响应超时";
                }
            }
            catch (Exception) { lines+="\r\n电脑 DNS 解析失败"; }
            return lines+"\r\n"+ReadHotspot()+"\r\n"+MonitorSummary();
        }
        private static async void ObserveDnsAsync(Task query)
        {
            try { await query.ConfigureAwait(false); } catch (Exception) { }
        }
        private void ShowNetworkPanel()
        {
            FlowLayoutPanel body;
            var dialog=DetailPanel("网络诊断与流量",out body);
            var test=PanelButton("重新检测");
            var overview=new PageGroup(body,"",true);
            var statusLine=overview.Add("校园网连接",state.PillText,test);
            var traffic=new PageGroup(body,"流量统计",false,true);
            traffic.Add("本次连接","下载  "+Bytes(downSession)+"      上传  "+Bytes(upSession));
            traffic.Add("今日累计","下载  "+Bytes(downToday)+"      上传  "+Bytes(upToday));
            tips.SetToolTip(traffic,"按默认网卡估算，包含其他应用。休眠或切换网卡时可能少计。");
            var checks=new PageGroup(body,"检测结果");
            var adapter=checks.Add("网卡与网关","等待检测");
            var dns=checks.Add("电脑 DNS","等待检测");
            var sharing=checks.Add("移动热点","等待检测");
            checks.Add("诊断报告","导出前可预览脱敏内容。",PageButton("预览报告",delegate { ExportDiagnostics(); }));
            test.Click+=async delegate {
                test.Enabled=false;
                adapter.Text=dns.Text=sharing.Text="正在检测…";
                string result;
                try { result=await Task.Run((Func<string>)CheckNetworkNow); }
                catch (Exception) { result="未完成检测，请重试。"; }
                if (dialog.IsDisposed || !dialog.Visible || resourcesDisposed) return;
                statusLine.Text="当前状态    "+state.PillText+"    ·    "+
                    (state.Network==ConnectionStates.NetworkState.InternetAvailable ? "核心已确认互联网可达" :
                     state.Network==ConnectionStates.NetworkState.AuthenticationRequired ? "网络要求认证" : "暂无有效互联网探测结果");
                string[] parts=result.Split(new[]{"\r\n"},3,StringSplitOptions.None);
                adapter.Text=parts[0];
                dns.Text=parts.Length>1 ? parts[1] : "暂无结果";
                sharing.Text=parts.Length>2 ? parts[2] : "暂无结果";
                test.Enabled=true;
            };
            dialog.Shown+=delegate { if (!isSelfTest) test.PerformClick(); };
            ShowDetail(dialog,3);
        }

#if CHEZHI_LOCAL_PORTABLE_V1 && CHEZHI_LICENSE_UI_TEST
        internal void CheckLocalPortableVersionForTest()
        {
            RequireFixture(railVersion.Text == "版本  1.0.0", "local portable sidebar version");
            ShowAboutPage();
            RequireFixture(HasVersionLabel(this), "local portable About page version");
            Console.WriteLine("PASS rendered sidebar and About display 1.0.0");
        }

        private static bool HasVersionLabel(Control parent)
        {
            foreach (Control child in parent.Controls)
                if (child.Text.StartsWith("1.0.0 · 授权候选版", StringComparison.Ordinal) ||
                    HasVersionLabel(child)) return true;
            return false;
        }
#endif

        private void ShowAboutPage()
        {
            FlowLayoutPanel body;
            var page=DetailPanel("关于澈知",out body);
            var intro=new PageGroup(body,"澈知科技",true);
            intro.Add("校园网客户端",BuildLabel+"   ·   构建 "+SourceRevision);
            var support=new PageGroup(body,"帮助与维护");
#if CHEZHI_UPDATE_PREVIEW
#if CHEZHI_PUBLIC_FIRST_INSTALL
            if (!isSelfTest)
                support.Add("软件更新","查看当前版本与可用的更新信息。",PageButton("检查更新",ShowPublicUpdatePanel));
#else
            foreach(ToolStripItem entry in trayMenu.Items)
            {
                if(entry.Text!="检查更新") continue;
                var target=entry;
                support.Add("软件更新","查看当前版本与可用的更新信息。",PageButton("检查更新",delegate { target.PerformClick(); }));
            }
#endif
#endif
            support.Add("使用指南与许可","了解首次连接、服务恢复和第三方组件许可。",PageButton("阅读说明",ShowAbout));
            var app=new PageGroup(body,"");
            app.Add("退出澈知","退出会停止认证。只想收起窗口，请点击右上角的关闭按钮。",PageButton("退出程序",delegate { exitRequested=true; Close(); }));
            ShowDetail(page,6);
        }

        private void ShowAbout()
        {
            string text = "澈知科技 " + BuildLabel + " · 提交 " + SourceRevision + "\r\n\r\n使用指南\r\n\r\n【首次连接】\r\n1. 在天翼客户端里断开并完全退出，关闭移动热点；\r\n2. 输入校园网账号和密码，点击“立即连接”；\r\n3. 如提示天翼后台服务仍在运行，按提示确认管理员操作，程序会继续连接；\r\n4. 连接成功后，到 Windows 设置开启移动热点即可共享。\r\n\r\n【状态说明】\r\n· “正在等待接入校园网”：还没检测到校园网，请检查网线/Wi-Fi；\r\n· “已联网”：正在沿用现有校园网会话，可直接上网。本次未重新验证账号密码；\r\n  程序会保持运行，该会话失效后自动用你保存的账号重新认证；\r\n· “已认证”：本程序已完成认证并持续保持在线。\r\n\r\n【日常使用】\r\n· 关闭窗口＝最小化到托盘继续运行，双击托盘图标可重新打开；\r\n· 退出请用托盘菜单的“退出程序”；\r\n· 想换回官方客户端：先关热点、停止认证，再点“恢复天翼”；\r\n· 电脑重启后可直接点击“立即连接”。如需单独切换服务，可使用“准备连接”。\r\n\r\n【账号安全】\r\n· 账号密码用当前 Windows 用户加密保存，仅本人可读取；\r\n· 输入框右侧“显示”可查看密码，托盘菜单可删除保存记录；\r\n· 运行期间凭据仍会短暂存在于内存中。\r\n\r\n【风险须知】\r\n认证协议为明文 HTTP，密码的加密密钥内嵌于所有客户端中——同一校园网内的窃听者抓到登录报文即可还原密码。请勿在其它场合复用本密码。\r\n\r\n———— 以下为第三方组件许可 ————\r\n\r\n";
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(LicenseResource))
            using (var reader = s == null ? null : new StreamReader(s, Encoding.UTF8))
            {
                if (reader != null) text += reader.ReadToEnd(); // 资源缺失时仅显示使用指南
            }
            DialogUI.Document(this,"使用说明与开源许可",text,false);
        }
    }
}
