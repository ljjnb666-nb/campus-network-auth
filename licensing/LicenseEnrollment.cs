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
    private DeviceEnrollment Enrollment()
    {
#if CHEZHI_LICENSE_UI_TEST
        return DeviceEnrollment.Fixture(fixture);
#else
#if CHEZHI_PUBLIC_FIRST_INSTALL
        // This namespace is local to the enrollment store. Keep the original
        // deployment scope for the native client and signed wire protocol.
        byte[] prefix = System.Text.Encoding.UTF8.GetBytes("CheZhiTech.CampusPublic.DeviceEnrollment.v1");
        byte[] localScope = new byte[prefix.Length + CandidateTrust.Scope.Length];
        Buffer.BlockCopy(prefix, 0, localScope, 0, prefix.Length);
        Buffer.BlockCopy(CandidateTrust.Scope, 0, localScope, prefix.Length, CandidateTrust.Scope.Length);
        using (var sha = SHA256.Create())
            return new DeviceEnrollment(sha.ComputeHash(localScope));
#else
        return new DeviceEnrollment(CandidateTrust.DeploymentScopedStorage?CandidateTrust.Scope:null);
#endif
#endif
    }
    private LicenseCardStore CardStore()
    {
#if CHEZHI_LICENSE_UI_TEST
        return LicenseCardStore.Fixture(fixture);
#else
        return new LicenseCardStore(CandidateTrust.DeploymentScopedStorage?CandidateTrust.Scope:null);
#endif
    }
    private bool HasPriorLicense()
    {
#if CHEZHI_LICENSE_UI_TEST
        return CardStore().MayHaveHistory()||OfflineLicenseStore.MayHaveHistory(fixture);
#else
        return CardStore().MayHaveHistory()||OfflineLicenseStore.MayHaveHistory(Guid.Empty,CandidateTrust.DeploymentScopedStorage?CandidateTrust.Scope:null);
#endif
    }
    // The pinned SDK owns the enrollment record and serializes creation.
    // Only check presence here; never parse or mutate the enrollment record.
    private bool IsFirstUse()
    {
        return !Enrollment().MayHaveHistory()&&!HasPriorLicense();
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
                WindowsDeviceKey.VerifiedPublicBlob(probe,provider);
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
}
#endif
