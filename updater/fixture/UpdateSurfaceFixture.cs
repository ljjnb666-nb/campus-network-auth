using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static class ManualInstallerBuild
{
    internal const string Version = "1.0.8";
    internal static readonly Dictionary<string,string> ExpectedFiles = new Dictionary<string,string>();
}

internal static class UpdateSurfaceFixture
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    private static T Field<T>(object owner, string name)
    {
        return (T)owner.GetType().GetField(name, PrivateInstance).GetValue(owner);
    }

    private static void Wait(Func<bool> ready, string failure)
    {
        var clock = Stopwatch.StartNew();
        while (!ready() && clock.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(10); }
        Require(ready(), failure);
    }

    private static void Snapshot(Form window, string evidence, string name)
    {
        if (String.IsNullOrEmpty(evidence)) return;
        using (var bitmap = new Bitmap(window.Width, window.Height)) {
            window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(evidence, name + ".png"));
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try {
            string evidence = args.Length == 0 ? null : args[0];
            string baseline = args.Length < 2 ? null : Path.GetFullPath(args[1]);
            Directory.SetCurrentDirectory(AppDomain.CurrentDomain.BaseDirectory);
            if (baseline != null) CheckPinnedRollback(baseline);
            using (var main = new Program.MainWindow(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture-user"), true)) {
                bool preparedAtShow = false;
                main.VisibleChanged += delegate {
                    if (main.Visible) preparedAtShow = Field<bool>(main, "initialFramePrepared") &&
                        Field<Panel>(main, "home").ClientSize.Width > 0;
                };
                main.Show();
                Require(preparedAtShow && main.Visible, "visible main frame was not prepared");
                Snapshot(main, evidence, "main-initial");
                main.Close();
                Require(!main.Visible && !main.IsDisposed, "main did not hide to tray");
                main.ShowFromTray();
                Require(main.Visible && preparedAtShow, "tray reopen did not reuse prepared surface");
                main.WindowState = FormWindowState.Minimized;
                main.ShowFromTray();
                Require(main.WindowState != FormWindowState.Minimized, "taskbar-style restore failed");
                Field<Button[]>(main, "navigation")[1].PerformClick();
                Require(Field<Panel>(main, "scrollRoot").Visible && !Field<Panel>(main, "home").Visible, "account page did not replace home");
                Field<Button[]>(main, "navigation")[0].PerformClick();
                Require(Field<Panel>(main, "home").Visible, "home did not return");
                Require(main.CheckAdaptiveLayoutForTest(), "adaptive layout regression");
            }

            Environment.SetEnvironmentVariable("MANUAL_FIXTURE", "interrupted");
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            using (var update = new UpdatePanel(new UpdatePanel.Offer {
                version = "1.0.9", offer_sha256 = new string('a',64), bytes = 25165824, notes = "更新传输与安装体验"
            }, onInstall: _ => System.Threading.Tasks.Task.FromResult(false))) {
                update.Show();
                Field<Button>(update, "download").PerformClick();
                var stage = Field<Label>(update, "state");
                try { Wait(() => stage.Text.Contains("自动重连"), "transfer progress not shown"); }
                catch (InvalidOperationException ex) { throw new InvalidOperationException(ex.Message + ": " + stage.Text); }
                var bar = Field<ProgressBar>(update, "transferBar");
                Require(bar.Visible && bar.Value == 500 && bar.Height >= 10, "transfer progress geometry or value");
                Snapshot(update, evidence, "update-reconnecting");
                Field<Button>(update, "cancel").PerformClick();
                Wait(() => File.Exists("stage-cancelled") &&
                    (int)typeof(UpdatePanel).GetField("helperInUse", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) == 0,
                    "transfer helper was not cancelled and released");
            }

            bool captured = false;
            using (var inspect = new System.Windows.Forms.Timer { Interval = 30 }) {
                inspect.Tick += delegate {
                    var window = Application.OpenForms.Cast<Form>().FirstOrDefault(form => form.AccessibleName == "安装澈知科技（夹具）");
                    if (window == null || captured) return;
                    var card = window.Controls.OfType<TableLayoutPanel>().Single();
                    var bar = card.Controls.OfType<ProgressBar>().Single();
                    if (!card.GetControlFromPosition(0,0).Text.Contains("核验")) return;
                    captured = bar.Style == ProgressBarStyle.Marquee && bar.Visible && bar.ClientSize.Width > 0;
                    Snapshot(window, evidence, "manual-install-verifying");
                };
                inspect.Start();
                ManualInstaller.ShowInstallProgress("安装澈知科技（夹具）", report => {
                    WaitForFileStage(report);
                });
            }
            Require(captured, "installer indeterminate verification phase not shown");
            Console.WriteLine("PASS public main first visible layout, tray, native restore, navigation, adaptive layout, transfer UI and installer phase UI");
            return 0;
        } catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void WaitForFileStage(Action<string> report)
    {
        report("正在核验已安装的版本和文件");
        Thread.Sleep(500);
    }

    private static void CheckPinnedRollback(string baseline)
    {
        string scratch = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "rollback-fixture");
        string root = Path.Combine(scratch, ManualInstaller.Product);
        string current = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
        string journal = Directory.CreateDirectory(Path.Combine(scratch, "journal")).FullName;
        string desktop = Directory.CreateDirectory(Path.Combine(scratch, "desktop")).FullName;
        string start = Directory.CreateDirectory(Path.Combine(scratch, "start")).FullName;
        var previous = Version.Parse("1.0.3");
        const string helper = "CheZhi.Update.exe";
        foreach (string name in new[] { "CheZhi-LicensedCandidate.exe", "CheZhi-LicensedCandidate.exe.config",
            "chezhi_license_sdk.dll", helper, "Velopack.dll", "Newtonsoft.Json.dll" })
            File.Copy(Path.Combine(baseline, name), Path.Combine(current, name));
        File.WriteAllText(Path.Combine(root, "Update.exe"), "fixture engine");
        File.WriteAllText(Path.Combine(current, "sq.version"), "<package xmlns=\"http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd\">" +
            "<metadata><id>" + ManualInstaller.Product + "</id><version>" + previous + "</version>" +
            "<mainExe>CheZhi-LicensedCandidate.exe</mainExe><os>win</os><machineArchitecture>x64</machineArchitecture></metadata></package>");
        ManualInstaller.CaptureUpgradeShell(journal, root, "", previous, Version.Parse(ManualInstallerBuild.Version), null, desktop, start);
        var verify = typeof(ManualInstaller).GetMethod("VerifyShellEvidence", BindingFlags.Static | BindingFlags.NonPublic);
        verify.Invoke(null, new object[] { journal, root, "", previous, true });
        File.AppendAllText(Path.Combine(current, helper), "tamper");
        try {
            verify.Invoke(null, new object[] { journal, root, "", previous, false });
            throw new InvalidOperationException("tampered 1.0.3 rollback files passed verification");
        } catch (TargetInvocationException ex) {
            if (!(ex.InnerException is IOException)) throw;
        }
        Console.WriteLine("PASS exact public 1.0.3 rollback file proof and tamper refusal");
    }
}
