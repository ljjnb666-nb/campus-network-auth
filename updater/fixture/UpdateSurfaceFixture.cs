using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

internal static class ManualInstallerBuild
{
    internal const string Version = "1.0.8";
    internal const long SetupBytes = 3;
    internal const string SetupSHA256 = "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD";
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

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private sealed class ResizeTrace : NativeWindow, IDisposable
    {
        private readonly Form window;
        private readonly string evidence;
        private readonly StreamWriter log;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private int sequence;

        internal ResizeTrace(Form window, string evidence)
        {
            this.window = window;
            this.evidence = evidence;
            if (evidence != null) log = new StreamWriter(Path.Combine(evidence, "window-messages.log")) { AutoFlush = true };
            AssignHandle(window.Handle);
        }

        internal void Mark(string phase)
        {
            Record(phase);
            Snapshot(window, evidence, phase);
        }

        private void Record(string phase)
        {
            if (log == null) return;
            using (var drawing = window.CreateGraphics()) {
                log.WriteLine("{0:D5} {1,6}ms {2} state={3} bounds={4} client={5} restore={6} work={7} dpi={8:F1}",
                    ++sequence, clock.ElapsedMilliseconds, phase, window.WindowState, window.Bounds,
                    window.ClientSize, window.RestoreBounds, Screen.FromHandle(Handle).WorkingArea, drawing.DpiX);
            }
        }

        protected override void WndProc(ref Message message)
        {
            int id = message.Msg;
            bool observed = id == 0x0005 || id == 0x0046 || id == 0x0047 || id == 0x007c || id == 0x007d ||
                id == 0x0112 || id == 0x0231 || id == 0x0232 || id == 0x02e0;
            string label = observed ? id.ToString("X4") + " arg=" + message.WParam.ToInt64().ToString("X") : "";
            if (observed) Record("before " + label);
            base.WndProc(ref message);
            if (observed) Record("after " + label);
        }

        public void Dispose()
        {
            ReleaseHandle();
            if (log != null) log.Dispose();
        }
    }

    private static void SampleFirstFrames(Form window, string evidence, string entry)
    {
        const int count = 8;
        int samples = 0;
        for (int frame = 0; frame < count; frame++) {
            if (frame != 0) Application.DoEvents();
            DwmFlush();
            using (var bitmap = new Bitmap(window.Width, window.Height)) {
                using (var graphics = Graphics.FromImage(bitmap)) {
                    var dc = graphics.GetHdc();
                    try { if (!PrintWindow(window.Handle, dc, 2)) continue; }
                    finally { graphics.ReleaseHdc(dc); }
                }
                int blue = 0;
                for (int y = bitmap.Height / 6; y < bitmap.Height * 5 / 6; y += 8)
                    for (int x = bitmap.Width / 30; x < bitmap.Width / 5; x += 8) {
                        Color pixel = bitmap.GetPixel(x, y);
                        if (pixel.B - pixel.R > 30 && pixel.B > 130) blue++;
                    }
                Require(blue > 12, "blank or unpainted first-frame sample: " + entry + " " + frame);
                if (samples == 0 && evidence != null) bitmap.Save(Path.Combine(evidence, entry + "-first-sample.png"));
                samples++;
            }
        }
        Require(samples == count, "native frame sampling unavailable: " + entry);
        Console.WriteLine("PASS native window samples " + entry + "=" + samples);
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
                SampleFirstFrames(main, evidence, "startup");
                Snapshot(main, evidence, "main-initial");
                main.Close();
                Require(!main.Visible && !main.IsDisposed, "main did not hide to tray");
                main.ShowFromTray();
                Require(main.Visible && preparedAtShow, "tray reopen did not reuse prepared surface");
                SampleFirstFrames(main, evidence, "tray-reopen");
                main.WindowState = FormWindowState.Minimized;
                main.ShowFromTray();
                Require(main.WindowState != FormWindowState.Minimized, "taskbar-style restore failed");
                SampleFirstFrames(main, evidence, "taskbar-restore");
                Field<Button[]>(main, "navigation")[1].PerformClick();
                Require(Field<Panel>(main, "scrollRoot").Visible && !Field<Panel>(main, "home").Visible, "account page did not replace home");
                Field<Button[]>(main, "navigation")[0].PerformClick();
                Require(Field<Panel>(main, "home").Visible, "home did not return");
                Require(main.CheckAdaptiveLayoutForTest(), "adaptive layout regression");
            }


            CheckDownloadDialog(evidence, 1.0f, "interrupted", "update-reconnecting");
            CheckDownloadDialog(evidence, 1.5f, "interrupted", "update-reconnecting-150");
            CheckDownloadDialog(evidence, 1.0f, "offer", "update-download-ready");

