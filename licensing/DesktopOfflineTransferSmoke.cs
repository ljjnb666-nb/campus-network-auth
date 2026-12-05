// Hosted fixture: actual CNG, Ed25519/Go DLL and CurrentUser DPAPI. No service or access changes.
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Chezhi.Licensing;
using Microsoft.Win32;

internal static class DesktopOfflineTransferSmoke
{
    private static void Require(bool ok,string name){if(!ok)throw new Exception(name);}
    private static bool EqualDigest(byte[] value,byte edge)
    {
        if(value==null||value.Length!=32||value[0]!=edge||value[31]!=edge)return false;
        for(int i=1;i<31;i++)if(value[i]!=0)return false;
        return true;
    }
    private static void Reject(Action action,string label)
    {
        try{action();}catch(InvalidOperationException){return;}catch(InvalidDataException){return;}catch(IOException){return;}
        catch(CryptographicException){return;}throw new Exception(label);
    }
    private static byte[] SavedRecord(OfflineLicenseStore store)
    {
        using(var key=Registry.CurrentUser.OpenSubKey(store.FixturePath))
            return (byte[])key.GetValue("State");
    }
    private static int Main(string[] args)
    {
        try
        {
            Require(args.Length==3,"arguments");
            string mode=args[0],dir=args[1],dll=args[2];
            byte[] scope=new byte[32],digest;scope[0]=1;
            using(var sha=SHA256.Create())using(var input=File.OpenRead(dll))digest=sha.ComputeHash(input);
            string request=Path.Combine(dir,"request.czrequest"),grant=Path.Combine(dir,"grant.bin"),
                slotFile=Path.Combine(dir,"slot.bin"),fpFile=Path.Combine(dir,"fingerprint.bin");
            if(mode=="request")
            {
                Guid id=Guid.NewGuid();
                using(var key=WindowsDeviceKey.Enroll(id,DeviceKeyPolicy.Software))
                {
                    File.WriteAllBytes(slotFile,id.ToByteArray());File.WriteAllBytes(fpFile,key.Fingerprint);
                    byte[] placeholder=new byte[32];placeholder[0]=1;
                    var sdk=new NativeLicenseClient(dll,digest,"https://offline-fixture.invalid",scope,placeholder);
                    var store=OfflineLicenseStore.Fixture(id,key.Fingerprint,scope);
                    Require(store.VerifyStored(sdk,key)==null,"empty record");
                    store.Export(sdk,key,request);
                    Reject(delegate{store.Export(sdk,key,request);},"export overwrote existing request");
                    string hex=File.ReadAllText(request);
                    Require(hex.Length==468,"request format");
                    byte[] raw=new byte[234];
                    for(int i=0;i<raw.Length;i++)raw[i]=Convert.ToByte(hex.Substring(i*2,2),16);
                    File.WriteAllBytes(Path.Combine(dir,"request.bin"),raw);
                }
                return 0;
            }
            Guid slot=new Guid(File.ReadAllBytes(slotFile));
            byte[] fp=File.ReadAllBytes(fpFile);
            var reopened=OfflineLicenseStore.Fixture(slot,fp,scope);
            if(mode=="cleanup")
            {
                Registry.CurrentUser.DeleteSubKey(reopened.FixturePath,false);
                using(WindowsDeviceKey.Open(slot,DeviceKeyPolicy.Software,fp)){}
                using(var key=CngKey.Open("CheZhiTech.License.v1."+slot.ToString("N"),CngProvider.MicrosoftSoftwareKeyStorageProvider))key.Delete();
                return 0;
            }
            var trusted=new NativeLicenseClient(dll,digest,"https://offline-fixture.invalid",scope,File.ReadAllBytes(Path.Combine(dir,"trust.bin")));
            using(var key=WindowsDeviceKey.Open(slot,DeviceKeyPolicy.Software,fp))
            {
                if(mode=="import")
                {
                    byte[] changed=File.ReadAllBytes(grant);changed[changed.Length-1]^=1;
                    string tampered=Path.Combine(dir,"tampered.czlicense");File.WriteAllBytes(tampered,changed);
                    Reject(delegate{reopened.Import(trusted,key,tampered);},"tampered grant accepted");
                    Require(reopened.VerifyStored(trusted,key)==null,"tampering wrote state");
                    Require(reopened.Import(trusted,key,grant).Revision==2,"signed import");
                    Reject(delegate{reopened.Import(trusted,key,grant);},"consumed nonce accepted twice");
                }
                else if(mode=="denied")
                {
                    bool denied=false;
                    try{reopened.VerifyStored(trusted,key);}
                    catch(InvalidDataException e){denied=e.Message=="Offline authorization was denied online.";}
                    Require(denied,"denial did not survive process restart");
                    denied=false;
                    try{bool repeat;reopened.ImportOrVerifySaved(trusted,key,grant,out repeat);}
                    catch(InvalidDataException e){denied=e.Message=="Offline authorization was denied online.";}
                    Require(denied,"repeat import bypassed durable denial");
                    byte[] cardHash=new byte[32];cardHash[0]=1;cardHash[31]=1;
                    denied=false;
                    try{reopened.VerifyStoredForRevalidation(trusted,key,cardHash);}
                    catch(InvalidDataException e){denied=e.Message=="Offline authorization was denied online.";}
                    Require(denied,"same-license verification ignored durable denial");
                }
                else
                {
                    Require(mode=="reopen","unknown mode");
                    Require(reopened.VerifyStored(trusted,key).Revision==2,"DPAPI restart verification");
                    bool alreadyImported;
                    Require(reopened.ImportOrVerifySaved(trusted,key,grant,out alreadyImported).Revision==2&&alreadyImported,
                        "repeat import did not verify the existing grant");
                    reopened.FixtureUnixNow=(DateTime.UtcNow.Ticks-621355968000000000L)/TimeSpan.TicksPerSecond;
                    string nextRequest=Path.Combine(dir,"next.czrequest");
                    reopened.Export(trusted,key,nextRequest);
                    byte[] saved=SavedRecord(reopened);
                    Require(reopened.ImportOrVerifySaved(trusted,key,grant,out alreadyImported).Revision==2&&alreadyImported,
                        "repeat import with a newer pending request failed");
                    Require(saved.SequenceEqual(SavedRecord(reopened)),"repeat import rewrote the pending request or grant");
                    string tampered=Path.Combine(dir,"tampered.czlicense");
                    Reject(delegate{bool repeat;reopened.ImportOrVerifySaved(trusted,key,tampered,out repeat);},
                        "a different grant bypassed verification");
                    Require(saved.SequenceEqual(SavedRecord(reopened)),"rejected file rewrote the pending request or grant");
                    // The fixture grant carries a synthetic 12-byte ID, not a real card secret.
                    byte[] cardHash=new byte[32];cardHash[0]=1;cardHash[31]=1;
                    Require(reopened.VerifyStoredForRevalidation(trusted,key,cardHash).Revision==2,"stored same-license correlation");
                    byte[] wrongCard=(byte[])cardHash.Clone();wrongCard[0]^=1;
                    Reject(delegate{reopened.VerifyStoredForRevalidation(trusted,key,wrongCard);},"other card accepted for revalidation");
                    Require(reopened.VerifyStoredForRevalidation(trusted,key,cardHash).Revision==2,"card mismatch modified stored grant");
                    Require(EqualDigest(cardHash,1),"caller card digest modified");
                    byte[] differentScope=(byte[])scope.Clone();differentScope[0]^=1;
                    var foreign=OfflineLicenseStore.Fixture(slot,fp,differentScope);
                    Reject(delegate{foreign.VerifyStored(trusted,key);},"foreign scope opened DPAPI record");
                    // Simulate a later observation with a failed signature verification.
                    // Reopen the store to prove that the checkpoint survives restart.
                    long future=(DateTime.UtcNow.Ticks-621355968000000000L)/TimeSpan.TicksPerSecond+600;
                    reopened.FixtureUnixNow=future;
                    byte[] wrongTrust=File.ReadAllBytes(Path.Combine(dir,"trust.bin"));
                    wrongTrust[0]^=1;
                    var untrusted=new NativeLicenseClient(dll,digest,"https://offline-fixture.invalid",scope,wrongTrust);
                    bool signatureRejected=false;
                    try{reopened.VerifyStored(untrusted,key);}
                    catch(InvalidDataException){signatureRejected=true;}
                    Require(signatureRejected,"wrong signing key accepted");
                    var afterFailure=OfflineLicenseStore.Fixture(slot,fp,scope);
                    afterFailure.FixtureUnixNow=future-1;
                    bool rollbackRejected=false;
                    try{afterFailure.VerifyStored(trusted,key);}
                    catch(InvalidOperationException e){rollbackRejected=e.Message=="Windows time moved backwards.";}
                    Require(rollbackRejected,"failed verification lost persistent time checkpoint");
                    afterFailure.FixtureUnixNow=future;
                    Require(afterFailure.VerifyStored(trusted,key).Revision==2,"failed verification changed grant");
                    OfflineLicenseStore.RevalidationCheckpoint firstAttempt;
                    Require(afterFailure.BeginRevalidation(trusted,key,cardHash,out firstAttempt,forDispatch:true).Revision==2,
                        "could not persist first attempt");
                    var afterInterruption=OfflineLicenseStore.Fixture(slot,fp,scope);
                    afterInterruption.FixtureUnixNow=future;
                    Reject(delegate{afterInterruption.VerifyStored(trusted,key);},"unresolved attempt allowed offline proof");
                    OfflineLicenseStore.RevalidationCheckpoint recoveryAttempt;
                    Require(afterInterruption.BeginRevalidation(trusted,key,cardHash,out recoveryAttempt,forDispatch:true).Revision==2,
                        "could not retry unresolved attempt");
                    Require(!afterFailure.RecordOnlineOutcome(firstAttempt,LicenseStatus.Ok),"stale attempt cleared newer fence");
                    Require(!afterInterruption.RecordOnlineOutcome(recoveryAttempt,LicenseStatus.Unavailable),
                        "unavailable service cleared inherited fence");
                    Require(afterInterruption.RecordOnlineOutcome(recoveryAttempt,LicenseStatus.Ok),"verified result did not clear fence");
                    Require(afterFailure.VerifyStored(trusted,key).Revision==2,"verified result did not restore offline verification");
                    Require(afterFailure.BeginRevalidation(trusted,key,cardHash,out firstAttempt,forDispatch:true).Revision==2,
                        "could not begin fresh attempt");
                    Require(afterFailure.RecordOnlineOutcome(firstAttempt,LicenseStatus.RetryLater),
                        "rate limit did not release fresh fence");
                    OfflineLicenseStore.RevalidationCheckpoint checkpoint;
                    Require(afterFailure.BeginRevalidation(trusted,key,cardHash,out checkpoint).Revision==2&&checkpoint!=null,"missing verified checkpoint");
                    foreach(LicenseStatus transient in new[]{LicenseStatus.Unavailable,LicenseStatus.RetryLater,LicenseStatus.Cancelled,LicenseStatus.InternalFailure,LicenseStatus.UntrustedResponse,LicenseStatus.Ok})
                        Require(!afterFailure.RecordOnlineOutcome(checkpoint,transient),"non-denial persisted");
                    Require(afterFailure.VerifyStored(trusted,key).Revision==2,"transient failure invalidated stored grant");
                    Require(!foreign.RecordOnlineOutcome(checkpoint,LicenseStatus.Denied),"foreign scope accepted denial checkpoint");
                    Require(!afterFailure.RecordOnlineOutcome(null,LicenseStatus.Denied),"missing checkpoint accepted");
                    byte[] staleGrant=(byte[])checkpoint.GrantDigest.Clone();staleGrant[0]^=1;
                    var stale=new OfflineLicenseStore.RevalidationCheckpoint((byte[])checkpoint.ScopeDigest.Clone(),staleGrant);
                    Require(!afterFailure.RecordOnlineOutcome(stale,LicenseStatus.Denied),"stale grant checkpoint accepted");
                    Require(afterFailure.VerifyStored(trusted,key).Revision==2,"stale denial modified current grant");
                    Require(!afterFailure.RecordOnlineOutcome(checkpoint,LicenseStatus.Denied,1),"rollback denial accepted");
                    Require(afterFailure.RecordOnlineOutcome(checkpoint,LicenseStatus.Denied,5),"signed denial epoch not persisted");
                    Require(afterFailure.RecordOnlineOutcome(checkpoint,LicenseStatus.Denied,5),"denial not idempotent");
                    Require(!afterFailure.RecordOnlineOutcome(checkpoint,LicenseStatus.Denied,4),"stale denial overwrote epoch");
                    var denialReopened=OfflineLicenseStore.Fixture(slot,fp,scope);
                    denialReopened.FixtureUnixNow=future;
                    Require(denialReopened.MinimumOnlineRevision(cardHash)==5,"denial floor lost across reopen");
                    Require(denialReopened.RecordVerifiedDenial(cardHash,8),"newer repeated denial not retained");
                    Require(!denialReopened.RecordVerifiedDenial(cardHash,7),"older repeated denial accepted");
                    // The synthetic original ID is 01 followed by eleven
                    // zero bytes. Flipping bit 0 would create the forbidden
                    // all-zero ID, not a valid different card.
                    byte[] invalid=(byte[])cardHash.Clone();invalid[0]^=1;
                    Require(!denialReopened.RecordVerifiedDenial(invalid,3),"zero card identifier accepted");
                    byte[] other=(byte[])cardHash.Clone();other[0]^=2;
                    Require(denialReopened.MinimumOnlineRevision(other)==0,"different card inherited denial");
                    Require(denialReopened.RecordVerifiedDenial(other,3),"no-grant denial not retained");
                    var floorsReopened=OfflineLicenseStore.Fixture(slot,fp,scope);
                    Require(floorsReopened.MinimumOnlineRevision(cardHash)==8&&floorsReopened.MinimumOnlineRevision(other)==3,
                        "independent denial floors lost after reopening");
                    Reject(delegate{denialReopened.VerifyStored(trusted,key);},"denied grant still accepted");
                    OfflineLicenseStore.RevalidationCheckpoint deniedCheckpoint;
                    Require(denialReopened.BeginRevalidation(trusted,key,cardHash,out deniedCheckpoint,forDispatch:true)==null,
                        "denied lease admitted after reopen");
                }
            }
            Console.WriteLine("DESKTOP_OFFLINE_TRANSFER_"+mode.ToUpperInvariant()+"_PASS");
            return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
