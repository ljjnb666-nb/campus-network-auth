using System.Threading;

// Notifications can arrive off the UI thread. Only the epoch is shared;
// positive evidence is recorded and expired by the UI thread.
internal sealed class NetworkEvidence
{
    internal const long LifetimeMs = 45000;
    private int epoch;
    internal int Epoch { get { return Volatile.Read(ref epoch); } }
    internal long LastReceived { get; private set; }

    private int acceptedEpoch;
    internal NetworkEvidence() { Reset(); }
    internal void Reset() { LastReceived = -1; }
    internal void Invalidate() { Interlocked.Increment(ref epoch); }

    private static bool Fresh(long received, long now)
    {
        return received >= 0 && now >= received && now - received < LifetimeMs;
    }

    internal bool Current(long now) { return acceptedEpoch == Epoch && Fresh(LastReceived, now); }

    internal bool AcceptsProbe(int observedEpoch, long received, long now, bool suspended)
    {
        return !suspended && observedEpoch == Epoch && Fresh(received, now) &&
            (acceptedEpoch != observedEpoch || received >= LastReceived);
    }

    internal bool TryRecord(int observedEpoch, long received, long now, bool suspended)
    {
        if (!AcceptsProbe(observedEpoch, received, now, suspended)) return false;
        acceptedEpoch = observedEpoch;
        LastReceived = received;
        return true;
    }
}
