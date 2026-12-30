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

internal static partial class Program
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
                try { PreferenceStore.ChangeLogin(false, Application.ExecutablePath); } catch (Exception) { }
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
}
