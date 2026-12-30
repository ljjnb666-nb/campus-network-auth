using System;

internal sealed class AuthTask
{
    internal readonly string Username, Password;
    internal readonly int Channel;
    internal readonly bool Remember;
    internal AuthTask(string username, string password, int channel, bool remember)
    { Username = username; Password = password; Channel = channel; Remember = remember; }
}

// Single-session ownership and retry policy. The window supplies clock and
// link observations, and remains responsible for actual UI and licensed launch.
internal sealed class ConnectionController
{
    internal readonly OperationCoordinator Operations = new OperationCoordinator();
    internal readonly ConnectionRecovery Recovery = new ConnectionRecovery();
    internal AuthTask Active { get; private set; }

    internal bool TryBegin(AuthTask task)
    {
        if (task == null || Active != null || !Operations.Quiescent || Recovery.Waiting) return false;
        Operations.BeginConnection();
        Recovery.BeginConnection();
        Active = task;
        return true;
    }

    internal void Release() { Active = null; }

    internal void Cancel()
    {
        Recovery.Cancel();
        Release();
        Operations.Cancel();
    }

    internal bool MayLaunch(int generation, AuthTask snapshot)
    {
        return Operations.IsCurrent(generation,true,Active!=null) &&
            !Operations.ServiceBusy && !Operations.Stopping && ReferenceEquals(snapshot,Active);
    }

    internal ConnectionRecovery.Plan Schedule(bool enabled)
    {
        var plan = Recovery.Schedule(enabled, Active!=null, Operations.Cancelled ||
            Operations.ExitRequested || Operations.Stopping, Operations.Suspended);
        if (plan == ConnectionRecovery.Plan.Stop) Release();
        return plan;
    }

    internal bool TryRetry(ConnectionStates.AuthState auth, bool linkDown, long now, bool manual, out int wait)
    {
        wait = 0;
        if (!Operations.Quiescent || Operations.Cancelled || Active==null ||
            auth != ConnectionStates.AuthState.RetryScheduled || !Recovery.Waiting) return false;
        if (!manual && Recovery.LinkWaitExpired(linkDown,now))
        {
            Recovery.Cancel();
            Release();
            return false;
        }
        if (Recovery.HoldForLink(linkDown,now,manual)) { wait=1000; return false; }
        if (Recovery.TryConsume(now,manual)) return true;
        wait=(int)Math.Max(1,Recovery.Deadline-now);
        return false;
    }

    // Used by isolated self-tests to model a session already in progress.
    internal void AttachForTest(AuthTask task)
    {
        if (Active != null && !ReferenceEquals(Active,task)) throw new InvalidOperationException();
        Active = task;
    }
}
