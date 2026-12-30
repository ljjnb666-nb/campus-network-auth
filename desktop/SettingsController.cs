using System;
using System.Collections.Generic;

// Registry access is isolated in PreferenceStore. Decisions and compensation
// use injected operations so faults can be exercised without touching HKCU.
internal static class SettingsController
{
    internal static bool SaveSettings(DesktopPreferences settings, DesktopPreferences original, string executable, bool originalLogin,
        bool requestedLogin, bool? updates, bool? priorUpdates)
    {
        return PreferenceStore.AtomicSave(originalLogin!=requestedLogin,(key,login) => {
            Func<bool> readLogin = () => login==null ? PreferenceStore.LoginEnabled(executable) :
                PreferenceStore.OwnsLogin(PreferenceStore.LoginValue(login),executable);
            return Commit(originalLogin, requestedLogin, enable => PreferenceStore.ChangeLogin(login,enable,executable),
                () => PreferenceStore.WithValues(key,(read,write) => SaveValues(settings, read, write, () => {
                    if (readLogin() != requestedLogin) throw new System.IO.IOException("Login entry changed");
                }, updates, priorUpdates, original)), readLogin);
        });
    }

    internal static void SetAutomaticUpdates(bool enabled)
    {
        PreferenceStore.AtomicSave(false,(key,login) => {
            PreferenceStore.WithValues(key,(read,write) => SaveValues(null,read,write,delegate {},enabled));
            return true;
        });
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
}
