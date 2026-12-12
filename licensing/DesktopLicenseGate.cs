#if CHEZHI_LICENSED
using System;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Chezhi.Licensing;

// All entrypoints are called on the WinForms thread; worker completion
// resumes there. Device enrollment always requires the user's consent.
internal sealed class DesktopLicenseGate : IDisposable
{
    private LicenseCoordinator coordinator;
    private bool closed,busy,activated,automaticLeaseVerificationFailed;
    private int generation;
    private bool onlineDispatched, networkInvalidationPending;
    private long automaticRetryAt;
    private string localMessage;
    private byte[] pendingCard,pendingFingerprint;
    private byte[] revalidationDigest,revalidationFingerprint;
    private OfflineCheck offlineAdmission;
    // Display-only metadata, published only after the current online attempt is admitted.
    private LicenseMetadata verifiedOnlineDisplay;
    private long verifiedGrantDisplayUntil;
    private readonly System.Diagnostics.Stopwatch clock=System.Diagnostics.Stopwatch.StartNew();
    private readonly LicenseRenewalSchedule renewal=new LicenseRenewalSchedule();
#if CHEZHI_LICENSE_UI_TEST
    private readonly Guid fixture;
    internal string FixtureCard;
    internal bool FixtureRemember,FixtureCancel;
    internal bool FixtureConfirmFirst=true;
    internal Func<bool> FixtureTpmAvailable=delegate{return false;};
    internal int FixtureDialogCount,FixtureConfirmationCount;
    internal string FixtureLastVerifyButtonText;
    internal int FixtureOfflineAction=-1,FixtureOfflineDialogCount;
    internal bool FixtureDefaultRemember;
    internal string FixtureOfflinePath;
    internal Action FixtureAfterDispatch;
    internal int FixtureUntrustedResponses;
    internal bool FixtureAutomaticLease,FixtureSignedDecision;
    internal void FixtureSavedRecoveryDue(){renewal.FixtureMakeDue(clock.ElapsedMilliseconds);}
    internal void FixtureLeaseRetryDue(){automaticRetryAt=0;}
    internal DesktopLicenseGate(Guid id)
    {
        if(id==Guid.Empty)throw new ArgumentException("fixture");
        fixture=id;
    }
    internal void FixtureRenewDue()
    {
        renewal.Record(AuthorizationPhase.Authorized,clock.ElapsedMilliseconds-120000);
    }
#else
    internal DesktopLicenseGate() {}
#endif
    private DeviceEnrollment Enrollment()
    {
#if CHEZHI_LICENSE_UI_TEST
        return DeviceEnrollment.Fixture(fixture);
#else
        return new DeviceEnrollment();
#endif
    }
    private LicenseCardStore CardStore()
    {
#if CHEZHI_LICENSE_UI_TEST
        return LicenseCardStore.Fixture(fixture);
#else
        return new LicenseCardStore();
#endif
    }
    private bool HasPriorLicense()
    {
#if CHEZHI_LICENSE_UI_TEST
        return CardStore().MayHaveHistory()||OfflineLicenseStore.MayHaveHistory(fixture);
#else
        return CardStore().MayHaveHistory()||OfflineLicenseStore.MayHaveHistory(Guid.Empty);
#endif
    }
    // The pinned SDK owns the enrollment record and serializes creation.
    // Only check whether its HKCU key exists; never parse or mutate it here.
    // Keep the fixture check on the SDK-supplied path.
    private bool IsFirstUse()
    {
#if CHEZHI_LICENSE_UI_TEST
        string path=Enrollment().FixturePath;
#else
        const string path=@"Software\CheZhiTech\LicenseIdentity\v1";
#endif
        using(var record=Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path))
            return record==null&&!HasPriorLicense();
    }
    private WindowsDeviceKey OpenForActivation(bool firstUseConfirmed)
    {
        var enrollment=Enrollment();
        if(!firstUseConfirmed)return enrollment.OpenExisting();
        // Consent is valid only while this remains a fresh profile. If two
        // windows race, EnrollFirst rejects the second under its own lease.
        // Retrying re-detects the profile; this attempt never replaces an identity.
        if(!IsFirstUse())throw new EnrollmentRecoveryRequired();
#if CHEZHI_LICENSE_UI_TEST
        DeviceKeyPolicy policy=ChooseFirstUsePolicy(FixtureTpmAvailable);
#else
        DeviceKeyPolicy policy=ChooseFirstUsePolicy(ProbeTpm);
#endif
        return enrollment.EnrollFirst(policy);
    }

    internal static DeviceKeyPolicy ChooseFirstUsePolicy(Func<bool> probe)
    {
        return probe()?DeviceKeyPolicy.TpmRequired:DeviceKeyPolicy.Software;
    }

    // Only Windows statuses for an unavailable/unsupported provider, TPM,
    // or algorithm qualify. Access, key integrity and unknown failures do not.
    internal static bool IsTpmUnavailable(int hresult)
    {
        switch(unchecked((uint)hresult))
        {
            case 0x80090008: // NTE_BAD_ALGID
            case 0x80090013: // NTE_BAD_PROVIDER
            case 0x80090029: // NTE_NOT_SUPPORTED
            case 0x80090030: // NTE_DEVICE_NOT_READY
            case 0x80280006: // TPM_E_DEACTIVATED
            case 0x80280007: // TPM_E_DISABLED
            case 0x8028400F: // TBS_E_TPM_NOT_FOUND
            case 0x80284010: // TBS_E_SERVICE_DISABLED
            case 0x8029021A: // TBSIMP_E_TPM_INCOMPATIBLE
            case 0x80290401: // TPM_E_PCP_DEVICE_NOT_READY
            case 0x80290404: // TPM_E_PCP_FLAG_NOT_SUPPORTED
            case 0x80290405: // TPM_E_PCP_NOT_SUPPORTED
            case 0x8029041D: // TPM_E_VERSION_NOT_SUPPORTED
                return true;
            default:
                return false;
        }
    }

    private static bool ProbeTpm()
    {
        var provider=new CngProvider("Microsoft Platform Crypto Provider");
        // The real enrollment writes a durable pending record before creating
        // a key. Check actual named P-256 signing first, under a distinct
        // disposable name, so incompatible hardware leaves no pending identity.
        var options=new CngKeyCreationParameters{
            Provider=provider,KeyCreationOptions=CngKeyCreationOptions.None,
            ExportPolicy=CngExportPolicies.None,KeyUsage=CngKeyUsages.Signing};
        CngKey probe;
        try
        {
            probe=CngKey.Create(CngAlgorithm.ECDsaP256,
                "CheZhiTech.TpmAvailability."+Guid.NewGuid().ToString("N"),options);
        }
        catch(CryptographicException error)
        {
            if(IsTpmUnavailable(error.HResult))return false;
            throw;
        }
        using(probe)
        {
            try
            {
                if(probe.IsEphemeral||probe.IsMachineKey||
                    !String.Equals(probe.Provider.Provider,provider.Provider,StringComparison.Ordinal)||
                    probe.KeySize!=256||probe.ExportPolicy!=CngExportPolicies.None||probe.KeyUsage!=CngKeyUsages.Signing)
                    throw new CryptographicException("TPM probe key policy mismatch.");
                try
                {
                    using(var signer=new ECDsaCng(probe))
                        if(signer.SignHash(new byte[32]).Length!=64)
                            throw new CryptographicException("Unexpected TPM signature format.");
                }
                catch(CryptographicException error)
                {
                    if(IsTpmUnavailable(error.HResult))return false;
                    throw;
                }
                return true;
            }
            finally
            {
                // A cleanup failure supersedes the result. Never treat it
                // as incompatibility or continue with software enrollment.
                probe.Delete();
            }
        }
    }
    internal bool Busy {get{return busy;}}
    // Denied is an authoritative rejection, not a network failure or a
    // short-lived online proof reaching its refresh deadline.
    internal bool RequiresReactivation {get{return Access==DesktopAuthorizationAccess.Rejected;}}
    internal bool CanRetrySavedVerification
    {get{return !closed&&!busy&&activated&&coordinator!=null&&coordinator.Phase==AuthorizationPhase.SecurityError;}}
    internal bool DeferFailedAutomaticLease()
    {
        if(closed||busy||!automaticLeaseVerificationFailed)return false;
        automaticRetryAt=clock.ElapsedMilliseconds+600000;
        return true;
    }
    internal bool CanRecheckExistingCard
    {
        get
        {
            if(closed||!activated||coordinator==null)return false;
            switch(coordinator.Phase)
            {
                case AuthorizationPhase.NetworkUnavailable:
                case AuthorizationPhase.RetryLater:
                case AuthorizationPhase.NeedsVerification:
                case AuthorizationPhase.Expired:return true;
                default:return false;
            }
        }
    }
    internal void ArmSavedCardStartupRecovery()
    {
        if(!closed&&!busy&&activated&&coordinator!=null)
            renewal.ArmStartupRecovery(coordinator.Phase);
    }
    private bool OnlineAllowed {get{return !closed&&coordinator!=null&&coordinator.CanStartProtectedOperation;}}
    private DesktopAuthorizationAccess Access
    {
        get
        {
            if(closed)return DesktopAuthorizationAccess.Stopped;
            if(coordinator==null||networkInvalidationPending)return DesktopAuthorizationAccess.RecoveryOnly;
            var phase=coordinator.Phase;
            // Do not consult the local grant on denial, security failure,
            // or while an online decision is unresolved.
            bool offline=(phase==AuthorizationPhase.NetworkUnavailable||
                phase==AuthorizationPhase.RetryLater)&&OfflineAllowed();
            return DesktopAuthorizationPolicy.Project(phase,OnlineAllowed,offline);
        }
    }
    internal bool Allowed {get{return DesktopAuthorizationPolicy.AllowsProtectedOperation(Access);}}

    private bool OfflineAllowed()
    {
        OfflineCheck admission=offlineAdmission;
        if(closed||admission==null)return false;
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(now<admission.LastUtc)localMessage=OfflineStatusMessage(OfflineGrantState.ClockError);
        else if(now>=admission.Claims.ExpiresAt||clock.ElapsedMilliseconds>=admission.Deadline)
            localMessage=OfflineStatusMessage(OfflineGrantState.Expired);
        try
        {
            if(now>=admission.LastUtc&&now<admission.Claims.ExpiresAt&&
                clock.ElapsedMilliseconds<admission.Deadline&&
                admission.Store.IsCurrentForAdmission(admission.Checkpoint,now))
            {
                admission.LastUtc=now;
                return true;
            }
        }
        catch(OfflineStoreBusyException)
        {
            // Fail closed for this operation without throwing away a
            // candidate just because another process briefly holds the lock.
            return false;
        }
        catch(Exception) { }
        offlineAdmission=null;
        return false;
    }
    internal void Invalidate(bool recheckWhenIdle=false,bool networkChange=false)
    {
        System.Threading.Interlocked.Increment(ref generation);
        offlineAdmission=null;verifiedOnlineDisplay=null;verifiedGrantDisplayUntil=0;
        // Status messages from a previous verified context are no longer current.
        localMessage=null;
        renewal.Invalidate(clock.ElapsedMilliseconds,recheckWhenIdle);
        // Block admission now, but let the SDK classify a dispatched result
        // before resetting it so a transport failure can settle its own fence.
        if(!networkChange)onlineDispatched=false;
        networkInvalidationPending=onlineDispatched;
        if(networkInvalidationPending)return;
        if(coordinator!=null){coordinator.NetworkChanged(false);coordinator.NetworkChanged(true);}
    }
    private static NativeLicenseClient CreateClient()
    {
        return new NativeLicenseClient(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"chezhi_license_sdk.dll"),
            CandidateTrust.DllHash,CandidateTrust.Origin,CandidateTrust.Scope,CandidateTrust.SigningKey,CandidateTrust.CA);
    }

    // The elevated process has no access to the UI authorization state. It
    // independently checks a signed lease for this Windows user's saved card.
    internal bool HasSavedServiceAuthorization(byte[] expectedDigest=null)
    {
        byte[] card=null,digest=null;
        try
        {
            using(var key=Enrollment().OpenExisting())
            {
                byte[] fingerprint=key.Fingerprint;
                card=CardStore().Load(fingerprint,CandidateTrust.Scope);
                if(card==null||!LicenseCardInput.TryDigest(Encoding.ASCII.GetString(card),out digest)||
                    (expectedDigest!=null&&!System.Linq.Enumerable.SequenceEqual(expectedDigest,digest)))return false;
#if CHEZHI_LICENSE_UI_TEST
                var store=OfflineLicenseStore.Fixture(fixture,fingerprint,CandidateTrust.Scope);
#else
                var store=new OfflineLicenseStore(fingerprint,CandidateTrust.Scope);
#endif
                return store.VerifyStoredForRevalidation(CreateClient(),key,digest)!=null;
            }
        }
        catch(Exception){return false;}
        finally
        {
            if(card!=null)Array.Clear(card,0,card.Length);
            if(digest!=null)Array.Clear(digest,0,digest.Length);
        }
    }

    internal async Task<bool> VerifyServiceAuthorizationAsync()
    {
        if(closed||!Allowed||revalidationDigest==null)return false;
        byte[] digest=(byte[])revalidationDigest.Clone();
        int epoch=generation;
        try
        {
            bool verified=await Task.Run(()=>HasSavedServiceAuthorization(digest));
            return verified&&!closed&&epoch==generation&&Allowed;
        }
        finally{Array.Clear(digest,0,digest.Length);}
    }
    internal static void CheckStartupSdk()
    {
        // Verify the candidate SDK and ABI before granting the update receipt.
        // CreateClient does not open device keys, change saved cards, or call the server.
        CreateClient();
    }
    private void Reset()
    {
        if(coordinator!=null){coordinator.Dispose();coordinator=null;}
        activated=false;automaticLeaseVerificationFailed=false;offlineAdmission=null;verifiedOnlineDisplay=null;verifiedGrantDisplayUntil=0;automaticRetryAt=0;renewal.Reset();ClearPendingSave();ClearRevalidationContext();
    }
    private void ClearPendingSave()
    {
        if(pendingCard!=null){Array.Clear(pendingCard,0,pendingCard.Length);pendingCard=null;}
        pendingFingerprint=null;
    }
    private async Task SaveAfterSuccessAsync(int epoch)
    {
        if(closed||epoch!=generation||!Allowed||pendingCard==null)return;
        // The worker owns independent bytes: Dispose/Reset can clear the
        // pending buffer without racing a DPAPI operation already begun.
        byte[] copy=(byte[])pendingCard.Clone(),fp=(byte[])pendingFingerprint.Clone();
        try
        {
            await Task.Run(delegate{CardStore().Save(copy,fp,CandidateTrust.Scope);});
            if(!closed&&epoch==generation)ClearPendingSave();
        }
        catch(Exception)
        {
            if(!closed&&epoch==generation)localMessage="授权已验证，但卡密保存失败，将在下次成功验证后重试。";
        }
        finally{Array.Clear(copy,0,copy.Length);}
    }
    private void ClearRevalidationContext()
    {
        if(revalidationDigest!=null)Array.Clear(revalidationDigest,0,revalidationDigest.Length);
        revalidationDigest=null;revalidationFingerprint=null;
    }
    private void SetRevalidationContext(byte[] card,byte[] fingerprint)
    {
        ClearRevalidationContext();
        // The digest is only an in-memory correlation hint. It never grants access.
        byte[] digest=null;
        try
        {
            if(LicenseCardInput.TryDigest(Encoding.ASCII.GetString(card),out digest))
            {
                revalidationFingerprint=(byte[])fingerprint.Clone();
                revalidationDigest=digest;digest=null;
            }
        }
        catch(Exception){ClearRevalidationContext();}
        finally{if(digest!=null)Array.Clear(digest,0,digest.Length);}
    }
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
                    var store=new OfflineLicenseStore(actual,CandidateTrust.Scope);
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
    // The evidence timer calls this for active sessions or scheduled rechecks.
    // No dialog, enrollment or
    // activation attempt. The state machine, not the timer, grants admission.
    internal async Task<bool> RenewIfDueAsync(bool activeSession=true)
    {
        if(closed||busy||!activated||coordinator==null||!renewal.Due(clock.ElapsedMilliseconds,activeSession))return false;
        busy=true;localMessage=null;
        int epoch=generation;
        try{await CheckOnlineAsync(LicenseOperation.Renew,epoch);return true;}
        catch(Exception)
        {
            if(!closed&&epoch==generation)renewal.Reset();
            return true;
        }
        finally{busy=false;}
    }
    private sealed class Loaded : IDisposable
    {
        internal WindowsDeviceKey Key;
        internal byte[] Card;
        public void Dispose()
        {if(Key!=null)Key.Dispose();if(Card!=null)Array.Clear(Card,0,Card.Length);}
    }
    private async Task<bool> LoadSavedAsync(int epoch)
    {
        Loaded saved=await Task.Run(delegate{
            var result=new Loaded();
            try
            {
                if(IsFirstUse())return result;
                result.Key=Enrollment().OpenExisting();
                result.Card=CardStore().Load(result.Key.Fingerprint,CandidateTrust.Scope);
                return result;
            }
            catch{result.Dispose();throw;}
        });
        using(saved)
        {
            if(closed||epoch!=generation||saved.Card==null)return false;
            byte[] fingerprint=saved.Key.Fingerprint;
            coordinator=new LicenseCoordinator(CreateClient(),saved.Key,saved.Card,SignedDecisionEnabled);
            saved.Key=null;activated=true;
            SetRevalidationContext(saved.Card,fingerprint);
            return true;
        }
    }

    // Explicit card replacement never inherits the previous grant. Existing
    // saved card is left intact until a newly supplied card verifies and
    // the user explicitly requests saving it.
    internal async Task<bool> VerifyAsync(IWin32Window owner,bool interactive,bool replace=false,bool allowAutomaticLease=true)
    {
        if(closed||busy)return false;
        string promptReason=replace?Message:null;
        busy=true;localMessage=null;
        int epoch=generation;
        try
        {
            if(replace&&!interactive)return false;
            if(!replace&&offlineAdmission!=null&&!renewal.Due(clock.ElapsedMilliseconds)&&Access==DesktopAuthorizationAccess.Offline)
                return true;
            if(coordinator==null&&!replace)
            {
                try{await LoadSavedAsync(epoch);}
                catch(EnrollmentRecoveryRequired){localMessage="设备身份需要恢复，无法读取该设备保存的卡密。";}
                catch(Exception){localMessage="已保存卡密或设备记录不可用，原记录未改动。请核对设备身份或手动输入卡密。";}
                if(closed||epoch!=generation)return false;
            }
            if(coordinator==null||replace)
            {
                if(!interactive)return false;
                bool offlineImported=false;
                while(!closed&&epoch==generation)
                {
                bool firstUse=await Task.Run(delegate{return IsFirstUse();});
                if(closed||epoch!=generation)return false;
                using(var dialog=new ActivationDialog(false,offlineImported,promptReason,firstUse))
                {
#if CHEZHI_LICENSE_UI_TEST
                    dialog.Shown+=delegate{
                        FixtureDialogCount++;
                        FixtureDefaultRemember=dialog.Remember;
                        FixtureLastVerifyButtonText=((Button)dialog.AcceptButton).Text;
                        dialog.FixtureConfirmEnrollment=delegate{FixtureConfirmationCount++;return FixtureConfirmFirst;};
                        dialog.BeginInvoke((Action)delegate{
                            if(FixtureOfflineAction>=0)dialog.FixtureChooseOffline();
                            else dialog.FixtureFill(FixtureCard,FixtureRemember,FixtureCancel);
                        });
                    };
#endif
                    DialogResult selected=dialog.ShowDialog(owner);
                    if(closed||epoch!=generation)return false;
                    if(selected==DialogResult.Retry)
                    {
                        dialog.ClearCard();
                        int action;
                        using(var offline=new OfflineActivationDialog())
                        {
#if CHEZHI_LICENSE_UI_TEST
                            int choice=FixtureOfflineAction;
                            FixtureOfflineAction=-1;
                            offline.Shown+=delegate{
                                FixtureOfflineDialogCount++;
                                offline.BeginInvoke((Action)delegate{offline.FixtureChoose(choice);});
                            };
#endif
                            offline.ShowDialog(owner);
                            action=offline.SelectedAction;
                        }
                        if(action<0||closed||epoch!=generation)return false;
                        // Retain the outer busy/generation fence throughout the flow.
                        if(!await ManageOfflineCoreAsync(owner,action,epoch)||closed||epoch!=generation)return false;
                        if(action==0)
                        {
                            localMessage="离线申请已导出。收到授权文件后，请再次打开激活窗口选择离线激活并导入。";
                            return false;
                        }
                        offlineImported=true;
                        continue;
                    }
                    if(selected!=DialogResult.OK)return false;
                    byte[] card;
                    if(!LicenseCardInput.TryNormalize(dialog.Card,out card))return false;
                    // Cancel or malformed input does not destroy the
                    // prior context. Only confirmed valid replacement does.
                    if(replace)Reset();
                    try
                    {
                        var sdk=CreateClient();
                        localMessage=null;
                        bool remember=dialog.Remember;
                        WindowsDeviceKey key;
                        try{key=await Task.Run(delegate{return OpenForActivation(firstUse);});}
                        catch(Exception error)
                        {
                            if(!closed&&epoch==generation)
                                localMessage=OfflineFailureMessage(0,OfflineOperationStage.Device,firstUse,error);
                            return false;
                        }
                        if(closed||epoch!=generation){key.Dispose();return false;}
                        byte[] fingerprint=key.Fingerprint;
                        try{coordinator=new LicenseCoordinator(sdk,key,card,SignedDecisionEnabled);}
                        catch{key.Dispose();throw;}
                        SetRevalidationContext(card,fingerprint);
                        if(remember){pendingCard=(byte[])card.Clone();pendingFingerprint=fingerprint;}
                        return await CheckOnlineAsync(LicenseOperation.Activate,epoch);
                    }
                    finally{Array.Clear(card,0,card.Length);dialog.ClearCard();}
                }
                }
                return false;
            }
            return await CheckOnlineAsync(activated?LicenseOperation.Validate:LicenseOperation.Activate,epoch,allowAutomaticLease);
        }
        catch(Exception)
        {
            if(!closed&&epoch==generation&&localMessage==null)
                localMessage="无法读取设备授权状态。请使用原 Windows 账号重试，或联系售后。（L03）";
            return false;
        }
        finally{busy=false;}
    }
    // Import records a signed grant. Admission separately correlates it with
    // the user's card through the normal verification entrypoint.
    internal async Task<bool> ManageOfflineAsync(IWin32Window owner,int action)
    {
        if(closed||busy)return false;
        busy=true;int epoch=generation;
        try{return await ManageOfflineCoreAsync(owner,action,epoch);}
        finally{busy=false;}
    }
    private async Task<bool> ManageOfflineCoreAsync(IWin32Window owner,int action,int epoch)
    {
        if(closed||!busy||epoch!=generation)return false;
        byte[] digest=null;
        OfflineOperationStage stage=OfflineOperationStage.Selection;
        bool enrolling=false;
        bool alreadyImported=false;
        try
        {
            string path=null;
            if(action==0)
            {
#if CHEZHI_LICENSE_UI_TEST
                if(FixtureOfflinePath!=null)path=FixtureOfflinePath;
                else
#endif
                {
                using(var picker=new SaveFileDialog{Filter="离线授权申请 (*.czrequest)|*.czrequest",
                    DefaultExt="czrequest",AddExtension=true,OverwritePrompt=false,
                    FileName="chezhi-"+Guid.NewGuid().ToString("N")+".czrequest"})
                {
                    if(picker.ShowDialog(owner)!=DialogResult.OK||closed||epoch!=generation)return false;
                    path=picker.FileName;
                }
                if(File.Exists(path))
                {
                    MessageBox.Show(owner,"申请文件已存在，请使用新的文件名。原文件未覆盖。","导出离线授权申请",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                    return false;
                }
                if(MessageBox.Show(owner,"新申请会替换之前尚未完成的申请，旧申请对应的授权文件可能无法再导入。若正在等待客服回复，请取消并继续等待。要导出新申请吗？",
                    "导出离线授权申请",MessageBoxButtons.YesNo,MessageBoxIcon.Information,MessageBoxDefaultButton.Button2)!=DialogResult.Yes||
                    closed||epoch!=generation)return false;
                }
                stage=OfflineOperationStage.Device;
                enrolling=await Task.Run(delegate{return IsFirstUse();});
                if(closed||epoch!=generation)return false;
                if(enrolling)
                {
#if CHEZHI_LICENSE_UI_TEST
                    if(FixtureOfflinePath!=null)
                    {
                        FixtureConfirmationCount++;
                        if(!FixtureConfirmFirst)return false;
                    }
                    else
#endif
                    {
                        if(MessageBox.Show(owner,"导出前会为当前 Windows 账号登记本机设备。是否继续？",
                            "登记本机并导出申请",MessageBoxButtons.OKCancel,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)
                            !=DialogResult.OK||closed||epoch!=generation)return false;
                    }
                }
            }
            else if(action==1)
            {
#if CHEZHI_LICENSE_UI_TEST
                if(FixtureOfflinePath!=null)path=FixtureOfflinePath;
                else
#endif
                using(var picker=new OpenFileDialog{Filter="离线授权文件 (*.czlicense)|*.czlicense",CheckFileExists=true})
                {
                    if(picker.ShowDialog(owner)!=DialogResult.OK||closed||epoch!=generation)return false;
                    path=picker.FileName;
                }
            }
            else if(action==3)
            {
                using(var dialog=new ActivationDialog(true))
                {
                    try
                    {
                        if(dialog.ShowDialog(owner)!=DialogResult.OK||closed||epoch!=generation)return false;
                        if(!LicenseCardInput.TryDigest(dialog.Card,out digest))return false;
                    }
                    finally{dialog.ClearCard();}
                }
            }
            else if(action!=2)return false;
            // The saved state belongs only to the current Windows user/device/trust scope.
            LicenseMetadata claims=await Task.Run(delegate{
                stage=OfflineOperationStage.Sdk;
                var sdk=CreateClient();
                stage=OfflineOperationStage.Device;
                using(var key=action==0?OpenForActivation(enrolling):Enrollment().OpenExisting())
                {
                    stage=OfflineOperationStage.Store;
#if CHEZHI_LICENSE_UI_TEST
                    var store=OfflineLicenseStore.Fixture(fixture,key.Fingerprint,CandidateTrust.Scope);
#else
                    var store=new OfflineLicenseStore(key.Fingerprint,CandidateTrust.Scope);
#endif
                    stage=OfflineOperationStage.Transfer;
                    if(action==0){store.Export(sdk,key,path);return null;}
                    if(action==3)return store.VerifyStoredForRevalidation(sdk,key,digest);
                    return action==1?store.ImportOrVerifySaved(sdk,key,path,out alreadyImported):store.VerifyStored(sdk,key);
                }
            });
            if(closed||epoch!=generation)return false;
            if(action==1&&claims!=null&&!alreadyImported)offlineAdmission=null;
            string message=action==0?"申请已导出。把文件交给授权管理员；它不含你的卡密。新申请会替换旧的待处理申请。":
                claims==null?"还没有已保存的离线授权。":
                (alreadyImported?"这份授权文件已保存，现有授权已重新验签。\r\n\r\n":"")+OfflineVerificationMessage(claims,action==3);
#if CHEZHI_LICENSE_UI_TEST
            if(FixtureOfflinePath==null)
#endif
            MessageBox.Show(owner,message,"离线授权",MessageBoxButtons.OK,MessageBoxIcon.Information);
            return action==0||claims!=null;
        }
        catch(Exception error)
        {
            if(!closed&&epoch==generation)
            {
                string message=OfflineFailureMessage(action,stage,enrolling,error);
#if CHEZHI_LICENSE_UI_TEST
                if(FixtureOfflinePath==null)
#endif
                MessageBox.Show(owner,message,"离线授权",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            }
            return false;
        }
        finally{if(digest!=null)Array.Clear(digest,0,digest.Length);}
    }
    internal enum OfflineOperationStage { Selection,Sdk,Device,Store,Transfer }
    // Fixed, non-sensitive support codes. Never show exception text, paths,
    // key identifiers or trust material from an unexpected exception.
    internal static string OfflineFailureMessage(int action,OfflineOperationStage stage,bool enrolling,Exception error)
    {
        if(stage==OfflineOperationStage.Sdk)
            return "授权组件加载或完整性校验失败。请核对安装包与 SDK 是否配套，不要单独替换 DLL。（L01）";
        if(stage==OfflineOperationStage.Device)
            return enrolling?"无法登记本机设备。请使用同一 Windows 账号重试；不要删除设备身份。（L02）":
                "无法打开当前 Windows 用户的设备身份。请确认使用原 Windows 账号并联系客服，不要重新登记或删除密钥。（L03）";
        if(error is OfflineClockException)
            return "Windows 时间早于上次授权记录。请核对系统日期、时间及同步状态后重试。（L04）";
        if(error is System.Security.SecurityException||error is System.Security.Cryptography.CryptographicException||stage==OfflineOperationStage.Store)
            return "本地授权记录或其安全校验未通过。请保留原记录并联系客服。（L05）";
        if(action==0&&error is IOException&&(((error.HResult&0xffff)==80)||((error.HResult&0xffff)==183)))
            return "申请文件已存在，请改用新的文件名。原文件不会被覆盖。（L06）";
        if(action==1&&error is InvalidOperationException&&error.Message=="No pending offline request.")
            return "没有待处理的设备申请。若已导入，请检查已保存的离线授权；否则重新导出申请并仅导入对应的新授权文件。（L07）";
        if(action==1&&error is InvalidDataException&&
            (error.Message=="Wrong offline grant length."||error.Message=="Unexpected trailing data."))
            return "授权文件格式或长度不正确，请确认是管理员签发的原始 .czlicense 文件。（L08）";
        if(error is InvalidDataException&&error.Message=="Offline authorization has an unresolved online verification.")
            return "上次在线复核尚未确认，已暂停使用这份离线授权。请保持联网并重新核验当前卡密。（L09）";
        if(error is InvalidDataException&&error.Message=="Offline authorization was denied online.")
            return "这份离线授权有服务端拒绝记录。请联网核验当前卡密或联系客服，保留原授权记录。（L09）";
        if(error is InvalidDataException&&
            (error.Message=="Grant must advance beyond signed denial floor."||
             error.Message=="Restricted offline revision requires newer signed grant."||
             error.Message=="Offline grant does not match the last verified checkpoint for this card."))
            return "本地授权存在历史限制或待确认记录。请联网复核或联系客服，不要清除授权记录。（L09）";
        if(error is InvalidDataException&&error.Message=="Stored offline grant was not verified.")
            return "已保存的离线授权未通过当前验证。请核对设备和 Windows 时间，或联网复核后重试。请保留原记录。（L10）";
        if(action==1&&error is InvalidDataException&&error.Message=="Offline grant was not verified.")
            return "授权文件未通过验证。请核对是否对应最新设备申请、当前设备、授权期限及签发服务。（L10）";
        if(error is IOException&&error.Message=="Offline authorization store busy.")
            return "另一个授权操作正在使用本地记录。请稍候重试，原记录未被替换。（L11）";
        if(error is IOException||error is UnauthorizedAccessException)
            return "无法读取或写入文件或本地授权记录。请检查文件权限、占用状态及可用空间后重试。（L11）";
        return "离线授权操作未完成。请保留原记录并联系客服，提供此错误编号。（L12）";
    }
    internal async Task<bool> ForgetAsync()
    {
        if(closed||busy)return false;
        busy=true;Reset();
        try{await Task.Run(delegate{CardStore().Forget();});localMessage="已清除本地卡密，设备身份未删除。";return !closed;}
        catch(Exception){localMessage="清除本地卡密失败，请稍后重试。";return false;}
        finally{busy=false;}
    }
    // These formatters only present verified metadata. They never grant admission,
    // infer a paid expiry from a short-lived proof, or claim an import is activation.
    private static string LocalExpiry(long seconds)
    {
        try{return DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("yyyy-MM-dd HH:mm",System.Globalization.CultureInfo.InvariantCulture);}
        catch(ArgumentOutOfRangeException){return "无法显示，请联网核对";}
    }
    internal static string PaidExpiryMessage(LicenseMetadata claims)
    {
        if(claims==null)return "";
        return claims.LicenseExpiresAt==0?"卡密实际有效期：永久有效。":
            "卡密实际到期时间："+LocalExpiry(claims.LicenseExpiresAt)+"。";
    }
    internal static string OfflineVerificationMessage(LicenseMetadata claims,bool correlated)
    {
        return (correlated?"卡密与本地离线授权身份一致。":"离线授权文件已通过此设备的验签。")+
            "\r\n\r\n"+PaidExpiryMessage(claims)+
            "\r\n本次离线授权有效至："+LocalExpiry(claims.ExpiresAt)+"。"+
            "\r\n\r\n离线授权最长七天，不缩短卡密实际有效期。联网后自动复核，服务支持时自动续签。"+
            "\r\n发起连接时需使用对应卡密，校园网仍按原流程认证。";
    }
    internal string Message
    {
        get
        {
            if(closed)return "授权已关闭。";
            if(busy)return "授权操作正在进行，请稍后。";
            if(Access==DesktopAuthorizationAccess.Offline)
                return PaidExpiryMessage(offlineAdmission.Claims)+(coordinator.Phase==AuthorizationPhase.RetryLater?
                    "离线授权有效；在线授权服务繁忙。":"离线授权有效；等待在线授权复核。");
            if(coordinator==null)return localMessage??"未完成授权，请核对卡密、设备身份及可信配置。";
            // A prior card-save warning must never hide expiry or denial.
            switch(coordinator.Phase)
            {
                case AuthorizationPhase.Authorized:return (localMessage??"当前授权验证通过。")+PaidExpiryMessage(verifiedOnlineDisplay);
                case AuthorizationPhase.NetworkUnavailable:return "授权服务暂时不可达。"+(localMessage??"当前没有可用的离线授权。");
                case AuthorizationPhase.RetryLater:return "授权服务繁忙，请稍后重试。"+(localMessage??"");
                case AuthorizationPhase.Denied:
                    string reason;
                    switch(coordinator.DenialReason)
                    {
                        case AuthorizationDenialReason.CardExpired:reason="卡密已过期，请购买新卡密并重新激活。";break;
                        case AuthorizationDenialReason.CardRevoked:reason="卡密已被吊销，请联系授权客服。";break;
                        case AuthorizationDenialReason.DeviceMismatch:reason="卡密与当前设备不匹配，请联系授权客服。";break;
                        case AuthorizationDenialReason.DeviceRecoveryRequired:reason="设备授权需要重新激活或恢复，请核对设备身份。";break;
                        default:reason="服务端已拒绝卡密授权，具体原因未确认，请核对卡密或联系客服。";break;
                    }
                    return reason+(String.IsNullOrEmpty(localMessage)?"":" "+localMessage);
                case AuthorizationPhase.SecurityError:return localMessage??"授权响应未通过安全校验。";
                case AuthorizationPhase.Expired:return "本次在线授权需刷新，请重新联网验证；不代表卡密已到期。";
                default:return localMessage??"尚未取得有效在线授权，请重试。";
            }
        }
    }
    private static string GrantTime(long expires)
    {
        long left=expires-DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(left<=0)return "上次离线授权已到期，请联网核验。";
        return "离线授权至 "+LocalExpiry(expires)+"（剩余约 "+(left/3600)+" 小时 "+(left%3600/60)+" 分钟）";
    }
    internal string DisplaySummary
    {
        get
        {
            if (busy) return "授权核验中…";
            if (Access==DesktopAuthorizationAccess.Offline)
                return PaidExpiryMessage(offlineAdmission.Claims)+"\r\n"+GrantTime(offlineAdmission.Claims.ExpiresAt);
            if (!OnlineAllowed) return Message;
            return "在线核验已通过。"+PaidExpiryMessage(verifiedOnlineDisplay)+
                "\r\n"+(verifiedGrantDisplayUntil>0?GrantTime(verifiedGrantDisplayUntil):"当前没有已确认的离线有效期，请核对离线授权。");
        }
    }
    internal string DiagnosticSummary
    {
        get
        {
            // Explicit allowlist: no receipt, path, identifier, card digest,
            // dynamic error text or configuration enters the export.
            var phase=coordinator==null?"NoCardContext":coordinator.Phase.ToString();
            string code="无";
            var details=localMessage??"";
            foreach(string candidate in new[]{"L04","L13","L14"})
                if(details.Contains("（"+candidate+"）")){code=candidate;break;}
            return "软件授权: "+phase+"；核验中="+busy+"；当前提示码="+code;
        }
    }

    private static string OfflineStatusMessage(OfflineGrantState state)
    {
        switch(state)
        {
            case OfflineGrantState.AwaitingGrant:return "正在等待离线授权文件。";
            case OfflineGrantState.Expired:return "本次离线授权已到期，请联网复核并续签；不代表卡密已到期。";
            case OfflineGrantState.ClockError:return "Windows 时间异常，无法验证离线授权。";
            case OfflineGrantState.DifferentCard:return "输入的卡密与离线授权不匹配。";
            case OfflineGrantState.Denied:return "此离线授权曾被服务端拒绝。";
            case OfflineGrantState.TrustError:return "离线授权签名、设备绑定或可信配置未通过校验。";
            default:return null;
        }
    }
    public void Dispose(){closed=true;generation++;Reset();}
    private static void StyleAction(Button button)
    {
        button.FlatStyle=FlatStyle.Flat;
        button.FlatAppearance.BorderSize=0;
        button.BackColor=Color.FromArgb(55,126,245);
        button.ForeColor=Color.White;
        button.Cursor=Cursors.Hand;
    }

    private sealed class OfflineActivationDialog : Form
    {
        private readonly Button export=new Button(),import=new Button(),cancel=new Button();
        internal int SelectedAction {get;private set;}
        internal OfflineActivationDialog()
        {
            SelectedAction=-1;Text="澈知科技 · 离线激活";StartPosition=FormStartPosition.CenterParent;
            AutoScaleMode=AutoScaleMode.Dpi;Font=new Font("Microsoft YaHei UI",10F);
            BackColor=Color.FromArgb(247,248,255);ForeColor=Color.FromArgb(23,30,54);
            ClientSize=new Size(480,300);MinimumSize=new Size(430,280);
            MaximizeBox=false;MinimizeBox=false;
            var panel=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(18),ColumnCount=1,RowCount=4};
            panel.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            for(int i=1;i<4;i++)panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.Controls.Add(new Label{Text="电脑无需预先联网。先导出设备申请，通过可联网的设备交给客服；收到授权文件后在原电脑导入。导入后输入购买的卡密，授权服务恢复可达时会复核。校园网仍按原流程认证。",Dock=DockStyle.Fill},0,0);
            export.Text="第一步 · 导出设备申请";export.Dock=DockStyle.Top;export.AutoSize=true;
            import.Text="第二步 · 导入授权文件";import.Dock=DockStyle.Top;import.AutoSize=true;
            cancel.Text="取消";cancel.Dock=DockStyle.Top;cancel.AutoSize=true;cancel.DialogResult=DialogResult.Cancel;
            export.Click+=delegate{SelectedAction=0;DialogResult=DialogResult.OK;Close();};
            import.Click+=delegate{SelectedAction=1;DialogResult=DialogResult.OK;Close();};
            panel.Controls.Add(export,0,1);panel.Controls.Add(import,0,2);panel.Controls.Add(cancel,0,3);
            StyleAction(export); StyleAction(import);
            Controls.Add(panel);CancelButton=cancel;
        }
#if CHEZHI_LICENSE_UI_TEST
        internal void FixtureChoose(int action)
        {
            if(action==0)export.PerformClick();
            else if(action==1)import.PerformClick();
            else cancel.PerformClick();
        }
#endif
    }
    private sealed class ActivationDialog : Form
    {
        private readonly TextBox card=new TextBox();
        private readonly CheckBox remember=new CheckBox();
        private readonly Button offline=new Button();
        internal bool Remember {get{return remember.Checked;}}
        internal string Card {get{return card.Text.Trim();}}
        internal void ClearCard(){card.Clear();}
#if CHEZHI_LICENSE_UI_TEST
        // Test-only response to the confirmation prompt. The production
        // binary never contains this delegate or the scripted UI input.
        internal Func<bool> FixtureConfirmEnrollment;
        internal void FixtureChooseOffline(){offline.PerformClick();}
        internal void FixtureFill(string value,bool save,bool cancel)
        {
            card.Text=value;remember.Checked=save;
            if(cancel){CancelButton.PerformClick();return;}
            AcceptButton.PerformClick();
            // Declining a confirmation should leave the dialog open.
            // Close it via the actual cancel button to finish the test.
            if(DialogResult!=DialogResult.OK&&!IsDisposed)CancelButton.PerformClick();
        }
#endif
        internal ActivationDialog(bool identityOnly=false,bool offlineImported=false,string reason=null,bool firstUse=false)
        {
            Text="澈知科技 · 软件授权";
            StartPosition=FormStartPosition.CenterParent;
            AutoScaleMode=AutoScaleMode.Dpi;Font=new Font("Microsoft YaHei UI",10F);
            BackColor=Color.FromArgb(247,248,255);ForeColor=Color.FromArgb(23,30,54);
            ClientSize=new Size(490,415);MinimumSize=new Size(450,395);
            MaximizeBox=false;MinimizeBox=false;
            var panel=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(16),ColumnCount=1,RowCount=7};
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent,100));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.Controls.Add(new Label{Text="请输入授权卡密",AutoSize=true},0,0);
            card.UseSystemPasswordChar=true;card.MaxLength=100;card.Dock=DockStyle.Top;
            panel.Controls.Add(card,0,1);
            if(firstUse&&!identityOnly)
                panel.Controls.Add(new Label{Text="将为当前 Windows 账号登记设备",AutoSize=true},0,2);
            remember.Text="授权验证成功后加密保存卡密";remember.AutoSize=true;remember.Checked=!identityOnly;
            panel.Controls.Add(remember,0,3);
            if(identityOnly)remember.Visible=false;
            panel.Controls.Add(new Label{Text=identityOnly?"仅在本机核对卡密与离线授权是否一致。不保存卡密，不进行联网验证或授予连接权限。":
                offlineImported?"授权文件已导入。请填写购买的卡密继续验证。联网不可用时按已签发授权规则处理。":
                (String.IsNullOrEmpty(reason)?"":reason+"\n\n")+"请输入卡密并点击「验证」。已有有效离线授权时，无需预先联网；尚未取得授权文件且无法联网时，请使用下方离线激活。程序会自动识别本机设备身份。",Dock=DockStyle.Fill,AutoSize=false},0,4);
            var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,FlowDirection=FlowDirection.RightToLeft};
            var ok=new Button{Text=identityOnly?"核对卡密":"验证",AutoSize=true};var cancel=new Button{Text="取消",DialogResult=DialogResult.Cancel,AutoSize=true};
            ok.Click+=delegate{
                byte[] normalized;
                if(!LicenseCardInput.TryNormalize(card.Text,out normalized))
                {
                    MessageBox.Show(this,"请输入完整的 25 位授权卡密。","软件授权",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                    return;
                }
                Array.Clear(normalized,0,normalized.Length);
                if(firstUse&&!identityOnly)
                {
#if CHEZHI_LICENSE_UI_TEST
                    if(FixtureConfirmEnrollment==null||!FixtureConfirmEnrollment())return;
#else
                    if(MessageBox.Show(this,"继续后将在当前 Windows 账号上创建本机设备身份。是否继续？","设备登记",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;
#endif
                }
                DialogResult=DialogResult.OK;Close();
            };
            actions.Controls.Add(ok);actions.Controls.Add(cancel);panel.Controls.Add(actions,0,5);
            offline.Text="离线激活（无需电脑预先联网）";offline.Dock=DockStyle.Top;offline.AutoSize=true;
            offline.Click+=delegate{DialogResult=DialogResult.Retry;Close();};
            if(!identityOnly)panel.Controls.Add(offline,0,6);
            StyleAction(ok);
            Controls.Add(panel);AcceptButton=ok;CancelButton=cancel;
        }
    }
}
#endif
