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
            var decision=connection.TryRetry(state.Auth,networkChanges.LinkDown,evidenceClock.ElapsedMilliseconds,immediate,out wait);
            if (decision!=ConnectionController.RetryDecision.Start)
            {
                if (decision!=ConnectionController.RetryDecision.Wait)
                {
                    retryTimer.Stop();
                    if (decision==ConnectionController.RetryDecision.Expired)
                    {
                        const string expired="网络仍不可用，已停止自动重试。请恢复网线或 Wi-Fi 后手动连接。";
                        SetAuthState(ConnectionStates.AuthState.Failed,expired,DesktopTheme.ToneWarn);
                        if (preferences.NotifyFailed) Notice(expired,true);
                    }
                    RefreshOperationPermissions();
                    return;
                }
                retryTimer.Interval=wait;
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
                // Export is read-only. A diagnostic read must never change service admission.
                string journal=null;
                int generation=operations.Generation;
                try
                {
                    var j=isSelfTest ? null : await services.ReadDiagnosticJournalAsync();
                    if (j!=null)
                        journal=j.Invalid ? "记录无效，请核对服务状态。" :
                            "action="+(j.Action ?? "无")+" state="+(j.StateBefore ?? "?")+" result="+(j.Result ?? "无")+
                            " uncertain="+j.Uncertain+" recovery="+j.NeedsRecovery;
                }
                catch (Exception) { journal=null; }
                if (resourcesDisposed || IsDisposed || Disposing) return;
                if (generation!=operations.Generation || operations.ServiceBusy)
                    journal="操作状态变化或仍在执行，请结束后重新导出。";
                var snapshot=new DiagnosticReport {
                    Build=BuildLabel, Revision=SourceRevision, Journal=journal, Recent=CurrentDiagnostic(),
#if CHEZHI_LICENSED
                    License=licenseGate.DiagnosticSummary,
#endif
                    UpdateFailure=RecentUpdateFailure(), Work=WorkSummary(), Samples=networkDiagnostics.SamplingSummary(),
                    Traffic=trafficSource, Stop=StopSummary(), Retry=RetrySummary()
                };
                using (var g=CreateGraphics()) snapshot.Dpi=g.DpiX;
                string report=snapshot.Render(state,recovery,operations,diagnostics);
                if (DialogUI.Document(this,"诊断预览 · 仅保存到本机",report,true)!=DialogResult.OK) return;
                string file=Path.Combine(dir,"chezhi-diagnostics-"+DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+"-"+Guid.NewGuid().ToString("N").Substring(0,8)+".txt");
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
