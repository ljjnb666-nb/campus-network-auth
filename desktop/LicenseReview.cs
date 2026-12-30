#if CHEZHI_LICENSED
using System;
using System.Threading.Tasks;

// Called on one UI synchronization context. A slow renewal may outlive
// several timer ticks. Only a current result can change the presentation.
// Admission for protected operations always stays with DesktopLicenseGate.
internal sealed class LicenseReview
{
    internal enum Action { None, Unlock, Reject, Warn }
    private bool pending;

    internal async Task<Action> CheckAsync(bool activeSession, bool locked,
        Func<bool, Task<bool>> renew, Func<bool> stillCurrent, Func<DesktopAuthorizationAccess> readAccess)
    {
        if (pending || !stillCurrent()) return Action.None;
        pending = true;
        try
        {
            bool attempted = await renew(activeSession || !locked);
            if (!stillCurrent()) return Action.None;
            var access = readAccess();
            if (DesktopAuthorizationPolicy.AllowsProtectedOperation(access))
                return attempted && locked ? Action.Unlock : Action.None;
            if (!locked && access == DesktopAuthorizationAccess.Rejected)
                return Action.Reject;
            return attempted ? Action.Warn : Action.None;
        }
        finally { pending = false; }
    }
}
#endif
