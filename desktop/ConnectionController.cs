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

    internal enum RetryDecision { Inactive, Wait, Expired, Start }

    internal RetryDecision TryRetry(ConnectionStates.AuthState auth, bool linkDown, long now, bool manual, out int wait)
    {
        wait=0;
        if (Operations.Cancelled || Active==null || auth!=ConnectionStates.AuthState.RetryScheduled || !Recovery.Waiting)
            return RetryDecision.Inactive;
        if (!Operations.Quiescent) { wait=1000; return RetryDecision.Wait; }
        if (!manual && Recovery.LinkWaitExpired(linkDown,now))
        {
            Recovery.Cancel();
            Release();
            return RetryDecision.Expired;
        }
        if (Recovery.HoldForLink(linkDown,now,manual)) { wait=1000; return RetryDecision.Wait; }
        if (Recovery.TryConsume(now,manual)) return RetryDecision.Start;
        wait=(int)Math.Max(1,Recovery.Deadline-now);
        return RetryDecision.Wait;
    }

    // Used by isolated self-tests to model a session already in progress.
    internal void AttachForTest(AuthTask task)
    {
        if (Active != null && !ReferenceEquals(Active,task)) throw new InvalidOperationException();
        Active = task;
    }
}
