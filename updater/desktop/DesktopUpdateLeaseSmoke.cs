using System;

internal static class DesktopUpdateLeaseSmoke
{
    private static int Main(string[] args)
    {
        if (args.Length != 1) return 2;
        using (var lease = DesktopUpdateLease.TryAcquire(args[0]))
        {
            if (lease == null)
            {
                Console.WriteLine("BUSY");
                return 3;
            }
            Console.WriteLine("READY");
            return Console.ReadLine() == "close" ? 0 : 4;
        }
    }
}
