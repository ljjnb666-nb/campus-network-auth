using System;

internal static class DesktopUpdateLeaseSmoke
{
    private static int Main(string[] args)
    {
        if (args.Length != 1 && (args.Length != 2 || args[1] != "journal")) return 2;
        using (var lease = DesktopUpdateLease.TryAcquire(args[0]))
        {
            if (lease == null)
            {
                Console.WriteLine("BUSY");
                return 3;
            }
            if (args.Length == 2)
            {
                Console.WriteLine(DesktopUpdateLease.NeedsRecovery(args[0]) ? "PENDING" : "READY");
                return 0;
            }
            Console.WriteLine("READY");
            return Console.ReadLine() == "close" ? 0 : 4;
        }
    }
}
