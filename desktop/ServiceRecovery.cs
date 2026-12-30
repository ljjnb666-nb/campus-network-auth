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
        private Process pendingServiceChild;
        private ServiceJournal pendingServiceJournal;
        private bool pollingService;
        private Func<string> readServiceState = CurrentServiceState;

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
                    "剩余约 " + remaining + " 秒。", DesktopTheme.ToneBusy, true);
                await Task.Delay(1000);
            }
            return null;
        }

        // A09：程序重启后识别未完成的服务切换，向用户提供"经授权的恢复选项"（不擅自操作服务）
        private async Task PromptPendingServiceRecovery()
        {
            try
            {
                int generation = taskGeneration;
                var journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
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
                string actual = await Task.Run((Func<string>)CurrentServiceState);
                if (HandoffCancelled(generation, false) || serviceBusy || connectCheckPending || activeTask != null) return;
                if (actual == "Running") { journal.ReconcileRunning(); return; }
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
            catch { if (!IsDisposed) SetStatus("无法读取服务恢复记录，请手动核对。", DesktopTheme.ToneWarn); }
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
            string client = await Task.Run((Func<string>)FindOfficialClient);
            string reason = await Task.Run(() => ServiceIdentity.VerificationReason(client));
            if (HandoffCancelled(generation, false)) return false;
            if (reason != "verified")
            {
                SetHandoff(ConnectionStates.HandoffState.Blocked, "后台服务已检查，但无法自动启动天翼客户端（" + IdentityReasonText(reason) + "）。请从开始菜单手动启动。", DesktopTheme.ToneWarn);
                return false;
            }
            var observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
            if (HandoffCancelled(generation, false)) return false;
            state.SetService(observation.Service);
            var decision = observation.Decide(ConnectionStates.HandoffIntent.Restore);
            if (decision == ConnectionStates.HandoffDecision.ExistingClient)
            { SetHandoff(ConnectionStates.HandoffState.OfficialRunning, HandoffMessage(decision), DesktopTheme.ToneInfo); return true; }
            if (decision != ConnectionStates.HandoffDecision.LaunchClient)
            { SetHandoff(ConnectionStates.HandoffState.Blocked, HandoffMessage(decision), DesktopTheme.ToneWarn); return false; }
            using (Process child = Process.Start(new ProcessStartInfo { FileName = client, WorkingDirectory = Path.GetDirectoryName(client), UseShellExecute = true }))
            {
                if (child == null)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "未能启动官方客户端，请从开始菜单打开。", DesktopTheme.ToneWarn); return false; }
            }
            // Process.Start returning a handle does not prove the UI appeared.
            var launchClock = Stopwatch.StartNew();
            while (launchClock.Elapsed.TotalSeconds < 8 && !HandoffCancelled(generation, false))
            {
                await Task.Delay(500);
                var current = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                if (HandoffCancelled(generation, false)) return false;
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
            if (exitRequested || (fromConnect ? !rights.CanPrepareForConnection : !rights.CanSwitch)) return false;
#if CHEZHI_LICENSED
            if (forPrepare && (authorizationLocked || licenseManagementPending || licenseGate.Busy)) return false;
#endif
            if (!fromConnect) { taskGeneration++; state.TrySetAuth(ConnectionStates.AuthState.Idle, "handoff request"); }
            if (!JournalAllowsNewAction()) return false;
            int generation = taskGeneration;
            serviceBusy = true; RefreshOperationPermissions();
            ServiceJournal journal = null;
            bool started = false;
            int? code = null;
            try
            {
#if CHEZHI_LICENSED
                if (forPrepare && (!await licenseGate.VerifyAsync(this, !fromConnect) || HandoffCancelled(generation, fromConnect)))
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
                observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                if (HandoffCancelled(generation, fromConnect)) return false;
                state.SetService(observation.Service);
                if (observation.Decide(intent) != decision)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "确认期间天翼状态发生变化，未执行切换，请重试。", DesktopTheme.ToneWarn); return false; }
                string before = observation.Service == ConnectionStates.ServiceState.Running ? "Running" : "Stopped";
                journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
                if (journal.Invalid)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "服务事务记录损坏，需先人工核对，未执行切换。", DesktopTheme.ToneWarn); return false; }
                BootEvidence boot = await Task.Run((Func<BootEvidence>)ReadBootEvidence);
                if (HandoffCancelled(generation, fromConnect)) return false;
                if (boot == null)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "无法读取 Windows 启动代次，未执行服务切换。", DesktopTheme.ToneWarn); return false; }
#if CHEZHI_LICENSED
                if (forPrepare && (!await licenseGate.VerifyAsync(this, false) || HandoffCancelled(generation, fromConnect)))
                {
                    if (!HandoffCancelled(generation, fromConnect)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message, DesktopTheme.ToneWarn);
                    return false;
                }
                // Re-observe after the asynchronous license exchange.
                if (forPrepare)
                {
                    bool validated = await licenseGate.VerifyServiceAuthorizationAsync();
                    if (HandoffCancelled(generation, fromConnect)) return false;
                    if (!validated)
                    {
                        SetHandoff(ConnectionStates.HandoffState.Blocked,
                            "切换天翼服务需要当前卡密的有效离线授权。请联网核验并保存当前卡密后重试。", DesktopTheme.ToneWarn);
                        return false;
                    }
                    observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                    if (HandoffCancelled(generation, fromConnect) || observation.Decide(intent) != decision || !licenseGate.Allowed)
                        return false;
                }
