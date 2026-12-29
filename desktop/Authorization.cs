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
        private void SetStatus(string text, Color tone, bool pulse = false)
        {
            // 展示层：只更新文案/指示点/卡片配色。顶部连接状态 pill 由领域状态驱动
            // （UpdateConnectionPill），操作成功不再被误显示为"已连接"（A03/A13 根因修复）。
            status.Text = text;
            if (!dot.IsDisposed) dot.Set(tone);
            if (statusCard != null && !statusCard.IsDisposed) statusCard.SetTone(tone);
            pulseRequested = pulse;
            if (pulse && ForegroundMetrics) animTimer.Start();
            else
            {
                animTimer.Stop();
                if (!dot.IsDisposed) dot.SetPulse(0);
            }
        }

        // 顶部连接状态 pill 的唯一驱动来源：领域状态快照（禁止从提示颜色推断）
        private void UpdateConnectionPill()
        {
            if (statusPill == null || statusPill.IsDisposed) return;
            ConnectionStates.AuthState a = state.Auth;
            Color pillColor = ToneInfo;
            if (state.PillBusy) pillColor = ToneBusy;
            else if (a == ConnectionStates.AuthState.Authenticated || a == ConnectionStates.AuthState.AuthenticatedBySession)
                pillColor = state.Network == ConnectionStates.NetworkState.InternetAvailable ? ToneOk : ToneWarn;
            else if (a == ConnectionStates.AuthState.Failed) pillColor = ToneFail;
            else if (state.Handoff == ConnectionStates.HandoffState.Blocked || state.Handoff == ConnectionStates.HandoffState.PreparationRequired || state.Handoff == ConnectionStates.HandoffState.LaunchUnconfirmed) pillColor = ToneWarn;
            statusPill.UpdateStatus(state.PillText, pillColor);
            railState.Text=state.PillText;
            railIndicator.ForeColor=pillColor;
            connectionTitle.Text=state.PillText;
            connectionTitle.ForeColor=pillColor==ToneFail || pillColor==ToneWarn ? pillColor : Color.FromArgb(23,30,54);
        }

        private void SetHandoff(ConnectionStates.HandoffState phase, string message, Color tone, bool pulse = false)
        {
            state.SetHandoff(phase); SetStatus(message, tone, pulse); UpdateConnectionPill();
        }
        private bool HandoffCancelled(int generation, bool connectionTask)
        {
            return IsDisposed || Disposing || exitRequested || powerSuspended || generation != taskGeneration ||
                (connectionTask && (userStopped || activeTask == null));
        }
        private async Task<HandoffObservation> WaitForHandoffAsync(ConnectionStates.HandoffIntent intent, int generation, bool connectionTask)
        {
            var clock = Stopwatch.StartNew();
            while (!HandoffCancelled(generation, connectionTask))
            {
                var observation = await Task.Run(observeHandoff);
                if (HandoffCancelled(generation, connectionTask)) return null;
                state.SetService(observation.Service);
                var decision = observation.Decide(intent);
                if (decision != ConnectionStates.HandoffDecision.WaitForClient &&
                    decision != ConnectionStates.HandoffDecision.WaitForService) return observation;
                if (clock.Elapsed.TotalSeconds >= 25) return observation;
                int remaining = Math.Max(1, 25 - (int)clock.Elapsed.TotalSeconds);
                SetHandoff(decision == ConnectionStates.HandoffDecision.WaitForClient ?
                    ConnectionStates.HandoffState.WaitingForClient : ConnectionStates.HandoffState.WaitingForService,
                    (decision == ConnectionStates.HandoffDecision.WaitForClient ?
                        "等待天翼或旧认证进程正常退出（" + observation.Clients + " 个），" : "等待后台服务完成切换，") +
                    "剩余约 " + remaining + " 秒。", ToneBusy, true);
                await Task.Delay(1000);
            }
            return null;
        }

        // 连接状态迁移唯一入口：经迁移表校验，非法迁移拒绝并记录（供诊断/测试）
        private void SetAuthState(ConnectionStates.AuthState next, string text, Color tone, bool pulse = false)
        {
            if (!state.TrySetAuth(next, text)) return;
            SetStatus(text, tone, pulse);
            UpdateConnectionPill();
        }

        private ConnectionStates.OperationPermissions CurrentPermissions()
        {
            bool owned = running != null && !Object.ReferenceEquals(running, completedProcess);
            bool force = stopping && grace != null && grace.Elapsed.TotalSeconds >= 100;
            return ConnectionStates.DecideOperations(serviceBusy, connectCheckPending, retryTimer.Enabled,
                owned, stopping, force, exitRequested || powerSuspended, userStopped);
        }

