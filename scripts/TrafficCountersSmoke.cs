using System;

internal static class TrafficCountersSmoke
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Main()
    {
        DateTime day = new DateTime(2026, 12, 31);
        var stats = new TrafficCounters(day);
        stats.Record(day, "A", 20, 10);
        stats.Start();
        stats.Record(day, "A", 35, 15);
        stats.Record(day, "A", 50, 20);
        Check(stats.DownToday == 30 && stats.DownSession == 15, "session boundary");
        day = day.AddDays(1);
        Check(stats.RollDay(day) && !stats.RollDay(day) && stats.DownToday == 0, "idle midnight");
        stats.Record(day, "A", 70, 30);
        Check(stats.DownToday == 0 && stats.DownSession == 35, "cross-day interval");
        stats.Record(day, "A", 80, 35);
        stats.Record(day, "B", 200, 60);
        stats.Record(day, "B", 1, 1);
        stats.ResetBaseline();
        stats.Record(day, "B", 50, 20);
        stats.End();
        stats.Record(day, "B", 60, 25);
        Check(stats.DownToday == 20 && stats.UpToday == 10 &&
            stats.DownSession == 45 && stats.UpSession == 20, "route, reset and idle totals");
        Console.WriteLine("PASS traffic day, session, route, reset and resume boundaries");
    }
}
