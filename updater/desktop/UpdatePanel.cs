using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
#if CHEZHI_LICENSED
using UpdatePrompt = Program.DialogUI;
#else
using UpdatePrompt = System.Windows.Forms.MessageBox;
#endif

internal sealed class UpdatePanel : Form
{
    public sealed class Offer
    {
        public string version { get; set; }
        public string notes { get; set; }
        public string policy { get; set; }
        public string offer_sha256 { get; set; }
        public bool required { get; set; }
        public long policy_valid_until { get; set; }
        public long bytes { get; set; }
    }

    public sealed class Transfer
    {
        public long downloaded { get; set; }
        public long total { get; set; }
        public long retry_seconds { get; set; }
        public string phase { get; set; }
    }

    private sealed class CheckResult
    {
        public string result { get; set; }
        public string version { get; set; }
        public string notes { get; set; }
    }

    private readonly Label state = new Label();
    private readonly RichTextBox notes = new RichTextBox { DetectUrls=false };
#if CHEZHI_LICENSED
    private readonly Button check = Program.DialogUI.ActionButton("检查更新",true);
    private readonly Button download = Program.DialogUI.ActionButton("下载更新");
    private readonly Button cancel = Program.DialogUI.ActionButton("取消下载");
#else
    private readonly Button check = new Button();
    private readonly Button download = new Button();
    private readonly Button cancel = new Button();
#endif
    private CancellationTokenSource operation;
    private DownloadDialog downloadDialog;
    private Offer selectedOffer;
    private readonly Action<Offer> onOffer;
    private readonly Func<bool> canUpdate;
    private readonly bool checkOnly;
    private readonly Task priorOperation;
    private bool waitedForPriorOperation;
    private static int helperInUse;

    private sealed class TransferMeter : ProgressBar
    {
        internal TransferMeter()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Rectangle track = ClientRectangle;
            int height = Math.Min(track.Height, Math.Max(8, Font.Height / 2));
            track.Y += (track.Height - height) / 2;
            track.Height = height;
            using (var background = new SolidBrush(Color.FromArgb(227, 233, 247))) e.Graphics.FillRectangle(background, track);
            track.Width = (int)((long)track.Width * Value / Maximum);
            using (var fill = new SolidBrush(Color.FromArgb(55, 126, 245))) e.Graphics.FillRectangle(fill, track);
        }
    }

    internal void RevokeConsent()
    {
        if (checkOnly) return;
        if (operation != null) operation.Cancel();
        if (downloadDialog != null) downloadDialog.Close();
        check.Enabled = download.Enabled = false;
#if CHEZHI_DESKTOP_HANDOFF
        install.Enabled = false;
#endif
        state.Text = "更新设置已变更，请关闭后重新检查。";
    }
#if CHEZHI_DESKTOP_HANDOFF
#if CHEZHI_LICENSED
    private readonly Button install = Program.DialogUI.ActionButton("退出并安装");
#else
    private readonly Button install = new Button();
#endif
    private readonly Func<Offer, Task<bool>> onInstall;
    private bool preparingInstall;
#endif
    private static readonly Regex OfferDigest = new Regex(@"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ReleaseNoteLinks = new Regex(
        @"(?ix)(?:(?:[a-z][a-z0-9+.-]*://|www\.|mailto:)[^\s<>\u3000-\u9fff]+|\b(?:[a-z0-9-]+\.)+[a-z]{2,}(?:\:[0-9]+)?(?:/[^\s<>\u3000-\u9fff]*)?)",
        RegexOptions.CultureInvariant);
#if CHEZHI_PUBLIC_FIRST_INSTALL
    private const int CheckTimeoutSeconds = 15;
#else
    private const int CheckTimeoutSeconds = 30;