#endif
                journal.Begin(forPrepare ? "prepare" : "restore", before, boot.Ticks, boot.Sequence);
                state.SetService(ConnectionStates.ServiceState.Transitioning);
                SetHandoff(forPrepare ? ConnectionStates.HandoffState.Preparing : ConnectionStates.HandoffState.Restoring, "请在弹出的管理员确认窗口中操作……", DesktopTheme.ToneBusy, true);
                string arguments = forPrepare ? "--admin-prepare" : "--admin-restore";
#if CHEZHI_LICENSED
                if (forPrepare)
                {
                    using (var identity = WindowsIdentity.GetCurrent())
                        arguments += " " + journal.OperationId + " " + identity.User.Value;
                }
#endif
                var info = new ProcessStartInfo { FileName = Application.ExecutablePath, Arguments = arguments, UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
                Process child = Process.Start(info);
                if (child == null) throw new InvalidOperationException();
                started = true;
                bool keepForPolling = false;
                string actual = null;
                try
                {
                    bool exited = await Task.Run(() => child.WaitForExit(60000));
                    if (!exited)
                    {
                        keepForPolling = true;
                        if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked,
                            "服务操作超时，结果待确认。已取消后续自动连接或启动，程序将继续只读检查。", DesktopTheme.ToneWarn);
                        return false;
                    }
                    code = child.ExitCode;
                    string observed = await Task.Run(readServiceState);
                    if (MapServiceState(observed) == ConnectionStates.ServiceState.Unknown || MapServiceState(observed) == ConnectionStates.ServiceState.Transitioning)
                    {
                        keepForPolling = true;
                        if (!IsDisposed && !Disposing) SetHandoff(ConnectionStates.HandoffState.Blocked, "服务操作已退出，但实际服务状态仍待确认；不会自动继续。", DesktopTheme.ToneWarn);
                        return false;
                    }
                    journal.Complete(code, observed, false);
                    actual = observed;
                }
                catch
                {
                    keepForPolling = true;
                    throw;
                }
                finally
                {
                    // The window may have been disposed while awaiting the process or SCM.
                    // Leave the journal pending for recovery, but never orphan a process handle.
                    if (keepForPolling && !resourcesDisposed && !IsDisposed && !Disposing)
                    {
                        pendingServiceChild = child;
                        pendingServiceJournal = journal;
                    }
                    else child.Dispose();
                }
                if (HandoffCancelled(generation, fromConnect)) return false;
                state.SetService(MapServiceState(actual));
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
                    string reason = await Task.Run((Func<string>)ServiceVerificationReason);
                    if (HandoffCancelled(generation, fromConnect)) return false;
                    failure += " 当前只读检查：" + IdentityReasonText(reason) + "。";
                }
                SetHandoff(ConnectionStates.HandoffState.Blocked, failure, DesktopTheme.ToneWarn);
                return false;
            }
            catch (Win32Exception e)
            {
                if (!started && journal != null && journal.HasPending && e.NativeErrorCode == 1223)
                    try { journal.Complete(null, "unknown", true); } catch { }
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
                serviceBusy = pendingServiceChild != null;
                if (!serviceBusy && !IsDisposed && !Disposing && !exitRequested && generation != taskGeneration)
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "系统状态已变化，服务操作后续步骤已取消；请重新检查。", DesktopTheme.ToneWarn);
                RefreshOperationPermissions();
            }
        }

        private async Task PollTimedOutServiceAsync()
        {
            if (pollingService || pendingServiceChild == null || IsDisposed || Disposing) return;
            Process child = pendingServiceChild;
            pollingService = true;
            try
            {
                if (!child.HasExited) return;
                int code = child.ExitCode;
                string actual = await Task.Run(readServiceState);
                if (IsDisposed || Disposing) return;
                // A terminated helper is not proof that an SCM transition has settled.
                var observed = MapServiceState(actual);
                if (observed == ConnectionStates.ServiceState.Unknown || observed == ConnectionStates.ServiceState.Transitioning) return;
                pendingServiceJournal.Complete(code, actual, false);
                state.SetService(MapServiceState(actual));
                SetHandoff(ConnectionStates.HandoffState.Blocked,
                    "超时服务操作已结束（" + actual + "），请重新选择准备、连接或恢复；不会自动继续。", DesktopTheme.ToneWarn);
            }
            catch
            {
                if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, "服务操作结果仍无法确认；已保留事务记录。", DesktopTheme.ToneWarn);
                return;
            }
            finally { pollingService = false; }
            if (!IsDisposed && !Disposing && Object.ReferenceEquals(pendingServiceChild, child))
            {
                pendingServiceChild = null; pendingServiceJournal = null; child.Dispose();
                serviceBusy = false; RefreshOperationPermissions();
            }
        }
    }
}
