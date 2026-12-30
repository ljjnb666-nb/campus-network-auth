using System;
using System.Diagnostics;
using System.Threading.Tasks;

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
    private bool observing, disposed;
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
    internal bool Pending { get { return child != null; } }

    internal void Track(Process process, Action<int, string> commit)
    {
        if (disposed || Pending || process == null || commit == null)
            throw new InvalidOperationException("Invalid service process ownership.");
        child = process;
        complete = commit;
    }

    internal async Task<Outcome> ObserveAsync(Func<string> readState, bool wait)
    {
        if (observing || !Pending || disposed) return null;
        observing = true;
        var process = child;
        try
        {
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
            // Poll the same outstanding SCM query after timeout. A late result
            // cannot release the journal without a confirmed process outcome.
            if (stateRead != null && !stateRead.IsCompleted) return null;
            // Discard a result from an earlier timed-out poll and read again.
            stateRead = Task.Run(() => ReadSafely(readState));
            if (await Task.WhenAny(stateRead, Task.Delay(ioTimeoutMs)) != stateRead) return null;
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
            if (await Task.WhenAny(journalWrite, Task.Delay(ioTimeoutMs)) != journalWrite) return null;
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