#endif

    private sealed class OfferChangedException : IOException { }
    private sealed class HelperBusyException : IOException { }
    private sealed class TransferFailedException : IOException
    {
        internal TransferFailedException(string result) : base(result == "stage-integrity" ? "安装包未通过完整性或签名校验，无法安装。" :
            result == "stage-paused" ? "多次重连仍无进展，下载已暂停。网络恢复后可重试续传。" :
            result == "stage-catalog" ? "更新发布信息未通过验证。请重新检查更新。" :
            result == "stage-response" ? "更新服务返回的文件响应无效，请重试。" :
            result == "stage-space" ? "更新缓存所在磁盘空间不足，请释放空间后重试。" :
            result == "stage-cache" ? "无法写入更新缓存，请检查本机权限后重试。" : "无法完成下载或校验，请重试。") { }
    }

#if CHEZHI_UPDATE_FIXTURE
    internal static Action<Process> FixtureTerminateHelper;
#endif

    internal UpdatePanel(Offer initial, Action<Offer> onOffer = null
#if CHEZHI_DESKTOP_HANDOFF
        , Func<Offer, Task<bool>> onInstall = null
#endif
        , Func<bool> canUpdate = null, bool checkOnly = false, Task priorOperation = null)
    {
        this.checkOnly = checkOnly;
        this.priorOperation = priorOperation;
        this.onOffer = onOffer;
        this.canUpdate = canUpdate ?? (() => true);
        Text = "软件更新";
        BackColor = Color.FromArgb(247,248,255);
        ForeColor = Color.FromArgb(23,30,54);
        Font = new Font("Microsoft YaHei UI",9F);
        ClientSize = new Size(550, 350);
        MinimumSize = new Size(480, 300);
        StartPosition = FormStartPosition.CenterParent;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), RowCount = 4, ColumnCount = 1 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.Controls.Add(new Label { Text = "当前版本 " + UpdateBuildInfo.Version, Dock = DockStyle.Fill, AutoEllipsis = true }, 0, 0);
        state.Dock = DockStyle.Fill;
        layout.Controls.Add(state, 0, 1);
        notes.Multiline = true;
        notes.ReadOnly = true;
        notes.ScrollBars = RichTextBoxScrollBars.Vertical;
        notes.Dock = DockStyle.Fill;
        layout.Controls.Add(notes, 0, 2);
#if !CHEZHI_LICENSED
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        check.Text = "检查更新";
        download.Text = "下载更新";
        cancel.Text = "取消下载";
        foreach (var button in new[] { cancel, download, check }) {
            button.AutoSize = true;
            actions.Controls.Add(button);
        }
#endif
#if CHEZHI_DESKTOP_HANDOFF
        this.onInstall = onInstall;
#if !CHEZHI_LICENSED
        install.Text = "退出并安装";
        install.AutoSize = true;
        actions.Controls.Add(install);
#endif
        install.Visible = !checkOnly && onInstall != null;
        install.Click += async delegate { await ConfirmInstall(); };
        FormClosing += delegate(object sender, FormClosingEventArgs e) {
            if (preparingInstall && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        };
#endif
#if CHEZHI_LICENSED
        layout.BackColor=notes.BackColor=Color.White;
        layout.Padding=Padding.Empty;
        layout.RowStyles[3].Height=0;
        notes.BorderStyle=BorderStyle.None;
        notes.TabStop=false;
        Program.DialogUI.Frame(this,"软件更新",580,390,layout,check,download,cancel
#if CHEZHI_DESKTOP_HANDOFF
            ,install
#endif
        );
#else
        foreach (Button action in actions.Controls)
        {
            action.FlatStyle = FlatStyle.Flat;
            action.FlatAppearance.BorderSize = 0;
            action.BackColor = action == cancel ? Color.White : Color.FromArgb(55,126,245);
            action.ForeColor = action == cancel ? ForeColor : Color.White;
            action.Cursor = Cursors.Hand;
        }
        layout.Controls.Add(actions, 0, 3);
        Controls.Add(layout);
#endif
        check.Click += async delegate { await Check(); };
        download.Visible = !checkOnly;
#if CHEZHI_PUBLIC_FIRST_INSTALL
        cancel.Text = "关闭";
#endif
        download.Click += async delegate { await ShowDownload(); };
        cancel.Click += delegate {
            if (operation != null) operation.Cancel();
#if CHEZHI_DESKTOP_HANDOFF
            if (preparingInstall) return;
#endif
            Close();
        };
        FormClosing += delegate { if (operation != null) operation.Cancel(); };
        SetOffer(initial);
        Shown += async delegate { if (initial == null) await Check(); };
    }

