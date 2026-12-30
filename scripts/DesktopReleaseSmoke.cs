using System;
using Chezhi.Licensing;

internal static class DesktopReleaseSmoke
{
    private static void Check(bool valid, string scenario)
    {
        if (!valid) throw new InvalidOperationException(scenario);
    }

    private static void Main()
    {
        var permanent = new LicenseMetadata(1, 100, 200, 0);
        var fixedTerm = new LicenseMetadata(2, 100, 200, 2000000000);
        var renewed = new LicenseMetadata(3, 150, 500, 2000000000);
        Check(LicenseDisplay.OfflineVerificationMessage(permanent, false).Contains("永久有效"), "permanent card");
        Check(LicenseDisplay.PaidExpiryMessage(fixedTerm) == LicenseDisplay.PaidExpiryMessage(renewed)
            && LicenseDisplay.OfflineVerificationMessage(fixedTerm, true) != LicenseDisplay.OfflineVerificationMessage(renewed, true),
            "lease and card expiry must remain independent");
        Check(LicenseDisplay.PaidExpiryMessage(new LicenseMetadata(4, 100, 200, long.MaxValue)).Contains("无法显示"),
            "invalid display timestamp");

        const long reserve = 128L * 1024 * 1024;
        Check(ManualInstallPolicy.HasMinimumSetupSpace(10, reserve + 30, 0, true)
            && !ManualInstallPolicy.HasMinimumSetupSpace(10, reserve + 29, 0, true), "shared volume");
        Check(ManualInstallPolicy.HasMinimumSetupSpace(10, 10, reserve + 20, false)
            && !ManualInstallPolicy.HasMinimumSetupSpace(10, 9, reserve + 20, false)
            && !ManualInstallPolicy.HasMinimumSetupSpace(10, 10, reserve + 19, false), "separate volumes");
        Check(!ManualInstallPolicy.HasMinimumSetupSpace(long.MaxValue, long.MaxValue, long.MaxValue, true),
            "size overflow");
        Check(!new TransferFailedException("private-helper-output").Message.Contains("private-helper-output"),
            "unrecognized helper output");
        Console.WriteLine("PASS independent license expiry, installer space and update error handling");
    }
}
