using System;
using Chezhi.Licensing;

// UI-independent scheduling policy. Never grants authorization.
internal sealed class LicenseRenewalSchedule
{
    private long due;
    private bool armed, invalidationDeferred;
    private int idleChecksRemaining;
    internal bool Due(long now,bool activeSession=true)
    {return armed && now>=due && (activeSession || idleChecksRemaining>0);}
    internal void Reset(){armed=false;due=0;invalidationDeferred=false;idleChecksRemaining=0;}
    internal void Record(AuthorizationPhase phase,long now)
    {
        long delay;
        switch(phase)
        {
            case AuthorizationPhase.Authorized:delay=120000;idleChecksRemaining=0;break;
            case AuthorizationPhase.NetworkUnavailable:
            case AuthorizationPhase.RetryLater:
            case AuthorizationPhase.NeedsVerification:
            case AuthorizationPhase.Expired:
                delay=60000;
                if(idleChecksRemaining>0)idleChecksRemaining--;
                break;
            default:Reset();return;
        }
        due=now>Int64.MaxValue-delay?Int64.MaxValue:now+delay;
        armed=true;invalidationDeferred=false;
    }
    // Invalidation requires fresh proof, not necessarily an immediate network
    // request on every interface event. Preserve any longer retry backoff,
    // but repeated notifications must not postpone a scheduled check forever.
    internal void Invalidate(long now,bool recheckWhenIdle=false)
    {
        if(!armed)return;
        if(recheckWhenIdle&&idleChecksRemaining==0)idleChecksRemaining=3;
        if(invalidationDeferred)return;
        invalidationDeferred=true;
        long earliest=now>Int64.MaxValue-60000?Int64.MaxValue:now+60000;
        if(due<earliest)due=earliest;
    }
}
