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
            Color pillColor = DesktopTheme.ToneInfo;
            if (state.PillBusy) pillColor = DesktopTheme.ToneBusy;
            else if (a == ConnectionStates.AuthState.Authenticated || a == ConnectionStates.AuthState.AuthenticatedBySession)
                pillColor = state.Network == ConnectionStates.NetworkState.InternetAvailable ? DesktopTheme.ToneOk : DesktopTheme.ToneWarn;
            else if (a == ConnectionStates.AuthState.Failed) pillColor = DesktopTheme.ToneFail;
            else if (state.Handoff == ConnectionStates.HandoffState.Blocked || state.Handoff == ConnectionStates.HandoffState.PreparationRequired || state.Handoff == ConnectionStates.HandoffState.LaunchUnconfirmed) pillColor = DesktopTheme.ToneWarn;
            RefreshTray(); UpdateHotspotHealth();
            statusPill.UpdateStatus(state.PillText, pillColor);
            railState.Text=state.PillText;
            railIndicator.ForeColor=DesktopTheme.StatusInk(pillColor);
            string previousTitle=connectionTitle.Text;
            connectionTitle.Text=state.Auth==ConnectionStates.AuthState.Authenticated ?
                (state.Network==ConnectionStates.NetworkState.InternetAvailable ? "已认证 · 互联网可用" : "已认证 · 网络待确认") : state.PillText;
            RefreshHomeMessage();
            if (previousTitle!=connectionTitle.Text) QueueHomeLayout();
            connectionTitle.ForeColor=pillColor==DesktopTheme.ToneFail || pillColor==DesktopTheme.ToneWarn ? DesktopTheme.StatusInk(pillColor) : DesktopTheme.Ink;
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
            bool force = operations.Stopping && grace != null && grace.Elapsed.TotalSeconds >= WindowLifetime.StopGraceSeconds;
            return operations.Permissions(retryTimer.Enabled, owned, force);
        }

        private bool showingAuthorizationCommand;

        private void RefreshOperationPermissions()
        {
            if (IsDisposed || Disposing || resourcesDisposed) return;
            var rights = CurrentPermissions();
#if CHEZHI_LICENSED
            bool mayActivate = operations.Quiescent;
            bool recheck = licenseGate.CanRecheckExistingCard;
            var view = new OperationView(rights, loadingCredentials, authorizationLocked, licenseManagementPending,
                licenseGate.Busy, mayActivate, recheck || (authorizationLocked && licenseGate.CanRetrySavedVerification));
            if (trayLicenseActivate != null)
            {
                trayLicenseActivate.Text = recheck ? "重新核验授权" : "激活软件";
                trayLicenseActivate.Enabled = view.Activate;
            }
            bool manage = !licenseManagementPending && LicenseManagementContextValid();
            if (trayLicenseReplace != null) trayLicenseReplace.Enabled = manage;
            if (trayLicenseForget != null) trayLicenseForget.Enabled = manage;
#else
            var view = new OperationView(rights, loadingCredentials, locked: false, managing: false,
                verifying: false, mayActivate: false, canRecheck: false);
#endif
            if (view.AuthorizationCaption != null) connect.Text = view.AuthorizationCaption;
#if CHEZHI_LICENSED
            else if (licenseGate.Busy && operations.Cancelled && !operations.Checking && !view.Connect)
                connect.Text = "授权核验收尾中…";
#endif
            else if (showingAuthorizationCommand)
                connect.Text = running != null && !Object.ReferenceEquals(running, completedProcess) ? "运行中…" : "立即连接";
            showingAuthorizationCommand = view.AuthorizationCaption != null;
#if CHEZHI_LICENSED
            showingAuthorizationCommand |= licenseGate.Busy && operations.Cancelled && !operations.Checking && !view.Connect;
#endif
            connect.Enabled = view.Connect;
            prepare.Enabled = view.Prepare;
            restore.Enabled = view.Restore;
            stop.Enabled = view.Stop;
            stop.Text = view.StopCaption;
            StyleStopArmed(view.Force);
            SyncMainAction();
            RefreshAccount(); RefreshHomeMessage();
            if (trayConnect != null) { trayConnect.Enabled = connect.Enabled && !stop.Enabled; trayConnect.Text = connect.Text; }
            if (trayStop != null) { trayStop.Enabled = stop.Enabled; trayStop.Text = stop.Text; }
            bool review = rights.CanRecover || operations.CanReviewPending;
            if (trayRecover != null) trayRecover.Enabled = review;
            if (recoverEntry != null) recoverEntry.Enabled = review;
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
            else ButtonLayout.ApplyButtonLook(stop, (ButtonKind)stop.Tag);
        }
    }
}
