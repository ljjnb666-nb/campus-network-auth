using System;
using System.Diagnostics;
using Microsoft.Win32;

// Only synthetic keys beneath a new GUID. Never open the Windows Run key.
internal static class DesktopRegistrySmoke
{
    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Unexpected registry transaction outcome");
    }

    private static void Verify(string path, string login, int value)
    {
        using (var a=Registry.CurrentUser.OpenSubKey(path))
        using (var b=Registry.CurrentUser.OpenSubKey(login))
            Check(Equals(a.GetValue("Theme"),value) && Equals(a.GetValue("AutomaticUpdates"),value) &&
                PreferenceStore.OwnsLogin(PreferenceStore.LoginValue(b),"fixture.exe")== (value==1));
    }

    public static int Main(string[] args)
    {
        Guid id=args.Length==0 ? Guid.NewGuid() : Guid.ParseExact(args[0],"N");
        string root=@"Software\CheZhiTransactionTest-"+id.ToString("N");
        string path=root+@"\Preferences", login=root+@"\LoginFixture";
        if (args.Length!=0)
        {
            PreferenceStore.Transact(path,login,(a,b)=>{
                Check(PreferenceStore.ChangeLogin(b,true,"fixture.exe"));
                a.SetValue("Theme",1);
                a.SetValue("AutomaticUpdates",1);
                Environment.Exit(37);
                return false;
            });
            return 1;
        }
        using (var existing=Registry.CurrentUser.OpenSubKey(root)) Check(existing==null);
        try
        {
            using (var a=Registry.CurrentUser.CreateSubKey(path))
            using (var b=Registry.CurrentUser.CreateSubKey(login))
            {
                a.SetValue("Theme",0);
                a.SetValue("AutomaticUpdates",0);
            }
            using (var child=Process.Start(new ProcessStartInfo(typeof(DesktopRegistrySmoke).Assembly.Location,id.ToString("N"))
                { UseShellExecute=false, CreateNoWindow=true }))
            {
                Check(child.WaitForExit(15000) && child.ExitCode==37);
            }
            Verify(path,login,0);
            foreach (bool commit in new[]{false,true})
            {
                Check(PreferenceStore.Transact(path,login,(a,b)=>{
                    Check(PreferenceStore.ChangeLogin(b,true,"fixture.exe"));
                    PreferenceStore.WithValues(a,(read,write)=>{
                        write("Theme",1);
                        SettingsController.SaveValues(null,read,write,delegate {},true,false);
                    });
                    return commit;
                })==commit);
                Verify(path,login,commit ? 1 : 0);
            }
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(root,false); }
        Console.WriteLine("SETTINGS_CRASH_RECOVERY_PASS");
        return 0;
    }
}
