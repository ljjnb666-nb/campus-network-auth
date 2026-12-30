using System;
using System.IO;
using System.Web.Script.Serialization;

internal enum UpdateActivity
{
    Checked, Timeout, CheckFailed, Changed, Cancelled, TransferFailed, Downloaded,
    Busy, Space, Permissions, Handoff, HandoffCancelled, Installed, Restored, Unchanged, Confirmed,
    ReviewFailed, InvalidPackage, ShortWindow, WorkerFailed, PrepareTimeout, StopFailed, ServicePending
}

internal static class UpdateProtocol
{
    internal static T Decode<T>(string json)
    {
        try { return new JavaScriptSerializer().Deserialize<T>(json); }
        catch (Exception error)
        {
            // Framework number converters can wrap a conversion failure in System.Exception.
            if (!(error is ArgumentException || error is InvalidOperationException ||
                error is FormatException || error is OverflowException || error is InvalidCastException ||
                error.GetType() == typeof(Exception))) throw;
            throw new IOException("Invalid update message.");
        }
    }

    internal static UpdateTransfer ReadProgress(string line)
    {
        if (String.IsNullOrEmpty(line) || line.Length > 256 || line[0] != '{') return null;
        try { return Decode<UpdateTransfer>(line); }
        catch (IOException) { return null; }
    }

    internal static int ProgressValue(long received, long total, int maximum)
    {
        if (total <= 0 || received <= 0) return 0;
        if (received >= total) return maximum;
        return (int)((decimal)received * maximum / total);
    }
}

internal sealed class UpdateOffer
{
    public string version { get; set; }
    public string notes { get; set; }
    public string policy { get; set; }
    public string offer_sha256 { get; set; }
    public bool required { get; set; }
    public long policy_valid_until { get; set; }
    public long bytes { get; set; }
}

internal sealed class UpdateTransfer
{
    public long downloaded { get; set; }
    public long total { get; set; }
    public long retry_seconds { get; set; }
    public string phase { get; set; }
}

internal sealed class UpdateCheckResult
{
    public string result { get; set; }
    public string version { get; set; }
    public string notes { get; set; }
}

internal sealed class OfferChangedException : IOException { }
internal sealed class HelperBusyException : IOException { }
internal sealed class TransferFailedException : IOException
{
    internal TransferFailedException(string result) : base(result == "stage-integrity" ? "安装包未通过完整性或签名校验，无法安装。" :
        result == "stage-paused" ? "多次重连仍无进展，下载已暂停。网络恢复后可重试续传。" :
        result == "stage-catalog" ? "更新发布信息未通过验证。请重新检查更新。" :
        result == "stage-response" ? "更新服务返回的文件响应无效，请重试。" :
        result == "stage-space" ? "更新缓存所在磁盘空间不足，请释放空间后重试。" :
        result == "stage-cache" ? "无法写入更新缓存，请检查本机权限后重试。" : "无法完成下载或校验，请重试。") { }
}
