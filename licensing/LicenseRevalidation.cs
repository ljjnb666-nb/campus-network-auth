#if CHEZHI_LICENSED
using System;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Chezhi.Licensing;

internal sealed partial class DesktopLicenseGate
{
    private sealed class OfflineCheck
    {
        internal OfflineLicenseStore Store;
        internal OfflineLicenseStore.RevalidationCheckpoint Checkpoint;
        internal LicenseMetadata Claims;
        internal long CommittedExpiry;
        internal OfflineGrantState State;
        internal long LastUtc,Deadline;
        internal ulong MinimumRevision;
        internal byte[] CardHash;
    }
    private async Task<OfflineCheck> CaptureOfflineCheckAsync()
    {
        if(revalidationDigest==null||revalidationFingerprint==null)return null;
        byte[] digest=(byte[])revalidationDigest.Clone(),fp=(byte[])revalidationFingerprint.Clone();
        try
        {
            return await Task.Run(delegate{
                using(var key=Enrollment().OpenExisting())
                {
                    byte[] actual=key.Fingerprint;
                    int mismatch=0;
                    for(int i=0;i<32;i++)mismatch|=actual[i]^fp[i];
                    if(mismatch!=0)return null;
#if CHEZHI_LICENSE_UI_TEST
                    var store=OfflineLicenseStore.Fixture(fixture,actual,CandidateTrust.Scope);
#else
                    var store=new OfflineLicenseStore(actual,CandidateTrust.Scope,CandidateTrust.DeploymentScopedStorage);
#endif
                    OfflineLicenseStore.RevalidationCheckpoint checkpoint;
                    OfflineGrantState state;
                    long started=clock.ElapsedMilliseconds;
                    long utc=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    LicenseMetadata claims=store.BeginRevalidation(CreateClient(),key,digest,out checkpoint,out state,forDispatch:true);
                    return new OfflineCheck{Store=store,Checkpoint=checkpoint,Claims=claims,LastUtc=utc,State=state,
                        MinimumRevision=store.MinimumOnlineRevision(digest),CardHash=(byte[])digest.Clone(),
                        Deadline=claims==null?0:started+Math.Max(0,claims.ExpiresAt-utc)*1000};
                }
            });
        }
        finally{Array.Clear(digest,0,digest.Length);}
    }
    private bool SignedDecisionEnabled
    {
        get
        {
#if CHEZHI_LICENSE_UI_TEST
            return FixtureSignedDecision;
#else
            return CandidateTrust.SignedDecision;
#endif
        }
    }

    private bool AutomaticLeaseEnabled
    {
        get
        {
#if CHEZHI_LICENSE_UI_TEST
            return FixtureAutomaticLease;
#else
            return true;
#endif
        }
    }

