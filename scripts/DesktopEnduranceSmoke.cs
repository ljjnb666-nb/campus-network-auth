using RetryDecision = ConnectionController.RetryDecision;
using System;
using Auth = ConnectionStates.AuthState;
using Core = ConnectionStates.CoreState;
using Failure = ConnectionStates.FailureKind;
using Stop = ConnectionStates.StopIntent;

internal static class DesktopEnduranceSmoke
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new Exception(scenario);
    }

    private sealed class Lease : IDisposable
    {
        internal int Disposals;
        public void Dispose() { Disposals++; }
    }

    private static void Main()
    {
        var nested = new OperationCoordinator();
        nested.BeginConnection();
        int epoch = nested.Generation;
        Check(nested.TryBeginCheck(epoch) && nested.TryBeginService(true) &&
            nested.Permissions(false,false,false).Stop == Stop.CancelConnection, "cancel nested inspection");
        var cancelled = nested.ObservationCancelled;
        nested.Cancel();
        Check(cancelled.IsCompleted && !nested.BeginMutation(epoch), "mutation after cancel");
        nested.FinishService(false);
        nested.EndCheck();
        nested.BeginConnection();
        Check(nested.TryBeginCheck(nested.Generation) && nested.TryBeginService(true) &&
            nested.BeginMutation(nested.Generation) && nested.Permissions(false,false,false).Stop == Stop.None,
            "protect mutation");
        nested.FinishService(true);
        nested.EndCheck();
        Check(nested.CanReviewPending && !nested.TryBeginService(false) && !nested.Quiescent, "review only");
        Check(nested.TryBeginReview() && !nested.TryBeginReview() && !nested.TryBeginService(false),
            "review must exclude another review and service launch");
        nested.FinishService(false);
        Check(!nested.CanReviewPending && nested.Quiescent, "review settled");
        int startup = nested.Generation;
        Check(!nested.TryBeginStartupReconciliation(startup-1) && nested.TryBeginStartupReconciliation(startup) &&
            !nested.Quiescent && !nested.TryBeginReview(), "startup write must own service");
        nested.FinishService(false);
        Check(nested.Generation == startup && nested.Quiescent, "startup reservation consumed user intent");
        var flow = new OperationCoordinator();
        var state = new ConnectionState();
        var retry = new ConnectionRecovery();
        var history = new SessionDiagnostics();
        var notices = new NotificationCenter();
        var settings = new DesktopPreferences(false,true,true,false,notifyConnected:true);
        var stamp = new DateTime(2026,1,1,10,20,0);
        notices.BeginConnection();
        Check(notices.Online(settings,stamp)!=null && notices.Online(settings,stamp)==null,"single notification");
        Check(notices.Disconnected(settings,0)!=null && notices.Online(settings,stamp)!=null &&
            notices.LastRecovery!=null,"recovery notification");
        notices.BeginConnection();
        Check(notices.LastRecovery==null && notices.Disconnected(settings,ConnectionRecovery.Limit)==null,
            "notification reset and retry limit");
        var pending = new System.Threading.Tasks.TaskCompletionSource<bool>();
        history.BeginAttempt();
        var late = history.MeasureAsync(SessionDiagnostics.Stage.Core,()=>pending.Task,()=>true);
        history.BeginAttempt();
        pending.SetResult(true);
        Check(late.GetAwaiter().GetResult() && !history.Durations.Contains("ms"), "previous attempt timing leaked");
        Console.WriteLine("NOTIFICATION_TIMING_PASS");
        var install = new InstallCoordinator<Lease>();
        var owner = new object();
        var session = new ConnectionController();
        var first = new AuthTask("fixture","fixture",1,false);
        var other = new AuthTask("other","fixture",1,false);
        foreach(bool extended in new[] {false,true})
        {
            var reconnect=new ConnectionController();
            reconnect.Recovery.ExtendedWait=extended;
            Check(reconnect.TryBegin(first),"begin link outage");
            reconnect.Recovery.Fail(Failure.Network);
            Check(reconnect.Schedule(true)==ConnectionRecovery.Plan.StartTimer && reconnect.Recovery.Arm(0),"arm link outage");
            int remaining;
            int end=10000+(extended ? 300000 : 60000);
            reconnect.Operations.BeginStop();
            Check(reconnect.TryRetry(Auth.RetryScheduled,false,end-1,true,out remaining)==RetryDecision.Wait &&
                remaining>0 && reconnect.Recovery.Waiting,"manual retry during stop");
            reconnect.Operations.FinishStop();
            Check(reconnect.TryRetry(Auth.RetryScheduled,true,end-1,false,out remaining)==RetryDecision.Wait &&
                reconnect.Recovery.RemainingSeconds(end-1)==1 && reconnect.Active!=null, "early outage expiry");
            Check(reconnect.TryRetry(Auth.RetryScheduled,true,end,false,out remaining)==RetryDecision.Expired &&
                !reconnect.Recovery.Waiting && reconnect.Active==null &&
                reconnect.TryRetry(Auth.RetryScheduled,false,end+1,false,out remaining)==RetryDecision.Inactive,"revived after outage expiry");
        }
        Console.WriteLine("LINK_WAIT_POLICY_PASS");
        var start = new DateTime(2025,1,1);
        for (int i=0;i<10000;i++)
        {
            long now = i*120000L;
            Check(session.TryBegin(first) && !session.TryBegin(other),"duplicate task");
            int old=session.Operations.Generation;
            Check(session.MayLaunch(old,first) && !session.MayLaunch(old,other),"snapshot identity");
            session.Recovery.Fail(Failure.Network);
            Check(session.Schedule(true)==ConnectionRecovery.Plan.StartTimer && session.Recovery.Arm(now),"scheduled");
            int wait;
            Check(session.TryRetry(Auth.RetryScheduled,true,now+10000,false,out wait)==RetryDecision.Wait && wait==1000,"link wait");
            Check(session.Recovery.MayWakeForLink(false,now+10001) &&
                !session.Recovery.MayWakeForLink(true,now+10001) &&
                !session.Recovery.MayWakeForLink(false,now+9999),"link wake gate");
            Check(session.TryRetry(Auth.RetryScheduled,false,now+11000,false,out wait)==RetryDecision.Start &&
                session.TryRetry(Auth.RetryScheduled,false,now+11000,true,out wait)==RetryDecision.Inactive,"retry admission");
            session.Cancel();
            Check(!session.MayLaunch(old,first) && session.Active==null && session.TryBegin(first) &&
                !session.MayLaunch(old,first),"late completion");
            session.Recovery.Fail(Failure.Authentication);
            Check(session.Schedule(true)==ConnectionRecovery.Plan.Stop && session.Active==null,"credential release");
            flow.BeginConnection();
            int generation = flow.Generation;
            Check(flow.TryBeginCheck(generation) && !flow.TryBeginCheck(generation), "duplicate");
            var signal = flow.ObservationCancelled;
            Check(!flow.CanPrepareUpdate(generation,false,false) &&
                flow.Permissions(false,false,false).Stop==Stop.CancelConnection, "preflight");
            flow.Cancel();
            Check(signal.IsCompleted && !flow.IsCurrent(generation,true,true) &&
                !flow.Permissions(false,false,false).CanConnect, "cancelled");
            flow.EndCheck();
            Check(flow.Permissions(false,false,false).CanConnect, "idle");
            flow.BeginConnection();
            Check(!flow.TryBeginCheck(generation), "old generation");
            Check(flow.TryBeginService(false) && !flow.TryBeginService(false),"duplicate service");
            flow.FinishService(true);
            Check(flow.ServiceBusy,"unconfirmed service");
            Check(!flow.TryBeginCheck(flow.Generation) &&
                !flow.CanFinishUpdate(false,false,false,Auth.Idle), "service");
            flow.FinishService(false);
            Check(state.TrySetCore(Core.Starting) && state.TrySetCore(Core.Running) &&
                state.TrySetAuth(Auth.Authenticating,"test") && state.TrySetAuth(Auth.Authenticated,"test"), "start");
            flow.BeginStop();
            Check(flow.Permissions(false,true,false).Stop==Stop.None &&
                flow.Permissions(false,true,true).Stop==Stop.ForceCore, "stop grace");
            Check(state.TrySetCore(Core.Stopping) && state.TrySetAuth(Auth.LoggingOut,"test") &&
                state.TrySetCore(Core.Exited) && state.TrySetAuth(Auth.Idle,"test"), "exit");
            flow.FinishStop();
            Check(flow.CanFinishUpdate(false,false,false,Auth.Failed) &&
                !flow.CanFinishUpdate(false,false,true,Auth.Failed) &&
                !flow.CanFinishUpdate(true,false,false,Auth.Idle), "install gate");
            flow.RequestExit();
            Check(!flow.CanPrepareUpdate(flow.Generation,false,false) &&
                flow.CanFinishUpdate(false,false,false,Auth.Idle),"approved exit");
            flow.WithdrawExit();
            retry.BeginConnection();
            retry.Fail(Failure.Network);
            Check(retry.Schedule(true,true,false,false)==ConnectionRecovery.Plan.StartTimer &&
                retry.Arm(now), "schedule");
            flow.ChangePower(true);
            retry.Pause();
            Check(!flow.Permissions(false,false,false).CanConnect && !retry.TryConsume(now,true),"suspend");
            flow.ChangePower(false);
            Check(retry.Arm(now) && !retry.TryConsume(now+9999,false), "backoff");
            Check(retry.HoldForLink(true,now+10000,false) && retry.HoldForLink(true,now+69999,false), "link down");
            Check(!retry.HoldForLink(i%2==0,now+(i%2==0 ? 70000 : 12000),false), "link up or timeout");
            Check(retry.TryConsume(now+70000,false) && !retry.TryConsume(now+70000,true), "one retry");
            retry.Cancel();
            Check(!retry.TryConsume(now+90000,true) && !retry.Arm(now+90000),"no revival");
            retry.BeginRun();
            retry.Fail(Failure.Authentication);
            Check(retry.Schedule(true,true,false,false)==ConnectionRecovery.Plan.Stop, "auth rejection");
            var lease = new Lease();
            Check(install.TryBegin() && !install.TryBegin() &&
                install.TryRetain(lease,owner,flow.Generation), "install reservation");
            var result = install.Take(i%3==1 ? new object() : owner, flow.Generation+(i%3==2 ? 1 : 0));
            Check((result!=null)==(i%3==0) && install.Take(owner,flow.Generation)==null,"stale or duplicate exit");
            if(result!=null) result.Dispose();
            Check(lease.Disposals==1,"helper ownership");
            var time=start.AddMilliseconds(now);
            Check(retry.ClassifyExit(true)==null && retry.ClassifyExit(false)==Failure.Authentication,"exit cause");
            history.RecordIncident((Failure)(i%3),false,i,time);
            Check(history.IncidentCount<=5 && !String.IsNullOrEmpty(history.Advice),"bounded advice");
            history.BeginAttempt();
            history.Mark("start",0,time);
            history.Record("network_online",time);
            history.Record("network_online",time.AddSeconds(1));
            Check(history.HeartbeatCount==2 && history.Count<=200, "bounded history");
            Check(notices.Admit("test",now) && !notices.Admit("test",now+29999) &&
                notices.Admit("test",now+30000), "notice interval");
        }
        Check(history.IncidentCount==5 && history.IncidentHistory.Contains("9999") &&
            !history.IncidentHistory.Contains("9994"),"incident eviction");
        var sample = new SessionDiagnostics();
        sample.BeginAttempt(true);
        sample.AddDuration(SessionDiagnostics.Stage.Authorization,20);
        sample.AddDuration(SessionDiagnostics.Stage.Authorization,7);
        sample.AddDuration(SessionDiagnostics.Stage.Environment,31);
        sample.AddDuration(SessionDiagnostics.Stage.Core,12);
        Check(sample.Durations.Contains("27 ms") && sample.Durations.Contains("31 ms") &&
            sample.Durations.Contains("12 ms"),"stage totals");
        sample.Online(start);
        sample.Online(start);
        sample.BeginAttempt(false);
        sample.Online(start);
        Check(sample.Recoveries==1 && !sample.Durations.Contains("27 ms"),"automatic recovery only");
        sample.RecordIncident(Failure.Network,false,2,start,true);
        Check(sample.LastFailure.Contains("接口变化"),"interface change");
        sample.RecordIncident(Failure.Network,true,2,start,true);
        Check(sample.LastFailure.Contains("不可用"),"link down precedence");
        var held = new ConnectionRecovery();
        held.BeginConnection();
        held.Fail(Failure.Network);
        held.Schedule(true,true,false,false);
        held.Arm(0);
        held.HoldForLink(true,10000,false);
        held.Cancel();
        Check(!held.MayWakeForLink(false,11000),"cancelled link wake");
        var snapshot=new DiagnosticReport { Build="fixture", Revision="test", Dpi=144, Journal="synthetic-journal" };
        var text=snapshot.Render(state,held,session.Operations,sample);
        Check(text.Contains("synthetic-journal") && text.Contains("DPI: 144") && text.Contains(sample.Durations)
            && !text.Contains("最近一次本机检测"),"diagnostic export without a fresh probe");
        snapshot.Recent="synthetic-network";
        Check(snapshot.Render(state,held,session.Operations,sample).Contains("synthetic-network"),"fresh probe export");
        Console.WriteLine("DIAGNOSTIC_EXPORT_PASS");
        Console.WriteLine("RECOVERY_DIAGNOSTICS_PASS");
        Check(install.TryBegin(),"prepare before close");
        install.Dispose();
        Check(!install.TryBegin() && !install.TryRetain(new Lease(),owner,0),"late install");
        Check(history.Count==200 && state.RejectedTransitions.Count==0, "long run");
        Console.WriteLine("DESKTOP_ENDURANCE_PASS simulated_cycles=10000");
    }
}
