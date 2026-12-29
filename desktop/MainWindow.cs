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
    internal sealed partial class MainWindow : Form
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
                if (counters.RollDay(DateTime.Today))
                {
                    daily.Text = "今日下载  0 B    上传 0 B";
                    totals.Text = "今日下载  0 B   上传 0 B";
                }
                // Expiry must not wait behind a slow WMI/SCM observation.
                ExpireNetworkEvidence(evidenceClock.ElapsedMilliseconds);
#if CHEZHI_LICENSED
                if (!isSelfTest) await RecheckLicenseEvidenceAsync();
                if (IsDisposed || Disposing || resourcesDisposed) return;
                if (ForegroundMetrics && refreshLicensePage != null) refreshLicensePage();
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
                VisibleChanged += delegate {
                    SyncSampling();
#if CHEZHI_LICENSED
                    if (ForegroundMetrics && !resourcesDisposed && refreshLicensePage != null) refreshLicensePage();
#endif
                };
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
    }
}
