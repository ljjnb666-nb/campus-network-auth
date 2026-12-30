#if CHEZHI_LICENSED
using System;
using System.Threading.Tasks;

internal interface ISavedCardRecovery
{
    bool CanRetrySavedVerification { get; }
    bool CanRecheckExistingCard { get; }
    bool DeferFailedAutomaticLease();
    void ArmSavedCardStartupRecovery();
}

// Presentation state only. Permission to launch still requires the live license gate.
internal sealed class LicenseManagement
{
    internal enum Verification { Saved, RetryWithoutLease, Interactive }
    internal bool Pending { get; private set; }
    internal bool Locked { get; private set; }

    internal LicenseManagement(bool locked) { Locked = locked; }

    internal void Begin(bool entry = false)
    {
        if (Pending) throw new InvalidOperationException("License management is already active.");
        Pending = true;
        if (entry) Locked = true;
    }

    internal void End() { Pending = false; }
    internal void Reviewed(bool allowed) { Locked = !allowed; }
    internal void Changed(bool forget, bool succeeded, bool allowed)
    {
        Locked = forget ? (succeeded || Locked) : !allowed;
    }

    internal async Task<bool> VerifyAsync(bool checkSaved, ISavedCardRecovery recovery,
        Func<bool> current, Func<Verification, Task<bool>> verify)
    {
        if (!Pending || !current()) return false;
        if (checkSaved)
        {
            bool ok = await verify(Verification.Saved);
            if (!current()) return false;
            if (ok) return true;
            if (recovery.CanRetrySavedVerification)
            {
                recovery.DeferFailedAutomaticLease();
                ok = await verify(Verification.RetryWithoutLease);
                if (!current()) return false;
                if (ok) return true;
            }
            if (recovery.CanRecheckExistingCard || recovery.CanRetrySavedVerification)
            {
                recovery.ArmSavedCardStartupRecovery();
                return false;
            }
        }
        // One interactive attempt. Never loop modal prompts on a transient failure.
        bool authorized = await verify(Verification.Interactive);
        if (!current()) return false;
        if (!authorized && recovery.CanRecheckExistingCard) recovery.ArmSavedCardStartupRecovery();
        return authorized;
    }
}
#endif