#if CHEZHI_LICENSED
        // A modal confirmation pumps messages. Reserve the management slot
        // before showing it and recheck the context afterwards.
        private bool LicenseManagementContextValid()
        {
            return !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested &&
                !powerSuspended && !serviceBusy && !connectCheckPending &&
                !retryTimer.Enabled && !stopping && activeTask == null &&
                (running == null || Object.ReferenceEquals(running, completedProcess)) &&
                !licenseGate.Busy;
        }

        private async Task RecheckLicenseEvidenceAsync()
        {
            if (licenseManagementPending || serviceBusy || connectCheckPending || stopping ||
                exitRequested || powerSuspended) return;
            int licenseEpoch = taskGeneration;
            Process licenseProcess = running;
            bool activeSession = activeTask != null && licenseProcess != null &&
                !Object.ReferenceEquals(licenseProcess, completedProcess);
            bool attempted = await licenseGate.RenewIfDueAsync(activeSession || !authorizationLocked);
            if (IsDisposed || Disposing || resourcesDisposed || licenseEpoch != taskGeneration ||
                !Object.ReferenceEquals(running, licenseProcess) || licenseManagementPending || stopping ||
                (activeSession && userStopped) || exitRequested || powerSuspended || serviceBusy || connectCheckPending) return;

            if (licenseGate.Allowed)
            {
                if (attempted && authorizationLocked)
                {
                    // Unlock only after the gate has published fresh verified proof;
                    // do not reconnect automatically or restore a hidden window.
                    authorizationLocked = false;
                    Text = "澈知科技 - 校园网连接";
                    RefreshOperationPermissions();
                    SetStatus(licenseGate.Message, ToneOk);
                }
                return;
            }
            // An authoritative denial uses the graceful core stop flow.
            // Transport failure alone never stops a session.
            if (!authorizationLocked && licenseGate.RequiresReactivation)
                await HandleAuthorizationRejectionAsync();
            else if (attempted)
            {
                RefreshOperationPermissions();
                SetStatus(licenseGate.Message + (activeSession ? " 当前会话暂不强制中断；新连接需重新验证。" : ""), ToneWarn);
            }
        }

        // Own the presentation and management slot until the existing
        // verifier completes. No parallel activation or fresh network start.
        private async Task HandleAuthorizationRejectionAsync()
        {
            if (!licenseGate.RequiresReactivation || authorizationLocked || stopping ||
                serviceBusy || connectCheckPending || exitRequested || powerSuspended) return;
            if ((running != null && !Object.ReferenceEquals(running, completedProcess)) ||
                activeTask != null || retryTimer.Enabled)
            {
                // Cancel all scheduled starts before requesting graceful
                // logout. Do not force-kill or hide the stop/recovery UI.
                // The next evidence tick opens activation after cleanup.
                try { BeginStop(); SetStatus("授权已被拒绝，正在停止认证并清理连接；完成后请重新激活。", ToneWarn, true); }
                catch (Exception) { SetStatus("授权已被拒绝，停止请求未完成，请停止认证或恢复天翼。", ToneFail); }
                return;
            }
            await RunAuthorizationEntryAsync(false);
        }

        private async Task<bool> RunAuthorizationEntryAsync(bool checkSaved)
        {
            if (resourcesDisposed || IsDisposed || Disposing || exitRequested || powerSuspended || loadingCredentials ||
                serviceBusy || connectCheckPending || stopping || licenseManagementPending || licenseGate.Busy) return false;
            licenseManagementPending = true;
            authorizationLocked = true;
            retryTimer.Stop();
            if (running == null || Object.ReferenceEquals(running, completedProcess)) activeTask = null;
            tray.Visible = true;
            if (!Visible && !isSelfTest) ShowFromTray();
            Text = "澈知科技 - 正在核验授权";
            SetStatus(checkSaved ? "正在核验已保存的卡密，请稍候。" : "请完成软件授权，或返回主窗口恢复天翼。", ToneBusy, true);
            RefreshOperationPermissions();
            bool authorized = false;
            try
            {
                if (checkSaved)
                {
                    authorized = await licenseGate.VerifyAsync(this, false);
                    if (!authorized && licenseGate.CanRetrySavedVerification &&
                        !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested && !powerSuspended)
                    {
                        SetStatus("正在重新核验当前卡密，暂缓申请离线授权。", ToneBusy, true);
                        licenseGate.DeferFailedAutomaticLease();
                        authorized = await licenseGate.VerifyAsync(this, false, allowAutomaticLease: false);
                    }
                }
                if (!authorized && checkSaved && (licenseGate.CanRecheckExistingCard || licenseGate.CanRetrySavedVerification))
                {
                    licenseGate.ArmSavedCardStartupRecovery();
                    return false;
                }
                if (!authorized && !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested && !powerSuspended)
                    authorized = await licenseGate.VerifyAsync(this, true, true);
                // A failed attempt returns to the recovery shell. Never loop a modal prompt.
                if (!authorized && licenseGate.CanRecheckExistingCard)
                    licenseGate.ArmSavedCardStartupRecovery();
                return authorized && licenseGate.Allowed;
            }
            finally
            {
                licenseManagementPending = false;
                if (!resourcesDisposed && !IsDisposed && !Disposing)
                {
                    authorizationLocked = !authorized || !licenseGate.Allowed;
                    if (powerSuspended) authorizationLocked = true;
                    tray.Visible = true;
                    RefreshOperationPermissions();
                    if (!exitRequested)
                    {
                        Text = authorizationLocked ? "澈知科技 - 授权恢复" : "澈知科技 - 校园网连接";
                        SetStatus(authorizationLocked ? licenseGate.Message + (licenseGate.CanRecheckExistingCard || licenseGate.CanRetrySavedVerification ?
                            " 可重新核验当前卡密，或在“软件授权”中更换卡密。" :
                            " 仅可激活软件、恢复天翼、停止或退出。") : licenseGate.Message,
                            authorizationLocked ? ToneWarn : ToneOk);
                    }
                }
            }
        }

        private async Task ManageOfflineLicenseAsync(int action)
        {
            if (licenseManagementPending || !LicenseManagementContextValid()) return;
#if CHEZHI_LICENSED_TEST
            if (isSelfTest && licenseClickProbe != null) { licenseClickProbe("offline" + action); return; }
#endif
            licenseManagementPending = true;
            RefreshOperationPermissions();
            try { await licenseGate.ManageOfflineAsync(this, action); }
            finally
            {
                licenseManagementPending = false;
                RefreshOperationPermissions();
            }
        }

        private async Task ManageLicenseAsync(bool forget)
        {
            if (licenseManagementPending || !LicenseManagementContextValid()) return;
#if CHEZHI_LICENSED_TEST
            if (isSelfTest && licenseClickProbe != null) { licenseClickProbe(forget ? "forget" : "replace"); return; }
#endif
            licenseManagementPending = true;
            int generation = ++taskGeneration;
            RefreshOperationPermissions();
            try
            {
                string prompt = forget ? "仅清除本地卡密，不解绑服务器或删除设备密钥。确定？" :
                    licenseGate.Message + "\n\n是否输入或更换授权卡密？";
                if (DialogUI.Show(this, prompt, "软件授权", MessageBoxButtons.YesNo,
                    forget ? MessageBoxIcon.Warning : MessageBoxIcon.Information, confirm:forget ? "清除卡密" : "更换卡密") != DialogResult.Yes) return;
                if (generation != taskGeneration || !LicenseManagementContextValid()) return;
                SetStatus(forget ? "正在清除本机卡密…" : "正在核验新卡密…", ToneBusy,true);
                bool ok = forget ? await licenseGate.ForgetAsync() : await licenseGate.VerifyAsync(this, true, true);
                if (!resourcesDisposed && !IsDisposed && !Disposing && !exitRequested &&
                    !powerSuspended && generation == taskGeneration)
                {
                    authorizationLocked = forget ? (ok || authorizationLocked) : !licenseGate.Allowed;
                    Text = authorizationLocked ? "澈知科技 - 授权恢复" : "澈知科技 - 校园网连接";
                    SetStatus(licenseGate.Message, ok ? (forget ? ToneInfo : ToneOk) : ToneWarn);
                }
            }
            finally
            {
                licenseManagementPending = false;
                RefreshOperationPermissions();
            }
        }
