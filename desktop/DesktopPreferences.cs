using System;
using System.Globalization;

// An applied snapshot is independent of both registry handles and live controls.
internal sealed class DesktopPreferences
{
    internal static readonly DesktopPreferences Defaults = new DesktopPreferences(false, true, true, false);
    internal readonly bool PublicPing, Chart, Reconnect, AutoConnect;

    internal DesktopPreferences(bool publicPing, bool chart, bool reconnect, bool autoConnect)
    {
        PublicPing = publicPing;
        Chart = chart;
        Reconnect = reconnect;
        AutoConnect = autoConnect;
    }

    internal static DesktopPreferences Read(Func<string, object> get)
    {
        return new DesktopPreferences(Object.Equals(get("PublicPing"), 1),
            !Object.Equals(get("Chart"), 0), !Object.Equals(get("Reconnect"), 0),
            Object.Equals(get("AutoConnect"), 1));
    }

    // Login and update consent have their own ownership and validation rules.
    internal void Write(Action<string, int> set)
    {
        set("PublicPing", PublicPing ? 1 : 0);
        set("Chart", Chart ? 1 : 0);
        set("Reconnect", Reconnect ? 1 : 0);
        set("AutoConnect", AutoConnect ? 1 : 0);
    }

    internal static string Daily(DateTime day, long down, long up)
    {
        return String.Format(CultureInfo.InvariantCulture, "{0:yyyyMMdd}|{1}|{2}", day, down, up);
    }

    internal static bool TryReadDaily(string value, DateTime today, out long down, out long up)
    {
        down = up = 0;
        if (String.IsNullOrEmpty(value) || value.Length > 64) return false;
        string[] fields = value.Split('|');
        long received, sent;
        if (fields.Length != 3 || fields[0] != today.ToString("yyyyMMdd", CultureInfo.InvariantCulture) ||
            !Int64.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out received) ||
            !Int64.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out sent) ||
            received >= Int64.MaxValue / 2 || sent >= Int64.MaxValue / 2) return false;
        down = received;
        up = sent;
        return true;
    }
}
