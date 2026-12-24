#if CHEZHI_LICENSE_UI_TEST
using System;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Chezhi.Licensing;

// Test-only trust values from a disposable loopback fixture. No production
// config override, campus account, core, SCM or actual campus network.
internal static class CandidateTrust
{
    internal static string Origin;
    internal static byte[] DllHash,Scope,SigningKey,CA;
}
internal static class DesktopLicenseOnlineSmoke
{
    private const string FixtureCard="ABCDE-FGHJK-MNPQR-STVWX-YZ012";
    private static byte[] Hex(string s)
    {
        byte[] b=new byte[s.Length/2];
        for(int i=0;i<b.Length;i++)b[i]=Convert.ToByte(s.Substring(i*2,2),16);
        return b;
    }
    private static void Check(bool value,string label){if(!value)throw new Exception(label);}
    private static void CheckOfflineDiagnostics()
    {
        var stage=DesktopLicenseGate.OfflineOperationStage.Transfer;
        Check(DesktopLicenseGate.OfflineFailureMessage(1,stage,false,new InvalidOperationException("No pending offline request.")).Contains("L07"),"pending request diagnostic");
        Check(DesktopLicenseGate.OfflineFailureMessage(1,stage,false,new InvalidDataException("Offline grant was not verified.")).Contains("L10"),"grant verification diagnostic");
        Check(DesktopLicenseGate.OfflineFailureMessage(2,stage,false,new InvalidDataException("Stored offline grant was not verified.")).Contains("L10"),"stored grant verification diagnostic");
        Check(DesktopLicenseGate.OfflineFailureMessage(2,stage,false,new InvalidDataException("Offline authorization has an unresolved online verification.")).Contains("尚未确认"),"unconfirmed verification diagnostic");
        Check(DesktopLicenseGate.OfflineFailureMessage(2,stage,false,new InvalidDataException("Offline authorization was denied online.")).Contains("拒绝记录"),"denied grant diagnostic");
        Check(DesktopLicenseGate.OfflineFailureMessage(2,stage,false,new IOException("Offline authorization store busy.")).Contains("L11"),"offline store contention diagnostic");
        Check(DesktopLicenseGate.OfflineFailureMessage(0,stage,false,new IOException("secret path",unchecked((int)0x80070050))).Contains("L06"),"existing file diagnostic");
        Check(DesktopLicenseGate.OfflineFailureMessage(0,DesktopLicenseGate.OfflineOperationStage.Device,true,new Exception("secret")).Contains("L02"),"enrollment diagnostic");
        Check(DesktopLicenseGate.OfflineFailureMessage(1,DesktopLicenseGate.OfflineOperationStage.Sdk,false,new Exception("secret")).Contains("L01"),"SDK diagnostic");
        Check(!DesktopLicenseGate.OfflineFailureMessage(1,stage,false,new Exception("secret")).Contains("secret"),"exception leaked into UI");
        Console.WriteLine("PASS offline support codes without raw exception text");
    }
    private static void CheckExpiryPresentation()
    {
        long now=1796385600;
        var monthly=new LicenseMetadata(2,now,now+604800,now+2592000);
        string message=DesktopLicenseGate.OfflineVerificationMessage(monthly,false);
        string lease=DateTimeOffset.FromUnixTimeSeconds(monthly.ExpiresAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm",System.Globalization.CultureInfo.InvariantCulture);
        string paid=DateTimeOffset.FromUnixTimeSeconds(monthly.LicenseExpiresAt).ToLocalTime().ToString("yyyy-MM-dd HH:mm",System.Globalization.CultureInfo.InvariantCulture);
        Check(lease!=paid&&message.Contains("卡密实际到期时间："+paid)&&message.Contains("本次离线授权有效至："+lease),
            "paid expiration confused with offline lease");
        Check(!message.Contains("激活成功")&&!message.Contains("购买新卡密"),"import overstated activation or demanded purchase");
        var permanent=new LicenseMetadata(2,now,now+604800,0);
        string perpetual=DesktopLicenseGate.OfflineVerificationMessage(permanent,true);
        Check(perpetual.Contains("永久有效")&&perpetual.Contains(lease)&&perpetual.Contains("身份一致"),"permanent card display");
        Check(DesktopLicenseGate.PaidExpiryMessage(null)==""&&DesktopLicenseGate.PaidExpiryMessage(new LicenseMetadata(2,now,now+300,Int64.MaxValue)).Contains("无法显示"),
            "absent or out-of-range display metadata");
        Console.WriteLine("PASS separate verified paid expiry, offline lease expiry and perpetual card presentation");
    }
    private static void CheckCardDigest()
    {
        const string expected="B436FEDBD945A44F33AFF0B89BF4A03F604BA05076211F02C5BE02386F247B7E";
        foreach(string input in new[]{"01234-56789-ABCDE-FGHJK-MNPQR","  o1234-56789-abcde-fghjk-mnpqr  ","ol23456789abcdefghjkmnpqr","0I234-56789-ABCDE-FGHJK-MNPQR"})
        {
            byte[] digest;
            Check(LicenseCardInput.TryDigest(input,out digest),"valid card digest rejected");
            try{Check(BitConverter.ToString(digest).Replace("-","")==expected,"issuer digest mismatch");}
            finally{Array.Clear(digest,0,digest.Length);}
        }
        foreach(string invalid in new[]{null,"","01234","01234-56789-ABCDE-FGHJK-MNPQU"})
        {
            byte[] digest;
            Check(!LicenseCardInput.TryDigest(invalid,out digest)&&digest==null,"invalid card digest accepted");
        }
        Console.WriteLine("PASS canonical card digest vectors");
    }
    private static void CheckNoIdentity(DeviceEnrollment enrollment,string label)
    {
        using(RegistryKey record=Registry.CurrentUser.OpenSubKey(enrollment.FixturePath))
            Check(record==null,label);
    }
    private static void CheckTpmPolicy()
    {
        Check(DesktopLicenseGate.ChooseFirstUsePolicy(delegate{return true;})==DeviceKeyPolicy.TpmRequired,
            "available TPM not selected");
        Check(DesktopLicenseGate.ChooseFirstUsePolicy(delegate{return false;})==DeviceKeyPolicy.Software,
            "unavailable TPM did not select non-exportable software provider");
        foreach(uint code in new uint[]{0x80090029,0x80090030,0x80280007,0x8028400F,0x80290405})
            Check(DesktopLicenseGate.IsTpmUnavailable(unchecked((int)code)),"known compatibility status rejected");
        foreach(uint code in new uint[]{0x80070005,0x80090010,0x80090016,0x80090020,0x80290407,0x8029041B})
            Check(!DesktopLicenseGate.IsTpmUnavailable(unchecked((int)code)),"failure incorrectly allowed software fallback");
        Console.WriteLine("PASS TPM preference, compatibility-only fallback, no downgrade on authorization/integrity errors");
    }

    private static async Task Run(Form owner,Guid id)
    {
        var enrollment=DeviceEnrollment.Fixture(id);
        var store=LicenseCardStore.Fixture(id);
        byte[] fp;
        // Start with no enrollment record: the actual dialog, not the
        // test setup, must initiate the isolated CNG/DPAPI enrollment.
        CheckNoIdentity(enrollment,"fixture identity already exists");
        using(var cancelled=new DesktopLicenseGate(id))
        {
            cancelled.FixtureOfflineAction=2;
            Check(!await cancelled.VerifyAsync(owner,true)&&!cancelled.Allowed&&!cancelled.Busy&&
                cancelled.FixtureOfflineDialogCount==1,"cancelled offline entry admitted");
            CheckNoIdentity(enrollment,"cancelled offline entry created identity");
        }
        using(var gate=new DesktopLicenseGate(id))
        {
            Check(!gate.Allowed,"initial grant");
            Check(!await gate.VerifyAsync(owner,false),"missing card admitted");
            CheckNoIdentity(enrollment,"silent enrollment");
            gate.FixtureCard=FixtureCard;gate.FixtureRemember=true;
            gate.FixtureCancel=true;
            Check(!await gate.VerifyAsync(owner,true)&&!gate.Allowed,"cancelled enrollment admitted");
            CheckNoIdentity(enrollment,"cancelled enrollment created identity");
            gate.FixtureCancel=false;gate.FixtureConfirmFirst=false;
            Check(!await gate.VerifyAsync(owner,true)&&!gate.Allowed&&gate.FixtureConfirmationCount==1,"declined confirmation admitted");
            CheckNoIdentity(enrollment,"declined enrollment created identity");
            gate.FixtureConfirmFirst=true;
            Check(await gate.VerifyAsync(owner,true)&&gate.Allowed&&gate.FixtureDialogCount==3&&gate.FixtureConfirmationCount==2,"automatic first-use detection with consent");
            Check(KeyExists(enrollment.FixtureSlot()),"first online activation did not use the Windows software provider");
            Check(gate.FixtureLastVerifyButtonText=="验证","online/offline-neutral activation button");
            using(WindowsDeviceKey key=enrollment.OpenExisting())fp=key.Fingerprint;
            Check(gate.Message.Contains("当前授权验证通过")&&gate.Message.Contains("卡密实际"),"verified online paid expiry not displayed");
            byte[] saved=store.Load(fp,CandidateTrust.Scope);
            Check(saved!=null&&System.Text.Encoding.ASCII.GetString(saved)==FixtureCard,"verified save");
            Array.Clear(saved,0,saved.Length);
            gate.FixtureCancel=true;
            Check(!await gate.VerifyAsync(owner,true,true)&&gate.Allowed,"cancel replacement lost grant");
            gate.FixtureCancel=false;
            gate.Invalidate();Check(!gate.Allowed&&!gate.Message.Contains("卡密实际"),"network invalidation retained stale display");
            Check(await gate.VerifyAsync(owner,false)&&gate.Allowed,"fresh validation");
            gate.FixtureRenewDue();
            Check(await gate.RenewIfDueAsync()&&gate.Allowed,"real renewal");
            gate.FixtureCard="AAAAA-AAAAA-AAAAA-AAAAA-AAAAA";
            Check(!await gate.VerifyAsync(owner,true,true)&&!gate.Allowed,"denied replacement");
            saved=store.Load(fp,CandidateTrust.Scope);
            Check(saved!=null&&System.Text.Encoding.ASCII.GetString(saved)==FixtureCard,"denial replaced saved card");
            Array.Clear(saved,0,saved.Length);
        }
        // Different gate instance: actual DPAPI reopen and online validation,
        // not a cached grant. Same process, not a Windows reboot.
        using(var gate=new DesktopLicenseGate(id))
        {
            Check(!gate.Allowed,"reopen cached grant");
            Check(await gate.VerifyAsync(owner,false)&&gate.Allowed&&gate.FixtureDialogCount==0,"silent saved-card validation");
            Check(await gate.ForgetAsync()&&!gate.Allowed,"forget grant");
            Check(store.Load(fp,CandidateTrust.Scope)==null,"forget record");
            Check(!await gate.VerifyAsync(owner,false),"forgotten card restored");
            Guid originalSlot=enrollment.FixtureSlot();
            gate.FixtureCard=FixtureCard;gate.FixtureRemember=true;
            gate.FixtureConfirmFirst=false;
            gate.FixtureTpmAvailable=delegate{throw new InvalidOperationException("existing identity must not probe TPM");};
            Check(await gate.VerifyAsync(owner,true)&&gate.Allowed&&gate.FixtureConfirmationCount==0,
                "existing identity prompted to enroll instead of reopening");
            Check(enrollment.FixtureSlot()==originalSlot,"activation replaced the existing device");
        }
        using(WindowsDeviceKey key=enrollment.OpenExisting())
            Check(Convert.ToBase64String(key.Fingerprint)==Convert.ToBase64String(fp),"identity changed");
    }
    // Use the primary fixture's existing bound identity. Cancel at the UI
    // dispatch boundary before the caller can consume the native result.
    // This is not a deterministic network delay or process-kill test.
    private static async Task RunLifecycle(Form owner,Guid id)
    {
        var enrollment=DeviceEnrollment.Fixture(id);
        var store=LicenseCardStore.Fixture(id);
        byte[] fp;
        using(WindowsDeviceKey key=enrollment.OpenExisting())fp=key.Fingerprint;
        store.Forget();
        using(var gate=new DesktopLicenseGate(id))
        {
            gate.FixtureCard=FixtureCard;gate.FixtureRemember=true;
            int dispatches=0;
            gate.FixtureAfterDispatch=delegate{
                dispatches++;
                Check(gate.Busy,"dispatch not busy");
                gate.Invalidate();
                Check(!gate.Allowed,"invalidation retained grant");
                Task<bool> duplicate=gate.VerifyAsync(owner,false);
                Check(duplicate.IsCompleted&&!duplicate.Result,"duplicate verification admitted");
            };
            Check(!await gate.VerifyAsync(owner,true)&&!gate.Allowed&&!gate.Busy&&dispatches==1,
                "invalidated activation result admitted");
            Check(store.Load(fp,CandidateTrust.Scope)==null,"invalidated activation saved card");
            gate.FixtureAfterDispatch=null;
            Check(await gate.VerifyAsync(owner,false)&&gate.Allowed,"fresh activation after invalidation failed");
            byte[] saved=store.Load(fp,CandidateTrust.Scope);
            Check(saved!=null,"fresh verified activation did not save");
            Array.Clear(saved,0,saved.Length);
            gate.FixtureRenewDue();
            gate.FixtureAfterDispatch=delegate{dispatches++;gate.Invalidate();};
            Check(await gate.RenewIfDueAsync()&&!gate.Allowed&&!gate.Busy&&dispatches==2,
                "invalidated renewal restored grant");
            gate.FixtureAfterDispatch=null;
            Check(await gate.VerifyAsync(owner,false)&&gate.Allowed,"fresh validation after invalidated renewal failed");
            Check(await gate.ForgetAsync()&&!gate.Allowed,"lifecycle fixture forget failed");
        }
        using(var gate=new DesktopLicenseGate(id))
        {
            gate.FixtureCard=FixtureCard;gate.FixtureRemember=true;
            bool dispatched=false;
            gate.FixtureAfterDispatch=delegate{dispatched=true;gate.Dispose();};
            Check(!await gate.VerifyAsync(owner,true)&&dispatched&&!gate.Allowed&&!gate.Busy,
                "disposed activation restored grant");
            Check(!await gate.VerifyAsync(owner,false)&&!await gate.RenewIfDueAsync()&&!await gate.ForgetAsync(),
                "closed gate accepted operation");
            Check(store.Load(fp,CandidateTrust.Scope)==null,"disposed activation saved card");
        }
        using(var gate=new DesktopLicenseGate(id))
        {
            gate.FixtureCard=FixtureCard;
            Check(await gate.VerifyAsync(owner,true)&&gate.Allowed,"new gate could not reopen identity after disposal");
        }
        Check(store.Load(fp,CandidateTrust.Scope)==null,"unremembered card persisted");
        using(WindowsDeviceKey key=enrollment.OpenExisting())
            Check(Convert.ToBase64String(fp)==Convert.ToBase64String(key.Fingerprint),"lifecycle changed identity");
        Console.WriteLine("PASS dispatch invalidation, duplicate admission denial, renewal invalidation, disposal and fresh verification; no stale card save");
    }
    // Independent random profiles; never mutate the primary fixture or
    // production registry/key names. These are exception injections, not
    // claims of process-kill or power-loss testing.
    private sealed class InjectedEnrollmentFault : Exception {}
    private static byte[] RecordBytes(DeviceEnrollment e)
    {
        using(RegistryKey k=Registry.CurrentUser.OpenSubKey(e.FixturePath))
            return (byte[])k.GetValue("Enrollment");
    }
    private static void SetRecord(DeviceEnrollment e,byte[] bytes)
    {
        using(RegistryKey k=Registry.CurrentUser.OpenSubKey(e.FixturePath,true))
        {
            k.SetValue("Enrollment",bytes,RegistryValueKind.Binary);
            k.Flush();
        }
    }
    private static string KeyName(Guid slot){return "CheZhiTech.License.v1."+slot.ToString("N");}
    private static bool KeyExists(Guid slot)
    {return CngKey.Exists(KeyName(slot),CngProvider.MicrosoftSoftwareKeyStorageProvider);}
    private static void DeleteKey(Guid slot)
    {
        if(KeyExists(slot))
            using(CngKey key=CngKey.Open(KeyName(slot),CngProvider.MicrosoftSoftwareKeyStorageProvider))key.Delete();
    }
    private static void RejectRecovery(Func<WindowsDeviceKey> attempt,string label,bool allowCrypto)
    {
        try{using(WindowsDeviceKey key=attempt()){}}
        catch(EnrollmentRecoveryRequired){return;}
        catch(CryptographicException){if(allowCrypto)return;throw;}
        throw new Exception(label);
    }
    private static async Task CheckBlockedProfile(Form owner,Guid id,DeviceEnrollment e,string label)
    {
        byte[] before=RecordBytes(e);
        using(var gate=new DesktopLicenseGate(id))
        {
            Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed&&!gate.Busy,label+" silent");
            gate.FixtureCard=FixtureCard;gate.FixtureRemember=true;
            Check(!await gate.VerifyAsync(owner,true)&&!gate.Allowed&&!gate.Busy,label+" reopen");
            Check(gate.FixtureConfirmationCount==0,label+" prompted as a new device");
            gate.FixtureOfflinePath=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".czrequest");
            Check(!await gate.ManageOfflineAsync(owner,0)&&gate.FixtureConfirmationCount==0&&
                !File.Exists(gate.FixtureOfflinePath),label+" exported or tried to enroll");
        }
        Check(Convert.ToBase64String(before)==Convert.ToBase64String(RecordBytes(e)),label+" changed record");
        using(RegistryKey card=Registry.CurrentUser.OpenSubKey(LicenseCardStore.Fixture(id).FixturePath))
            Check(card==null,label+" created card record");
    }
    private static async Task RunFirstUseExport(Form owner)
    {
        Guid id=Guid.NewGuid();
        var e=DeviceEnrollment.Fixture(id);
        string start=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".czrequest");
        string again=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".czrequest");
        byte[] fp=null;
        try
        {
            using(var gate=new DesktopLicenseGate(id))
            {
                gate.FixtureOfflinePath=start;gate.FixtureConfirmFirst=false;
                Check(!await gate.ManageOfflineAsync(owner,0)&&!File.Exists(start),"cancelled offline enrollment exported");
                CheckNoIdentity(e,"cancelled export created identity");
                gate.FixtureConfirmFirst=true;
                Check(await gate.ManageOfflineAsync(owner,0)&&File.ReadAllText(start).Length==468,"first offline export");
                Check(gate.FixtureConfirmationCount==2,"first export did not detect first-use consent");
                Guid slot=e.FixtureSlot();
                Check(KeyExists(slot),"first offline export did not use the Windows software provider");
                using(var key=e.OpenExisting())fp=key.Fingerprint;
                gate.FixtureOfflinePath=again;gate.FixtureConfirmFirst=false;
                Check(await gate.ManageOfflineAsync(owner,0)&&File.ReadAllText(again).Length==468&&
                    gate.FixtureConfirmationCount==2&&e.FixtureSlot()==slot,"repeat export did not reuse current identity");
            }
        }
        finally
        {
            File.Delete(start);File.Delete(again);
            if(fp!=null)Registry.CurrentUser.DeleteSubKeyTree(OfflineLicenseStore.Fixture(id,fp,CandidateTrust.Scope).FixturePath,false);
            Cleanup(id);
        }
        Console.WriteLine("PASS first offline export with consent; repeat export reused the same CNG identity");
    }

    private static async Task RunMissingEnrollmentWithHistory(Form owner)
    {
        foreach(bool offline in new[]{false,true})
        {
            Guid id=Guid.NewGuid();
            var e=DeviceEnrollment.Fixture(id);
            var offlineStore=OfflineLicenseStore.Fixture(id,new byte[32],CandidateTrust.Scope);
            string path=offline?offlineStore.FixturePath:LicenseCardStore.Fixture(id).FixturePath;
            string output=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")+".czrequest");
            try
            {
                using(var marker=Registry.CurrentUser.CreateSubKey(path)){}
                using(var gate=new DesktopLicenseGate(id))
                {
                    gate.FixtureCard=FixtureCard;gate.FixtureOfflinePath=output;
                    Check(!await gate.VerifyAsync(owner,true)&&gate.FixtureConfirmationCount==0,
                        "missing record with prior license prompted for enrollment");
                    Check(!await gate.ManageOfflineAsync(owner,0)&&gate.FixtureConfirmationCount==0&&!File.Exists(output),
                        "missing record with prior license attempted offline enrollment");
                    CheckNoIdentity(e,"missing record with prior license was recreated");
                }
            }
            finally{File.Delete(output);Registry.CurrentUser.DeleteSubKeyTree(path,false);Cleanup(id);}
        }
        Console.WriteLine("PASS prior card or offline record blocks first-use when enrollment record is missing");
    }

    private static async Task RunEnrollmentFaults(Form owner)
    {
        foreach(int stage in new[]{1,2})
        {
            Guid id=Guid.NewGuid();
            var e=DeviceEnrollment.Fixture(id);
            try
            {
                bool injected=false;
                e.FaultHook=delegate(int point){if(point==stage)throw new InjectedEnrollmentFault();};
                try{using(WindowsDeviceKey key=e.EnrollFirst(DeviceKeyPolicy.Software)){}}
                catch(InjectedEnrollmentFault){injected=true;}
                Check(injected,"enrollment fault hook not reached");
                Guid slot=e.FixtureSlot();
                Check(KeyExists(slot)==(stage==2),"unexpected pending key state");
                RejectRecovery(e.OpenExisting,"pending identity opened",false);
                RejectRecovery(delegate{return e.EnrollFirst(DeviceKeyPolicy.Software);},"pending identity replaced",false);
                await CheckBlockedProfile(owner,id,e,"pending stage "+stage);
                Check(e.FixtureSlot()==slot&&KeyExists(slot)==(stage==2),"pending key or slot changed");
            }
            finally{Cleanup(id);}
        }
        Guid corruptId=Guid.NewGuid();
        var corrupt=DeviceEnrollment.Fixture(corruptId);
        byte[] original=null;
        try
        {
            using(WindowsDeviceKey key=corrupt.EnrollFirst(DeviceKeyPolicy.Software)){}
            Guid slot=corrupt.FixtureSlot();
            original=RecordBytes(corrupt);
            SetRecord(corrupt,new byte[]{1,2,3,4});
            RejectRecovery(corrupt.OpenExisting,"corrupt identity opened",false);
            await CheckBlockedProfile(owner,corruptId,corrupt,"corrupt record");
            Check(KeyExists(slot),"corruption removed original key");
        }
        finally
        {
            if(original!=null)SetRecord(corrupt,original);
            Cleanup(corruptId);
        }
        Guid lostId=Guid.NewGuid();
        var lost=DeviceEnrollment.Fixture(lostId);
        try
        {
            using(WindowsDeviceKey key=lost.EnrollFirst(DeviceKeyPolicy.Software)){}
            Guid slot=lost.FixtureSlot();
            DeleteKey(slot);
            Check(!KeyExists(slot),"fixture key deletion failed");
            RejectRecovery(lost.OpenExisting,"missing key reopened",true);
            await CheckBlockedProfile(owner,lostId,lost,"lost key");
            Check(lost.FixtureSlot()==slot&&!KeyExists(slot),"missing key recreated");
            // Even a policy-compatible key in the original slot must not
            // be accepted when its fingerprint differs from the record.
            using(WindowsDeviceKey replacement=WindowsDeviceKey.Enroll(slot,DeviceKeyPolicy.Software)){}
            RejectRecovery(lost.OpenExisting,"replacement fingerprint admitted",true);
            await CheckBlockedProfile(owner,lostId,lost,"replaced key");
            Check(lost.FixtureSlot()==slot&&KeyExists(slot),"replacement key mutated");
        }
        finally{Cleanup(lostId);}
        Guid raceId=Guid.NewGuid();
        try
        {
            Func<bool> attempt=delegate{
                try{using(WindowsDeviceKey key=DeviceEnrollment.Fixture(raceId).EnrollFirst(DeviceKeyPolicy.Software)){}return true;}
                catch(EnrollmentRecoveryRequired){return false;}
            };
            bool[] result=await Task.WhenAll(Task.Run(attempt),Task.Run(attempt));
            Check(result[0]!=result[1],"concurrent enrollment did not produce exactly one winner");
            using(WindowsDeviceKey key=DeviceEnrollment.Fixture(raceId).OpenExisting())
                Check(key.Fingerprint.Length==32,"concurrent winner not reopenable");
        }
        finally{Cleanup(raceId);}
        Console.WriteLine("PASS enrollment fault stages 1/2, corrupt DPAPI record, missing/replaced key, concurrent enrollment; blocked desktop recovery paths");
    }
    private static void CheckAutomaticLeaseStore(Guid id)
    {
        var sdk=new NativeLicenseClient(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"chezhi_license_sdk.dll"),
            CandidateTrust.DllHash,CandidateTrust.Origin,CandidateTrust.Scope,CandidateTrust.SigningKey,CandidateTrust.CA);
        using(var key=DeviceEnrollment.Fixture(id).OpenExisting())
        {
            var store=OfflineLicenseStore.Fixture(id,key.Fingerprint,CandidateTrust.Scope);
            byte[] card;
            Check(LicenseCardInput.TryNormalize(FixtureCard,out card),"automatic card");
            try
            {
                byte[] digest;
                using(var sha=SHA256.Create())digest=sha.ComputeHash(card);
                var first=store.BeginAutomaticRequest(sdk,key,digest);
                LicenseMetadata online;byte[] raw;
                Check(sdk.AuthorizeWithLease(LicenseOperation.Validate,card,key,first.Request,out online,out raw)==LicenseStatus.Ok,
                    "automatic lease exchange");
                var reopened=OfflineLicenseStore.Fixture(id,key.Fingerprint,CandidateTrust.Scope);
                byte[] tampered=(byte[])raw.Clone();tampered[tampered.Length-1]^=1;
                bool rejected=false;
                try{reopened.CommitAutomaticGrant(sdk,key,first,online,tampered);}
                catch(InvalidDataException){rejected=true;}
                Check(rejected&&reopened.VerifyStored(sdk,key)==null,"tampered automatic lease persisted");
                Check(reopened.CommitAutomaticGrant(sdk,key,first,online,raw).Revision==online.Revision,"atomic first promotion");
                Check(reopened.VerifyStored(sdk,key).Revision==online.Revision,"reopen automatic lease");
                var old=store.BeginAutomaticRequest(sdk,key,digest);
                rejected=false;
                try{reopened.VerifyStored(sdk,key);}catch(InvalidDataException){rejected=true;}
                Check(rejected,"in-flight automatic refresh admitted old grant");
                Check(store.FinishAutomaticFailure(old,LicenseStatus.Unavailable),"fresh network failure not recorded");
                Check(reopened.VerifyStored(sdk,key).Revision==online.Revision,"transient failure lost old grant");
                old=store.BeginAutomaticRequest(sdk,key,digest);
                var newer=reopened.BeginAutomaticRequest(sdk,key,digest);
                Check(!store.FinishAutomaticFailure(old,LicenseStatus.Denied),"stale denial changed replacement");
                Check(reopened.FinishAutomaticFailure(newer,LicenseStatus.Unavailable),"inherited failure not recorded");
                rejected=false;
                try{store.VerifyStored(sdk,key);}catch(InvalidDataException){rejected=true;}
                Check(rejected,"inherited fence released by transport failure");
                newer=store.BeginAutomaticRequest(sdk,key,digest);
                Check(sdk.AuthorizeWithLease(LicenseOperation.Renew,card,key,newer.Request,out online,out raw)==LicenseStatus.Ok,
                    "automatic recovery exchange");
                Check(reopened.CommitAutomaticGrant(sdk,key,newer,online,raw).Revision==online.Revision,
                    "confirmed automatic renewal did not recover fence");
                Check(store.VerifyStored(sdk,key).Revision==online.Revision,"renewed grant unavailable");
                newer=store.BeginAutomaticRequest(sdk,key,digest);
                Check(store.FinishAutomaticFailure(newer,LicenseStatus.Denied),"automatic denial not recorded");
                rejected=false;
                try{reopened.VerifyStored(sdk,key);}catch(InvalidDataException){rejected=true;}
                Check(rejected,"automatic denial lost on reopen");
                newer=store.BeginAutomaticRequest(sdk,key,digest);
                Check(sdk.AuthorizeWithLease(LicenseOperation.Renew,card,key,newer.Request,out online,out raw)==LicenseStatus.Ok,
                    "fixture same revision response");
                rejected=false;
                try{reopened.CommitAutomaticGrant(sdk,key,newer,online,raw);}catch(InvalidDataException){rejected=true;}
                Check(rejected,"same-revision response restored denied grant");
                Console.WriteLine("PASS automatic lease store: DPAPI reopen, atomic promotion, tamper, stale attempt, transient and inherited fences, denial");
            }
            finally
            {
                Array.Clear(card,0,card.Length);
                Registry.CurrentUser.DeleteSubKey(store.FixturePath,false);
            }
        }
    }

    private static async Task CheckAutomaticLeaseRuntime(Form owner,Guid id,string directory)
    {
        string mode=Path.Combine(directory,"offline-mode");
        var sdk=new NativeLicenseClient(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"chezhi_license_sdk.dll"),
            CandidateTrust.DllHash,CandidateTrust.Origin,CandidateTrust.Scope,CandidateTrust.SigningKey,CandidateTrust.CA);
        using(var key=DeviceEnrollment.Fixture(id).OpenExisting())
        {
            var store=OfflineLicenseStore.Fixture(id,key.Fingerprint,CandidateTrust.Scope);
            try
            {
                byte[] card;
                Check(LicenseCardInput.TryNormalize(FixtureCard,out card),"runtime card");
                try{LicenseCardStore.Fixture(id).Save(card,key.Fingerprint,CandidateTrust.Scope);}
                finally{Array.Clear(card,0,card.Length);}
                File.WriteAllText(mode,"lease-expired");
                using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true,FixtureSignedDecision=true})
                    Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed&&gate.RequiresReactivation&&
                        gate.Message.Contains("卡密已过期"),"lease followup denial lost precise reason or allowed admission");
                byte[] digest;
                Check(LicenseCardInput.TryDigest(FixtureCard,out digest),"runtime card digest");
                Check(OfflineLicenseStore.Fixture(id,key.Fingerprint,CandidateTrust.Scope).MinimumOnlineRevision(digest)==7,
                    "first lease denial epoch missing after reopen");
                File.WriteAllText(mode,"expired");
                using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true,FixtureSignedDecision=true})
                    Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed&&gate.RequiresReactivation,
                        "ordinary no-grant signed denial allowed admission");
                Check(store.MinimumOnlineRevision(digest)==7,"ordinary denial lost epoch");
                // The next independent scenario intentionally starts with a
                // fresh fixture store; the real product never clears a floor.
                Registry.CurrentUser.DeleteSubKey(store.FixturePath,false);
                Array.Clear(digest,0,digest.Length);
                File.Delete(mode);
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL
                using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true,FixtureSignedDecision=true,FixtureOfflinePath=directory})
                using(var trial=new Program.AuthorizationOnlyWindow(gate))
                {
                    var buttons=trial.Controls[0].Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>().ToArray();
                    Check(buttons.Length==2,"unexpected trial actions");
                    trial.Show(owner);
                    await WaitForTrialCheck(buttons[0]);
                    Check(gate.Allowed&&gate.Message.Contains("当前授权验证通过"),"trial startup online authorization");
                    Check(store.VerifyStored(sdk,key)!=null,"trial startup did not persist signed lease");

                    buttons[0].PerformClick();
                    await WaitForTrialCheck(buttons[0]);
                    Check(gate.Allowed&&gate.Message.Contains("当前授权验证通过"),"trial explicit refresh");
                    buttons[1].PerformClick();
                    await WaitForTrialCheck(buttons[0]);
                    Check(store.VerifyStored(sdk,key)!=null,"trial persisted lease could not be reverified");
                    Check(gate.FixtureDialogCount==0,"trial must never ask for a card");
                    trial.Close();
                    Check(trial.IsDisposed,"trial normal close");
                }
                Console.WriteLine("PASS authorization-only window startup, online signed decision, stored lease verification, refresh and normal close");
