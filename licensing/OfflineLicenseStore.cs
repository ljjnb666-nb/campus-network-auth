#if CHEZHI_LICENSED
using System;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace Chezhi.Licensing
{
    internal enum OfflineGrantState
    {
        Missing, AwaitingGrant, Verified, Expired, ClockError, DifferentCard, Denied, TrustError
    }

    internal sealed class OfflineClockException : InvalidOperationException
    {
        internal OfflineClockException():base("Windows time moved backwards."){}
    }

    // A single DPAPI value and a cross-process lease keep nonce consumption and grant storage
    // together. Restoring an entire old Windows user profile is outside this local boundary.
    internal sealed class OfflineLicenseStore
    {
        private const string Path=@"Software\CheZhiTech\CampusOfflineLicense\v1";
        private const string Value="State";
        private const int RecordLength=1+32+32+12+8+8+271;
        private const int AttemptLength=16;
        private readonly string path, mutex;
        private readonly byte[] entropy;
        private readonly SecurityIdentifier user;
        private static readonly SecurityIdentifier SystemSid=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);

        internal OfflineLicenseStore(byte[] fingerprint,byte[] scope):this(Path,fingerprint,scope){}
#if CHEZHI_LICENSE_UI_TEST
        internal static OfflineLicenseStore Fixture(Guid id,byte[] fingerprint,byte[] scope)
        {
            if(id==Guid.Empty)throw new ArgumentException("fixture");
            return new OfflineLicenseStore(Path+@"-Fixtures\"+id.ToString("N"),fingerprint,scope);
        }
        internal string FixturePath {get{return path;}}
        internal long? FixtureUnixNow;
#endif
        private OfflineLicenseStore(string storagePath,byte[] fingerprint,byte[] scope)
        {
            if(fingerprint==null||fingerprint.Length!=32||scope==null||scope.Length!=32)
                throw new ArgumentException("Invalid offline scope.");
            path=storagePath;
            using(var identity=WindowsIdentity.GetCurrent())user=identity.User;
            if(user==null)throw new SecurityException("Missing Windows user.");
            byte[] domain=Encoding.UTF8.GetBytes("CheZhi.Campus.Offline.v1|"+user.Value+"|"+path);
            entropy=new byte[domain.Length+64];
            Buffer.BlockCopy(domain,0,entropy,0,domain.Length);
            Buffer.BlockCopy(fingerprint,0,entropy,domain.Length,32);
            Buffer.BlockCopy(scope,0,entropy,domain.Length+32,32);
            using(var hash=SHA256.Create())
                mutex=@"Global\CheZhi.Offline."+BitConverter.ToString(hash.ComputeHash(domain)).Replace("-","");
        }

        private void CheckAcl(CommonObjectSecurity acl)
        {
            if(!user.Equals(acl.GetOwner(typeof(SecurityIdentifier)))||!acl.AreAccessRulesProtected)
                throw new SecurityException("Unexpected offline record owner or inherited ACL.");
            foreach(AuthorizationRule rule in acl.GetAccessRules(true,true,typeof(SecurityIdentifier)))
                if(!(rule is AccessRule)||rule.IsInherited||(!user.Equals(rule.IdentityReference)&&!SystemSid.Equals(rule.IdentityReference)))
                    throw new SecurityException("Unexpected offline record ACL.");
        }
        private T Lease<T>(Func<T> action,int milliseconds=5000)
        {
            var acl=new MutexSecurity();acl.SetOwner(user);acl.SetAccessRuleProtection(true,false);
            foreach(var sid in new[]{user,SystemSid})
                acl.AddAccessRule(new MutexAccessRule(sid,MutexRights.FullControl,AccessControlType.Allow));
            bool created,held=false;
            using(var m=new Mutex(false,mutex,out created,acl))
            {
                CheckAcl(m.GetAccessControl());
                try
                {
                    try{held=m.WaitOne(milliseconds);}
                    catch(AbandonedMutexException){held=true;}
                    if(!held)throw new IOException("Offline authorization store busy.");
                    return action();
                }
                finally{if(held)m.ReleaseMutex();}
            }
        }
        private static bool Zero(byte[] value)
        {foreach(byte b in value)if(b!=0)return false;return true;}
        private static bool Equal(byte[] a,byte[] b)
        {
            if(a.Length!=b.Length)return false;
            int diff=0;for(int i=0;i<a.Length;i++)diff|=a[i]^b[i];return diff==0;
        }
        private sealed class Record
        {
            internal byte[] Pending=new byte[32],Consumed=new byte[32],License=new byte[12],Grant=new byte[271];
            internal ulong Revision;
            internal long ObservedAt;
            internal bool Denied,Version2;
            internal byte[] UnresolvedAttempt=new byte[AttemptLength];
        }
        private Record Read(string name=Value)
        {
            using(var key=Registry.CurrentUser.OpenSubKey(path))
            {
                if(key==null)return new Record();
                CheckAcl(key.GetAccessControl());
                object value=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
                if(value==null)return new Record();
                byte[] cipher=value as byte[];
                if(cipher==null||cipher.Length==0||cipher.Length>4096||key.GetValueKind(name)!=RegistryValueKind.Binary)
                    throw new InvalidDataException("Malformed offline record.");
                byte[] raw=ProtectedData.Unprotect(cipher,entropy,DataProtectionScope.CurrentUser);
                try
                {
                    bool v1=raw.Length==RecordLength&&raw[0]==1;
                    bool v2=raw.Length==RecordLength+1&&raw[0]==2&&raw[RecordLength]<=1;
                    bool v3=raw.Length==RecordLength+1+AttemptLength&&raw[0]==3&&raw[RecordLength]==0;
                    if(!v1&&!v2&&!v3)throw new InvalidDataException("Offline record version.");
                    var record=new Record{Version2=v2,Denied=v2&&raw[RecordLength]==1};
                    if(v3)Buffer.BlockCopy(raw,RecordLength+1,record.UnresolvedAttempt,0,AttemptLength);
                    Buffer.BlockCopy(raw,1,record.Pending,0,32);Buffer.BlockCopy(raw,33,record.Consumed,0,32);
                    Buffer.BlockCopy(raw,65,record.License,0,12);Buffer.BlockCopy(raw,93,record.Grant,0,271);
                    record.Revision=BitConverter.ToUInt64(raw,77);record.ObservedAt=BitConverter.ToInt64(raw,85);
                    bool empty=record.Revision==0;
                    if(record.Revision>(ulong)Int64.MaxValue||empty!=Zero(record.License)||
                        empty!=Zero(record.Consumed)||empty!=Zero(record.Grant)||
                        (empty?record.ObservedAt!=0||record.Denied:record.ObservedAt<=0)||
                        (v3&&(empty||Zero(record.UnresolvedAttempt)))||
                        (!Zero(record.Pending)&&Equal(record.Pending,record.Consumed)))
                        throw new InvalidDataException("Invalid offline checkpoint.");
                    return record;
                }
                finally{Array.Clear(raw,0,raw.Length);}
            }
        }
        private void Write(Record value,string name=Value)
        {
            bool v2=value.Version2||value.Denied;
            bool v3=!Zero(value.UnresolvedAttempt);
            byte[] raw=new byte[RecordLength+(v3?1+AttemptLength:v2?1:0)];
            raw[0]=(byte)(v3?3:v2?2:1);
            if(v3)Buffer.BlockCopy(value.UnresolvedAttempt,0,raw,RecordLength+1,AttemptLength);
            else if(v2)raw[RecordLength]=(byte)(value.Denied?1:0);
            Buffer.BlockCopy(value.Pending,0,raw,1,32);Buffer.BlockCopy(value.Consumed,0,raw,33,32);
            Buffer.BlockCopy(value.License,0,raw,65,12);Buffer.BlockCopy(BitConverter.GetBytes(value.Revision),0,raw,77,8);
            Buffer.BlockCopy(BitConverter.GetBytes(value.ObservedAt),0,raw,85,8);Buffer.BlockCopy(value.Grant,0,raw,93,271);
            byte[] cipher;
            try{cipher=ProtectedData.Protect(raw,entropy,DataProtectionScope.CurrentUser);}
            finally{Array.Clear(raw,0,raw.Length);}
            var acl=new RegistrySecurity();acl.SetOwner(user);acl.SetAccessRuleProtection(true,false);
            foreach(var sid in new[]{user,SystemSid})acl.AddAccessRule(new RegistryAccessRule(sid,
                RegistryRights.FullControl,InheritanceFlags.ContainerInherit,PropagationFlags.None,AccessControlType.Allow));
            using(var key=Registry.CurrentUser.CreateSubKey(path,RegistryKeyPermissionCheck.ReadWriteSubTree,acl))
            {
                if(key==null)throw new IOException("Offline store unavailable.");
                CheckAcl(key.GetAccessControl());key.SetValue(name,cipher,RegistryValueKind.Binary);key.Flush();
                byte[] read=key.GetValue(name) as byte[];
                if(read==null||!Equal(read,cipher))throw new IOException("Offline record write not confirmed.");
            }
        }

        private static string HistoryName(byte[] license)
        {
            return "Previous-"+BitConverter.ToString(license).Replace("-","");
        }

        // CreateNew makes file export non-destructive. The checkpoint is written
        // before any request bytes leave the process. Failed exports can be regenerated.
        internal void Export(NativeLicenseClient sdk,WindowsDeviceKey key,string file)
        {
            Lease(delegate{
                Record state=Read();
                byte[] request,nonce;
                if(sdk.CreateOfflineRequest(key,out request,out nonce)!=LicenseStatus.Ok||Equal(nonce,state.Consumed))
                    throw new InvalidOperationException("Could not generate signed offline request.");
                state.Pending=nonce;
                using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    // The owner preview currently expects lowercase hex.
                    byte[] transfer=Encoding.ASCII.GetBytes(BitConverter.ToString(request).Replace("-","").ToLowerInvariant());
                    Write(state);output.Write(transfer,0,transfer.Length);output.Flush(true);
                }
                return true;
            });
        }
        internal LicenseMetadata Import(NativeLicenseClient sdk,WindowsDeviceKey key,string file)
        {
            byte[] raw=new byte[271];
            using(var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if(stream.Length!=raw.Length)throw new InvalidDataException("Wrong offline grant length.");
                int offset=0;
                while(offset<raw.Length)
                {
                    int count=stream.Read(raw,offset,raw.Length-offset);
                    if(count==0)throw new EndOfStreamException();
                    offset+=count;
                }
                if(stream.ReadByte()!=-1)throw new InvalidDataException("Unexpected trailing data.");
            }
            return Lease(delegate{
                Record state=Read();
                if(Zero(state.Pending))throw new InvalidOperationException("No pending offline request.");
                long now=ObserveTime(state);
                byte[] id;LicenseMetadata claim;
                if(sdk.CheckOfflineGrant(raw,new byte[12],state.Pending,0,key,out id,out claim)!=LicenseStatus.Ok)
                    throw new InvalidDataException("Offline grant was not verified.");
                bool changingCard=state.Revision!=0&&!Equal(state.License,id);
                Record history=Equal(state.License,id)?state:Read(HistoryName(id));
                if(history.Revision!=0&&(!Equal(history.License,id)||now<history.ObservedAt||
                    Equal(history.Consumed,state.Pending)||claim.Revision<history.Revision))
                    throw new InvalidDataException("Offline grant does not match the last verified checkpoint for this card.");
                // A denied grant cannot be revived by reimporting the same revision.
                if((history.Denied||!Zero(history.UnresolvedAttempt))&&claim.Revision<=history.Revision)
                    throw new InvalidDataException("Restricted offline revision requires newer signed grant.");
                if(changingCard)
                {
                    // The active value remains authoritative until its replacement
                    // is written. Losing power after the copy keeps the old grant.
                    byte[] pending=state.Pending;
                    state.Pending=new byte[32];
                    Write(state,HistoryName(state.License));
                    state.Pending=pending;
                }
                state.Denied=false;
                state.UnresolvedAttempt=new byte[AttemptLength];
                state.Consumed=state.Pending;state.Pending=new byte[32];
                state.License=id;state.Revision=claim.Revision;state.ObservedAt=now;state.Grant=raw;
                Write(state);
                return claim;
            });
        }
        internal LicenseMetadata VerifyStored(NativeLicenseClient sdk,WindowsDeviceKey key)
        {
            return Lease(delegate{
                Record state=Read();
                if(state.Revision==0)return null;
                RejectDenied(state);
                if(!Zero(state.UnresolvedAttempt))
                    throw new InvalidDataException("Offline authorization has an unresolved online verification.");
                ObserveTime(state);
                byte[] id;LicenseMetadata claim;
                if(sdk.CheckOfflineGrant(state.Grant,state.License,state.Consumed,state.Revision,key,out id,out claim)!=LicenseStatus.Ok)
                    throw new InvalidDataException("Stored offline grant was not verified.");
                return claim;
            });
        }
        // Correlate a saved grant with a locally obtained V2 card digest.
        // This is a read/verification operation, not an admission decision.
        // Do not persist the digest or replace the stored license on mismatch.
        internal LicenseMetadata VerifyStoredForRevalidation(NativeLicenseClient sdk,WindowsDeviceKey key,byte[] cardHash)
        {
            RevalidationCheckpoint checkpoint;
            return BeginRevalidation(sdk,key,cardHash,out checkpoint);
        }
        // Opaque snapshot ties an online result to the verified local record.
        // The caller must serialize online attempts and discard stale results.
        internal sealed class RevalidationCheckpoint
        {
            internal readonly byte[] ScopeDigest,GrantDigest,Attempt;
            internal readonly bool NeedsConfirmedResult;
            internal RevalidationCheckpoint(byte[] scope,byte[] grant,byte[] attempt=null,bool needsConfirmedResult=false)
            {ScopeDigest=scope;GrantDigest=grant;Attempt=attempt;NeedsConfirmedResult=needsConfirmedResult;}
        }
        private static byte[] Digest(byte[] bytes)
        {using(var sha=SHA256.Create())return sha.ComputeHash(bytes);}
        internal bool IsCurrentForAdmission(RevalidationCheckpoint checkpoint,long now)
        {
            return Lease(delegate{
                Record state=Read();
                return state.Revision>0&&!state.Denied&&Zero(state.UnresolvedAttempt)&&
                    now>=state.ObservedAt&&Equal(checkpoint.ScopeDigest,Digest(entropy))&&
                    Equal(checkpoint.GrantDigest,Digest(state.Grant));
            },0);
        }
        private static void RejectDenied(Record state)
        {
            if(state.Denied)throw new InvalidDataException("Offline authorization was denied online.");
        }
        internal LicenseMetadata BeginRevalidation(NativeLicenseClient sdk,WindowsDeviceKey key,byte[] cardHash,
            out RevalidationCheckpoint checkpoint,bool forDispatch=false)
        {
            OfflineGrantState ignored;
            return BeginRevalidation(sdk,key,cardHash,out checkpoint,out ignored,forDispatch);
        }

        internal LicenseMetadata BeginRevalidation(NativeLicenseClient sdk,WindowsDeviceKey key,byte[] cardHash,
            out RevalidationCheckpoint checkpoint,out OfflineGrantState grantState,bool forDispatch)
        {
            checkpoint=null;
            grantState=OfflineGrantState.Missing;
            if(cardHash==null||cardHash.Length!=32||Zero(cardHash))
                throw new ArgumentException("Invalid card digest.");
            byte[] digest=(byte[])cardHash.Clone();
            try
            {
                RevalidationCheckpoint verified=null;
                OfflineGrantState observed=OfflineGrantState.Missing;
                LicenseMetadata result=Lease(delegate{
                    Record state=Read();
                    if(state.Revision==0)
                    {
                        if(!Zero(state.Pending))observed=OfflineGrantState.AwaitingGrant;
                        return null;
                    }
                    if(forDispatch)
                    {
                        byte[] cardId=new byte[state.License.Length];
                        Buffer.BlockCopy(digest,0,cardId,0,cardId.Length);
                        if(!Equal(cardId,state.License)){observed=OfflineGrantState.DifferentCard;return null;}
                        if(state.Denied){observed=OfflineGrantState.Denied;return null;}
                    }
                    RejectDenied(state);
                    if(!forDispatch&&!Zero(state.UnresolvedAttempt))
                        throw new InvalidDataException("Offline authorization has an unresolved online verification.");
                    ObserveTime(state);
                    byte[] id;LicenseMetadata claim;
                    LicenseStatus status=sdk.CheckOfflineGrantForRevalidation(
                        state.Grant,state.License,state.Consumed,state.Revision,key,digest,out id,out claim);
                    if(status!=LicenseStatus.Ok)
                    {
                        observed=status==LicenseStatus.OfflineGrantExpired?OfflineGrantState.Expired:
                            status==LicenseStatus.OfflineGrantClock?OfflineGrantState.ClockError:OfflineGrantState.TrustError;
                        if(forDispatch)return null;
                        throw new InvalidDataException("Stored grant and card were not verified.");
                    }
                    if(forDispatch)
                    {
                        bool needsConfirmedResult=!Zero(state.UnresolvedAttempt);
                        byte[] attempt=Guid.NewGuid().ToByteArray();
                        state.UnresolvedAttempt=attempt;
                        Write(state);
                        verified=new RevalidationCheckpoint(Digest(entropy),Digest(state.Grant),attempt,needsConfirmedResult);
                    }
                    else verified=new RevalidationCheckpoint(Digest(entropy),Digest(state.Grant));
                    observed=OfflineGrantState.Verified;
                    return claim;
                });
                checkpoint=verified;
                grantState=observed;
                return result;
            }
            finally{Array.Clear(digest,0,digest.Length);}
        }
        // A fence inherited from an interrupted attempt needs a confirmed
        // online result. A transient failure can release only a fresh fence.
        internal bool RecordOnlineOutcome(RevalidationCheckpoint checkpoint,LicenseStatus status)
        {
            if(checkpoint==null||
                !Equal(checkpoint.ScopeDigest,Digest(entropy)))return false;
            bool confirmed=status==LicenseStatus.Ok||status==LicenseStatus.Denied;
            bool noDecision=status==LicenseStatus.Unavailable||status==LicenseStatus.RetryLater||
                status==LicenseStatus.Cancelled;
            if(checkpoint.Attempt==null?status!=LicenseStatus.Denied:
                !confirmed&&(!noDecision||checkpoint.NeedsConfirmedResult))return false;
            return Lease(delegate{
                Record state=Read();
                if(state.Revision==0||!Equal(checkpoint.GrantDigest,Digest(state.Grant)))return false;
                if(checkpoint.Attempt==null)
                {
                    if(!Zero(state.UnresolvedAttempt))return false;
                    if(state.Denied)return true;
                }
                else if(!Equal(state.UnresolvedAttempt,checkpoint.Attempt))return false;
                state.Denied=status==LicenseStatus.Denied;
                state.UnresolvedAttempt=new byte[AttemptLength];
                state.Version2=true;
                Write(state);
                return true;
            });
        }
        // Persist the high-water mark before checking a previously imported grant.
        // A failed signature/expiry check must not allow a later clock rollback.
        // This deliberately fails closed on a forward clock jump; restoring a
        // whole user profile remains outside the local protection boundary.
        private long ObserveTime(Record state)
        {
            long now=UnixNow();
            if(now<=0||now<state.ObservedAt)throw new OfflineClockException();
            if(state.Revision!=0&&now>state.ObservedAt){state.ObservedAt=now;Write(state);}
            return now;
        }
        private long UnixNow()
        {
#if CHEZHI_LICENSE_UI_TEST
            if(FixtureUnixNow.HasValue)return FixtureUnixNow.Value;
#endif
            return (DateTime.UtcNow.Ticks-621355968000000000L)/TimeSpan.TicksPerSecond;
        }
    }
}
#endif