            var captures = new HashSet<string>();
            using (var inspect = new System.Windows.Forms.Timer { Interval = 25 }) {
                inspect.Tick += delegate {
                    var window = Application.OpenForms.Cast<Form>().FirstOrDefault(form => form.AccessibleName == "安装澈知科技 1.0.9");
                    if (window == null) return;
                    var card = window.Controls.OfType<TableLayoutPanel>().First(c => c.RowCount == 4);
                    string stage = card.GetControlFromPosition(0, 1).Text;
                    string name = stage == ManualInstaller.ApplyingFiles ? "manual-install-applying" :
                        stage == ManualInstaller.VerifyingFiles ? "manual-install-verifying-150" :
                        stage == "安装完成" ? "manual-install-complete" : "";
                    if (name.Length == 0 || !captures.Add(name)) return;
                    if (stage == ManualInstaller.VerifyingFiles) window.Scale(new SizeF(1.5f, 1.5f));
                    var detail = card.GetControlFromPosition(0, 1);
                    if (detail.Width < TextRenderer.MeasureText(detail.Text, detail.Font).Width || detail.Height < detail.Font.Height) {
                        captures.Remove(name);
                        if (window.AcceptButton is Button) ((Button)window.AcceptButton).PerformClick();
                        return;
                    }
                    Snapshot(window, evidence, name);
                    if (stage == "安装完成") ((Button)window.AcceptButton).PerformClick();
                };
                inspect.Start();
                ManualInstaller.ShowInstallProgress("安装澈知科技 1.0.9", report => {
                    report(ManualInstaller.ApplyingFiles);
                    Thread.Sleep(350);
                    report(ManualInstaller.VerifyingFiles);
                    Thread.Sleep(350);
                });
            }
            Require(captures.Count == 3, "installer stage views not shown");
            using (var main = new Program.MainWindow(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture-user-resize"), true)) {
                int monitor;
                if (Int32.TryParse(Environment.GetEnvironmentVariable("CHEZHI_FIXTURE_MONITOR"), out monitor)) {
                    var screens = Screen.AllScreens.OrderBy(screen => screen.Bounds.Left).ThenBy(screen => screen.Bounds.Top).ToArray();
                    Require(monitor >= 0 && monitor < screens.Length, "requested fixture monitor is unavailable");
                    var area = screens[monitor].WorkingArea;
                    main.StartPosition = FormStartPosition.Manual;
                    main.Location = new Point(area.Left + 30, area.Top + 30);
                }
                main.Show();
                using (var trace = new ResizeTrace(main, evidence)) {
                    int resizeFrames = main.CheckDynamicLayoutForTest(name => SampleFirstFrames(main, evidence, name), trace.Mark);
                    Console.WriteLine("PASS dynamic Windows WM_SIZE layout, frames=" + resizeFrames + " across eight pages and three maximize/restore cycles");
                }
            }

            Console.WriteLine("PASS public main first visible layout, tray, native restore, navigation, adaptive layout, transfer UI and installer phase UI");
            return 0;
        } catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }


    private static void CheckDownloadDialog(string evidence, float scale, string mode, string screenshot)
    {
        Environment.SetEnvironmentVariable("MANUAL_FIXTURE", mode);
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        if (File.Exists("stage-cancelled")) File.Delete("stage-cancelled");
        using (var update = new UpdatePanel(new UpdatePanel.Offer {
            version = "1.0.9", offer_sha256 = new string('a',64), bytes = 25165824, notes = "更新传输与安装体验"
        }, onInstall: _ => System.Threading.Tasks.Task.FromResult(false)))
        using (var inspect = new System.Windows.Forms.Timer { Interval = 25 }) {
            Exception failure = null;
            bool captured = false;
            bool resized = false;
            var elapsed = Stopwatch.StartNew();
            update.Show();
            inspect.Tick += delegate {
                var dialog = Field<Form>(update, "downloadDialog");
                if (dialog == null || !dialog.Visible) return;
                try {
                    var phase = Field<Label>(dialog, "networkState");
                    if (elapsed.ElapsedMilliseconds > 5000) throw new InvalidOperationException("transfer did not reach phase: " + phase.Text);
                    bool ready = mode == "offer" ? phase.Text.Contains("校验通过") : phase.Text.Contains("秒后重连");
                    if (!ready) return;
                    inspect.Stop();
                    if (!resized && scale != 1f) {
                        dialog.Scale(new SizeF(scale, scale));
                        resized = true;
                    }
                    var bar = Field<ProgressBar>(dialog, "transferBar");
                    var metrics = Field<Label>(dialog, "transferDetail");
                    var primary = Field<Button>(dialog, "primary");
                    var close = Field<Button>(dialog, "close");
                    bool complete = mode == "offer";
                    Require(dialog.Owner == update && dialog.AccessibleName.Contains("1.0.9"), "download window owner or target");
                    Require(bar.Visible && bar.Value == (complete ? 1000 : 500) && bar.Height >= 10, "transfer progress geometry or value");
                    Require(metrics.Width >= TextRenderer.MeasureText(metrics.Text, metrics.Font).Width && metrics.ClientSize.Height >= metrics.Font.Height,
                        "transfer bytes or percentage clipped under scaling");
                    Require(metrics.Text.Contains(complete ? "24.00" : "12.00") && !phase.Text.Contains("://"), "transfer bytes or network state");
                    Require(primary.Visible == complete && close.Visible && close.Enabled && (!complete || primary.Enabled),
                        "unexpected action set");
                    Snapshot(dialog, evidence, screenshot);
                    captured = true;
                    close.PerformClick();
                } catch (Exception ex) { failure = ex; dialog.Close(); }
            };
            inspect.Start();
            Field<Button>(update, "download").PerformClick();
            if (failure != null) throw failure;
            Require(captured, "download dialog did not open");
            if (mode == "interrupted") Wait(() => File.Exists("stage-cancelled") &&
                (int)typeof(UpdatePanel).GetField("helperInUse", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) == 0,
                "transfer helper was not cancelled and released");
        }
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
        ManualInstaller.CheckInstallationPermissions(root);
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
