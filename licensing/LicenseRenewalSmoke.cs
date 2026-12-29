#if CHEZHI_RENEWAL_TEST
using System;
using Chezhi.Licensing;
internal static class LicenseRenewalSmoke
{
    private static void Check(bool b,string message){if(!b)throw new Exception(message);}
    private sealed class TestClock : IAuthorizationClock
    {
        internal long Utc=1000, Mono=100;
        public long UnixSeconds {get{return Utc;}}
        public long MonotonicMilliseconds {get{return Mono;}}
    }
    private static void Grant(AuthorizationState state,TestClock clock,ulong revision)
    {
        var ticket=state.TryBegin(LicenseOperation.Validate);
        Check(ticket!=null,"verification not admitted");
        Check(state.Complete(ticket,LicenseStatus.Ok,new LicenseMetadata(revision,clock.Utc,clock.Utc+300,0)),
            "valid metadata rejected");
        Check(state.CanStartProtectedOperation,"valid grant not admitted");
    }
    private static void CheckCredentialLifecycle()
    {
        var clock=new TestClock();
        var state=new AuthorizationState(clock);
        Grant(state,clock,7);
        clock.Mono+=299999;
        Check(state.CanStartProtectedOperation,"premature monotonic expiry");
        clock.Mono++;
        Check(!state.CanStartProtectedOperation&&state.Phase==AuthorizationPhase.Expired,"monotonic expiry missed");
        Grant(state,clock,7);
        clock.Utc+=300;
        Check(!state.CanStartProtectedOperation&&state.Phase==AuthorizationPhase.Expired,"UTC expiry missed");
        Grant(state,clock,7);
        clock.Utc--;
        Check(!state.CanStartProtectedOperation&&state.Phase==AuthorizationPhase.Expired,"UTC rollback extended grant");
        Grant(state,clock,8);
        var stale=state.TryBegin(LicenseOperation.Renew);
        Check(stale!=null&&!state.CanStartProtectedOperation,"renew retained old grant");
        Check(!state.Complete(stale,LicenseStatus.Ok,new LicenseMetadata(7,clock.Utc,clock.Utc+300,0))&&
            state.Phase==AuthorizationPhase.SecurityError,"revision rollback admitted");
        Grant(state,clock,8);
        var belowOfflineFloor=state.TryBegin(LicenseOperation.Validate,9);
        Check(!state.Complete(belowOfflineFloor,LicenseStatus.Ok,
            new LicenseMetadata(8,clock.Utc,clock.Utc+300,0))&&!state.CanStartProtectedOperation,
            "online receipt rolled back the verified offline revision");
        Grant(state,clock,9);
        var denied=state.TryBegin(LicenseOperation.Renew);
        Check(!state.Complete(denied,LicenseStatus.Denied,null)&&!state.CanStartProtectedOperation&&
            state.Phase==AuthorizationPhase.Denied,"server denial retained grant");
        state.NetworkChanged(false);state.NetworkChanged(true);
        Check(state.Phase==AuthorizationPhase.Denied&&!state.CanStartProtectedOperation,"network reset denial");
        Grant(state,clock,9);
        var unavailable=state.TryBegin(LicenseOperation.Renew);
        Check(!state.Complete(unavailable,LicenseStatus.Unavailable,null)&&!state.CanStartProtectedOperation,
            "network failure retained grant");
        Check(state.TryBegin(LicenseOperation.Validate)==null,"network backoff skipped");
        clock.Mono+=5000;
        var throttled=state.TryBegin(LicenseOperation.Validate);
        Check(throttled!=null&&!state.Complete(throttled,LicenseStatus.RetryLater,null),"rate failure admitted");
        clock.Mono+=59999;
        Check(state.TryBegin(LicenseOperation.Validate)==null,"rate backoff skipped");
        clock.Mono++;
        Grant(state,clock,9);
        clock.Mono--;
        Check(!state.CanStartProtectedOperation&&state.Phase==AuthorizationPhase.SecurityError&&
            state.TryBegin(LicenseOperation.Validate)==null,"monotonic rollback not terminal");
        Console.WriteLine("PASS credential expiry, UTC/monotonic rollback, revision, denial, network and rate backoff");
    }
    private static void CheckInterruptedVerification()
    {
        var clock=new TestClock();
        var state=new AuthorizationState(clock);
        Grant(state,clock,8);
        var expiry=state.TryBegin(LicenseOperation.Renew);
        Check(expiry!=null,"expected renewal");
        var pastCardExpiry=new LicenseMetadata(9,clock.Utc,clock.Utc+60,clock.Utc+30);
        Check(!state.Complete(expiry,LicenseStatus.Ok,pastCardExpiry)&&
            !state.CanStartProtectedOperation,"receipt extended beyond card expiry");

        Grant(state,clock,9);
        var old=state.TryBegin(LicenseOperation.Renew);
        Check(old!=null,"expected in-flight renewal");
        var receipt=new LicenseMetadata(9,clock.Utc,clock.Utc+120,0);
        state.NetworkChanged(false);
        Check(state.Busy&&state.TryBegin(LicenseOperation.Validate)==null&&
            !state.CanStartProtectedOperation,"disconnect reopened authorization");
        state.NetworkChanged(true);
        Check(state.Phase==AuthorizationPhase.NeedsVerification&&state.Busy&&
            state.TryBegin(LicenseOperation.Validate)==null,"reconnect replaced the active native request");
        Check(!state.Complete(old,LicenseStatus.Ok,receipt)&&!state.Busy&&
            !state.CanStartProtectedOperation,"stale renewal granted after reconnect");

        var current=state.TryBegin(LicenseOperation.Validate);
        Check(current!=null,"expected a fresh online verification");
        Check(!state.Complete(old,LicenseStatus.Ok,receipt)&&state.Busy,
            "duplicate completion consumed a new native request");
        Check(state.Complete(current,LicenseStatus.Ok,receipt)&&state.CanStartProtectedOperation,
            "fresh verification did not recover admission");

        var cancelled=state.TryBegin(LicenseOperation.Renew);
        Check(cancelled!=null,"expected second renewal");
        state.CancelAttempt();
        Check(state.Busy&&!state.CanStartProtectedOperation&&
            !state.Complete(cancelled,LicenseStatus.Ok,receipt)&&!state.Busy,
            "cancelled renewal reused an authorization receipt");
        var closing=state.TryBegin(LicenseOperation.Validate);
        Check(closing!=null,"expected request during teardown test");
        state.Shutdown();
        Check(!state.Complete(closing,LicenseStatus.Ok,receipt)&&!state.CanStartProtectedOperation&&
            state.Phase==AuthorizationPhase.Stopped,"shutdown accepted a late receipt");
        Console.WriteLine("PASS interrupted verification, card expiry, stale releases and shutdown");
    }

