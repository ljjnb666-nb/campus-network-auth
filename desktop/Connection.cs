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
        internal static bool ShouldAutoConnectAtStartup(bool enabled, bool skipForThisLaunch)
        { return WindowLifetime.AllowStartup(enabled, skipForThisLaunch); }

        private async void RunStartupChecksAsync()
        {
            int generation = taskGeneration;
            await RunPreConnectCheckAsync(false);
            if (!HandoffCancelled(generation, false) && !connectCheckPending && !serviceBusy && activeTask == null)
                await PromptPendingServiceRecovery();
            if (resourcesDisposed || HandoffCancelled(generation, false)) return;
#if CHEZHI_LICENSED
            if (authorizationLocked || licenseManagementPending || !licenseGate.Allowed) return;
#endif
            if (ShouldAutoConnectAtStartup(preferences.AutoConnect, skipStartupAutoConnect) && loadedCredential && loadedAtChange == credentialChanges && remember.Checked && !isSelfTest &&
                !HandoffCancelled(generation,false) && !connectCheckPending && !serviceBusy && activeTask==null &&
                !userStopped && connect.Enabled && Visible)
                await ConnectCommandAsync();
        }
        private bool CanShowIdleEnvironmentStatus()
        {
#if CHEZHI_LICENSED
            return !authorizationLocked && !licenseManagementPending;
#else
            return true;
#endif
        }

        private readonly IdleEnvironmentMonitor idleMonitor = new IdleEnvironmentMonitor();

        private bool presentingIdleResult;
        private bool CanReadIdleEnvironment()
        {
            return !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested &&
                !powerSuspended && !serviceBusy && !connectCheckPending && !retryTimer.Enabled &&
                activeTask == null && (running == null || Object.ReferenceEquals(running, completedProcess)) &&
                CanShowIdleEnvironmentStatus();
        }

        private async Task RunPreConnectCheckAsync(bool showMessage, bool quiet = false)
        {
            if (presentingIdleResult || !CanReadIdleEnvironment() || idleMonitor.Busy) return;
            int generation = taskGeneration;
            int observationEpoch = networkEvidence.Epoch;
            try
            {
                var result = await idleMonitor.ReadAsync(observeHandoff);
                if (result == null || generation != taskGeneration || observationEpoch != networkEvidence.Epoch ||
                    !CanReadIdleEnvironment()) return;
                presentingIdleResult = true;
                if (result.TimedOut)
                {
                    SetStatus("环境状态检查超时，请稍后重试。", DesktopTheme.ToneWarn);
                    return;
                }
                var observation = result.Observation;
                if (observation == null)
                {
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "环境状态检查失败，请稍后重试。", DesktopTheme.ToneWarn);
                    return;
                }
                state.SetService(observation.Service);
                bool changed = idleMonitor.Remember(observation);
                if (quiet && (!changed || state.Auth != ConnectionStates.AuthState.Idle)) return;
                if (!JournalAllowsNewAction()) return;
                var decision = observation.Decide(ConnectionStates.HandoffIntent.Connect);
                if (observation.VisibleClient && observation.Service == ConnectionStates.ServiceState.Running)
                {
                    SetHandoff(ConnectionStates.HandoffState.OfficialRunning, "检测到官方天翼窗口；当前认证状态未确认。", DesktopTheme.ToneInfo);
                    return;
                }
                if (decision != ConnectionStates.HandoffDecision.Ready)
                {
                    string blocked = HandoffMessage(decision);
                    SetHandoff(decision == ConnectionStates.HandoffDecision.NeedStopService ?
                        ConnectionStates.HandoffState.PreparationRequired : ConnectionStates.HandoffState.Blocked, blocked, DesktopTheme.ToneWarn);
                    if (showMessage) DialogUI.Show(this, blocked, "暂不能连接", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else if (!showMessage)
                {
                    string ready = loadedCredential ? "已载入保存的账号，点击“立即连接”即可。" :
                        "输入校园网账号和密码，点击“立即连接”即可。";
                    SetHandoff(ConnectionStates.HandoffState.Ready, credentialLoadError ?? ready,
                        credentialLoadError == null ? DesktopTheme.ToneInfo : DesktopTheme.ToneWarn);
                }
            }
            catch
            {
                if (generation == taskGeneration && observationEpoch == networkEvidence.Epoch && CanReadIdleEnvironment())
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "环境状态检查失败，请稍后重试。", DesktopTheme.ToneWarn);
            }
            finally { presentingIdleResult = false; }
        }

        private async void ConnectClicked(object sender, EventArgs e)
        {
            await ConnectCommandAsync();
        }

        private readonly Stopwatch connectionClock = new Stopwatch();
        private bool measureFirstOnline;
        private void MarkStage(string phase)
        {
            if (connectionClock.IsRunning)
                ArchiveCoreEvent("连接耗时 +" + connectionClock.ElapsedMilliseconds + " ms  " + phase);
        }

        private async Task ConnectCommandAsync()
        {
#if CHEZHI_LICENSED
            if (loadingCredentials) return;
            if (authorizationLocked) { await RunAuthorizationEntryAsync(true); return; }
#endif
            if (!CurrentPermissions().CanConnect) return;
#if CHEZHI_LICENSED
            if (licenseManagementPending || licenseGate.Busy) { SetStatus("授权操作正在进行，请稍后。", DesktopTheme.ToneWarn); return; }
#endif
            string invalid = ValidateAuthInput(account.Text, password.Text, channel.SelectedIndex + 1);
            if (invalid != null) { SetStatus(invalid, DesktopTheme.ToneWarn); return; }
            retryTimer.Stop();
            taskGeneration++;
            activeTask = new AuthTask(account.Text, password.Text, channel.SelectedIndex + 1, remember.Checked);
            userStopped = false; rememberRevoked = false; recovery.BeginConnection();
            await CheckAndStartAsync(taskGeneration);
        }

        private async Task RecoverInterruptedJournalAsync()
        {
            if (isSelfTest || !CurrentPermissions().CanRecover || activeTask != null) return;
            int generation = ++taskGeneration;
            serviceBusy = true; RefreshOperationPermissions();
            try
            {
                var journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
                if (journal.Invalid || !journal.HasPending)
                {
                    SetStatus(journal.Invalid ? "事务记录损坏，不能自动修复；请导出诊断。" : "没有未完成的服务事务。", DesktopTheme.ToneInfo);
                    return;
                }
                BootEvidence boot = await Task.Run((Func<BootEvidence>)ReadBootEvidence);
                string actual = await Task.Run(readServiceState);
                if (HandoffCancelled(generation, false)) return;
                if (boot == null || !journal.CanResolveAfterRestart(boot.Ticks, boot.Sequence, actual))
                {
                    SetHandoff(ConnectionStates.HandoffState.Blocked, journal.BootTicks == 0 || journal.BootSequence == 0 ?
                        "旧事务缺少启动代次证据，请导出诊断并人工核对；不能自动解除。" :
                        "尚未确认完整重启或服务仍未稳定。请先保存工作，通过 Windows 的重启功能重启后再核对。", DesktopTheme.ToneWarn);
                    return;
                }
                if (DialogUI.Show(this, "已检测到新的 Windows 启动代次，当前天翼服务状态为 " + actual +
                    "。是否将上次事务记录为结果未知的中断？不会启动/停止服务或自动连接；若服务原本运行，将保留恢复责任。",
                    "核对遗留事务", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                BootEvidence latestBoot = await Task.Run((Func<BootEvidence>)ReadBootEvidence);
                string latestState = await Task.Run(readServiceState);
                if (HandoffCancelled(generation, false)) return;
                if (latestBoot == null || latestBoot.Ticks != boot.Ticks || latestBoot.Sequence != boot.Sequence || latestState != actual)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "核对期间状态变化，未修改记录。", DesktopTheme.ToneWarn); return; }
                journal.ResolveAfterRestart(latestBoot.Ticks, latestBoot.Sequence, latestState);
                state.SetService(MapServiceState(latestState));
                SetHandoff(ConnectionStates.HandoffState.None, "遗留事务已记录为中断；请重新选择连接或恢复，未自动执行任何网络操作。", DesktopTheme.ToneInfo);
            }
            catch { if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, "遗留事务核对失败，记录保持原状，请导出诊断。", DesktopTheme.ToneWarn); }
            finally
            {
                serviceBusy = false;
                RefreshOperationPermissions();
            }
        }

        private bool JournalAllowsNewAction()
        {
            if (isSelfTest) return true;
            var journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
            if (!journal.Invalid && !journal.HasPending) return true;
            SetHandoff(ConnectionStates.HandoffState.Blocked,
                journal.Invalid ? "服务事务记录损坏，请先核对诊断。" :
                "存在上次尚未确认的服务操作；请使用托盘菜单“核对遗留服务事务”。", DesktopTheme.ToneWarn);
            return false;
        }

        private async Task CheckAndStartAsync(int generation)
        {
            if (activeTask == null || userStopped || serviceBusy || exitRequested || powerSuspended || connectCheckPending) return;
            if (!JournalAllowsNewAction())
            {
                activeTask = null; retryTimer.Stop();
                state.TrySetAuth(ConnectionStates.AuthState.Idle, "unresolved journal");
                UpdateConnectionPill();
                RefreshOperationPermissions();
                return;
            }
            bool automaticRetry = recovery.Attempts > 0;
            connectionClock.Restart();
            measureFirstOnline = true;
            MarkStage("开始");
            connectCheckPending = true;
            RefreshOperationPermissions();
            state.TrySetAuth(ConnectionStates.AuthState.Idle, "new preflight");
            SetHandoff(ConnectionStates.HandoffState.Checking, "正在检查天翼服务和残留进程……", DesktopTheme.ToneInfo, true);
            bool ready = false;
            try
            {
#if CHEZHI_UPDATE_INSTALL && !CHEZHI_PUBLIC_FIRST_INSTALL
                if (!isSelfTest && !automaticRetry)
                {
                    await RefreshReleaseOfferAsync();
                    if (HandoffCancelled(generation, true)) return;
                    string required = releasePolicy.RequiredVersion(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Stopwatch.GetTimestamp());
                    if (required != null)
                    {
                        SetHandoff(ConnectionStates.HandoffState.Blocked, "当前版本低于发布要求。请从托盘检查更新，安装 " + required + " 或更高版本后再连接。", DesktopTheme.ToneWarn);
                        return;
                    }
                }
#endif
#if CHEZHI_LICENSED
                SetStatus("正在核验软件授权…", DesktopTheme.ToneBusy, true);
                MarkStage("授权核验");
                if (!await licenseGate.VerifyAsync(this, !automaticRetry) || HandoffCancelled(generation, true))
                {
                    if (!HandoffCancelled(generation, true)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message, DesktopTheme.ToneWarn);
                    return;
                }
#endif
                MarkStage("环境检查");
                SetStatus("正在检查天翼服务和残留进程…", DesktopTheme.ToneBusy, true);
                var observation = await WaitForHandoffAsync(ConnectionStates.HandoffIntent.Connect, generation, true);
                if (observation == null || HandoffCancelled(generation, true)) return;
                var decision = observation.Decide(ConnectionStates.HandoffIntent.Connect);
                if (decision == ConnectionStates.HandoffDecision.NeedStopService && !automaticRetry)
                {
                    SetHandoff(ConnectionStates.HandoffState.PreparationRequired, HandoffMessage(decision), DesktopTheme.ToneWarn);
                    MarkStage("请求切换服务");
                    if (!await RunServiceAction(true, true) || HandoffCancelled(generation, true)) return;
                    observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                    if (HandoffCancelled(generation, true)) return;
                    state.SetService(observation.Service);
                    decision = observation.Decide(ConnectionStates.HandoffIntent.Connect);
                }
                if (decision != ConnectionStates.HandoffDecision.Ready)
                {
                    SetHandoff(decision == ConnectionStates.HandoffDecision.NeedStopService ?
                        ConnectionStates.HandoffState.PreparationRequired : ConnectionStates.HandoffState.Blocked, HandoffMessage(decision), DesktopTheme.ToneWarn);
                    return;
                }
                if (HandoffCancelled(generation, true)) return;
#if CHEZHI_LICENSED
                SetStatus("启动前正在复核授权和网络环境…", DesktopTheme.ToneBusy, true);
                MarkStage("启动前复核");
                // Handoff may have interrupted connectivity. Revalidate
                // before launching; never treat a prior grant as offline permission.
                if (!await licenseGate.VerifyAsync(this, false) || HandoffCancelled(generation, true))
                {
                    if (!HandoffCancelled(generation, true)) SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message + " 可使用恢复天翼功能。", DesktopTheme.ToneWarn);
                    return;
                }
#endif
#if CHEZHI_LICENSED
                // Authorization awaited network I/O after the previous
                // observation. Re-observe local handoff before launch.
                observation = await Task.Run((Func<HandoffObservation>)ObserveHandoff);
                if (HandoffCancelled(generation, true)) return;
                if (observation.Decide(ConnectionStates.HandoffIntent.Connect) != ConnectionStates.HandoffDecision.Ready || !licenseGate.Allowed)
                {
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "授权或天翼环境已变化，请重新检查；可恢复天翼。", DesktopTheme.ToneWarn);
                    return;
                }
