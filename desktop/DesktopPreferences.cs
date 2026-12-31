using System;
using System.Globalization;

// An applied snapshot is independent of both registry handles and live controls.
internal enum ThemeMode { Light, Dark, SystemDefault }

internal sealed class DesktopPreferences
{
    internal static readonly DesktopPreferences Defaults = new DesktopPreferences(false, true, true, false);
    internal readonly bool PublicPing, Chart, Reconnect, AutoConnect, ExtendedWait;

    internal readonly bool BinaryUnits, RememberWindow;
    internal readonly ThemeMode Theme;
    internal bool FollowTheme { get { return Theme == ThemeMode.SystemDefault; } }
    internal bool UseDark(bool systemDark, bool highContrast)
    {
        return ResolveDark(Theme, systemDark, highContrast);
    }
    internal static bool ResolveDark(ThemeMode theme, bool systemDark, bool highContrast)
    {
        return !highContrast && (theme == ThemeMode.Dark || (theme == ThemeMode.SystemDefault && systemDark));
    }
    internal readonly bool QuietStart, CloseToTray, NotifyConnected, NotifyOffline, NotifyFailed, NotifyRestored, TrayHint;

    internal DesktopPreferences(bool publicPing, bool chart, bool reconnect, bool autoConnect,
        bool quietStart=false, bool closeToTray=true, bool notifyConnected=false, bool notifyOffline=true,
        bool notifyFailed=true, bool notifyRestored=true, bool trayHint=true, bool binaryUnits=false, bool rememberWindow=true, bool followTheme=false, ThemeMode theme=ThemeMode.Light,
        bool extendedWait=false)
    {
        BinaryUnits=binaryUnits; RememberWindow=rememberWindow; Theme=followTheme ? ThemeMode.SystemDefault : theme;
        QuietStart=quietStart; CloseToTray=closeToTray; NotifyConnected=notifyConnected;
        NotifyOffline=notifyOffline; NotifyFailed=notifyFailed; NotifyRestored=notifyRestored; TrayHint=trayHint;
        PublicPing = publicPing;
        Chart = chart;
        Reconnect = reconnect;
        ExtendedWait = extendedWait;
        AutoConnect = autoConnect;
    }

    internal static DesktopPreferences Read(Func<string, object> get)
    {
        return new DesktopPreferences(Object.Equals(get("PublicPing"), 1),
            !Object.Equals(get("Chart"), 0), !Object.Equals(get("Reconnect"), 0),
            Object.Equals(get("AutoConnect"), 1), Object.Equals(get("QuietStart"), 1),
            !Object.Equals(get("CloseToTray"), 0), Object.Equals(get("NotifyConnected"), 1),
            !Object.Equals(get("NotifyOffline"), 0), !Object.Equals(get("NotifyFailed"), 0),
            !Object.Equals(get("NotifyRestored"), 0), !Object.Equals(get("TrayHint"), 0), Object.Equals(get("BinaryUnits"),1),
            !Object.Equals(get("RememberWindow"),0), Object.Equals(get("FollowTheme"),1),
            Object.Equals(get("DarkTheme"),1) ? ThemeMode.Dark : ThemeMode.Light,
            Object.Equals(get("ExtendedLinkWait"),1));
    }

    // Login and update consent have their own ownership and validation rules.
    internal void Write(Action<string, int> set)
    {
        set("PublicPing", PublicPing ? 1 : 0);
        set("Chart", Chart ? 1 : 0);
        set("Reconnect", Reconnect ? 1 : 0);
        set("AutoConnect", AutoConnect ? 1 : 0);
    }

    internal void WriteExperience(Action<string,int> set)
    {
        set("ExtendedLinkWait",ExtendedWait ? 1 : 0);
        set("RememberWindow",RememberWindow ? 1 : 0);
        set("FollowTheme",FollowTheme ? 1 : 0);
        set("DarkTheme",Theme == ThemeMode.Dark ? 1 : 0);
        set("BinaryUnits",BinaryUnits ? 1 : 0);
        set("QuietStart",QuietStart ? 1 : 0);
        set("CloseToTray",CloseToTray ? 1 : 0);
        set("NotifyConnected",NotifyConnected ? 1 : 0);
        set("NotifyOffline",NotifyOffline ? 1 : 0);
        set("NotifyFailed",NotifyFailed ? 1 : 0);
        set("NotifyRestored",NotifyRestored ? 1 : 0);
        set("TrayHint",TrayHint ? 1 : 0);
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
