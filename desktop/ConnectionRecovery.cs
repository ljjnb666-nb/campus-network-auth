// Owned by the UI thread. One user connection may start several core runs.
// Only an explicit network failure qualifies, never a generic exit code.
internal sealed class ConnectionRecovery
{
    internal const int Limit = 2;
    internal enum Plan { Stop, WaitForResume, StartTimer }

    private ConnectionStates.FailureKind? failure;
    internal int Attempts { get; private set; }
    internal bool SawProgress { get; private set; }
    internal bool Terminal { get { return failure.HasValue; } }
    internal bool AuthenticationFailed { get { return failure == ConnectionStates.FailureKind.Authentication; } }
    internal bool NetworkFailed { get { return failure == ConnectionStates.FailureKind.Network; } }
    internal int DelayMilliseconds { get { return Attempts == 1 ? 10000 : Attempts == 2 ? 40000 : 0; } }

    internal void BeginConnection()
    {
        Attempts = 0;
        BeginRun();
    }

    private long stableSince = -1, lastStable = -1;
    internal void ObserveConnectivity(bool confirmed, long now)
    {
        if (!confirmed || Terminal || Attempts == 0) { stableSince = lastStable = -1; return; }
        if (stableSince < 0 || now < lastStable || now - lastStable > 15000) stableSince = now;
        lastStable = now;
        if (now - stableSince >= 600000) { Attempts = 0; stableSince = lastStable = -1; }
    }

    internal void BeginRun()
    {
        stableSince = lastStable = -1;
        failure = null;
        SawProgress = false;
    }

    internal void Progress() { SawProgress = true; }

    internal void Fail(ConnectionStates.FailureKind kind)
    {
        if (!Terminal) failure = kind;
    }

    internal void IncompleteOutput()
    {
        // An unfinished read must never be used to justify another attempt.
        if (NetworkFailed) failure = ConnectionStates.FailureKind.Runtime;
    }

    internal Plan Schedule(bool enabled, bool hasTask, bool cancelled, bool suspended)
    {
        if (!enabled || !hasTask || cancelled || !NetworkFailed || Attempts >= Limit)
            return Plan.Stop;
        Attempts++;
        return suspended ? Plan.WaitForResume : Plan.StartTimer;
    }
}
