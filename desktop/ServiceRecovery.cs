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
        private readonly ServiceTransactionController services;
        private Func<string> readServiceState = CurrentServiceState;

        private void SetHandoff(ConnectionStates.HandoffState phase, string message, Color tone, bool pulse = false)
        {
            state.SetHandoff(phase); SetStatus(message, tone, pulse); UpdateConnectionPill();
        }
        private bool HandoffCancelled(int generation, bool connectionTask)
        {
            return IsDisposed || Disposing || resourcesDisposed ||
                !operations.IsCurrent(generation, connectionTask, activeTask != null);
        }
        // A stalled OS query must not hold the connection workflow indefinitely.
        // Keep its slot until it actually exits, and never reuse a late result.
        private readonly IdleEnvironmentMonitor handoffMonitor = new IdleEnvironmentMonitor();

        private async Task<HandoffObservation> ReadHandoffAsync(int generation, bool connectionTask, int timeoutMs = 8000)
        {
            if (HandoffCancelled(generation, connectionTask)) return null;
            var read = handoffMonitor.ReadAsync(observeHandoff, timeoutMs);
            var cancel = connectionTask ? operations.ObservationCancelled : null;
            if (cancel != null && await Task.WhenAny(read, cancel) != read) return null;
            var result = await read;
            if (HandoffCancelled(generation, connectionTask)) return null;
            if (result != null && result.Observation != null) return result.Observation;
            state.SetService(ConnectionStates.ServiceState.Unknown);
            string message = result == null ? "上次环境检查仍未结束，请稍后重试。" :
                result.TimedOut ? "检查天翼服务与进程超时，请稍后重试。" : "无法读取天翼环境，请稍后重试。";
            SetHandoff(ConnectionStates.HandoffState.Blocked, message, DesktopTheme.ToneWarn);
            return null;
        }

        private async Task<HandoffObservation> WaitForHandoffAsync(ConnectionStates.HandoffIntent intent, int generation, bool connectionTask)
        {
            var clock = Stopwatch.StartNew();
            while (!HandoffCancelled(generation, connectionTask))
            {
                int budget = Math.Max(1, 25000 - (int)clock.ElapsedMilliseconds);
                var observation = await ReadHandoffAsync(generation, connectionTask, Math.Min(budget, 8000));
                if (observation == null || HandoffCancelled(generation, connectionTask)) return null;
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
                    "剩余约 " + remaining + " 秒。", DesktopTheme.ToneBusy, true);
                var cancel = connectionTask ? operations.ObservationCancelled : null;
                var delay = Task.Delay(1000);
                if (cancel == null) await delay;
                else await Task.WhenAny(delay, cancel);
            }
            return null;
        }

        // A09：程序重启后识别未完成的服务切换，向用户提供"经授权的恢复选项"（不擅自操作服务）
        private async Task PromptPendingServiceRecovery()
        {
            try
            {
                int generation = operations.Generation;
                var journal = await ReadJournalAsync();
                if (HandoffCancelled(generation, false) || operations.ServiceBusy || operations.Checking || activeTask != null || journal == null) return;
                if (journal.Invalid)
                {
                    SetStatus("服务事务记录损坏，请手动核对天翼服务状态。", DesktopTheme.ToneWarn);
                    return;
                }
                if (journal.HasPending)
                {
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "上次服务事务未完成；请使用托盘菜单“核对遗留服务事务”。", DesktopTheme.ToneWarn);
                    return;
                }
                if (!journal.NeedsRecovery && !journal.Uncertain) return;
                string actual = await services.ReadStateAsync();
                if (HandoffCancelled(generation, false) || operations.ServiceBusy || operations.Checking || activeTask != null) return;
                if (actual == "Running")
                {
                    if (!operations.TryBeginStartupReconciliation(generation)) return;
                    try
                    {
                        RefreshOperationPermissions();
                        if (await services.WriteAsync(() => { journal.ReconcileRunning(); journal.VerifyCurrent(); }) &&
                            !HandoffCancelled(generation,false)) services.RememberJournal(journal);
                    }
                    finally
                    {
                        operations.FinishService(services.Pending);
                        if (services.Pending && !IsDisposed) SetStatus(services.PendingMessage, DesktopTheme.ToneWarn);
                        RefreshOperationPermissions();
                    }
                    return;
                }
                if (actual != "Stopped" || (!journal.NeedsRecovery && journal.StateBefore != "Running"))
                {
                    SetStatus("上次服务切换结果不确定，请手动核对当前服务状态。", DesktopTheme.ToneWarn);
                    return;
                }
                SetStatus("天翼后台服务已停止，存在尚未确认的恢复责任。", DesktopTheme.ToneWarn);
                if (DialogUI.Show(this, "检测到上次操作可能停止了原本运行的天翼服务。是否恢复？（需要管理员确认）",
                    "恢复天翼服务", MessageBoxButtons.YesNo, MessageBoxIcon.Question, confirm:"恢复服务") == DialogResult.Yes)
                    if (!HandoffCancelled(generation, false) && activeTask == null) await RunServiceAction(false);
            }
            catch { if (!IsDisposed) SetStatus(services.Pending ? services.PendingMessage :
                "无法读取服务恢复记录，请手动核对。", DesktopTheme.ToneWarn); }
        }

        private static string IdentityReasonText(string reason)
        {
            switch (reason)
            {
                case "path_unresolved": return "无法解析官方程序路径";
                case "service_missing": return "未找到后台服务";
                case "unquoted_service_path": return "服务路径含空格但未加引号，存在启动歧义；请使用官方安装程序修复";
                case "file_missing": return "文件不存在";
                case "signature_untrusted": return "签名信任验证失败";
                case "signature_certificate_time_invalid": return "天翼签名证书或时间戳不在有效期内（0x800B0101），请核对系统时间并向校园网运营方获取有效签名版本";
                case "signature_chain_untrusted": return "Windows 无法建立受信任的天翼签名证书链";
                case "signature_digest_mismatch": return "天翼文件内容与数字签名不匹配";
                case "publisher_not_allowlisted": return "发布者尚未确认";
                case "signature_unavailable": return "无法读取数字签名";
                default: return "身份检查异常";
            }
        }

        private async Task<bool> LaunchOfficialAsync(int generation)
        {
            if (HandoffCancelled(generation, false)) return false;
            SetHandoff(ConnectionStates.HandoffState.Launching, "正在定位并验证官方天翼客户端……", DesktopTheme.ToneBusy, true);
            string client = await services.ReadIdentityAsync(FindOfficialClient);
            string reason = await services.ReadIdentityAsync(() => ServiceIdentity.VerificationReason(client));
            if (HandoffCancelled(generation, false)) return false;
            if (reason != "verified")
            {
                SetHandoff(ConnectionStates.HandoffState.Blocked, "后台服务已检查，但无法自动启动天翼客户端（" + IdentityReasonText(reason) + "）。请从开始菜单手动启动。", DesktopTheme.ToneWarn);
                return false;
            }
            var observation = await ReadHandoffAsync(generation, false);
            if (observation == null || HandoffCancelled(generation, false)) return false;
            state.SetService(observation.Service);
            var decision = observation.Decide(ConnectionStates.HandoffIntent.Restore);
            if (decision == ConnectionStates.HandoffDecision.ExistingClient)
            { SetHandoff(ConnectionStates.HandoffState.OfficialRunning, HandoffMessage(decision), DesktopTheme.ToneInfo); return true; }
            if (decision != ConnectionStates.HandoffDecision.LaunchClient)
            { SetHandoff(ConnectionStates.HandoffState.Blocked, HandoffMessage(decision), DesktopTheme.ToneWarn); return false; }
            var info = new ProcessStartInfo { FileName = client, WorkingDirectory = Path.GetDirectoryName(client), UseShellExecute = true };
            using (Process child = await Task.Run(() => (bool)Invoke((Func<bool>)(() => !HandoffCancelled(generation, false)))
                ? Process.Start(info) : null))
            {
                if (child == null)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "未能启动官方客户端，请从开始菜单打开。", DesktopTheme.ToneWarn); return false; }
            }
            // Process.Start returning a handle does not prove the UI appeared.
            var launchClock = Stopwatch.StartNew();
            while (launchClock.Elapsed.TotalSeconds < 8 && !HandoffCancelled(generation, false))
            {
                await Task.Delay(500);
                var current = await ReadHandoffAsync(generation, false);
                if (current == null || HandoffCancelled(generation, false)) return false;
                state.SetService(current.Service);
                if (current.VisibleClient)
                {
                    SetHandoff(ConnectionStates.HandoffState.OfficialRunning, "已检测到经过身份验证的天翼窗口，请在官方客户端登录。", DesktopTheme.ToneOk);
                    return true;
                }
            }
            if (!HandoffCancelled(generation, false))
                SetHandoff(ConnectionStates.HandoffState.LaunchUnconfirmed,
                    "已发送启动请求，但尚未确认天翼窗口出现；请检查任务栏、托盘或开始菜单。", DesktopTheme.ToneWarn);
            return false;
        }

        private async Task<bool> RunServiceAction(bool forPrepare, bool fromConnect = false)
        {
            var rights = CurrentPermissions();
            if (operations.ExitRequested || (fromConnect ? !rights.CanPrepareForConnection : !rights.CanSwitch)) return false;
#if CHEZHI_LICENSED
            if (forPrepare && (authorizationLocked || licenseManagementPending || licenseGate.Busy)) return false;
#endif
            if (!operations.TryBeginService(fromConnect)) return false;
            if (!fromConnect) state.TrySetAuth(ConnectionStates.AuthState.Idle, "handoff request");
            int generation = operations.Generation;
            RefreshOperationPermissions();
            ServiceJournal journal = null;
            int? code = null;
            try
            {
                var initial = await ReadJournalAsync(fromConnect);
                if (HandoffCancelled(generation, fromConnect) || !JournalAllowsNewAction(initial)) return false;
#if CHEZHI_LICENSED
                if (forPrepare && (!await WaitForLicenseAsync(() => licenseGate.VerifyAsync(this, !fromConnect), fromConnect) || HandoffCancelled(generation, fromConnect)))
                {
                    if (!HandoffCancelled(generation, fromConnect)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message, DesktopTheme.ToneWarn);
                    return false;
                }
#endif
                var intent = forPrepare ? ConnectionStates.HandoffIntent.Prepare : ConnectionStates.HandoffIntent.Restore;
                SetHandoff(ConnectionStates.HandoffState.Checking, "正在检查天翼服务与进程……", DesktopTheme.ToneBusy, true);
                var observation = await WaitForHandoffAsync(intent, generation, fromConnect);
                if (observation == null || HandoffCancelled(generation, fromConnect)) return false;
                var decision = observation.Decide(intent);
                if (decision == ConnectionStates.HandoffDecision.Ready)
                { SetHandoff(ConnectionStates.HandoffState.Ready, "天翼客户端已退出，后台服务无需停止，可以连接。", DesktopTheme.ToneOk); return true; }
                if (decision == ConnectionStates.HandoffDecision.ExistingClient)
                { SetHandoff(ConnectionStates.HandoffState.OfficialRunning, HandoffMessage(decision), DesktopTheme.ToneInfo); return true; }
                if (decision == ConnectionStates.HandoffDecision.LaunchClient)
                {
                    if (DialogUI.Show(this, "无需切换后台服务，是否打开官方天翼客户端？", "恢复天翼",
                        MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                    { SetHandoff(ConnectionStates.HandoffState.None, "已取消打开天翼客户端。", DesktopTheme.ToneInfo); return false; }
                    return await LaunchOfficialAsync(generation);
                }
                if (decision != ConnectionStates.HandoffDecision.NeedStopService && decision != ConnectionStates.HandoffDecision.NeedStartService)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, HandoffMessage(decision), DesktopTheme.ToneWarn); return false; }
                string instructions = forPrepare
                    ? "天翼客户端已退出，但后台服务仍运行。请确认已断开天翼并关闭移动热点。继续将请求管理员权限停止后台服务。" +
                        (fromConnect ? " 准备成功后将自动继续本次认证。" : "")
                    : "请确认已停止澈知认证并关闭移动热点。继续将请求管理员权限启动天翼后台服务，然后打开官方客户端。";
                if (DialogUI.Show(this, instructions, forPrepare ? "准备连接" : "恢复天翼",
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                { SetHandoff(ConnectionStates.HandoffState.None, "已取消服务切换。", DesktopTheme.ToneInfo); return false; }
                observation = await ReadHandoffAsync(generation, fromConnect);
                if (observation == null || HandoffCancelled(generation, fromConnect)) return false;
                state.SetService(observation.Service);
                if (observation.Decide(intent) != decision)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "确认期间天翼状态发生变化，未执行切换，请重试。", DesktopTheme.ToneWarn); return false; }
                string before = observation.Service == ConnectionStates.ServiceState.Running ? "Running" : "Stopped";
                journal = await ReadJournalAsync(fromConnect);
                if (HandoffCancelled(generation, fromConnect) || journal == null) return false;
                if (journal.Invalid)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "服务事务记录损坏，需先人工核对，未执行切换。", DesktopTheme.ToneWarn); return false; }
                BootEvidence boot = await services.ReadBootAsync(fromConnect ? operations.ObservationCancelled : null);
                if (HandoffCancelled(generation, fromConnect)) return false;
                if (boot == null)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "无法读取 Windows 启动代次，未执行服务切换。", DesktopTheme.ToneWarn); return false; }
