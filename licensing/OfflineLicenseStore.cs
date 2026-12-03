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
    // Preview only: neither a pending request nor an imported grant authorizes a connection.
    // A single DPAPI value and a cross-process lease keep nonce consumption and grant storage
    // together. Restoring an entire old Windows user profile is outside this local boundary.
    internal sealed class OfflineLicenseStore
    {
        private const string Path=@"Software\CheZhiTech\CampusOfflineLicense\v1";
        private const string Value="State";
        private const int RecordLength=1+32+32+12+8+8+271;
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
        private T Lease<T>(Func<T> action)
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
                    try{held=m.WaitOne(TimeSpan.FromSeconds(5));}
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
        }
        private Record Read()
        {
            using(var key=Registry.CurrentUser.OpenSubKey(path))
            {
                if(key==null)return new Record();
                CheckAcl(key.GetAccessControl());
                object value=key.GetValue(Value,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
                if(value==null)return new Record();
                byte[] cipher=value as byte[];
                if(cipher==null||cipher.Length==0||cipher.Length>4096||key.GetValueKind(Value)!=RegistryValueKind.Binary)
                    throw new InvalidDataException("Malformed offline record.");
                byte[] raw=ProtectedData.Unprotect(cipher,entropy,DataProtectionScope.CurrentUser);
                try
                {
                    if(raw.Length!=RecordLength||raw[0]!=1)throw new InvalidDataException("Offline record version.");
                    var record=new Record();
                    Buffer.BlockCopy(raw,1,record.Pending,0,32);Buffer.BlockCopy(raw,33,record.Consumed,0,32);
                    Buffer.BlockCopy(raw,65,record.License,0,12);Buffer.BlockCopy(raw,93,record.Grant,0,271);
                    record.Revision=BitConverter.ToUInt64(raw,77);record.ObservedAt=BitConverter.ToInt64(raw,85);
                    bool empty=record.Revision==0;
                    if(record.Revision>(ulong)Int64.MaxValue||empty!=Zero(record.License)||
                        empty!=Zero(record.Consumed)||empty!=Zero(record.Grant)||
                        (empty?record.ObservedAt!=0:record.ObservedAt<=0)||
                        (!Zero(record.Pending)&&Equal(record.Pending,record.Consumed)))
                        throw new InvalidDataException("Invalid offline checkpoint.");
                    return record;
                }
                finally{Array.Clear(raw,0,raw.Length);}
            }
        }
        private void Write(Record value)
        {
            byte[] raw=new byte[RecordLength];raw[0]=1;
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
                CheckAcl(key.GetAccessControl());key.SetValue(Value,cipher,RegistryValueKind.Binary);key.Flush();
                byte[] read=key.GetValue(Value) as byte[];
                if(read==null||!Equal(read,cipher))throw new IOException("Offline record write not confirmed.");
            }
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
                if(sdk.CheckOfflineGrant(raw,state.License,state.Pending,state.Revision,key,out id,out claim)!=LicenseStatus.Ok)
                    throw new InvalidDataException("Offline grant was not verified.");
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
            if(cardHash==null||cardHash.Length!=32||Zero(cardHash))
                throw new ArgumentException("Invalid card digest.");
            byte[] digest=(byte[])cardHash.Clone();
            try
            {
                return Lease(delegate{
                    Record state=Read();
                    if(state.Revision==0)return null;
                    ObserveTime(state);
                    byte[] id;LicenseMetadata claim;
                    if(sdk.CheckOfflineGrantForRevalidation(state.Grant,state.License,state.Consumed,state.Revision,key,digest,out id,out claim)!=LicenseStatus.Ok)
                        throw new InvalidDataException("Stored grant and card were not verified.");
                    return claim;
                });
            }
            finally{Array.Clear(digest,0,digest.Length);}
        }
        // Persist the high-water mark before checking a previously imported grant.
        // A failed signature/expiry check must not allow a later clock rollback.
        // This deliberately fails closed on a forward clock jump; restoring a
        // whole user profile remains outside the local protection boundary.
        private long ObserveTime(Record state)
        {
            long now=UnixNow();
            if(now<=0||now<state.ObservedAt)throw new InvalidOperationException("Windows time moved backwards.");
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
