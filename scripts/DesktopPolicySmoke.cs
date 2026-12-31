using System;
using System.Threading.Tasks;
using Failure = ConnectionStates.FailureKind;
using Core = ConnectionStates.CoreState;
using Plan = ConnectionRecovery.Plan;
using Result = LicenseReview.Action;

// Compiled without WinForms, registry, native SDK, credentials or a network.
internal static class DesktopPolicySmoke
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static void CoreTransitions()
    {
        int count = 0;
        foreach (Core from in Enum.GetValues(typeof(Core)))
        foreach (Core to in Enum.GetValues(typeof(Core)))
        {
            var state = new ConnectionState();
            if (from != Core.NotStarted) Check(state.TrySetCore(Core.Starting), "begin launch");
            if (from != Core.NotStarted && from != Core.Starting)
            {
                Check(state.TrySetCore(Core.Running), "launch");
                Check(state.TrySetCore(from), "setup");
            }
            bool expected = from == to ||
                (to == Core.Starting && (from == Core.NotStarted || from == Core.Exited || from == Core.Crashed)) ||
                (to == Core.Running && from == Core.Starting) ||
                (to == Core.Stopping && from == Core.Running) ||
                ((to == Core.Crashed || to == Core.Exited) &&
                    (from == Core.Starting || from == Core.Running || from == Core.Stopping));
            Check(state.TrySetCore(to) == expected && state.Core == (expected ? to : from) &&
                state.RejectedTransitions.Count == (expected ? 0 : 1), from + " -> " + to);
            count++;
        }
        var stopped = new ConnectionState();
        for (int i=0; i<500; i++) Check(!stopped.TrySetCore(Core.Running), "late running");
        Check(stopped.RejectedTransitions.Count == 200, "bounded rejects");
        Console.WriteLine("PASS core transition matrix cases=" + count);
    }

    private static void RetryOwnership()
    {
        var r = new ConnectionRecovery();
        r.Fail(Failure.Network);
        Check(r.Schedule(true,true,false,false) == Plan.StartTimer && r.Arm(50), "arm");
        Check(!r.Arm(400) && r.Deadline == 10050 &&
            r.Schedule(true,true,false,false) == Plan.AlreadyScheduled && r.Attempts == 1, "duplicate exit");
        r.Pause();
        Check(!r.TryConsume(12000,true) && r.Arm(12000), "pause/resume");
        Check(!r.TryConsume(21999,false) && r.TryConsume(22000,false) &&
            r.Checking && !r.TryConsume(22000,true), "old timer and double click");
        r.BeginRun();
        r.Fail(Failure.Network);
        Check(r.Schedule(true,true,false,false) == Plan.StartTimer && r.Arm(30000) &&
            r.TryConsume(30001,true) && !r.TryConsume(70000,false), "manual retry consumes timer");
        r.Cancel();
        Check(!r.Checking && !r.Arm(80000) && !r.TryConsume(90000,true), "cancel final");
    }

    private static void Recovery()
    {
        var r = new ConnectionRecovery();
        Check(r.Schedule(true, true, false, false) == Plan.Stop, "unknown exit");
        foreach (var failure in new[] { Failure.Runtime, Failure.Authentication })
        {
            r.BeginRun();
            r.Fail(failure);
            r.Fail(Failure.Network);
            Check(r.Terminal && !r.NetworkFailed && r.Schedule(true, true, false, false) == Plan.Stop,
                "terminal failure replaced");
        }
        r.BeginRun();
        r.Fail(Failure.Network);
        Check(r.Schedule(false, true, false, false) == Plan.Stop &&
              r.Schedule(true, false, false, false) == Plan.Stop &&
              r.Schedule(true, true, true, true) == Plan.Stop && r.Attempts == 0, "cancelled retry");
        r.IncompleteOutput();
        Check(r.Schedule(true, true, false, false) == Plan.Stop, "incomplete output");
        r.BeginRun();
        r.Progress();
        r.Fail(Failure.Network);
        Check(r.Schedule(true, true, false, true) == Plan.WaitForResume &&
              r.DelayMilliseconds == 10000 && r.Attempts == 1, "suspended retry");
        r.BeginRun();
        Check(!r.Terminal && !r.SawProgress && r.Attempts == 1, "run reset");
        r.Fail(Failure.Network);
        Check(r.Schedule(true, true, false, false) == Plan.StartTimer &&
              r.DelayMilliseconds == 40000 && r.Attempts == 2, "second retry");
        r.BeginRun();
        r.Fail(Failure.Network);
        Check(r.Schedule(true, true, false, false) == Plan.Stop, "retry limit");
        r.BeginConnection();
        Check(r.Attempts == 0 && r.DelayMilliseconds == 0 && !r.Terminal, "new connection");
    }

    private static void Evidence()
    {
        var e = new NetworkEvidence();
        int epoch = e.Epoch;
        Check(!e.Current(0) && !e.TryRecord(epoch, -1, 0, false) &&
              !e.TryRecord(epoch, 110, 109, false) && !e.TryRecord(epoch, 1, 2, true), "invalid observation");
        Check(e.TryRecord(epoch, 20, 21, false) && e.Current(45019) && !e.Current(45020), "TTL boundary");
        e.Invalidate();
        Check(!e.Current(22) && !e.TryRecord(epoch, 30, 31, false), "stale callback");
        Check(e.TryRecord(e.Epoch, 30, 31, false), "fresh observation");
        Check(!e.AcceptsProbe(epoch, 31, 32, false) && !e.AcceptsProbe(e.Epoch, 29, 32, false) &&
            !e.TryRecord(e.Epoch, 29, 32, false) && e.LastReceived == 30, "out of order probes");
        e.Reset();
        Check(!e.Current(32), "old process evidence");
    }

    private static async Task Reviews()
    {
        var review = new LicenseReview();
        bool current = true;
        int calls = 0;
        var pending = new TaskCompletionSource<bool>();
        Func<bool, Task<bool>> delayed = active => { calls++; return pending.Task; };
        var first = review.CheckAsync(true, false, delayed, () => current,
            () => { throw new Exception("stale review read"); });
        Check(await review.CheckAsync(true, false, delayed, () => true,
            () => DesktopAuthorizationAccess.Rejected) == Result.None && calls == 1, "overlapping timer");
        current = false;
        pending.SetResult(true);
        Check(await first == Result.None, "stale response");
        Func<bool, Task<bool>> done = active => Task.FromResult(true);
        Check(await review.CheckAsync(false, true, active => Task.FromResult(!active), () => true,
            () => DesktopAuthorizationAccess.Online) == Result.Unlock, "idle recovery");
        Check(await review.CheckAsync(false, true, active => Task.FromResult(false), () => true,
            () => DesktopAuthorizationAccess.Offline) == Result.None, "unlock without review");
        Check(await review.CheckAsync(true, false, done, () => true,
            () => DesktopAuthorizationAccess.RecoveryOnly) == Result.Warn, "transport failure");
        Check(await review.CheckAsync(true, true, done, () => true,
            () => DesktopAuthorizationAccess.SecurityBlocked) == Result.Warn, "security failure");
        Check(await review.CheckAsync(true, false, active => Task.FromResult(false), () => true,
            () => DesktopAuthorizationAccess.Rejected) == Result.Reject, "authoritative denial");
    }

    private static async Task IdleChecks()
    {
        var gate = new TaskCompletionSource<bool>();
        var observed = new HandoffObservation(ConnectionStates.ServiceState.Stopped, 0);
        using (var monitor = new IdleEnvironmentMonitor())
        {
            try
            {
                var result = await monitor.ReadAsync(() => {
                    gate.Task.Wait(5000);
                    throw new InvalidOperationException("late fixture fault");
                }, 10);
                Check(result.TimedOut && monitor.Busy && monitor.Last == null, "slow read ownership");
                Check(await monitor.ReadAsync(() => observed) == null, "duplicate idle worker");
            }
            finally { gate.TrySetResult(true); }
            for (int i = 0; i < 200 && monitor.Busy; i++) await Task.Delay(10);
            Check(!monitor.Busy && monitor.Last == null, "late result adopted");
            var fresh = await monitor.ReadAsync(() => observed);
            Check(!fresh.TimedOut && fresh.Observation.Decide(ConnectionStates.HandoffIntent.Connect)
                == ConnectionStates.HandoffDecision.Ready, "fresh idle check");
            Check(monitor.Remember(observed) && !monitor.Remember(observed), "idle change detection");
            Check(monitor.Remember(new HandoffObservation(observed.Service, 0, true)), "client visibility");
            monitor.Invalidate();
            Check(monitor.Last == null, "cache survived network change");
        }
        var closing = new IdleEnvironmentMonitor();
        var release = new TaskCompletionSource<bool>();
        try
        {
            var pending = closing.ReadAsync(() => { release.Task.Wait(5000); return observed; });
            closing.Dispose();
            Check(await pending == null && await closing.ReadAsync(() => observed) == null, "read after close");
        }
        finally { release.TrySetResult(true); closing.Dispose(); }
        Console.WriteLine("PASS idle query timeout, overlap, late fault, invalidation and shutdown");
    }

    private static void NetworkNotifications()
    {
        var evidence = new NetworkEvidence();
        int posts = 0, updates = 0;
        Action queued = null;
        var monitor = new NetworkChangeMonitor(evidence, action => {
            if (++posts == 1) throw new InvalidOperationException("no window handle");
            queued = action;
        }, () => updates++);
        monitor.AddressChanged(null, EventArgs.Empty);
        Check(!monitor.Pending, "post failure blocked subsequent changes");
        Parallel.For(0, 32, i => monitor.AvailabilityChanged(null, null));
        Check(evidence.Epoch == 33 && posts == 2 && monitor.Pending && updates == 0,
            "notification burst lost invalidations or posted twice");
        queued();
        Check(!monitor.Pending && updates == 1, "notification dispatch");
        monitor.AddressChanged(null, EventArgs.Empty);
        monitor.Dispose();
        queued();
        monitor.AvailabilityChanged(null, null);
        monitor.Dispose();
        Check(updates == 1 && posts == 3 && evidence.Epoch == 34 && !monitor.Pending,
            "notification after shutdown");
        Console.WriteLine("PASS concurrent network notifications, failed dispatch and shutdown");
    }

    private static async Task Sampling()
    {
        var slot=new NetworkSampler<string>();
        var other=new NetworkSampler<string>();
        int calls=0;
        using(var gate=new System.Threading.ManualResetEventSlim())
        {
            try
            {
                var first=slot.ReadAsync(()=>{
                    System.Threading.Interlocked.Increment(ref calls);
                    gate.Wait(5000);
                    throw new InvalidOperationException("late fault");
                },1,100);
                Check(Object.ReferenceEquals(first,slot.ReadAsync(()=>"duplicate",1)), "query not shared");
                Check(await slot.ReadAsync(()=>"new network",2)==null,"generation overlap");
                Check(await first==null && slot.TimedOut && slot.Busy && slot.Timeouts==1,"sampling timeout");
                Check(await other.ReadAsync(()=>"hotspot",1)=="hotspot","unrelated sample stalled");
                Check(await slot.ReadAsync(()=>"overlap",2)==null && slot.Timeouts==1,"read duplicated after timeout");
            }
            finally { gate.Set(); }
            for(int i=0;i<200 && slot.Busy;i++) await Task.Delay(10);
            Check(calls==1 && await slot.ReadAsync(()=>"fresh",2)=="fresh" && !slot.TimedOut,"late fault recovery");
        }
        Check(await slot.ReadAsync(()=>{throw new Exception();},2)==null && !slot.Busy,"sample fault");
        Console.WriteLine("NETWORK_SAMPLER_PASS");
    }

    private static async Task DiagnosticLifetime()
    {
        var service=new NetworkDiagnostics(
            ()=>new LinkSample { Index=7, Route="private-route", Type=System.Net.NetworkInformation.NetworkInterfaceType.Tunnel },
            ()=>"fixture hotspot",()=>"fixture monitor",()=>true);
        const ConnectionStates.AuthState idle=ConnectionStates.AuthState.Idle;
        const ConnectionStates.NetworkState unknown=ConnectionStates.NetworkState.Unknown;
        var current=new DiagnosticContext(1,2,idle,unknown,false,false);
        foreach (var stale in new[] {
            new DiagnosticContext(2,2,idle,unknown,false,false),
            new DiagnosticContext(1,3,idle,unknown,false,false),
            new DiagnosticContext(1,2,ConnectionStates.AuthState.Authenticating,unknown,false,false),
            new DiagnosticContext(1,2,idle,ConnectionStates.NetworkState.Offline,false,false),
            new DiagnosticContext(1,2,idle,unknown,true,false),
            new DiagnosticContext(1,2,idle,unknown,false,true) })
        {
            var old=service.Start(current);
            var report=await old;
            Check(report.Virtual && report.Resolved && !report.Adapter.Contains("private-route"),"route disclosure");
            Check(!service.Publish(old,stale,100,"stale"),"accepted stale probe");
            var fresh=service.Start(current);
            await fresh;
            Check(!service.Publish(old,current,100,"late") && service.Publish(fresh,current,100,"fresh"),"probe ownership");
            Check(service.Current(current,60099)=="fresh" && service.Current(stale,60099)==null &&
                service.Current(current,60099)==null,"revived diagnostic");
        }
        var work=service.Start(current);
        await work;
        Check(service.Publish(work,current,100,"fresh") && service.Current(current,60100)==null,"diagnostic expiry");
        work=service.Start(current);
        service.Invalidate();
        await work;
        Check(!service.Publish(work,current,200,"late"),"invalidated probe");
        Console.WriteLine("DIAGNOSTIC_LIFETIME_PASS");
    }

    private static void Main()
    {
        DiagnosticLifetime().GetAwaiter().GetResult();
        Sampling().GetAwaiter().GetResult();
        CoreTransitions();
        RetryOwnership();
        Recovery();
        var stable = new ConnectionRecovery();
        stable.Fail(Failure.Network);
        stable.Schedule(true,true,false,false);
        stable.BeginRun();
        for(int i=0;i<=595000;i+=5000) stable.ObserveConnectivity(true,i);
        stable.ObserveConnectivity(false,600000);
        stable.ObserveConnectivity(true,605000);
        Check(stable.Attempts==1,"interrupted stability");
        for(int i=610000;i<=1205000;i+=5000) stable.ObserveConnectivity(true,i);
        Check(stable.Attempts==0,"stable recovery allowance");
        Evidence();
        var report=new NetworkReport();
        report.RouteUnknown=true;
        Check(report.Advice(false).Contains("待确认"),"timeout is not missing route");
        report.RouteUnknown=false;
        Check(report.Advice(false).Contains("路由"),"route missing");
        report.HasRoute=true;
        Check(report.Advice(true).Contains("DNS"),"dns failure");
        report.Resolved=true;
        Check(report.Advice(false).Contains("待确认"),"dns cannot prove internet");
        report.Virtual=true;
        Check(report.Advice(true).Contains("虚拟接口"),"virtual route");
        NetworkNotifications();
        Reviews().GetAwaiter().GetResult();
        IdleChecks().GetAwaiter().GetResult();
        Console.WriteLine("PASS independent recovery, network evidence, overlapping and stale license review");
    }
}
