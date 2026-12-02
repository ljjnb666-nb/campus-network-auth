using System;
using System.Diagnostics;

internal static class UpdatePolicySmoke
{
    private static int Main()
    {
        var lease = new UpdatePolicyLease();
        const long now = 1000;
        long start = Stopwatch.Frequency;
        if (lease.RequiredVersion(now, start) != null) return 1;
        var offer = new UpdatePanel.Offer { version = "1.3.0", required = true, policy_valid_until = now + 1000 };
        lease.Observe(offer, now, start);
        if (lease.RequiredVersion(now + 30, start + 30 * Stopwatch.Frequency) != "1.3.0") return 2;
        // The distribution service disappeared and no new evidence arrived.
        if (lease.RequiredVersion(now + 300, start + 300 * Stopwatch.Frequency) != null) return 3;
        lease.Observe(offer, now, start);
        lease.Observe(null, now + 3, start + 3 * Stopwatch.Frequency);
        if (lease.RequiredVersion(now + 3, start + 3 * Stopwatch.Frequency) != null) return 4;
        offer.policy_valid_until = now + 3;
        lease.Observe(offer, now, start);
        if (lease.RequiredVersion(now + 3, start + Stopwatch.Frequency) != null) return 5;
        lease.Observe(offer, now + 4, start + 4 * Stopwatch.Frequency);
        if (lease.RequiredVersion(now + 4, start + 4 * Stopwatch.Frequency) != null) return 6;
        Console.WriteLine("PASS mandatory update policy expires after distribution outage and clears on withdrawal");
        return 0;
    }
}
