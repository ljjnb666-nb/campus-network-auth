using System;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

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

    // Closing the last uncommitted KTM handle (including process exit)
    // discards both keys. Never fall back to independent writes.
    [DllImport("KtmW32.dll", ExactSpelling=true, SetLastError=true)]
    private static extern SafeFileHandle CreateTransaction(IntPtr attributes, IntPtr id, uint options,
        uint isolation, uint flags, uint timeout, IntPtr description);
    [DllImport("KtmW32.dll", ExactSpelling=true, SetLastError=true)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern int RegCreateKeyTransactedW(IntPtr root, string name, int reserved, IntPtr className,
        int options, int access, IntPtr security, out SafeRegistryHandle key, IntPtr disposition,
        SafeFileHandle transaction, IntPtr extended);

    private static RegistryKey OpenSettingsKey(SafeFileHandle transaction, string path)
    {
        SafeRegistryHandle handle;
        const int queryAndSet=0x0001 | 0x0002;
        int error=RegCreateKeyTransactedW(new IntPtr(unchecked((int)0x80000001)),path,0,IntPtr.Zero,
            0,queryAndSet,IntPtr.Zero,out handle,IntPtr.Zero,transaction,IntPtr.Zero);
        if (error!=0) throw new System.ComponentModel.Win32Exception(error);
        try { return RegistryKey.FromHandle(handle); }
        catch { handle.Dispose(); throw; }
    }

    internal static bool AtomicSave(bool changeLogin, Func<RegistryKey,RegistryKey,bool> stage)
    {
        try { return Transact(Path,changeLogin ? LoginPath : null,stage); }
        catch (System.ComponentModel.Win32Exception error) { throw new TransactionException(error); }
        catch (DllNotFoundException error) { throw new TransactionException(error); }
        catch (EntryPointNotFoundException error) { throw new TransactionException(error); }
    }

    internal sealed class TransactionException : System.IO.IOException
    {
        internal TransactionException(Exception cause) : base("Registry transaction unavailable or failed.",cause) {}
    }

    internal static bool Transact(string path, string loginPath, Func<RegistryKey,RegistryKey,bool> stage)
    {
        using (var transaction=CreateTransaction(IntPtr.Zero,IntPtr.Zero,0,0,0,0,IntPtr.Zero))
        {
            if (transaction.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            using (var key=OpenSettingsKey(transaction,path))
            using (var login=loginPath==null ? null : OpenSettingsKey(transaction,loginPath))
                if (!stage(key,login)) return false;
            if (!CommitTransaction(transaction)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return true;
        }
    }

    internal static void WithValues(RegistryKey key, Action<Func<string,object>,Action<string,object>> apply)
    {
        apply(name => key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames),
            (name,value) => {
                if (value == null) key.DeleteValue(name, false);
                else key.SetValue(name, value, RegistryValueKind.DWord);
            });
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

    internal static object LoginValue(RegistryKey key)
    {
        return key.GetValue(LoginName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    internal static bool LoginEnabled(string executable)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(LoginPath))
            return key != null && OwnsLogin(LoginValue(key), executable);
    }

    internal static void RemoveLogin(string executable)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(LoginPath, true))
        {
            if (key != null) ChangeLogin(key, false, executable);
        }
    }

    internal static bool ChangeLogin(RegistryKey key, bool enable, string executable)
    {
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

#if CHEZHI_PUBLIC_FIRST_INSTALL
    internal static bool AutomaticUpdates()
    {
        return Object.Equals(ReadValue("AutomaticUpdates"), 1);
    }


#endif
}