#if CHEZHI_PUBLIC_FIRST_INSTALL
    private static string Description(string version, string notes, string heading)
    {
        string value = ReleaseNoteLinks.Replace(notes ?? "", "").Trim();
        if (value.Length == 0 || value == "CheZhi Campus Public " + version) return "暂无更新说明。";
        return heading + "\r\n" + value;
    }
#endif

    private void SetOffer(Offer offer)
    {
        selectedOffer = offer;
        download.Text = "下载更新";
        download.Enabled = !checkOnly && offer != null;
        download.Visible = download.Enabled;
        cancel.Enabled = true;
        cancel.Text = "关闭";
#if CHEZHI_DESKTOP_HANDOFF
        install.Enabled = false;
        install.Visible = false;
#endif
        if (offer == null) {
            state.Text = "暂无可用更新";
            notes.Clear();
        } else {
#if !CHEZHI_PUBLIC_FIRST_INSTALL
            state.Text = (offer.required ? "必须更新 " : offer.policy == "recommended" ? "推荐更新 " : "发现版本 ") + offer.version;
            notes.Text = ReleaseNoteLinks.Replace(offer.notes ?? "", "");
#else
            state.Text = "最新版本 " + offer.version + (offer.required ? "（必须更新）" : offer.policy == "recommended" ? "（推荐更新）" : "");
            notes.Text = Description(offer.version, offer.notes, "更新内容") + (checkOnly ? "\r\n\r\n当前副本不支持原地安装。" : "");
            cancel.Enabled = true;
#endif
        }
    }


    private async Task Check()
    {
        if (operation != null || downloadDialog != null) return;
        if (!canUpdate()) { RevokeConsent(); return; }
        var budget = TimeSpan.FromSeconds(CheckTimeoutSeconds);
        using (var tokenSource = new CancellationTokenSource(budget)) {
            var elapsed = Stopwatch.StartNew();
            operation = tokenSource;
            SetOffer(null);
            check.Enabled = false;
            check.Visible = false;
            cancel.Enabled = true;
            cancel.Text = "取消检查";
            state.Text = "正在检查…";
            try {
                if (priorOperation != null) {
                    if (!priorOperation.IsCompleted && waitedForPriorOperation) throw new HelperBusyException();
                    waitedForPriorOperation = true;
                    await AwaitCancellation(priorOperation, tokenSource.Token);
                }
                CheckResult result = null;
                var offer = await QueryCore(null, null, tokenSource.Token, value => result = value);
                tokenSource.Token.ThrowIfCancellationRequested();
                if (elapsed.Elapsed >= budget) throw new OperationCanceledException();
                if (IsDisposed) return;
                if (!canUpdate()) { RevokeConsent(); return; }
                SetOffer(offer);
                if (offer == null) {
                    state.Text = result.result == "no-release" ? "检查完成：当前没有已发布版本。" :
                        result.result == "no-applicable-update" ? "检查完成：当前没有适用的更新。" : "检查完成：当前已是最新版。";
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    notes.Text = Description(UpdateBuildInfo.Version, result.notes, "版本 " + UpdateBuildInfo.Version + " 的更新内容");
#endif
                }
                if (onOffer != null) onOffer(offer);
            } catch (HelperBusyException) {
                if (!IsDisposed) state.Text = "上一次更新操作仍在结束，请稍后重试。";
            } catch (OperationCanceledException) {
                if (!IsDisposed) state.Text = "检查超时，请重试。";
            } catch {
                if (!IsDisposed) state.Text = "暂时无法检查更新，请重试。";
            } finally {
                operation = null;
                if (!IsDisposed) {
                    check.Visible = true;
                    if (!canUpdate()) RevokeConsent();
                    else check.Enabled = true;
                    cancel.Text = "关闭";
                    cancel.Enabled = true;
                }
            }
        }
    }

    private async Task ShowDownload()
    {
        var approved = selectedOffer;
        if (checkOnly || approved == null || operation != null || downloadDialog != null) return;
        if (!canUpdate()) { RevokeConsent(); return; }
        bool canInstall = false;
#if CHEZHI_DESKTOP_HANDOFF
        canInstall = onInstall != null;
#endif
        using (var dialog = new DownloadDialog(approved, canInstall)) {
            downloadDialog = dialog;
            DialogResult choice;
            try { choice = dialog.ShowDialog(this); }
            finally { downloadDialog = null; }
            if (IsDisposed) return;
            if (!canUpdate()) { RevokeConsent(); return; }
            if (dialog.OfferChanged) {
                SetOffer(null);
                state.Text = "更新发布已变更，请重新检查。";
                return;
            }
            var verified = dialog.Verified;
            if (verified == null) {
                if (dialog.Cancelled) state.Text = "下载已取消。可再次下载并继续传输。";
                return;
            }
            SetOffer(verified);
            if (onOffer != null) onOffer(verified);
            state.Text = "已下载并核验版本 " + verified.version;
            download.Visible = download.Enabled = false;
#if CHEZHI_DESKTOP_HANDOFF
            install.Visible = install.Enabled = canInstall;
            if (choice == DialogResult.OK) await ConfirmInstall();
#else
            await Task.FromResult(false);
#endif
        }
    }

    private sealed class DownloadDialog : Form
    {
        private readonly Offer approved;
        private readonly bool canInstall;
        private readonly Label networkState = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Label transferDetail = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        private readonly ProgressBar transferBar = new TransferMeter { Dock = DockStyle.Fill, Maximum = 1000, AccessibleName = "下载进度" };
        private readonly Button primary;
        private readonly Button close;
        private CancellationTokenSource transfer;

        internal Offer Verified { get; private set; }
        internal bool Cancelled { get; private set; }
        internal bool OfferChanged { get; private set; }

        internal DownloadDialog(Offer offer, bool canInstall)
        {
            approved = offer;
            this.canInstall = canInstall;
            primary = Action("重试下载", true);
            close = Action("取消下载", false);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Color.White };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 27));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 33));
            layout.Controls.Add(networkState, 0, 0);
            layout.Controls.Add(transferBar, 0, 1);
            layout.Controls.Add(transferDetail, 0, 2);
            string heading = "下载更新  " + offer.version;
