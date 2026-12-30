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
    void Launch();
}

// One attempt owns the preflight until launch returns. Never await between final admission and launch.
internal static class ConnectionPreflight
{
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
        steps.Launch();
        return true;
    }
}
