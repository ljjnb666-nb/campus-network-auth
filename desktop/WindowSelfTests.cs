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

internal static partial class Program
{
    internal sealed partial class MainWindow
    {
        internal bool CheckInitialFrameForTest()
        {
            return initialFramePrepared && home.Visible && !scrollRoot.Visible && !detail.Visible &&
                !home.Bounds.IntersectsWith(rail.Bounds) && home.Right == ClientSize.Width &&
                home.Bottom == ClientSize.Height && pageTitle.Bottom <= connectionCard.Top &&
                connectionCard.Height > 0 && connectionCard.Bottom < speedCard.Top &&
                speedCard.Width == connectionCard.Width && graph.Parent == speedCard &&
                home.AutoScrollPosition == Point.Empty;
        }

        internal bool CheckPageScrollForTest()
        {
            var original = ClientSize;
            int count = 0;
            try
            {
                foreach (var size in new[] { new Size(1050,714), new Size(560,440), new Size(1050,714) })
                {
                    ClientSize = size;
                    foreach (var page in new[] { Workspace.All, Workspace.Account, Workspace.Hotspot })
                    {
                        Navigate(page);
                        Application.DoEvents();
                        if (!CheckRailForTest()) return false;
                        if (scrollRoot.AutoScrollPosition != Point.Empty) return false;
                        scrollRoot.AutoScrollPosition = new Point(0, 100000);
                        Application.DoEvents();
                        int bottom = scrollRoot.Controls.Cast<Control>().Where(c => c.Visible).Max(c => c.Bottom);
                        int gap = scrollRoot.ClientSize.Height - bottom;
                        if (gap < 0 || (scrollRoot.AutoScrollPosition.Y < 0 &&
                            Math.Abs(gap - scrollRoot.Padding.Bottom) > 1))
                        {
                            Console.WriteLine("SCROLL_FAIL page=" + page + " gap=" + gap + " size=" + size);
                            return false;
                        }
                        count++;
                    }
                }
                Console.WriteLine("PAGE_SCROLL_PASS cases=" + count);
                return true;
            }
            finally { ClientSize = original; Navigate(Workspace.Home); }
        }

