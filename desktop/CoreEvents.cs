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

        // 归档核心结构化事件（含畸形行防御：截断到 512 字符、环形上限 200 条）
        private string heartbeat, firstHeartbeat;
        private long heartbeatCount;
        private void ArchiveCoreEvent(string line)
        {
            if (String.IsNullOrEmpty(line)) return;
            if (line.Length > 512) line = line.Substring(0, 512);
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            if (line == heartbeat && coreEvents.Count != 0)
            {
                coreEvents[coreEvents.Count-1] = firstHeartbeat + " ~ " + stamp + " " + line + " ×" + (++heartbeatCount);
                return;
            }
            heartbeat = line == "network_online" || line == "network_unknown" || line == "network_required" ? line : null;
            firstHeartbeat = stamp; heartbeatCount = 1;
            coreEvents.Add(stamp + " " + line);
            if (coreEvents.Count > 200) coreEvents.RemoveRange(0, coreEvents.Count - 200);
        }

        private const string SessionOnlineMessage = "正在沿用已有校园网会话，本次未重新验证账号密码。";

        private void OnCoreStatus(Process sender, string token)
        {
            PostCoreStatus(sender, token, apply => apply());
        }

        private void PostCoreStatus(Process sender, string token, Action<Action> dispatch)
        {
            if (IsDisposed || !IsHandleCreated) return;
            int observedEpoch = networkEvidence.Epoch;
            long receivedAt = evidenceClock.ElapsedMilliseconds;
            Action apply = delegate {
                if (!Object.ReferenceEquals(running, sender) || Object.ReferenceEquals(completedProcess, sender)) return;
                // ParseCoreEvent already validated the PID, schema, event and code; token is allowlisted.
                ArchiveCoreEvent(token);
                if (token == "probe_ready")
                {
                    if (isSelfTest && offlineLifecycleProbe) offlineProbeReady = true;
                    return;
                }
                if (isSelfTest && offlineLifecycleProbe && stopping && token == "stop_accepted") offlineProbeStopAccepted = true;
                bool stopEvent = token == "stop_accepted" || token == "stop_channel_failed";
                if (stopEvent && !stopping) return;
                if ((stopping || userStopped || recovery.Terminal) && !stopEvent) return;
                // A previous adapter's queued probe must not demote the new session either.
                if ((token == "network_required" || token == "network_unknown" || token == "wait_network") &&
                    !networkEvidence.AcceptsProbe(observedEpoch, receivedAt, evidenceClock.ElapsedMilliseconds, powerSuspended)) return;
                if ((token == "network_online" || token == "online") &&
                    !networkEvidence.TryRecord(observedEpoch, receivedAt, evidenceClock.ElapsedMilliseconds, powerSuspended)) return;
                if (token == "core_failed")
                {
                    recovery.Fail(ConnectionStates.FailureKind.Runtime);
                    state.Failure = ConnectionStates.FailureKind.Runtime;
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    SetAuthState(ConnectionStates.AuthState.Failed, "认证核心运行中断，正在等待进程退出。", DesktopTheme.ToneFail);
                    return;
                }
                if (token == "network_retry_exhausted" || (token == "test_crash" && isSelfTest))
                {
                    wasOffline=true;
                    if(preferences.NotifyOffline && preferences.Reconnect && recovery.Attempts<ConnectionRecovery.Limit)
                        Notice("网络探测失败，等待认证进程退出后重试。",true);
                    recovery.Fail(ConnectionStates.FailureKind.Network);
                    state.Failure = ConnectionStates.FailureKind.Network;
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    SetAuthState(ConnectionStates.AuthState.Failed, "网络探测已耗尽，等待核心退出。", DesktopTheme.ToneWarn);
                    return;
                }
                if (token == "network_online")
                {
                    StartCounting(); ConfirmOnline();
                    if (measureFirstOnline) { MarkStage("首次可达"); measureFirstOnline = false; }
                    bool recovered = state.Network != ConnectionStates.NetworkState.InternetAvailable;
                    state.SetNetwork(ConnectionStates.NetworkState.InternetAvailable);
                    UpdateConnectionPill();
                    if (recovered && state.Auth == ConnectionStates.AuthState.Authenticated)
                        SetStatus("认证成功，互联网可达。", DesktopTheme.ToneOk);
                    else if (recovered && state.Auth == ConnectionStates.AuthState.AuthenticatedBySession)
                        SetStatus(SessionOnlineMessage, DesktopTheme.ToneOk);
                    else if (state.Auth == ConnectionStates.AuthState.WaitingForNetwork)
                        SetAuthState(ConnectionStates.AuthState.AuthenticatedBySession, SessionOnlineMessage, DesktopTheme.ToneOk);
                    return;
                }
                if (token == "network_required" || token == "network_unknown")
                {
                    if (token == "network_unknown" && (state.Auth == ConnectionStates.AuthState.Authenticated ||
                        state.Auth == ConnectionStates.AuthState.AuthenticatedBySession))
                    {
                        // An inconclusive probe does not revoke a successful authentication.
                        InvalidateNetworkEvidence("暂时无法确认互联网连接，正在自动复查。");
                        return;
                    }
                    if (token == "network_required") EndCounting();
                    state.SetNetwork(token == "network_required" ? ConnectionStates.NetworkState.AuthenticationRequired : ConnectionStates.NetworkState.Unknown);
                    if (state.Auth == ConnectionStates.AuthState.Authenticated || state.Auth == ConnectionStates.AuthState.AuthenticatedBySession)
                        SetAuthState(ConnectionStates.AuthState.WaitingForNetwork, "网络状态变化，等待重新确认。", DesktopTheme.ToneWarn, true);
                    UpdateConnectionPill();
                    return;
                }
                if (token == "auth_start")
                {
                    EndCounting();
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    var next = state.Auth == ConnectionStates.AuthState.Reauthenticating ||
                        state.Auth == ConnectionStates.AuthState.Authenticated || state.Auth == ConnectionStates.AuthState.AuthenticatedBySession
                        ? ConnectionStates.AuthState.Reauthenticating : ConnectionStates.AuthState.Authenticating;
                    SetAuthState(next, "正在认证……", DesktopTheme.ToneBusy, true);
                    return;
                }
                const string retryWaitPrefix = "auth_retry_wait:";
                if (token.StartsWith(retryWaitPrefix, StringComparison.Ordinal))
                {
                    SetStatus("暂未完成认证，预计 " + token.Substring(retryWaitPrefix.Length) + " 分钟后自动重试。", DesktopTheme.ToneWarn);
                    return;
                }
                if (token == "auth_ok")
                {
                    if (state.Auth != ConnectionStates.AuthState.Authenticating && state.Auth != ConnectionStates.AuthState.WaitingForNetwork &&
                        state.Auth != ConnectionStates.AuthState.Reauthenticating) return; // duplicate auth_ok cannot invalidate newer network evidence
                    connect.Text = "运行中…"; recovery.Progress();
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown); // authentication is not a reachability probe
                    SetAuthState(ConnectionStates.AuthState.Authenticated, "校园网认证成功，正在检测互联网连接。", DesktopTheme.ToneInfo);
                    MarkStage("认证成功");
                    SaveAfterAuth();
                }
                else if (token == "auth_failed")
                {
                    recovery.Progress(); recovery.Fail(ConnectionStates.FailureKind.Authentication);
                    state.Failure = ConnectionStates.FailureKind.Authentication;
                    state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    SetAuthState(ConnectionStates.AuthState.Failed, "认证失败（原因未知），请检查网络及账号状态。", DesktopTheme.ToneFail);
                }
                else if (token == "wait_network")
                {
                    EndCounting(); recovery.Progress(); state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                    SetAuthState(ConnectionStates.AuthState.WaitingForNetwork, "正在等待接入校园网……请确认电脑已连上校园网的 Wi-Fi 或网线。", DesktopTheme.ToneBusy, true);
                }
                else if (token == "online")
                {
                    StartCounting(); ConfirmOnline();
                    if (measureFirstOnline) { MarkStage("首次可达"); measureFirstOnline = false; }
                    recovery.Progress(); connect.Text = "运行中…";
                    state.SetNetwork(ConnectionStates.NetworkState.InternetAvailable);
                    UpdateConnectionPill();
                    if (state.Auth == ConnectionStates.AuthState.Authenticated)
                        SetStatus("网络已连通，本程序已完成认证。", DesktopTheme.ToneOk);
                    else
                        SetAuthState(ConnectionStates.AuthState.AuthenticatedBySession, SessionOnlineMessage, DesktopTheme.ToneOk);
                    // An existing internet connection does not validate the submitted credentials.
                }
                else if (token == "stop_accepted") SetAuthState(ConnectionStates.AuthState.LoggingOut, "正在退出认证，服务器登出结果待确认。", DesktopTheme.ToneWarn, true);
                else if (token == "stop_channel_failed") SetStatus("停止指令发送失败，可稍后点“强制结束”。", DesktopTheme.ToneFail);
            };
            try { BeginInvoke((Action)(() => dispatch(apply))); } catch (InvalidOperationException) { }
        }

        private void OnCoreExit(Process started)
        {
            if (!Object.ReferenceEquals(running, started) || Object.ReferenceEquals(completedProcess, started)) return;
            hideAfterStartup=false;
            completedProcess = started; EndCounting();
            timer.Stop(); stopping = false; connect.Text = "立即连接";
            int code = -1;
            try { code = started.ExitCode; } catch { }
            bool crashed = code != 0 && !recovery.AuthenticationFailed && !userStopped;
            state.TrySetCore(crashed ? ConnectionStates.CoreState.Crashed : ConnectionStates.CoreState.Exited);
            state.SetNetwork(ConnectionStates.NetworkState.Unknown);
            if (userStopped)
            {
                state.SetHandoff(ConnectionStates.HandoffState.None);
                SetAuthState(ConnectionStates.AuthState.Idle, "认证已停止。服务器会话状态待确认。", DesktopTheme.ToneInfo);
                activeTask = null;
            }
            else if (recovery.AuthenticationFailed)
            {
                if (preferences.NotifyFailed) Notice("认证失败，请检查校园网账号及网络状态。",true);
                SetAuthState(ConnectionStates.AuthState.Failed, "认证失败，进程已退出；服务器会话状态未知。", DesktopTheme.ToneFail);
                activeTask = null;
            }
            else
            {
                state.Failure = recovery.NetworkFailed ? ConnectionStates.FailureKind.Network : ConnectionStates.FailureKind.Runtime;
                SetAuthState(ConnectionStates.AuthState.Failed, (recovery.NetworkFailed ? "网络探测失败" : "认证核心运行中断") + "（退出码 " + code + "），服务器会话状态未知。", DesktopTheme.ToneFail);
                ScheduleAutoRetry();
            }
            RefreshOperationPermissions();
            if (closingAfterStop) { closingAfterStop = false; Close(); }
        }

        private void BeginStop()
        {
            if (serviceBusy) { SetStatus("正在进行系统服务切换，完成后才能停止或退出。", DesktopTheme.ToneWarn); return; }
            // Cancellation intent is independent of process existence and invalidates outstanding checks.
#if CHEZHI_LICENSED
            licenseGate.Invalidate();
#endif
            CancelConnectionWork();
            state.SetNetwork(ConnectionStates.NetworkState.Unknown); UpdateConnectionPill();
            if (running == null || running.HasExited)
            {
                RefreshOperationPermissions();
                state.SetHandoff(ConnectionStates.HandoffState.None);
                SetAuthState(ConnectionStates.AuthState.Idle, "已取消连接或重试。", DesktopTheme.ToneInfo);
                return;
            }
            if (stopping) return;
            stopping = true; grace = Stopwatch.StartNew(); RefreshOperationPermissions();
            state.TrySetCore(ConnectionStates.CoreState.Stopping);
            SetAuthState(ConnectionStates.AuthState.LoggingOut, "正在停止认证……", DesktopTheme.ToneWarn, true);
            timer.Start();
            SendStopAsync(running);
        }

        private async void SendStopAsync(Process target)
        {
            bool sent;
            try { sent = await Task.Run(() => RequestStop(target)); }
            catch { sent = false; }
            if (resourcesDisposed || IsDisposed || Disposing || !stopping ||
                !Object.ReferenceEquals(target, running) || !timer.Enabled) return;
            SetStatus(sent ? "正在停止认证，等待程序清理退出……" : "停止指令未收到确认，继续等待退出……", DesktopTheme.ToneWarn, true);
        }

        private void StopClicked(object sender, EventArgs e)
        {
            var intent = CurrentPermissions().Stop;
            if (intent == ConnectionStates.StopIntent.None) return;
            if (intent != ConnectionStates.StopIntent.ForceCore) { try { BeginStop(); } catch { SetStatus("停止请求发送失败，窗口将保持开启。", DesktopTheme.ToneFail); } return; }
            Process target = running;
            if (DialogUI.Show(this, "强制结束可能让服务器会话多保留一会儿，确定立即结束认证进程？", "强制结束", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, confirm:"强制结束") != DialogResult.Yes) return;
            try { if (stopping && target != null && Object.ReferenceEquals(running, target) && !target.HasExited) target.Kill(); }
            catch { SetStatus("结束失败，请保持窗口开启稍后再试。", DesktopTheme.ToneFail); }
        }
    }
}
