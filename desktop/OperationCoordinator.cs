using System.Threading.Tasks;

// Owned by the UI thread. The generation invalidates old continuations;
// cancelling a read never transfers ownership of a child or service transaction.
internal sealed class OperationCoordinator
{
    private TaskCompletionSource<bool> observation;
    internal int Generation { get; private set; }
    internal bool Suspended { get; private set; }
    internal bool Cancelled, ServiceBusy, Stopping, ExitRequested;
    internal bool Checking { get { return observation != null; } }
    internal Task ObservationCancelled { get { return observation == null ? null : observation.Task; } }

    internal int Advance() { return ++Generation; }

    internal void BeginConnection()
    {
        Advance();
        Cancelled = false;
    }

    internal void Cancel()
    {
        Cancelled = true;
        Advance();
        SignalCancellation();
    }

    internal void ChangePower(bool suspended)
    {
        if (Suspended == suspended) return;
        Suspended = suspended;
        Advance();
    }

    internal void SignalCancellation()
    {
        if (observation != null) observation.TrySetResult(true);
    }

    internal bool IsCurrent(int generation, bool connection, bool hasTask)
    {
        return generation == Generation && !ExitRequested && !Suspended &&
            (!connection || (!Cancelled && hasTask));
    }

    internal bool TryBeginCheck(int generation)
    {
        if (!IsCurrent(generation, true, true) || Checking || ServiceBusy || Stopping) return false;
        observation = new TaskCompletionSource<bool>();
        return true;
    }

    internal void EndCheck() { observation = null; }

    internal ConnectionStates.OperationPermissions Permissions(bool retry, bool owned, bool force)
    {
        return ConnectionStates.DecideOperations(ServiceBusy, Checking, retry, owned,
            Stopping, force, ExitRequested || Suspended, Cancelled);
    }

    internal bool CanPrepareUpdate(int generation, bool pendingService, bool retry)
    {
        return IsCurrent(generation, false, false) && !pendingService &&
            !ServiceBusy && !Checking && !Stopping && !retry;
    }

    internal bool CanFinishUpdate(bool pendingService, bool retry, bool hasTask, ConnectionStates.AuthState auth)
    {
        // ExitRequested is expected when committing the approved exit.
        return !pendingService && !retry && !hasTask && !ServiceBusy && !Checking && !Stopping &&
            !Suspended && (auth == ConnectionStates.AuthState.Idle || auth == ConnectionStates.AuthState.Failed);
    }
}
