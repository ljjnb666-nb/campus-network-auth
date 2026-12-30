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
#if CHEZHI_UPDATE_PREVIEW
        private Label historyLabel;
        private string updateFailureSummary;
        private void RecordUpdate(UpdateActivity activity,string version=null)
        {
            if(isSelfTest) return;
            string failure = UpdateHistory.FailureText(activity);
            if (failure != null) updateFailureSummary = DateTime.Now.ToString("HH:mm:ss") + "  " + failure;
            UpdateHistory.Add(activity,version);
            if(historyLabel!=null && !historyLabel.IsDisposed) historyLabel.Text=UpdateHistory.Summary();
        }

        private readonly UpdateChecks updateChecks = new UpdateChecks(token => UpdateHelper.Query(null, null, token));

#if CHEZHI_PUBLIC_FIRST_INSTALL
        private string automaticCheckSummary = "本次启动尚无自动检查结果。";
        private void RecordAutomaticCheck(string result)
        {
            automaticCheckSummary = DateTime.Now.ToString("MM-dd HH:mm") + " 自动检查 · " + result;
            if (automaticCheckLabel != null && !automaticCheckLabel.IsDisposed)
                automaticCheckLabel.Text = automaticCheckSummary;
        }
        private Label automaticCheckLabel;
        private readonly Timer publicUpdateTimer = new Timer();
        private UpdatePanel publicUpdatePanel;
        private int publicHandoffConsent;

        private bool PublicUpdatesEnabled
        {
            get
            {
                if (!UpdateBuildInfo.PublicUpdatesConfigured) return false;
                try
                {
                    return PreferenceStore.AutomaticUpdates();
                }
                catch (UnauthorizedAccessException) { return false; }
                catch (System.Security.SecurityException) { return false; }
                catch (IOException) { return false; }
            }
        }

        private bool SetPublicUpdatesEnabled(bool enabled)
        {
            if (!UpdateBuildInfo.PublicUpdatesConfigured) return false;
            try
            {
                PreferenceStore.SetAutomaticUpdates(enabled);
            }
            catch (UnauthorizedAccessException) { SetStatus("无法保存更新设置。", DesktopTheme.ToneWarn); return false; }
            catch (System.Security.SecurityException) { SetStatus("无法保存更新设置。", DesktopTheme.ToneWarn); return false; }
            catch (PreferenceStore.RollbackException)
            {
                UpdateConsentSaved();
                SetStatus("自动更新设置无法确认，请重新打开设置核对。", DesktopTheme.ToneWarn);
                return false;
            }
            catch (IOException) { SetStatus("无法保存更新设置。", DesktopTheme.ToneWarn); return false; }
            UpdateConsentSaved();
            return true;
        }

        private void UpdateConsentSaved()
        {
            updateChecks.ConsentChanged();
            UpdateHistory.RememberDownload(null);
            if (publicUpdatePanel != null) publicUpdatePanel.RevokeConsent();
        }

        private bool HasPublicUpdateConsent(int generation)
        {
            return generation == updateChecks.ConsentRevision && PublicUpdatesEnabled;
        }

        private bool PublicChoiceValid(int generation)
        {
            return generation == updateChecks.ConsentRevision && DesktopInstallHandoff.IsInstalled();
        }

        private async Task<bool> PreparePublicUpdateAsync(UpdateOffer offer, int generation)
        {
            Func<bool> allowed = () => PublicChoiceValid(generation) && publicUpdatePanel != null;
            if (!allowed() || !await PrepareUpdateHandoffAsync(offer, allowed)) return false;
            publicHandoffConsent = generation;
            return true;
        }

        private void ShowPublicUpdatePanel()
        {
            if (!UpdateBuildInfo.PublicUpdatesConfigured)
            {
                DialogUI.Show(this, "当前版本 " + UpdateBuildInfo.Version + "，未配置公开更新源。",
                    "软件更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (publicUpdatePanel != null)
            {
                publicUpdatePanel.Activate();
                return;
            }
            // Supersede pending checks, staging and handoff even if this dialog closes immediately.
            var prior = updateChecks.Supersede();
            if (publicUpdateTimer.Enabled) { publicUpdateTimer.Stop(); publicUpdateTimer.Start(); }
            int consent = updateChecks.ConsentRevision;
            bool installed = DesktopInstallHandoff.IsInstalled();
            using (var updates = new UpdatePanel(null, updateChecks.ObserveManual,
                offer => PreparePublicUpdateAsync(offer, consent),
                () => !installed || PublicChoiceValid(consent), checkOnly: !installed,
                priorOperation: prior))
            {
                updates.Activity+=RecordUpdate;
                BindInstallPanel(updates, installed);
                publicUpdatePanel = updates;
                try { if (updates.ShowDialog(this) == DialogResult.OK) CloseForUpdate(); }
                finally { publicUpdatePanel = null; }
            }
        }
#endif

        private async void CheckStartupUpdate()
        {
#if CHEZHI_PUBLIC_FIRST_INSTALL
            if (!PublicUpdatesEnabled || updateChecks.Busy || publicUpdatePanel != null) return;
            int consent = updateChecks.ConsentRevision;
            var result = await updateChecks.RefreshAsync();
            if (!updateChecks.IsCurrent(result) || IsDisposed || Disposing) return;
            try
            {
                var offer = result.Offer;
                RecordUpdate(result.Status==UpdateChecks.Outcome.Timeout ? UpdateActivity.Timeout :
                    result.Status==UpdateChecks.Outcome.Failed ? UpdateActivity.CheckFailed : UpdateActivity.Checked,
                    offer==null ? null : offer.version);
                RecordAutomaticCheck(result.Status == UpdateChecks.Outcome.Timeout ? "检查超时，可手动重试" :
                    result.Status == UpdateChecks.Outcome.Failed ? "检查失败，可手动重试" :
                    offer == null ? "暂无可用更新" : "发现版本 " + offer.version);
                if (!HasPublicUpdateConsent(consent)) return;
                if (result.Status == UpdateChecks.Outcome.Verified && DesktopInstallHandoff.IsInstalled())
                {
                    var hint = UpdateHistory.DownloadHint();
                    if (hint != null && (offer == null || hint.offer_sha256 != offer.offer_sha256))
                        UpdateHistory.RememberDownload(null);
                }
                if (offer == null) return;
                tray.BalloonTipTitle = "澈知科技有新版本";
                tray.BalloonTipText = "版本 " + offer.version + " · 点击查看更新";
                tray.ShowBalloonTip(4000);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                    ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException ||
                    ex is OperationCanceledException || ex is ArgumentException)) throw;
                if (updateChecks.IsCurrent(result) && !IsDisposed && !Disposing) RecordAutomaticCheck("更新通知失败，可手动检查");
            }
#else
            var result = await updateChecks.RefreshAsync();
            if (!updateChecks.IsCurrent(result)) return;
            var offer = result.Offer;
            if (offer == null || IsDisposed || Disposing) return;
            tray.BalloonTipTitle = offer.required ? "澈知科技需要更新" : offer.policy == "recommended" ? "澈知科技推荐更新" : "澈知科技有新版本";
            tray.BalloonTipText = "版本 " + offer.version + "。可从托盘菜单查看更新。";
            tray.ShowBalloonTip(4000);
#endif
        }
