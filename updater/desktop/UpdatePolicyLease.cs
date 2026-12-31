using System;
using System.Diagnostics;

// A failed fetch leaves only an already-verified, bounded in-process lease.
// A verified withdrawal or non-mandatory response explicitly clears it.
internal sealed class UpdatePolicyLease
{
    private string requiredVersion;
    private long expiresAtUtc, expiresAtTick;

    internal void Observe(UpdateOffer offer, long utcSeconds, long tick)
    {
        requiredVersion = null;
        if (offer == null || !offer.required || offer.policy_valid_until <= utcSeconds) return;
        long seconds = Math.Min(300, offer.policy_valid_until - utcSeconds);
        expiresAtUtc = offer.policy_valid_until;
        expiresAtTick = tick + seconds * Stopwatch.Frequency;
        requiredVersion = offer.version;
    }

    internal string RequiredVersion(long utcSeconds, long tick)
    {
        return utcSeconds < expiresAtUtc && tick < expiresAtTick ? requiredVersion : null;
    }
}
