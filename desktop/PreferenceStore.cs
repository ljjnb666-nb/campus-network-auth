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

    // The login entry has its own owner check. Never write preferences if
    // another command owns the entry, and compensate only our own change.
    internal static bool Commit(bool original, bool requested, Func<bool,bool> changeLogin, Action save)
    {
        bool changed = original != requested;
        if (changed && !changeLogin(requested)) return false;
        try { save(); return true; }
        catch
        {
            if (changed) try { changeLogin(original); } catch { }
            throw;
        }
    }

    internal static void Save(DesktopPreferences settings, Action finish)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(Path))
        {
            SaveValues(settings, name => key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames),
                (name,value) => {
                    if (value == null) key.DeleteValue(name, false);
                    else key.SetValue(name, value, RegistryValueKind.DWord);
                }, finish);
        }
    }

    // Restore only values still owned by this write. Do not overwrite a
    // concurrent edit or replace an unexpected registry type.
    internal static void SaveValues(DesktopPreferences settings, Func<string,object> read,
        Action<string,object> write, Action finish)
    {
        var undo = new System.Collections.Generic.Stack<Action>();
        Action<string,int> set = (name,value) => {
            object prior = read(name);
            if (Object.Equals(prior,value)) return;
            if (prior != null && !(prior is int)) throw new System.IO.IOException("Unexpected preference type");
            undo.Push(() => { if (Object.Equals(read(name),value)) write(name,prior); });
            write(name,value);
            if (!Object.Equals(read(name),value)) throw new System.IO.IOException("Preference readback failed");
        };
        try
        {
            settings.Write(set);
            settings.WriteExperience(set);
            finish();
        }
        catch
        {
            foreach (var restore in undo) try { restore(); } catch { }
            throw;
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