    private static int Main()
    {
        var contention=new LicenseRenewalSchedule();
        long at=0;
        foreach(long delay in new long[]{15000,30000,60000})
        {
            Check(contention.RetryBusyStore(at),"contention retry missing");
            at+=delay;
            Check(!contention.Due(at-1,false)&&contention.Due(at,false),"contention deadline");
        }
        Check(!contention.RetryBusyStore(at)&&!contention.Due(long.MaxValue),"unbounded contention");
        contention.Record(AuthorizationPhase.Authorized,at);
        Check(contention.RetryBusyStore(at),"fresh result did not reset contention");
        contention.Record(AuthorizationPhase.Denied,at);
        Check(!contention.Due(long.MaxValue),"rejection retained contention retry");
        var schedule=new LicenseRenewalSchedule();
        Check(!schedule.Due(1000000),"startup auto renewal");
        schedule.Record(AuthorizationPhase.Authorized,1000);
        Check(!schedule.Due(120999)&&schedule.Due(121000),"success interval");
        schedule.Record(AuthorizationPhase.NetworkUnavailable,121000);
        schedule.Invalidate(122000);
        Check(!schedule.Due(181999)&&schedule.Due(182000),"network backoff");
        schedule.Record(AuthorizationPhase.RetryLater,182000);
        Check(!schedule.Due(241999)&&schedule.Due(242000),"rate backoff");
        foreach(var phase in new[]{AuthorizationPhase.Denied,AuthorizationPhase.SecurityError,AuthorizationPhase.LocalError,AuthorizationPhase.RecoveryRequired,AuthorizationPhase.Stopped})
        {
            schedule.Record(AuthorizationPhase.Authorized,1000);
            schedule.Record(phase,2000);schedule.Invalidate(3000);
            Check(!schedule.Due(Int64.MaxValue),"terminal automatic retry");
        }
        schedule.Record(AuthorizationPhase.Authorized,1000);
        schedule.Invalidate(120000);
        for(long now=121000;now<=180000;now+=1000)schedule.Invalidate(now);
        Check(!schedule.Due(179999)&&schedule.Due(180000),"repeated invalidation postponed renewal");
        schedule.Record(AuthorizationPhase.Authorized,180000);
        schedule.Invalidate(299000);
        Check(!schedule.Due(358999)&&schedule.Due(359000),"next interval cannot defer");
        CheckCredentialLifecycle();
        CheckInterruptedVerification();
        schedule.Record(AuthorizationPhase.Authorized,1000);schedule.Reset();
        Check(!schedule.Due(Int64.MaxValue),"reset");
        CheckIdleRevalidation();
        CheckSavedCardStartupRecovery();
        CheckDesktopAuthorizationPolicy();
        Console.WriteLine("PASS renewal schedule: bounded intervals, backoff, terminal states and reset");
        return 0;
    }