#if CHEZHI_LICENSED
            Program.DialogUI.Frame(this, heading, 448, 235, layout, primary, close);
#else
            Text = heading;
            AccessibleName = heading;
            Font = new Font("Microsoft YaHei UI", 10F);
            BackColor = Color.FromArgb(247, 248, 255);
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(448, 212);
            Padding = new Padding(20);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
            footer.Controls.AddRange(new Control[] { primary, close });
            Controls.Add(layout);
            Controls.Add(footer);
#endif
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ShowInTaskbar = MinimizeBox = MaximizeBox = false;
            primary.Visible = false;
            Shown += async delegate { await RunDownload(); };
            primary.Click += async delegate {
                if (Verified != null) { DialogResult = DialogResult.OK; Close(); }
                else await RunDownload();
            };
            close.Click += delegate { Close(); };
            FormClosing += delegate {
                if (transfer == null) return;
                Cancelled = true;
                transfer.Cancel();
            };
            CancelButton = close;
            Render(null);
            networkState.Text = "正在连接更新服务…";
        }

        private static Button Action(string caption, bool primary)
        {
#if CHEZHI_LICENSED
            return Program.DialogUI.ActionButton(caption, primary);
#else
            return new Button { Text = caption, AutoSize = true };
#endif
        }

        private void Render(Transfer value)
        {
            long total = value != null && value.total > 0 ? value.total : approved.bytes;
            long received = value == null ? 0 : Math.Max(0, Math.Min(total, value.downloaded));
            transferBar.Value = total > 0 ? (int)(received * transferBar.Maximum / total) : 0;
            transferBar.Invalidate();
            transferDetail.Text = total > 0 ? String.Format("{0:P1}    已下载 {1} / {2}", (double)received / total,
                FormatTransferBytes(received), FormatTransferBytes(total)) : "正在核对文件大小…";
        }

        private static string FormatTransferBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1048576) return (bytes / 1024.0).ToString("N1") + " KiB";
            return (bytes / 1048576.0).ToString("N2") + " MiB";
        }

        private async Task RunDownload()
        {
            if (transfer != null || Verified != null || OfferChanged) return;
            using (var tokenSource = new CancellationTokenSource()) {
                transfer = tokenSource;
                primary.Visible = false;
                close.Text = "取消下载";
                networkState.Text = "正在连接更新服务…";
                var progress = new Progress<Transfer>(value => {
                    if (value == null || transfer != tokenSource || IsDisposed || tokenSource.IsCancellationRequested) return;
                    Render(value);
                    networkState.Text = value.phase == "reconnecting" ? String.Format("连接中断 · {0} 秒后重连", value.retry_seconds) :
                        value.phase == "verifying" ? "下载完成 · 正在校验签名" : "已连接 · 正在下载";
                });
                try {
                    var result = await QueryCore(approved, progress, tokenSource.Token, null);
                    tokenSource.Token.ThrowIfCancellationRequested();
                    if (IsDisposed) return;
                    Verified = result;
                    Render(new Transfer { downloaded = result.bytes, total = result.bytes });
                    networkState.Text = "下载完成 · 签名与完整性校验通过";
                    primary.Text = "安装更新";
                    primary.Visible = canInstall;
                } catch (OfferChangedException) {
                    OfferChanged = true;
                    if (!IsDisposed) networkState.Text = "更新发布已变更，请关闭后重新检查。";
                } catch (OperationCanceledException) {
                    Cancelled = true;
                } catch (Exception ex) {
                    if (!IsDisposed) {
                        networkState.Text = ex is TransferFailedException ? ex.Message :
                            ex is HelperBusyException ? "上一次下载正在结束，请稍后重试。" : "暂时无法完成下载，请重试。";
                        primary.Visible = true;
                    }
                } finally {
                    transfer = null;
                    if (!IsDisposed) close.Text = Verified != null && canInstall ? "稍后安装" : "关闭";
                }
            }
        }
    }