#if CHEZHI_LICENSED
                if (forPrepare && (!await WaitForLicenseAsync(() => licenseGate.VerifyAsync(this, false), fromConnect) || HandoffCancelled(generation, fromConnect)))
                {
                    if (!HandoffCancelled(generation, fromConnect)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message, DesktopTheme.ToneWarn);
                    return false;
                }
                // Re-observe after the asynchronous license exchange.
                if (forPrepare)
                {
                    bool validated = await WaitForLicenseAsync(licenseGate.VerifyServiceAuthorizationAsync, fromConnect);
                    if (HandoffCancelled(generation, fromConnect)) return false;
                    if (!validated)
                    {
                        SetHandoff(ConnectionStates.HandoffState.Blocked,
                            "切换天翼服务需要当前卡密的有效离线授权。请联网核验并保存当前卡密后重试。", DesktopTheme.ToneWarn);
                        return false;
                    }
                    observation = await ReadHandoffAsync(generation, fromConnect);
                    if (observation == null || HandoffCancelled(generation, fromConnect) || observation.Decide(intent) != decision || !licenseGate.Allowed)
                        return false;
                }
#endif
                if (!operations.BeginMutation(generation)) return false;
                RefreshOperationPermissions();
                if (!await services.BeginAsync(journal,forPrepare,before,boot))
                {
                    if (!IsDisposed) SetStatus(services.PendingMessage, DesktopTheme.ToneWarn);
                    return false;
                }
                if (HandoffCancelled(generation, fromConnect)
#if CHEZHI_LICENSED
                    || (forPrepare && !licenseGate.Allowed)
#endif
                    )
                {
                    if (!await services.CancelBeforeLaunchAsync(journal) && !IsDisposed)
                        SetStatus(services.PendingMessage, DesktopTheme.ToneWarn);
                    return false;
                }
                state.SetService(ConnectionStates.ServiceState.Transitioning);
                SetHandoff(forPrepare ? ConnectionStates.HandoffState.Preparing : ConnectionStates.HandoffState.Restoring, "请处理 Windows 管理员确认。等待 30 秒后将转入后台核对。", DesktopTheme.ToneBusy, true);
                string arguments = forPrepare ? "--admin-prepare" : "--admin-restore";
