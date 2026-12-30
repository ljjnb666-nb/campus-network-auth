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
using UpdatePrompt = DialogUI;
#else
using UpdatePrompt = System.Windows.Forms.MessageBox;
#endif

internal sealed class UpdatePanel : Form
{
    private readonly Label state = new Label();
    private readonly RichTextBox notes = new RichTextBox { DetectUrls=false };
#if CHEZHI_LICENSED
    private readonly Button check = DialogUI.ActionButton("检查更新",true);
    private readonly Button download = DialogUI.ActionButton("下载更新");
    private readonly Button cancel = DialogUI.ActionButton("取消下载");
#else
    private readonly Button check = new Button();
    private readonly Button download = new Button();
    private readonly Button cancel = new Button();
#endif
    private CancellationTokenSource operation;
    private DownloadDialog downloadDialog;
    private UpdateOffer selectedOffer;
    private readonly Action<UpdateOffer> onOffer;
    private readonly Func<bool> canUpdate;
    private readonly bool checkOnly;
    private readonly Task priorOperation;
    private bool waitedForPriorOperation;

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
#if CHEZHI_LICENSED
            Color backgroundColor=DesktopTheme.Divider, progressColor=DesktopTheme.StatusInk(DesktopTheme.ToneBusy);
#else
            Color backgroundColor=Color.FromArgb(227,233,247), progressColor=Color.FromArgb(55,126,245);
#endif
            using (var background = new SolidBrush(backgroundColor)) e.Graphics.FillRectangle(background, track);
            track.Width = (int)((long)track.Width * Value / Maximum);
            using (var fill = new SolidBrush(progressColor)) e.Graphics.FillRectangle(fill, track);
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
        ForgetDownload();
#endif
        state.Text = "更新设置已变更，请关闭后重新检查。";
    }
#if CHEZHI_DESKTOP_HANDOFF
#if CHEZHI_LICENSED
    private readonly Button install = DialogUI.ActionButton("退出并安装");
#else
    private readonly Button install = new Button();
#endif
    private readonly Func<UpdateOffer, Task<bool>> onInstall;
    private bool preparingInstall;
    internal Func<string> InstallFailure { get; set; }
    internal Func<UpdateActivity> FailureKind { get; set; }
    internal Action<UpdateOffer> SaveDownload { get; set; }
    private UpdateOffer downloadHint;

    internal void ShowStopping(int seconds)
    {
        if (preparingInstall && !IsDisposed)
            state.Text = "更新已核验，正在停止认证。正常退出后将自动安装，交接剩余约 " + seconds + " 秒。";
    }

    internal void RestoreDownload(UpdateOffer hint)
    {
        if (checkOnly || onInstall == null || hint == null) return;
        downloadHint = hint;
        notes.Text = "上次下载版本 " + hint.version + "。需联网确认发布状态，安装前会重新校验文件。";
    }

    private void ForgetDownload()
    {
        downloadHint = null;
        if (SaveDownload != null) SaveDownload(null);
    }
#endif
    private static readonly Regex ReleaseNoteLinks = new Regex(
        @"(?ix)(?:(?:[a-z][a-z0-9+.-]*://|www\.|mailto:)[^\s<>\u3000-\u9fff]+|\b(?:[a-z0-9-]+\.)+[a-z]{2,}(?:\:[0-9]+)?(?:/[^\s<>\u3000-\u9fff]*)?)",
        RegexOptions.CultureInvariant);
#if CHEZHI_PUBLIC_FIRST_INSTALL
    private const int CheckTimeoutSeconds = 15;
#else
    private const int CheckTimeoutSeconds = 30;