#else
                using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true,FixtureSignedDecision=true})
                    Check(await gate.VerifyAsync(owner,false)&&gate.Allowed,"runtime signed auto lease online admission");
                Check(store.VerifyStored(sdk,key)!=null,"runtime did not persist automatic lease");
#endif
                File.WriteAllText(mode,"unavailable");
                using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true})
                    Check(await gate.VerifyAsync(owner,false)&&gate.Allowed&&gate.FixtureDialogCount==0,
                        "runtime cold offline admission");
                File.Delete(mode);
                using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true})
                    Check(await gate.VerifyAsync(owner,false)&&gate.Allowed,"runtime online recovery");
                File.WriteAllText(mode,"expired");
                using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true,FixtureSignedDecision=true})
                    Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed&&gate.RequiresReactivation&&
                        gate.Message.Contains("卡密已过期")&&gate.Message.Contains("购买新卡密"),
                        "runtime signed expiry did not require reactivation with precise message");
                File.WriteAllText(mode,"unavailable");
                using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true})
                    Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed,"runtime denied lease survived offline restart");
                Console.WriteLine("PASS automatic lease runtime: first online issuance, cold offline startup, online recovery and durable denial");
            }
            finally{File.Delete(mode);Registry.CurrentUser.DeleteSubKey(store.FixturePath,false);}
        }
    }

