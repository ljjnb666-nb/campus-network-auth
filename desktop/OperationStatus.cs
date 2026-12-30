using System;
using System.Drawing;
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
    }
}
