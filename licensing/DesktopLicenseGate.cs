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
internal sealed partial class DesktopLicenseGate : IDisposable, ISavedCardRecovery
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
    private DateTime? lastOnlineCheck;
    internal string RenewalSummary
    {
        get
        {
            string stamp=lastOnlineCheck.HasValue ? lastOnlineCheck.Value.ToString("MM-dd HH:mm:ss") : "本次运行尚未确认";
            string status=!AutomaticLeaseEnabled ? "当前配置未启用自动续签" :
                automaticLeaseVerificationFailed || clock.ElapsedMilliseconds<automaticRetryAt ? "自动续签暂缓，等待复核" :
                "已启用自动续签，以实际核验结果为准";
            return "最近在线核验  "+stamp+"\r\n"+status+"。离线期限与卡密有效期分别计算。";
        }
    }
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
    internal bool Busy {get{return busy;}}
    // Denied is an authoritative rejection, not a network failure or a
    // short-lived online proof reaching its refresh deadline.
    internal bool RequiresReactivation {get{return Access==DesktopAuthorizationAccess.Rejected;}}
    public bool CanRetrySavedVerification
    {get{return !closed&&!busy&&activated&&coordinator!=null&&coordinator.Phase==AuthorizationPhase.SecurityError;}}
    public bool DeferFailedAutomaticLease()
    {
        if(closed||busy||!automaticLeaseVerificationFailed)return false;
        automaticRetryAt=clock.ElapsedMilliseconds+600000;
        return true;
    }
    public bool CanRecheckExistingCard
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
    public void ArmSavedCardStartupRecovery()
    {
        if(!closed&&!busy&&activated&&coordinator!=null)
            renewal.ArmStartupRecovery(coordinator.Phase);
    }
    private bool OnlineAllowed {get{return !closed&&coordinator!=null&&coordinator.CanStartProtectedOperation;}}
    internal DesktopAuthorizationAccess Access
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
                var store=new OfflineLicenseStore(fingerprint,CandidateTrust.Scope,CandidateTrust.DeploymentScopedStorage);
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
        if(closed||busy||!Allowed||revalidationDigest==null)return false;
        byte[] digest=(byte[])revalidationDigest.Clone();
        int epoch=generation;
        busy=true;
        try
        {
            bool verified=await Task.Run(()=>HasSavedServiceAuthorization(digest));
            return verified&&!closed&&epoch==generation&&Allowed;
        }
        finally{busy=false;Array.Clear(digest,0,digest.Length);}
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
        lastOnlineCheck=null;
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
            if(!closed&&epoch==generation)
            {
                renewal.Reset();
                localMessage="自动复核已暂停，请手动核验软件授权。（L15）";
            }
            return true;
        }
        finally{busy=false;}
    }
    private sealed class Loaded : IDisposable
    {
        internal NativeLicenseClient Client;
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
                if(result.Card!=null)result.Client=CreateClient();
                return result;
            }
            catch{result.Dispose();throw;}
        });
        using(saved)
        {
            if(closed||epoch!=generation||saved.Card==null)return false;
            byte[] fingerprint=saved.Key.Fingerprint;
            coordinator=new LicenseCoordinator(saved.Client,saved.Key,saved.Card,SignedDecisionEnabled);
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
                        bool remember=dialog.Remember;
                        var sdk=await Task.Run((Func<NativeLicenseClient>)CreateClient);
                        if(closed||epoch!=generation)return false;
                        localMessage=null;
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
    internal string Message
    {
        get
        {
            if(closed)return "授权已关闭。";
            if(busy)return "授权操作正在进行，请稍后。";
            if(Access==DesktopAuthorizationAccess.Offline)
                return LicenseDisplay.PaidExpiryMessage(offlineAdmission.Claims)+(coordinator.Phase==AuthorizationPhase.RetryLater?
                    "离线授权有效；在线授权服务繁忙。":"离线授权有效；等待在线授权复核。");
            if(coordinator==null)return localMessage??"未完成授权，请核对卡密、设备身份及可信配置。";
            // A prior card-save warning must never hide expiry or denial.
            switch(coordinator.Phase)
            {
                case AuthorizationPhase.Authorized:return (localMessage??"当前授权验证通过。")+LicenseDisplay.PaidExpiryMessage(verifiedOnlineDisplay);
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
    internal string DisplaySummary
    {
        get
        {
            if (busy) return "授权核验中…";
            if (Access==DesktopAuthorizationAccess.Offline)
                return LicenseDisplay.PaidExpiryMessage(offlineAdmission.Claims)+"\r\n"+LicenseDisplay.GrantTime(offlineAdmission.Claims.ExpiresAt);
            if (!OnlineAllowed) return Message;
            return "在线核验已通过。"+LicenseDisplay.PaidExpiryMessage(verifiedOnlineDisplay)+
                "\r\n"+(verifiedGrantDisplayUntil>0?LicenseDisplay.GrantTime(verifiedGrantDisplayUntil):"当前没有已确认的离线有效期，请核对离线授权。");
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
            foreach(string candidate in new[]{"L04","L13","L14","L15"})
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
}
#endif