#if CHEZHI_AUTHORIZATION_ONLY_TRIAL
    private static async Task WaitForTrialCheck(Button verify)
    {
        var timeout=System.Diagnostics.Stopwatch.StartNew();
        while(!verify.Enabled&&timeout.ElapsedMilliseconds<15000)await Task.Delay(25);
        Check(verify.Enabled,"authorization-only check timed out");
    }
#endif

    private static async Task CheckOfflineRecovery(Form owner,Guid id,string directory)
    {
        string mode=Path.Combine(directory,"offline-mode");
        string request=Path.Combine(directory,"offline-request.hex");
        string grant=Path.Combine(directory,"offline-grant.czlicense");
        string firstGrant=Path.Combine(directory,"offline-first.czlicense");
        var sdk=new NativeLicenseClient(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"chezhi_license_sdk.dll"),
            CandidateTrust.DllHash,CandidateTrust.Origin,CandidateTrust.Scope,CandidateTrust.SigningKey,CandidateTrust.CA);
        using(var key=DeviceEnrollment.Fixture(id).OpenExisting())
        {
            var store=OfflineLicenseStore.Fixture(id,key.Fingerprint,CandidateTrust.Scope);
            try
            {
                byte[] card;
                Check(LicenseCardInput.TryNormalize(FixtureCard,out card),"fixture card format");
                try{LicenseCardStore.Fixture(id).Save(card,key.Fingerprint,CandidateTrust.Scope);}
                finally{Array.Clear(card,0,card.Length);}
                using(var gate=new DesktopLicenseGate(id))
                {
                    gate.FixtureOfflineAction=0;gate.FixtureOfflinePath=request;
                    Check(!await gate.VerifyAsync(owner,true,true)&&!gate.Allowed&&!gate.Busy&&
                        gate.FixtureOfflineDialogCount==1&&File.Exists(request),"activation dialog offline export");
                }
                File.WriteAllText(mode,"issue");
                using(var gate=new DesktopLicenseGate(id))
                    Check(await gate.VerifyAsync(owner,false),"bound device could not request fixture grant");
                File.Copy(grant,firstGrant);
                File.WriteAllText(mode,"unavailable");
                using(var gate=new DesktopLicenseGate(id))
                {
                    gate.FixtureOfflineAction=1;gate.FixtureOfflinePath=grant;gate.FixtureCard=FixtureCard;
                    Check(await gate.VerifyAsync(owner,true,true)&&gate.Allowed&&!gate.Busy&&
                        gate.FixtureOfflineDialogCount==1&&gate.FixtureDialogCount==2&&gate.FixtureLastVerifyButtonText=="验证",
                        "activation dialog signed import and matching card admission");
                }
                Console.WriteLine("PASS activation dialog offline entry, cancel, signed export/import and matching card admission");
                using(var serviceGate=new DesktopLicenseGate(id))
                {
                    Check(serviceGate.HasSavedServiceAuthorization(),"signed saved lease did not authorize service preparation");
                    Check(!serviceGate.HasSavedServiceAuthorization(new byte[32]),"service preparation accepted a mismatched current card");
                }
                using(var interrupted=new DesktopLicenseGate(id))
                {
                    interrupted.FixtureAfterDispatch=delegate{
                        interrupted.Invalidate(recheckWhenIdle:true,networkChange:true);
                        Check(!interrupted.Allowed,"network change left stale admission open");
                    };
                    Check(!await interrupted.VerifyAsync(owner,false)&&!interrupted.Allowed,
                        "an invalidated request granted authorization");
                    Check(store.VerifyStored(sdk,key)!=null,
                        "network change stranded a valid signed lease after a transport-only failure");
                    interrupted.FixtureAfterDispatch=null;
                    // The SDK still enforces its five-second transport retry delay.
                    await Task.Delay(5100);
                    Check(await interrupted.VerifyAsync(owner,false)&&interrupted.Allowed,
                        "offline retry after transport backoff did not admit the verified signed lease");
                }
                Console.WriteLine("PASS transport-only completion during network change settles its fresh offline checkpoint");
                using(var gate=new DesktopLicenseGate(id))
                    Check(await gate.VerifyAsync(owner,false)&&gate.Allowed,"offline software admission failed");
                using(var fixtureRecord=Registry.CurrentUser.OpenSubKey(store.FixturePath,true))
                {
                    // Restore the unmodified disposable fixture for the
                    // later denial, TLS and higher-revision scenarios.
                    var original=(byte[])fixtureRecord.GetValue("State");
                    try
                    {
                        store.FixtureUnixNow=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+600;
                        Check(store.VerifyStored(sdk,key).Revision==7,"could not persist fixture high-water mark");
                        store.FixtureUnixNow=null;
                        using(var gate=new DesktopLicenseGate(id))
                            Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed,
                                "corrected clock admitted offline without trusted online proof");
                        File.Delete(mode);
                        using(var gate=new DesktopLicenseGate(id){FixtureAutomaticLease=true})
                            Check(await gate.VerifyAsync(owner,false)&&gate.Allowed&&gate.Message.Contains("L04"),
                                "corrected clock could not obtain online-only authorization");
                        bool offlineBlocked=false;
                        try{store.VerifyStored(sdk,key);}
                        catch(OfflineClockException){offlineBlocked=true;}
                        Check(offlineBlocked,"online-only authorization lowered the offline clock floor");
                    }
                    finally
                    {
                        store.FixtureUnixNow=null;
                        fixtureRecord.SetValue("State",original,RegistryValueKind.Binary);
                        File.WriteAllText(mode,"unavailable");
                    }
                }
                Console.WriteLine("PASS corrected system time admits only fresh online proof without resetting the offline clock floor");
                using(var gate=new DesktopLicenseGate(id))
                {
                    Check(await gate.VerifyAsync(owner,false)&&gate.Allowed,"reopened offline admission failed");
                    using(var held=new System.Threading.ManualResetEventSlim())
                    using(var release=new System.Threading.ManualResetEventSlim())
                    {
                        var holder=Task.Run(delegate{store.FixtureWhileLeaseHeld(delegate{
                            held.Set();release.Wait(TimeSpan.FromSeconds(10));
                        });});
                        try
                        {
                            Check(held.Wait(TimeSpan.FromSeconds(5))&&!gate.Allowed,
                                "busy offline store granted admission without rechecking the state");
                        }
                        finally{release.Set();holder.GetAwaiter().GetResult();}
                        Check(gate.Allowed,"transient lock ownership discarded a valid offline candidate");
                    }
                    byte[] trustedCA=CandidateTrust.CA;
                    try
                    {
                        CandidateTrust.CA=null;
                        using(var badTls=new DesktopLicenseGate(id))
                            Check(!await badTls.VerifyAsync(owner,false)&&!badTls.Allowed&&
                                badTls.Message.Contains("安全校验"),"TLS trust failure enabled offline admission");
                        Check(!gate.Allowed,"an unresolved attempt in another gate retained cached offline admission");
                    }
                    finally{CandidateTrust.CA=trustedCA;}
                    using(var pending=new DesktopLicenseGate(id))
                    {
                        Check(!await pending.VerifyAsync(owner,false)&&!pending.Allowed&&pending.Message.Contains("L09"),
                            "transport failure hid or admitted an unresolved offline lease");
                        Check(!pending.HasSavedServiceAuthorization(),"unresolved lease admitted service preparation");
                    }
                    File.Delete(mode);
                    await Task.Delay(5100);
                    gate.FixtureRenewDue();
                    Check(await gate.RenewIfDueAsync()&&gate.Allowed&&gate.Message.Contains("当前授权验证通过"),
                        "online recovery did not replace offline authorization");
                    File.Delete(request);
                    store.Export(sdk,key,request);
                    File.WriteAllText(mode,"issue");
                    Check(await gate.VerifyAsync(owner,false),"same-revision fixture issuance failed");
                    File.WriteAllText(mode,"denied");
                    Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed,"online denial retained software admission");
                }
                File.WriteAllText(mode,"unavailable");
                using(var gate=new DesktopLicenseGate(id))
                {
                    Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed,"reopened gate ignored online denial");
                    Check(!gate.HasSavedServiceAuthorization(),"denied lease admitted service preparation");
                }
                foreach(string rejected in new[]{firstGrant,grant})
                {
                    bool denied=false;
                    try{store.Import(sdk,key,rejected);}
                    catch(InvalidDataException){denied=true;}
                    Check(denied,"old or same-revision offline grant was accepted");
                }
                File.WriteAllText(mode,"issue-other");
                using(var gate=new DesktopLicenseGate(id))
                    Check(await gate.VerifyAsync(owner,false),"could not request the other fixture card");
                Check(store.Import(sdk,key,grant).Revision==7,"prior denial affected a different card");
                File.WriteAllText(mode,"unavailable");
                using(var gate=new DesktopLicenseGate(id))
                {
                    Check(!await gate.VerifyAsync(owner,false)&&!gate.Allowed,"offline grant authorized the wrong saved card");
                    gate.FixtureCard="AAAAA-AAAAA-AAAAA-AAAAA-AAAAA";
                    Check(await gate.VerifyAsync(owner,true,true)&&gate.Allowed,"other card lost offline admission");
                }
                File.Delete(request);
                store.Export(sdk,key,request);
                File.WriteAllText(mode,"issue");
                using(var gate=new DesktopLicenseGate(id))
                    Check(await gate.VerifyAsync(owner,false),"could not request the original fixture card again");
                bool archivedDenial=false;
                try{store.Import(sdk,key,grant);}
                catch(InvalidDataException){archivedDenial=true;}
                Check(archivedDenial,"switching cards lost the earlier denial");
                File.WriteAllText(mode,"replace");
                using(var gate=new DesktopLicenseGate(id))
                    Check(await gate.VerifyAsync(owner,false),"could not request a newer fixture grant");
                Check(store.Import(sdk,key,grant).Revision==8,"newer signed grant did not recover local state");
                File.WriteAllText(mode,"unavailable");
                using(var gate=new DesktopLicenseGate(id))
                    Check(await gate.VerifyAsync(owner,false)&&gate.Allowed,"newer grant did not recover offline admission");

            }
            finally
            {
                File.Delete(mode);
                Registry.CurrentUser.DeleteSubKey(store.FixturePath,false);
            }
        }
        Console.WriteLine("PASS real desktop gate: signed offline import, reopen, online recovery, durable denial and higher-revision recovery");
    }

    private static void Cleanup(Guid id)
    {
        var e=DeviceEnrollment.Fixture(id);
        try
        {
            Guid slot=e.FixtureSlot();
            string name="CheZhiTech.License.v1."+slot.ToString("N");
            var provider=CngProvider.MicrosoftSoftwareKeyStorageProvider;
            if(CngKey.Exists(name,provider))
                using(CngKey key=CngKey.Open(name,provider))key.Delete();
        }
        catch(EnrollmentRecoveryRequired){}
        Registry.CurrentUser.DeleteSubKeyTree(e.FixturePath,false);
        Registry.CurrentUser.DeleteSubKeyTree(LicenseCardStore.Fixture(id).FixturePath,false);
    }

    private static async Task CheckPostgresStep(Form owner,Guid id,string directory,string step)
    {
        var enrollment=DeviceEnrollment.Fixture(id);
        bool first=step=="request"&&!File.Exists(Path.Combine(directory,"device-enrolled"));
        using(var key=first?enrollment.EnrollFirst(DeviceKeyPolicy.Software):enrollment.OpenExisting())
        {
            var store=OfflineLicenseStore.Fixture(id,key.Fingerprint,CandidateTrust.Scope);
            var sdk=new NativeLicenseClient(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"chezhi_license_sdk.dll"),
                CandidateTrust.DllHash,CandidateTrust.Origin,CandidateTrust.Scope,CandidateTrust.SigningKey,CandidateTrust.CA);
            if(step=="request")
            {
                if(first)
                {
                    byte[] card;
                    Check(LicenseCardInput.TryNormalize(File.ReadAllText(Path.Combine(directory,"fixture-card.txt")),out card),
                        "fixture card format");
                    try{LicenseCardStore.Fixture(id).Save(card,key.Fingerprint,CandidateTrust.Scope);}
                    finally{Array.Clear(card,0,card.Length);}
                    File.WriteAllText(Path.Combine(directory,"device-enrolled"),"ready");
                }
                store.Export(sdk,key,Path.Combine(directory,"request.hex"));
                return;
            }
            if(step=="import")store.Import(sdk,key,Path.Combine(directory,"initial.czlicense"));
            if(step=="recover")store.Import(sdk,key,Path.Combine(directory,"recovery.czlicense"));
            if(step=="blocked")
            {
                foreach(string filename in new[]{"initial.czlicense","same.czlicense"})
                {
                    bool rejected=false;
                    try{store.Import(sdk,key,Path.Combine(directory,filename));}
                    catch(InvalidDataException){rejected=true;}
                    Check(rejected,"denied revision was reimported");
                }
            }
            using(var gate=new DesktopLicenseGate(id))
            {
                bool admitted=await gate.VerifyAsync(owner,false);
                switch(step)
                {
                    case "import":
                    case "reopen":
                    case "recover":
                        Check(admitted&&gate.Allowed&&gate.Message.Contains("离线授权有效"),"offline software admission");
                        break;
                    case "online":
                        Check(admitted&&gate.Allowed&&gate.Message.Contains("当前授权验证通过"),"authenticated online revalidation");
                        break;
                    case "denied":
                        Check(!admitted&&!gate.Allowed&&gate.RequiresReactivation&&gate.Message.Contains("拒绝"),"authenticated V2 denial");
                        break;
                    case "blocked":
                        Check(!admitted&&!gate.Allowed,"denial was lost after process restart");
                        break;
                    default:
                        throw new ArgumentException("Unknown PostgreSQL fixture step.");
                }
            }
        }
    }

    private static int RunPostgresStep(string step,string directory)
    {
        string config=Path.Combine(directory,"fixture.txt");
        string[] cfg=File.ReadAllLines(config);
        var origin=new Uri(cfg[0]);
        if(origin.Scheme!="https"||origin.Host!="127.0.0.1")return 2;
        string dll=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"chezhi_license_sdk.dll");
        CandidateTrust.Origin=cfg[0];CandidateTrust.Scope=Hex(cfg[1]);CandidateTrust.SigningKey=Hex(cfg[2]);
        using(var hash=SHA256.Create())
        using(var stream=File.OpenRead(dll))CandidateTrust.DllHash=hash.ComputeHash(stream);
        CandidateTrust.CA=File.ReadAllBytes(Path.Combine(directory,"fixture-ca.cer"));
        string idFile=Path.Combine(directory,"profile-id");
        if(!File.Exists(idFile)&&step=="request")File.WriteAllText(idFile,Guid.NewGuid().ToString("N"));
        if(!File.Exists(idFile)&&step=="cleanup")
        {
            Console.WriteLine("POSTGRES_DESKTOP_cleanup_PASS");
            return 0;
        }
        Guid id=Guid.ParseExact(File.ReadAllText(idFile),"N");
        if(step=="cleanup")
        {
            try
            {
                using(var key=DeviceEnrollment.Fixture(id).OpenExisting())
                    Registry.CurrentUser.DeleteSubKey(OfflineLicenseStore.Fixture(id,key.Fingerprint,CandidateTrust.Scope).FixturePath,false);
            }
            catch(EnrollmentRecoveryRequired) {}
            Cleanup(id);
        }
        else
        {
            int result=1;
            using(var owner=new Form{Text="Disposable PostgreSQL offline fixture"})
            {
                owner.Shown+=async delegate{
                    try{await CheckPostgresStep(owner,id,directory,step);result=0;}
                    catch(Exception error){Console.Error.WriteLine(error.GetType().Name+": "+error.Message);}
                    finally{owner.Close();}
                };
                Application.Run(owner);
            }
            if(result!=0)return result;
        }
        Console.WriteLine("POSTGRES_DESKTOP_"+step+"_PASS");
        return 0;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if(args.Length==3&&args[0]=="--postgres-offline")
        {
            try{return RunPostgresStep(args[1],args[2]);}
            catch(Exception error){Console.Error.WriteLine(error.GetType().Name+": "+error.Message);return 1;}
        }
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL
        bool trialOnly=args.Length==5&&args[4]=="--authorization-only-fixture";
        bool fullWindow=args.Length==5&&args[4]=="--full-window-fixture";
        if(args.Length!=4&&!trialOnly&&!fullWindow)return 2;