#if CHEZHI_DESKTOP_HANDOFF
    private async Task ConfirmInstall()
    {
        var offer = selectedOffer;
        if (checkOnly || preparingInstall || operation != null || !install.Enabled || offer == null || onInstall == null) return;
        if (UpdatePrompt.Show(this, "安装 " + offer.version + " 需要退出澈知科技。请先结束正在使用的认证会话，并选择可以短暂关闭软件的时间。现在继续？",
            "确认安装更新", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        if (!canUpdate()) { RevokeConsent(); return; }
        preparingInstall = true;
        check.Enabled = download.Enabled = install.Enabled = false;
        state.Text = "正在复核更新并准备安装…";
        try {
            if (await onInstall(offer) && !IsDisposed) {
                preparingInstall = false;
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            if (!IsDisposed) state.Text = "暂时无法交接安装。请结束认证或服务操作后重试。";
        }
        catch (DesktopUpdateSpaceException) {
            if (!IsDisposed) state.Text = "可用磁盘空间不足，无法保留回滚所需空间。请释放空间后重试。";
        }
        catch (DesktopUpdatePermissionsException) {
            if (!IsDisposed) state.Text = "安装位置的权限不安全。请联系支持核对目录权限。";
        }
        finally {
            preparingInstall = false;
            if (!IsDisposed)
            {
                if (!canUpdate()) RevokeConsent();
                else {
                    check.Enabled = install.Enabled = true;
#if !CHEZHI_PUBLIC_FIRST_INSTALL
                    download.Enabled = true;
#endif
                }
            }
        }
    }
#endif

    internal static Task<Offer> Query(Offer approved, IProgress<Transfer> progress, CancellationToken cancellation)
    {
        return QueryCore(approved, progress, cancellation, null);
    }

    // Cancellation callbacks publish a signal. Process termination and confirmation
    // run on the worker even when the caller has already returned.
    private static async Task AwaitCancellation(Task work, CancellationToken cancellation)
    {
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (cancellation.Register(() => signal.TrySetResult(true))) {
            await Task.WhenAny(work, signal.Task).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            await work.ConfigureAwait(false);
        }
    }

    private static void TerminateHelper(Process process)
    {
        try {
#if CHEZHI_UPDATE_FIXTURE
            if (FixtureTerminateHelper != null) { FixtureTerminateHelper(process); return; }
#endif
            process.Kill();
        } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    // Called only on the worker. Keep the image lease and single-helper
    // gate until actual exit even if the OS refuses termination.
    private static void StopAndWait(Process process)
    {
        for (int attempt = 0; attempt < 3; attempt++) {
            TerminateHelper(process);
            if (process.WaitForExit(1000 << attempt)) return;
        }
        // A persistent failure must not cause busy polling or a second helper.
        while (!process.WaitForExit(30000)) { }
    }

    private static async Task<Offer> QueryCore(Offer approved, IProgress<Transfer> progress, CancellationToken cancellation,
        Action<CheckResult> onCheckResult)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref helperInUse, 1, 0) != 0) throw new HelperBusyException();
        var work = Task.Run(() => RunHelper(approved, progress, cancellation, onCheckResult));
        // Observe faults even if the foreground has returned on timeout or cancellation.
        var observed = work.ContinueWith(task => { var ignored = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await AwaitCancellation(work, cancellation).ConfigureAwait(false);
        return await work.ConfigureAwait(false);
    }

    private static Offer RunHelper(Offer approved, IProgress<Transfer> progress, CancellationToken cancellation,
        Action<CheckResult> onCheckResult)
    {
        bool exitConfirmed = true; // No child yet.
        try {
            cancellation.ThrowIfCancellationRequested();
            string digest = approved == null ? null : approved.offer_sha256;
            if (approved != null && (digest == null || !OfferDigest.IsMatch(digest))) throw new IOException("Invalid approved offer digest");
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CheZhi.Update.exe");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Unexpected updater link");
            // Retain the read lease through process creation to prevent an in-place swap.
            using (var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = SHA256.Create()) {
                string actual = BitConverter.ToString(hash.ComputeHash(image)).Replace("-", "");
                if (!actual.Equals(UpdateBuildInfo.HelperHash, StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected updater digest");
                var info = new ProcessStartInfo(path, approved == null ? "check" : "stage-desktop " + digest) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    RedirectStandardInput = approved != null,
                    StandardOutputEncoding = new System.Text.UTF8Encoding(false),
                };
                using (var process = new Process { StartInfo = info }) {
                    process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs args) {
                        var data = args.Data;
                        if (progress == null || String.IsNullOrEmpty(data) || data.Length > 256 || data[0] != '{') return;
                        try { progress.Report(new JavaScriptSerializer().Deserialize<Transfer>(data)); } catch (ArgumentException) { } catch (InvalidOperationException) { }
                    };
                    cancellation.ThrowIfCancellationRequested();
                    if (!process.Start()) throw new IOException("Unable to start update helper");
                    exitConfirmed = false;
                    bool terminationRequested = false;
                    Stopwatch stageCancellation = null;
                    try {
                        var output = process.StandardOutput.ReadToEndAsync();
                        process.BeginErrorReadLine();
                        while (!process.WaitForExit(100)) {
                            if (cancellation.IsCancellationRequested && !terminationRequested) {
                                if (approved != null && stageCancellation == null) {
                                    stageCancellation = Stopwatch.StartNew();
                                    try { process.StandardInput.BaseStream.WriteByte(1); process.StandardInput.BaseStream.Flush(); }
                                    catch (IOException) { } catch (InvalidOperationException) { }
                                }
                                if (stageCancellation != null && stageCancellation.Elapsed < TimeSpan.FromSeconds(2)) continue;
                                terminationRequested = true;
                                StopAndWait(process);
                                break;
                            }
                        }
                        exitConfirmed = true;
                        cancellation.ThrowIfCancellationRequested();
                        AwaitCancellation(output, cancellation).GetAwaiter().GetResult();
                        string result = output.GetAwaiter().GetResult().Trim();
                        if (process.ExitCode != 0) {
                            if (approved != null) throw new TransferFailedException(result);
                            throw new IOException("Update operation failed");
                        }
                        if (result == "offer-changed") throw new OfferChangedException();
                        if (result == "no-release" || result == "up-to-date" || result == "no-applicable-update") {
                            if (approved != null) throw new OfferChangedException();
                            if (onCheckResult != null) onCheckResult(new CheckResult { result = result });
                            return null;
                        }
                        var serializer = new JavaScriptSerializer();
#if CHEZHI_PUBLIC_FIRST_INSTALL
                        var checkResult = serializer.Deserialize<CheckResult>(result);
                        if (checkResult != null && checkResult.result == "current-release") {
                            if (approved != null) throw new OfferChangedException();
                            if (checkResult.version != UpdateBuildInfo.Version) throw new IOException("Unexpected current release version");
                            if (onCheckResult != null) onCheckResult(checkResult);
                            return null;
                        }
#endif
                        var offer = serializer.Deserialize<Offer>(result);
                        if (offer == null || String.IsNullOrWhiteSpace(offer.version) ||
                            offer.offer_sha256 == null || !OfferDigest.IsMatch(offer.offer_sha256) ||
                            (offer.required && offer.policy_valid_until <= 0)) throw new IOException("Invalid update result");
                        if (approved != null && !String.Equals(digest, offer.offer_sha256, StringComparison.Ordinal)) throw new OfferChangedException();
                        return offer;
                    } finally {
                        if (!exitConfirmed) {
                            if (!terminationRequested) StopAndWait(process);
                            else if (!process.HasExited) process.WaitForExit();
                            exitConfirmed = true;
                        }
                    }
                }
            }
        } finally {
            if (exitConfirmed) Interlocked.Exchange(ref helperInUse, 0);
        }
    }
}

// A failed fetch leaves only an already-verified, bounded in-process lease.
// A verified withdrawal or non-mandatory response explicitly clears it.
internal sealed class UpdatePolicyLease
{
    private string requiredVersion;
    private long expiresAtUtc, expiresAtTick;

    internal void Observe(UpdatePanel.Offer offer, long utcSeconds, long tick)
    {
        requiredVersion = null;
        if (offer == null || !offer.required || offer.policy_valid_until <= utcSeconds) return;
        long seconds = Math.Min(300, offer.policy_valid_until - utcSeconds);
        expiresAtUtc = offer.policy_valid_until;
        expiresAtTick = tick + seconds * Stopwatch.Frequency;
        requiredVersion = offer.version;
    }

    internal string RequiredVersion(long utcSeconds, long tick)
    {
        return utcSeconds < expiresAtUtc && tick < expiresAtTick ? requiredVersion : null;
    }
}
