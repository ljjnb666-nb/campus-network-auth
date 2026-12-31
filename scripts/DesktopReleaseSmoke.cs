using System;
using System.IO;
using System.Threading.Tasks;
using Chezhi.Licensing;

internal static class DesktopReleaseSmoke
{
    private static void Check(bool valid, string scenario)
    {
        if (!valid) throw new InvalidOperationException(scenario);
    }

    private sealed class PendingReply : TextReader
    {
        internal readonly TaskCompletionSource<int> Pending = new TaskCompletionSource<int>();
        public override Task<int> ReadBlockAsync(char[] buffer, int index, int count) { return Pending.Task; }
    }

    private static void CheckReply(TextReader reader, Type errorType)
    {
        using (reader)
        {
            try { DesktopInstallHandoff.ReadReplyAsync(reader, TimeSpan.FromSeconds(1)).GetAwaiter().GetResult(); }
            catch (IOException error) { Check(error.GetType() == errorType, "unexpected reply error"); return; }
            Check(errorType == null, "unexpected handoff approval");
        }
    }

    private static async Task CheckUpdates()
    {
        int calls = 0;
        var source = new TaskCompletionSource<UpdateOffer>();
        System.Threading.CancellationToken token = default(System.Threading.CancellationToken);
        var checks = new UpdateChecks(cancellation => {
            calls++;
            token = cancellation;
            return source.Task;
        });
        var required = new UpdateOffer { version = "2.0.0", required = true,
            policy_valid_until = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600 };
        var first = checks.RefreshAsync();
        Check(checks.Busy && first == checks.RefreshAsync() && calls == 1, "duplicate update query");
        source.SetResult(required);
        var verified = await first;
        Check(checks.IsCurrent(verified) && verified.Offer == required && !checks.Busy
            && checks.RequiredVersion == required.version, "mandatory policy lost");

        source = new TaskCompletionSource<UpdateOffer>();
        source.SetException(new IOException("offline"));
        Check((await checks.RefreshAsync()).Status == UpdateChecks.Outcome.Failed
            && checks.RequiredVersion == required.version, "outage cleared policy");
        source = new TaskCompletionSource<UpdateOffer>();
        source.SetCanceled();
        Check((await checks.RefreshAsync()).Status == UpdateChecks.Outcome.Timeout
            && checks.RequiredVersion == required.version, "timeout cleared policy");

        source = new TaskCompletionSource<UpdateOffer>();
        var late = checks.RefreshAsync();
        var prior = checks.Supersede();
        Check(prior == late && token.IsCancellationRequested, "manual takeover");
        checks.ObserveManual(null);
        source.SetResult(required);
        await prior;
        Check(await late == null && checks.RequiredVersion == null, "late reply undid withdrawal");

        source = new TaskCompletionSource<UpdateOffer>();
        var revoked = checks.RefreshAsync();
        int consent = checks.ConsentRevision;
        checks.ConsentChanged();
        Check(checks.ConsentRevision != consent && token.IsCancellationRequested, "consent revision");
        source.SetResult(required);
        Check(await revoked == null && !checks.IsCurrent(verified), "revoked check accepted");
        source = new TaskCompletionSource<UpdateOffer>();
        var closing = checks.RefreshAsync();
        checks.Dispose();
        source.SetResult(required);
        Check(await closing == null && token.IsCancellationRequested && await checks.RefreshAsync() == null
            && checks.RequiredVersion == null, "update after shutdown");
        Console.WriteLine("PASS shared update query, policy retention, supersession, consent and shutdown");
    }

    private static void RejectRecord(Action read)
    {
        try { read(); }
        catch (System.Security.SecurityException) { return; }
        throw new Exception("unsafe recovery record accepted");
    }

