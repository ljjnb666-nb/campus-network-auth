using System;
using System.Diagnostics;
using System.Threading.Tasks;

// UI-thread admission. Never start parallel copies or reuse an old observation.
// Timeouts and cancellation stop waiting without interrupting an OS call.
internal sealed class ServiceReadSlot<T>
{
    private Task<T> worker;
    internal async Task<T> ReadAsync(Func<T> read, Task cancelled = null, int timeoutMs = 5000, Action<T> releaseLate = null)
    {
        if (cancelled != null && cancelled.IsCompleted) throw new OperationCanceledException();
        if (worker != null && !worker.IsCompleted) throw new TimeoutException();
        var current = worker = Task.Run(read);
        using (var deadline = new System.Threading.CancellationTokenSource())
        {
            var timeout = Task.Delay(timeoutMs, deadline.Token);
            var done = cancelled == null ? await Task.WhenAny(current, timeout) :
                await Task.WhenAny(current, timeout, cancelled);
            deadline.Cancel();
            if (done != current || (cancelled != null && cancelled.IsCompleted))
            {
                var observe = current.ContinueWith(t => {
                    if (t.IsFaulted) { var ignored = t.Exception; }
                    else if (!t.IsCanceled && releaseLate != null) releaseLate(t.Result);
                }, System.Threading.CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (cancelled != null && cancelled.IsCompleted) throw new OperationCanceledException();
                throw new TimeoutException();
            }
            return await current;
        }
    }
}

// The monitor owns the process handle until both SCM and journal persistence settle.
// Disposal releases the handle only. It never kills a service worker or clears a journal.
internal sealed class ServiceProcessMonitor : IDisposable
{
    internal sealed class Outcome
    {
        internal readonly int Code;
        internal readonly string State;
        internal Outcome(int code, string state) { Code = code; State = state; }
    }

    private Process child;
    private Action<int, string> complete;
    private bool writing, observing, disposed, exited;
    internal bool CanLeavePending { get { return child != null && exited && !observing && journalWrite == null && journalOnly == null; } }
    internal string PendingMessage
    {
        get
        {
            if (writing) return "正在保存服务事务，请稍候。";
            if (journalOnly != null) return "事务写入超过 5 秒，已停止后续操作。请稍后点“核对操作”。";
            if (journalWrite != null) return "服务操作已退出，事务写入超过 5 秒，正在核对原写入，请勿重复操作。";
            if (!exited) return "服务操作仍未结束，请稍后点“核对操作”。不会自动连接。";
            return "服务操作已退出，状态待确认。可点“核对操作”，或退出并保留事务记录。";
        }
    }
    private Task<string> stateRead;
    private Task<Outcome> journalWrite;
    private readonly int ioTimeoutMs;

    internal ServiceProcessMonitor(int ioTimeoutMs = 5000)
    {
        if (ioTimeoutMs < 1) throw new ArgumentOutOfRangeException("ioTimeoutMs");
        this.ioTimeoutMs = ioTimeoutMs;
    }

    private async Task<Outcome> FinishWriteAsync()
    {
        var pending = journalWrite;
        try
        {
            var result = await pending;
            if (disposed) return null;
            Release();
            return result;
        }
        finally { journalWrite = null; }
    }

    private static string ReadSafely(Func<string> read)
    {
        try { return read(); }
        catch { return null; }
    }
    internal bool Pending { get { return writing || child != null || journalOnly != null; } }

    // Release the deadline timer immediately on fast reads and writes.
    private async Task<bool> WithinDeadlineAsync(Task task)
    {
        using (var deadline = new System.Threading.CancellationTokenSource())
        {
            var timeout = Task.Delay(ioTimeoutMs, deadline.Token);
            var first = await Task.WhenAny(task, timeout);
            deadline.Cancel();
            return first == task;
        }
    }

