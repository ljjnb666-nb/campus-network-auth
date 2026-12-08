using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

internal static class HotspotDnsMonitorLauncher
{
    private static int Main(string[] args)
    {
        if (args.Length != 1 || !Regex.IsMatch(args[0], @"\A[A-Za-z0-9+/]+={0,2}\z"))
            return 2;

        string powerShell = Path.Combine(Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo
        {
            FileName = powerShell,
            Arguments = "-NoProfile -NonInteractive -EncodedCommand " + args[0],
            UseShellExecute = false,
            CreateNoWindow = true
        };
        try
        {
            using (Process child = Process.Start(start))
            {
                child.WaitForExit();
                return child.ExitCode;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return 3;
        }
    }
}