#endif

        private void RefreshOperationPermissions()
        {
            if (IsDisposed || Disposing || resourcesDisposed) return;
            var rights = CurrentPermissions();
            connect.Enabled = rights.CanConnect;
            prepare.Enabled = restore.Enabled = rights.CanSwitch;
#if CHEZHI_LICENSED
            if (authorizationLocked)
            {
                connect.Text = licenseManagementPending ? "核验中…" :
                    (licenseGate.CanRecheckExistingCard || licenseGate.CanRetrySavedVerification ? "重新核验授权" : "激活软件");
                connect.Enabled = !licenseManagementPending && !licenseGate.Busy && !exitRequested && !powerSuspended &&
                    !serviceBusy && !connectCheckPending && !stopping;
                prepare.Enabled = false;
            }
            else if (connect.Text == "激活软件" || connect.Text == "核验中…" || connect.Text == "重新核验授权")
                connect.Text = running != null && !Object.ReferenceEquals(running, completedProcess) ? "运行中…" : "立即连接";
            if (licenseManagementPending || licenseGate.Busy)
            {
                connect.Enabled = false; prepare.Enabled = false;
            }
            if (trayLicenseActivate != null)
            {
                trayLicenseActivate.Text = licenseGate.CanRecheckExistingCard ? "重新核验授权" : "激活软件";
                trayLicenseActivate.Enabled = !licenseManagementPending && !licenseGate.Busy &&
                    !serviceBusy && !connectCheckPending && !stopping && !exitRequested && !powerSuspended;
            }
            bool manage = !licenseManagementPending && LicenseManagementContextValid();
            if (trayLicenseReplace != null) trayLicenseReplace.Enabled = manage;
            if (trayLicenseForget != null) trayLicenseForget.Enabled = manage;
#endif
            if (loadingCredentials) connect.Enabled = prepare.Enabled = false;
            stop.Enabled = rights.Stop != ConnectionStates.StopIntent.None;
            switch (rights.Stop)
            {
                case ConnectionStates.StopIntent.CancelConnection: stop.Text = "取消连接"; break;
                case ConnectionStates.StopIntent.CancelRetry: stop.Text = "取消重试"; break;
                case ConnectionStates.StopIntent.ForceCore: stop.Text = "强制结束"; break;
                default: stop.Text = rights.Phase == ConnectionStates.OperationPhase.Stopping ? "正在停止…" : "停止认证"; break;
            }
            StyleStopArmed(rights.Stop == ConnectionStates.StopIntent.ForceCore);
            SyncMainAction();
            if (trayStop != null) { trayStop.Enabled = stop.Enabled; trayStop.Text = stop.Text; }
            if (trayRecover != null) trayRecover.Enabled = rights.CanRecover;
            if (recoverEntry != null) recoverEntry.Enabled=rights.CanRecover;
#if CHEZHI_LICENSED
            if (refreshLicensePage != null && !resourcesDisposed && !IsDisposed && !Disposing)
                refreshLicensePage();
#endif
        }

        private void StyleStopArmed(bool armed)
        {
            stop.Tag = armed ? ButtonKind.DangerFilled : ButtonKind.Danger;
            var modern = stop as ModernButton;
            if (modern != null) modern.Kind = (ButtonKind)stop.Tag;
            else ApplyButtonLook(stop, (ButtonKind)stop.Tag);
        }

        // A11：环境检查（WMI，冷启动可达数秒）异步化——事件处理与启动检查共用
        private bool checkingBlocked;
        private readonly System.Threading.CancellationTokenSource idleCheckLifetime =
            new System.Threading.CancellationTokenSource();
        private Task<HandoffObservation> idleCheckWorker;
        private HandoffObservation lastIdleObservation;
        private Process pendingServiceChild;
        private ServiceJournal pendingServiceJournal;
        private bool pollingService;
        private Func<string> readServiceState = CurrentServiceState;
        internal static bool ShouldAutoConnectAtStartup(bool enabled, bool skipForThisLaunch)
        { return enabled && !skipForThisLaunch; }
    }
}
