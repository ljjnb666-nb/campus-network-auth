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

    internal sealed class OfflineStoreBusyException : IOException
    {
        internal OfflineStoreBusyException():base("Offline authorization store busy."){}
    }

    // A single DPAPI value and a cross-process lease keep nonce consumption and grant storage
    // together. Restoring an entire old Windows user profile is outside this local boundary.
    internal sealed class OfflineLicenseStore
    {
#if CHEZHI_PUBLIC_FIRST_INSTALL
        private const string Path=@"Software\CheZhiTech\CampusPublic\CampusOfflineLicense\v1";
#else
        private const string Path=@"Software\CheZhiTech\CampusOfflineLicense\v1";
#endif
        private const string Value="State";
        private const int RecordLength=1+32+32+12+8+8+271;
        private const int AttemptLength=16;
        private readonly string path, mutex;
        private readonly byte[] entropy;
        private readonly SecurityIdentifier user;
        private static readonly SecurityIdentifier SystemSid=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);

        internal OfflineLicenseStore(byte[] fingerprint,byte[] scope,bool deploymentScoped=false)
            :this(DeviceEnrollment.DeploymentPath(Path,deploymentScoped?scope:null),fingerprint,scope){}
#if CHEZHI_LICENSE_UI_TEST
        internal static OfflineLicenseStore Fixture(Guid id,byte[] fingerprint,byte[] scope)
        {
            if(id==Guid.Empty)throw new ArgumentException("fixture");
            return new OfflineLicenseStore(Path+@"-Fixtures\"+id.ToString("N"),fingerprint,scope);
        }
        internal string FixturePath {get{return path;}}
        internal long? FixtureUnixNow;
        internal void FixtureWhileLeaseHeld(Action action) {Lease(delegate{action();return true;});}
#endif
        internal static bool MayHaveHistory(Guid fixture,byte[] deploymentScope=null)
        {
            string location=DeviceEnrollment.DeploymentPath(Path,deploymentScope);
#if CHEZHI_LICENSE_UI_TEST
            if(fixture==Guid.Empty)throw new ArgumentException("fixture");
            location+=@"-Fixtures\"+fixture.ToString("N");
#endif
            using(RegistryKey k=Registry.CurrentUser.OpenSubKey(location))return k!=null;
        }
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
                    if(!held)throw new OfflineStoreBusyException();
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
            internal ulong Revision,DenialRevision;
            internal long ObservedAt;
            internal bool Denied,Version2;
            internal byte[] UnresolvedAttempt=new byte[AttemptLength];
            internal byte[] AutoNonce=new byte[32],AutoCard=new byte[32];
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
                    bool v4=raw.Length==RecordLength+1+AttemptLength+64&&raw[0]==4&&raw[RecordLength]<=1;
                    bool v5=raw.Length==RecordLength+1+AttemptLength+64+8&&raw[0]==5&&raw[RecordLength]==1;
                    if(!v1&&!v2&&!v3&&!v4&&!v5)throw new InvalidDataException("Offline record version.");
                    var record=new Record{Version2=v2||v4||v5,Denied=(v2||v4||v5)&&raw[RecordLength]==1};
                    if(v5)record.DenialRevision=BitConverter.ToUInt64(raw,RecordLength+1+AttemptLength+64);
                    if(v3||v4||v5)Buffer.BlockCopy(raw,RecordLength+1,record.UnresolvedAttempt,0,AttemptLength);
                    if(v4||v5)
                    {
                        Buffer.BlockCopy(raw,RecordLength+1+AttemptLength,record.AutoNonce,0,32);
                        Buffer.BlockCopy(raw,RecordLength+1+AttemptLength+32,record.AutoCard,0,32);
                    }
                    Buffer.BlockCopy(raw,1,record.Pending,0,32);Buffer.BlockCopy(raw,33,record.Consumed,0,32);
                    Buffer.BlockCopy(raw,65,record.License,0,12);Buffer.BlockCopy(raw,93,record.Grant,0,271);
                    record.Revision=BitConverter.ToUInt64(raw,77);record.ObservedAt=BitConverter.ToInt64(raw,85);
                    bool empty=record.Revision==0;
                    if(record.Revision>(ulong)Int64.MaxValue||empty!=Zero(record.License)||
                        empty!=Zero(record.Consumed)||empty!=Zero(record.Grant)||
                        (empty?record.ObservedAt!=0||record.Denied:record.ObservedAt<=0)||
                        (v3&&(empty||Zero(record.UnresolvedAttempt)))||
                        ((v4||v5)&&(Zero(record.AutoNonce)!=Zero(record.AutoCard)||
                            (!Zero(record.AutoNonce)&&(Equal(record.AutoNonce,record.Consumed)||Equal(record.AutoNonce,record.Pending)))||
                            (record.Denied||empty)&&!Zero(record.UnresolvedAttempt)))||
                        (v4&&Zero(record.AutoNonce))||
                        (v5&&(empty||record.DenialRevision==0||record.DenialRevision<record.Revision||
                            record.DenialRevision>(ulong)Int64.MaxValue))||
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
            bool v4=!Zero(value.AutoNonce);
            bool v5=value.DenialRevision!=0;
            if(v5&&(!value.Denied||value.Revision==0||value.DenialRevision<value.Revision||
                value.DenialRevision>(ulong)Int64.MaxValue||v3))
                throw new InvalidDataException("Invalid signed denial checkpoint.");
            byte[] raw=new byte[RecordLength+(v5?1+AttemptLength+64+8:v4?1+AttemptLength+64:v3?1+AttemptLength:v2?1:0)];
            raw[0]=(byte)(v5?5:v4?4:v3?3:v2?2:1);
            if(v4||v5)
            {
                raw[RecordLength]=(byte)(value.Denied?1:0);
                Buffer.BlockCopy(value.UnresolvedAttempt,0,raw,RecordLength+1,AttemptLength);
                Buffer.BlockCopy(value.AutoNonce,0,raw,RecordLength+1+AttemptLength,32);
                Buffer.BlockCopy(value.AutoCard,0,raw,RecordLength+1+AttemptLength+32,32);
                if(v5)Buffer.BlockCopy(BitConverter.GetBytes(value.DenialRevision),0,raw,RecordLength+1+AttemptLength+64,8);
            }
            else if(v3)Buffer.BlockCopy(value.UnresolvedAttempt,0,raw,RecordLength+1,AttemptLength);
            else if(v2)raw[RecordLength]=(byte)(value.Denied?1:0);
            Buffer.BlockCopy(value.Pending,0,raw,1,32);Buffer.BlockCopy(value.Consumed,0,raw,33,32);
            Buffer.BlockCopy(value.License,0,raw,65,12);Buffer.BlockCopy(BitConverter.GetBytes(value.Revision),0,raw,77,8);
            Buffer.BlockCopy(BitConverter.GetBytes(value.ObservedAt),0,raw,85,8);Buffer.BlockCopy(value.Grant,0,raw,93,271);
            WriteProtected(raw,name);
        }
        private void WriteProtected(byte[] raw,string name)
        {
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

        // Independent card-scoped floor also exists when no grant was ever
        // issued. The card identifier is authenticated inside the DPAPI value;
        // a value copied to a different card's name fails closed.
        private static string FloorName(byte[] id){return "Denial-"+BitConverter.ToString(id).Replace("-","");}
        private ulong ReadFloor(byte[] id)
        {
            using(var key=Registry.CurrentUser.OpenSubKey(path))
            {
                if(key==null)return 0;
                CheckAcl(key.GetAccessControl());
                string name=FloorName(id);
                object value=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
                if(value==null)return 0;
                byte[] cipher=value as byte[];
                if(cipher==null||cipher.Length==0||cipher.Length>4096||key.GetValueKind(name)!=RegistryValueKind.Binary)
                    throw new InvalidDataException("Malformed denial floor.");
                byte[] raw=ProtectedData.Unprotect(cipher,entropy,DataProtectionScope.CurrentUser);
                try
                {
                    if(raw.Length!=21||raw[0]!=1)throw new InvalidDataException("Denial floor version.");
                    byte[] saved=new byte[12];Buffer.BlockCopy(raw,1,saved,0,12);
                    ulong revision=BitConverter.ToUInt64(raw,13);
                    if(!Equal(saved,id)||revision==0||revision>(ulong)Int64.MaxValue)
                        throw new InvalidDataException("Invalid denial floor.");
                    return revision;
                }
                finally{Array.Clear(raw,0,raw.Length);}
            }
        }
        // Caller holds the cross-process lease. A stale negative must never
        // replace a higher authenticated revision. Equal is idempotent.
        private bool RaiseFloor(byte[] id,ulong revision,Record current)
        {
            if(revision==0||revision>(ulong)Int64.MaxValue||Zero(id))return false;
            Record history=Equal(current.License,id)?current:Read(HistoryName(id));
            if(history.Revision!=0&&!Equal(history.License,id))throw new InvalidDataException("Invalid card history.");
            ulong floor=ReadFloor(id);
            if(revision<Math.Max(floor,Math.Max(history.Revision,history.DenialRevision)))return false;
            if(revision==floor)return true;
            byte[] raw=new byte[21];raw[0]=1;Buffer.BlockCopy(id,0,raw,1,12);
            Buffer.BlockCopy(BitConverter.GetBytes(revision),0,raw,13,8);
            WriteProtected(raw,FloorName(id));
            return true;
        }
        internal bool RecordVerifiedDenial(byte[] cardHash,ulong revision)
        {
            if(cardHash==null||cardHash.Length!=32||Zero(cardHash))return false;
            byte[] id=CardId(cardHash);
            return Lease(delegate{return RaiseFloor(id,revision,Read());});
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
                ClearAutomatic(state); // manual export supersedes pending automatic exchange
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
            bool ignored;
            return ImportCore(sdk,key,file,false,out ignored);
        }

        // Exact repeats can report the status of the active grant. They do not
        // consume a nonce, replace a grant, or clear a newer pending request.
        internal LicenseMetadata ImportOrVerifySaved(NativeLicenseClient sdk,WindowsDeviceKey key,string file,out bool alreadyImported)
        {
            return ImportCore(sdk,key,file,true,out alreadyImported);
        }

        private LicenseMetadata ImportCore(NativeLicenseClient sdk,WindowsDeviceKey key,string file,bool verifyRepeat,out bool alreadyImported)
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
            bool repeat=false;
            LicenseMetadata result=Lease(delegate{
                Record state=Read();
                if(verifyRepeat&&state.Revision!=0&&Equal(state.Grant,raw))
                {
                    LicenseMetadata saved=VerifyStoredGrant(sdk,key,state);
                    repeat=true;
                    return saved;
                }
                if(Zero(state.Pending))throw new InvalidOperationException("No pending offline request.");
                long now=ObserveTime(state);
                byte[] id;LicenseMetadata claim;
                if(sdk.CheckOfflineGrant(raw,new byte[12],state.Pending,0,key,out id,out claim)!=LicenseStatus.Ok)
                    throw new InvalidDataException("Offline grant was not verified.");
                return Promote(state,raw,id,claim,state.Pending,now,false);
            });
            alreadyImported=repeat;
            return result;
        }

        private LicenseMetadata Promote(Record state,byte[] raw,byte[] id,LicenseMetadata claim,byte[] nonce,long now,bool confirmedAutomatic)
        {
                if(claim.Revision<=ReadFloor(id))throw new InvalidDataException("Grant must advance beyond signed denial floor.");
                bool changingCard=state.Revision!=0&&!Equal(state.License,id);
                Record history=Equal(state.License,id)?state:Read(HistoryName(id));
                if(history.Revision!=0&&(!Equal(history.License,id)||now<history.ObservedAt||
                    Equal(history.Consumed,nonce)||claim.Revision<history.Revision))
                    throw new InvalidDataException("Offline grant does not match the last verified checkpoint for this card.");
                // A denied grant cannot be revived by reimporting the same revision.
                if((history.Denied||(!confirmedAutomatic||!Object.ReferenceEquals(history,state))&&!Zero(history.UnresolvedAttempt))&&claim.Revision<=Math.Max(history.Revision,history.DenialRevision))
                    throw new InvalidDataException("Restricted offline revision requires newer signed grant.");
                if(changingCard)
                {
                    // The active value remains authoritative until its replacement
                    // is written. Losing power after the copy keeps the old grant.
                    byte[] pending=state.Pending,autoNonce=state.AutoNonce,autoCard=state.AutoCard;
                    state.Pending=new byte[32];ClearAutomatic(state);
                    Write(state,HistoryName(state.License));
                    state.Pending=pending;state.AutoNonce=autoNonce;state.AutoCard=autoCard;
                }
                state.Denied=false;state.DenialRevision=0;
                state.UnresolvedAttempt=new byte[AttemptLength];
                state.Consumed=nonce;state.Pending=new byte[32];ClearAutomatic(state);
                state.License=id;state.Revision=claim.Revision;state.ObservedAt=now;state.Grant=raw;
                Write(state);
                return claim;
        }

        private static void ClearAutomatic(Record state)
        {
            state.AutoNonce=new byte[32];state.AutoCard=new byte[32];
        }
        private static byte[] CardId(byte[] hash)
        {
            byte[] id=new byte[12];Buffer.BlockCopy(hash,0,id,0,id.Length);return id;
        }

        // A denied grant carries a separate epoch floor: never rewrite its signed revision.
        // A different card has an independent history under the same device/scope.
        internal ulong MinimumOnlineRevision(byte[] cardHash)
        {
            if(cardHash==null||cardHash.Length!=32||Zero(cardHash))throw new ArgumentException("Invalid card digest.");
            byte[] id=CardId(cardHash);
            return Lease(delegate{
                Record state=Read();
                if(!Equal(state.License,id))state=Read(HistoryName(id));
                if(state.Revision!=0&&!Equal(state.License,id))throw new InvalidDataException("Invalid card history.");
                return Math.Max(ReadFloor(id),Math.Max(state.Revision,state.DenialRevision));
            });
        }

        // Persist the request before dispatch; fence same-card admission.
        // An interrupted attempt requires a confirmed online result.
        internal sealed class AutomaticRequest
        {
            internal readonly byte[] Request,Nonce,CardHash,ScopeDigest,GrantDigest,Attempt;
            internal readonly bool Inherited,SameCard;
            internal AutomaticRequest(byte[] request,byte[] nonce,byte[] hash,byte[] scope,byte[] grant,
                byte[] attempt,bool inherited,bool same)
            {
                Request=request;Nonce=(byte[])nonce.Clone();CardHash=(byte[])hash.Clone();
                ScopeDigest=scope;GrantDigest=grant;Attempt=(byte[])attempt.Clone();
                Inherited=inherited;SameCard=same;
            }
        }
        internal AutomaticRequest BeginAutomaticRequest(NativeLicenseClient sdk,WindowsDeviceKey key,byte[] cardHash)
        {
            if(cardHash==null||cardHash.Length!=32||Zero(cardHash))throw new ArgumentException("Invalid card digest.");
            byte[] hash=(byte[])cardHash.Clone();
            return Lease(delegate{
                Record state=Read();ObserveTime(state);
                byte[] request,nonce;
                if(sdk.CreateOfflineRequest(key,out request,out nonce)!=LicenseStatus.Ok||
                    Equal(nonce,state.Consumed)||Equal(nonce,state.Pending)||Equal(nonce,state.AutoNonce))
                    throw new InvalidOperationException("Could not create automatic lease request.");
                bool same=state.Revision!=0&&Equal(state.License,CardId(hash));
                bool inherited=!Zero(state.UnresolvedAttempt);
                if(same&&!state.Denied)state.UnresolvedAttempt=Guid.NewGuid().ToByteArray();
                state.AutoNonce=nonce;state.AutoCard=hash;
                Write(state);
                return new AutomaticRequest(request,nonce,hash,Digest(entropy),Digest(state.Grant),
                    state.UnresolvedAttempt,inherited,same);
            });
        }
        private bool MatchesAutomatic(Record state,AutomaticRequest request)
        {
            return request!=null&&!Zero(state.AutoNonce)&&Equal(request.ScopeDigest,Digest(entropy))&&
                Equal(state.AutoNonce,request.Nonce)&&Equal(state.AutoCard,request.CardHash)&&
                Equal(Digest(state.Grant),request.GrantDigest)&&Equal(state.UnresolvedAttempt,request.Attempt);
        }
        internal LicenseMetadata CommitAutomaticGrant(NativeLicenseClient sdk,WindowsDeviceKey key,
            AutomaticRequest request,LicenseMetadata online,byte[] raw)
        {
            if(request==null||online==null||raw==null||raw.Length!=271)
                throw new ArgumentException("Missing verified lease result.");
            byte[] wire=(byte[])raw.Clone();
            return Lease(delegate{
                Record state=Read();
                if(!MatchesAutomatic(state,request))throw new InvalidDataException("Stale automatic lease result.");
                long now=ObserveTime(state);
                byte[] id,expected=CardId(request.CardHash);LicenseMetadata claim;
                if(!online.IsValid(now)||sdk.CheckOfflineGrantForRevalidation(wire,expected,request.Nonce,
                    online.Revision,key,request.CardHash,out id,out claim)!=LicenseStatus.Ok||
                    claim.Revision!=online.Revision||claim.IssuedAt!=online.IssuedAt||
                    claim.LicenseExpiresAt!=online.LicenseExpiresAt)
                    throw new InvalidDataException("Automatic lease and online result do not match.");
                return Promote(state,wire,id,claim,request.Nonce,now,true);
            });
        }
        internal bool FinishAutomaticFailure(AutomaticRequest request,LicenseStatus status,ulong denialRevision=0)
        {
            if(status==LicenseStatus.Ok||denialRevision>(ulong)Int64.MaxValue||
                (denialRevision!=0&&status!=LicenseStatus.Denied))return false;
            return Lease(delegate{
                Record state=Read();
                if(!MatchesAutomatic(state,request))return false;
                if(denialRevision!=0&&!RaiseFloor(CardId(request.CardHash),denialRevision,state))return false;
                if(request.SameCard)
                {
                    if(status==LicenseStatus.Denied)
                    {
                        if(denialRevision!=0&&denialRevision<Math.Max(state.Revision,state.DenialRevision))return false;
                        state.DenialRevision=Math.Max(state.DenialRevision,denialRevision);
                        state.Denied=true;state.Version2=true;state.UnresolvedAttempt=new byte[AttemptLength];
                    }
                    else if(!request.Inherited&&(status==LicenseStatus.Unavailable||status==LicenseStatus.RetryLater||
                        status==LicenseStatus.Cancelled))
                        state.UnresolvedAttempt=new byte[AttemptLength];
                }
                ClearAutomatic(state);Write(state);return true;
            });
        }
        internal LicenseMetadata VerifyStored(NativeLicenseClient sdk,WindowsDeviceKey key)
        {
            return Lease(delegate{return VerifyStoredGrant(sdk,key,Read());});
        }

        private LicenseMetadata VerifyStoredGrant(NativeLicenseClient sdk,WindowsDeviceKey key,Record state)
        {
            if(state.Revision==0)return null;
            RejectDenied(state);
            if(!Zero(state.UnresolvedAttempt))
                throw new InvalidDataException("Offline authorization has an unresolved online verification.");
            ObserveTime(state);
            byte[] id;LicenseMetadata claim;
            if(sdk.CheckOfflineGrant(state.Grant,state.License,state.Consumed,state.Revision,key,out id,out claim)!=LicenseStatus.Ok)
                throw new InvalidDataException("Stored offline grant was not verified.");
            return claim;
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
            internal readonly ulong MinimumRevision;
            internal RevalidationCheckpoint(byte[] scope,byte[] grant,byte[] attempt=null,bool needsConfirmedResult=false,ulong minimumRevision=0)
            {ScopeDigest=scope;GrantDigest=grant;Attempt=attempt;NeedsConfirmedResult=needsConfirmedResult;MinimumRevision=minimumRevision;}
        }
        private static byte[] Digest(byte[] bytes)
        {using(var sha=SHA256.Create())return sha.ComputeHash(bytes);}
        internal bool IsCurrentForAdmission(RevalidationCheckpoint checkpoint,long now)
        {
            return Lease(delegate{
                Record state=Read();
                return state.Revision>0&&!state.Denied&&state.Revision>ReadFloor(state.License)&&Zero(state.UnresolvedAttempt)&&
                    now>=state.ObservedAt&&Equal(checkpoint.ScopeDigest,Digest(entropy))&&
                    Equal(checkpoint.GrantDigest,Digest(state.Grant));
            },0);
        }
        private void RejectDenied(Record state)
        {
            if(state.Denied||(state.Revision!=0&&state.Revision<=ReadFloor(state.License)))throw new InvalidDataException("Offline authorization was denied online.");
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
                        if(!Zero(state.AutoNonce)){ClearAutomatic(state);Write(state);}
                        byte[] cardId=new byte[state.License.Length];
                        Buffer.BlockCopy(digest,0,cardId,0,cardId.Length);
                        if(!Equal(cardId,state.License)){observed=OfflineGrantState.DifferentCard;return null;}
                        if(state.Denied||state.Revision<=ReadFloor(state.License)){observed=OfflineGrantState.Denied;return null;}
                    }
                    RejectDenied(state);
                    if(!forDispatch&&!Zero(state.UnresolvedAttempt))
                        throw new InvalidDataException("Offline authorization has an unresolved online verification.");
                    try{ObserveTime(state);}
                    catch(OfflineClockException)
                    {
                        if(!forDispatch)throw;
                        // A corrected Windows clock still cannot admit the old
                        // grant. Fence it before requesting fresh online proof.
                        // Neither transport failure nor cancellation may clear
                        // this checkpoint or lower the persisted time/revision.
                        byte[] attempt=Guid.NewGuid().ToByteArray();
                        state.UnresolvedAttempt=attempt;Write(state);
                        verified=new RevalidationCheckpoint(Digest(entropy),Digest(state.Grant),attempt,true,state.Revision);
                        observed=OfflineGrantState.ClockError;
                        return null;
                    }
                    byte[] id;LicenseMetadata claim;
                    LicenseStatus status=sdk.CheckOfflineGrantForRevalidation(
                        state.Grant,state.License,state.Consumed,state.Revision,key,digest,out id,out claim);
                    if(status!=LicenseStatus.Ok)
                    {
                        observed=status==LicenseStatus.OfflineGrantExpired?OfflineGrantState.Expired:
                            status==LicenseStatus.OfflineGrantClock?OfflineGrantState.ClockError:OfflineGrantState.TrustError;
                        if(forDispatch)
                        {
                            // Expiry is returned only AFTER signature, scope,
                            // card, device fingerprint and nonce verification.
                            // It is not admission, but keep the denial/revision
                            // fence when asking the server about this same card.
                            if(status==LicenseStatus.OfflineGrantExpired)
                            {
                                bool inherited=!Zero(state.UnresolvedAttempt);
                                byte[] attempt=Guid.NewGuid().ToByteArray();
                                state.UnresolvedAttempt=attempt;Write(state);
                                verified=new RevalidationCheckpoint(Digest(entropy),Digest(state.Grant),attempt,inherited,state.Revision);
                            }
                            return null;
                        }
                        throw new InvalidDataException("Stored grant and card were not verified.");
                    }
                    if(forDispatch)
                    {
                        bool needsConfirmedResult=!Zero(state.UnresolvedAttempt);
                        byte[] attempt=Guid.NewGuid().ToByteArray();
                        state.UnresolvedAttempt=attempt;
                        Write(state);
                        verified=new RevalidationCheckpoint(Digest(entropy),Digest(state.Grant),attempt,needsConfirmedResult,state.Revision);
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
        internal bool RecordOnlineOutcome(RevalidationCheckpoint checkpoint,LicenseStatus status,ulong denialRevision=0)
        {
            if(denialRevision>(ulong)Int64.MaxValue||(denialRevision!=0&&status!=LicenseStatus.Denied))return false;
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
                    if(state.Denied&&denialRevision==0)return true;
                }
                else if(!Equal(state.UnresolvedAttempt,checkpoint.Attempt))return false;
                if(denialRevision!=0&&!RaiseFloor(state.License,denialRevision,state))return false;
                ClearAutomatic(state);
                state.Denied=status==LicenseStatus.Denied;
                state.DenialRevision=state.Denied?Math.Max(state.DenialRevision,denialRevision):0;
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
