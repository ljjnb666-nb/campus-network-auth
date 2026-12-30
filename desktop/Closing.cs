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
        private void BindWindowEvents()
        {
            Shown += WindowShown;
            evidenceTimer.Interval = 5000;
            evidenceTimer.Tick += EvidenceTick;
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
                if (operations.Stopping && running != null && !running.HasExited && grace.Elapsed.TotalSeconds >= WindowLifetime.StopGraceSeconds)
                {
                    timer.Stop(); RefreshOperationPermissions();
                    SetStatus("等待停止已超过 " + WindowLifetime.StopGraceSeconds + " 秒。可点“强制结束”，服务器上的会话可能稍后才释放。", DesktopTheme.ToneFail);
                }
            };
        }

        private async void WindowShown(object sender, EventArgs args)
        {
            if (!isSelfTest)
            {
#if CHEZHI_VELOPACK && CHEZHI_UPDATE_PREVIEW
                var startupDisplay=DesktopUpdateHealth.StartupDisplay;
                if(startupDisplay!=null)
                {
                    RecordUpdate(startupDisplay=="installed" ? UpdateActivity.Installed :
                        startupDisplay=="restored" ? UpdateActivity.Restored :
                        startupDisplay=="unchanged" ? UpdateActivity.Unchanged : UpdateActivity.Confirmed,UpdateBuildInfo.Version);
                    if(startupDisplay=="restored" || startupDisplay=="unchanged")
                        DialogUI.Show(this,"上次更新未完成，已验证并启动原版本 "+UpdateBuildInfo.Version+"。请核对授权和网络状态。",
                            "更新恢复",MessageBoxButtons.OK,MessageBoxIcon.Information);
                }
#endif
                SetStatus("正在读取本机账号…", DesktopTheme.ToneInfo);
                await LoadAccountAsync();
                if (resourcesDisposed || operations.ExitRequested) return;
                loadingCredentials = false;
                RefreshOperationPermissions();
            }
            // A11：WMI 检查（冷启动可达数秒）移出 UI 线程，先给即时提示
            if (credentialLoadError != null) SetStatus(credentialLoadError, DesktopTheme.ToneWarn);
            else if (loadedCredential) SetStatus("已载入保存的账号，正在检查天翼服务状态……", DesktopTheme.ToneOk);
            else SetStatus("正在检查天翼服务状态……", DesktopTheme.ToneInfo);
            if (!isSelfTest)
            {
#if CHEZHI_LICENSED
                await RunAuthorizationEntryAsync(true);
                if (IsDisposed || Disposing || resourcesDisposed || operations.ExitRequested) return;
#endif
                networkChanges.Start(); RunStartupChecksAsync();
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
        }

        private async void EvidenceTick(object sender, EventArgs args)
        {
            if (resourcesDisposed || IsDisposed || Disposing) return;
            RefreshTray();
            if (counters.RollDay(DateTime.Today))
            {
                if(refreshTraffic!=null) refreshTraffic();
                daily.Text = "今日设备估算 ↓ 0 B    上传 0 B";
                totals.Text = "今日下载  0 B   上传 0 B";
            }
            // Expiry must not wait behind a slow WMI/SCM observation.
            ExpireNetworkEvidence(evidenceClock.ElapsedMilliseconds);
            recovery.ObserveConnectivity(!operations.Suspended && !operations.Stopping && counters.InSession &&
                state.Network==ConnectionStates.NetworkState.InternetAvailable &&
                networkEvidence.Current(evidenceClock.ElapsedMilliseconds), evidenceClock.ElapsedMilliseconds);
#if CHEZHI_LICENSED
            if (!isSelfTest) await RecheckLicenseEvidenceAsync();
            if (IsDisposed || Disposing || resourcesDisposed) return;
            if (ForegroundMetrics && refreshLicensePage != null) refreshLicensePage();
#endif
            if (serviceProcess.Pending) await PollTimedOutServiceAsync();
            else if (!isSelfTest && !operations.ServiceBusy && !operations.Checking && !retryTimer.Enabled && activeTask == null)
            {
                if (WindowLifetime.ShouldObserveIdle(ForegroundMetrics, evidenceClock.ElapsedMilliseconds-lastIdleSample))
                {
                    lastIdleSample=evidenceClock.ElapsedMilliseconds;
                    await RunPreConnectCheckAsync(false,true);
                }
            }
            // Service and idle reads can finish after the form has closed.
            if (resourcesDisposed || IsDisposed || Disposing || operations.ExitRequested) return;
            if (!isSelfTest && !ForegroundMetrics && !operations.Suspended && !samplingLink &&
                evidenceClock.ElapsedMilliseconds-lastTrafficPoll >= 15000)
                await ReadBackgroundTraffic();
        }

        private void CancelConnectionWork()
        {
            retryTimer.Stop();
            connection.Cancel();
        }

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
#if CHEZHI_DESKTOP_HANDOFF
            if (installation.Ready)
            {
                using (var handoff = installation.Take(running, operations.Generation))
                {
                    if (handoff != null && handoff.WithinStopBudget && handoff.IsWaiting && e.CloseReason == CloseReason.UserClosing && operations.ExitRequested && IsIdleForUpdate()
#if CHEZHI_PUBLIC_FIRST_INSTALL
                        && PublicChoiceValid(publicHandoffConsent)
#endif
                        )
                    {
                        try
                        {
                            handoff.ApproveExit();
#if CHEZHI_UPDATE_PREVIEW
                            RecordUpdate(UpdateActivity.Handoff);
#endif
                            operations.Cancel();
                            return;
                        }
                        catch (IOException) { }
                        catch (InvalidOperationException) { }
                    }
                }
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    operations.WithdrawExit();
#if CHEZHI_UPDATE_PREVIEW
                    RecordUpdate(UpdateActivity.HandoffCancelled);
#endif
                    SetStatus("安装交接已取消，程序仍在运行。请确认网络可用后重试。", DesktopTheme.ToneWarn);
                    return;
                }
            }
