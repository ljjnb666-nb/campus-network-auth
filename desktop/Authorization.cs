#if CHEZHI_LICENSED
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static partial class Program
{
    internal sealed partial class MainWindow
    {
        // A modal confirmation pumps messages. Reserve the management slot
        // before showing it and recheck the context afterwards.
        private bool LicenseManagementContextValid()
        {
            return !resourcesDisposed && !IsDisposed && !Disposing && !operations.ExitRequested &&
                !operations.Suspended && !operations.ServiceBusy && !operations.Checking &&
                !retryTimer.Enabled && !operations.Stopping && activeTask == null &&
                (running == null || Object.ReferenceEquals(running, completedProcess)) &&
                !licenseGate.Busy;
        }

        private readonly LicenseReview licenseReview = new LicenseReview();

        private async Task RecheckLicenseEvidenceAsync()
        {
            int epoch = operations.Generation;
            Process process = running;
            bool activeSession = activeTask != null && process != null &&
                !Object.ReferenceEquals(process, completedProcess);
            bool locked = authorizationLocked;
            Func<bool> current = () => !IsDisposed && !Disposing && !resourcesDisposed &&
                epoch == operations.Generation && Object.ReferenceEquals(running, process) &&
                locked == authorizationLocked && !licenseManagementPending && !operations.Stopping &&
                !(activeSession && operations.Cancelled) && !operations.ExitRequested && !operations.Suspended &&
                !operations.ServiceBusy && !operations.Checking;
            var action = await licenseReview.CheckAsync(activeSession, locked,
                licenseGate.RenewIfDueAsync, current, () => licenseGate.Access);
            if (!current()) return;
            switch (action)
            {
                case LicenseReview.Action.Unlock:
                    // Never reconnect automatically or reopen a hidden window.
                    if (!licenseGate.Allowed) return;
                    licenseManagement.Reviewed(licenseGate.Allowed);
                    Text = "澈知科技 - 校园网连接";
                    RefreshOperationPermissions();
                    SetStatus(licenseGate.Message, DesktopTheme.ToneOk);
                    break;
                case LicenseReview.Action.Reject:
                    await HandleAuthorizationRejectionAsync();
                    break;
                case LicenseReview.Action.Warn:
                    RefreshOperationPermissions();
                    SetStatus(licenseGate.Message + (activeSession ? " 当前会话暂不强制中断；新连接需重新验证。" : ""), DesktopTheme.ToneWarn);
                    break;
            }
        }

        // Own the presentation and management slot until the existing
        // verifier completes. No parallel activation or fresh network start.
        private async Task HandleAuthorizationRejectionAsync()
        {
            if (!licenseGate.RequiresReactivation || authorizationLocked || operations.Stopping ||
                operations.ServiceBusy || operations.Checking || operations.ExitRequested || operations.Suspended) return;
            if ((running != null && !Object.ReferenceEquals(running, completedProcess)) ||
                activeTask != null || retryTimer.Enabled)
            {
                // Cancel all scheduled starts before requesting graceful
                // logout. Do not force-kill or hide the stop/recovery UI.
                // The next evidence tick opens activation after cleanup.
                try { BeginStop(); SetStatus("授权已被拒绝，正在停止认证并清理连接；完成后请重新激活。", DesktopTheme.ToneWarn, true); }
                catch (Exception) { SetStatus("授权已被拒绝，停止请求未完成，请停止认证或恢复天翼。", DesktopTheme.ToneFail); }
                return;
            }
            await RunAuthorizationEntryAsync(false);
        }

        private async Task<bool> RunAuthorizationEntryAsync(bool checkSaved)
        {
            if (resourcesDisposed || IsDisposed || Disposing || operations.ExitRequested || operations.Suspended || loadingCredentials ||
                operations.ServiceBusy || operations.Checking || operations.Stopping || licenseManagementPending || licenseGate.Busy) return false;
            licenseManagement.Begin(entry: true);
            bool authorized = false;
            try
            {
                retryTimer.Stop();
                if (running == null || Object.ReferenceEquals(running, completedProcess)) activeTask = null;
                tray.Visible = true;
                if (!Visible && !isSelfTest) ShowFromTray();
                Text = "澈知科技 - 正在核验授权";
                SetStatus(checkSaved ? "正在核验已保存的卡密，请稍候。" : "请完成软件授权，或返回主窗口恢复天翼。", DesktopTheme.ToneBusy, true);
                RefreshOperationPermissions();
                authorized = await licenseManagement.VerifyAsync(checkSaved, licenseGate,
                    () => !resourcesDisposed && !IsDisposed && !Disposing && !operations.ExitRequested && !operations.Suspended,
                    mode => {
                        if (mode == LicenseManagement.Verification.RetryWithoutLease)
                            SetStatus("正在重新核验当前卡密，暂缓申请离线授权。", DesktopTheme.ToneBusy, true);
                        bool interactive = mode == LicenseManagement.Verification.Interactive;
                        return licenseGate.VerifyAsync(this, interactive, interactive,
                            allowAutomaticLease: mode != LicenseManagement.Verification.RetryWithoutLease);
                    });
                return authorized && licenseGate.Allowed;
            }
            finally
            {
                licenseManagement.End();
                if (!resourcesDisposed && !IsDisposed && !Disposing)
                {
                    licenseManagement.Reviewed(authorized && licenseGate.Allowed && !operations.Suspended);
                    tray.Visible = true;
                    RefreshOperationPermissions();
                    if (!operations.ExitRequested)
                    {
                        Text = authorizationLocked ? "澈知科技 - 授权恢复" : "澈知科技 - 校园网连接";
                        SetStatus(authorizationLocked ? licenseGate.Message + (licenseGate.CanRecheckExistingCard || licenseGate.CanRetrySavedVerification ?
                            " 可重新核验当前卡密，或在“软件授权”中更换卡密。" :
                            " 仅可激活软件、恢复天翼、停止或退出。") : licenseGate.Message,
                            authorizationLocked ? DesktopTheme.ToneWarn : DesktopTheme.ToneOk);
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
            licenseManagement.Begin();
            try
            {
                RefreshOperationPermissions();
                await licenseGate.ManageOfflineAsync(this, action);
            }
            finally
            {
                licenseManagement.End();
                RefreshOperationPermissions();
            }
        }

        private async Task ManageLicenseAsync(bool forget)
        {
            if (licenseManagementPending || !LicenseManagementContextValid()) return;
#if CHEZHI_LICENSED_TEST
            if (isSelfTest && licenseClickProbe != null) { licenseClickProbe(forget ? "forget" : "replace"); return; }
#endif
            licenseManagement.Begin();
            try
            {
                int generation = operations.Advance();
                RefreshOperationPermissions();
                string prompt = forget ? "仅清除本地卡密，不解绑服务器或删除设备密钥。确定？" :
                    licenseGate.Message + "\n\n是否输入或更换授权卡密？";
                if (DialogUI.Show(this, prompt, "软件授权", MessageBoxButtons.YesNo,
                    forget ? MessageBoxIcon.Warning : MessageBoxIcon.Information, confirm:forget ? "清除卡密" : "更换卡密") != DialogResult.Yes) return;
                if (generation != operations.Generation || !LicenseManagementContextValid()) return;
                SetStatus(forget ? "正在清除本机卡密…" : "正在核验新卡密…", DesktopTheme.ToneBusy,true);
                bool ok = forget ? await licenseGate.ForgetAsync() : await licenseGate.VerifyAsync(this, true, true);
                if (!resourcesDisposed && !IsDisposed && !Disposing && !operations.ExitRequested &&
                    !operations.Suspended && generation == operations.Generation)
                {
                    licenseManagement.Changed(forget, ok, licenseGate.Allowed);
                    Text = authorizationLocked ? "澈知科技 - 授权恢复" : "澈知科技 - 校园网连接";
                    SetStatus(licenseGate.Message, ok ? (forget ? DesktopTheme.ToneInfo : DesktopTheme.ToneOk) : DesktopTheme.ToneWarn);
                }
            }
            finally
            {
                licenseManagement.End();
                RefreshOperationPermissions();
            }
        }
    }
}
#endif
