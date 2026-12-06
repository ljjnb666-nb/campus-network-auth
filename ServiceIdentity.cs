using System;
using System.IO;
using System.Runtime.InteropServices;

// 服务身份校验（A14）：文件名匹配仅是最低门槛。本模块对服务可执行文件做
// Authenticode 签名验证（WinVerifyTrust，验证签名链完整性）+ 厂商元数据核对。
// 启动服务和客户端始终要求完整签名验证。授权版只允许对一份已核对的旧文件发停止请求。
internal static class ServiceIdentity
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATE_ACTION_VERIFY = 1;
    private const uint WTD_STATE_ACTION_CLOSE = 2;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x00001000;
    private const uint WTD_REVOCATION_CHECK_NONE = 0x00000010;
    private const int CertTimeInvalid = unchecked((int)0x800B0101);
    // The installed Guangdong campus service reproduced on both acceptance
    // machines. This is the SHA-256 of the entire PE, including its signatures.
    private const string ReviewedLegacyServiceSha256 = "23B08C4C0CF6BEC198A6DF5C6CF86754BD64260207685F9595B42415B843F97F";
    private static readonly Guid GenericVerifyV2 = new Guid("{00AAC56B-CD44-11d0-8CC2-00C04FC295EE}");

    // Native Windows SDK wintrust.h layout (default platform alignment).
    // Verify every offset before calling into unmanaged code, on x86 and x64.
    internal static bool NativeLayoutIsValid()
    {
        bool wide = IntPtr.Size == 8;
        if (!wide && IntPtr.Size != 4) return false;
        Type data = typeof(WINTRUST_DATA);
        Type file = typeof(WINTRUST_FILE_INFO);
        string[] fields = { "cbStruct", "pPolicyCallbackData", "pSIPClientData", "dwUIChoice",
            "fdwRevocationChecks", "dwUnionChoice", "pFile", "dwStateAction",
            "hWVTStateData", "pwszURLReference", "dwProvFlags", "dwUIContext", "pSignatureSettings" };
        int[] expected = wide ? new[] { 0, 8, 16, 24, 28, 32, 40, 48, 56, 64, 72, 76, 80 }
            : new[] { 0, 4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 44, 48 };
        for (int i = 0; i < fields.Length; i++)
            if (Marshal.OffsetOf(data, fields[i]).ToInt32() != expected[i]) return false;
        return Marshal.SizeOf(data) == (wide ? 88 : 52) &&
            Marshal.SizeOf(file) == (wide ? 32 : 16) &&
            Marshal.OffsetOf(file, "cbStruct").ToInt32() == 0 &&
            Marshal.OffsetOf(file, "pcwszFilePath").ToInt32() == (wide ? 8 : 4) &&
            Marshal.OffsetOf(file, "hFile").ToInt32() == (wide ? 16 : 8) &&
            Marshal.OffsetOf(file, "pgKnownSubject").ToInt32() == (wide ? 24 : 12);
    }

    /// <summary>验证文件具有有效的 Authenticode 签名（不吊销检查：离线/内网环境可用）。</summary>
    internal static bool HasValidSignature(string filePath)
    {
        return VerifyAuthenticode(filePath) == 0;
    }

    private static int? VerifyAuthenticode(string filePath)
    {
        if (!NativeLayoutIsValid() || String.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)),
            pcwszFilePath = Path.GetFullPath(filePath)
        };
        var data = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
            dwUIChoice = WTD_UI_NONE,
            fdwRevocationChecks = WTD_REVOKE_NONE,
            dwUnionChoice = WTD_CHOICE_FILE,
            pFile = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO))),
            dwStateAction = WTD_STATE_ACTION_VERIFY,
            dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE
        };
        bool marshalled = false;
        Guid action = GenericVerifyV2;
        try
        {
            Marshal.StructureToPtr(fileInfo, data.pFile, false);
            marshalled = true;
            return WinVerifyTrust(new IntPtr(-1), ref action, ref data);
        }
        catch { return null; }
        finally
        {
            if (marshalled)
            {
                data.dwStateAction = WTD_STATE_ACTION_CLOSE;
                try { WinVerifyTrust(new IntPtr(-1), ref action, ref data); } catch { }
                Marshal.DestroyStructure(data.pFile, typeof(WINTRUST_FILE_INFO));
            }
            Marshal.FreeHGlobal(data.pFile);
        }
    }

    /// <summary>
    /// 身份综合判定：Authenticode 签名链有效（WinVerifyTrust，免吊销检查以适配离线/内网）
    /// 且签名者证书主题包含电信相关标识（实测官方 ESurfingSvr.exe 由
    /// "中数通信息有限公司·电信信息化部"签名，但文件不带版本资源——元数据不可用作依据）。
    /// </summary>
    internal static bool VerifyExpectedService(string exePath)
    {
        return VerifyExpectedService(exePath, false);
    }

    internal static bool VerifyExpectedServiceForStop(string exePath)
    {
        return VerifyExpectedService(exePath, true);
    }

    private static bool VerifyExpectedService(string exePath, bool allowReviewedLegacyStop)
    {
        try
        {
            int? trust = VerifyAuthenticode(exePath);
            if (trust != 0 && (!allowReviewedLegacyStop || trust != CertTimeInvalid || !MatchesReviewedLegacyService(exePath, trust)))
                return false;
            using (var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(
                System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(exePath)))
            {
                // Exact known publisher identity; unknown publishers require explicit review.
                string name = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
                return IsKnownPublisher(name, cert.Subject);
            }
        }
        catch { return false; }
    }

    private static bool MatchesReviewedLegacyService(string exePath, int? trust)
    {
        if (!String.Equals(Path.GetFileName(exePath), "ESurfingSvr.exe", StringComparison.OrdinalIgnoreCase)) return false;
        using (var input = File.OpenRead(exePath))
        using (var sha = System.Security.Cryptography.SHA256.Create())
            return IsReviewedLegacyStopDigest(trust, BitConverter.ToString(sha.ComputeHash(input)).Replace("-", ""));
    }

    internal static bool IsReviewedLegacyStopDigest(int? trust, string digest)
    {
        return trust == CertTimeInvalid && String.Equals(digest, ReviewedLegacyServiceSha256, StringComparison.Ordinal);
    }

    internal static bool IsKnownPublisher(string name, string subject)
    {
        // Do not interpret arbitrary substrings of a rendered distinguished name as an identity.
        return String.Equals(name, "中数通信息有限公司", StringComparison.Ordinal) ||
            String.Equals(name, "中数通信息有限公司·电信信息化部", StringComparison.Ordinal);
    }

    // Read-only diagnostics. Never accept a file because the diagnostic is informative.
    internal static string VerificationReason(string exePath)
    {
        if (String.IsNullOrEmpty(exePath)) return "path_unresolved";
        if (!File.Exists(exePath)) return "file_missing";
        try
        {
            using (var raw = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(exePath))
            using (var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(raw))
            {
                string name = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
                int? result = VerifyAuthenticode(exePath);
                if (result != 0) return DescribeTrustFailure(result);
                return IsKnownPublisher(name, cert.Subject) ? "verified" : "publisher_not_allowlisted";
            }
        }
        catch { return "signature_unavailable"; }
    }

    internal static string DescribeTrustFailure(int? result)
    {
        switch (result)
        {
            case CertTimeInvalid: return "signature_certificate_time_invalid";
            case unchecked((int)0x800B0109):
            case unchecked((int)0x800B010A): return "signature_chain_untrusted";
            case unchecked((int)0x80096010): return "signature_digest_mismatch";
            case null: return "signature_unavailable";
            default: return "signature_untrusted";
        }
    }

    internal static string Describe(string exePath)
    {
        try
        {
            var cert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(exePath);
            return cert == null ? "?" : cert.Subject;
        }
        catch { return "?"; }
    }
}
