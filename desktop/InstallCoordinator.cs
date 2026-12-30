using System;

// UI-thread ownership of a single verified helper. A caller may consume the
// handoff once and only for the connection generation that finished preparing.
internal sealed class InstallCoordinator<T> : IDisposable where T : class, IDisposable
{
    private enum Phase { Idle, Preparing, Ready, Closed }
    private Phase phase;
    private T pending;
    private object owner;
    private int generation;

    internal bool Ready { get { return phase == Phase.Ready; } }

    internal bool TryBegin()
    {
        if (phase != Phase.Idle) return false;
        phase = Phase.Preparing;
        return true;
    }

    internal bool TryRetain(T handoff, object current, int epoch)
    {
        if (handoff == null || phase != Phase.Preparing) return false;
        pending = handoff;
        owner = current;
        generation = epoch;
        phase = Phase.Ready;
        return true;
    }

    internal void AbortPreparation()
    {
        if (phase == Phase.Preparing) phase = Phase.Idle;
    }

    internal T Take(object current, int epoch)
    {
        if (!Ready) return null;
        var value = pending;
        bool valid = ReferenceEquals(current, owner) && epoch == generation;
        pending = null;
        owner = null;
        phase = Phase.Idle;
        if (valid) return value;
        value.Dispose();
        return null;
    }

    public void Dispose()
    {
        phase = Phase.Closed;
        var value = pending;
        pending = null;
        owner = null;
        if (value != null) value.Dispose();
    }
}
