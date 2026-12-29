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
        private void ObserveReleaseOffer(UpdatePanel.Offer offer)
        {
            updateQueryGeneration++;
            releasePolicy.Observe(offer, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Stopwatch.GetTimestamp());
        }

        private async Task<UpdatePanel.Offer> RefreshReleaseOfferAsync()
        {
            int generation = ++updateQueryGeneration;
            try {
                using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4))) {
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    publicDownload = timeout;
                    UpdatePanel.Offer offer;
                    try { offer = await UpdatePanel.Query(null, null, timeout.Token); }
                    finally { publicDownload = null; }
#else
                    var offer = await UpdatePanel.Query(null, null, timeout.Token);
#endif
                    if (generation != updateQueryGeneration || IsDisposed || Disposing) return null;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    RecordAutomaticCheck(offer == null ? "暂无可用更新" : "发现版本 " + offer.version);
#endif
                    ObserveReleaseOffer(offer);
                    return offer;
                }
            } catch (Exception error) {
                if (!(error is IOException || error is System.ComponentModel.Win32Exception ||
                    error is OperationCanceledException || error is InvalidOperationException ||
                    error is ArgumentException || error is UnauthorizedAccessException ||
                    error is System.Security.SecurityException)) throw;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                if (generation == updateQueryGeneration && !IsDisposed && !Disposing)
                    RecordAutomaticCheck(error is OperationCanceledException ? "检查超时，可手动重试" : "检查失败，可手动重试");
#endif
            }
            return null;
        }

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
        private bool publicAutomaticUpdateRunning;
        private UpdatePanel publicUpdatePanel;
        // Query cancellation signals the caller and the worker. Only the worker stops the helper.
        private System.Threading.CancellationTokenSource publicDownload;
        private int publicHandoffConsent;
        private int publicAutomaticAttempt;
        private TaskCompletionSource<bool> publicAutomaticCompletion;
        private int publicUpdateConsentGeneration;

        private bool PublicUpdatesEnabled
        {
            get
            {
                if (!UpdateBuildInfo.PublicUpdatesConfigured) return false;
                try
                {
                    using (var key = Registry.CurrentUser.OpenSubKey(PrefPath))
                        return key != null && Object.Equals(key.GetValue("AutomaticUpdates"), 1);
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
                using (var key = Registry.CurrentUser.CreateSubKey(PrefPath))
                    key.SetValue("AutomaticUpdates", enabled ? 1 : 0, RegistryValueKind.DWord);
            }
            catch (UnauthorizedAccessException) { SetStatus("无法保存更新设置。", ToneWarn); return false; }
            catch (System.Security.SecurityException) { SetStatus("无法保存更新设置。", ToneWarn); return false; }
            catch (IOException) { SetStatus("无法保存更新设置。", ToneWarn); return false; }
            publicUpdateConsentGeneration++;
            updateQueryGeneration++;
            if (publicUpdatePanel != null) publicUpdatePanel.RevokeConsent();
            if (publicDownload != null) publicDownload.Cancel();
            return true;
        }

        private bool HasPublicUpdateConsent(int generation)
        {
            return generation == publicUpdateConsentGeneration && PublicUpdatesEnabled;
        }

        private bool PublicChoiceValid(int generation)
        {
            return generation == publicUpdateConsentGeneration && DesktopInstallHandoff.IsInstalled();
        }

        private async Task<bool> PreparePublicUpdateAsync(UpdatePanel.Offer offer, int generation)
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
            publicAutomaticAttempt++;
            updateQueryGeneration++;
            if (publicDownload != null) publicDownload.Cancel();
            if (publicUpdateTimer.Enabled) { publicUpdateTimer.Stop(); publicUpdateTimer.Start(); }
            int consent = publicUpdateConsentGeneration;
            bool installed = DesktopInstallHandoff.IsInstalled();
            using (var updates = new UpdatePanel(null, ObserveReleaseOffer,
                offer => PreparePublicUpdateAsync(offer, consent),
                () => !installed || PublicChoiceValid(consent), checkOnly: !installed,
                priorOperation: publicAutomaticCompletion == null ? null : publicAutomaticCompletion.Task))
            {
                publicUpdatePanel = updates;
                try { if (updates.ShowDialog(this) == DialogResult.OK) CloseForUpdate(); }
                finally { publicUpdatePanel = null; }
            }
        }