    private static void CheckDesktopAuthorizationPolicy()
    {
        foreach(AuthorizationPhase phase in Enum.GetValues(typeof(AuthorizationPhase)))
        {
            var access=DesktopAuthorizationPolicy.Project(phase,true,true);
            bool allowed=phase==AuthorizationPhase.Authorized||
                phase==AuthorizationPhase.NetworkUnavailable||phase==AuthorizationPhase.RetryLater;
            Check(DesktopAuthorizationPolicy.AllowsProtectedOperation(access)==allowed,
                "lifecycle accepted stale evidence in "+phase);
        }
        Check(!DesktopAuthorizationPolicy.AllowsProtectedOperation(
            DesktopAuthorizationPolicy.Project(AuthorizationPhase.NetworkUnavailable,true,false)),
            "network failure accepted stale online receipt");
        Check(DesktopAuthorizationPolicy.Project(AuthorizationPhase.Denied,true,true)==
            DesktopAuthorizationAccess.Rejected,"denial did not dominate");
        long now=1800000000;
        var online=new LicenseMetadata(7,now,now+300,0);
        var lease=new LicenseMetadata(7,now-86399,now-86399+604800,0);
        Check(DesktopAuthorizationPolicy.ShouldRefreshLease(online,null,now),"first lease not requested");
        Check(!DesktopAuthorizationPolicy.ShouldRefreshLease(online,lease,now),"lease refreshed on routine verification");
        lease=new LicenseMetadata(7,now-86400,now-86400+604800,0);
        Check(DesktopAuthorizationPolicy.ShouldRefreshLease(online,lease,now),"daily refresh missed");
        Check(DesktopAuthorizationPolicy.ShouldRefreshLease(online,new LicenseMetadata(6,now,now+604800,0),now),
            "changed authorization revision not refreshed");
        Check(!DesktopAuthorizationPolicy.ShouldRefreshLease(online,new LicenseMetadata(8,now,now+604800,0),now),
            "rollback requested replacement");
        Check(!DesktopAuthorizationPolicy.ShouldRefreshLease(null,lease,now),"lease requested without verified online decision");
        var cappedOnline=new LicenseMetadata(7,now,now+300,now+3600);
        var cappedLease=new LicenseMetadata(7,now-90000,now+3600,now+3600);
        Check(!DesktopAuthorizationPolicy.ShouldRefreshLease(cappedOnline,cappedLease,now),
            "lease already covers paid term");
        Check(DesktopAuthorizationPolicy.ShouldRefreshLease(online,new LicenseMetadata(7,now-604800,now,0),now),
            "expired lease not refreshed");
        Console.WriteLine("PASS desktop lifecycle policy and independent seven-day lease refresh policy");
    }

