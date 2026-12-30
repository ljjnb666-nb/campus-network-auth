using System;
using System.Collections.Generic;
using CorePhase = ConnectionStates.CoreState;

// 领域状态模型（V1.2.0）：连接状态、网络状态、核心进程状态、官方服务状态
// 与"操作结果"彻底分离——操作成功（保存/删除/服务切换）不再被显示为"已连接"。
// 状态迁移集中在 ConnectionState 内校验，非法迁移被拒绝并记录，供 UI 与测试共用。
internal static class ConnectionStates
{
    // 网络可达性（与是否完成本客户端认证无关）
    internal enum NetworkState { Unknown, Offline, InternetAvailable, AuthenticationRequired }

    // 本客户端的认证任务状态
    internal enum AuthState { Idle, WaitingForNetwork, Authenticating, Authenticated, AuthenticatedBySession, Reauthenticating, Failed, RetryScheduled, LoggingOut }

    // 认证核心子进程状态
    internal enum CoreState { NotStarted, Starting, Running, Stopping, Exited, Crashed }
    internal enum FailureKind { Authentication, Network, Runtime }

    // 天翼官方后台服务状态
    internal enum ServiceState { Unknown, NotInstalled, Running, Stopped, Transitioning, Failed }
    internal enum HandoffState { None, Checking, WaitingForClient, WaitingForService, PreparationRequired, Preparing, Ready, Restoring, Launching, LaunchUnconfirmed, OfficialRunning, Blocked }
    internal enum HandoffIntent { Connect, Prepare, Restore }
    internal enum HandoffDecision { Ready, WaitForClient, WaitForService, NeedStopService, NeedStartService, LaunchClient, ExistingClient, BlockUnknown }

    internal static HandoffDecision DecideHandoff(HandoffIntent intent, ServiceState service, int clients, bool visibleClient = false)
    {
        if (clients < 0 || service == ServiceState.Unknown || service == ServiceState.Failed) return HandoffDecision.BlockUnknown;
        if (service == ServiceState.Transitioning) return HandoffDecision.WaitForService;
        if (clients > 0)
            return intent == HandoffIntent.Restore && service == ServiceState.Running && visibleClient ? HandoffDecision.ExistingClient : HandoffDecision.WaitForClient;
        if (intent == HandoffIntent.Restore)
            return service == ServiceState.Stopped ? HandoffDecision.NeedStartService : HandoffDecision.LaunchClient;
        return service == ServiceState.Running ? HandoffDecision.NeedStopService : HandoffDecision.Ready;
    }

    internal enum OperationPhase { Idle, Checking, Cancelling, ActiveCore, Stopping, ForceAvailable, RetryWaiting, ServiceBusy, Exiting }
    internal enum StopIntent { None, CancelConnection, CancelRetry, StopCore, ForceCore }

    // Pure projection of operation ownership; UI and command admission share it.
    internal sealed class OperationPermissions
    {
        internal readonly OperationPhase Phase;
        internal readonly StopIntent Stop;
        internal bool CanConnect { get { return Phase == OperationPhase.Idle; } }
        internal bool CanSwitch { get { return Phase == OperationPhase.Idle; } }
        internal bool CanRecover { get { return Phase == OperationPhase.Idle; } }
        internal bool CanPrepareForConnection { get { return Phase == OperationPhase.Checking; } }
        internal OperationPermissions(OperationPhase phase, StopIntent stop) { Phase = phase; Stop = stop; }
    }

    internal static OperationPermissions DecideOperations(bool serviceBusy, bool preflight, bool retryWaiting,
        bool coreOwned, bool stopping, bool forceAvailable, bool exitRequested, bool cancelled)
    {
        if (serviceBusy) return new OperationPermissions(OperationPhase.ServiceBusy, StopIntent.None);
        if (coreOwned)
        {
            if (stopping) return new OperationPermissions(forceAvailable ? OperationPhase.ForceAvailable : OperationPhase.Stopping,
                forceAvailable ? StopIntent.ForceCore : StopIntent.None);
            return new OperationPermissions(OperationPhase.ActiveCore, StopIntent.StopCore);
        }
        if (exitRequested) return new OperationPermissions(OperationPhase.Exiting, StopIntent.None);
        if (preflight) return new OperationPermissions(cancelled ? OperationPhase.Cancelling : OperationPhase.Checking,
            cancelled ? StopIntent.None : StopIntent.CancelConnection);
        if (retryWaiting) return new OperationPermissions(OperationPhase.RetryWaiting, StopIntent.CancelRetry);
        if (stopping) return new OperationPermissions(OperationPhase.Stopping, StopIntent.None);
        return new OperationPermissions(OperationPhase.Idle, StopIntent.None);
    }

    // 一次性操作结果（仅影响提示文案与配色，不影响连接状态）
    internal enum OpResult { Information, Success, Warning, Error }
}