#endif

    internal event Action<UpdateActivity,string> Activity;
    private void Report(UpdateActivity activity, string version=null)
    {
        if(Activity!=null) Activity(activity,version);
    }

    internal UpdatePanel(UpdateOffer initial, Action<UpdateOffer> onOffer = null
#if CHEZHI_DESKTOP_HANDOFF
        , Func<UpdateOffer, Task<bool>> onInstall = null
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
        var versionLabel=new Label { Text = "当前版本 " + UpdateBuildInfo.Version, Dock = DockStyle.Fill, AutoEllipsis = true };
        layout.Controls.Add(versionLabel, 0, 0);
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
        layout.BackColor=notes.BackColor=DesktopTheme.CardBgColor;
        layout.RowStyles[0].SizeType=layout.RowStyles[1].SizeType=SizeType.AutoSize;
        versionLabel.AutoSize=true;
        state.AutoSize=true;
        state.UseMnemonic=false;
        state.Margin=new Padding(3,4,3,8);
        layout.ClientSizeChanged+=delegate {
            state.MaximumSize=new Size(Math.Max(1,layout.ClientSize.Width-state.Margin.Horizontal),0);
        };
        notes.ForeColor=DesktopTheme.Ink;
        layout.Padding=Padding.Empty;
        layout.RowStyles[3].Height=0;
        notes.BorderStyle=BorderStyle.None;
        notes.TabStop=false;
        DialogUI.Frame(this,"软件更新",580,390,layout,check,download,cancel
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

    private void SetOffer(UpdateOffer offer)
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
#if CHEZHI_DESKTOP_HANDOFF
            // Keep the verified download while checking. A successful query
            // supersedes it unless the exact signed offer is still current.
            var retained = install.Enabled ? selectedOffer : downloadHint;
            install.Enabled = false;
            bool received = false;
#endif
            download.Enabled = false;
            check.Enabled = false;
            check.Visible = false;
            cancel.Enabled = true;
            cancel.Text = "取消检查";
            state.Text = "正在检查…";
            try {
                if (priorOperation != null) {
                    if (!priorOperation.IsCompleted && waitedForPriorOperation) throw new HelperBusyException();
                    waitedForPriorOperation = true;
                    await UpdateHelper.AwaitCancellation(priorOperation, tokenSource.Token);
                }
                UpdateCheckResult result = null;
                var offer = await UpdateHelper.QueryCore(null, null, tokenSource.Token, value => result = value);
                tokenSource.Token.ThrowIfCancellationRequested();
                if (elapsed.Elapsed >= budget) throw new OperationCanceledException();
                if (IsDisposed) return;
                if (!canUpdate()) { RevokeConsent(); return; }
#if CHEZHI_DESKTOP_HANDOFF
                received = true;
                check.Text = "检查更新";
                if (retained != null && offer != null && !String.IsNullOrEmpty(retained.offer_sha256) &&
                    retained.version == offer.version &&
                    String.Equals(retained.offer_sha256, offer.offer_sha256, StringComparison.Ordinal))
                {
                    bool restored = downloadHint != null;
                    downloadHint = null;
                    SetOffer(offer);
                    download.Enabled = download.Visible = false;
                    install.Visible = install.Enabled = true;
                    state.Text = "已有版本 " + offer.version + " 的下载记录，安装前将复核文件。";
                    if (restored) notes.Text += "\r\n\r\n如文件已被清理，可在校验失败后重新下载。";
                }
                else
                {
                    if (retained != null) ForgetDownload();
                    SetOffer(offer);
                }
#else
                SetOffer(offer);
#endif
                if (offer == null) {
                    state.Text = result.result == "no-release" ? "检查完成：当前没有已发布版本。" :
                        result.result == "no-applicable-update" ? "检查完成：当前没有适用的更新。" : "检查完成：当前已是最新版。";
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    notes.Text = Description(UpdateBuildInfo.Version, result.notes, "版本 " + UpdateBuildInfo.Version + " 的更新内容");
#endif
                }
                Report(UpdateActivity.Checked,offer==null ? null : offer.version);
                if (onOffer != null) onOffer(offer);
            } catch (HelperBusyException) {
                if (!IsDisposed) state.Text = "上一次更新操作仍在结束，请稍后重试。";
            } catch (OperationCanceledException) {
                if (!IsDisposed) {
                    if (Visible && canUpdate()) Report(UpdateActivity.Timeout);
                    state.Text = "检查超时，请重试。";
                }
            } catch {
                if (!IsDisposed) { Report(UpdateActivity.CheckFailed); state.Text = "暂时无法检查更新，请重试。"; }
            } finally {
                operation = null;
                if (!IsDisposed) {
                    check.Visible = true;
                    if (!canUpdate()) RevokeConsent();
                    else
                    {
                        check.Enabled = true;
#if CHEZHI_DESKTOP_HANDOFF
                        if (!received && retained != null)
                        {
                            install.Enabled = downloadHint == null;
                            if (downloadHint != null) check.Text = "联网复核";
                            state.Text += " 已保留下载记录，安装前仍需联网复核。";
                        }
                        else if (!received)
#endif
                            download.Enabled = !checkOnly && selectedOffer != null && download.Visible;
                    }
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
                Report(UpdateActivity.Changed);
#if CHEZHI_DESKTOP_HANDOFF
                ForgetDownload();
#endif
                SetOffer(null);
                state.Text = "更新发布已变更，请重新检查。";
                return;
            }
            var verified = dialog.Verified;
            if (verified == null) {
                Report(dialog.Cancelled ? UpdateActivity.Cancelled : UpdateActivity.TransferFailed,approved.version);
                if (dialog.Cancelled) state.Text = "下载已取消。可再次下载并继续传输。";
                return;
            }
            Report(UpdateActivity.Downloaded,verified.version);
            SetOffer(verified);
            if (onOffer != null) onOffer(verified);
            state.Text = "已下载并核验版本 " + verified.version;
            download.Visible = download.Enabled = false;
#if CHEZHI_DESKTOP_HANDOFF
            if (canInstall && SaveDownload != null) SaveDownload(verified);
            install.Visible = install.Enabled = canInstall;
            if (choice == DialogResult.OK) await ConfirmInstall();
#else
            await Task.FromResult(false);
#endif
        }
    }

    private sealed class DownloadDialog : Form
    {
        private readonly UpdateOffer approved;
        private readonly bool canInstall;
        private readonly Label networkState = new Label { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Label transferDetail = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        private readonly ProgressBar transferBar = new TransferMeter { Dock = DockStyle.Fill, Maximum = 1000, AccessibleName = "下载进度" };
        private readonly Button primary;
        private readonly Button close;
        private CancellationTokenSource transfer;

        internal UpdateOffer Verified { get; private set; }
        internal bool Cancelled { get; private set; }
        internal bool OfferChanged { get; private set; }

        internal DownloadDialog(UpdateOffer offer, bool canInstall)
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
            layout.BackColor=DesktopTheme.CardBgColor;
            DialogUI.Frame(this, heading, 448, 235, layout, primary, close);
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
            return DialogUI.ActionButton(caption, primary);
#else
            return new Button { Text = caption, AutoSize = true };
#endif
        }

        private void Render(UpdateTransfer value)
        {
            long total = value != null && value.total > 0 ? value.total : approved.bytes;
            long received = value == null ? 0 : Math.Max(0, Math.Min(total, value.downloaded));
            transferBar.Value = UpdateProtocol.ProgressValue(received, total, transferBar.Maximum);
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
                var progress = new Progress<UpdateTransfer>(value => {
                    if (value == null || transfer != tokenSource || IsDisposed || tokenSource.IsCancellationRequested) return;
                    Render(value);
                    networkState.Text = value.phase == "reconnecting" ? String.Format("连接中断 · {0} 秒后重连", value.retry_seconds) :
                        value.phase == "verifying" ? "下载完成 · 正在校验签名" : "已连接 · 正在下载";
                });
                try {
                    var result = await UpdateHelper.QueryCore(approved, progress, tokenSource.Token, null);
                    tokenSource.Token.ThrowIfCancellationRequested();
                    if (IsDisposed) return;
                    Verified = result;
                    Render(new UpdateTransfer { downloaded = result.bytes, total = result.bytes });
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
        if (UpdatePrompt.Show(this, "将先联网核验 " + offer.version + "。通过后自动停止认证，电脑和热点设备会断网。澈知将自动退出、安装并重启。是否继续？",
            "确认安装更新", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        if (!canUpdate()) { RevokeConsent(); return; }
        preparingInstall = true;
        cancel.Enabled = check.Enabled = download.Enabled = install.Enabled = false;
        state.Text = "正在联网复核更新，通过后将自动停止认证并安装，请稍候…";
        try {
            if (await onInstall(offer) && !IsDisposed) {
                preparingInstall = false;
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            var reason = FailureKind == null ? UpdateActivity.Busy : FailureKind();
            Report(reason,offer.version);
            if (!IsDisposed && (reason == UpdateActivity.InvalidPackage || reason == UpdateActivity.Changed))
            {
                ForgetDownload();
                SetOffer(reason == UpdateActivity.Changed ? null : offer);
            }
            if (!IsDisposed) state.Text = (InstallFailure == null ? null : InstallFailure()) ??
                "暂时无法交接安装，已保留下载。请检查网络或稍后重试。";
        }
        catch (DesktopUpdateSpaceException) {
            Report(UpdateActivity.Space,offer.version);
            if (!IsDisposed) state.Text = "可用磁盘空间不足，无法保留回滚所需空间。请释放空间后重试。";
        }
        catch (DesktopUpdatePermissionsException) {
            Report(UpdateActivity.Permissions,offer.version);
            if (!IsDisposed) state.Text = "安装位置的权限不安全。请联系支持核对目录权限。";
        }
        finally {
            preparingInstall = false;
            if (!IsDisposed)
            {
                cancel.Enabled = true;
                if (!canUpdate()) RevokeConsent();
                else {
                    check.Enabled = true;
                    install.Enabled = selectedOffer != null && install.Visible;
                    download.Enabled = selectedOffer != null && download.Visible;
                }
            }
        }
    }
#endif
}