    private static void CheckSavedCardStartupRecovery()
    {
        var schedule=new LicenseRenewalSchedule();
        schedule.Record(AuthorizationPhase.NetworkUnavailable,0);
        schedule.ArmStartupRecovery(AuthorizationPhase.NetworkUnavailable);
        Check(!schedule.Due(59999,false),"startup recovery ignored backoff");
        for(long now=60000;now<=180000;now+=60000)
        {
            Check(schedule.Due(now,false),"startup outage did not receive its bounded recheck");
            schedule.Record(AuthorizationPhase.RetryLater,now);
        }
        Check(!schedule.Due(240000,false),"startup recovery rechecked indefinitely");
        foreach(var terminal in new[]{AuthorizationPhase.Denied,AuthorizationPhase.SecurityError,AuthorizationPhase.LocalError})
        {
            schedule.Record(terminal,250000);
            schedule.ArmStartupRecovery(terminal);
            Check(!schedule.Due(Int64.MaxValue,false),"terminal result received a startup recheck");
        }
        schedule.Record(AuthorizationPhase.RetryLater,300000);
        schedule.ArmStartupRecovery(AuthorizationPhase.RetryLater);
        Check(schedule.Due(360000,false),"rate-limited saved card did not receive a recheck");
        schedule.Record(AuthorizationPhase.Authorized,360000);
        Check(!schedule.Due(480000,false),"successful startup recovery retained idle retry budget");
        Console.WriteLine("PASS saved-card startup recovery without network change, with backoff and terminal safety");
    }

    private static void CheckIdleRevalidation()
    {
        var schedule=new LicenseRenewalSchedule();
        schedule.Invalidate(0,true);
        Check(!schedule.Due(60000,false),"network event armed an unverified context");
        schedule.Record(AuthorizationPhase.Authorized,0);
        schedule.Invalidate(1000);
        Check(!schedule.Due(120000,false),"manual invalidation armed an idle recheck");
        schedule.Invalidate(2000,true);
        Check(!schedule.Due(119999,false)&&schedule.Due(120000,false),"idle recheck skipped existing delay");
        for(long now=120000;now<=240000;now+=60000)
        {
            Check(schedule.Due(now,false),"idle retry budget exhausted early");
            schedule.Record(AuthorizationPhase.RetryLater,now);
            Check(!schedule.Due(now+59999,false),"idle retry skipped server backoff");
        }
        Check(!schedule.Due(300000,false)&&schedule.Due(300000,true),"idle retries continued without a network event");
        schedule.Invalidate(300000,true);
        Check(schedule.Due(360000,false),"new network event did not rearm revalidation");
        schedule.Record(AuthorizationPhase.Authorized,360000);
        Check(!schedule.Due(480000,false),"idle verification success started periodic polling");
        schedule.Record(AuthorizationPhase.Denied,480000);
        schedule.Invalidate(481000,true);
        Check(!schedule.Due(Int64.MaxValue,false),"network event retried explicit denial");
        Console.WriteLine("PASS idle revalidation event, bounded retries, rate backoff and terminal denial");
    }
}
#endif