    // Writes before elevation are never abandoned or replayed. A late Begin
    // must be closed as cancelled without launching an administrator process.
    private Task journalOnly;
    internal async Task<bool> WriteAsync(Action write, Action cancelLate = null)
    {
        if (disposed || Pending || observing) throw new InvalidOperationException();
        writing = true;
        try
        {
            var task = Task.Run(write);
            if (await WithinDeadlineAsync(task) && !disposed)
            {
                await task;
                return true;
            }
            journalOnly = FinishLateAsync(task, cancelLate);
            if (disposed) Release();
            return false;
        }
        finally { writing = false; }
    }

    private static async Task FinishLateAsync(Task write, Action cancelLate)
    {
        await write.ConfigureAwait(false);
        if (cancelLate != null) await Task.Run(cancelLate).ConfigureAwait(false);
    }

    internal void Track(Process process, Action<int, string> commit)
    {
        if (disposed || Pending || process == null || commit == null)
            throw new InvalidOperationException("Invalid service process ownership.");
        exited = false;
        child = process;
        complete = commit;
    }

    internal async Task<Outcome> ObserveAsync(Func<string> readState, bool wait)
    {
        if (writing || observing || !Pending || disposed) return null;
        observing = true;
        var process = child;
        try
        {
            if (journalOnly != null)
            {
                if (!journalOnly.IsCompleted) return null;
                try { await journalOnly; }
                finally { journalOnly = null; }
                return null;
            }
            if (journalWrite != null)
            {
                if (!journalWrite.IsCompleted) return null;
                return await FinishWriteAsync();
            }
            if (wait)
            {
                if (!await Task.Run(() => process.WaitForExit(60000)) || disposed) return null;
            }
            else if (!process.HasExited) return null;
            int code = process.ExitCode;
            exited = true;
            // Poll the same outstanding SCM query after timeout. A late result
            // cannot release the journal without a confirmed process outcome.
            if (stateRead != null && !stateRead.IsCompleted) return null;
            // Discard a result from an earlier timed-out poll and read again.
            stateRead = Task.Run(() => ReadSafely(readState));
            if (!await WithinDeadlineAsync(stateRead)) return null;
            string actual = await stateRead;
            stateRead = null;
            if (disposed) return null;
            var state = MapServiceState(actual);
            if (state == ConnectionStates.ServiceState.Unknown || state == ConnectionStates.ServiceState.Transitioning)
                return new Outcome(code, null);
            var commit = complete;
            // A timeout ends the foreground wait only. Polling owns this
            // exact write until it settles and must never issue a second one.
            journalWrite = Task.Run(() => {
                commit(code, actual);
                return new Outcome(code, actual);
            });
            if (!await WithinDeadlineAsync(journalWrite)) return null;
            return await FinishWriteAsync();
        }
        finally
        {
            observing = false;
            if (disposed) Release();
        }
    }

    private void Release()
    {
        var process = child;
        if (journalOnly != null && disposed)
        {
            journalOnly.ContinueWith(t => { var ignored = t.Exception; },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            journalOnly = null;
        }
        if (journalWrite != null && disposed)
        {
            journalWrite.ContinueWith(t => { var ignored = t.Exception; },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            journalWrite = null;
        }
        child = null;
        stateRead = null;
        complete = null;
        if (process != null) process.Dispose();
    }

    public void Dispose()
    {
        disposed = true;
        if (!observing) Release();
    }

    internal static ConnectionStates.ServiceState MapServiceState(string value)
    {
        switch (value)
        {
            case "Running": return ConnectionStates.ServiceState.Running;
            case "Stopped": return ConnectionStates.ServiceState.Stopped;
            case "NotInstalled": return ConnectionStates.ServiceState.NotInstalled;
            case "StartPending": case "StopPending": case "PausePending": case "ContinuePending":
                return ConnectionStates.ServiceState.Transitioning;
            default: return ConnectionStates.ServiceState.Unknown;
        }
    }
}
