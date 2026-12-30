// Pure decisions for the main window. Installer handoff remains a separate
// approval step and runs before the ordinary close path.
internal static class WindowLifetime
{
    internal enum CloseAction { Hide, SystemExit, WaitForService, Exit, ConfirmStop, WaitForStop }

    internal static CloseAction Decide(bool systemExit, bool userClose, bool requested,
        bool serviceBusy, bool coreActive, bool stopping)
    {
        if (systemExit) return CloseAction.SystemExit;
        if (userClose && !requested) return CloseAction.Hide;
        if (serviceBusy) return CloseAction.WaitForService;
        if (!coreActive) return CloseAction.Exit;
        return stopping ? CloseAction.WaitForStop : CloseAction.ConfirmStop;
    }

    internal const int StopGraceSeconds = 100;

    internal static bool AllowStartup(bool enabled, bool skipForThisLaunch)
    {
        return enabled && !skipForThisLaunch;
    }

    internal static bool ShouldObserveIdle(bool foreground, long elapsedMs)
    {
        return foreground || elapsedMs >= 30000;
    }
}