// 迁移规则与当前状态快照。线程模型：仅 UI 线程访问（与 WinForms 控件一致）；
// 纯托管逻辑无 I/O，LogicTests 直接实例化断言。
internal sealed class ConnectionState
{
    private ConnectionStates.AuthState auth = ConnectionStates.AuthState.Idle;
    private ConnectionStates.CoreState core = ConnectionStates.CoreState.NotStarted;
    private ConnectionStates.NetworkState network = ConnectionStates.NetworkState.Unknown;
    private ConnectionStates.ServiceState service = ConnectionStates.ServiceState.Unknown;
    internal ConnectionStates.FailureKind Failure { get; set; }
    internal ConnectionStates.HandoffState Handoff { get; private set; }
    internal void SetHandoff(ConnectionStates.HandoffState next) { Handoff = next; }

    private static readonly Dictionary<ConnectionStates.AuthState, ConnectionStates.AuthState[]> AllowedFrom = new Dictionary<ConnectionStates.AuthState, ConnectionStates.AuthState[]>
    {
        // 静止态可进入任意活动态；活动态之间允许核心驱动的正常流转；
        // 关键不变量：用户停止/退出后不允许"自动回到已认证"（只能经 Authenticating 重新获得）。
        { ConnectionStates.AuthState.Idle, new[] { ConnectionStates.AuthState.WaitingForNetwork, ConnectionStates.AuthState.Authenticating, ConnectionStates.AuthState.Failed } },
        { ConnectionStates.AuthState.WaitingForNetwork, new[] { ConnectionStates.AuthState.Authenticating, ConnectionStates.AuthState.Authenticated, ConnectionStates.AuthState.AuthenticatedBySession, ConnectionStates.AuthState.Idle, ConnectionStates.AuthState.Failed, ConnectionStates.AuthState.LoggingOut } },
        { ConnectionStates.AuthState.Authenticating, new[] { ConnectionStates.AuthState.Authenticated, ConnectionStates.AuthState.AuthenticatedBySession, ConnectionStates.AuthState.Failed, ConnectionStates.AuthState.WaitingForNetwork, ConnectionStates.AuthState.LoggingOut, ConnectionStates.AuthState.Idle } },
        { ConnectionStates.AuthState.Authenticated, new[] { ConnectionStates.AuthState.Reauthenticating, ConnectionStates.AuthState.WaitingForNetwork, ConnectionStates.AuthState.LoggingOut, ConnectionStates.AuthState.Failed, ConnectionStates.AuthState.Idle } },
        { ConnectionStates.AuthState.AuthenticatedBySession, new[] { ConnectionStates.AuthState.Reauthenticating, ConnectionStates.AuthState.WaitingForNetwork, ConnectionStates.AuthState.LoggingOut, ConnectionStates.AuthState.Failed, ConnectionStates.AuthState.Idle } },
        { ConnectionStates.AuthState.Reauthenticating, new[] { ConnectionStates.AuthState.Authenticated, ConnectionStates.AuthState.AuthenticatedBySession, ConnectionStates.AuthState.Failed, ConnectionStates.AuthState.WaitingForNetwork, ConnectionStates.AuthState.LoggingOut, ConnectionStates.AuthState.Idle } },
        { ConnectionStates.AuthState.Failed, new[] { ConnectionStates.AuthState.Authenticating, ConnectionStates.AuthState.Idle, ConnectionStates.AuthState.WaitingForNetwork, ConnectionStates.AuthState.LoggingOut, ConnectionStates.AuthState.RetryScheduled } },
        { ConnectionStates.AuthState.RetryScheduled, new[] { ConnectionStates.AuthState.Authenticating, ConnectionStates.AuthState.Idle, ConnectionStates.AuthState.Failed } },
        { ConnectionStates.AuthState.LoggingOut, new[] { ConnectionStates.AuthState.Idle, ConnectionStates.AuthState.Failed } }
    };

    internal ConnectionStates.AuthState Auth { get { return auth; } }
    internal ConnectionStates.CoreState Core { get { return core; } }
    internal ConnectionStates.NetworkState Network { get { return network; } }
    internal ConnectionStates.ServiceState Service { get { return service; } }
    internal List<string> RejectedTransitions { get; private set; }

    internal ConnectionState()
    {
        RejectedTransitions = new List<string>();
    }

    /// <summary>尝试迁移认证状态；非法迁移拒绝并记录，返回是否接受。</summary>
    internal bool TrySetAuth(ConnectionStates.AuthState next, string reason)
    {
        if (next == auth) return true;
        ConnectionStates.AuthState[] allowed;
        if (!AllowedFrom.TryGetValue(auth, out allowed) || Array.IndexOf(allowed, next) < 0)
        {
            return Reject(auth + "->" + next);
        }
        if (next == ConnectionStates.AuthState.Idle || next == ConnectionStates.AuthState.LoggingOut ||
            next == ConnectionStates.AuthState.RetryScheduled || next == ConnectionStates.AuthState.Failed)
            network = ConnectionStates.NetworkState.Unknown;
        auth = next;
        return true;
    }

