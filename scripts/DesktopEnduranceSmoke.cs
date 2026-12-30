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

    private static void Main()
    {
        var flow = new OperationCoordinator();
        var state = new ConnectionState();
        var retry = new ConnectionRecovery();
        var history = new SessionDiagnostics();
        var notices = new NoticePolicy();
        var start = new DateTime(2025,1,1);
        for (int i=0;i<10000;i++)
        {
            long now = i*120000L;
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
            flow.ServiceBusy=true;
            Check(!flow.TryBeginCheck(flow.Generation) &&
                !flow.CanFinishUpdate(false,false,false,Auth.Idle), "service");
            flow.ServiceBusy=false;
            Check(state.TrySetCore(Core.Starting) && state.TrySetCore(Core.Running) &&
                state.TrySetAuth(Auth.Authenticating,"test") && state.TrySetAuth(Auth.Authenticated,"test"), "start");
            flow.Stopping=true;
            Check(flow.Permissions(false,true,false).Stop==Stop.None &&
                flow.Permissions(false,true,true).Stop==Stop.ForceCore, "stop grace");
            Check(state.TrySetCore(Core.Stopping) && state.TrySetAuth(Auth.LoggingOut,"test") &&
                state.TrySetCore(Core.Exited) && state.TrySetAuth(Auth.Idle,"test"), "exit");
            flow.Stopping=false;
            Check(flow.CanFinishUpdate(false,false,false,Auth.Failed) &&
                !flow.CanFinishUpdate(false,false,true,Auth.Failed) &&
                !flow.CanFinishUpdate(true,false,false,Auth.Idle), "install gate");
            flow.ExitRequested=true;
            Check(!flow.CanPrepareUpdate(flow.Generation,false,false) &&
                flow.CanFinishUpdate(false,false,false,Auth.Idle),"approved exit");
            flow.ExitRequested=false;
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
            var time=start.AddMilliseconds(now);
            history.BeginAttempt();
            history.Mark("start",0,time);
            history.Record("network_online",time);
            history.Record("network_online",time.AddSeconds(1));
            Check(history.HeartbeatCount==2 && history.Count<=200, "bounded history");
            Check(notices.Admit("test",now) && !notices.Admit("test",now+29999) &&
                notices.Admit("test",now+30000), "notice interval");
        }
        Check(history.Count==200 && state.RejectedTransitions.Count==0, "long run");
        Console.WriteLine("DESKTOP_ENDURANCE_PASS simulated_cycles=10000");
    }
}
