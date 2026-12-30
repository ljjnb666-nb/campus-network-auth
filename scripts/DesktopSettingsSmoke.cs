using System;
using System.Collections.Generic;
using Close = WindowLifetime.CloseAction;

// No registry access, WinForms, process launch or installation.
internal static class DesktopSettingsSmoke
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Preferences()
    {
        var values = new Dictionary<string, object>();
        Func<string, object> get = name => values.ContainsKey(name) ? values[name] : null;
        var empty = DesktopPreferences.Read(get);
        Check(!empty.PublicPing && empty.Chart && empty.Reconnect && !empty.AutoConnect, "defaults");
        values["PublicPing"] = "1";
        values["AutoConnect"] = true;
        var malformed = DesktopPreferences.Read(get);
        Check(!malformed.AutoConnect && !malformed.PublicPing, "non-DWORD opt-in");
        for (int flags = 0; flags < 16; flags++)
        {
            var p = new DesktopPreferences((flags & 1) != 0, (flags & 2) != 0,
                (flags & 4) != 0, (flags & 8) != 0);
            p.Write((name, value) => values[name] = value);
            var restored = DesktopPreferences.Read(get);
            Check(restored.Chart == p.Chart && restored.PublicPing == p.PublicPing &&
                restored.Reconnect == p.Reconnect && restored.AutoConnect == p.AutoConnect,
                "preference round trip");
        }
        Check(values.Count == 4 && get("AutomaticUpdates") == null, "unrelated setting changed");
        var experience = new Dictionary<string,object>();
        new DesktopPreferences(false,true,true,false,extendedWait:true).WriteExperience((key,value)=>experience[key]=value);
        Check(!empty.ExtendedWait && DesktopPreferences.Read(name=>experience.ContainsKey(name)?experience[name]:null).ExtendedWait,
            "extended wait preference");
        try
        {
            DesktopPreferences.Defaults.Write((name, value) => {
                if (name == "Reconnect") throw new UnauthorizedAccessException();
                values[name] = value;
            });
            throw new Exception("partial failure suppressed");
        }
        catch (UnauthorizedAccessException) { }
        var partial = DesktopPreferences.Read(get);
        Check(!partial.PublicPing && partial.AutoConnect, "partial write reload");
        var day = new DateTime(2026, 12, 31);
        long down, up;
        string daily = DesktopPreferences.Daily(day, 123, 45);
        Check(daily == "20261231|123|45" && DesktopPreferences.TryReadDaily(daily, day, out down, out up)
            && down == 123 && up == 45, "legacy daily value");
        foreach (string value in new[] { null, "20261230|1|1", "20261231|-1|5", "20261231|1|2|3",
            "20261231|42|9223372036854775807", "20261231|1|oops" })
            Check(!DesktopPreferences.TryReadDaily(value, day, out down, out up) && down == 0 && up == 0,
                "invalid daily counters");
        Check(!empty.QuietStart && empty.CloseToTray && !empty.NotifyConnected && empty.NotifyOffline &&
            empty.NotifyFailed && empty.NotifyRestored && empty.TrayHint, "tray defaults");
        var changed = new DesktopPreferences(false,true,true,false,true,false,true,false,false,false,false);
        changed.WriteExperience((name,value) => values[name]=value);
        var tray=DesktopPreferences.Read(get);
        Check(tray.QuietStart && !tray.CloseToTray && tray.NotifyConnected && !tray.NotifyOffline &&
            !tray.NotifyFailed && !tray.NotifyRestored && !tray.TrayHint, "tray persistence");
        Check(empty.RememberWindow && !empty.FollowTheme && !empty.BinaryUnits, "appearance defaults");
        new DesktopPreferences(false,true,true,false, binaryUnits:true, rememberWindow:false, followTheme:true)
            .WriteExperience((key,value) => values[key]=value);
        var display=DesktopPreferences.Read(get);
        Check(display.BinaryUnits && !display.RememberWindow && display.FollowTheme,"appearance persistence");
        foreach (ThemeMode mode in Enum.GetValues(typeof(ThemeMode)))
        {
            new DesktopPreferences(false,true,true,false,theme:mode).WriteExperience((key,value) => values[key]=value);
            var restored=DesktopPreferences.Read(get);
            Check(restored.Theme==mode && restored.UseDark(false,false)==(mode==ThemeMode.Dark) &&
                restored.UseDark(true,false)==(mode!=ThemeMode.Light) && !restored.UseDark(true,true),"theme persistence and resolution");
        }
        values.Remove("DarkTheme");
        Check(DesktopPreferences.Read(get).FollowTheme,"legacy system theme");
        bool loginFixture=false, wroteFixture=false;
        Check(!SettingsController.Commit(false,true,value=>false,()=>wroteFixture=true) && !wroteFixture,
            "foreign login prevented commit");
        try
        {
            SettingsController.Commit(false,true,value=>{loginFixture=value;return true;},
                ()=>{throw new System.IO.IOException("fixture");});
            throw new Exception("save failure swallowed");
        }
        catch (System.IO.IOException) { Check(!loginFixture,"login compensation"); }
        var mock = new System.Collections.Generic.Dictionary<string,object>();
        mock["Chart"]=0;
        bool rolledBack=false;
        try
        {
            SettingsController.SaveValues(DesktopPreferences.Defaults,
                key => mock.ContainsKey(key) ? mock[key] : null,
                (key,value) => { if (value==null) mock.Remove(key); else mock[key]=value; },
                () => { throw new System.IO.IOException("fixture"); });
        }
        catch (System.IO.IOException) { rolledBack=true; }
        Check(rolledBack && mock.Count==1 && Object.Equals(mock["Chart"],0),"settings rollback");
        Func<string,object> read = key => mock.ContainsKey(key) ? mock[key] : null;
        Action<string,object> write = (key,value) => { if (value==null) mock.Remove(key); else mock[key]=value; };
        mock.Clear();
        mock["AutomaticUpdates"]=0;
        loginFixture=false;
        try
        {
            SettingsController.Commit(false,true,value=>{loginFixture=value;return true;},
                ()=>SettingsController.SaveValues(DesktopPreferences.Defaults,read,write,
                    ()=>{ Check(Object.Equals(read("AutomaticUpdates"),1),"consent missing"); throw new System.IO.IOException(); },
                    true,false),()=>loginFixture);
            throw new Exception("failed save accepted");
        }
        catch (System.IO.IOException) { }
        Check(!loginFixture && mock.Count==1 && Object.Equals(read("AutomaticUpdates"),0),"full compensation");
        try
        {
            SettingsController.SaveValues(DesktopPreferences.Defaults,read,write,
                ()=>mock["AutomaticUpdates"]=42,true,false);
            throw new Exception("external change accepted");
        }
        catch (SettingsController.RollbackException) { }
        Check(mock.Count==1 && Object.Equals(read("AutomaticUpdates"),42),"external edit overwritten");
        mock.Clear();
        try
        {
            SettingsController.SaveValues(DesktopPreferences.Defaults,read,write,delegate {},false,true);
            throw new Exception("stale consent accepted");
        }
        catch (System.IO.IOException) { Check(mock.Count==0,"snapshot mutated"); }
        try
        {
            SettingsController.Commit(false,true,value=>true,()=>{throw new Exception("unchecked login");},()=>false);
            throw new Exception("login mismatch accepted");
        }
        catch (System.IO.IOException) { }
        try
        {
            SettingsController.Commit(false,true,value=>value,()=>{throw new System.IO.IOException();});
            throw new Exception("login rollback failure hidden");
        }
        catch (SettingsController.RollbackException) { }
        SettingsController.SaveValues(DesktopPreferences.Defaults,read,write,delegate {},true,false);
        Check(Object.Equals(read("AutomaticUpdates"),1) && mock.ContainsKey("Chart"),"combined save");
        mock["Chart"]=0;
        try
        {
            SettingsController.SaveValues(DesktopPreferences.Defaults,read,write,delegate {},false,true,DesktopPreferences.Defaults);
            throw new Exception("stale page accepted");
        }
        catch (System.IO.IOException) { Check(Object.Equals(read("Chart"),0) && Object.Equals(read("AutomaticUpdates"),1),"stale preferences overwritten"); }
        Console.WriteLine("SETTINGS_TRANSACTION_PASS cases=7");
        const string exe = @"C:\test path\app.exe";
        Check(PreferenceStore.OwnsLogin("\"" + exe.ToUpperInvariant() + "\"", exe)
            && !PreferenceStore.OwnsLogin("\"" + exe + "\" --other", exe)
            && !PreferenceStore.OwnsLogin(null, exe), "login entry ownership");
        Check(PreferenceStore.CanChangeLogin(null, exe)
            && PreferenceStore.CanChangeLogin("\"" + exe + "\"", exe)
            && !PreferenceStore.CanChangeLogin("\"" + exe + "\" --other", exe)
            && !PreferenceStore.CanChangeLogin("\"C:\\elsewhere\\app.exe\"", exe)
            && !PreferenceStore.CanChangeLogin(42, exe)
            && !PreferenceStore.CanChangeLogin(null, ""), "login entry conflict");
#if CHEZHI_PUBLIC_FIRST_INSTALL
        Check(PreferenceStore.LoginName == "CheZhiCampusPublic" &&
            PreferenceStore.Path == @"Software\CheZhiTech\CampusPublic\Desktop", "public preferences");
#else
        Check(PreferenceStore.LoginName == "CheZhiCampus" &&
            PreferenceStore.Path == @"Software\CheZhiTech\Campus\Desktop", "standard preferences");
#endif
    }

    private static void Commands()
    {
        var idle = ConnectionStates.DecideOperations(false, false, false, false, false, false, false, false);
        var normal = new OperationView(idle, false, false, false, false, true, false);
        Check(normal.Connect && normal.Prepare && normal.Restore && !normal.Stop &&
            normal.AuthorizationCaption == null, "idle commands");
        var locked = new OperationView(idle, false, true, false, false, true, true);
        Check(locked.Connect && !locked.Prepare && locked.Restore && locked.AuthorizationCaption == "重新核验授权",
            "recheck and recovery");
        var busy = new OperationView(idle, false, true, true, true, true, true);
        Check(!busy.Connect && !busy.Prepare && busy.Restore && !busy.Activate, "management in progress");
        var loading = new OperationView(idle, true, false, false, false, true, false);
        Check(!loading.Connect && !loading.Prepare && loading.Restore, "loading credentials");
        var forced = ConnectionStates.DecideOperations(false, false, false, true, true, true, true, true);
        var stop = new OperationView(forced, false, false, false, false, false, false);
        Check(stop.Stop && stop.Force && stop.StopCaption == "强制结束" && !stop.Connect, "force availability");
        var waiting = ConnectionStates.DecideOperations(false, false, true, false, false, false, false, false);
        Check(new OperationView(waiting, false, false, false, false, true, false).StopCaption == "取消重试",
            "retry action");
    }

    private static void Main()
    {
        Preferences();
        Commands();
        Check(WindowLifetime.Decide(false, true, false, true, true, false) == Close.Hide, "tray");
        Check(WindowLifetime.Decide(true, false, false, true, true, false) == Close.SystemExit, "shutdown");
        Check(WindowLifetime.Decide(false, true, true, true, true, false) == Close.WaitForService, "service");
        Check(WindowLifetime.Decide(false, true, true, false, false, false) == Close.Exit, "idle exit");
        Check(WindowLifetime.Decide(false, true, true, false, true, false) == Close.ConfirmStop, "confirmed exit");
        Check(WindowLifetime.Decide(false, true, true, false, true, true) == Close.WaitForStop, "already stopping");
        Check(WindowLifetime.StopGraceSeconds == 100, "grace period");
        Check(WindowLifetime.AllowStartup(true, false) && !WindowLifetime.AllowStartup(false, false) &&
            !WindowLifetime.AllowStartup(true, true), "skip one startup");
        Check(WindowLifetime.ShouldObserveIdle(true, 0) && !WindowLifetime.ShouldObserveIdle(false, 29999) &&
            WindowLifetime.ShouldObserveIdle(false, 30000), "background interval");
        Console.WriteLine("PASS preferences, login ownership, operation view and window lifetime");
    }
}