    private static void TransactionRecords()
    {
        const string root = @"C:\fixture\app";
        var fresh = ManualTransaction.Create(root, true, null, false);
        Check(fresh.Marker == "fresh" && fresh.Destination.Serialize() == root + "\n" &&
            fresh.Destination.BackupPath("work", "app") == "work", "fresh journal");
        var repair = ManualTransaction.Create(root, false, new Version(1, 0, 4), true);
        var destination = ManualDestination.Parse(repair.Destination.Serialize());
        destination.Validate(root, false);
        var restored = ManualTransaction.Recover(destination, repair.Marker);
        Check(restored.Damaged && restored.Installed == repair.Installed && repair.Marker == "damaged:1.0.4" &&
            destination.BackupPath("work", "app") == @"C:\fixture\.app-rollback-" + destination.BackupId,
            "cross-volume repair journal");
        RejectRecord(() => destination.Validate(root, true));
        RejectRecord(() => destination.Validate(root + "-other", false));
        RejectRecord(() => ManualDestination.Parse(root + "\n../other"));
        RejectRecord(() => ManualDestination.Parse(root + "\n\n"));
        RejectRecord(() => ManualTransaction.Recover(destination, "damaged:fresh"));
        RejectRecord(() => ManualTransaction.Recover(destination, "01.0.4"));
        Console.WriteLine("PASS fresh and repair journal compatibility, destination and volume mismatch");
    }

    private sealed class RefusedSession : IUpdateSession
    {
        public System.Diagnostics.Process Owner { get { return null; } }
        public int Generation { get { return 2; } }
        public bool ServicePending { get; set; }
        public bool JournalBlocked { get; set; }
        public int Reservations;
        public bool Timeout;
        public Task<IDisposable> ReserveServiceAsync()
        {
            Reservations++;
            if (Timeout) throw new TimeoutException();
            return Task.FromResult<IDisposable>(null);
        }
        public Task<bool> ReviewServiceAsync() { return Task.FromResult(!JournalBlocked); }
        public bool Connecting { get; set; }
        public bool Idle { get { return true; } }
        public bool CanPrepare(System.Diagnostics.Process owner,int generation) { return generation==2; }
        public bool Left;
        public bool LeaveSettings() { Left=true; return true; }
        public Task<bool> StopAsync(System.Diagnostics.Process owner,int generation,Func<bool> ready,Func<int> remaining)
        { throw new Exception("unexpected session stop"); }
    }

    private static void CheckInstallAdmission()
    {
        using(var coordinator = new UpdateCoordinator())
        {
            var session = new RefusedSession { ServicePending=true };
            Check(!coordinator.PrepareAsync(session,null,null).GetAwaiter().GetResult() &&
                coordinator.FailureKind==UpdateActivity.ServicePending && !session.Left, "pending service");
            session.ServicePending=false;
            session.JournalBlocked=true;
            Check(!coordinator.PrepareAsync(session,null,null).GetAwaiter().GetResult() &&
                coordinator.FailureKind==UpdateActivity.ServicePending && !session.Left, "cached pending journal");
            session.JournalBlocked=false;
            session.Connecting=true;
            Check(!coordinator.PrepareAsync(session,null,null).GetAwaiter().GetResult() &&
                coordinator.FailureKind==UpdateActivity.Busy && !session.Left, "busy session");
            session.Connecting=false;
            Check(!coordinator.PrepareAsync(session,null,()=>!session.Left).GetAwaiter().GetResult() &&
                session.Left && !coordinator.Ready && coordinator.FailureKind==UpdateActivity.Busy,
                "consent revoked during settings confirmation");
            Check(session.Reservations==0 && !coordinator.PrepareAsync(session,null,null).GetAwaiter().GetResult() &&
                session.Reservations==1 && coordinator.FailureKind==UpdateActivity.ServicePending, "disk journal pending");
            session.Timeout=true;
            Check(!coordinator.PrepareAsync(session,null,null).GetAwaiter().GetResult() &&
                session.Reservations==2 && !coordinator.Ready && coordinator.FailureKind==UpdateActivity.ServicePending,
                "disk journal timeout");
        }
        Console.WriteLine("UPDATE_COORDINATOR_PASS cases=6");
    }

