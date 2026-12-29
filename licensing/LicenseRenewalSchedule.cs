using System;
using Chezhi.Licensing;

// UI-independent scheduling policy. Never grants authorization.
internal sealed class LicenseRenewalSchedule
{
    private long due;
    private bool armed, invalidationDeferred;
    private int idleChecksRemaining, storeRetries;
    internal bool Due(long now,bool activeSession=true)
    {return armed && now>=due && (activeSession || idleChecksRemaining>0);}
#if CHEZHI_LICENSE_UI_TEST
    internal void FixtureMakeDue(long now){due=now;}
#endif
    internal void Reset(){armed=false;due=0;invalidationDeferred=false;idleChecksRemaining=0;storeRetries=0;}

    // Transient contention precedes dispatch. Never treat it as a grant
    // or as a reason to retry a signed rejection or a damaged record.
    internal bool RetryBusyStore(long now)
    {
        if(storeRetries>=3) { armed=false;idleChecksRemaining=0;return false; }
        long delay=15000L << storeRetries++;
        due=now>Int64.MaxValue-delay?Int64.MaxValue:now+delay;
        armed=true;invalidationDeferred=false;idleChecksRemaining=1;
        return true;
    }
    internal void Record(AuthorizationPhase phase,long now)
    {
        storeRetries=0;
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
    // Only the saved-card startup recovery path requests this bounded
    // budget. A transient endpoint outage need not change any interface.
    internal void ArmStartupRecovery(AuthorizationPhase phase)
    {
        if(armed&&idleChecksRemaining==0&&
            (phase==AuthorizationPhase.NetworkUnavailable||phase==AuthorizationPhase.RetryLater))
            idleChecksRemaining=3;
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

// One shared projection of already-verified authorization evidence.
// Neither this projection nor a renewal timer creates a grant.
internal enum DesktopAuthorizationAccess
{
    RecoveryOnly, Online, Offline, Rejected, SecurityBlocked, Stopped
}

internal static class DesktopAuthorizationPolicy
{
    internal static DesktopAuthorizationAccess Project(AuthorizationPhase phase,bool online,bool offline)
    {
        switch(phase)
        {
            case AuthorizationPhase.Stopped:return DesktopAuthorizationAccess.Stopped;
            case AuthorizationPhase.Denied:return DesktopAuthorizationAccess.Rejected;
            case AuthorizationPhase.SecurityError:
            case AuthorizationPhase.LocalError:
            case AuthorizationPhase.RecoveryRequired:return DesktopAuthorizationAccess.SecurityBlocked;
            case AuthorizationPhase.Authorized:
                return online?DesktopAuthorizationAccess.Online:DesktopAuthorizationAccess.RecoveryOnly;
            case AuthorizationPhase.NetworkUnavailable:
            case AuthorizationPhase.RetryLater:
                return offline?DesktopAuthorizationAccess.Offline:DesktopAuthorizationAccess.RecoveryOnly;
            default:return DesktopAuthorizationAccess.RecoveryOnly;
        }
    }
    internal static bool AllowsProtectedOperation(DesktopAuthorizationAccess access)
    {
        return access==DesktopAuthorizationAccess.Online||access==DesktopAuthorizationAccess.Offline;
    }

    // Called only with metadata verified for the SAME card, device, scope
    // and signer. Scheduling is separate from admission and persistence.
    // The future lease exchange must still be authenticated and atomic.
    internal const long AutomaticLeaseSeconds=7*24*60*60;
    internal const long LeaseRefreshSeconds=24*60*60;
    internal static bool ShouldRefreshLease(LicenseMetadata online,LicenseMetadata lease,long utc)
    {
        if(online==null||!online.IsValid(utc))return false;
        if(lease==null)return true;
        if(lease.Revision>online.Revision)return false; // reject rollback elsewhere
        if(lease.Revision<online.Revision||lease.LicenseExpiresAt!=online.LicenseExpiresAt)return true;
        if(lease.IssuedAt<=0||lease.IssuedAt>utc||lease.ExpiresAt<=lease.IssuedAt||
            lease.ExpiresAt-lease.IssuedAt>AutomaticLeaseSeconds||
            (lease.LicenseExpiresAt!=0&&lease.ExpiresAt>lease.LicenseExpiresAt))return true;
        if(utc>=lease.ExpiresAt)return true;
        // Already covers the entire remaining paid term: another request
        // cannot extend this lease. Avoid daily renewals near card expiry.
        if(lease.LicenseExpiresAt!=0&&lease.ExpiresAt==lease.LicenseExpiresAt)return false;
        return utc-lease.IssuedAt>=LeaseRefreshSeconds;
    }
}
