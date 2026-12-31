using System;

// No registry, adapters or UI. The caller supplies the local calendar day.
internal sealed class TrafficCounters
{
    internal DateTime Day { get; private set; }
    internal long DownToday, UpToday;
    internal long DownSession { get; private set; }
    internal long UpSession { get; private set; }
    internal bool InSession { get; private set; }
    private bool previousInSession, skipDailyDelta;
    private string previousRoute;
    private long received, sent;

    internal TrafficCounters(DateTime today) { Day = today.Date; }

    internal void Start()
    {
        if (InSession) return;
        InSession = true;
        previousInSession = false;
        DownSession = UpSession = 0;
    }

    internal void End() { InSession = false; }
    internal void ResetBaseline() { previousRoute = null; }

    internal bool RollDay(DateTime today)
    {
        if (Day == today.Date) return false;
        Day = today.Date;
        DownToday = UpToday = 0;
        // An interval spanning midnight cannot be assigned to either day.
        skipDailyDelta = true;
        return true;
    }

    internal bool Record(DateTime today, string route, long down, long up)
    {
        RollDay(today);
        bool comparable = previousRoute != null && route == previousRoute &&
            down >= received && up >= sent;
        if (comparable)
        {
            if (!skipDailyDelta) { DownToday += down - received; UpToday += up - sent; }
            if (InSession && previousInSession) { DownSession += down - received; UpSession += up - sent; }
        }
        previousInSession = InSession;
        previousRoute = route;
        received = down;
        sent = up;
        skipDailyDelta = false;
        return comparable;
    }
}