#endif

        // A running session may prepare a verified installation, but it may
        // never approve exit until the exact owned process has stopped.
        private bool CanPrepareInstall(Process owner, int generation)
        {
            if (resourcesDisposed || IsDisposed || Disposing || !Object.ReferenceEquals(owner, running) ||
                !operations.CanPrepareUpdate(generation, serviceProcess.Pending, retryTimer.Enabled)) return false;
#if CHEZHI_LICENSED
            if (licenseManagementPending) return false;
#endif
            if (IsIdleForUpdate()) return owner == null || Object.ReferenceEquals(owner, completedProcess);
            return owner != null && activeTask != null && !operations.Cancelled && !recovery.Terminal &&
                !Object.ReferenceEquals(owner, completedProcess) && !owner.HasExited &&
                state.Core == ConnectionStates.CoreState.Running &&
                (state.Auth == ConnectionStates.AuthState.Authenticated ||
                 state.Auth == ConnectionStates.AuthState.AuthenticatedBySession);
        }

        private async Task<bool> StopAfterInstallReadyAsync(Process owner, int generation, Func<bool> stillReady)
        {
            if (!stillReady() || !CanPrepareInstall(owner, generation)) return false;
            if (IsIdleForUpdate()) return true;
#if CHEZHI_DESKTOP_HANDOFF
            if (installPanel != null) installPanel.ShowStopping();
#endif
            BeginStop();
            // BeginStop revokes the previous connection generation. Do not force
            // termination or transfer consent to a replacement connection.
            while (!Object.ReferenceEquals(completedProcess, owner))
            {
                if (!stillReady() || resourcesDisposed ||
                    operations.ExitRequested || operations.Suspended || !Object.ReferenceEquals(running, owner) ||
                    operations.Generation != generation + 1) return false;
                await Task.Delay(80);
            }
            return stillReady() && !operations.ExitRequested && operations.Generation == generation + 1 &&
                Object.ReferenceEquals(running, owner) && operations.Cancelled && lastCoreReadersDrained &&
                owner.ExitCode == 0 && IsIdleForUpdate();
        }

        private bool IsIdleForUpdate()
        {
            if (resourcesDisposed || IsDisposed || Disposing ||
                !operations.CanFinishUpdate(serviceProcess.Pending, retryTimer.Enabled, activeTask != null, state.Auth)) return false;
            try { return running == null || running.HasExited; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

#if CHEZHI_DESKTOP_HANDOFF
        private readonly InstallCoordinator<DesktopInstallHandoff> installation =
            new InstallCoordinator<DesktopInstallHandoff>();
        private string installFailure;
        private UpdateActivity failureKind;
        private UpdatePanel installPanel;

        private void BindInstallPanel(UpdatePanel panel, bool installed)
        {
            installPanel = panel;
            panel.Disposed += delegate { if (installPanel == panel) installPanel = null; };
            panel.InstallFailure = () => installFailure;
            panel.FailureKind = () => failureKind;
            if (!installed || isSelfTest) return;
            panel.SaveDownload = UpdateHistory.RememberDownload;
            panel.RestoreDownload(UpdateHistory.DownloadHint());
        }

        private void InstallError(UpdateActivity kind, string message)
        {
            failureKind = kind;
            installFailure = message;
        }

#if CHEZHI_LICENSED_TEST
        internal bool CheckUpdateAdmissionForTest()
        {
            if (!isSelfTest || !IsIdleForUpdate()) return false;
            connection.AttachForTest(new AuthTask("fixture-user", "fixture-only", 1, false));
            try { if (IsIdleForUpdate()) return false; }
            finally { connection.Release(); }
            if (!operations.TryBeginService(operations.Checking)) return false;
            try { if (IsIdleForUpdate()) return false; }
            finally { operations.FinishService(false); }
            state.TrySetAuth(ConnectionStates.AuthState.Authenticating, "update fixture");
            state.TrySetAuth(ConnectionStates.AuthState.Authenticated, "update fixture");
            bool refused = state.Auth == ConnectionStates.AuthState.Authenticated && !IsIdleForUpdate();
            state.TrySetAuth(ConnectionStates.AuthState.Idle, "update fixture done");
            return refused && IsIdleForUpdate();
        }

#if CHEZHI_UPDATE_NATIVE_PROBE
        internal bool CheckNativeCoreUpdateRefusalForTest()
        {
            if (!isSelfTest || !IsIdleForUpdate()) return false;
            Process child = null;
            using (var ready = new System.Threading.ManualResetEvent(false))
            using (var stopped = new System.Threading.ManualResetEvent(false))
            {
                try
                {
                    ExtractCore();
                    child = LaunchCore("--ephemeral-probe", "dummy-user", "dummy-pass", 1,
                        delegate(Process sender, string value)
                        {
                            if (value == "probe_ready") ready.Set();
                            if (value == "stop_accepted") stopped.Set();
                        });
                    running = child;
                    if (!ready.WaitOne(5000) || child.HasExited || IsIdleForUpdate()) return false;
                    var refusal = PrepareUpdateHandoffAsync(new UpdateOffer());
                    if (!refusal.IsCompleted || refusal.GetAwaiter().GetResult() ||
                        installation.Ready || child.HasExited) return false;
                    return RequestStop(child) && stopped.WaitOne(5000) && child.WaitForExit(5000) &&
                        child.ExitCode == 0 && IsIdleForUpdate();
                }
                finally
                {
                    running = null;
                    if (child != null) ReapOfflineOrFailedCore(child);
                    CleanupCore();
                }
            }
        }
#endif
#endif

        private async Task<bool> PrepareUpdateHandoffAsync(UpdateOffer offer, Func<bool> allowed = null)
        {
            InstallError(UpdateActivity.Busy, "有其他操作尚未结束，请稍后重试。");
            if (!installation.TryBegin()) return false;
            DesktopInstallHandoff handoff = null;
            try
            {
                var owner = running;
                int generation = operations.Generation;
                if (operations.ServiceBusy || serviceProcess.Pending)
                    InstallError(UpdateActivity.ServicePending, "服务切换尚未确认，请等待操作结束或核对服务状态。");
                else if (operations.Stopping || operations.Checking || retryTimer.Enabled)
                    installFailure = "正在连接、重试或停止认证，请等待操作结束。";
                if (!CanPrepareInstall(owner, generation) || (allowed != null && !allowed()) ||
                    !MayLeavePreferences() || !CanPrepareInstall(owner, generation) ||
                    (allowed != null && !allowed())) return false;
                InstallError(UpdateActivity.WorkerFailed, "更新器未能启动或准备失败，请检查更新器文件和安装目录权限。");
                handoff = await DesktopInstallHandoff.PrepareAsync(offer.offer_sha256);
                InstallError(UpdateActivity.StopFailed, "未能在安全时限内确认认证正常退出，已取消安装。请联网后重试。");
                if (!await StopAfterInstallReadyAsync(owner, generation,
                    () => handoff.WithinStopBudget && handoff.IsWaiting && (allowed == null || allowed()))) return false;
                if (!Object.ReferenceEquals(owner, running) || !IsIdleForUpdate() ||
                    !handoff.IsWaiting || (allowed != null && !allowed()) ||
                    !installation.TryRetain(handoff, owner, operations.Generation)) return false;
                handoff = null;
                return true;
            }
            catch (InstallPreparationException error)
            {
                switch (error.Code)
                {
                    case "TIMEOUT": InstallError(UpdateActivity.PrepareTimeout, "安装准备超时，请检查网络后重试。"); break;
                    case "SHORT": InstallError(UpdateActivity.ShortWindow, "更新清单即将过期，未停止认证。请稍后重新检查。"); break;
                    case "STALE": InstallError(UpdateActivity.Changed, "更新已撤回、变更或不再适用，请重新检查。"); break;
                    case "BADPK": InstallError(UpdateActivity.InvalidPackage, "更新文件缺失或校验失败。请重试下载，仍失败请联系支持核对缓存。"); break;
                    case "CHECK": InstallError(UpdateActivity.ReviewFailed, "联网复核未通过，请检查网络和系统时间后重试。"); break;
                }
                return false;
            }
            catch (DesktopUpdateSpaceException) { throw; }
            catch (DesktopUpdatePermissionsException) { throw; }
            catch (Exception e)
            {
                if (e is IOException || e is InvalidOperationException || e is UnauthorizedAccessException ||
                    e is System.ComponentModel.Win32Exception || e is System.Security.SecurityException) return false;
                throw;
            }
            finally
            {
                installation.AbortPreparation();
                if (handoff != null) handoff.Dispose();
            }
        }

        private void CloseForUpdate()
        {
            if (!installation.Ready) return;
            operations.RequestExit();
            Close();
        }
#endif
    }
}