#else
        if(args.Length!=4)return 2;
#endif
        Guid id=Guid.NewGuid();
        try
        {
            CheckCardDigest();
            CheckExpiryPresentation();
            CheckOfflineDiagnostics();
            string[] cfg=File.ReadAllLines(args[0]);
            var uri=new Uri(cfg[0]);
            if(uri.Scheme!="https"||uri.Host!="127.0.0.1")return 2;
            if(!String.Equals(Path.GetFullPath(args[1]),Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"chezhi_license_sdk.dll"),StringComparison.OrdinalIgnoreCase))return 2;
            CandidateTrust.Origin=cfg[0];CandidateTrust.Scope=Hex(cfg[1]);CandidateTrust.SigningKey=Hex(cfg[2]);
            CandidateTrust.DllHash=Hex(args[2]);CandidateTrust.CA=File.ReadAllBytes(args[3]);
            Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
            int result=1;
            using(var owner=new Form{Text="Disposable licensing integration fixture",Width=500,Height=340})
            {
                owner.Shown+=async delegate{
                    try
                    {
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL
                        if(fullWindow)
                        {
                            foreach(bool enabled in new[]{false,true})
                            {
                                Check(Program.MainWindow.ShouldAutoConnectAtStartup(enabled,false)==enabled,"ordinary startup preference");
                                Check(!Program.MainWindow.ShouldAutoConnectAtStartup(enabled,true),"one-launch preference suppression");
                            }
                            string directory=Path.GetDirectoryName(Path.GetFullPath(args[0]));
                            await Program.CheckOnlineMainWindowFixture(id,FixtureCard,Path.Combine(directory,"offline-mode"));
                            await CheckAutomaticLeaseRuntime(owner,id,directory);
                            Console.WriteLine("PASS full desktop window, startup preference matrix, manual connection admission fence and saved authorization lifecycle");
                            result=0;
                            return;
                        }
                        if(trialOnly)
                        {
                            using(var enrollment=new DesktopLicenseGate(id){FixtureCard=FixtureCard,FixtureRemember=true})
                                Check(await enrollment.VerifyAsync(owner,true)&&enrollment.Allowed,"trial fixture enrollment");
                            await CheckAutomaticLeaseRuntime(owner,id,Path.GetDirectoryName(Path.GetFullPath(args[0])));
                            result=0;
                            return;
                        }
#endif
                        CheckTpmPolicy();
                        await Run(owner,id);
                        await RunLifecycle(owner,id);
                        await RunFirstUseExport(owner);
                        await RunMissingEnrollmentWithHistory(owner);
                        await RunEnrollmentFaults(owner);
                        await Program.CheckOnlineMainWindowFixture(id,FixtureCard,
                            Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0])),"offline-mode"));
                        await CheckOfflineRecovery(owner,id,Path.GetDirectoryName(Path.GetFullPath(args[0])));
                        CheckAutomaticLeaseStore(id);
                        await CheckAutomaticLeaseRuntime(owner,id,Path.GetDirectoryName(Path.GetFullPath(args[0])));
                        result=0;
                    }
                    catch(Exception ex){Console.Error.WriteLine(ex.GetType().Name+": "+ex.Message);}
                    finally{owner.Close();}
                };
                Application.Run(owner);
            }
#if CHEZHI_AUTHORIZATION_ONLY_TRIAL
            if(trialOnly||fullWindow)return result;
#endif
            if(result==0)Console.WriteLine("PASS actual desktop modal first enrollment, explicit confirmation/cancel/decline, duplicate enrollment rejection, real DLL/CNG/TLS, verified DPAPI save, invalidate, renew, denial, reload, forget and manual recovery");
            return result;
        }
        catch(Exception ex){Console.Error.WriteLine(ex.GetType().Name+": "+ex.Message);return 1;}
        finally{Cleanup(id);}
    }
}
#endif
