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
        private async void RetryTimerTick(object sender, EventArgs e)
        {
            if (!retryTimer.Enabled) return;
            retryTimer.Stop();
            if (userStopped || exitRequested || powerSuspended || serviceBusy || stopping || activeTask == null ||
                state.Auth != ConnectionStates.AuthState.RetryScheduled || isSelfTest) { RefreshOperationPermissions(); return; }
            await CheckAndStartAsync(taskGeneration);
        }

        private static bool NetworkEvidenceIsFresh(long received, long now)
        {
            return received >= 0 && now >= received && now - received < NetworkEvidenceTtlMs;
        }

        private void ExpireNetworkEvidence(long now)
        {
            if (IsDisposed || Disposing || state.Network != ConnectionStates.NetworkState.InternetAvailable ||
                NetworkEvidenceIsFresh(lastNetworkEvidence, now)) return;
            InvalidateNetworkEvidence("正在重新检测互联网连接，请稍候。");
        }

        private void InvalidateNetworkEvidence(string message)
        {
            bool hadPositiveEvidence = state.Network == ConnectionStates.NetworkState.InternetAvailable;
            state.SetNetwork(ConnectionStates.NetworkState.Unknown);
            UpdateConnectionPill();
            if (hadPositiveEvidence && !serviceBusy && !connectCheckPending && !stopping &&
                !userStopped && !authFailureSeen && !runtimeFailureSeen && !retryEligible &&
                (state.Auth == ConnectionStates.AuthState.Authenticated || state.Auth == ConnectionStates.AuthState.AuthenticatedBySession))
                SetStatus(message, ToneWarn);
        }

        private void SubscribeNetworkChanges()
        {
            // Availability means an interface is available, not internet connectivity.
            // Either notification is only an invalidation hint.
            try
            {
                if (!addressEventsSubscribed)
                { NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged; addressEventsSubscribed = true; }
            }
            catch { } // evidence expiry remains the fallback if Windows subscription fails
            try
            {
                if (!availabilityEventsSubscribed)
                { NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged; availabilityEventsSubscribed = true; }
            }
            catch { }
        }

        private void UnsubscribeNetworkChanges()
        {
            if (addressEventsSubscribed)
            {
                try { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
                addressEventsSubscribed = false;
            }
            if (availabilityEventsSubscribed)
            {
                try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; } catch { }
                availabilityEventsSubscribed = false;
            }
        }

        private void OnNetworkAddressChanged(object sender, EventArgs e) { QueueNetworkChange(); }
        private void OnNetworkAvailabilityChanged(object sender, NetworkAvailabilityEventArgs e) { QueueNetworkChange(); }

        private void QueueNetworkChange()
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            System.Threading.Interlocked.Increment(ref networkEvidenceEpoch);
            // Coalesce a burst of interface notifications into one pending UI callback.
            if (System.Threading.Interlocked.Exchange(ref networkChangeQueued, 1) != 0) return;
            try
            {
                BeginInvoke((Action)delegate {
                    System.Threading.Interlocked.Exchange(ref networkChangeQueued, 0);
                    if (IsDisposed || Disposing || resourcesDisposed) return;
                    lastIdleObservation = null;
                    ResetLinkMetrics(); counters.ResetBaseline(); lastHotspotSample = -15000;
                    hotspotSummary = "热点待检查";
                    hotspotReading.Text = hotspotSummary;
#if CHEZHI_LICENSED
                    licenseGate.Invalidate(recheckWhenIdle: true, networkChange: true);
#endif
                    InvalidateNetworkEvidence("检测到网络接口变化，当前可达性待重新确认。");
                    // Do not start/restart a core, change a service or revoke an authorized handoff.
                    // Existing retry rules and idle observation timer remain responsible.
                });
            }
            catch (InvalidOperationException) { System.Threading.Interlocked.Exchange(ref networkChangeQueued, 0); }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if ((e.Mode != PowerModes.Suspend && e.Mode != PowerModes.Resume) || IsDisposed || Disposing) return;
            // Invalidate positive events already queued before the notification arrived.
            System.Threading.Interlocked.Increment(ref networkEvidenceEpoch);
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
            if (IsDisposed || Disposing || resourcesDisposed || powerSuspended == suspended) return;
            bool checkIdleEnvironment = false;
            powerSuspended = suspended;
            counters.ResetBaseline(); SyncSampling();
#if CHEZHI_LICENSED
            licenseGate.Invalidate(recheckWhenIdle: !suspended);
