using System;

internal static class ManualInstallPolicy
{
    internal static bool ShouldInstall(Version installed, Version target, bool healthy)
    {
        if (installed == null) return true;
        if (installed > target)
            throw new InvalidOperationException("已安装版本 " + installed + " 高于安装包版本 " + target + "，已拒绝降级。");
        return installed < target || !healthy;
    }


    internal static bool HasMinimumSetupSpace(long setupBytes, long workerAvailable, long targetAvailable, bool sharedVolume)
    {
        const long WorkingReserve = 128L * 1024L * 1024L;
        if (setupBytes <= 0 || setupBytes > (Int64.MaxValue - WorkingReserve) / 3) return false;
        return sharedVolume ? workerAvailable >= 3 * setupBytes + WorkingReserve :
            workerAvailable >= setupBytes && targetAvailable >= 2 * setupBytes + WorkingReserve;
    }
}
