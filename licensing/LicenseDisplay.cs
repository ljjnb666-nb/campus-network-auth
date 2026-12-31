#if CHEZHI_LICENSED
using System;
using Chezhi.Licensing;

internal static class LicenseDisplay
{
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

    internal static string GrantTime(long expires)
    {
        long left=expires-DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(left<=0)return "上次离线授权已到期，请联网核验。";
        return "离线授权至 "+LocalExpiry(expires)+"（剩余约 "+(left/3600)+" 小时 "+(left%3600/60)+" 分钟）";
    }
}
#endif
