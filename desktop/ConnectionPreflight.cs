using System.Threading.Tasks;
using Decision = ConnectionStates.HandoffDecision;
using Intent = ConnectionStates.HandoffIntent;

internal interface IConnectionSteps
{
    bool Cancelled(int generation);
#if CHEZHI_UPDATE_INSTALL && !CHEZHI_PUBLIC_FIRST_INSTALL
    Task<bool> CheckUpdateAsync(int generation);
#endif
#if CHEZHI_LICENSED
    Task<bool> VerifyAsync(bool final, bool interactive);
    bool Allowed { get; }
    void Rejected(bool final);
    void EnvironmentChanged();
#endif
    Task<HandoffObservation> WaitAsync(int generation);
    Task<HandoffObservation> ObserveAsync();
    void ServiceObserved(ConnectionStates.ServiceState service);
    void Blocked(Decision decision);
    Task<bool> PrepareAsync();
    Task<bool> LaunchAsync();
}

// Keep ownership until the launch worker has adopted or reaped its child.
internal static class ConnectionPreflight
{
    // Cancellation releases the foreground check only. The SDK owns its
    // dispatch, denial records and cleanup until the original task settles.
    internal static async Task<bool> WaitForVerificationAsync(Task<bool> work, Task cancelled,
        System.Action settled)
    {
        if (cancelled == null) return await work;
        if (await Task.WhenAny(work, cancelled) == work && !cancelled.IsCompleted)
            return await work;
        var observer = ObserveVerificationAsync(work, settled);
        return false;
    }

    private static async Task ObserveVerificationAsync(Task<bool> work, System.Action settled)
    {
        try { await work; }
        catch (System.Exception) { /* Cancelled attempts cannot authorize a launch. */ }
        settled();
    }

    internal static async Task<bool> RunAsync(IConnectionSteps steps, int generation, bool retry)
    {
        if (steps.Cancelled(generation)) return false;
#if CHEZHI_UPDATE_INSTALL && !CHEZHI_PUBLIC_FIRST_INSTALL
        if (!retry && (!await steps.CheckUpdateAsync(generation) || steps.Cancelled(generation))) return false;
#endif
#if CHEZHI_LICENSED
        bool verified = await steps.VerifyAsync(false, !retry);
        if (steps.Cancelled(generation)) return false;
        if (!verified) { steps.Rejected(false); return false; }
#endif
        var observation = await steps.WaitAsync(generation);
        if (observation == null || steps.Cancelled(generation)) return false;
        var decision = observation.Decide(Intent.Connect);
        if (decision == Decision.NeedStopService && !retry)
        {
            steps.Blocked(decision);
            if (steps.Cancelled(generation) || !await steps.PrepareAsync() || steps.Cancelled(generation)) return false;
            observation = await steps.ObserveAsync();
            if (observation == null || steps.Cancelled(generation)) return false;
            steps.ServiceObserved(observation.Service);
            decision = observation.Decide(Intent.Connect);
        }
        if (decision != Decision.Ready) { steps.Blocked(decision); return false; }
        if (steps.Cancelled(generation)) return false;
#if CHEZHI_LICENSED
        // Service handoff may interrupt connectivity. Reverify and then reobserve local state.
        verified = await steps.VerifyAsync(true, false);
        if (steps.Cancelled(generation)) return false;
        if (!verified) { steps.Rejected(true); return false; }
        observation = await steps.ObserveAsync();
        if (steps.Cancelled(generation)) return false;
        if (observation == null || observation.Decide(Intent.Connect) != Decision.Ready || !steps.Allowed)
        {
            steps.EnvironmentChanged();
            return false;
        }
#endif
        return await steps.LaunchAsync();
    }
}