    private bool Reject(string edge)
    {
        RejectedTransitions.Add(edge);
        if (RejectedTransitions.Count > 200) RejectedTransitions.RemoveAt(0);
        return false;
    }

    // A new owner must go through Starting. Late callbacks cannot resurrect an exited core.
    internal bool TrySetCore(CorePhase next)
    {
        if (core == next) return true;
        bool allowed;
        switch (core)
        {
            case CorePhase.NotStarted:
            case CorePhase.Exited:
            case CorePhase.Crashed:
                allowed = next == CorePhase.Starting;
                break;
            case CorePhase.Starting:
                allowed = next == CorePhase.Running || next == CorePhase.Exited || next == CorePhase.Crashed;
                break;
            case CorePhase.Running:
                allowed = next == CorePhase.Stopping || next == CorePhase.Exited || next == CorePhase.Crashed;
                break;
            case CorePhase.Stopping:
                allowed = next == CorePhase.Exited || next == CorePhase.Crashed;
                break;
            default: allowed = false; break;
        }
        if (!allowed) return Reject("Core:" + core + "->" + next);
        core = next;
        if (next != CorePhase.Running) network = ConnectionStates.NetworkState.Unknown;
        return true;
    }
    internal void SetNetwork(ConnectionStates.NetworkState next) { network = next; }
    internal void SetService(ConnectionStates.ServiceState next) { service = next; }

    /// <summary>操作结果永远不改领域状态（不变量：保存/删除/服务切换 ≠ 连接状态变化）。</summary>
    internal void RecordOperation(ConnectionStates.OpResult result, string description) { /* 仅作语义锚点，无副作用 */ }

    // —— 展示层映射（唯一来源；UI 不再从颜色推断状态）——
    internal string PillText
    {
        get
        {
            if (auth == ConnectionStates.AuthState.Idle)
            {
                switch (Handoff)
                {
                    case ConnectionStates.HandoffState.Checking: return "检查中";
                    case ConnectionStates.HandoffState.WaitingForClient: return "等待天翼退出";
                    case ConnectionStates.HandoffState.WaitingForService: return "等待服务";
                    case ConnectionStates.HandoffState.PreparationRequired:
#if CHEZHI_LICENSED
                        return "天翼服务运行";
#else
                        return "待准备";
#endif
                    case ConnectionStates.HandoffState.Preparing: return "准备中";
                    case ConnectionStates.HandoffState.Ready: return "待连接";
                    case ConnectionStates.HandoffState.Restoring: return "恢复中";
                    case ConnectionStates.HandoffState.Launching: return "启动天翼";
                    case ConnectionStates.HandoffState.LaunchUnconfirmed: return "启动待确认";
                    case ConnectionStates.HandoffState.OfficialRunning: return "天翼模式";
                    case ConnectionStates.HandoffState.Blocked: return "暂不可连接";
                }
            }
            switch (auth)
            {
                case ConnectionStates.AuthState.Authenticating:
                case ConnectionStates.AuthState.Reauthenticating: return "认证中";
                case ConnectionStates.AuthState.WaitingForNetwork: return "待入网";
                case ConnectionStates.AuthState.Authenticated: return "已认证";
                case ConnectionStates.AuthState.AuthenticatedBySession: return network == ConnectionStates.NetworkState.InternetAvailable ? "已联网" : "网络待确认";
                case ConnectionStates.AuthState.LoggingOut: return "登出中";
                case ConnectionStates.AuthState.RetryScheduled: return "等待重试";
                case ConnectionStates.AuthState.Failed: return Failure == ConnectionStates.FailureKind.Network ? "网络异常" :
                    Failure == ConnectionStates.FailureKind.Runtime ? "运行中断" : "认证失败";
                default: return "未连接";
            }
        }
    }

    internal bool PillBusy
    {
        get
        {
            if (auth == ConnectionStates.AuthState.Idle &&
                (Handoff == ConnectionStates.HandoffState.Checking || Handoff == ConnectionStates.HandoffState.WaitingForClient ||
                 Handoff == ConnectionStates.HandoffState.WaitingForService || Handoff == ConnectionStates.HandoffState.Preparing ||
                 Handoff == ConnectionStates.HandoffState.Restoring || Handoff == ConnectionStates.HandoffState.Launching)) return true;
            return auth == ConnectionStates.AuthState.RetryScheduled || auth == ConnectionStates.AuthState.Authenticating ||
                   auth == ConnectionStates.AuthState.Reauthenticating ||
                   auth == ConnectionStates.AuthState.WaitingForNetwork ||
                   auth == ConnectionStates.AuthState.LoggingOut;
        }
    }
}
