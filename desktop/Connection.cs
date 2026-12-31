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
    internal sealed partial class MainWindow : IConnectionSteps
    {
        internal static bool ShouldAutoConnectAtStartup(bool enabled, bool skipForThisLaunch)
        { return WindowLifetime.AllowStartup(enabled, skipForThisLaunch); }

        private async void RunStartupChecksAsync()
        {
            int generation = operations.Generation;
            await RunPreConnectCheckAsync(false);
            if (!HandoffCancelled(generation, false) && !operations.Checking && !operations.ServiceBusy && activeTask == null)
                await PromptPendingServiceRecovery();
            if (resourcesDisposed || isSelfTest) return;
            if (!preferences.AutoConnect)
            {
                if (preferences.QuietStart && !HandoffCancelled(generation,false) && !operations.ServiceBusy &&
                    tray.Visible && !operations.Checking && credentialLoadError==null &&
                    state.Handoff==ConnectionStates.HandoffState.Ready
#if CHEZHI_LICENSED
                    && !authorizationLocked
#endif
                    ) HideToTray();
                return;
            }
            startupNote = skipStartupAutoConnect ? "本次启动已跳过自动连接。" :
                HandoffCancelled(generation, false) || operations.Cancelled ? "启动期间操作已变化，未自动连接。" :
#if CHEZHI_LICENSED
                authorizationLocked || licenseManagementPending || !licenseGate.Allowed ? "授权尚未就绪，请核验后手动连接。" :
#endif
                !loadedCredential ? credentialLoadError ?? "未保存账号，请前往校园网账号页。" :
                loadedAtChange != credentialChanges || !remember.Checked ? "启动时账号已编辑，请手动连接。" :
                operations.Checking || operations.ServiceBusy || activeTask!=null || !connect.Enabled ? "已有操作进行中。" :
                !Visible ? "窗口已收起，请打开后手动连接。" : null;
            if (startupNote == null)
            {
                startupNote = "已发起自动连接。";
                await ConnectCommandAsync(true);
            }
            else if (activeTask == null && !operations.ServiceBusy && !operations.ExitRequested && !operations.Suspended)
                SetStatus("未自动连接 · " + startupNote, DesktopTheme.ToneWarn);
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
            return !resourcesDisposed && !IsDisposed && !Disposing && !operations.ExitRequested &&
                !operations.Suspended && !operations.ServiceBusy && !operations.Checking && !retryTimer.Enabled &&
                activeTask == null && (running == null || Object.ReferenceEquals(running, completedProcess)) &&
                CanShowIdleEnvironmentStatus();
        }

        private async Task RunPreConnectCheckAsync(bool showMessage, bool quiet = false)
        {
            if (presentingIdleResult || !CanReadIdleEnvironment() || idleMonitor.Busy) return;
            int generation = operations.Generation;
            int observationEpoch = networkEvidence.Epoch;
            try
            {
                var result = await idleMonitor.ReadAsync(observeHandoff);
                if (result == null || generation != operations.Generation || observationEpoch != networkEvidence.Epoch ||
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
                var journal = await ReadJournalAsync();
                if (generation != operations.Generation || observationEpoch != networkEvidence.Epoch ||
                    !CanReadIdleEnvironment() || !JournalAllowsNewAction(journal)) return;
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
                if (generation == operations.Generation && observationEpoch == networkEvidence.Epoch && CanReadIdleEnvironment())
                    SetHandoff(ConnectionStates.HandoffState.Blocked, "环境状态检查失败，请稍后重试。", DesktopTheme.ToneWarn);
            }
            finally { presentingIdleResult = false; }
        }

        private async void ConnectClicked(object sender, EventArgs e)
        {
            await ConnectCommandAsync();
        }

        private Task<T> MeasureConnectionStep<T>(SessionDiagnostics.Stage phase, Func<Task<T>> work)
        {
            int generation = operations.Generation;
            return diagnostics.MeasureAsync(phase, work, () => generation == operations.Generation && !resourcesDisposed);
        }

        private async Task ConnectCommandAsync(bool startup=false)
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
            if (!connection.TryBegin(new AuthTask(account.Text, password.Text, channel.SelectedIndex + 1, remember.Checked))) return;
            hideAfterStartup=startup && preferences.QuietStart;
            notices.BeginConnection();
            rememberRevoked = false;
            await CheckAndStartAsync(operations.Generation);
        }

        private async Task RecoverInterruptedJournalAsync()
        {
            if (isSelfTest || activeTask != null) return;
            if (operations.CanReviewPending && !services.ReviewRequired)
            {
                await PollTimedOutServiceAsync();
                if (!IsDisposed && operations.CanReviewPending)
                    SetStatus(services.PendingMessage, DesktopTheme.ToneWarn);
                return;
            }
            if (services.ReviewRequired)
            {
                if (!operations.TryBeginReview()) return;
            }
            else if (!CurrentPermissions().CanRecover || !operations.TryBeginService(false)) return;
            int generation = operations.Generation;
            RefreshOperationPermissions();
            try
            {
                var journal = await ReadJournalAsync();
                if (HandoffCancelled(generation, false)) return;
                services.RememberJournal(journal);
                if (services.ReviewRequired && !journal.Invalid)
                {
                    var observed = await services.ReadStateAsync();
                    if (HandoffCancelled(generation,false)) return;
                    journal = await ReadJournalAsync();
                    if (HandoffCancelled(generation,false)) return;
                    if (await services.ReviewAsync(journal,observed))
                    {
                        if (HandoffCancelled(generation,false)) return;
                        state.SetService(ServiceProcessMonitor.MapServiceState(observed));
                        SetHandoff(ConnectionStates.HandoffState.None, "已核对服务和事务记录，未自动连接或切换服务。", DesktopTheme.ToneInfo);
                        return;
                    }
                    if (HandoffCancelled(generation,false)) return;
                    if (!journal.HasPending || !services.ReviewRequired)
                    {
                        SetStatus(services.PendingMessage, DesktopTheme.ToneWarn);
                        return;
                    }
                }
                if (journal.Invalid || !journal.HasPending)
                {
                    SetStatus(journal.Invalid ? "事务记录损坏，不能自动修复；请导出诊断。" : "没有未完成的服务事务。", DesktopTheme.ToneInfo);
                    return;
                }
                BootEvidence boot = await services.ReadBootAsync();
                string actual = await services.ReadStateAsync();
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
                BootEvidence latestBoot = await services.ReadBootAsync();
                string latestState = await services.ReadStateAsync();
                if (HandoffCancelled(generation, false)) return;
                if (latestBoot == null || latestBoot.Ticks != boot.Ticks || latestBoot.Sequence != boot.Sequence || latestState != actual)
                { SetHandoff(ConnectionStates.HandoffState.Blocked, "核对期间状态变化，未修改记录。", DesktopTheme.ToneWarn); return; }
                if (!operations.BeginMutation(generation)) return;
                if (!await services.WriteAsync(() => journal.ResolveAfterRestart(latestBoot.Ticks, latestBoot.Sequence, latestState)))
                {
                    if (!IsDisposed) SetStatus(services.PendingMessage, DesktopTheme.ToneWarn);
                    return;
                }
                if (HandoffCancelled(generation, false)) return;
                if (services.ReviewRequired && !await services.ReviewAsync(journal,latestState))
                {
                    SetStatus(services.PendingMessage, DesktopTheme.ToneWarn);
                    return;
                }
                services.RememberJournal(journal);
                state.SetService(ServiceProcessMonitor.MapServiceState(latestState));
                SetHandoff(ConnectionStates.HandoffState.None, "遗留事务已记录为中断；请重新选择连接或恢复，未自动执行任何网络操作。", DesktopTheme.ToneInfo);
            }
            catch (System.TimeoutException) { ReportServiceReadTimeout(generation); }
            catch { if (!IsDisposed) SetHandoff(ConnectionStates.HandoffState.Blocked, "遗留事务核对失败，记录保持原状，请导出诊断。", DesktopTheme.ToneWarn); }
            finally
            {
                operations.FinishService(services.Pending);
                RefreshOperationPermissions();
            }
        }

        private async Task<ServiceJournal> ReadJournalAsync(bool forConnection = false)
        {
            if (isSelfTest) return null;
            int generation = operations.Generation;
            var journal = await services.ReadJournalAsync(forConnection ? operations.ObservationCancelled : null);
            if (generation == operations.Generation && !operations.ServiceBusy) services.RememberJournal(journal);
            return journal;
        }

        private void ReportServiceReadTimeout(int generation)
        {
            if (!HandoffCancelled(generation, false))
                SetHandoff(ConnectionStates.HandoffState.Blocked,
                    "系统查询超过 5 秒或上次查询尚未结束，本次操作已停止。请稍后核对服务状态。", DesktopTheme.ToneWarn);
        }

        private bool JournalAllowsNewAction(ServiceJournal journal)
        {
            if (isSelfTest) return true;
            if (!journal.Invalid && !journal.HasPending) return true;
            SetHandoff(ConnectionStates.HandoffState.Blocked,
                journal.Invalid ? "服务事务记录损坏，请先核对诊断。" :
                "存在上次尚未确认的服务操作；请使用托盘菜单“核对遗留服务事务”。", DesktopTheme.ToneWarn);
            return false;
        }

        // Only detached, read-only observations may return before their worker.
        // Launch, licensing and service mutation retain ownership until settled.

        private async Task CheckAndStartAsync(int generation, bool automaticAttempt=false)
        {
            if (HandoffCancelled(generation, true) || !operations.TryBeginCheck(generation)) return;
            bool ready = false;
            try
            {
                bool automaticRetry = recovery.Checking;
                diagnostics.BeginAttempt(automaticRetry && automaticAttempt);
                lastNetworkChange=-1;
                diagnostics.MarkStage("开始");
                RefreshOperationPermissions();
                state.TrySetAuth(ConnectionStates.AuthState.Idle, "new preflight");
                SetHandoff(ConnectionStates.HandoffState.Checking, "正在检查天翼服务和残留进程……", DesktopTheme.ToneInfo, true);
                var journal = await ReadJournalAsync(true);
                if (HandoffCancelled(generation, true) || !JournalAllowsNewAction(journal)) return;
                ready = await ConnectionPreflight.RunAsync(this, generation, automaticRetry);
            }
            catch (OperationCanceledException) { if (!HandoffCancelled(generation, true)) SetStatus("连接检查已取消。", DesktopTheme.ToneWarn); }
            catch (System.TimeoutException) { ReportServiceReadTimeout(generation); }
            catch
            {
                if (isSelfTest) throw;
                if (!HandoffCancelled(generation, true)) SetHandoff(ConnectionStates.HandoffState.Blocked, "无法检查天翼环境，请稍后重试。", DesktopTheme.ToneWarn);
            }
            finally
            {
                operations.EndCheck();
                if (!IsDisposed && !Disposing)
                {
                    if (!ready || HandoffCancelled(generation, true))
                    {
                        connection.Release();
                        if (recovery.Checking) recovery.Cancel();
                    }
                    RefreshOperationPermissions();
                    if (operations.ExitRequested && running == null && operations.Cancelled) Close();
                }
            }
        }

        bool IConnectionSteps.Cancelled(int generation) { return HandoffCancelled(generation, true); }

#if CHEZHI_UPDATE_INSTALL && !CHEZHI_PUBLIC_FIRST_INSTALL
        async Task<bool> IConnectionSteps.CheckUpdateAsync(int generation)
        {
            if (isSelfTest) return true;
            var refresh = updateChecks.RefreshAsync();
            var cancelled = operations.ObservationCancelled;
            if (cancelled != null && await Task.WhenAny(refresh, cancelled) != refresh) return false;
            await refresh;
            if (HandoffCancelled(generation, true)) return false;
            string required = updateChecks.RequiredVersion;
            if (required == null) return true;
            SetHandoff(ConnectionStates.HandoffState.Blocked, "当前版本低于发布要求。请从托盘检查更新，安装 " + required + " 或更高版本后再连接。", DesktopTheme.ToneWarn);
            return false;
        }
#endif
#if CHEZHI_LICENSED
        private Task<bool> WaitForLicenseAsync(Func<Task<bool>> verify, bool fromConnection)
        {
            var cancel = fromConnection ? operations.ObservationCancelled : null;
            if (cancel != null && cancel.IsCompleted) return Task.FromResult(false);
            return ConnectionPreflight.WaitForVerificationAsync(verify(), cancel, RefreshOperationPermissions);
        }

        Task<bool> IConnectionSteps.VerifyAsync(bool final, bool interactive)
        {
            SetStatus(final ? "启动前正在复核授权和网络环境…" : "正在核验软件授权…", DesktopTheme.ToneBusy, true);
            diagnostics.MarkStage(final ? "启动前复核" : "授权核验");
            return MeasureConnectionStep(SessionDiagnostics.Stage.Authorization,
                () => WaitForLicenseAsync(() => licenseGate.VerifyAsync(this, interactive), true));
        }

        bool IConnectionSteps.Allowed { get { return licenseGate.Allowed; } }

        void IConnectionSteps.Rejected(bool final)
        {
            SetHandoff(ConnectionStates.HandoffState.Blocked, licenseGate.Message +
                (final ? " 可使用恢复天翼功能。" : ""), DesktopTheme.ToneWarn);
        }

        void IConnectionSteps.EnvironmentChanged()
        {
            SetHandoff(ConnectionStates.HandoffState.Blocked, "授权或天翼环境已变化，请重新检查；可恢复天翼。", DesktopTheme.ToneWarn);
        }
#endif
        Task<HandoffObservation> IConnectionSteps.WaitAsync(int generation)
        {
            diagnostics.MarkStage("环境检查");
            SetStatus("正在检查天翼服务和残留进程…", DesktopTheme.ToneBusy, true);
            return MeasureConnectionStep(SessionDiagnostics.Stage.Environment,
                () => WaitForHandoffAsync(ConnectionStates.HandoffIntent.Connect, generation, true));
        }

        Task<HandoffObservation> IConnectionSteps.ObserveAsync()
        {
            return MeasureConnectionStep(SessionDiagnostics.Stage.Environment, () => ReadHandoffAsync(operations.Generation, true));
        }

        void IConnectionSteps.ServiceObserved(ConnectionStates.ServiceState value) { state.SetService(value); }

        void IConnectionSteps.Blocked(ConnectionStates.HandoffDecision decision)
        {
            SetHandoff(decision == ConnectionStates.HandoffDecision.NeedStopService ?
                ConnectionStates.HandoffState.PreparationRequired : ConnectionStates.HandoffState.Blocked,
                HandoffMessage(decision), DesktopTheme.ToneWarn);
        }

        Task<bool> IConnectionSteps.PrepareAsync()
        {
            diagnostics.MarkStage("请求切换服务");
            return RunServiceAction(true, true);
        }

        Task<bool> IConnectionSteps.LaunchAsync()
        {
            state.SetHandoff(ConnectionStates.HandoffState.None);
            diagnostics.MarkStage("启动认证核心");
            return MeasureConnectionStep(SessionDiagnostics.Stage.Core, () =>
                StartAuthProcess(isSelfTest && offlineLifecycleProbe ? "--ephemeral-probe" : "--ephemeral-auth"));
        }

        // The actual process always uses the immutable, user-authorized task snapshot.
        private Task<bool> StartAuthProcess(string mode = "--ephemeral-auth")
        {
            if (!connection.MayLaunch(operations.Generation, activeTask)) return Task.FromResult(false);
#if CHEZHI_LICENSED
            if (mode == "--ephemeral-auth" && (authorizationLocked || !licenseGate.Allowed)) throw new InvalidOperationException(LicenseRequiredMessage);
#endif
            if (isSelfTest && mode == "--ephemeral-auth") throw new InvalidOperationException("Offline test cannot authenticate.");
            if (running != null && !Object.ReferenceEquals(running, completedProcess)) return Task.FromResult(false);
            if (state.Core == ConnectionStates.CoreState.Starting || !state.TrySetCore(ConnectionStates.CoreState.Starting))
                throw new InvalidOperationException("认证核心仍在处理中。");
            return LaunchAndObserveAsync(mode, activeTask, operations.Generation);
        }

        private async Task<Process> LaunchWorkerAsync(Func<Func<bool>, Process> start, Func<bool> current)
        {
            var child = await Task.Run(() => start(() => (bool)Invoke(current)));
            bool accepted;
            try { accepted = current(); }
            catch { accepted = false; }
            if (accepted) return child;
            await Task.Run(() => ReapOfflineOrFailedCore(child));
            throw new OperationCanceledException();
        }

        private async Task<bool> LaunchAndObserveAsync(string mode, AuthTask snapshot, int generation)
        {
            try
            {
                if (running != null) { DisposeCoreProcess(running); running = null; }
                completedProcess = null; EndCounting();
                operations.FinishStop(); closingAfterStop = false; savedAfterAuth = false;
                recovery.BeginRun();
                offlineProbeReady = false; offlineProbeStopAccepted = false; lastCoreReadersDrained = false;
                stop.Text = "停止认证"; StyleStopArmed(false); timer.Stop();
                SetStatus("正在校验并启动认证核心……", DesktopTheme.ToneBusy, true);
                Func<bool> current = () => !resourcesDisposed && !IsDisposed && !Disposing &&
                    connection.MayLaunch(generation, snapshot)
#if CHEZHI_LICENSED
                    && (mode != "--ephemeral-auth" || (!authorizationLocked && licenseGate.Allowed))
#endif
                    ;
                // Only the UI thread reads the live authorization and operation state.
                // Recheck immediately before CreateProcess and before releasing credentials.
                // A status update may pump WinForms messages. Keep the exit
                // callback behind all earlier events even during reentrancy.
                var pending = new Queue<Action>();
                bool ready = false, dispatching = false;
                Action<Action> dispatch = apply => {
                    pending.Enqueue(apply);
                    if (!ready || dispatching) return;
                    dispatching = true;
                    try { while (pending.Count != 0) pending.Dequeue()(); }
                    finally { dispatching = false; }
                };
                running = await LaunchWorkerAsync(admit => LaunchCore(mode, snapshot.Username, snapshot.Password,
                    snapshot.Channel, (process, token) => PostCoreStatus(process, token, dispatch),
                    licenseAdmission: admit), current);
                password.UseSystemPasswordChar = true; reveal.Text = "显示";
                connect.Text = "连接中…"; RefreshOperationPermissions();
                networkEvidence.Reset();
                state.TrySetCore(ConnectionStates.CoreState.Running);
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
                            BeginInvoke((Action)(() => dispatch(delegate {
                                if (!Object.ReferenceEquals(running, started) || Object.ReferenceEquals(completedProcess, started)) return;
                                lastCoreReadersDrained = drained;
                                if (!drained) recovery.IncompleteOutput();
                                OnCoreExit(started);
                            })));
                        } catch (InvalidOperationException) { }
                    });
                };
                started.Exited += delegate { complete(); };
                if (started.HasExited) complete();
                ready = true;
                dispatch(delegate { });
                return true;
            }
            catch (Exception ex)
            {
                state.TrySetCore(ConnectionStates.CoreState.Exited);
                if (HandoffCancelled(generation, true)) return false;
                connection.Release();
                state.Failure = ConnectionStates.FailureKind.Runtime;
                diagnostics.RecordIncident(state.Failure, networkChanges.LinkDown, null, DateTime.Now);
                SetAuthState(ConnectionStates.AuthState.Failed, ex is ArgumentException ? ex.Message : "启动认证失败，请重试。", DesktopTheme.ToneFail);
                SetStatus(ex is ArgumentException ? ex.Message : "启动认证失败，请重试。", DesktopTheme.ToneFail);
                connect.Text = "立即连接"; RefreshOperationPermissions();
                return false;
            }
        }

        // Only an explicit network probe exhaustion event permits automatic recovery.
        // Unknown failures, rejected credentials and arbitrary crashes require manual action.
        private void ScheduleAutoRetry()
        {
            var plan = connection.Schedule(preferences.Reconnect);
            if (plan == ConnectionRecovery.Plan.AlreadyScheduled) return;
            if (plan == ConnectionRecovery.Plan.Stop)
            {
                if(recovery.NetworkFailed && !operations.Cancelled)
                    SetStatus(preferences.Reconnect ? "网络恢复未成功，已停止自动重试。请检查网络后手动连接。" :
                        "网络中断，断线重试已关闭。请检查网络后手动连接。", DesktopTheme.ToneWarn);
                if (preferences.NotifyFailed && !operations.Cancelled) Notice("认证已中断，自动恢复已停止。请检查网络后手动连接。",true);
                return;
            }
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
            if (!recovery.Arm(evidenceClock.ElapsedMilliseconds)) return;
            retryTimer.Stop(); retryTimer.Interval = delay; retryTimer.Start();
            presentationTimer.Start();
            RefreshOperationPermissions();
            SetAuthState(ConnectionStates.AuthState.RetryScheduled, "网络连接中断，" + (delay / 1000) + " 秒后自动重试（第 " + recovery.Attempts + "/" + ConnectionRecovery.Limit + " 次）。", DesktopTheme.ToneWarn, true);
        }
    }
}