        private bool CheckRailForTest()
        {
            if (!railVersion.Visible || (navigation[6].Bottom <= railFooter.Top &&
                railFooter.Bottom == rail.ClientSize.Height && railVersion.Bottom <= railFooter.Height &&
                railFooter.Height - railVersion.Bottom <= railVersion.Font.Height / 2)) return true;
            Console.WriteLine("UI_LAYOUT_FAIL footer client=" + ClientSize + " rail=" + rail.ClientSize +
                " last=" + navigation[6].Bottom + " footer=" + railFooter.Bounds +
                " version=" + railVersion.Bounds + " font=" + railVersion.Font.Height);
            return false;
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
            if(navigation.Length!=7 || navigation[6].Text!="关于澈知") { Console.WriteLine("UI_LAYOUT_FAIL navigation"); return false; }
            if(!CheckRailForTest()) return false;
            foreach(int section in new[]{3,4,5,6})
            {
                navigation[section].PerformClick();
                Application.DoEvents();
                if(!detail.Visible || !navigation[section].Selected || home.Visible || scrollRoot.Visible) { Console.WriteLine("UI_LAYOUT_FAIL detail"+section); return false; }
                Navigate(Workspace.Home);
            }
            foreach(var page in new[]{Workspace.Home,Workspace.Account,Workspace.Hotspot,Workspace.Home,Workspace.All})
            {
                Navigate(page); Application.DoEvents();
                if(page==Workspace.Home && (!mainAction.Visible || graph.Parent!=speedCard ||
                    connectionCard.Bottom>speedCard.Top || mainAction.Enabled!=(stop.Enabled || connect.Enabled))) { Console.WriteLine("UI_LAYOUT_FAIL home"); return false; }
                if(page==Workspace.Account && (!account.Visible || !password.Visible || prepare.Visible ||
                    connect.Visible || stop.Visible || save.Visible || !accountAction.Visible || AcceptButton!=accountAction)) { Console.WriteLine("UI_LAYOUT_FAIL account"); return false; }
                if(page==Workspace.Hotspot && (!hotspot.Visible || !restore.Visible || account.Visible)) { Console.WriteLine("UI_LAYOUT_FAIL hotspot"); return false; }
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
                    if (!CheckRailForTest() || !CheckLayoutBounds(mainLayout, stage) || !CheckTableOverlap(mainLayout, stage) ||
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
                        int h = ControlDrawing.MeasureWrapped(g, label.Text, label.Font, Math.Max(1, label.ClientSize.Width - label.Padding.Horizontal));
                        if (h > label.ClientSize.Height + 2)
                        { Console.WriteLine("UI_LAYOUT_LABEL_CLIPPED " + stage + " " + label.Text + " " + h + "/" + label.Height + " width=" + label.Width); return false; }
                    }
                    var check = c as CheckBox;
                    if (check != null && check.Height < ControlDrawing.MeasureWrapped(g, check.Text, check.Font,
                        Math.Max(1, check.ClientSize.Width - (int)((check is PreferenceSwitch ? 62 : 28) * g.DpiX / 96F))))
                    { Console.WriteLine("UI_LAYOUT_CHECKBOX_CLIPPED"); return false; }
                    var button = c as ModernButton;
                    if (button != null && (ControlDrawing.MeasureLine(g, button.Text, button.Font).Width > button.ClientSize.Width || ControlDrawing.MeasureLine(g, button.Text, button.Font).Height > button.ClientSize.Height))
                    { Console.WriteLine("UI_LAYOUT_BUTTON_CLIPPED " + stage + " " + button.Text + " " + button.Size); return false; }
                    var input = c as TextBox;
                    if (input != null && input.Height < input.PreferredHeight)
                    { Console.WriteLine("UI_LAYOUT_INPUT_CLIPPED"); return false; }
                    var combo = c as ComboBox;
                    if (combo != null)
                    {
                        int textHeight = 0;
                        foreach (object item in combo.Items)
                            textHeight = Math.Max(textHeight, ControlDrawing.MeasureLine(g, combo.GetItemText(item), combo.Font).Height);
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
                    if (pill != null && (ControlDrawing.MeasureLine(g, "等待天翼退出", pill.Font).Width + (int)Math.Ceiling(30 * g.DpiX / 96F) > pill.ClientSize.Width ||
                        ControlDrawing.MeasureLine(g, "等待天翼退出", pill.Font).Height > pill.ClientSize.Height))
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
            operations.BeginConnection();
            check(true, false, true, "停止认证");
            if (!operations.TryBeginCheck(operations.Generation)) return false;
            check(false, true, false, "取消连接");
            if (!operations.TryBeginService(operations.Checking)) return false;
            check(false, true, false, "取消连接");
            if (!operations.BeginMutation(operations.Generation)) return false;
            check(false, false, false, "停止认证");
            operations.FinishService(false); operations.Cancel();
            check(false, false, false, "停止认证");
            operations.EndCheck();
            check(true, false, true, "停止认证");
            retryTimer.Start();
            check(false, true, false, "取消重试");
            retryTimer.Stop();
            check(true, false, true, "停止认证");
            Console.WriteLine(ok ? "UI_OPERATION_PASS" : "UI_OPERATION_FAIL");
            return ok;
        }

        internal bool CheckHandoffCancellationForTest(bool disableRetry = false)
        {
            // Exercise the actual asynchronous preflight with injected observations.
            // Never invoke authentication, elevation, or a real network operation.
            account.Text = "test-user"; password.Text = "test-password";
            connection.AttachForTest(new AuthTask(account.Text, password.Text, 1, false));
            operations.BeginConnection();
            int generation = operations.Generation;
            observeHandoff = delegate { return new HandoffObservation(ConnectionStates.ServiceState.Running, 1); };
            var original = preferences;
            if (disableRetry)
            {
                recovery.BeginConnection();
                recovery.Fail(ConnectionStates.FailureKind.Network);
                if (recovery.Schedule(true,true,false,false) != ConnectionRecovery.Plan.StartTimer ||
                    !recovery.Arm(0) || !recovery.TryConsume(10000,false)) return false;
            }
            Task work = CheckAndStartAsync(generation);
            var clock = Stopwatch.StartNew();
            while (state.Handoff != ConnectionStates.HandoffState.WaitingForClient && !work.IsCompleted && clock.ElapsedMilliseconds < 3000)
            { Application.DoEvents(); System.Threading.Thread.Sleep(20); }
            bool ok = state.Handoff == ConnectionStates.HandoffState.WaitingForClient && !connect.Enabled && stop.Enabled;
            if (disableRetry)
            {
                ApplyPreferences(new DesktopPreferences(false, true, false, false));
                ok &= operations.Cancelled && !recovery.Checking && !retryTimer.Enabled && activeTask == null;
                ApplyPreferences(original);
            }
            else BeginStop();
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
                connection.AttachForTest(new AuthTask(account.Text, password.Text, 1, true));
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
            finally { connection.Release(); rememberRevoked = false; savedAfterAuth = false; }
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

        internal bool CheckThemeForTest()
        {
            if (!isSelfTest) return false;
            bool initial = DesktopTheme.Dark;
            SetWindowTheme(false);
            statusCard.SetTone(DesktopTheme.ToneWarn);
            SetWindowTheme(true);
            statusCard.SetTone(DesktopTheme.ToneOk);
            SetWindowTheme(false);
            foreach (Control child in Descendants(statusCard))
                if (child.BackColor != DesktopTheme.StatusBackground(DesktopTheme.ToneOk)) return false;
            SetWindowTheme(initial);
            foreach (bool dark in new[] { !initial, initial })
            {
                statusCard.SetTone(DesktopTheme.ToneFail);
                SetWindowTheme(dark);
                if (statusCard.Controls[0].BackColor != statusCard.GetBgColor() ||
                    received.ForeColor == sent.ForeColor) return false;
                if (connectionCard.BackColor != DesktopTheme.AccentSurface ||
                    connectionDetail.BackColor != connectionCard.BackColor ||
                    connectionDetail.ForeColor != DesktopTheme.Secondary ||
                    account.BackColor != DesktopTheme.CardBgColor || account.ForeColor != DesktopTheme.Ink ||
                    railRule.BackColor != DesktopTheme.Divider) return false;
                statusCard.SetTone(DesktopTheme.ToneInfo);
                if (BackColor != DesktopTheme.FormBgColor || speedCard.BackColor != DesktopTheme.CardBgColor ||
                    (rail.BackColor.GetBrightness() > 0.5f) == dark) return false;
            }
            return true;
        }

        internal bool CheckHomeLayoutForTest()
        {
            if (!isSelfTest || !home.Visible) return false;
            Application.DoEvents();
            PlaceHome();
            int count = homeLayoutCount, measured = homeMeasureCount;
            for (int i=0;i<50;i++) QueueHomeLayout();
            if (homeLayoutCount != count) return false;
            Application.DoEvents();
            if (homeLayoutCount != count+1 || homeMeasureCount != measured) return false;
            using (var sample = new Bitmap(32,32))
            {
                foreach (float dpi in new[] { 96f,144f,192f })
                {
                    sample.SetResolution(dpi,dpi);
                    using (var g = Graphics.FromImage(sample))
                    {
                        int width = 181;
                        int expected = ControlDrawing.MeasureWrapped(g, connectionDetail.Text, connectionDetail.Font, width);
                        int before = homeMeasureCount;
                        if (MeasureHome(g,connectionDetail,width) != expected ||
                            MeasureHome(g,connectionDetail,width) != expected || homeMeasureCount != before+1) return false;
                    }
                }
            }
            measured=homeMeasureCount;
            string original = connectionDetail.Text;
            connectionDetail.Text = "布局测量";
            PlaceHome();
            if (homeMeasureCount <= measured) return false;
            connectionDetail.Text = original;
            PlaceHome();
            Navigate(Workspace.Account);
            count = homeLayoutCount;
            QueueHomeLayout();
            Application.DoEvents();
            if (count != homeLayoutCount) return false;
            Navigate(Workspace.Home);
            return homeLayoutCount > count;
        }

        internal bool CheckSlowEnvironmentForTest()
        {
            if (!isSelfTest || running != null || InvokeRequired) return false;
            var prior = observeHandoff;
            using (var release = new System.Threading.ManualResetEventSlim())
            {
                int calls = 0;
                try
                {
                    observeHandoff = delegate {
                        System.Threading.Interlocked.Increment(ref calls);
                        release.Wait(5000);
                        return new HandoffObservation(ConnectionStates.ServiceState.Stopped, 0);
                    };
                    var slow = ReadHandoffAsync(operations.Generation, false, 100);
                    if (!PumpTaskForTest(slow, 3000) || slow.Result != null || !handoffMonitor.Busy) return false;
                    var again = ReadHandoffAsync(operations.Generation, false, 100);
                    if (!PumpTaskForTest(again, 1000) || again.Result != null) return false;
                    release.Set();
                    return System.Threading.SpinWait.SpinUntil(() => !handoffMonitor.Busy, 2000) &&
                        calls == 1 && state.Handoff == ConnectionStates.HandoffState.Blocked;
                }
                finally
                {
                    release.Set();
                    observeHandoff = prior;
                    state.SetHandoff(ConnectionStates.HandoffState.None);
                }
            }
        }

        internal bool CheckCancelObservationForTest()
        {
            if (!isSelfTest || running != null || InvokeRequired) return false;
            var prior = observeHandoff;
            using (var release = new System.Threading.ManualResetEventSlim())
            {
                try
                {
                    observeHandoff = delegate {
                        release.Wait(5000);
                        return new HandoffObservation(ConnectionStates.ServiceState.Running, 1);
                    };
                    operations.BeginConnection();
                    connection.AttachForTest(new AuthTask("fixture-user","fixture-pass",1,false));
                    var work = CheckAndStartAsync(operations.Generation);
                    if (!handoffMonitor.Busy) return false;
                    BeginStop();
                    if (!PumpTaskForTest(work, 1000) || !handoffMonitor.Busy ||
                        !CurrentPermissions().CanConnect || activeTask != null) return false;
                    release.Set();
                    var clock = Stopwatch.StartNew();
                    while (handoffMonitor.Busy && clock.ElapsedMilliseconds < 2000) Application.DoEvents();
                    return !handoffMonitor.Busy && running == null && state.Handoff == ConnectionStates.HandoffState.None;
                }
                finally { release.Set(); observeHandoff = prior; }
            }
        }

        internal bool CheckLaunchResponsivenessForTest()
        {
            if (!isSelfTest || running != null || InvokeRequired) return false;
            int ui = System.Threading.Thread.CurrentThread.ManagedThreadId;
            var began = new TaskCompletionSource<bool>();
            operations.BeginConnection();
            int generation = operations.Generation;
            if (!operations.TryBeginCheck(operations.Generation)) return false;
            connection.AttachForTest(new AuthTask("fixture-user", "fixture-pass", 1, false));
            RefreshOperationPermissions();
            using (var release = new System.Threading.ManualResetEventSlim())
            {
                bool admittedAgain = true;
                var launch = LaunchWorkerAsync(admit => {
                    if (System.Threading.Thread.CurrentThread.ManagedThreadId == ui || !admit())
                        throw new InvalidOperationException();
                    began.SetResult(true);
                    if (!release.Wait(5000)) throw new System.TimeoutException();
                    admittedAgain = admit();
                    throw new OperationCanceledException();
                }, () => !HandoffCancelled(generation, true));
                bool responsive = false;
                try
                {
                    if (PumpTaskForTest(began.Task, 3000))
                    {
                        Navigate(Workspace.Account);
                        Application.DoEvents();
                        responsive = workspace == Workspace.Account && stop.Enabled && !launch.IsCompleted;
                        Navigate(Workspace.Home);
                        StopClicked(stop, EventArgs.Empty);
                    }
                }
                finally
                {
                    release.Set();
                    PumpTaskForTest(launch, 7000);
                    operations.EndCheck();
                    connection.Release();
                    RefreshOperationPermissions();
                }
                return responsive && operations.Cancelled && generation != operations.Generation && launch.IsCanceled && !admittedAgain;
            }
        }

        internal bool CheckInstallStopForTest()
        {
            if (!isSelfTest || running != null) return false;
            using (var stub = StartOfflineStub())
            {
                try
                {
                    running = stub;
                    operations.BeginConnection();
                    recovery.BeginConnection();
                    lastCoreReadersDrained = false;
                    connection.AttachForTest(new AuthTask("fixture-user", "fixture-pass", 1, false));
                    if (!state.TrySetCore(ConnectionStates.CoreState.Starting) ||
                        !state.TrySetCore(ConnectionStates.CoreState.Running) ||
                        !state.TrySetAuth(ConnectionStates.AuthState.Authenticating, "fixture") ||
                        !state.TrySetAuth(ConnectionStates.AuthState.Authenticated, "fixture")) return false;
                    int generation = operations.Generation;
                    if (!operations.TryBeginService(operations.Checking)) return false;
                    bool busy = CanPrepareInstall(stub, operations.Generation);
                    operations.FinishService(false);
                    if (CanPrepareInstall(stub, generation)) return false;
                    generation = operations.Generation;
                    if (busy || !CanPrepareInstall(stub, generation) || IsIdleForUpdate() ||
                        StopAfterInstallReadyAsync(stub, generation, () => false).Result ||
                        StopAfterInstallReadyAsync(stub, generation-1, () => true).Result ||
                        stub.HasExited || operations.Cancelled) return false;
                    var stopTask = StopAfterInstallReadyAsync(stub, generation, () => true);
                    if (stopTask.IsCompleted || !operations.Stopping || !stub.WaitForExit(5000)) return false;
                    lastCoreReadersDrained = true;
                    OnCoreExit(stub);
                    if (!PumpTaskForTest(stopTask, 5000) || !stopTask.Result ||
                        !IsIdleForUpdate() || retryTimer.Enabled) return false;
                    if (!state.TrySetAuth(ConnectionStates.AuthState.Failed, "fixture") ||
                        !CanPrepareInstall(stub, operations.Generation)) return false;
                    if (!operations.TryBeginService(operations.Checking)) return false;
                    bool unsafeFailure = CanPrepareInstall(stub, operations.Generation);
                    operations.FinishService(false);
                    if (unsafeFailure || !state.TrySetAuth(ConnectionStates.AuthState.Idle, "fixture")) return false;
                    Console.WriteLine("FAILED_SESSION_INSTALL_PASS");
                    Console.WriteLine("INSTALL_READY_THEN_STOP_PASS");
                    return true;
                }
                finally
                {
                    running = completedProcess = null;
                    if (!stub.HasExited) { RequestStop(stub); if (!stub.WaitForExit(5000)) stub.Kill(); }
                }
            }
        }

        internal bool CheckCoreEventLifecycleForTest()
        {
            Process stub = StartOfflineStub();
            if (stub == null) return false;
            try
            {
                running = stub; completedProcess = null;
                connection.AttachForTest(new AuthTask("dummy-user", "dummy-pass", 1, false));
                operations.BeginConnection(); operations.FinishStop(); recovery.BeginRun();
                if (!state.TrySetCore(ConnectionStates.CoreState.Starting) ||
                    !state.TrySetCore(ConnectionStates.CoreState.Running)) return false;
                SetAuthState(ConnectionStates.AuthState.Authenticating, "test", DesktopTheme.ToneInfo);
                OnCoreStatus(stub, "stop_accepted"); Application.DoEvents();
                bool ok = state.Auth == ConnectionStates.AuthState.Authenticating;
                OnCoreStatus(stub, "auth_ok"); Application.DoEvents();
                OnCoreStatus(stub, "network_online"); Application.DoEvents();
                OnCoreStatus(stub, "auth_ok"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.Authenticated &&
                    state.Network == ConnectionStates.NetworkState.InternetAvailable;
                OnCoreStatus(stub, "network_required");
                networkEvidence.Invalidate();
                OnCoreStatus(stub, "network_online"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.Authenticated &&
                    state.Network == ConnectionStates.NetworkState.InternetAvailable;
                OnCoreStatus(stub, "auth_start"); OnCoreStatus(stub, "auth_start"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.Reauthenticating;
                OnCoreStatus(stub, "auth_failed"); Application.DoEvents();
                OnCoreStatus(stub, "network_online"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.Failed && state.Network == ConnectionStates.NetworkState.Unknown;
                BeginStop();
                ok &= operations.Cancelled && state.Auth == ConnectionStates.AuthState.LoggingOut;
                OnCoreStatus(stub, "auth_ok"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.LoggingOut;
                if (!stub.WaitForExit(5000)) return false;
                OnCoreExit(stub);
                OnCoreExit(stub);
                OnCoreStatus(stub, "network_online"); Application.DoEvents();
                ok &= state.Auth == ConnectionStates.AuthState.Idle && state.Network == ConnectionStates.NetworkState.Unknown &&
                    activeTask == null && !retryTimer.Enabled && connect.Enabled && prepare.Enabled && restore.Enabled;
                ok &= state.Core == ConnectionStates.CoreState.Exited && state.RejectedTransitions.Count == 0 &&
                    !nextStep.Visible;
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
                    if (operations.Checking || !offlineProbeReady || child == null || Object.ReferenceEquals(child, completedProcess) ||
                        Object.ReferenceEquals(child, previous) || child.HasExited ||
                        state.Auth != ConnectionStates.AuthState.Authenticating || connect.Enabled || !stop.Enabled ||
                        prepare.Enabled || restore.Enabled || trayRecover.Enabled)
                    {
                        Console.WriteLine("APP_CYCLE_START_FAIL cycle=" + cycle + " scenario=" + scenario +
                            " pending=" + operations.Checking + " ready=" + offlineProbeReady +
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
                        (scenario == 3 && (state.Failure != ConnectionStates.FailureKind.Runtime || recovery.NetworkFailed)) ||
                        (scenario == 4 && (state.Failure != ConnectionStates.FailureKind.Network || !recovery.NetworkFailed)))
                    { Console.WriteLine("APP_CYCLE_EVENT_FAIL cycle=" + cycle + " scenario=" + scenario + " auth=" + state.Auth + " network=" + state.Network); return false; }
                    if (scenario == 0)
                    {
                        // A power notification invalidates already queued positive network evidence.
                        OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Suspend));
                        OnCoreStatus(child, "network_online");
                        await FlushUiEventsForTest();
                        if (!operations.Suspended || state.Auth != ConnectionStates.AuthState.Authenticated ||
                            state.Network != ConnectionStates.NetworkState.Unknown || !Object.ReferenceEquals(running, child) || retryTimer.Enabled)
                            return false;
                        OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Resume));
                        await FlushUiEventsForTest();
                        if (operations.Suspended || state.Network != ConnectionStates.NetworkState.Unknown || !Object.ReferenceEquals(running, child))
                            return false;
                        OnCoreStatus(child, "network_online");
                        await FlushUiEventsForTest();
                        if (state.Network != ConnectionStates.NetworkState.InternetAvailable) return false;

                        int generationBeforeNetwork = operations.Generation;
                        // Queue a positive event first, then invalidate it with actual callback entry points.
                        OnCoreStatus(child, "network_online");
                        for (int burst = 0; burst < 16; burst++)
                        {
                            networkChanges.AddressChanged(this, EventArgs.Empty);
                            networkChanges.AvailabilityChanged(this, null);
                        }
                        await FlushUiEventsForTest();
                        if (networkChanges.Pending || state.Network != ConnectionStates.NetworkState.Unknown ||
                            state.Auth != ConnectionStates.AuthState.Authenticated || !Object.ReferenceEquals(child, running) ||
                            operations.Generation != generationBeforeNetwork || retryTimer.Enabled) return false;
                        OnCoreStatus(child, "network_online");
                        await FlushUiEventsForTest();
                        if (state.Network != ConnectionStates.NetworkState.InternetAvailable) return false;
                        long stamp = networkEvidence.LastReceived;
                        ExpireNetworkEvidence(stamp + NetworkEvidence.LifetimeMs - 1);
                        if (state.Network != ConnectionStates.NetworkState.InternetAvailable) return false;
                        ExpireNetworkEvidence(stamp + NetworkEvidence.LifetimeMs);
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
                        activeTask != null || retryTimer.Enabled || operations.Stopping || !connect.Enabled || !prepare.Enabled ||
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
                operations.Cancel(); retryTimer.Stop(); connection.Release();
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
            if (!operations.Checking || state.Handoff != ConnectionStates.HandoffState.WaitingForClient) return false;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Suspend));
            await FlushUiEventsForTest();
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Resume));
            await FlushUiEventsForTest();
            if (await Task.WhenAny(connectWork, Task.Delay(5000)) != connectWork) return false;
            await connectWork;
            if (operations.Checking || activeTask != null || retryTimer.Enabled || !connect.Enabled ||
                state.Auth != ConnectionStates.AuthState.Idle) return false;

            Task<bool> serviceWork = RunServiceAction(true);
            clock.Restart();
            while (state.Handoff != ConnectionStates.HandoffState.WaitingForClient && !serviceWork.IsCompleted &&
                clock.ElapsedMilliseconds < 3000) await Task.Delay(10);
            if (!operations.ServiceBusy || state.Handoff != ConnectionStates.HandoffState.WaitingForClient) return false;
            int serviceGeneration = operations.Generation;
            networkChanges.AddressChanged(this, EventArgs.Empty);
            await FlushUiEventsForTest();
            if (!operations.ServiceBusy || operations.Generation != serviceGeneration || serviceWork.IsCompleted ||
                connect.Enabled || prepare.Enabled || restore.Enabled) return false;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Suspend));
            await FlushUiEventsForTest();
            if (!operations.ServiceBusy || connect.Enabled || prepare.Enabled || restore.Enabled) return false;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Resume));
            await FlushUiEventsForTest();
            if (await Task.WhenAny(serviceWork, Task.Delay(5000)) != serviceWork || await serviceWork) return false;
            if (operations.ServiceBusy || activeTask != null || !connect.Enabled || services.Pending) return false;
            Process previous = running;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Suspend));
            await FlushUiEventsForTest();
            if (connect.Enabled || prepare.Enabled || restore.Enabled || stop.Enabled) return false;
            OnPowerModeChanged(this, new PowerModeChangedEventArgs(PowerModes.Resume));
            await FlushUiEventsForTest();
            return !operations.Suspended && Object.ReferenceEquals(previous, running) && activeTask == null &&
                !retryTimer.Enabled && connect.Enabled && !stop.Enabled;
        }

        internal async Task<bool> CheckPowerRetryForTestAsync()
        {
            var task = new AuthTask("dummy-user", "dummy-pass", 1, false);
            try
            {
                operations.BeginConnection();
                recovery.BeginConnection();
                recovery.Fail(ConnectionStates.FailureKind.Network);
                connection.AttachForTest(task);
                SetAuthState(ConnectionStates.AuthState.Authenticating, "", DesktopTheme.ToneInfo);
                SetAuthState(ConnectionStates.AuthState.Failed, "", DesktopTheme.ToneWarn);
                ScheduleAutoRetry();
                if (!retryTimer.Enabled || recovery.Attempts != 1) return false;
                ScheduleAutoRetry();
                if (!retryTimer.Enabled || recovery.Attempts != 1 || !Object.ReferenceEquals(activeTask, task)) return false;

                await ApplyPowerTransitionAsync(true);
                if (retryTimer.Enabled || !Object.ReferenceEquals(activeTask, task) || operations.Cancelled) return false;
                await ApplyPowerTransitionAsync(false);
                await ApplyPowerTransitionAsync(false);
                if (!retryTimer.Enabled || retryTimer.Interval != 10000 || recovery.Attempts != 1) return false;
                BeginStop();
                if (activeTask != null || retryTimer.Enabled || !operations.Cancelled || recovery.Waiting) return false;
                await ApplyPowerTransitionAsync(true);
                await ApplyPowerTransitionAsync(false);
                if (retryTimer.Enabled || activeTask != null || state.Auth != ConnectionStates.AuthState.Idle) return false;

                operations.BeginConnection();
                connection.AttachForTest(task);
                recovery.BeginRun();
                recovery.Fail(ConnectionStates.FailureKind.Network);
                SetAuthState(ConnectionStates.AuthState.Authenticating, "", DesktopTheme.ToneInfo);
                await ApplyPowerTransitionAsync(true);
                SetAuthState(ConnectionStates.AuthState.Failed, "", DesktopTheme.ToneWarn);
                ScheduleAutoRetry();
                if (retryTimer.Enabled || recovery.Attempts != 2 || !Object.ReferenceEquals(activeTask, task)) return false;
                await ApplyPowerTransitionAsync(false);
                if (!retryTimer.Enabled || retryTimer.Interval != 40000 || recovery.Attempts != 2) return false;
                BeginStop();

                operations.BeginConnection();
                recovery.BeginRun();
                connection.AttachForTest(task);
                await ApplyPowerTransitionAsync(true);
                ScheduleAutoRetry();
                await ApplyPowerTransitionAsync(false);
                return !retryTimer.Enabled && activeTask == null && recovery.Attempts == 2;
            }
            finally
            {
                retryTimer.Stop(); connection.Release(); recovery.BeginConnection();
                operations.ChangePower(false);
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
                        networkChanges.AddressChanged(this, EventArgs.Empty);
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
                    idleMonitor.Last != null || idleMonitor.Busy)
                {
                    Console.WriteLine("NETWORK_STALE_OBSERVATION_FAIL entered=" + enteredInTime +
                        " service=" + state.Service + " cached=" + (idleMonitor.Last != null) + " busy=" + idleMonitor.Busy);
                    return false;
                }
                observeHandoff = delegate { return new HandoffObservation(ConnectionStates.ServiceState.Running, 1); };
                await RunPreConnectCheckAsync(false, true);
                bool ok = state.Service == ConnectionStates.ServiceState.Running && idleMonitor.Last != null &&
                    !idleMonitor.Busy && CurrentPermissions().CanConnect;
                if (!ok) Console.WriteLine("NETWORK_FRESH_OBSERVATION_FAIL service=" + state.Service +
                    " cached=" + (idleMonitor.Last != null) + " busy=" + idleMonitor.Busy);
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
                using (var gate = new ServiceTransactionController(() => null, () => null, () => ServiceJournal.Load(path)))
                {
                    var first = gate.ReserveUpdateAsync();
                    if (!PumpTaskForTest(first,3000) || first.Result == null) return false;
                    using (first.Result)
                    {
                        try { journal.Begin("prepare","Running"); return false; }
                        catch (IOException) { }
                        var review = gate.ReviewUpdateAsync();
                        if (!PumpTaskForTest(review,3000) || !review.Result) return false;
                    }
                    journal = ServiceJournal.Load(path);
                    journal.Begin("prepare","Running");
                    services.RememberJournal(ServiceJournal.Load(path));
                    if (services.Pending || CanPrepareInstall(null,operations.Generation) || IsIdleForUpdate()) return false;
                    var pending = gate.ReserveUpdateAsync();
                    if (!PumpTaskForTest(pending,3000) || pending.Result != null) return false;
                    journal.Complete(10,"Stopped",false);
                    services.RememberJournal(ServiceJournal.Load(path));
                    if (!CanPrepareInstall(null,operations.Generation) || !IsIdleForUpdate()) return false;
                    var confirmed = gate.ReserveUpdateAsync();
                    if (!PumpTaskForTest(confirmed,3000) || confirmed.Result == null) return false;
                    using (confirmed.Result)
                    {
                        if (!journal.NeedsRecovery) return false;
                        File.WriteAllText(path,"invalid fixture");
                        var damaged = gate.ReviewUpdateAsync();
                        if (!PumpTaskForTest(damaged,3000) || damaged.Result) return false;
                    }
                    var invalid = gate.ReserveUpdateAsync();
                    if (!PumpTaskForTest(invalid,3000) || invalid.Result != null) return false;
                    File.Delete(path);
                    journal = ServiceJournal.Load(path);
                    Console.WriteLine("UPDATE_SERVICE_JOURNAL_PASS");
                }
                journal.Begin("prepare", "Running");
                // Inject the same ownership transfer state as a timed-out helper.
                if (!operations.TryBeginService(false)) return false;
                if (!operations.BeginMutation(operations.Generation)) return false;
                services.Track(stub,journal);
                operations.FinishService(services.Pending);
                if (!operations.CanReviewPending || operations.Quiescent) return false;
                RefreshOperationPermissions();
                readServiceState = delegate { return "StopPending"; };
                if (!PumpTaskForTest(PollTimedOutServiceAsync(), 3000) || !operations.ServiceBusy) return false;
                Task<bool> conflicting = RunServiceAction(false);
                if (!PumpTaskForTest(conflicting, 3000) || conflicting.Result) return false;
                if (!RequestStop(stub)) { Console.WriteLine("SERVICE_STUB_STOP_WRITE_FAIL"); return false; }
                if (!stub.WaitForExit(5000)) { Console.WriteLine("SERVICE_STUB_STOP_TIMEOUT"); return false; }
                if (stub.ExitCode!=0) { Console.WriteLine("SERVICE_STUB_STOP_EXIT "+stub.ExitCode); return false; }
                if (!PumpTaskForTest(PollTimedOutServiceAsync(), 3000) || !operations.ServiceBusy || !ServiceJournal.Load(path).HasPending) return false;
                readServiceState = delegate { return "Stopped"; };
                using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (!PumpTaskForTest(PollTimedOutServiceAsync(), 3000) || !operations.ServiceBusy || !journal.HasPending) return false;
                }
                if (!PumpTaskForTest(PollTimedOutServiceAsync(), 3000)) return false;
                bool ok = !operations.ServiceBusy && !services.Pending && !ServiceJournal.Load(path).HasPending &&
                    services.JournalBlocksUpdate && !IsIdleForUpdate() &&
                    connect.Enabled && prepare.Enabled && restore.Enabled && running == null && activeTask == null &&
                    ServiceJournal.Load(path).Result == "failed:unknown" && !ServiceJournal.Load(path).HasConfirmedOutcome;
                Console.WriteLine(ok ? "SERVICE_RECOVERY_PASS" : "SERVICE_RECOVERY_FAIL");
                return ok;
            }
            finally
            {
                if (services.Pending)
                {
                    operations.FinishService(false);
                    try { if (!stub.HasExited) { RequestStop(stub); if (!stub.WaitForExit(5000)) stub.Kill(); } } catch { }
                    services.Dispose();
                }
                readServiceState = CurrentServiceState;
                try { File.Delete(path); File.Delete(path + ".lock"); } catch { }
            }
        }

