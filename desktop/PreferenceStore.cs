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

    internal static void Save(DesktopPreferences settings)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(Path))
        {
            Action<string,int> write = (name,value) => key.SetValue(name,value,RegistryValueKind.DWord);
            settings.Write(write);
            settings.WriteExperience(write);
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
            if (!CanChangeLogin(registered, executable)) return false;
            if (enable) key.SetValue(LoginName, "\"" + executable + "\"");
            else if (registered != null) key.DeleteValue(LoginName, false);
            return true;
        }
    }

#if CHEZHI_PUBLIC_FIRST_INSTALL
    internal static bool AutomaticUpdates()
    {
        return Object.Equals(ReadValue("AutomaticUpdates"), 1);
    }

    internal static void SetAutomaticUpdates(bool enabled)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(Path))
            key.SetValue("AutomaticUpdates", enabled ? 1 : 0, RegistryValueKind.DWord);
    }
#endif
}