#endif
                // Keep preflight ownership until the synchronous launch has returned.
                state.SetHandoff(ConnectionStates.HandoffState.None);
                MarkStage("启动认证核心");
                StartAuthProcess(isSelfTest && offlineLifecycleProbe ? "--ephemeral-probe" : "--ephemeral-auth");
                ready = true;
            }
            catch
            {
                if (isSelfTest) throw;
                if (!HandoffCancelled(generation, true)) SetHandoff(ConnectionStates.HandoffState.Blocked, "无法检查天翼环境，请稍后重试。", DesktopTheme.ToneWarn);
            }
            finally
            {
                connectCheckPending = false;
                if (!IsDisposed && !Disposing)
                {
                    if (!ready || HandoffCancelled(generation, true)) activeTask = null;
                    RefreshOperationPermissions();
                }
            }
        }

        // The actual process always uses the immutable, user-authorized task snapshot.
        private void StartAuthProcess(string mode = "--ephemeral-auth")
        {
            if (activeTask == null || userStopped || serviceBusy || exitRequested || powerSuspended) return;
#if CHEZHI_LICENSED
            if (mode == "--ephemeral-auth" && (authorizationLocked || !licenseGate.Allowed)) throw new InvalidOperationException(LicenseRequiredMessage);
#endif
            if (isSelfTest && mode == "--ephemeral-auth") throw new InvalidOperationException("Offline test cannot authenticate.");
            if (running != null && !Object.ReferenceEquals(running, completedProcess)) return;
            try
            {
                if (running != null) { DisposeCoreProcess(running); running = null; }
                completedProcess = null; EndCounting(); heartbeat = null;
                stopping = false; closingAfterStop = false; savedAfterAuth = false;
                recovery.BeginRun();
                offlineProbeReady = false; offlineProbeStopAccepted = false; lastCoreReadersDrained = false;
                stop.Text = "停止认证"; StyleStopArmed(false); timer.Stop();
#if CHEZHI_LICENSED
                running = LaunchCore(mode, activeTask.Username, activeTask.Password, activeTask.Channel, OnCoreStatus,
                    licenseAdmission: delegate { return !authorizationLocked && licenseGate.Allowed && !userStopped && !exitRequested && !powerSuspended; });
#else
                running = LaunchCore(mode, activeTask.Username, activeTask.Password, activeTask.Channel, OnCoreStatus);
#endif
                password.UseSystemPasswordChar = true; reveal.Text = "显示";
                connect.Text = "连接中…"; RefreshOperationPermissions();
                networkEvidence.Reset();
                state.SetCore(ConnectionStates.CoreState.Running);
                state.SetNetwork(ConnectionStates.NetworkState.Unknown);
                SetAuthState(ConnectionStates.AuthState.Authenticating, "正在连接校园网……", DesktopTheme.ToneBusy, true);
                Process started = running;
                int completionQueued = 0;
                Action complete = delegate {
                    if (System.Threading.Interlocked.Exchange(ref completionQueued, 1) != 0) return;
                    Task.Run(delegate {
                        // WaitForExit() drains asynchronous output before queuing the terminal event.
                        bool drained = false;
                        try { started.WaitForExit(); drained = DrainCoreReaders(started, 5000); } catch { }
                        if (!IsDisposed && IsHandleCreated) try {
                            BeginInvoke((Action)delegate { if (!Object.ReferenceEquals(running, started) || Object.ReferenceEquals(completedProcess, started)) return; lastCoreReadersDrained = drained; if (!drained) recovery.IncompleteOutput(); OnCoreExit(started); });
                        } catch (InvalidOperationException) { }
                    });
                };
                started.Exited += delegate { complete(); };
                if (started.HasExited) complete();
            }
            catch (Exception ex)
            {
                activeTask = null; state.SetCore(ConnectionStates.CoreState.Exited);
                state.Failure = ConnectionStates.FailureKind.Runtime;
                SetAuthState(ConnectionStates.AuthState.Failed, ex is ArgumentException ? ex.Message : "启动认证失败，请重试。", DesktopTheme.ToneFail);
                SetStatus(ex is ArgumentException ? ex.Message : "启动认证失败，请重试。", DesktopTheme.ToneFail);
                connect.Text = "立即连接"; RefreshOperationPermissions();
            }
        }

        // Only an explicit network probe exhaustion event permits automatic recovery.
        // Unknown failures, rejected credentials and arbitrary crashes require manual action.
        private void ScheduleAutoRetry()
        {
            var plan = recovery.Schedule(preferences.Reconnect, activeTask != null, userStopped || exitRequested || stopping, powerSuspended);
            if (plan == ConnectionRecovery.Plan.Stop) { activeTask = null; return; }
            if (plan == ConnectionRecovery.Plan.WaitForResume)
            {
                SetAuthState(ConnectionStates.AuthState.RetryScheduled, "系统休眠期间网络连接中断，唤醒后将自动重试。", DesktopTheme.ToneWarn);
                return;
            }
            ArmAutoRetry();
        }

        private void ArmAutoRetry()
        {
            int delay = recovery.DelayMilliseconds;
            if (delay == 0) { retryTimer.Stop(); activeTask = null; return; }
            retryTimer.Stop(); retryTimer.Interval = delay; retryTimer.Start();
            RefreshOperationPermissions();
            SetAuthState(ConnectionStates.AuthState.RetryScheduled, "网络连接中断，" + (delay / 1000) + " 秒后自动重试（第 " + recovery.Attempts + "/" + ConnectionRecovery.Limit + " 次）。", DesktopTheme.ToneWarn, true);
        }
    }
}