#if CHEZHI_LICENSED && CHEZHI_LICENSED_TEST
        private Action<string> licenseClickProbe;

        private bool CheckLicensePageForTest()
        {
            bool previousStopped = operations.Cancelled;
            operations.BeginConnection();
            if (!operations.TryBeginCheck(operations.Generation)) return false;
            RefreshOperationPermissions();
            navigation[4].PerformClick();
            string observed = null;
            licenseClickProbe = delegate(string action) { observed = action; };
            try
            {
                var advanced=Descendants(detail).OfType<Button>().Single(b=>b.Text=="展开高级管理");
                advanced.PerformClick();
                if(advanced.Text!="收起高级管理") return false;
                string[] captions = { "更换卡密", "清除卡密", "导出申请", "导入文件", "检查授权", "核对卡密" };
                string[] expected = { "replace", "forget", "offline0", "offline1", "offline2", "offline3" };
                if (trayLicenseReplace.Enabled || trayLicenseForget.Enabled) return false;
                foreach (string caption in captions)
                {
                    Descendants(detail).OfType<Button>().Single(b => b.Text == caption).PerformClick();
                    if (observed != "confirm:" + caption || operations.Cancelled || !navigation[4].Selected) return false;
                }
                operations.EndCheck();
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
                operations.EndCheck();
                if (previousStopped) operations.Cancel(); else operations.BeginConnection();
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
            licenseManagement.Begin();
            RefreshOperationPermissions();
            if (connect.Enabled || prepare.Enabled || !restore.Enabled ||
                trayLicenseReplace.Enabled || trayLicenseForget.Enabled) return false;
            if (!PumpTaskForTest(ConnectCommandAsync(), 3000) || activeTask != null || running != null) return false;
            licenseManagement.End();
            RefreshOperationPermissions();
            if (!trayLicenseReplace.Enabled || !trayLicenseForget.Enabled) return false;
            operations.ChangePower(true);
            if (LicenseManagementContextValid()) return false;
            RefreshOperationPermissions();
            if (trayLicenseReplace.Enabled || trayLicenseForget.Enabled) return false;
            operations.ChangePower(false);
            RefreshOperationPermissions();
            connection.AttachForTest(new AuthTask("dummy-user", "dummy-pass", 1, false));
            operations.BeginConnection();
            bool denied = false;
            try { StartAuthProcess(); }
            catch (InvalidOperationException ex) { denied = ex.Message == LicenseRequiredMessage; }
            if (!denied || running != null || corePath != null) return false;
            // Real stop/cancel path must work without licensing.
            if (!operations.TryBeginCheck(operations.Generation)) return false;
            RefreshOperationPermissions();
            if (!stop.Enabled) return false;
            BeginStop();
            operations.EndCheck();
            RefreshOperationPermissions();
            if (!operations.Cancelled || activeTask != null || running != null || !restore.Enabled || licenseGate.Allowed)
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
            connection.AttachForTest(new AuthTask("dummy-user", "dummy-pass", 1, false));
            operations.BeginConnection();
            bool offlineDenied = false;
            try { await StartAuthProcess(); }
            catch (InvalidOperationException ex) { offlineDenied = ex.Message == "Offline test cannot authenticate."; }
            RequireFixture(offlineDenied && running == null && corePath == null,
                "positive authorization did not reach offline safety boundary");
            RequireFixture(operations.TryBeginCheck(operations.Generation),
                "main window could not begin cancellation check");
            RefreshOperationPermissions();
            RequireFixture(stop.Enabled, "cancel not available");
            BeginStop();
            operations.EndCheck();
            RefreshOperationPermissions();
            RequireFixture(!licenseGate.Allowed && operations.Cancelled && activeTask == null && restore.Enabled,
                "main window cancellation failed to invalidate authorization");
            connection.AttachForTest(new AuthTask("dummy-user", "dummy-pass", 1, false));
            operations.BeginConnection();
            bool denied = false;
            try { await StartAuthProcess(); }
            catch (InvalidOperationException ex) { denied = ex.Message == LicenseRequiredMessage; }
            RequireFixture(denied && running == null && corePath == null,
                "invalidated main window admission");
            connection.Release();
            RequireFixture(await licenseGate.VerifyAsync(this, false) && licenseGate.Allowed,
                "main window fresh online verification");
            await ApplyPowerTransitionAsync(true);
            RequireFixture(!licenseGate.Allowed && operations.Suspended && !connect.Enabled,
                "main window suspend did not invalidate");
            await ApplyPowerTransitionAsync(false);
            RequireFixture(!licenseGate.Allowed && !operations.Suspended && restore.Enabled,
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
            connection.AttachForTest(new AuthTask("dummy-user", "dummy-pass", 1, false));
            operations.BeginConnection();
            await HandleAuthorizationRejectionAsync();
            RequireFixture(operations.Cancelled && activeTask == null && !retryTimer.Enabled &&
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
                !networkChanges.Subscribed;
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
            operations.RequestExit(); Close(); Application.DoEvents();
            return ok && IsDisposed;
        }

        // P10/A06 崩溃注入验证：以 --ephemeral-crash 钩子启动（发 WAIT_NETWORK 后非零退出），
        // 断言 OnCoreExit 将其判定为崩溃并调度了有界自动重试（第 1/2 次、10 秒档）。
        // 全程离线，无任何网络探测与真实认证。
        internal bool CheckAutoRetryForTest()
        {
            ExtractCore(); // 本测试要真实启动核心（--self-test-ui 主入口不预释放核心）
            account.Text = "retry-user"; password.Text = "retry-pass";
            operations.BeginConnection(); recovery.BeginConnection();
            connection.AttachForTest(new AuthTask(account.Text, password.Text, channel.SelectedIndex + 1, false));
            if (!PumpTaskForTest(StartAuthProcess("--ephemeral-crash"), 15000)) return false;
            if (running == null) return false;
            for (int i = 0; i < 80 && !running.HasExited; i++) { System.Threading.Thread.Sleep(100); Application.DoEvents(); }
            if (!running.HasExited) { operations.Cancel(); retryTimer.Stop(); return false; }
            // 泵消息让 Exited 回调（BeginInvoke）落地并执行 OnCoreExit → ScheduleAutoRetry
            for (int i = 0; i < 10; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(50); }
            bool ok = recovery.Attempts == 1 && retryTimer.Enabled && state.Auth == ConnectionStates.AuthState.RetryScheduled &&
                !connect.Enabled && !prepare.Enabled && !restore.Enabled && stop.Enabled;
            account.Text = "edited-user";
            ok &= activeTask != null && activeTask.Username == "retry-user";
            // 清理：取消重试，模拟用户停止（不变量验证：停止后重试被取消）
            StopClicked(stop, EventArgs.Empty);
            ok &= operations.Cancelled && !retryTimer.Enabled && activeTask == null && state.Auth == ConnectionStates.AuthState.Idle;
            RetryTimerTick(null, EventArgs.Empty);
            ok &= running != null && running.HasExited;
            try { if (running != null) { running.Dispose(); running = null; } } catch { }
            operations.RequestExit(); Close(); Application.DoEvents();
            return ok && IsDisposed && !retryTimer.Enabled;
        }

        private bool SaveCredentials(bool announce)
        {
            if (!isSelfTest) throw new InvalidOperationException();
            Task<bool> op = SaveCredentialsAsync(announce);
            return PumpTaskForTest(op, 5000) && op.Result;
        }
    }
}
