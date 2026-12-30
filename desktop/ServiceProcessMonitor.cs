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
            if (wait)
            {
                if (!await Task.Run(() => process.WaitForExit(60000)) || disposed) return null;
            }
            else if (!process.HasExited) return null;
            int code = process.ExitCode;
            string actual = await Task.Run(readState);
            if (disposed) return null;
            var state = MapServiceState(actual);
            if (state == ConnectionStates.ServiceState.Unknown || state == ConnectionStates.ServiceState.Transitioning)
                return new Outcome(code, null);
            var commit = complete;
            await Task.Run(() => commit(code, actual));
            if (disposed) return null;
            Release();
            return new Outcome(code, actual);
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
        child = null;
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
