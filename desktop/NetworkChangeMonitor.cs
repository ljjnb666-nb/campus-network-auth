using System;
using System.Net.NetworkInformation;
using System.Threading;

// Subscribe and dispose on the owner thread. Windows can notify from other threads.
internal sealed class NetworkChangeMonitor : IDisposable
{
    private readonly NetworkEvidence evidence;
    private Action<Action> post;
    private Action refresh;
    private bool addressSubscribed, availabilitySubscribed;
    private int queued, availability;
    // Unknown is distinct from an explicit Windows link-down notification.
    internal bool LinkDown { get { return Volatile.Read(ref availability) < 0; } }
    internal void ResetAvailability() { Interlocked.Exchange(ref availability, 0); }
    internal bool Pending { get { return Volatile.Read(ref queued) != 0; } }
    internal bool Subscribed { get { return addressSubscribed || availabilitySubscribed; } }

    internal NetworkChangeMonitor(NetworkEvidence evidence, Action<Action> post, Action refresh)
    {
        this.evidence = evidence;
        this.post = post;
        this.refresh = refresh;
    }

    internal void Start()
    {
        if (refresh == null) return;
        // Evidence expiry remains the fallback if either Windows subscription fails.
        try
        {
            if (!addressSubscribed)
            {
                NetworkChange.NetworkAddressChanged += AddressChanged;
                addressSubscribed = true;
            }
        }
        catch (Exception) { }
        try
        {
            if (!availabilitySubscribed)
            {
                NetworkChange.NetworkAvailabilityChanged += AvailabilityChanged;
                availabilitySubscribed = true;
            }
        }
        catch (Exception) { }
    }

    internal void AddressChanged(object sender, EventArgs args) { Notify(); }
    internal void AvailabilityChanged(object sender, NetworkAvailabilityEventArgs args)
    {
        if (args != null) Interlocked.Exchange(ref availability, args.IsAvailable ? 1 : -1);
        Notify();
    }

    private void Notify()
    {
        var dispatch = Volatile.Read(ref post);
        if (dispatch == null) return;
        // Always invalidate in-flight observations, even when a UI refresh is already queued.
        evidence.Invalidate();
        if (Interlocked.Exchange(ref queued, 1) != 0) return;
        try { dispatch(Dispatch); }
        catch (InvalidOperationException) { Interlocked.Exchange(ref queued, 0); }
    }

    private void Dispatch()
    {
        Interlocked.Exchange(ref queued, 0);
        var callback = Volatile.Read(ref refresh);
        if (callback != null) callback();
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref post, null);
        Interlocked.Exchange(ref refresh, null);
        if (addressSubscribed)
        {
            try { NetworkChange.NetworkAddressChanged -= AddressChanged; addressSubscribed = false; }
            catch (Exception) { }
        }
        if (availabilitySubscribed)
        {
            try { NetworkChange.NetworkAvailabilityChanged -= AvailabilityChanged; availabilitySubscribed = false; }
            catch (Exception) { }
        }
    }
}