    private static void Main()
    {
        CheckInstallAdmission();
        var stamp=new DateTime(2026,12,30,1,2,3);
        string hint = UpdateBuildInfo.Version + "|9.0.0|" + new string('a',64);
        Check(UpdateHistory.ParseHint(hint) != null && UpdateHistory.ParseHint(hint+"x") == null &&
            UpdateHistory.ParseHint(hint.Replace("9.0.0","0.0.1")) == null &&
            UpdateHistory.ParseHint("0"+hint) == null, "download hint scope");
        Check(UpdateHistory.FailureText(UpdateActivity.ReviewFailed)!=null &&
            UpdateHistory.FailureText(UpdateActivity.Downloaded)==null &&
            UpdateHistory.FailureText(UpdateActivity.Checked)==null &&
            UpdateHistory.FailureText((UpdateActivity)999)==null, "typed failure diagnostic");
        var entry=UpdateHistory.Encode(UpdateActivity.Restored,"1.0.4",stamp);
        Check(UpdateHistory.Decode(entry).Contains("1.0.4") && UpdateHistory.Decode(entry+"x")==null &&
            UpdateHistory.Decode("20261230010203|Unknown|1.0.4")==null &&
            !UpdateHistory.Encode(UpdateActivity.CheckFailed,"private-output",stamp).Contains("private-output"),
            "display history validation");
        TransactionRecords();
        CheckUpdates().GetAwaiter().GetResult();
        CheckReply(new StringReader("READY\n"), null);
        CheckReply(new StringReader("SPACE\n"), typeof(DesktopUpdateSpaceException));
        CheckReply(new StringReader("ACLNO\n"), typeof(DesktopUpdatePermissionsException));
        CheckReply(new StringReader("READY"), typeof(IOException));
        CheckReply(new StringReader("OTHER\n"), typeof(IOException));
        var stalled = new PendingReply();
        foreach (var reply in new[] { "CHECK", "SHORT", "STALE", "BADPK", "ERROR" })
            CheckReply(new StringReader(reply + "\n"), typeof(InstallPreparationException));
        CheckReply(stalled, typeof(InstallPreparationException));
        Check(DesktopInstallHandoff.IdleBudgetSeconds == 50 && DesktopInstallHandoff.StopBudgetSeconds == 125 &&
            DesktopInstallHandoff.StopBudgetSeconds >= WindowLifetime.StopGraceSeconds + 20, "shutdown budget");
        Check(DesktopInstallHandoff.RemainingSeconds(true,0)==125 && DesktopInstallHandoff.RemainingSeconds(false,0)==50 &&
            DesktopInstallHandoff.RemainingSeconds(true,124.9)==1 && DesktopInstallHandoff.RemainingSeconds(true,125)==0 &&
            DesktopInstallHandoff.RemainingSeconds(false,51)==0, "handoff countdown");
        Check(DesktopInstallHandoff.HasStopMargin(5,WindowLifetime.StopGraceSeconds) &&
            !DesktopInstallHandoff.HasStopMargin(15,WindowLifetime.StopGraceSeconds), "slow pre-stop review");
        stalled.Pending.SetException(new IOException("late pipe failure"));
        Console.WriteLine("PASS install handoff replies, short read and timeout");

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
        foreach (string line in new[] { null, "", "noise", "{", "{\"total\":\"bad\"}",
            "{\"downloaded\":9223372036854775808}", new string('{', 257) })
            Check(UpdateProtocol.ReadProgress(line) == null, "malformed progress");
        var progress = UpdateProtocol.ReadProgress("{\"total\":40,\"downloaded\":10}");
        Check(progress != null && UpdateProtocol.ProgressValue(progress.downloaded, progress.total, 1000) == 250
            && UpdateProtocol.ProgressValue(long.MaxValue - 1, long.MaxValue, 1000) == 999
            && UpdateProtocol.ProgressValue(long.MaxValue, 42, 1000) == 1000
            && UpdateProtocol.ProgressValue(-1, 42, 1000) == 0, "bounded progress");
        try
        {
            UpdateProtocol.Decode<UpdateOffer>("{\"bytes\":\"private-helper-output\"}");
            throw new Exception("invalid offer accepted");
        }
        catch (System.IO.IOException error)
        {
            Check(!error.Message.Contains("private-helper-output"), "invalid offer output leaked");
        }
        Console.WriteLine("PASS independent license expiry, installer space and update error handling");
    }
}
