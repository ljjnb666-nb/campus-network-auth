using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

internal static class UpdatePanelFixture
{
    private delegate bool WindowVisitor(IntPtr window, IntPtr state);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint thread, WindowVisitor visit, IntPtr state);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr dialog, int id);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [STAThread]
    private static int Main()
    {
        var expected = Environment.GetEnvironmentVariable("CHEZHI_TEST_UI_APPROVED");
        string root = Environment.GetEnvironmentVariable("CHEZHI_TEST_TRANSACTION_FIXTURE");
        if (String.IsNullOrEmpty(expected) || String.IsNullOrEmpty(root)) return 2;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        int state = 0, accepted = 0;
        bool succeeded = false, panelFailure = false;
        DesktopInstallHandoff handoff = null;
        string workerRoot = Path.Combine(root, "CheZhi.Update.Transactions");
        var clock = Stopwatch.StartNew();
        using (var lease = DesktopUpdateLease.TryAcquire(workerRoot))
        using (var panel = new UpdatePanel(null, null, async delegate(UpdateOffer offer) {
            accepted++;
            succeeded = state == 6 && accepted == 1 && offer.version == "1.1.0" && offer.offer_sha256 == expected;
            if (!succeeded) return false;
            try {
                handoff = await DesktopInstallHandoff.PrepareInWorkerDirectoryAsync(
                    offer.offer_sha256, DesktopUpdateLease.PrepareWorkerDirectory(workerRoot));
                return true;
            } catch (Exception e) {
                Console.Error.WriteLine(e.Message);
                succeeded = false;
                panelFailure = true;
                return false;
            }
        }))
        using (var timer = new Timer { Interval = 60 })
        {
            if (lease == null) return 3;
            timer.Tick += delegate {
                var dialog = Confirmation();
                if (clock.Elapsed > TimeSpan.FromSeconds(80))
                {
                    Console.Error.WriteLine("Update interaction timed out at step " + state);
                    if (dialog != IntPtr.Zero) Answer(dialog, 7);
                    else if (Application.OpenForms.Count>1) Application.OpenForms[Application.OpenForms.Count-1].Close();
                    else { timer.Stop(); panel.Close(); }
                    return;
                }
                if (panelFailure) { timer.Stop(); panel.Close(); return; }
                var download = FindButton(panel, "下载更新");
                var install = FindButton(panel, "退出并安装");
                switch (state)
                {
                    case 0:
                        if (download != null && download.Enabled && install != null && !install.Enabled)
                        {
                            state = 1;
                            download.PerformClick();
                        }
                        break;
                    case 1:
                        // Download now runs in its own modal window. Return to
                        // the offer only once signature verification succeeded.
                        foreach (Form transfer in Application.OpenForms)
                        {
                            if (transfer == panel || !transfer.Modal) continue;
                            var later = FindButton(transfer, "稍后安装");
                            var now = FindButton(transfer, "安装更新");
                            if (later != null && later.Visible && later.Enabled &&
                                now != null && now.Visible && now.Enabled)
                            {
                                state = 2;
                                later.PerformClick();
                                return;
                            }
                        }
                        break;
                    case 2:
                        if (install != null && install.Enabled)
                        {
                            state = 3;
                            install.PerformClick();
                        }
                        break;
                    case 3:
                        if (dialog != IntPtr.Zero && Answer(dialog, 7)) state = 4;
                        break;
                    case 4:
                        if (dialog == IntPtr.Zero && accepted == 0 && install != null && install.Enabled)
                        {
                            state = 5;
                            install.PerformClick();
                        }
                        break;
                    case 5:
                        if (dialog != IntPtr.Zero && Answer(dialog, 6)) state = 6;
                        break;
                }
            };
            panel.Shown += delegate { timer.Start(); };
            var result = panel.ShowDialog();
            using (handoff)
            {
                if (result != DialogResult.OK || !succeeded || handoff == null) return 10 + state;
                handoff.ApproveExit();
                return 0;
            }
        }
    }

    private static Button FindButton(Control root, string text)
    {
        foreach (Control child in root.Controls)
        {
            var button = child as Button;
            if (button != null && button.Text == text) return button;
            button = FindButton(child, text);
            if (button != null) return button;
        }
        return null;
    }

    private static IntPtr Confirmation()
    {
        IntPtr result = IntPtr.Zero;
        EnumThreadWindows(GetCurrentThreadId(), delegate(IntPtr window, IntPtr unused) {
            var title = new StringBuilder(80);
            GetWindowText(window, title, title.Capacity);
            if (title.ToString() != "确认安装更新") return true;
            result = window;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    private static bool Answer(IntPtr dialog, int button)
    {
        IntPtr control = GetDlgItem(dialog, button);
        return control != IntPtr.Zero && PostMessage(control, 0x00f5, IntPtr.Zero, IntPtr.Zero);
    }
}
