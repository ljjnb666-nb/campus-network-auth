using System.Threading.Tasks;

// Owned by the UI thread. The generation invalidates old continuations;
// cancelling a read never transfers ownership of a child or service transaction.
internal sealed class OperationCoordinator
{
    private TaskCompletionSource<bool> observation;
    internal int Generation { get; private set; }
    internal bool Suspended { get; private set; }
    internal bool Cancelled { get; private set; }
    internal bool Stopping { get; private set; }
    internal bool ExitRequested { get; private set; }
    internal enum ServicePhase { Idle, Inspecting, Executing, Pending }
    internal ServicePhase Service { get; private set; }
    internal bool ServiceBusy { get { return Service != ServicePhase.Idle; } }
    internal bool CanCancelInspection { get { return Checking && Service == ServicePhase.Inspecting; } }
    internal bool CanReviewPending { get { return Service == ServicePhase.Pending && !ExitRequested && !Checking && !Suspended; } }
    internal bool TryBeginReview()
    {
        if (!CanReviewPending || Stopping) return false;
        Advance();
        Service = ServicePhase.Inspecting;
        return true;
    }
    internal bool BeginMutation(int generation)
    {
        if (Service != ServicePhase.Inspecting || !IsCurrent(generation, Checking, true)) return false;
        Service = ServicePhase.Executing;
        return true;
    }
    internal bool Quiescent { get { return !ExitRequested && !Suspended && !ServiceBusy && !Checking && !Stopping; } }
    internal bool TryBeginStartupReconciliation(int generation)
    {
        if (!Quiescent || generation != Generation) return false;
        Service = ServicePhase.Executing;
        return true;
    }

    internal void RequestExit() { ExitRequested = true; }
    internal void WithdrawExit() { ExitRequested = false; }
    internal void BeginStop() { Stopping = true; }
    internal void FinishStop() { Stopping = false; }

    // A service operation may be nested only in the initiating preflight.
    // Manual operations invalidate any previously queued idle observation.
    internal bool TryBeginService(bool fromConnection)
    {
        if (ServiceBusy || Stopping || Suspended || ExitRequested ||
            Checking != fromConnection || (fromConnection && Cancelled)) return false;
        if (!fromConnection) Advance();
        Service = ServicePhase.Inspecting;
        return true;
    }

    internal void FinishService(bool pending)
    {
        Service = pending ? ServicePhase.Pending : ServicePhase.Idle;
    }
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
        if (Checking) Cancelled = true;
        Advance();
        SignalCancellation();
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
        return ConnectionStates.DecideOperations(ServiceBusy && !CanCancelInspection, Checking, retry, owned,
            Stopping, force, ExitRequested || Suspended, Cancelled);
    }

    internal bool CanPrepareUpdate(int generation, bool pendingService, bool retry)
    {
        return generation == Generation && Quiescent && !pendingService && !retry;
    }

    internal bool CanFinishUpdate(bool pendingService, bool retry, bool hasTask, ConnectionStates.AuthState auth)
    {
        // ExitRequested is expected when committing the approved exit.
        return !pendingService && !retry && !hasTask && !ServiceBusy && !Checking && !Stopping &&
            !Suspended && (auth == ConnectionStates.AuthState.Idle || auth == ConnectionStates.AuthState.Failed);
    }
}
