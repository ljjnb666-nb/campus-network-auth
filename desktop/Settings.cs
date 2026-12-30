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
        private static string SourceRevision
        {
            get
            {
                var metadata = Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute),false).Cast<AssemblyMetadataAttribute>().FirstOrDefault(item => item.Key=="SourceCommit");
                return metadata!=null && metadata.Value!=null && metadata.Value.Length==40 ?
                    metadata.Value.Substring(0,10) : "未标记";
            }
        }
        private static string BuildLabel
        {
            get
            {
#if CHEZHI_UPDATE_PREVIEW
                string version = UpdateBuildInfo.Version;
#elif CHEZHI_LOCAL_PORTABLE_V1
                string version = LocalPortableVersion.Display;
#else
                string version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
#endif
#if (CHEZHI_LICENSE_UI_TEST || CHEZHI_LICENSED_TEST) && !CHEZHI_LOCAL_PORTABLE_V1
                return version + " · 测试版";
#elif CHEZHI_LICENSED
                return version + " · 授权候选版";
#else
                return version + " · 源码构建";
#endif
            }
        }

        private DesktopPreferences preferences = DesktopPreferences.Defaults;

        private void ReadPreferences()
        {
            if (isSelfTest) return;
            try { preferences = PreferenceStore.Load(); }
            catch (Exception) { ArchiveCoreEvent("preferences_read_failed"); }
            try
            {
                long down, up;
                if (DesktopPreferences.TryReadDaily(PreferenceStore.LoadDaily(),
                    counters.Day, out down, out up))
                {
                    counters.DownToday = down;
                    counters.UpToday = up;
                }
            }
            catch (Exception) { ArchiveCoreEvent("traffic_read_failed"); }
        }

        private void ApplyPreferences(DesktopPreferences saved)
        {
            preferences = saved;
            RefreshTheme();
            if (!saved.Reconnect && (state.Auth == ConnectionStates.AuthState.RetryScheduled ||
                (operations.Checking && recovery.Checking))) BeginStop();
            ResetLinkMetrics();
        }

        private static void CheckSettingsLayout(Form dialog, FlowLayoutPanel body, Button apply)
        {
            dialog.Show();
            int cases=0;
            foreach (float scale in new float[] { 1F, 1.5F, 2F })
            {
                Font original=dialog.Font;
                using (var font=new Font(original.FontFamily, original.Size*scale, original.Style))
                {
                    dialog.Font=font;
                    foreach (var size in new[] { new Size(535,480), new Size(360,300), new Size(720,620) })
                    {
                        dialog.ClientSize=size;
                        Application.DoEvents();
                        Rectangle before=apply.Parent.RectangleToScreen(apply.Bounds);
                        foreach (int position in new[] { 0, body.VerticalScroll.Maximum })
                        {
                            body.AutoScrollPosition=new Point(0,position);
                            Application.DoEvents();
                            var bounds=apply.Parent.RectangleToScreen(apply.Bounds);
                            if (!apply.Visible || !apply.Enabled || bounds!=before ||
                                !dialog.RectangleToScreen(dialog.ClientRectangle).Contains(bounds) ||
                                !apply.Parent.RectangleToScreen(apply.Parent.ClientRectangle).Contains(bounds) ||
                                bounds.Top<body.RectangleToScreen(body.ClientRectangle).Bottom ||
                                (position>0 && body.Controls[body.Controls.Count-2].Bottom>body.ClientSize.Height) ||
                                bounds.Height<apply.GetPreferredSize(Size.Empty).Height || body.Height<=0)
                            {
                                Console.WriteLine("SETTINGS_LAYOUT_FAIL case={0} scale={1} scroll={2} client={3} body={4} last={5} before={6} save={7} preferred={8} footer={9}",
                                    cases,scale,position,dialog.ClientSize,body.ClientRectangle,body.Controls[body.Controls.Count-2].Bounds,
                                    before,bounds,apply.GetPreferredSize(Size.Empty),apply.Parent.ClientRectangle);
                                throw new InvalidOperationException("Settings save control clipped or scrolled.");
                            }
                            cases++;
                        }
                    }
                    dialog.Font=original;
                }
            }
            dialog.Hide();
            Console.WriteLine("SETTINGS_SAVE_VISIBLE_PASS cases="+cases);
        }

        private Func<bool> leavePreferences;
        private bool MayLeavePreferences()
        {
            return leavePreferences==null || leavePreferences();
        }

        internal void ShowPreferences() { ShowPreferencesPage(isSelfTest); }

        private void ShowPreferencesPage(bool checkLayout)
        {
            if(!MayLeavePreferences()) return;
            bool startup=false;
            try { if (!isSelfTest) startup=PreferenceStore.LoginEnabled(Application.ExecutablePath); } catch (Exception) { }
            bool? updateSelection = null;
            bool updatesConfigured = false;
#if CHEZHI_PUBLIC_FIRST_INSTALL
            bool initialUpdates=!isSelfTest && PublicUpdatesEnabled;
            int settingsUpdateGeneration=updateChecks.ConsentRevision;
            updateSelection=initialUpdates;
            updatesConfigured=UpdateBuildInfo.PublicUpdatesConfigured;
#endif
#if CHEZHI_LICENSED
            string summary=isSelfTest ? null : licenseGate.DisplaySummary;
#else
            string summary=null;
#endif
            if (isSelfTest)
                summary="在线核验已通过。卡密实际有效期：永久有效。\r\n离线授权至 2026-12-19 12:18（剩余约 163 小时 36 分钟）";
            var view = new PreferencesPage(preferences, startup, updateSelection, updatesConfigured, summary,
                startupNote ?? (loadedCredential ? "已保存账号，启动时将核验授权及网络环境。" : "尚未保存账号。"),
                delegate { Navigate(Workspace.Account); });
            if (checkLayout) { using(view.Window) CheckSettingsLayout(view.Window,view.Body,view.Apply); return; }
            Action endPreview = delegate { previewTheme=null; RefreshTheme(); };
            view.Theme.SelectedIndexChanged += delegate {
                if (view.Theme.SelectedIndex < 0 || view.Window.Disposing) return;
                previewTheme=(ThemeMode)view.Theme.SelectedIndex;
                RefreshTheme();
            };
            Func<bool> saveDraft=delegate {
                if(resourcesDisposed || isSelfTest) return false;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                if (view.Updates.Checked!=initialUpdates &&
                    settingsUpdateGeneration!=updateChecks.ConsentRevision)
                {
                    initialUpdates=PublicUpdatesEnabled;
                    view.Updates.Checked=initialUpdates;
                    settingsUpdateGeneration=updateChecks.ConsentRevision;
                    DialogUI.Show(this,"更新检查设置已在其他入口更改。已显示最新值，请核对后再保存。",
                        "设置",MessageBoxButtons.OK,MessageBoxIcon.Information);
                    return false;
                }
#endif
                try
                {
                    var requested = view.Selection();
                    bool? consent = null, previousConsent = null;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    bool updatesChanged=updatesConfigured && view.Updates.Checked!=initialUpdates;
                    if (updatesChanged) { consent=view.Updates.Checked; previousConsent=initialUpdates; }
#endif
                    bool saved = PreferenceStore.SaveSettings(requested, preferences, Application.ExecutablePath,
                        startup, view.Login.Checked, consent, previousConsent);
                    if (!saved)
                    {
                        startup = view.Login.Checked = PreferenceStore.LoginEnabled(Application.ExecutablePath);
                        DialogUI.Show(this,"登录启动项已变化或由其他命令使用。请核对后再保存。",
                            "设置",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                        return false;
                    }
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    if (updatesChanged) UpdateConsentSaved();
#endif
                    startup=view.Login.Checked;
                    previewTheme=null;
                    ApplyPreferences(requested);
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    initialUpdates=view.Updates.Checked=PublicUpdatesEnabled;
                    settingsUpdateGeneration=updateChecks.ConsentRevision;
                    if (updatesChanged && initialUpdates) CheckStartupUpdate();
#endif
                    return true;
                }
                catch (Exception error)
                {
                    endPreview();
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    if (error is PreferenceStore.RollbackException) UpdateConsentSaved();
#endif
                    bool reloaded = false;
                    try
                    {
                        ApplyPreferences(PreferenceStore.Load());
                        view.Reload(preferences);
                        endPreview();
                        startup = view.Login.Checked = PreferenceStore.LoginEnabled(Application.ExecutablePath);
#if CHEZHI_PUBLIC_FIRST_INSTALL
                        initialUpdates = view.Updates.Checked = UpdateBuildInfo.PublicUpdatesConfigured && PreferenceStore.AutomaticUpdates();
                        settingsUpdateGeneration = updateChecks.ConsentRevision;
#endif
                        reloaded = true;
                    }
                    catch (Exception) { ArchiveCoreEvent("preferences_reload_failed"); }
                    DialogUI.Show(this, error is PreferenceStore.RollbackException ?
                        "保存失败，未能确认全部恢复。请重新打开设置，核对登录启动、自动更新和其他选项。" :
                        reloaded ? "部分设置未能保存，已重新读取当前值，请核对。" :
                        "部分设置未能保存或读取，请重新打开设置核对。","设置",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                    return false;
                }
            };
            view.Cancel.Click+=delegate { endPreview(); leavePreferences=null; Navigate(Workspace.Home); };
            view.Apply.Click+=delegate {
                if(saveDraft()) view.Apply.Text="已保存";
            };
            Func<bool> confirmDraft=delegate {
                bool? currentUpdates=updateSelection;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                currentUpdates=initialUpdates;
#endif
                if(!isSelfTest && view.Changed(preferences,startup,currentUpdates))
                {
                    var answer=MessageBox.Show(this,"设置尚未保存。选择“是”保存并离开，“否”放弃修改，或取消并继续编辑。",
                        "未保存的设置",MessageBoxButtons.YesNoCancel,MessageBoxIcon.Question,MessageBoxDefaultButton.Button3);
                    if(answer==DialogResult.Cancel || (answer==DialogResult.Yes && !saveDraft())) return false;
                    if(answer==DialogResult.No)
                    {
                        view.Reload(preferences);
                        view.Login.Checked=startup;
                        if (view.Updates!=null && currentUpdates.HasValue) view.Updates.Checked=currentUpdates.Value;
                    }

                }
                endPreview();
                return true;
            };
            leavePreferences=confirmDraft;
            view.Window.Disposed+=delegate { if(leavePreferences==confirmDraft) leavePreferences=null; };
            ShowDetail(view.Window,5);
        }

        private static string MonitorSummary()
        {
            try
            {
                using (var key=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\CheZhiTech\HotspotDnsMonitor"))
                {
                    if (key==null) return "未检测到热点 DNS 监控配置";
                    var outcome=key.GetValue("LastOutcome") as string;
                    string text;
                    switch (outcome)
                    {
                        case "healthy": text="已匹配，解析正常"; break;
                        case "recovered": text="已恢复"; break;
                        case "hotspot-not-enrolled": text="热点或上游与登记不符"; break;
                        case "hotspot-inactive-or-unsupported": text="未开启或不支持"; break;
                        case "upstream-unavailable": text="上游解析异常"; break;
                        case "automatic-repair-already-attempted": case "automatic-repair-cooldown": text="已尝试恢复，等待复查"; break;
                        case null: return "检测到监控配置，尚无新版检查记录";
                        default: text="未确认恢复，请检查热点"; break;
                    }
                    DateTimeOffset time,repair;
                    string stamp=DateTimeOffset.TryParse(key.GetValue("LastCheckUtc") as string,out time) ?
                        time.LocalDateTime.ToString("MM-dd HH:mm") : "时间未知";
                    return "热点 DNS 上次检查 "+stamp+" · "+text+
                        (DateTimeOffset.TryParse(key.GetValue("LastAttemptUtc") as string,out repair) ?
                        "\r\n上次尝试恢复 "+repair.LocalDateTime.ToString("MM-dd HH:mm") : "");
                }
            }
            catch (Exception) { return "无法读取热点监控状态"; }
        }
        private Task<NetworkReport> diagnosticWork;
        private string lastDiagnostic;
        private static NetworkReport CheckNetworkNow()
        {
            var report=new NetworkReport { Adapter="未读到默认 IPv4 路由" };
            var link=ReadDefaultLink(null,true,false);
            if(link!=null)
            {
                var type=link.Adapter.NetworkInterfaceType;
                report.HasRoute=true;
                report.Virtual=type==NetworkInterfaceType.Tunnel || (int)type==53;
                report.Adapter="默认 IPv4 路由 · "+(report.Virtual ? "虚拟接口 " : "接口 ")+link.Index+
                    " · 网关延迟 "+Latency(link.LatencyMs);
            }
            try
            {
                var query=System.Net.Dns.GetHostAddressesAsync("www.apple.com.cn");
                if(query.Wait(3000))
                {
                    report.Resolved=query.Result.Length>0;
                    report.Dns=report.Resolved ? "测试域名解析成功" : "未返回地址";
                }
                else { ObserveDnsAsync(query); report.Dns="响应超时"; }
            }
            catch(Exception) { report.Dns="解析失败"; }
            report.Hotspot=ReadHotspot();
            report.Monitor=MonitorSummary();
            return report;
        }
        private static async void ObserveDnsAsync(Task query)
        {
            try { await query.ConfigureAwait(false); } catch (Exception) { }
        }
        private string RecentUpdateFailure()
        {
#if CHEZHI_UPDATE_PREVIEW
            return updateFailureSummary ?? "本次启动尚无更新失败记录。";
#else
            return "当前版本未启用更新组件。";
#endif
        }

        private string ServiceSummary()
        {
            switch (operations.Service)
            {
                case OperationCoordinator.ServicePhase.Inspecting: return "正在检查天翼服务环境。";
                case OperationCoordinator.ServicePhase.Executing: return "正在执行服务操作或保存结果，请稍候。";
                case OperationCoordinator.ServicePhase.Pending: return serviceProcess.PendingMessage;
                default: return journalSummary;
            }
        }

        private void ShowNetworkPanel()
        {
            if(!MayLeavePreferences()) return;
            FlowLayoutPanel body;
            var dialog=PageControls.DetailPanel("网络诊断与流量",out body);
            var test=PageControls.PanelButton("重新检测");
            var overview=new PageGroup(body,"",true);
            var statusLine=overview.Add("校园网连接",state.PillText,test);
            var traffic=new PageGroup(body,"流量统计",false,true);
            counters.RollDay(DateTime.Today);
            var session=traffic.Add("本次连接","—");
            var today=traffic.Add("今日设备估算","—");
            var sampled=traffic.Add("统计来源",trafficSource);
            traffic.Add("统计说明","按默认网卡估算，含其他应用流量。休眠或切换网卡时可能少计，不代表运营商计费。");
            Action updateTraffic=delegate {
                if(dialog.IsDisposed) return;
                session.Text=(counters.InSession ? "" : "上次记录 · ")+"下载 "+Bytes(counters.DownSession)+"   上传 "+Bytes(counters.UpSession);
                today.Text="下载 "+Bytes(counters.DownToday)+"   上传 "+Bytes(counters.UpToday);
                sampled.Text=trafficSource;
            };
            updateTraffic();
            var timeline = new PageGroup(body,"连接与中断记录");
            var stages = timeline.Add("最近一次连接的累计耗时","");
            var duration = timeline.Add("各阶段耗时（含复核）","");
            var incidents = timeline.Add("最近中断（本次启动，最多 5 条）","");
            var guidance = timeline.Add("上次中断建议","");
            var linkStatus = timeline.Add("网络接口","");
            var retries = timeline.Add("恢复情况","");
            var reviewService = PageControls.PageButton("核对操作", async delegate {
                if (!isSelfTest) await RecoverInterruptedJournalAsync();
                if (!dialog.IsDisposed && refreshTraffic != null) refreshTraffic();
            });
            var service = timeline.Add("服务事务","",reviewService);
            var updateIssue = timeline.Add("最近更新异常","");
            Action refreshSession = delegate {
                if(dialog.IsDisposed) return;
                stages.Text=diagnostics.Timeline;
                duration.Text=diagnostics.Durations;
                service.Text=ServiceSummary();
                reviewService.Enabled = activeTask == null && (operations.CanReviewPending || CurrentPermissions().CanRecover);
                updateIssue.Text=RecentUpdateFailure();
                incidents.Text=diagnostics.IncidentHistory;
                guidance.Text=diagnostics.Advice ?? "暂无需要处理的中断。";
                linkStatus.Text=networkChanges.LinkDown ? "Windows 报告网络不可用，请检查网线或 Wi-Fi。" :
                    "未收到网络不可用通知，实际连通性以检测结果为准。";
                retries.Text="本轮已安排重试 " + recovery.Attempts + "/" + ConnectionRecovery.Limit +
                    "  ·  本次启动自动重试后恢复联网 " + diagnostics.Recoveries + " 次" +
                    (diagnostics.LastRecovery == null ? "" : "  ·  最近自动恢复 " + diagnostics.LastRecovery) +
                    (String.IsNullOrEmpty(lastRecovery) ? "" : "  ·  " + lastRecovery);
            };
            refreshSession();
            var combined=refreshTraffic=updateTraffic+refreshSession;
            dialog.Disposed+=delegate { if(refreshTraffic==combined) refreshTraffic=null; };
            var checks=new PageGroup(body,"检测结果");
            var adapter=checks.Add("网卡与网关","等待检测");
            var dns=checks.Add("电脑 DNS","等待检测");
            var sharing=checks.Add("移动热点","等待检测");
            checks.Add("诊断报告","导出前可预览脱敏内容。",PageControls.PageButton("预览报告",delegate { ExportDiagnostics(); }));
            var advice=overview.Add("检测建议","等待检测");
            checks.Add("检测范围","仅检测本机与测试域名，不代表手机或平板已联网。共享来源需在 Windows 中确认。");
            var lifetime=new System.Threading.CancellationTokenSource();
            dialog.Disposed+=delegate { lifetime.Cancel(); lifetime.Dispose(); };
            test.Click+=async delegate {
                if(diagnosticWork!=null && !diagnosticWork.IsCompleted)
                { advice.Text="上次系统查询仍在结束，请稍后重试。"; return; }
                updateTraffic(); refreshSession();
                test.Enabled=false;
                int epoch=networkEvidence.Epoch;
                adapter.Text=dns.Text=sharing.Text="正在检测…";
                advice.Text="正在核对当前网络…";
                try
                {
                    var work=diagnosticWork=Task.Run(() => {
                        try { return CheckNetworkNow(); } catch(Exception) { return null; }
                    });
                    var ready=await Task.WhenAny(work,Task.Delay(10000,lifetime.Token));
                    if(dialog.IsDisposed || resourcesDisposed) return;
                    var report=ready==work ? await work : null;
                    if(epoch!=networkEvidence.Epoch || report==null)
                    {
                        adapter.Text=dns.Text=sharing.Text="暂无有效结果";
                        advice.Text=epoch!=networkEvidence.Epoch ? "检测期间网络已变化，请重测。" :
                            ready==work ? "检测失败，请重试。" : "检测超时，系统查询结束后可重试。";
                        return;
                    }
                    bool internet=state.Network==ConnectionStates.NetworkState.InternetAvailable &&
                        networkEvidence.Current(evidenceClock.ElapsedMilliseconds);
                    string stamp=DateTime.Now.ToString("MM-dd HH:mm:ss");
                    statusLine.Text=stamp+" · "+state.PillText+" · "+(internet ? "互联网可用" : "互联网待确认");
                    adapter.Text=report.Adapter;
                    dns.Text=report.Dns;
                    sharing.Text=report.Hotspot+"\r\n"+report.Monitor;
                    advice.Text=report.Advice(internet);
                    lastDiagnostic=statusLine.Text+"\r\n"+adapter.Text+"\r\n"+dns.Text+"\r\n"+sharing.Text+"\r\n"+advice.Text;
                }
                finally { if(!resourcesDisposed && !test.IsDisposed) test.Enabled=true; }
            };
            dialog.Shown+=delegate { if (!isSelfTest) test.PerformClick(); };
            ShowDetail(dialog,3);
        }

#if CHEZHI_LOCAL_PORTABLE_V1 && CHEZHI_LICENSE_UI_TEST
        internal void CheckLocalPortableVersionForTest()
        {
            RequireFixture(railVersion.Text == "版本  1.0.0", "local portable sidebar version");
            ShowAboutPage();
            RequireFixture(HasVersionLabel(this), "local portable About page version");
            Console.WriteLine("PASS rendered sidebar and About display 1.0.0");
        }

        private static bool HasVersionLabel(Control parent)
        {
            foreach (Control child in parent.Controls)
                if (child.Text.StartsWith("1.0.0 · 授权候选版", StringComparison.Ordinal) ||
                    HasVersionLabel(child)) return true;
            return false;
        }
#endif

        private void ShowAboutPage()
        {
            if(!MayLeavePreferences()) return;
            FlowLayoutPanel body;
            var page=PageControls.DetailPanel("关于澈知",out body);
            var intro=new PageGroup(body,"澈知科技",true);
            intro.Add("校园网客户端",BuildLabel);
            var support=new PageGroup(body,"帮助与维护");
#if CHEZHI_UPDATE_PREVIEW
#if CHEZHI_PUBLIC_FIRST_INSTALL
            if (!isSelfTest)
                automaticCheckLabel = support.Add("软件更新",automaticCheckSummary,PageControls.PageButton("检查更新",ShowPublicUpdatePanel));
#else
            foreach(ToolStripItem entry in trayMenu.Items)
            {
                if(entry.Text!="检查更新") continue;
                var target=entry;
                support.Add("软件更新","查看当前版本与可用的更新信息。",PageControls.PageButton("检查更新",delegate { target.PerformClick(); }));
            }
#endif
#endif
#if CHEZHI_UPDATE_PREVIEW
            if(!isSelfTest) historyLabel=support.Add("本机更新记录（最近 20 条）",UpdateHistory.Summary());
#endif
            support.Add("使用指南与许可","了解首次连接、服务恢复和第三方组件许可。",PageControls.PageButton("阅读说明",ShowAbout));
            var app=new PageGroup(body,"");
            app.Add("退出澈知","退出会停止认证。关闭窗口时的行为可在设置中调整。",PageControls.PageButton("退出程序",delegate { operations.RequestExit(); Close(); }));
            ShowDetail(page,6);
        }

        private void ShowAbout()
        {
            string text = "澈知科技 " + BuildLabel + " · 核心 " + CoreHash.Substring(0,10) + " · 提交 " + SourceRevision + "\r\n\r\n使用指南\r\n\r\n【首次连接】\r\n1. 在天翼客户端里断开并完全退出，关闭移动热点；\r\n2. 输入校园网账号和密码，点击“立即连接”；\r\n3. 如提示天翼后台服务仍在运行，按提示确认管理员操作，程序会继续连接；\r\n4. 连接成功后，可按需开启 Windows 移动热点，并在手机上单独验证联网。\r\n\r\n【状态说明】\r\n· “正在等待接入校园网”：还没检测到校园网，请检查网线/Wi-Fi；\r\n· “已联网”：沿用现有会话时，本次未重新验证账号密码；\r\n  程序会保持运行，该会话失效后自动用你保存的账号重新认证；\r\n· “已认证”：本程序已完成认证。互联网是否可用请查看网络状态。\r\n\r\n【日常使用】\r\n· 默认关闭窗口后在托盘继续运行，可在设置中调整，双击托盘图标可重新打开；\r\n· 退出请用托盘菜单的“退出程序”；\r\n· 想换回官方客户端：先关热点、停止认证，再点“恢复天翼”；\r\n· 电脑重启后可直接点击“立即连接”。如需单独切换服务，可使用“准备连接”。\r\n\r\n【账号安全】\r\n· 账号密码用当前 Windows 用户加密保存，仅本人可读取；\r\n· 输入框右侧“显示”可查看密码，失焦或 10 秒后自动隐藏，可在账号页清除保存记录；\r\n· 运行期间凭据仍会短暂存在于内存中。\r\n\r\n【风险须知】\r\n认证协议为明文 HTTP，密码的加密密钥内嵌于所有客户端中——同一校园网内的窃听者抓到登录报文即可还原密码。请勿在其它场合复用本密码。\r\n\r\n———— 以下为第三方组件许可 ————\r\n\r\n";
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(LicenseResource))
            using (var reader = s == null ? null : new StreamReader(s, Encoding.UTF8))
            {
                if (reader != null) text += reader.ReadToEnd(); // 资源缺失时仅显示使用指南
            }
            DialogUI.Document(this,"使用说明与开源许可",text,false);
        }
    }
}
