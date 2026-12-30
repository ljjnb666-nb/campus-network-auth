using System;
using Microsoft.Win32;

internal static class PreferenceStore
{
    private const string LoginPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
#if CHEZHI_PUBLIC_FIRST_INSTALL
    internal const string Path = @"Software\CheZhiTech\CampusPublic\Desktop";
    internal const string LoginName = "CheZhiCampusPublic";
#else
    internal const string Path = @"Software\CheZhiTech\Campus\Desktop";
    internal const string LoginName = "CheZhiCampus";
#endif

    internal static DesktopPreferences Load()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(Path))
            return key == null ? DesktopPreferences.Defaults : DesktopPreferences.Read(key.GetValue);
    }

    internal static void WithValues(Action<Func<string,object>,Action<string,object>> apply)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(Path))
        {
            apply(name => key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames),
                (name,value) => {
                    if (value == null) key.DeleteValue(name, false);
                    else key.SetValue(name, value, RegistryValueKind.DWord);
                });
        }
    }

    private static object ReadValue(string name)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(Path))
            return key == null ? null : key.GetValue(name);
    }

    internal static bool TakeTrayHint()
    {
        if (Object.Equals(ReadValue("TrayHintShown"),1)) return false;
        using (var key = Registry.CurrentUser.CreateSubKey(Path))
            key.SetValue("TrayHintShown",1,RegistryValueKind.DWord);
        return true;
    }

    internal static bool SystemDark()
    {
        try
        {
            using(var key=Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                return key!=null && Object.Equals(key.GetValue("AppsUseLightTheme"),0);
        }
        catch(Exception) { return false; }
    }

    internal static string WindowBounds() { return ReadValue("WindowBounds") as string; }
    internal static void SaveBounds(string bounds)
    {
        using(var key=Registry.CurrentUser.CreateSubKey(Path))
            key.SetValue("WindowBounds",bounds,RegistryValueKind.String);
    }

    internal static string LoadDaily() { return ReadValue("Daily") as string; }

    internal static void SaveDaily(TrafficCounters counters)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(Path))
            key.SetValue("Daily", DesktopPreferences.Daily(counters.Day, counters.DownToday, counters.UpToday));
    }

    internal static bool OwnsLogin(object registered, string executable)
    {
        return !String.IsNullOrEmpty(executable) &&
            String.Equals(registered as string, "\"" + executable + "\"", StringComparison.OrdinalIgnoreCase);
    }

    // A same-name entry can belong to a different installation or include custom arguments.
    internal static bool CanChangeLogin(object registered, string executable)
    {
        return !String.IsNullOrEmpty(executable) && (registered == null || OwnsLogin(registered, executable));
    }

    private static object LoginValue(RegistryKey key)
    {
        return key.GetValue(LoginName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    internal static bool LoginEnabled(string executable)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(LoginPath))
            return key != null && OwnsLogin(LoginValue(key), executable);
    }

    internal static bool ChangeLogin(bool enable, string executable)
    {
        using (var key = enable ? Registry.CurrentUser.CreateSubKey(LoginPath) :
            Registry.CurrentUser.OpenSubKey(LoginPath, true))
        {
            if (key == null) return !enable;
            var registered = LoginValue(key);
            if (!CanChangeLogin(registered, executable) ||
                (registered != null && key.GetValueKind(LoginName) != RegistryValueKind.String)) return false;
            if (enable) key.SetValue(LoginName, "\"" + executable + "\"");
            else if (registered != null) key.DeleteValue(LoginName, false);
            var actual = LoginValue(key);
            if (enable ? !OwnsLogin(actual, executable) : actual != null)
                throw new System.IO.IOException("Login entry readback failed");
            return true;
        }
    }

#if CHEZHI_PUBLIC_FIRST_INSTALL
    internal static bool AutomaticUpdates()
    {
        return Object.Equals(ReadValue("AutomaticUpdates"), 1);
    }


#endif
}
