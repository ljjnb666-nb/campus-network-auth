using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

internal static class DesktopUpdateHealth
{
    internal static string GetNonce(string[] args)
    {
        if (args.Length != 2 || args[0] != "--chezhi-update-health" || args[1].Length != 64)
            return null;
        foreach (char c in args[1])
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return null;
        return Console.IsInputRedirected && Console.IsOutputRedirected ? args[1] : null;
    }

    internal static string StartupDisplay { get; private set; }

    internal static bool WaitForCommit(string version, string nonce)
    {
        try
        {
            var input = Console.OpenStandardInput();
            var output = Console.OpenStandardOutput();
            var receipt = Encoding.ASCII.GetBytes("health-v1 " + version + " " + nonce + "\n");
            output.Write(receipt, 0, receipt.Length);
            output.Flush();

            var response = Task.Run(delegate {
                foreach (byte expected in Encoding.ASCII.GetBytes("commit\n"))
                    if (input.ReadByte() != expected) return false;
                return true;
            });
            if (!response.Wait(TimeSpan.FromSeconds(35)) || !response.Result) return false;
            StartupDisplay = Environment.GetEnvironmentVariable("CHEZHI_UPDATE_DISPLAY") ?? "confirmed";
            return true;
        }
        catch (IOException) { return false; }
        catch (AggregateException) { return false; }
    }
}
