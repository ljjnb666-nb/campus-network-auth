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
        private long lastNetworkChange = -1;
        private void RetryTimerTick(object sender, EventArgs e) { RunRetry(false); }

        private async void RunRetry(bool immediate)
        {
            if (!retryTimer.Enabled || isSelfTest || resourcesDisposed) return;
            int wait;
            if (!connection.TryRetry(state.Auth,networkChanges.LinkDown,evidenceClock.ElapsedMilliseconds,immediate,out wait))
            {
                if (!recovery.Waiting || activeTask==null)
                {
                    retryTimer.Stop();
                    if (!operations.Cancelled && state.Auth==ConnectionStates.AuthState.RetryScheduled)
                    {
                        const string expired="网络仍不可用，已停止自动重试。请恢复网线或 Wi-Fi 后手动连接。";
                        SetAuthState(ConnectionStates.AuthState.Failed,expired,DesktopTheme.ToneWarn);
                        if (preferences.NotifyFailed) Notice(expired,true);
                    }
                    RefreshOperationPermissions();
                    return;
                }
                retryTimer.Interval=wait>0 ? wait : 1000;
                if (recovery.WaitingForLink) RefreshHomeMessage();
                return;
            }
            retryTimer.Stop();
            await CheckAndStartAsync(operations.Generation, !immediate);
        }

        private void ExpireNetworkEvidence(long now)
        {
            if (IsDisposed || Disposing || state.Network != ConnectionStates.NetworkState.InternetAvailable ||
                networkEvidence.Current(now)) return;
            InvalidateNetworkEvidence("正在重新检测互联网连接，请稍候。");
        }

        private void InvalidateNetworkEvidence(string message)
        {
            bool hadPositiveEvidence = state.Network == ConnectionStates.NetworkState.InternetAvailable;
            state.SetNetwork(ConnectionStates.NetworkState.Unknown);
            UpdateConnectionPill();
            if (hadPositiveEvidence && !operations.ServiceBusy && !operations.Checking && !operations.Stopping &&
                !operations.Cancelled && !recovery.Terminal &&
                (state.Auth == ConnectionStates.AuthState.Authenticated || state.Auth == ConnectionStates.AuthState.AuthenticatedBySession))
                SetStatus(message, DesktopTheme.ToneWarn);
        }

        private void ApplyNetworkChange()
        {
            if (IsDisposed || Disposing || resourcesDisposed) return;
            recovery.ObserveConnectivity(false,0);
            idleMonitor.Invalidate();
            InvalidateSamples();
            if(ForegroundMetrics) RefreshHotspotAsync();
#if CHEZHI_LICENSED
            licenseGate.Invalidate(recheckWhenIdle: true, networkChange: true);
#endif
            InvalidateNetworkEvidence(networkChanges.LinkDown ?
                "Windows 报告网络不可用，请检查网线或 Wi-Fi。" :
                "检测到网络接口变化，当前可达性待重新确认。");
            if (activeTask != null && !operations.Cancelled) lastNetworkChange=evidenceClock.ElapsedMilliseconds;
            // Only wake an already due timer. The normal admission checks still run.
            if (retryTimer.Enabled && recovery.MayWakeForLink(networkChanges.LinkDown, evidenceClock.ElapsedMilliseconds)
                && operations.Quiescent && !operations.Cancelled && activeTask != null)
                retryTimer.Interval=1;
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if ((e.Mode != PowerModes.Suspend && e.Mode != PowerModes.Resume) || IsDisposed || Disposing) return;
            // Invalidate positive events already queued before the notification arrived.
            networkEvidence.Invalidate();
            bool suspended = e.Mode == PowerModes.Suspend;
            try
            {
                BeginInvoke((Action)(async delegate {
                    try { await ApplyPowerTransitionAsync(suspended); }
                    catch (Exception error)
                    {
                        // This posted UI callback owns faults escaping the
                        // transition, including faults during form teardown.
                        System.Diagnostics.Trace.TraceError("Power transition failed: {0}", error.GetType().Name);
                    }
                }));
            }
            catch (InvalidOperationException) { }
        }

        private async Task ApplyPowerTransitionAsync(bool suspended)
        {
            if (IsDisposed || Disposing || resourcesDisposed || operations.Suspended == suspended) return;
            bool checkIdleEnvironment = false;
            operations.ChangePower(suspended);
            networkEvidence.Invalidate();
            InvalidateSamples();
            networkChanges.ResetAvailability();
            recovery.ObserveConnectivity(false,0);
            SyncSampling();
#if CHEZHI_LICENSED
            licenseGate.Invalidate(recheckWhenIdle: !suspended);
#endif
            idleMonitor.Invalidate();
            state.SetNetwork(ConnectionStates.NetworkState.Unknown);
            UpdateConnectionPill();
            password.UseSystemPasswordChar = true; reveal.Text = "显示";
            if (operations.ServiceBusy)
            {
                // Already-started helpers remain owned and supervised; never clear their journal.
                // A generation change prevents automatically launching a client afterwards.
                if (operations.Checking) connection.Release();
                RefreshOperationPermissions();
                return;
            }
            if (!operations.Checking && activeTask != null && !operations.Cancelled && !operations.ExitRequested &&
                state.Auth == ConnectionStates.AuthState.RetryScheduled)
            {
                if (suspended)
                {
                    recovery.Pause();
                    retryTimer.Stop();
                    RefreshHomeMessage();
                    SetStatus("系统即将休眠，唤醒后继续自动重试。", DesktopTheme.ToneWarn);
                }
                else ArmAutoRetry();
            }
            else if (operations.Checking)
            {
                connection.Release(); retryTimer.Stop(); recovery.Cancel();
                operations.SignalCancellation();
                state.SetHandoff(ConnectionStates.HandoffState.None);
                SetAuthState(ConnectionStates.AuthState.Idle, "系统电源状态变化，已取消待执行连接或重试，请重新连接。", DesktopTheme.ToneWarn);
            }
            else if (running != null && !Object.ReferenceEquals(running, completedProcess) && !operations.Stopping &&
                !operations.Cancelled && !recovery.Terminal)
            {
                // Existing core may continue its own recovery; no new authentication is launched here.
                SetStatus(suspended ? "系统即将休眠，网络可达性待确认。" : "系统已唤醒，网络可达性待确认。", DesktopTheme.ToneWarn);
            }
            else if (!suspended && state.Auth == ConnectionStates.AuthState.Idle &&
                (running == null || Object.ReferenceEquals(running, completedProcess)))
            {
                SetHandoff(ConnectionStates.HandoffState.None, "系统已唤醒，请按需重新连接。", DesktopTheme.ToneInfo);
                checkIdleEnvironment = !isSelfTest;
            }
            RefreshOperationPermissions();
            if (checkIdleEnvironment) await RunPreConnectCheckAsync(false);
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason != SessionSwitchReason.SessionLock || IsDisposed) return;
            try { BeginInvoke((Action)delegate {
                password.UseSystemPasswordChar = true; reveal.Text = "显示";
            }); } catch (InvalidOperationException) { }
        }

        // A19：脱敏诊断导出（不含账号/密码/票据；仅状态快照、事件归档与环境摘要）
        private bool exportingDiagnostics;
        private async void ExportDiagnostics()
        {
            if (exportingDiagnostics || resourcesDisposed) return;
            exportingDiagnostics = true;
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "CheZhiDiag");
                string file = Path.Combine(dir, "chezhi-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                var sb = new StringBuilder();
                sb.AppendLine("澈知科技诊断信息（脱敏，不含凭据）");
                sb.AppendLine("生成时间(UTC): " + DateTime.UtcNow.ToString("o"));
                sb.AppendLine("程序版本: " + BuildLabel + " · 提交 " + SourceRevision);
                sb.AppendLine("认证状态: " + state.Auth + "  核心进程: " + state.Core + "  网络: " + state.Network + "  服务: " + state.Service + "  切换: " + state.Handoff);
#if CHEZHI_LICENSED
                sb.AppendLine(licenseGate.DiagnosticSummary);
#endif
                sb.AppendLine("自动恢复: 重试 " + recovery.Attempts + "/" + ConnectionRecovery.Limit + ", 用户已停止=" + operations.Cancelled + ", 本轮曾见网络=" + recovery.SawProgress);
                sb.AppendLine();
                sb.AppendLine("== 非法状态迁移记录（应恒为空） ==");
                foreach (string r in state.RejectedTransitions) sb.AppendLine(r);
                sb.AppendLine();
                sb.AppendLine(diagnostics.Timeline);
                sb.AppendLine(diagnostics.Durations);
                sb.AppendLine("自动重试后恢复联网 " + diagnostics.Recoveries + " 次，最近一次 " + (diagnostics.LastRecovery ?? "—"));
                sb.AppendLine("最近更新失败 " + RecentUpdateFailure());
                sb.AppendLine("当前操作 " + WorkSummary());
                sb.AppendLine(SamplingSummary());
                sb.AppendLine("网卡来源 " + trafficSource);
                sb.AppendLine(StopSummary());
                sb.AppendLine(RetrySummary());
                sb.AppendLine("服务操作 " + operations.Service);
                sb.AppendLine("== 最近中断（本次启动） ==");
                sb.AppendLine(diagnostics.IncidentHistory);
                if (diagnostics.Advice != null) sb.AppendLine(diagnostics.Advice);
                sb.AppendLine("== 核心事件归档（最近 " + diagnostics.Count + " 条） ==");
                foreach (string ev in diagnostics.Events) sb.AppendLine(ev);
                sb.AppendLine();
                try
                {
                    var j = await ReadJournalAsync();
                    sb.AppendLine("== 服务事务记录 ==");
                    sb.AppendLine("action=" + (j.Action ?? "无") + " state=" + (j.StateBefore ?? "?") + " result=" + (j.Result ?? "无"));
                }
                catch { sb.AppendLine("== 服务事务记录：读取失败 =="); }
                sb.AppendLine();
                if (resourcesDisposed || IsDisposed || Disposing) return;
                if(DiagnosticFresh()) { sb.AppendLine("== 最近一次本机检测 =="); sb.AppendLine(lastDiagnostic); }
                sb.AppendLine("== 环境 ==");
                sb.AppendLine("OS: " + Environment.OSVersion.VersionString);
                using (var g = CreateGraphics()) { sb.AppendLine("DPI: " + g.DpiX); }
                if (DialogUI.Document(this,"诊断预览 · 仅保存到本机",sb.ToString(),true)!=DialogResult.OK) return;
                string report = sb.ToString();
                await Task.Run(() => {
                    Directory.CreateDirectory(dir);
                    using (var output = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None), Encoding.UTF8))
                        output.Write(report);
                });
                if (resourcesDisposed || IsDisposed || Disposing) return;
                Feedback("诊断信息已导出。");
                DialogUI.Show(this, "诊断信息已导出（不含账号密码）：\r\n" + file, "导出诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { if (!resourcesDisposed) SetStatus("诊断导出失败：" + ex.GetType().Name, DesktopTheme.ToneFail); }
            finally { exportingDiagnostics = false; }
        }

        // 连接成功后的按需保存：未勾选"记住账号密码"时不写任何持久化凭据；
        // 保存失败只提示，不影响已经成功的连接。
        private bool savedAfterAuth;
    }
}
