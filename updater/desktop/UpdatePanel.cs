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
    }

    public sealed class Transfer
    {
        public long downloaded { get; set; }
        public long remaining { get; set; }
        public long bytes_per_second { get; set; }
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
    private Offer selectedOffer;
    private readonly Action<Offer> onOffer;
    private readonly Func<bool> canUpdate;
    private readonly bool checkOnly;
    private readonly Task priorOperation;
    private bool waitedForPriorOperation;
    private static int helperInUse;

    internal void RevokeConsent()
    {
        if (checkOnly) return;
        if (operation != null) operation.Cancel();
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
#if CHEZHI_PUBLIC_FIRST_INSTALL
    private const int CheckTimeoutSeconds = 15;
#else
    private const int CheckTimeoutSeconds = 30;
#endif

    private sealed class OfferChangedException : IOException { }
    private sealed class HelperBusyException : IOException { }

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
        check.Click += async delegate { await Perform(false); };
#if CHEZHI_PUBLIC_FIRST_INSTALL
        download.Text = checkOnly ? "选择下载地址" : "更新";
        cancel.Text = "暂不更新";
        download.Click += async delegate {
            var offer = selectedOffer;
            if (operation != null || offer == null || !this.canUpdate()) return;
            if (checkOnly) {
                // Never use a URL from release notes or execute a downloaded file.
                notes.Text = ManualInstructions() + "\r\n\r\n" + Description(offer.version, offer.notes, "更新内容");
                notes.Focus();
                notes.Select(notes.Text.IndexOf(UpdateBuildInfo.ManualDownloadUrl, StringComparison.Ordinal), UpdateBuildInfo.ManualDownloadUrl.Length);
                notes.ScrollToCaret();
                return;
            }
            if (UpdatePrompt.Show(this, "下载并验证版本 " + offer.version + "？安装前还会再次确认。",
                "确认更新", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2, "更新") == DialogResult.Yes && selectedOffer == offer && !IsDisposed)
                await Perform(true);
        };
        cancel.Click += delegate { if (!preparingInstall && (operation == null || selectedOffer == null)) Close(); };
#else
        download.Click += async delegate { await Perform(true); };
#endif
        cancel.Click += delegate { if (operation != null) operation.Cancel(); };
        FormClosing += delegate { if (operation != null) operation.Cancel(); };
        SetOffer(initial);
        Shown += async delegate { if (initial == null) await Perform(false); };
    }

#if CHEZHI_PUBLIC_FIRST_INSTALL
    private static string ManualInstructions()
    {
        return "当前运行方式不支持原地更新。请从正式渠道下载安装包，核对发行签名和摘要后再安装。\r\n" +
            UpdateBuildInfo.ManualDownloadUrl;
    }

    private static string Description(string version, string notes, string heading)
    {
        string value = (notes ?? "").Trim();
        if (value.Length == 0 || value == "CheZhi Campus Public " + version) return "暂无更新说明。";
        return heading + "\r\n" + value;
    }
#endif

    private void SetOffer(Offer offer)
    {
        selectedOffer = offer;
        download.Enabled = !checkOnly && offer != null;
        cancel.Enabled = false;
#if CHEZHI_DESKTOP_HANDOFF
        install.Enabled = false;
#endif
        if (offer == null) {
            state.Text = "暂无可用更新";
            notes.Clear();
        } else {
#if !CHEZHI_PUBLIC_FIRST_INSTALL
            state.Text = (offer.required ? "必须更新 " : offer.policy == "recommended" ? "推荐更新 " : "发现版本 ") + offer.version;
            notes.Text = checkOnly ? "本次仅检查。请从正式发布渠道取得并验证安装包。\r\n" + offer.notes : offer.notes;
#else
            state.Text = "最新版本 " + offer.version + (offer.required ? "（必须更新）" : offer.policy == "recommended" ? "（推荐更新）" : "");
            notes.Text = Description(offer.version, offer.notes, "更新内容") + (checkOnly ? "\r\n\r\n" + ManualInstructions() : "");
            download.Enabled = true;
            cancel.Enabled = true;
#endif
        }
    }

    private async Task Perform(bool stage)
    {
        if (stage && checkOnly) return;
        if (!canUpdate()) { RevokeConsent(); return; }
        var approved = stage ? selectedOffer : null;
        if (operation != null || (stage && approved == null)) return;
        using (var tokenSource = new CancellationTokenSource()) {
            var checkBudget = TimeSpan.FromSeconds(CheckTimeoutSeconds);
            var elapsed = stage ? null : Stopwatch.StartNew();
            if (!stage) tokenSource.CancelAfter(checkBudget);
            operation = tokenSource;
#if CHEZHI_PUBLIC_FIRST_INSTALL
            if (!stage) SetOffer(null);
            cancel.Text = stage ? "取消下载" : "暂不更新";
#endif
            check.Enabled = download.Enabled = false;
#if CHEZHI_PUBLIC_FIRST_INSTALL
            cancel.Enabled = true;
#else
            cancel.Enabled = stage;
#endif
#if CHEZHI_DESKTOP_HANDOFF
            install.Enabled = false;
#endif
            state.Text = stage ? "正在下载并核验…" : "正在检查…";
            var progress = new Progress<Transfer>(value => {
                if (stage && operation == tokenSource && !IsDisposed && !tokenSource.IsCancellationRequested)
                    state.Text = String.Format("已下载 {0:N1} MB，剩余 {1:N1} MB · {2:N0} KB/s",
                        value.downloaded / 1048576.0, Math.Max(value.remaining, 0) / 1048576.0, value.bytes_per_second / 1024.0);
            });
            try {
                if (priorOperation != null) {
                    if (!priorOperation.IsCompleted && waitedForPriorOperation) throw new HelperBusyException();
                    waitedForPriorOperation = true;
                    await AwaitCancellation(priorOperation, tokenSource.Token);
                }
                CheckResult result = null;
                var offer = await QueryCore(approved, progress, tokenSource.Token, value => result = value);
                tokenSource.Token.ThrowIfCancellationRequested();
                if (!stage && elapsed.Elapsed >= checkBudget) throw new OperationCanceledException();
                if (IsDisposed) return;
                if (!canUpdate()) { RevokeConsent(); return; }
                SetOffer(offer);
                if (!stage && offer == null) {
                    state.Text = result.result == "no-release" ? "检查完成：当前没有已发布版本。" :
                        result.result == "no-applicable-update" ? "检查完成：当前没有适用的更新。" : "检查完成：当前已是最新版。";
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    notes.Text = Description(UpdateBuildInfo.Version, result.notes, "版本 " + UpdateBuildInfo.Version + " 的更新内容");
#endif
                }
                if (onOffer != null) onOffer(offer);
                if (stage && offer != null) {
                    state.Text = "已下载并核验版本 " + offer.version;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    download.Enabled = false;
#endif
#if CHEZHI_DESKTOP_HANDOFF
                    install.Enabled = onInstall != null;
#endif
                }
            } catch (HelperBusyException) {
                if (!IsDisposed) {
                    state.Text = "上一次更新操作仍在结束，请稍后重试。";
                    download.Enabled = stage;
                }
            } catch (OfferChangedException) {
                if (!IsDisposed) {
                    SetOffer(null);
                    state.Text = "更新发布已变更，请重新检查";
                }
            } catch (OperationCanceledException) {
                if (!IsDisposed) {
                    state.Text = stage ? "已取消，可再次选择下载继续" : "检查超时，请重试。";
                    download.Enabled = stage;
                }
            } catch {
                if (!IsDisposed) {
                    state.Text = stage ? "下载或验证失败，可重试" : "暂时无法检查更新，请重试。";
                    download.Enabled = stage;
                }
            } finally {
                operation = null;
                if (!IsDisposed) {
                    if (!canUpdate()) RevokeConsent();
                    else check.Enabled = true;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    cancel.Text = "暂不更新";
                    cancel.Enabled = true;
#else
                    cancel.Enabled = false;
#endif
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
                var info = new ProcessStartInfo(path, approved == null ? "check" : "stage " + digest) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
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
                    try {
                        var output = process.StandardOutput.ReadToEndAsync();
                        process.BeginErrorReadLine();
                        while (!process.WaitForExit(100)) {
                            if (cancellation.IsCancellationRequested && !terminationRequested) {
                                terminationRequested = true;
                                TerminateHelper(process);
                            }
                        }
                        exitConfirmed = true;
                        cancellation.ThrowIfCancellationRequested();
                        if (process.ExitCode != 0) throw new IOException("Update operation failed");
                        AwaitCancellation(output, cancellation).GetAwaiter().GetResult();
                        string result = output.GetAwaiter().GetResult().Trim();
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
                            if (!terminationRequested) TerminateHelper(process);
                            // A failed termination is not evidence that the child exited.
                            while (!process.WaitForExit(100)) { }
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
