using System;
using System.Diagnostics;
using System.Windows.Forms;

// Exercise only form layout and synthetic counters. Never launch the service or core.
internal static class DesktopExperienceSmoke
{
    private static void CheckAdaptiveDetails(bool dark)
    {
        using (var prompt=DialogUI.UnsavedSettings())
        {
            if (prompt.AcceptButton!=prompt.CancelButton || prompt.CancelButton.DialogResult!=DialogResult.Cancel)
                throw new Exception("Unsaved settings must default to continuing the edit");
            int outcomes=0;
            foreach (Control child in prompt.Controls)
                if (child is FlowLayoutPanel)
                    foreach (Button action in child.Controls)
                        outcomes|=1<<(int)action.DialogResult;
            if (outcomes!=((1<<(int)DialogResult.Cancel)|(1<<(int)DialogResult.Yes)|(1<<(int)DialogResult.No)))
                throw new Exception("Missing settings choice");
        }
        using (var modal=new Form())
        {
            var body=DialogUI.Reading("测试");
            DialogUI.Frame(modal,"确认安装更新",478,240,body,DialogUI.ActionButton("继续",true));
            foreach (bool mode in new[]{!dark,dark})
            {
                DesktopTheme.Dark=mode;
                if (modal.BackColor!=DesktopTheme.FormBgColor || body.BackColor!=DesktopTheme.CardBgColor ||
                    body.ForeColor!=DesktopTheme.Ink || body.Parent.BackColor!=body.BackColor)
                    throw new Exception("Stale dialog theme");
            }
        }
        using (var body=new FlowLayoutPanel { Width=245,Height=480 })
        {
            var group=new PageGroup(body,"诊断");
            var action=DialogUI.ActionButton("刷新");
            var description=group.Add("连接状态","请核对当前网络",action);
            int shortHeight=group.Height;
            action.Text="重新检查本机网络连接与移动热点共享状态并查看诊断报告";
            if (group.Height<=shortHeight || action.Top<description.Bottom || action.Right>group.ClientSize.Width ||
                action.Bottom>group.Height || action.Height<2*action.Font.Height)
                throw new Exception("Long action did not reflow");
            action.Text="刷新";
            if (group.Height!=shortHeight) throw new Exception("Stale row height");
        }
        Console.WriteLine("ADAPTIVE_DETAILS_PASS dark="+dark);
    }
    private static bool CheckReceipt(string display, string reply, string expected)
    {
        string nonce = new string('a', 64);
        var start = new ProcessStartInfo(Application.ExecutablePath, "--chezhi-update-health " + nonce) {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (display == null) start.EnvironmentVariables.Remove("CHEZHI_UPDATE_DISPLAY");
        else start.EnvironmentVariables["CHEZHI_UPDATE_DISPLAY"] = display;
        using (var child = Process.Start(start))
        {
            child.StandardInput.Write(reply + "\n");
            child.StandardInput.Close();
            if (!child.WaitForExit(5000)) { child.Kill(); return false; }
            return child.ExitCode == 0 &&
                child.StandardOutput.ReadLine() == "health-v1 1.0.4 " + nonce &&
                child.StandardOutput.ReadLine() == expected;
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--self-test-stub")
        {
            return Program.StubTestChild();
        }
        if (args.Length == 2 && args[1] == "--ui-stress-fixture")
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Control.CheckForIllegalCrossThreadCalls = true;
            int result = 27;
            using (var window = new Program.MainWindow(args[0],true))
            {
                window.ShowInTaskbar = false;
                window.Opacity = 0;
                window.Shown += async delegate {
                    try { if (await window.CheckUiStressForTestAsync()) result = 0; }
                    catch (Exception error) { Console.WriteLine("UI_STRESS_ERROR " + error.GetType().Name + " " + error.StackTrace); }
                    finally { Application.ExitThread(); }
                };
                Application.Run(window);
            }
            return result;
        }
        if (args.Length == 2 && args[1] == "--service-recovery-fixture")
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var recovery = new Program.MainWindow(args[0],true))
            {
                recovery.ShowInTaskbar=false;
                recovery.Opacity=0;
                // Keep the WinForms synchronization context alive across every
                // await in the locked-journal recovery fixture.
                using (var loop = new ApplicationContext())
                {
                    bool recovered=false;
                    recovery.Shown += delegate {
                        recovery.BeginInvoke((Action)delegate {
                            try { recovered=recovery.CheckServiceRecoveryForTest(System.IO.Path.GetDirectoryName(Application.ExecutablePath)); }
                            finally { loop.ExitThread(); }
                        });
                    };
                    recovery.Show();
                    Application.Run(loop);
                    if (!recovered) return 26;
                }
            }
            return 0;
        }
        if (args.Length == 2)
        {
            string nonce = DesktopUpdateHealth.GetNonce(args);
            if (nonce == null) return 3;
            bool committed = DesktopUpdateHealth.WaitForCommit("1.0.4", nonce);
            if (committed != (DesktopUpdateHealth.StartupDisplay != null)) return 4;
            Console.WriteLine(DesktopUpdateHealth.StartupDisplay ?? "none");
            return 0;
        }
        // Framework Process.StandardInput uses Console.InputEncoding. The
        // updater sends a byte-exact command without a UTF-8 preamble.
        Console.InputEncoding=new System.Text.UTF8Encoding(false);
        if (!CheckReceipt("installed", "abort", "none") ||
            !CheckReceipt(null, "commit", "confirmed") ||
            !CheckReceipt("restored", "commit", "restored") ||
            !CheckReceipt("unchanged", "commit", "unchanged") ||
            !CheckReceipt("installed", "commit", "installed")) return 5;
        Console.WriteLine("UPDATE_DISPLAY_HANDSHAKE_PASS");
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var themes = new ThemeManager();
        themes.Preview = ThemeMode.Dark;
        if (!themes.Resolve(ThemeMode.Light,()=>false,false) ||
            themes.Resolve(ThemeMode.Light,()=>true,true)) return 24;
        themes.Preview = null;
        if (!themes.Resolve(ThemeMode.SystemDefault,()=>true,false) ||
            themes.Resolve(ThemeMode.Light,()=>true,false)) return 25;
        foreach (bool dark in new[] { false, true })
        {
            DesktopTheme.Dark = dark;
            CheckAdaptiveDetails(dark);
            var saved = new DesktopPreferences(true, false, true, false,
                quietStart:true, closeToTray:false, notifyConnected:true, notifyOffline:false,
                notifyFailed:true, notifyRestored:false, trayHint:true, binaryUnits:true,
                rememberWindow:false, followTheme:dark);
            var page = new PreferencesPage(saved, false, true, true, null, "test", delegate { });
            using (page.Window)
            {
                if (page.Changed(saved, false, true)) return 6;
                if (!(page.Theme is AdaptiveDeviceCombo) || page.Theme.ItemHeight<page.Theme.Font.Height) return 30;
                page.ExtendedWait.Checked=true;
                if (!page.Changed(saved,false,true) || !page.Selection().ExtendedWait) return 28;
                page.Reload(saved);
                if (page.ExtendedWait.Checked) return 29;
                page.Theme.SelectedIndex = (int)ThemeMode.Dark;
                if (!page.Changed(saved,false,true) || page.Selection().Theme != ThemeMode.Dark) return 21;
                page.Reload(saved);
                page.Login.Checked = true;
                if (!page.Changed(saved, false, true)) return 7;
                page.Login.Checked = false;
                page.Updates.Checked = false;
                if (!page.Changed(saved, false, true)) return 8;
                page.Updates.Checked = true;
                page.Reload(DesktopPreferences.Defaults);
                if (!page.Changed(saved, false, true)) return 9;
                page.Reload(saved);
                if (page.Changed(saved, false, true)) return 10;
            }
            using (var projection = new Program.MainWindow(args[0], true))
            {
                projection.ShowInTaskbar=false;
                projection.Opacity=0;
                projection.Show();
                Application.DoEvents();
                if (!projection.CheckRecoveryProjection()) return 31;
            }
            using (var window = new Program.MainWindow(args[0], true))
            {
                window.ShowInTaskbar = false;
                window.Opacity = 0;
                bool ready = false;
                window.VisibleChanged += delegate { if (window.Visible) ready = window.CheckInitialFrameForTest(); };
                var handle = window.Handle;
                window.Show();
                if (!ready) return 15;
                Application.DoEvents();
                if (!window.CheckInitialFrameForTest()) return 16;
                Console.WriteLine("INITIAL_FRAME_PASS");
                if (!window.CheckThemeForTest()) return 22;
                Console.WriteLine("THEME_SWITCH_PASS");
                if (!window.CheckHomeLayoutForTest()) return 23;
                Console.WriteLine("HOME_LAYOUT_PASS requests=50 layouts=1 repeat_measurements=0");
                if (!window.CheckPageScrollForTest()) return 17;
                if (!window.CheckSlowEnvironmentForTest()) return 20;
                Console.WriteLine("SLOW_ENVIRONMENT_PASS");
                if (!window.CheckCancelObservationForTest()) return 23;
                Console.WriteLine("CANCEL_OBSERVATION_PASS");
                if (!window.CheckLaunchResponsivenessForTest()) return 19;
                Console.WriteLine("LAUNCH_RESPONSIVENESS_PASS");
                if (!window.CheckInstallStopForTest()) return 18;
                if (!window.CheckCoreEventLifecycleForTest()) return 11;
                var power = window.CheckPowerRetryForTestAsync();
                var clock = Stopwatch.StartNew();
                while (!power.IsCompleted && clock.ElapsedMilliseconds < 5000) Application.DoEvents();
                if (!power.IsCompleted || !power.Result) return 12;
                Console.WriteLine("RETRY_POWER_PASS");
                if (!window.CheckAdaptiveLayoutForTest()) return 1;
                window.ShowPreferences();
                if (!window.CheckNetworkMetricsForTest()) return 2;
                if (!window.CheckHandoffCancellationForTest()) return 13;
                if (!window.CheckHandoffCancellationForTest(true)) return 14;
                if (!window.CheckOperationProjectionForTest()) return 32;
                Console.WriteLine("DESKTOP_EXPERIENCE_PASS dark=" + dark);
            }
        }
        return 0;
    }
}
