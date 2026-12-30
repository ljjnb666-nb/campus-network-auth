using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Service = ConnectionStates.ServiceState;
using Decision = ConnectionStates.HandoffDecision;
using Mode = LicenseManagement.Verification;

internal static class DesktopWorkflowSmoke
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private sealed class Steps : IConnectionSteps
    {
        internal string Trace = "";
        private void Record(string step) { Trace += (Trace.Length == 0 ? "" : " ") + step; }
        internal bool Running, RejectFinal, Changed, Cancel, RejectUpdate;
        public bool Cancelled(int generation) { return generation != 1 || (Cancel && Trace.EndsWith("reverify")); }
        public Task<bool> CheckUpdateAsync(int generation) { Record("update"); return Task.FromResult(!RejectUpdate); }
        public Task<bool> VerifyAsync(bool final, bool interactive)
        {
            Check(!final || !interactive, "interactive final verification");
            Record(final ? "reverify" : interactive ? "interactive" : "silent");
            return Task.FromResult(!final || !RejectFinal);
        }
        public bool Allowed { get; set; }
        public void Rejected(bool final) { Record("rejected"); }
        public void EnvironmentChanged() { Record("changed"); }
        public Task<HandoffObservation> WaitAsync(int generation)
        {
            Record("wait");
            return Task.FromResult(new HandoffObservation(Running ? Service.Running : Service.Stopped, 0));
        }
        public Task<HandoffObservation> ObserveAsync()
        {
            Record("observe");
            return Task.FromResult(new HandoffObservation(Service.Stopped, Changed ? 1 : 0));
        }
        public void ServiceObserved(Service service) { Check(service == Service.Stopped, "service observation"); }
        public void Blocked(Decision decision) { Record("blocked"); }
        public Task<bool> PrepareAsync() { Record("prepare"); return Task.FromResult(true); }
        public Task<bool> LaunchAsync() { Record("launch"); return Task.FromResult(true); }
    }

    private static void Attempt(Steps steps, bool retry, string expected)
    {
        bool launched = ConnectionPreflight.RunAsync(steps, 1, retry).GetAwaiter().GetResult();
        Check(steps.Trace == expected && launched == expected.EndsWith("launch"), "unexpected steps " + steps.Trace);
    }

    private sealed class Card : ISavedCardRecovery
    {
        public bool CanRetrySavedVerification { get; set; }
        public bool CanRecheckExistingCard { get; set; }
        internal int Deferred, Armed;
        public bool DeferFailedAutomaticLease() { Deferred++; return true; }
        public void ArmSavedCardStartupRecovery() { Armed++; }
    }

    private static async Task Authorization()
    {
        var entry = new LicenseManagement(false);
        entry.Begin(true);
        try { entry.Begin(); throw new Exception("parallel entry accepted"); }
        catch (InvalidOperationException) { }
        var card = new Card { CanRetrySavedVerification = true };
        string trace = "";
        bool ok = await entry.VerifyAsync(true, card, () => true, mode => {
            trace += mode.ToString();
            return Task.FromResult(false);
        });
        Check(!ok && trace == "SavedRetryWithoutLease" && card.Deferred == 1 && card.Armed == 1 &&
            entry.Locked && entry.Pending, "retry or recovery");
        entry.End();
        entry.Begin(true);
        card.CanRetrySavedVerification = false;
        int prompts = 0;
        ok = await entry.VerifyAsync(true, card, () => true, mode => {
            if (mode == Mode.Interactive) prompts++;
            return Task.FromResult(mode == Mode.Interactive);
        });
        Check(ok && prompts == 1, "single interactive fallback");
        bool current = true;
        ok = await entry.VerifyAsync(true, card, () => current, mode => {
            current = false;
            return Task.FromResult(true);
        });
        Check(!ok && entry.Locked, "stale activation");
        entry.End();
        entry.Reviewed(true);
        entry.Changed(true, true, false);
        Check(entry.Locked && !entry.Pending, "forget did not lock");
    }

    private static async Task ServiceRecovery()
    {
        using (var monitor = new ServiceProcessMonitor(150))
        using (var release = new System.Threading.ManualResetEventSlim())
        {
            var child = Process.Start(new ProcessStartInfo(typeof(DesktopWorkflowSmoke).Assembly.Location, "child")
                { UseShellExecute = false, CreateNoWindow = true });
            int writes = 0;
            monitor.Track(child, (code,state) => {
                System.Threading.Interlocked.Increment(ref writes);
                if (!release.Wait(5000)) throw new TimeoutException();
            });
            try
            {
                var pending = await monitor.ObserveAsync(() => "Stopped", true);
                Check(pending == null && monitor.Pending, "slow commit released service");
                Check(await monitor.ObserveAsync(() => "Running",false) == null, "overlap during commit");
            }
            finally { release.Set(); }
            for (int i = 0; monitor.Pending && i < 200; i++)
            {
                await Task.Delay(10);
                var result = await monitor.ObserveAsync(() => "Running",false);
                if (result != null) Check(result.State == "Stopped", "stale service outcome");
            }
            Check(!monitor.Pending && writes == 1, "late commit was lost or repeated");
        }
        // Only launch this fixture's no-op child. No SCM, production journal or elevation.
        using (var monitor = new ServiceProcessMonitor())
        {
            var child = Process.Start(new ProcessStartInfo(typeof(DesktopWorkflowSmoke).Assembly.Location, "child")
                { UseShellExecute = false, CreateNoWindow = true });
            int writes = 0;
            monitor.Track(child, (code, state) => {
                Check(code == 0 && state == "Stopped", "unconfirmed service state");
                if (++writes == 1) throw new IOException("busy journal");
            });
            var transition = await monitor.ObserveAsync(() => "StopPending", true);
            Check(transition.State == null && writes == 0 && monitor.Pending, "premature recovery");
            try { await monitor.ObserveAsync(() => "Stopped", false); throw new Exception("lost journal error"); }
            catch (IOException) { Check(monitor.Pending, "journal retry lost"); }
            var done = await monitor.ObserveAsync(() => "Stopped", false);
            Check(done.State == "Stopped" && writes == 2 && !monitor.Pending, "recovery ownership");
        }
    }

    private static void Main(string[] args)
    {
        if (args.Length != 0) return;
        Attempt(new Steps { Allowed = true, Running = true }, false, "update interactive wait blocked prepare observe reverify observe launch");
        Attempt(new Steps { Allowed = true }, true, "silent wait reverify observe launch");
        Attempt(new Steps { Allowed = true, Running = true }, true, "silent wait blocked");
        Attempt(new Steps { RejectUpdate = true }, false, "update");
        Attempt(new Steps { RejectFinal = true }, false, "update interactive wait reverify rejected");
        Attempt(new Steps { Cancel = true }, false, "update interactive wait reverify");
        Attempt(new Steps { Allowed = true, Changed = true }, false, "update interactive wait reverify observe changed");
        Attempt(new Steps(), false, "update interactive wait reverify observe changed");
        Authorization().GetAwaiter().GetResult();
        ServiceRecovery().GetAwaiter().GetResult();
        Console.WriteLine("PASS connection admission, saved card recovery, service transition and journal retry");
    }
}
