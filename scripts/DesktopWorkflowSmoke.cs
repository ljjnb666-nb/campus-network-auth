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
        internal TaskCompletionSource<bool> Gate, Stop, Settled;
        internal bool SlowFinal;
        public bool Cancelled(int generation) { return generation != 1 || (Stop != null && Stop.Task.IsCompleted) || (Cancel && Trace.EndsWith("reverify")); }
        public Task<bool> CheckUpdateAsync(int generation) { Record("update"); return Task.FromResult(!RejectUpdate); }
        public Task<bool> VerifyAsync(bool final, bool interactive)
        {
            Check(!final || !interactive, "interactive final verification");
            Record(final ? "reverify" : interactive ? "interactive" : "silent");
            if (Gate != null && SlowFinal == final)
                return ConnectionPreflight.WaitForVerificationAsync(Gate.Task,Stop.Task,()=>Settled.SetResult(true));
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
        var reads = new ServiceReadSlot<string>();
        using (var release = new System.Threading.ManualResetEventSlim())
        {
            var cancel = new TaskCompletionSource<bool>();
            int starts = 0;
            Func<string> slow = () => {
                System.Threading.Interlocked.Increment(ref starts);
                release.Wait(5000);
                return "late";
            };
            try
            {
                var pending = reads.ReadAsync(slow, cancel.Task);
                cancel.SetResult(true);
                Check(await Task.WhenAny(pending, Task.Delay(1000)) == pending && pending.IsCanceled, "cancel read");
                try { await reads.ReadAsync(slow); throw new Exception("duplicate worker"); }
                catch (TimeoutException) { }
            }
            finally { release.Set(); }
            string value = null;
            for (int i=0;i<100 && value==null;i++)
            {
                await Task.Delay(10);
                try { value = await reads.ReadAsync(() => "fresh"); }
                catch (TimeoutException) { }
            }
            Check(starts == 1 && value == "fresh", "late result reused");
            release.Reset();
            try { await reads.ReadAsync(slow, null, 50); throw new Exception("missing deadline"); }
            catch (TimeoutException) { }
            finally { release.Set(); }
        }
        using (var monitor = new ServiceProcessMonitor(50))
        using (var gate = new System.Threading.ManualResetEventSlim())
        {
            int cancelled = 0;
            try
            {
                Check(!await monitor.WriteAsync(() => gate.Wait(5000), () => cancelled++), "late begin");
                Check(monitor.Pending && !monitor.CanLeavePending, "lost journal ownership");
                Check(await monitor.ObserveAsync(() => "Running",false)==null && monitor.Pending, "premature release");
            }
            finally { gate.Set(); }
            for (int i=0; i<200 && monitor.Pending; i++)
            {
                await Task.Delay(10);
                await monitor.ObserveAsync(() => "Running",false);
            }
            Check(!monitor.Pending && cancelled==1, "late begin cleanup");
        }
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
                Check(pending == null && monitor.Pending && !monitor.CanLeavePending, "slow commit released service");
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
            release.Reset();
            try
            {
                Check(!await monitor.WriteAsync(() => release.Wait(5000)) && !monitor.CanLeavePending,
                    "prior child exit leaked into new write");
            }
            finally { release.Set(); }
            for (int i=0; i<200 && monitor.Pending; i++)
            {
                await Task.Delay(10);
                await monitor.ObserveAsync(() => "Running",false);
            }
            Check(!monitor.Pending, "write did not settle");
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
            Check(transition.State == null && writes == 0 && monitor.Pending && monitor.CanLeavePending, "premature recovery");
            try { await monitor.ObserveAsync(() => "Stopped", false); throw new Exception("lost journal error"); }
            catch (IOException) { Check(monitor.Pending, "journal retry lost"); }
            var done = await monitor.ObserveAsync(() => "Stopped", false);
            Check(done.State == "Stopped" && writes == 2 && !monitor.Pending, "recovery ownership");
        }
    }

    private static async Task ServiceRaces()
    {
        // An update reservation acquired after the UI timeout must not pin
        // the journal for the rest of the session.
        var locks = new ServiceReadSlot<IDisposable>();
        var released = new TaskCompletionSource<bool>();
        using (var gate = new System.Threading.ManualResetEventSlim())
        {
            try
            {
                await locks.ReadAsync(() => {
                    if (!gate.Wait(5000)) throw new TimeoutException();
                    return new MemoryStream();
                }, timeoutMs:50, releaseLate: value => {
                    value.Dispose();
                    released.TrySetResult(!((MemoryStream)value).CanRead);
                });
                throw new Exception("missing reservation timeout");
            }
            catch (TimeoutException) { }
            finally { gate.Set(); }
            Check(await Task.WhenAny(released.Task,Task.Delay(3000)) == released.Task &&
                await released.Task, "late journal lock leaked");
        }
        using (var monitor = new ServiceProcessMonitor())
        using (var gate = new System.Threading.ManualResetEventSlim())
        {
            int writes = 0, rollbacks = 0;
            var rolledBack = new TaskCompletionSource<bool>();
            var first = monitor.WriteAsync(() => {
                System.Threading.Interlocked.Increment(ref writes);
                if (!gate.Wait(10000)) throw new TimeoutException();
            }, () => {
                System.Threading.Interlocked.Increment(ref rollbacks);
                rolledBack.TrySetResult(true);
            });
            try
            {
                Check(monitor.Pending && !monitor.CanLeavePending, "unreserved initial write");
                try { await monitor.WriteAsync(() => writes++); throw new Exception("overlapping begin"); }
                catch (InvalidOperationException) { }
                Check(await monitor.ObserveAsync(() => "Running", false) == null, "poll stole begin");
                monitor.Dispose();
                monitor.Dispose();
            }
            finally { gate.Set(); }
            Check(!await first, "disposed write approved elevation");
            Check(await Task.WhenAny(rolledBack.Task, Task.Delay(3000)) == rolledBack.Task &&
                writes == 1 && rollbacks == 1 && !monitor.Pending, "disposed begin compensation");
        }
        using (var monitor = new ServiceProcessMonitor(100))
        using (var gate = new System.Threading.ManualResetEventSlim())
        {
            try
            {
                Check(!await monitor.WriteAsync(() => gate.Wait(5000),
                    () => { throw new IOException("fixture compensation"); }), "missing timeout");
            }
            finally { gate.Set(); }
            bool failed = false;
            for (int i=0; i<200 && monitor.Pending; i++)
            {
                await Task.Delay(10);
                try { await monitor.ObserveAsync(() => "Stopped",false); }
                catch (IOException) { failed = true; }
            }
            Check(failed && !monitor.Pending, "lost late fault or permanent lock");
        }
        using (var monitor = new ServiceProcessMonitor())
        {
            int completed = 0;
            for (int i=0; i<1000; i++)
            {
                bool fault = i%10 == 0;
                try
                {
                    Check(await monitor.WriteAsync(() => {
                        if (fault) throw new IOException("fixture write");
                        completed++;
                    }) && !fault, "unexpected write outcome");
                }
                catch (IOException) { Check(fault, "unexpected write failure"); }
                Check(!monitor.Pending, "leaked write reservation");
            }
            Check(completed == 900, "incorrect write count");
        }
        using (var monitor = new ServiceProcessMonitor())
        using (var gate = new System.Threading.ManualResetEventSlim())
        {
            var entered = new TaskCompletionSource<bool>();
            int commits = 0, releases = 0;
            var child = Process.Start(new ProcessStartInfo(typeof(DesktopWorkflowSmoke).Assembly.Location, "child")
                { UseShellExecute = false, CreateNoWindow = true });
            child.Disposed += delegate { releases++; };
            monitor.Track(child, (code,state) => commits++);
            var poll = monitor.ObserveAsync(() => {
                entered.TrySetResult(true);
                gate.Wait(10000);
                return "Running";
            },true);
            try
            {
                Check(await Task.WhenAny(entered.Task,Task.Delay(5000)) == entered.Task, "missing state read");
                Check(await monitor.ObserveAsync(() => "Stopped",false) == null, "parallel observation");
                monitor.Dispose();
            }
            finally { gate.Set(); }
            Check(await poll == null && !monitor.Pending && commits == 0 && releases == 1,
                "late read committed or process handle retained");
        }
        Console.WriteLine("SERVICE_RACES_PASS writes=1000 injected_faults=100");
    }

    private static async Task CancelVerification()
    {
        for (int n=0;n<4;n++)
        {
            var steps = new Steps { Allowed=true, SlowFinal=n%2==1, Gate=new TaskCompletionSource<bool>(),
                Stop=new TaskCompletionSource<bool>(), Settled=new TaskCompletionSource<bool>() };
            var task=ConnectionPreflight.RunAsync(steps,1,false);
            string trace=steps.Trace;
            Check(!task.IsCompleted && trace.EndsWith(steps.SlowFinal ? "reverify" : "interactive"),"missing verification");
            steps.Stop.SetResult(true);
            Check(await Task.WhenAny(task,Task.Delay(500))==task && !await task && !steps.Gate.Task.IsCompleted,
                "verification held foreground");
            if (n<2) steps.Gate.SetResult(true); else steps.Gate.SetException(new IOException());
            Check(await Task.WhenAny(steps.Settled.Task,Task.Delay(1000))==steps.Settled.Task &&
                steps.Trace==trace,"late verification advanced connection");
        }
        Console.WriteLine("AUTH_CANCEL_PASS cases=4");
    }

    private static async Task LaunchRecovery()
    {
        string path=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"launch-"+Guid.NewGuid().ToString("N")+".json");
        Func<ServiceJournal> load=()=>ServiceJournal.Load(path);
        var journal=load();
        using(var entered=new System.Threading.ManualResetEventSlim())
        using(var resume=new System.Threading.ManualResetEventSlim())
        using(var reader=new ServiceTransactionController(()=>null,()=>"Running",()=>{
            if (!entered.IsSet)
            {
                entered.Set();
                if (!resume.Wait(5000)) throw new TimeoutException();
            }
            return load();
        }))
        {
            var export=reader.ReadDiagnosticJournalAsync();
            try
            {
                Check(entered.Wait(2000),"diagnostic read not started");
                Check((await reader.ReadJournalAsync(null)).AllowsUpdate && !reader.Pending,
                    "diagnostic read blocked service admission");
                try { await reader.ReadDiagnosticJournalAsync(); throw new Exception("duplicate diagnostic query"); }
                catch (TimeoutException) { }
            }
            finally { resume.Set(); }
            Check((await export).AllowsUpdate && !reader.UpdateBlocked,"diagnostic affected update gate");
        }
        Console.WriteLine("JOURNAL_DIAGNOSTIC_ISOLATION_PASS");
        using(var service=new ServiceTransactionController(()=>null,()=>"Running",load))
        using(var release=new System.Threading.ManualResetEventSlim())
        {
            int starts=0;
            Check(await service.BeginAsync(journal,true,"Running",new BootEvidence(1000,10)) &&
                service.Pending && !service.CanLeavePending, "missing prelaunch owner");
            service.ReviewUnlaunchedJournal();
            Check(service.ReviewRequired && await service.ReviewAsync(load(),"Running") &&
                !service.Pending && load().Result=="cancelled","prelaunch failure reconciliation");
            journal=load();
            journal.Begin("restore","Stopped");
            try
            {
                Check(!await service.LaunchAsync(()=>{
                    System.Threading.Interlocked.Increment(ref starts);
                    if (!release.Wait(5000)) throw new TimeoutException();
                    return Process.Start(new ProcessStartInfo(typeof(DesktopWorkflowSmoke).Assembly.Location,"child")
                        {UseShellExecute=false,CreateNoWindow=true});
                },journal,50) && service.Pending && !service.CanLeavePending,"lost delayed launch");
                try { await service.LaunchAsync(()=>null,journal); throw new Exception("duplicate launch"); }
                catch(InvalidOperationException) { }
                Check(await service.ObserveAsync(false)==null && service.Pending,"early release");
            }
            finally { release.Set(); }
            for(int i=0;i<300 && service.Pending;i++)
            {
                await Task.Delay(10);
                await service.ObserveAsync(false);
            }
            Check(!service.Pending && starts==1 && load().HasConfirmedOutcome,"late child not adopted");
            journal=load();
            journal.Begin("prepare","Running");
            using(var locked=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                try {
                    await service.LaunchAsync(()=>{throw new System.ComponentModel.Win32Exception(1223);},journal);
                    throw new Exception("lost compensation error");
                } catch(IOException) { }
            }
            Check(service.Pending && service.ReviewRequired && service.CanLeavePending && service.UpdateBlocked &&
                load().HasPending,"compensation failure released service");
            Check(!await service.ReviewAsync(load(),"StartPending") && service.Pending,"unstable review");
            Check(await service.ReviewAsync(load(),"Running") && !service.Pending && load().Result=="cancelled",
                "cancelled launch reconciliation");
            journal=load();
            journal.Begin("prepare","Running");
            try { await service.LaunchAsync(()=>null,journal); throw new Exception("missing launch result"); }
            catch(IOException) { }
            Check(service.ReviewRequired && !await service.ReviewAsync(load(),"Running") && load().HasPending,
                "unknown launch was treated as cancellation");
        }
        using (var service=new ServiceTransactionController(()=>null,()=>"Running",load,50))
        using (var gate=new System.Threading.ManualResetEventSlim())
        {
            try
            {
                Check(!await service.WriteAsync(()=>gate.Wait(5000),()=>{ throw new IOException("late compensation"); }),
                    "late write should time out");
                Check(service.Pending && !service.ReviewRequired && !service.CanLeavePending,"premature review");
            }
            finally { gate.Set(); }
            bool failed=false;
            for(int i=0;i<200 && !service.ReviewRequired;i++)
            {
                await Task.Delay(10);
                try { await service.ObserveAsync(false); }
                catch(IOException) { failed=true; }
            }
            Check(failed && service.ReviewRequired && service.Pending && service.UpdateBlocked &&
                !await service.ReviewAsync(load(),"Running"),"failed compensation released pending journal");
        }
        Console.WriteLine("ADMIN_LAUNCH_RECOVERY_PASS");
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
        CancelVerification().GetAwaiter().GetResult();
        LaunchRecovery().GetAwaiter().GetResult();
        ServiceRecovery().GetAwaiter().GetResult();
        ServiceRaces().GetAwaiter().GetResult();
        Console.WriteLine("PASS connection admission, saved card recovery, service transition and journal retry");
    }
}
