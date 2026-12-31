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
    private readonly ServiceProcessMonitor monitor;
    internal const int LaunchTimeoutMs = 30000;
    private Task<Process> launch;
    private ServiceJournal launchingJournal, cancelledJournal, preparedJournal;
    private bool disposed, settling, needsReview;
    private readonly Func<BootEvidence> readBoot;
    private readonly Func<ServiceJournal> load;
    private readonly Func<string> readState;
    private ServiceJournal tracked;

    internal ServiceTransactionController(Func<BootEvidence> readBoot, Func<string> readState, Func<ServiceJournal> load,
        int ioTimeoutMs = 5000)
    {
        monitor = new ServiceProcessMonitor(ioTimeoutMs);
        this.readBoot = readBoot;
        this.readState = readState;
        this.load = load;
    }

    private bool WorkerBusy { get { return launch != null || settling || monitor.Pending; } }
    internal bool Pending { get { return preparedJournal != null || WorkerBusy || needsReview; } }
    internal bool ReviewRequired { get { return needsReview && launch == null && !settling && !monitor.Pending; } }
    // A previous process may have left a journal without a live monitor.
    // Keep recovery UI and polling tied only to the actual worker.
    internal bool JournalBlocksUpdate { get; private set; }
    internal bool UpdateBlocked { get { return Pending || JournalBlocksUpdate; } }
    internal bool CanLeavePending { get { return ReviewRequired || monitor.CanLeavePending; } }
    internal string PendingMessage
    {
        get
        {
            if (launch != null) return "仍在等待管理员确认或进程启动。请处理 Windows 提示，随后点“核对操作”。不会重复启动或自动连接。";
            if (ReviewRequired) return "服务事务尚未核实。请在移动热点页点“核对操作”，或退出并保留记录。";
            return monitor.PendingMessage;
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        monitor.Dispose();
        if (launch != null)
        {
            launch.ContinueWith(t => {
                if (t.IsFaulted) { var ignored = t.Exception; }
                else if (!t.IsCanceled && t.Result != null) t.Result.Dispose();
            }, TaskScheduler.Default);
            launch = null;
        }
    }

    internal async Task<bool> WriteAsync(Action write, Action cancelLate = null)
    {
        try
        {
            if (await monitor.WriteAsync(write,cancelLate)) return true;
            needsReview = true;
            return false;
        }
        catch { needsReview = true; throw; }
    }

    internal async Task<bool> CancelBeforeLaunchAsync(ServiceJournal journal)
    {
        preparedJournal = null;
        cancelledJournal = journal;
        if (!await WriteAsync(() => {
            journal.VerifyCurrent();
            journal.Complete(null,"unknown",true);
            journal.VerifyCurrent();
        })) return false;
        RememberJournal(journal);
        cancelledJournal = null;
        return true;
    }

    // A timed-out ShellExecute can still return a live elevated process.
    // Keep exactly one launch and adopt its result on the UI thread.
    internal async Task<bool> LaunchAsync(Func<Process> start, ServiceJournal journal, int timeoutMs = LaunchTimeoutMs)
    {
        if (disposed || WorkerBusy || needsReview || timeoutMs < 1 || journal == null || !journal.HasPending ||
            (preparedJournal != null && !ReferenceEquals(preparedJournal,journal))) throw new InvalidOperationException();
        launchingJournal = journal;
        var task = launch = Task.Run(start);
        preparedJournal = null;
        using (var deadline = new System.Threading.CancellationTokenSource())
        {
            if (await Task.WhenAny(task,Task.Delay(timeoutMs,deadline.Token)) != task || disposed) return false;
            deadline.Cancel();
        }
        return await AdoptLaunchAsync();
    }

    private async Task<bool> AdoptLaunchAsync()
    {
        var task = launch;
        var journal = launchingJournal;
        launch = null;
        launchingJournal = null;
        settling = true;
        try
        {
            Process child = null;
            bool cancelled = false;
            try { child = await task; }
            catch (OperationCanceledException) { cancelled = true; }
            catch (System.ComponentModel.Win32Exception error)
            {
                if (error.NativeErrorCode != 1223) throw;
                cancelled = true;
            }
            if (cancelled)
            {
                await CancelBeforeLaunchAsync(journal);
                return false;
            }
            if (child == null) throw new IOException("Unknown administrator launch result.");
            Track(child,journal);
            return true;
        }
        catch { needsReview = true; throw; }
        finally { settling = false; }
    }

    internal async Task<bool> ReviewAsync(ServiceJournal journal, string actual)
    {
        if (!ReviewRequired || journal.Invalid ||
            (actual != "Running" && actual != "Stopped" && actual != "NotInstalled")) return false;
        // Only retry a cancellation for which no helper could have started.
        // VerifyCurrent binds the retry to the original journal snapshot.
        if (journal.HasPending && cancelledJournal != null && cancelledJournal.HasPending &&
            journal.OperationId == cancelledJournal.OperationId)
        {
            if (!await CancelBeforeLaunchAsync(cancelledJournal)) return false;
            journal = await ReadJournalAsync(null);
        }
        if (journal.Invalid || journal.HasPending) return false;
        RememberJournal(journal);
        cancelledJournal = null;
        needsReview = false;
        return true;
    }
    internal Task<BootEvidence> ReadBootAsync(Task cancel = null) { return bootReads.ReadAsync(readBoot,cancel); }
    internal Task<string> ReadStateAsync() { return serviceReads.ReadAsync(readState); }
    internal Task<string> ReadIdentityAsync(Func<string> query) { return identityReads.ReadAsync(query); }
    internal Task<ServiceJournal> ReadJournalAsync(Task cancel) { return journalReads.ReadAsync(load,cancel); }
    // Export cannot occupy the admission slot or change the remembered update gate.
    private readonly ServiceReadSlot<ServiceJournal> diagnosticReads = new ServiceReadSlot<ServiceJournal>();
    internal Task<ServiceJournal> ReadDiagnosticJournalAsync() { return diagnosticReads.ReadAsync(load); }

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
        if (Pending) throw new InvalidOperationException();
        cancelledJournal = journal;
        bool begun = await WriteAsync(
            () => journal.Begin(prepare ? "prepare" : "restore",before,boot.Ticks,boot.Sequence),
            () => journal.Complete(null,"unknown",true));
        if (begun)
        {
            preparedJournal = journal;
            cancelledJournal = null;
        }
        return begun;
    }

    internal void ReviewUnlaunchedJournal()
    {
        // An exception building the elevation arguments must not leave a
        // durable Begin without a recovery owner.
        if (preparedJournal == null) return;
        cancelledJournal = preparedJournal;
        preparedJournal = null;
        needsReview = true;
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
        if (settling || disposed || ReviewRequired) return null;
        if (launch != null && (!launch.IsCompleted || !await AdoptLaunchAsync())) return null;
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