    // Runs in the coordinator's existing worker and native ticket.
    // Only a fresh verified ordinary decision may trigger lease issuance.
    private LicenseStatus RefreshAutomaticLease(NativeLicenseClient sdk,WindowsDeviceKey key,byte[] card,
        LicenseMetadata initial,OfflineCheck offline,Action markHandled,bool signedDecision,out LicenseMetadata result,
        out NativeLicenseClient.DenialReason reason,out ulong denialRevision,out bool localCommitFailed)
    {
        result=initial;reason=NativeLicenseClient.DenialReason.Unspecified;denialRevision=0;
        localCommitFailed=false;
        if(signedDecision&&!sdk.SupportsLeaseDecision){result=null;return LicenseStatus.InternalFailure;}
        if(!sdk.SupportsAutomaticLease||!DesktopAuthorizationPolicy.ShouldRefreshLease(initial,
            offline==null?null:offline.Claims,DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            return LicenseStatus.Ok;
        if(offline==null)return LicenseStatus.InternalFailure;
        // Resolve the ordinary online attempt before writing a new fence.
        // Never allow a stale outcome to clear someone else's attempt.
        if(offline.Checkpoint!=null)
        {
            if(!offline.Store.RecordOnlineOutcome(offline.Checkpoint,LicenseStatus.Ok))
                return LicenseStatus.InternalFailure;
            markHandled();
        }
        byte[] hash;
        using(var sha=System.Security.Cryptography.SHA256.Create())hash=sha.ComputeHash(card);
        try
        {
            var pending=offline.Store.BeginAutomaticRequest(sdk,key,hash);
            LicenseMetadata next;byte[] raw;
            LicenseStatus status=signedDecision?
                sdk.AuthorizeWithLeaseDecision(LicenseOperation.Renew,card,key,pending.Request,out next,out raw,out reason,out denialRevision):
                sdk.AuthorizeWithLease(LicenseOperation.Renew,card,key,pending.Request,out next,out raw);
            if(status==LicenseStatus.Denied&&denialRevision!=0&&denialRevision<initial.Revision)
            {status=LicenseStatus.UntrustedResponse;reason=NativeLicenseClient.DenialReason.Unspecified;denialRevision=0;}
            if(status==LicenseStatus.Ok)
            {
                try
                {
                    if(next==null||next.Revision<initial.Revision)throw new InvalidDataException("Lease revision rollback.");
                    offline.CommittedExpiry=offline.Store.CommitAutomaticGrant(sdk,key,pending,next,raw).ExpiresAt;
                    result=next;return LicenseStatus.Ok;
                }
                catch(Exception)
                {
                    localCommitFailed=true;
                    offline.Store.FinishAutomaticFailure(pending,LicenseStatus.UntrustedResponse);
                    result=null;return LicenseStatus.UntrustedResponse;
                }
            }
            if(!offline.Store.FinishAutomaticFailure(pending,status,denialRevision))
            {result=null;reason=NativeLicenseClient.DenialReason.Unspecified;denialRevision=0;return LicenseStatus.InternalFailure;}
            // A disabled/older lease endpoint or transient outage is not a
            // denial. Keep only the original verified online receipt, not
            // an extended receipt or a newly invented offline grant.
            if(status==LicenseStatus.Unavailable||status==LicenseStatus.RetryLater)
            {
                automaticRetryAt=clock.ElapsedMilliseconds+600000;
                return LicenseStatus.Ok;
            }
            result=null;return status;
        }
        finally{Array.Clear(hash,0,hash.Length);}
    }

    private async Task<bool> CheckOnlineAsync(LicenseOperation op,int epoch,bool allowAutomaticLease=true)
    {
        LicenseCoordinator current=coordinator;
        if(current==null)return false;
        automaticLeaseVerificationFailed=false;
        offlineAdmission=null;verifiedOnlineDisplay=null;verifiedGrantDisplayUntil=0;
        OfflineCheck offline;
        try{offline=await CaptureOfflineCheckAsync();}
        catch(Exception error)
        {
            if(!closed&&epoch==generation&&current==coordinator)
            {
                current.NetworkChanged(false);current.NetworkChanged(true);
                if(error is OfflineStoreBusyException && activated)
                {
                    localMessage=renewal.RetryBusyStore(clock.ElapsedMilliseconds)
                        ?"本地授权记录正忙，将自动重试复核。"
                        :"本地授权记录持续占用，请稍后手动复核。";
                    return false;
                }
                localMessage=error is OfflineClockException?OfflineStatusMessage(OfflineGrantState.ClockError):
                    error is EnrollmentRecoveryRequired?"设备身份需要恢复，请检查 Windows 设备密钥。":
                    "无法安全读取或写入本地离线授权记录，已暂停复核。";
                renewal.Reset();
            }
            return false;
        }
        bool paired=offline!=null&&offline.Checkpoint!=null;
        bool outcomeHandled=false;
        LicenseMetadata display=null;
        bool signedDecision=SignedDecisionEnabled;
        bool clockRecovery=offline!=null&&offline.State==OfflineGrantState.ClockError;
        // Obtain fresh online authorization, but never attempt to replace the
        // old offline grant while its persisted clock protection blocks it.
        bool refreshLease=allowAutomaticLease&&AutomaticLeaseEnabled&&offline!=null&&!clockRecovery&&
            clock.ElapsedMilliseconds>=automaticRetryAt;
        bool leaseSecurityError=false,leaseLocalCommitFailed=false;
        LicenseCoordinator.VerifiedOnlineFollowup followup=delegate(NativeLicenseClient sdk,WindowsDeviceKey key,byte[] card,LicenseMetadata initial,
            out LicenseMetadata result,out NativeLicenseClient.DenialReason reason,out ulong denialRevision){
            result=initial;reason=NativeLicenseClient.DenialReason.Unspecified;denialRevision=0;
            if(epoch!=System.Threading.Volatile.Read(ref generation))
            {result=null;return LicenseStatus.Cancelled;}
#if CHEZHI_LICENSE_UI_TEST
            if(FixtureUntrustedResponses>0)
            {
                FixtureUntrustedResponses--;
                leaseSecurityError=refreshLease;
                result=null;
                return LicenseStatus.UntrustedResponse;
            }
#endif
            LicenseStatus status=refreshLease?RefreshAutomaticLease(sdk,key,card,initial,offline,
                delegate{outcomeHandled=true;},signedDecision,out result,out reason,out denialRevision,out leaseLocalCommitFailed):LicenseStatus.Ok;
            leaseSecurityError=refreshLease&&status==LicenseStatus.UntrustedResponse;
            if(status==LicenseStatus.Ok)display=result;
            return status;
        };
        Task<bool> call=closed||epoch!=generation||current!=coordinator?null:
            current.VerifyAsync(op,offline==null?0:Math.Max(offline.MinimumRevision,paired?offline.Checkpoint.MinimumRevision:0),
                followup);
        if(call==null&&paired)
            await Task.Run(delegate{offline.Store.RecordOnlineOutcome(offline.Checkpoint,LicenseStatus.Cancelled);});
        bool ok=false;
        bool networkInterrupted=false;
        AuthorizationPhase phase;
        onlineDispatched=call!=null;
        try
        {
#if CHEZHI_LICENSE_UI_TEST
            // Test-only UI-thread boundary after native dispatch and before consuming the result.
            if(call!=null&&FixtureAfterDispatch!=null)FixtureAfterDispatch();
#endif
            ok=call!=null&&await call;
            phase=current.Phase;
            networkInterrupted=networkInvalidationPending;
        }
        finally
        {
            onlineDispatched=false;
            if(networkInvalidationPending)
            {
                if(!closed&&current==coordinator){current.NetworkChanged(false);current.NetworkChanged(true);}
                networkInvalidationPending=false;
            }
        }
        if(closed||epoch!=generation||current!=coordinator)
        {
            // The network change invalidates admission, but a finished
            // transport-only failure can still settle its own fresh fence.
            // The store rejects inherited or superseded checkpoints.
            if(networkInterrupted&&paired&&!outcomeHandled&&
                (phase==AuthorizationPhase.NetworkUnavailable||phase==AuthorizationPhase.RetryLater))
            {
                var transient=phase==AuthorizationPhase.NetworkUnavailable?LicenseStatus.Unavailable:LicenseStatus.RetryLater;
                try{await Task.Run(delegate{return offline.Store.RecordOnlineOutcome(offline.Checkpoint,transient);});}
                catch(Exception){} // A failed write leaves the restriction in place.
            }
            return false;
        }
        localMessage=null;
        if(phase==AuthorizationPhase.SecurityError&&leaseSecurityError)
        {
            automaticLeaseVerificationFailed=true;
            localMessage=leaseLocalCommitFailed?
                "离线授权已收到，本地复验或保存未完成。请保留原授权记录。（L14）":
                "自动签发的离线授权响应未通过安全校验。（L13）";
        }
        renewal.Record(phase,clock.ElapsedMilliseconds);
        if(offline!=null&&(!paired||offline.Claims==null)&&(phase==AuthorizationPhase.NetworkUnavailable||phase==AuthorizationPhase.RetryLater))
            localMessage=OfflineStatusMessage(offline.State);
        if(call!=null&&offline!=null&&!paired&&!outcomeHandled&&phase==AuthorizationPhase.Denied&&current.DenialRevision!=0)
        {
            // No matching live grant is required to retain an authenticated
            // negative epoch (first activation, historical or already denied).
            ulong denied=current.DenialRevision;
            try
            {
                if(!await Task.Run(delegate{return offline.Store.RecordVerifiedDenial(offline.CardHash,denied);})&&
                    !closed&&epoch==generation&&current==coordinator)
                    localMessage="授权请求被拒绝；拒绝版本低于本地记录。";
            }
            catch(Exception)
            {
                if(!closed&&epoch==generation&&current==coordinator)
                    localMessage="授权请求被拒绝，但本地拒绝记录写入失败。请重新检查授权。";
            }
        }
        if(call!=null&&paired&&!outcomeHandled)
        {
            LicenseStatus outcome=ok?LicenseStatus.Ok:
                phase==AuthorizationPhase.Denied?LicenseStatus.Denied:
                phase==AuthorizationPhase.NetworkUnavailable?LicenseStatus.Unavailable:
                phase==AuthorizationPhase.RetryLater?LicenseStatus.RetryLater:LicenseStatus.InternalFailure;
            try
            {
                // The exact-grant snapshot prevents a late denial from
                // overwriting a replacement authorization.
                ulong denialRevision=outcome==LicenseStatus.Denied?current.DenialRevision:0;
                bool recorded=await Task.Run(delegate{return offline.Store.RecordOnlineOutcome(offline.Checkpoint,outcome,denialRevision);});
                if(!closed&&epoch==generation&&current==coordinator)
                {
                    if(!recorded&&outcome==LicenseStatus.Denied)
                        localMessage="授权请求被拒绝；本地授权记录已变更，未写入旧结果。";
                    if(!recorded&&offline.Claims!=null&&offline.Checkpoint.NeedsConfirmedResult&&
                        (outcome==LicenseStatus.Unavailable||outcome==LicenseStatus.RetryLater))
                        localMessage="上次在线复核尚未确认。请联网重新核验当前卡密。（L09）";
                    if(recorded&&offline.Claims!=null&&(outcome==LicenseStatus.Unavailable||outcome==LicenseStatus.RetryLater))
                        offlineAdmission=offline;
                }
            }
            catch(Exception)
            {
                if(!closed&&epoch==generation&&current==coordinator&&outcome==LicenseStatus.Denied)
                    localMessage="授权请求被拒绝，但本地拒绝记录写入失败。请重新检查授权。";
            }
        }
        if(closed||epoch!=generation||current!=coordinator||!Allowed)return false;
        if(ok&&OnlineAllowed)
        {
            verifiedOnlineDisplay=display;
            lastOnlineCheck=DateTime.Now;
            if(offline!=null)
                verifiedGrantDisplayUntil=offline.CommittedExpiry!=0?offline.CommittedExpiry:
                    (offline.Claims!=null&&display!=null&&offline.Claims.Revision==display.Revision?offline.Claims.ExpiresAt:0);
        }
        activated=true;localMessage=null;
        await SaveAfterSuccessAsync(epoch);
        if(!closed&&epoch==generation&&ok&&localMessage==null&&clockRecovery)
            localMessage="在线授权已验证。Windows 时间与本机记录不一致，目前仅可在线使用；请同步系统时间，若仍无法离线使用请联系售后。（L04）";
        else if(!closed&&epoch==generation&&ok&&localMessage==null&&offline!=null&&offline.Claims==null&&
            clock.ElapsedMilliseconds<automaticRetryAt)
            localMessage="在线授权已验证，暂未取得离线授权。断开当前互联网连接前，请先检查已保存的离线授权。";
        return !closed&&epoch==generation&&Allowed;
    }
}
#endif