#endif
            taskGeneration++; // revoke stale environment checks and post-service continuation
            lastIdleObservation = null;
            state.SetNetwork(ConnectionStates.NetworkState.Unknown);
            UpdateConnectionPill();
            password.UseSystemPasswordChar = true; reveal.Text = "显示";
            if (serviceBusy)
            {
                // Already-started helpers remain owned and supervised; never clear their journal.
                // A generation change prevents automatically launching a client afterwards.
                if (connectCheckPending) { userStopped = true; activeTask = null; }
                RefreshOperationPermissions();
                return;
            }
            if (!connectCheckPending && activeTask != null && !userStopped && !exitRequested &&
                state.Auth == ConnectionStates.AuthState.RetryScheduled)
            {
                if (suspended)
                {
                    retryTimer.Stop();
                    SetStatus("系统即将休眠，唤醒后继续自动重试。", ToneWarn);
                }
                else ArmAutoRetry();
            }
            else if (connectCheckPending)
            {
                userStopped = true; activeTask = null; retryTimer.Stop();
                state.SetHandoff(ConnectionStates.HandoffState.None);
                SetAuthState(ConnectionStates.AuthState.Idle, "系统电源状态变化，已取消待执行连接或重试，请重新连接。", ToneWarn);
            }
            else if (running != null && !Object.ReferenceEquals(running, completedProcess) && !stopping &&
                !userStopped && !authFailureSeen && !runtimeFailureSeen && !retryEligible)
            {
                // Existing core may continue its own recovery; no new authentication is launched here.
                SetStatus(suspended ? "系统即将休眠，网络可达性待确认。" : "系统已唤醒，网络可达性待确认。", ToneWarn);
            }
            else if (!suspended && state.Auth == ConnectionStates.AuthState.Idle &&
                (running == null || Object.ReferenceEquals(running, completedProcess)))
            {
                SetHandoff(ConnectionStates.HandoffState.None, "系统已唤醒，请按需重新连接。", ToneInfo);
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
        private void ExportDiagnostics()
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "CheZhiDiag");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, "chezhi-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                var sb = new StringBuilder();
                sb.AppendLine("澈知科技诊断信息（脱敏，不含凭据）");
                sb.AppendLine("生成时间(UTC): " + DateTime.UtcNow.ToString("o"));
                sb.AppendLine("程序版本: " + BuildLabel + " · 提交 " + SourceRevision);
                sb.AppendLine("认证状态: " + state.Auth + "  核心进程: " + state.Core + "  网络: " + state.Network + "  服务: " + state.Service + "  切换: " + state.Handoff);
#if CHEZHI_LICENSED
                sb.AppendLine(licenseGate.DiagnosticSummary);
#endif
                sb.AppendLine("自动恢复: 重试 " + autoRetryCount + "/2, 用户已停止=" + userStopped + ", 本轮曾见网络=" + runSawProgress);
                sb.AppendLine();
                sb.AppendLine("== 非法状态迁移记录（应恒为空） ==");
                foreach (string r in state.RejectedTransitions) sb.AppendLine(r);
                sb.AppendLine();
                sb.AppendLine("== 核心事件归档（最近 " + coreEvents.Count + " 条） ==");
                foreach (string ev in coreEvents) sb.AppendLine(ev);
                sb.AppendLine();
                try
                {
                    var j = ServiceJournal.Load(ServiceJournal.DefaultPath());
                    sb.AppendLine("== 服务事务记录 ==");
                    sb.AppendLine("action=" + (j.Action ?? "无") + " state=" + (j.StateBefore ?? "?") + " result=" + (j.Result ?? "无"));
                }
                catch { sb.AppendLine("== 服务事务记录：读取失败 =="); }
                sb.AppendLine();
                sb.AppendLine("== 环境 ==");
                sb.AppendLine("OS: " + Environment.OSVersion.VersionString);
                using (var g = CreateGraphics()) { sb.AppendLine("DPI: " + g.DpiX); }
                if (DialogUI.Document(this,"诊断预览 · 仅保存到本机",sb.ToString(),true)!=DialogResult.OK) return;
                File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
                SetStatus("诊断信息已导出：" + file, ToneOk);
                DialogUI.Show(this, "诊断信息已导出（不含账号密码）：\r\n" + file, "导出诊断", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { SetStatus("诊断导出失败：" + ex.GetType().Name, ToneFail); }
        }

        // 连接成功后的按需保存：未勾选"记住账号密码"时不写任何持久化凭据；
        // 保存失败只提示，不影响已经成功的连接。
        private bool savedAfterAuth;
    }
}
