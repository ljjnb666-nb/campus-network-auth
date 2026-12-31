#if CHEZHI_DESKTOP_HANDOFF
using System;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;

internal interface IUpdateSession
{
    Process Owner { get; }
    int Generation { get; }
    bool ServicePending { get; }
    bool JournalBlocked { get; }
    Task<IDisposable> ReserveServiceAsync();
    Task<bool> ReviewServiceAsync();
    bool Connecting { get; }
    bool CanPrepare(Process owner, int generation);
    bool LeaveSettings();
    Task<bool> StopAsync(Process owner, int generation, Func<bool> ready, Func<int> remaining);
    bool Idle { get; }
}

// All approvals stay bound to one verified worker, owner and generation.
// The host alone can confirm whether an actual core has stopped and drained.
internal sealed class UpdateCoordinator : IDisposable
{
    private readonly InstallCoordinator<DesktopInstallHandoff> installation =
        new InstallCoordinator<DesktopInstallHandoff>();
    internal bool Ready { get { return installation.Ready; } }
    internal string Failure { get; private set; }
    internal UpdateActivity FailureKind { get; private set; }

    private void InstallError(UpdateActivity kind, string message)
    {
        FailureKind = kind;
        Failure = message;
    }

    internal DesktopInstallHandoff Take(object owner, int generation)
    {
        return installation.Take(owner,generation);
    }

    public void Dispose() { installation.Dispose(); }

    internal async Task<bool> PrepareAsync(IUpdateSession session, string digest, Func<bool> allowed)
    {
        if (!installation.TryBegin()) return false;
        InstallError(UpdateActivity.Busy, "有其他操作尚未结束，请稍后重试。");
        DesktopInstallHandoff handoff = null;
        IDisposable reservation = null;
        try
        {
            var owner = session.Owner;
            int generation = session.Generation;
            if (session.ServicePending)
            {
                InstallError(UpdateActivity.ServicePending, "服务切换尚未确认，请等待操作结束或核对服务状态。");
                return false;
            }
            if (session.Connecting)
            {
                InstallError(UpdateActivity.Busy, "正在连接、重试或停止认证，请等待操作结束。");
                return false;
            }
            const string review = "无法确认服务事务已完成，已取消安装。请先在移动热点页核对服务操作，必要时恢复天翼或导出诊断。";
            if (session.JournalBlocked)
            {
                InstallError(UpdateActivity.ServicePending, review);
                if (!await session.ReviewServiceAsync() || session.ServicePending) return false;
                InstallError(UpdateActivity.Busy, "会话状态已变化，请重新确认安装。");
            }
            Func<bool> admitted = () => session.CanPrepare(owner,generation) && (allowed == null || allowed());
            if (!admitted() || !session.LeaveSettings() || !admitted()) return false;
            InstallError(UpdateActivity.ServicePending, review);
            reservation = await session.ReserveServiceAsync();
            if (reservation == null || session.ServicePending || !admitted()) return false;
            bool stopSession = !session.Idle;
            InstallError(UpdateActivity.WorkerFailed, "更新器未能启动或准备失败，请检查更新器文件和安装目录权限。");
            handoff = await DesktopInstallHandoff.PrepareAsync(digest, stopSession);
            handoff.BindServiceReservation(reservation);
            reservation = null;
            InstallError(UpdateActivity.ServicePending, review);
            if (!await session.ReviewServiceAsync() || session.ServicePending || !admitted()) return false;
            InstallError(UpdateActivity.ShortWindow, "剩余交接时间不足，未停止认证。请重新检查更新。");
            if (!handoff.CanStartStop(WindowLifetime.StopGraceSeconds) || (!stopSession && !session.Idle)) return false;
            InstallError(UpdateActivity.StopFailed, "未能在安全时限内确认认证正常退出，已取消安装。请联网后重试。");
            if (!await session.StopAsync(owner,generation,
                () => handoff.WithinStopBudget && handoff.IsWaiting && (allowed == null || allowed()),
                () => handoff.RemainingStopSeconds)) return false;
            int stoppedGeneration = session.Generation;
            InstallError(UpdateActivity.ServicePending, review);
            if (!await session.ReviewServiceAsync() || session.ServicePending) return false;
            InstallError(UpdateActivity.HandoffCancelled, "交接期间会话或更新授权已变化，已取消安装。");
            if (session.Generation != stoppedGeneration || !ReferenceEquals(owner,session.Owner) || !session.Idle ||
                !handoff.WithinStopBudget || !handoff.IsWaiting || (allowed != null && !allowed()) ||
                !installation.TryRetain(handoff, owner, session.Generation)) return false;
            handoff = null;
            return true;
        }
        catch (InstallPreparationException error)
        {
            switch (error.Code)
            {
                case "TIMEOUT": InstallError(UpdateActivity.PrepareTimeout, "安装准备超时，请检查网络后重试。"); break;
                case "SHORT": InstallError(UpdateActivity.ShortWindow, "更新清单即将过期，未停止认证。请稍后重新检查。"); break;
                case "STALE": InstallError(UpdateActivity.Changed, "更新已撤回、变更或不再适用，请重新检查。"); break;
                case "BADPK": InstallError(UpdateActivity.InvalidPackage, "更新文件缺失或校验失败。请重试下载，仍失败请联系支持核对缓存。"); break;
                case "CHECK": InstallError(UpdateActivity.ReviewFailed, "联网复核未通过，请检查网络和系统时间后重试。"); break;
            }
            return false;
        }
        catch (DesktopUpdateSpaceException) { throw; }
        catch (DesktopUpdatePermissionsException) { throw; }
        catch (TimeoutException)
        {
            InstallError(UpdateActivity.ServicePending, "读取服务事务超时，已取消安装。请稍后核对服务状态再试。");
            return false;
        }
        catch (Exception e)
        {
            if (e is IOException || e is InvalidOperationException || e is UnauthorizedAccessException ||
                e is System.ComponentModel.Win32Exception || e is System.Security.SecurityException) return false;
            throw;
        }
        finally
        {
            installation.AbortPreparation();
            if (reservation != null) reservation.Dispose();
            if (handoff != null) handoff.Dispose();
        }
    }
}
#endif
