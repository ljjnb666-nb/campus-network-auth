using System;
using System.Threading;
using System.Threading.Tasks;

internal sealed class HandoffObservation
{
    internal readonly ConnectionStates.ServiceState Service;
    internal readonly int Clients;
    internal readonly bool VisibleClient;

    internal HandoffObservation(ConnectionStates.ServiceState service, int clients, bool visible = false)
    {
        Service = service;
        Clients = clients;
        VisibleClient = visible;
    }

    internal ConnectionStates.HandoffDecision Decide(ConnectionStates.HandoffIntent intent)
    {
        return ConnectionStates.DecideHandoff(intent, Service, Clients, VisibleClient);
    }
}

// Timer ticks and disposal are serialized on the caller's synchronization
// context. A timeout ends the UI wait, not the read-only OS query.
internal sealed class IdleEnvironmentMonitor : IDisposable
{
    internal sealed class Result
    {
        internal readonly HandoffObservation Observation;
        internal readonly bool TimedOut;
        internal Result(HandoffObservation observation, bool timedOut)
        {
            Observation = observation;
            TimedOut = timedOut;
        }
    }

    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private Task<HandoffObservation> worker;
    private bool waiting, disposed;
    internal bool Busy { get { return waiting || (worker != null && !worker.IsCompleted); } }
    internal HandoffObservation Last { get; private set; }

    internal void Invalidate() { Last = null; }

    // Called only after the caller verifies the network epoch and ownership.
    internal bool Remember(HandoffObservation value)
    {
        bool changed = Last == null || Last.Service != value.Service ||
            Last.Clients != value.Clients || Last.VisibleClient != value.VisibleClient;
        Last = value;
        return changed;
    }

    internal async Task<Result> ReadAsync(Func<HandoffObservation> observe, int timeoutMs = 5000)
    {
        if (disposed || Busy) return null;
        var token = lifetime.Token;
        waiting = true;
        try
        {
            worker = Task.Run(() => {
                // The observer may fault after timeout or disposal.
                try { return observe(); }
                catch (Exception) { return null; }
            }, token);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var timeout = Task.Delay(timeoutMs, deadline.Token);
                var finished = await Task.WhenAny(worker, timeout);
                if (token.IsCancellationRequested) return null;
                if (finished != worker) return new Result(null, true);
                deadline.Cancel();
                return new Result(await worker, false);
            }
        }
        finally { waiting = false; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
