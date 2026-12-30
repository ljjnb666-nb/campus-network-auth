using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

internal sealed class BootEvidence
{
    internal readonly long Ticks, Sequence;
    internal BootEvidence(long ticks, long sequence) { Ticks = ticks; Sequence = sequence; }
}

// No window dependency. All machine reads run through bounded slots.
// Only the owner of the tracked worker may finish its durable journal.
internal sealed class ServiceTransactionController : IDisposable
{
    private readonly ServiceProcessMonitor monitor = new ServiceProcessMonitor();
    private readonly Func<BootEvidence> readBoot;
    private readonly Func<ServiceJournal> load;
    private readonly Func<string> readState;
    private ServiceJournal tracked;

    internal ServiceTransactionController(Func<BootEvidence> readBoot, Func<string> readState, Func<ServiceJournal> load)
    {
        this.readBoot = readBoot;
        this.readState = readState;
        this.load = load;
    }

    internal bool Pending { get { return monitor.Pending; } }
    // A previous process may have left a journal without a live monitor.
    // Keep recovery UI and polling tied only to the actual worker.
    internal bool JournalBlocksUpdate { get; private set; }
    internal bool UpdateBlocked { get { return Pending || JournalBlocksUpdate; } }
    internal bool CanLeavePending { get { return monitor.CanLeavePending; } }
    internal string PendingMessage { get { return monitor.PendingMessage; } }
    public void Dispose() { monitor.Dispose(); }
    internal Task<bool> WriteAsync(Action write, Action cancelLate = null) { return monitor.WriteAsync(write,cancelLate); }
    internal Task<BootEvidence> ReadBootAsync(Task cancel = null) { return bootReads.ReadAsync(readBoot,cancel); }
    internal Task<string> ReadStateAsync() { return serviceReads.ReadAsync(readState); }
    internal Task<string> ReadIdentityAsync(Func<string> query) { return identityReads.ReadAsync(query); }
    internal Task<ServiceJournal> ReadJournalAsync(Task cancel) { return journalReads.ReadAsync(load,cancel); }

    private readonly ServiceReadSlot<IDisposable> updateLocks = new ServiceReadSlot<IDisposable>();

    internal Task<IDisposable> ReserveUpdateAsync()
    {
        return updateLocks.ReadAsync(() => load().ReserveForUpdate(), releaseLate: value => {
            if (value != null) value.Dispose();
        });
    }

    internal async Task<bool> ReviewUpdateAsync()
    {
        var journal = await ReadJournalAsync(null);
        RememberJournal(journal);
        return !Pending && journal.AllowsUpdate;
    }

    internal async Task<bool> BeginAsync(ServiceJournal journal, bool prepare, string before, BootEvidence boot)
    {
        journalSummary="请重新核对最近的服务事务。";
        return await monitor.WriteAsync(
            () => journal.Begin(prepare ? "prepare" : "restore",before,boot.Ticks,boot.Sequence),
            () => journal.Complete(null,"unknown",true));
    }

    internal void Track(Process child, ServiceJournal journal)
    {
        try
        {
            monitor.Track(child, (exitCode, observedState) => {
                // If read-back fails, retry only the read, never a completed write.
                if (journal.HasPending) journal.Complete(exitCode, observedState, false);
                if (journal.Invalid || journal.HasPending) throw new IOException("Service journal confirmation failed.");
                journal.VerifyCurrent();
            });
        }
        catch { child.Dispose(); throw; }
        tracked = journal;
    }

    internal async Task<ServiceProcessMonitor.Outcome> ObserveAsync(bool wait)
    {
        var result = await monitor.ObserveAsync(readState,wait);
        if (result != null && result.State != null && tracked != null)
        {
            RememberJournal(tracked);
            tracked = null;
        }
        return result;
    }

    private readonly ServiceReadSlot<ServiceJournal> journalReads = new ServiceReadSlot<ServiceJournal>();
    private readonly ServiceReadSlot<BootEvidence> bootReads = new ServiceReadSlot<BootEvidence>();
    private readonly ServiceReadSlot<string> serviceReads = new ServiceReadSlot<string>();
    private readonly ServiceReadSlot<string> identityReads = new ServiceReadSlot<string>();

    private string journalSummary = "尚未读取服务事务记录。";
    internal void RememberJournal(ServiceJournal journal)
    {
        JournalBlocksUpdate = !journal.AllowsUpdate;
        journalSummary = journal.Invalid ? "事务记录损坏，请导出诊断。" :
            journal.HasPending ? "有未完成事务，请在移动热点页核对操作。" :
            journal.NeedsRecovery ? "上次操作可能停止了天翼服务，请核对是否需要恢复。" :
            journal.Uncertain ? "上次服务切换结果待确认。" : "没有待处理的服务事务。";
    }

    internal string Summary(OperationCoordinator.ServicePhase phase)
    {
        switch (phase)
        {
            case OperationCoordinator.ServicePhase.Inspecting: return "正在检查天翼服务环境。";
            case OperationCoordinator.ServicePhase.Executing: return "正在执行服务操作或保存结果，请稍候。";
            case OperationCoordinator.ServicePhase.Pending: return PendingMessage;
            default: return journalSummary;
        }
    }
}