#endif

        private async void CheckStartupUpdate()
        {
#if CHEZHI_PUBLIC_FIRST_INSTALL
            if (!PublicUpdatesEnabled || publicAutomaticUpdateRunning || publicUpdatePanel != null) return;
            int attempt = ++publicAutomaticAttempt;
            publicAutomaticCompletion = new TaskCompletionSource<bool>();
            publicAutomaticUpdateRunning = true;
            try
            {
                int consent = publicUpdateConsentGeneration;
                var offer = await RefreshReleaseOfferAsync();
                if (offer == null || attempt != publicAutomaticAttempt || !HasPublicUpdateConsent(consent) || IsDisposed || Disposing) return;
                tray.BalloonTipTitle = "澈知科技有新版本";
                tray.BalloonTipText = "版本 " + offer.version + " · 点击查看更新";
                tray.ShowBalloonTip(4000);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                    ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException ||
                    ex is OperationCanceledException || ex is ArgumentException)) throw;
                if (attempt == publicAutomaticAttempt && !IsDisposed && !Disposing) RecordAutomaticCheck("更新通知失败，可手动检查");
            }
            finally
            {
                var completed = publicAutomaticCompletion;
                publicAutomaticCompletion = null;
                publicAutomaticUpdateRunning = false;
                completed.SetResult(true);
            }
#else
            var offer = await RefreshReleaseOfferAsync();
            if (offer == null || IsDisposed || Disposing) return;
            tray.BalloonTipTitle = offer.required ? "澈知科技需要更新" : offer.policy == "recommended" ? "澈知科技推荐更新" : "澈知科技有新版本";
            tray.BalloonTipText = "版本 " + offer.version + "。可从托盘菜单查看更新。";
            tray.ShowBalloonTip(4000);
#endif
        }
#endif

#if CHEZHI_DESKTOP_HANDOFF
        private DesktopInstallHandoff updateHandoff;

        private bool IsIdleForUpdate()
        {
            if (IsDisposed || Disposing || serviceBusy || connectCheckPending || activeTask != null ||
                retryTimer.Enabled || stopping || powerSuspended || pendingServiceChild != null ||
                state.Auth != ConnectionStates.AuthState.Idle) return false;
            try { return running == null || running.HasExited; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

#if CHEZHI_LICENSED_TEST
        internal bool CheckUpdateAdmissionForTest()
        {
            if (!isSelfTest || !IsIdleForUpdate()) return false;
            activeTask = new AuthTask("fixture-user", "fixture-only", 1, false);
            try { if (IsIdleForUpdate()) return false; }
            finally { activeTask = null; }
            serviceBusy = true;
            try { if (IsIdleForUpdate()) return false; }
            finally { serviceBusy = false; }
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
                    var refusal = PrepareUpdateHandoffAsync(new UpdatePanel.Offer());
                    if (!refusal.IsCompleted || refusal.GetAwaiter().GetResult() ||
                        updateHandoff != null || child.HasExited) return false;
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

        private async Task<bool> PrepareUpdateHandoffAsync(UpdatePanel.Offer offer, Func<bool> allowed = null)
        {
            if (updateHandoff != null || !IsIdleForUpdate() || exitRequested || (allowed != null && !allowed())) return false;
            DesktopInstallHandoff handoff;
            try { handoff = await DesktopInstallHandoff.PrepareAsync(offer.offer_sha256); }
            catch (DesktopUpdateSpaceException) { throw; }
            catch (DesktopUpdatePermissionsException) { throw; }
            catch (Exception e)
            {
                if (e is IOException || e is InvalidOperationException || e is UnauthorizedAccessException ||
                    e is System.ComponentModel.Win32Exception || e is System.Security.SecurityException) return false;
                throw;
            }
            if (IsIdleForUpdate() && !exitRequested && (allowed == null || allowed()))
            {
                updateHandoff = handoff;
                return true;
            }
            handoff.Dispose();
            return false;
        }

        private void CloseForUpdate()
        {
            if (updateHandoff == null) return;
            exitRequested = true;
            Close();
        }
#endif
    }
}