#endif
            bool systemExit = e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.TaskManagerClosing;
            bool userClose = e.CloseReason == CloseReason.UserClosing;
            if (userClose && !preferences.CloseToTray && !isSelfTest) operations.RequestExit();
            if(userClose && operations.ExitRequested && !MayLeavePreferences())
            {
                e.Cancel=true; operations.WithdrawExit(); RefreshOperationPermissions(); return;
            }
            if (userClose && operations.ExitRequested && state.Core == ConnectionStates.CoreState.Starting)
            {
                e.Cancel = true;
                CancelConnectionWork();
                SetStatus("正在取消启动，清理完成后自动退出。", DesktopTheme.ToneWarn);
                RefreshOperationPermissions();
                return;
            }
            var target = running;
            // A confirmed child exit with only a read outstanding may leave the durable
            // pending journal for recovery. Never detach a live helper or write.
            bool blockExit = operations.ServiceBusy && !(operations.Service == OperationCoordinator.ServicePhase.Pending &&
                serviceProcess.CanLeavePending && activeTask == null && !operations.Checking);
            bool inspectCore = !systemExit && (!userClose || operations.ExitRequested) && !blockExit;
            var action = WindowLifetime.Decide(systemExit, userClose, operations.ExitRequested, blockExit,
                inspectCore && target != null && !target.HasExited, operations.Stopping);
            switch (action)
            {
                case WindowLifetime.CloseAction.Hide:
                    e.Cancel = true;
                    HideToTray();
                    return;
                case WindowLifetime.CloseAction.SystemExit:
                    CancelConnectionWork();
                    try { if (target != null && !target.HasExited) RequestStop(target); } catch { }
                    return;
                case WindowLifetime.CloseAction.WaitForService:
                    e.Cancel = true;
                    operations.WithdrawExit();
                    RefreshOperationPermissions();
                    SetStatus(serviceProcess.Pending ? serviceProcess.PendingMessage : "正在处理服务操作，请稍候……", DesktopTheme.ToneWarn, true);
                    return;
                case WindowLifetime.CloseAction.Exit:
                    CancelConnectionWork();
                    return;
            }

            e.Cancel = true;
            if (action == WindowLifetime.CloseAction.ConfirmStop &&
                DialogUI.Show(this, "退出将断开校园网认证，共享的热点也会断网。确定退出？", "退出澈知科技",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, confirm:"退出") != DialogResult.Yes)
            {
                operations.WithdrawExit();
                RefreshOperationPermissions();
                return;
            }
            // The modal message loop may have completed or replaced the operation.
            if (resourcesDisposed || IsDisposed || Disposing) return;
            if (operations.ServiceBusy || !Object.ReferenceEquals(target, running))
            {
                operations.WithdrawExit();
                RefreshOperationPermissions();
                SetStatus("操作状态已变化，请重新确认退出。", DesktopTheme.ToneWarn);
                return;
            }
            if (target.HasExited)
            {
                CancelConnectionWork();
                operations.FinishStop();
                e.Cancel = false;
                return;
            }
            retryTimer.Stop();
            closingAfterStop = true;
            ShowFromTray();
            try { BeginStop(); }
            catch
            {
                operations.WithdrawExit();
                closingAfterStop = false;
                RefreshOperationPermissions();
                SetStatus("停止请求发送失败，窗口将保持开启。", DesktopTheme.ToneFail);
            }
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing && !resourcesDisposed)
                {
                    SaveWindowBounds();
                    resourcesDisposed = true;
                    revealTimer.Dispose();
#if CHEZHI_LICENSED
                    licenseGate.Dispose();
#endif
                    CancelConnectionWork();
#if CHEZHI_UPDATE_PREVIEW
                    updateChecks.Dispose();
#endif
#if CHEZHI_DESKTOP_HANDOFF
                    installation.Dispose();
#endif
                    idleMonitor.Dispose();
                    handoffMonitor.Dispose();
                    SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                    SystemEvents.SessionSwitch -= OnSessionSwitch;
                    networkChanges.Dispose();
                    presentationTimer.Dispose();
                    timer.Stop(); animTimer.Stop(); evidenceTimer.Stop();
                    timer.Dispose(); animTimer.Dispose(); retryTimer.Dispose(); evidenceTimer.Dispose();
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    publicUpdateTimer.Dispose();
#endif
                    metricsTimer.Dispose(); SaveCounters();
                    password.Clear(); tray.Visible = false; tray.Dispose(); if(stateIcon!=null) stateIcon.Dispose(); trayMenu.Dispose(); tips.Dispose();
                    if (running != null) DisposeCoreProcess(running);
                    serviceProcess.Dispose();
                    if (appIcon != null) { appIcon.Dispose(); appIcon = null; }
                }
            }
            finally { base.Dispose(disposing); }
        }
    }
}