#if CHEZHI_LICENSED
                if (forPrepare)
                {
                    using (var identity = WindowsIdentity.GetCurrent())
                        arguments += " " + journal.OperationId + " " + identity.User.Value;
                }
#endif
                var info = new ProcessStartInfo { FileName = Application.ExecutablePath, Arguments = arguments, UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                var launchClock = Stopwatch.StartNew();
                bool launched = await services.LaunchAsync(() => {
                    Func<bool> current = () => !HandoffCancelled(generation, fromConnect)
#if CHEZHI_LICENSED
                        && (!forPrepare || licenseGate.Allowed)
#endif
                        ;
                    if (!(bool)Invoke(current) || launchClock.ElapsedMilliseconds >= ServiceTransactionController.LaunchTimeoutMs)
                        throw new OperationCanceledException();
                    return Process.Start(info);
                }, journal);
                if (!launched)
                {
                    state.SetService(ConnectionStates.ServiceState.Unknown);
                    if (!IsDisposed && !Disposing) SetHandoff(ConnectionStates.HandoffState.Blocked,
                        services.Pending ? services.PendingMessage : "已取消管理员操作，未执行服务切换。", DesktopTheme.ToneWarn);
                    return false;
                }
                SetStatus("正在等待服务操作完成，最多等待 60 秒，随后核对服务状态。", DesktopTheme.ToneBusy);
                var outcome = await services.ObserveAsync(true);
                if (outcome == null || outcome.State == null)
                {
                    if (!IsDisposed && !Disposing) SetHandoff(ConnectionStates.HandoffState.Blocked,
                        services.PendingMessage, DesktopTheme.ToneWarn);
                    return false;
                }
                code = outcome.Code;
                string actual = outcome.State;
                if (HandoffCancelled(generation, fromConnect)) return false;
                state.SetService(ServiceProcessMonitor.MapServiceState(actual));
                bool expected = forPrepare ? actual == "Stopped" || actual == "NotInstalled" : actual == "Running";
                if (journal.HasConfirmedOutcome && expected)
                {
                    if (forPrepare)
                    { SetHandoff(ConnectionStates.HandoffState.Ready, "准备完成，可以连接校园网。", DesktopTheme.ToneOk); return true; }
                    return await LaunchOfficialAsync(generation);
                }
                string failure = code == 0 || code == 10 ? "服务操作返回成功，但事务结果或实际状态未得到确认，请核对后重新选择操作。" : ServiceError(code ?? 25);
                if (code == 21)
                {
                    string reason = await services.ReadIdentityAsync(ServiceVerificationReason);
                    if (HandoffCancelled(generation, fromConnect)) return false;
                    failure += " 当前只读检查：" + IdentityReasonText(reason) + "。";
                }
                SetHandoff(ConnectionStates.HandoffState.Blocked, failure, DesktopTheme.ToneWarn);
                return false;
            }
            catch (OperationCanceledException)
            {
                if (!HandoffCancelled(generation, fromConnect)) ReportServiceReadTimeout(generation);
                return false;
            }
            catch (System.TimeoutException) { ReportServiceReadTimeout(generation); return false; }
            catch (Win32Exception e)
            {
                state.SetService(ConnectionStates.ServiceState.Unknown);
                if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, e.NativeErrorCode == 1223 ? "已取消管理员授权。" : "无法启动管理员操作或官方客户端，请重试。", DesktopTheme.ToneWarn);
                return false;
            }
            catch
            {
                state.SetService(ConnectionStates.ServiceState.Unknown);
                if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, "操作结果未知，请检查服务状态。", DesktopTheme.ToneWarn);
                return false;
            }
            finally
            {
                services.ReviewUnlaunchedJournal();
                operations.FinishService(services.Pending);
                if (services.ReviewRequired && !IsDisposed && !Disposing)
                    SetHandoff(ConnectionStates.HandoffState.Blocked, services.PendingMessage, DesktopTheme.ToneWarn);
                if (!operations.ServiceBusy && !IsDisposed && !Disposing && !operations.ExitRequested && generation != operations.Generation && !(fromConnect && operations.Cancelled))
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "系统状态已变化，服务操作后续步骤已取消；请重新检查。", DesktopTheme.ToneWarn);
                RefreshOperationPermissions();
            }
        }

        private async Task PollTimedOutServiceAsync()
        {
            if (!services.Pending || services.ReviewRequired || IsDisposed || Disposing ||
                operations.Service != OperationCoordinator.ServicePhase.Pending) return;
            try
            {
                var outcome = await services.ObserveAsync(false);
                if (IsDisposed || Disposing) return;
                if (outcome == null || outcome.State == null)
                {
                    if (services.ReviewRequired)
                        SetHandoff(ConnectionStates.HandoffState.Blocked, services.PendingMessage, DesktopTheme.ToneWarn);
                    else if (!services.Pending)
                        SetStatus("事务写入已结束，请重新核对服务状态。未自动执行后续操作。", DesktopTheme.ToneInfo);
                    return;
                }
                var actual = outcome.State;
                state.SetService(ServiceProcessMonitor.MapServiceState(actual));
                SetHandoff(ConnectionStates.HandoffState.Blocked,
                    "超时服务操作已结束（" + actual + "），请重新选择准备、连接或恢复；不会自动继续。", DesktopTheme.ToneWarn);
            }
            catch
            {
                if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, "服务操作结果仍无法确认；已保留事务记录。", DesktopTheme.ToneWarn);
                return;
            }
            finally
            {
                if (!services.Pending && !IsDisposed && !Disposing)
                {
                    operations.FinishService(false);
                    RefreshOperationPermissions();
                }
            }
        }
    }
}
