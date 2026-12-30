using System;
using System.Collections.Generic;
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

    internal sealed class RollbackException : System.IO.IOException
    {
        internal RollbackException(Exception error) : base("Settings restoration could not be confirmed.",error) {}
    }

    // Own the login change until the preferences and consent have been read back.
    internal static bool Commit(bool original, bool requested, Func<bool,bool> changeLogin, Action save,
        Func<bool> readLogin = null)
    {
        bool changed = original != requested;
        if (readLogin != null && readLogin() != original) return false;
        try
        {
            if (changed && !changeLogin(requested)) return false;
            if (readLogin != null && readLogin() != requested)
                throw new System.IO.IOException("Login entry readback failed");
            save();
            return true;
        }
        catch (Exception error)
        {
            if (changed)
            {
                try
                {
                    if ((readLogin == null || readLogin() != original) && !changeLogin(original))
                        throw new System.IO.IOException();
                    if (readLogin != null && readLogin() != original) throw new System.IO.IOException();
                }
                catch { throw new RollbackException(error); }
            }
            throw;
        }
    }

    internal static bool SaveSettings(DesktopPreferences settings, DesktopPreferences original, string executable, bool originalLogin,
        bool requestedLogin, bool? updates, bool? priorUpdates)
    {
        Func<bool> readLogin = () => LoginEnabled(executable);
        return Commit(originalLogin, requestedLogin, enable => ChangeLogin(enable,executable),
            () => Save(settings, original, updates, priorUpdates, () => {
                if (readLogin() != requestedLogin) throw new System.IO.IOException("Login entry changed");
            }), readLogin);
    }

    private static void Save(DesktopPreferences settings, DesktopPreferences original, bool? updates, bool? priorUpdates, Action finish)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(Path))
        {
            SaveValues(settings, name => key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames),
                (name,value) => {
                    if (value == null) key.DeleteValue(name, false);
                    else key.SetValue(name, value, RegistryValueKind.DWord);
                }, finish, updates, priorUpdates, original);
        }
    }

    // Snapshot every value before writing. Roll back only values we still own.
    internal static void SaveValues(DesktopPreferences settings, Func<string,object> read,
        Action<string,object> write, Action finish, bool? updates = null, bool? priorUpdates = null, DesktopPreferences original = null)
    {
        var before = new Dictionary<string,object>();
        var values = new List<KeyValuePair<string,int>>();
        var undo = new Stack<KeyValuePair<string,int>>();
        Action<string,int> stage = (name,value) => {
            object prior = read(name);
            if (prior != null && !(prior is int)) throw new System.IO.IOException("Unexpected preference type");
            before.Add(name,prior);
            values.Add(new KeyValuePair<string,int>(name,value));
        };
        if (settings != null) { settings.Write(stage); settings.WriteExperience(stage); }
        if (original != null)
        {
            var current = DesktopPreferences.Read(name => before[name]);
            var expected = new Dictionary<string,int>();
            original.Write(expected.Add);
            original.WriteExperience(expected.Add);
            Action<string,int> verify = (name,value) => {
                if (expected[name]!=value) throw new System.IO.IOException("Preferences modified since loading");
            };
            current.Write(verify);
            current.WriteExperience(verify);
        }
        if (updates.HasValue)
        {
            stage("AutomaticUpdates", updates.Value ? 1 : 0);
            if (priorUpdates.HasValue && Object.Equals(before["AutomaticUpdates"],1) != priorUpdates.Value)
                throw new System.IO.IOException("Update consent changed");
        }
        try
        {
            foreach (var item in values)
            {
                if (Object.Equals(before[item.Key],item.Value)) continue;
                if (!Object.Equals(read(item.Key),before[item.Key])) throw new System.IO.IOException("Preference changed");
                undo.Push(item);
                write(item.Key,item.Value);
                if (!Object.Equals(read(item.Key),item.Value)) throw new System.IO.IOException("Preference readback failed");
            }
            finish();
            foreach (var item in values)
                if (!Object.Equals(read(item.Key),item.Value)) throw new System.IO.IOException("Preference changed");
        }
        catch (Exception error)
        {
            bool restored = true;
            foreach (var item in undo)
            {
                try
                {
                    object prior = before[item.Key];
                    if (Object.Equals(read(item.Key),item.Value)) write(item.Key,prior);
                    if (!Object.Equals(read(item.Key),prior)) restored = false;
                }
                catch { restored = false; }
            }
            if (!restored) throw new RollbackException(error);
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

    internal static void SetAutomaticUpdates(bool enabled)
    {
        Save(null,null,enabled,null,delegate {});
    }
#endif
}
