// Owned by the UI thread. One user connection may start several core runs.
// Only an explicit network failure qualifies, never a generic exit code.
internal sealed class ConnectionRecovery
{
    internal const int Limit = 2;
    internal enum Plan { Stop, WaitForResume, StartTimer, AlreadyScheduled }
    private enum RetryPhase { None, Paused, Waiting, Checking, Cancelled }
    private RetryPhase phase;
    internal long Deadline { get; private set; }
    internal bool Checking { get { return phase == RetryPhase.Checking; } }
    internal bool Waiting { get { return phase == RetryPhase.Waiting; } }

    // Preserve the retry budget across short link outages. Windows events
    // never start authentication, shorten the backoff or prove reachability.
    internal bool WaitingForLink { get; private set; }
    internal bool ExtendedWait { get; set; }
    internal int LinkWaitMs { get { return ExtendedWait ? 300000 : 60000; } }
    internal bool LinkWaitExpired(bool down, long now)
    {
        return Waiting && down && now >= Deadline && now - Deadline >= LinkWaitMs;
    }
    internal long RemainingSeconds(long now)
    {
        return Waiting ? System.Math.Max(0,(Deadline+(WaitingForLink ? LinkWaitMs : 0)-now+999)/1000) : 0;
    }
    internal bool HoldForLink(bool down, long now, bool manual)
    {
        WaitingForLink = Waiting && !manual && down && now >= Deadline && !LinkWaitExpired(down,now);
        return WaitingForLink;
    }

    internal bool MayWakeForLink(bool down, long now)
    {
        return Waiting && WaitingForLink && !down && now >= Deadline;
    }

    internal void Pause()
    {
        if (!Waiting) return;
        WaitingForLink = false;
        phase = RetryPhase.Paused;
        Deadline = 0;
    }

    internal bool Arm(long now)
    {
        if (phase != RetryPhase.Paused || !NetworkFailed || DelayMilliseconds == 0) return false;
        phase = RetryPhase.Waiting;
        Deadline = now + DelayMilliseconds;
        return true;
    }

    internal bool TryConsume(long now, bool immediate)
    {
        if (!Waiting || (!immediate && now < Deadline)) return false;
        WaitingForLink = false;
        phase = RetryPhase.Checking;
        Deadline = 0;
        return true;
    }

    internal void Cancel()
    {
        WaitingForLink = false;
        phase = RetryPhase.Cancelled;
        Deadline = 0;
    }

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
        WaitingForLink = false;
        phase = RetryPhase.None;
        Deadline = 0;
        failure = null;
        SawProgress = false;
    }

    internal void Progress() { SawProgress = true; }

    internal void Fail(ConnectionStates.FailureKind kind)
    {
        if (!Terminal) failure = kind;
    }

    // An unclassified process exit cannot authorize automatic retry.
    internal ConnectionStates.FailureKind? ClassifyExit(bool stopped)
    {
        if (stopped) return null;
        return failure ?? ConnectionStates.FailureKind.Runtime;
    }

    internal void IncompleteOutput()
    {
        // An unfinished read must never be used to justify another attempt.
        if (NetworkFailed) failure = ConnectionStates.FailureKind.Runtime;
    }

    internal Plan Schedule(bool enabled, bool hasTask, bool cancelled, bool suspended)
    {
        if (phase != RetryPhase.None) return Plan.AlreadyScheduled;
        if (!enabled || !hasTask || cancelled || !NetworkFailed || Attempts >= Limit)
            return Plan.Stop;
        phase = RetryPhase.Paused;
        Attempts++;
        return suspended ? Plan.WaitForResume : Plan.StartTimer;
    }
}
