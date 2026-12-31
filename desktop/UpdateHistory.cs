#if CHEZHI_UPDATE_PREVIEW
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

// Local display only. Never infer authorization, package validity or rollback permission from this log.
internal static class UpdateHistory
{
    // A display hint only. Never feed it to policy evaluation or the install worker.
    private const string HintName = "DownloadedOfferV1";
    internal static UpdateOffer ParseHint(string raw)
    {
        if (String.IsNullOrEmpty(raw) || raw.Length > 108) return null;
        var fields = raw.Split('|');
        Version current, target;
        if (fields.Length != 3 || fields[0] != UpdateBuildInfo.Version ||
            !Version.TryParse(fields[0], out current) || !Version.TryParse(fields[1], out target) ||
            target <= current || !Regex.IsMatch(fields[1], @"\A[0-9]{1,5}(\.[0-9]{1,5}){2}\z") ||
            !Regex.IsMatch(fields[2], @"\A[a-f0-9]{64}\z")) return null;
        return new UpdateOffer { version = fields[1], offer_sha256 = fields[2] };
    }

    internal static UpdateOffer DownloadHint()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(PreferenceStore.Path))
                return key == null ? null : ParseHint(key.GetValue(HintName, null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames) as string);
        }
        catch (Exception) { return null; }
    }

    internal static void RememberDownload(UpdateOffer offer)
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(PreferenceStore.Path))
            {
                if (offer == null) { key.DeleteValue(HintName, false); return; }
                string raw = UpdateBuildInfo.Version + "|" + offer.version + "|" + offer.offer_sha256;
                if (ParseHint(raw) != null) key.SetValue(HintName, raw, RegistryValueKind.String);
            }
        }
        catch (Exception) { /* History is optional. Approval always requires a fresh review. */ }
    }

    private const string Name="UpdateActivityV1";
    private static string Describe(UpdateActivity kind)
    {
        switch(kind)
        {
            case UpdateActivity.Checked: return "检查成功";
            case UpdateActivity.Timeout: return "检查超时";
            case UpdateActivity.CheckFailed: return "检查失败";
            case UpdateActivity.Changed: return "发布已变化，请重新检查";
            case UpdateActivity.Cancelled: return "已取消下载";
            case UpdateActivity.TransferFailed: return "下载或校验未完成";
            case UpdateActivity.Downloaded: return "已下载并核验，安装前需重新检查";
            case UpdateActivity.ReviewFailed: return "联网复核未通过，请检查网络后重试";
            case UpdateActivity.InvalidPackage: return "更新文件缺失或校验失败，请重试下载或联系支持";
            case UpdateActivity.ShortWindow: return "更新清单即将过期，请稍后重新检查";
            case UpdateActivity.WorkerFailed: return "更新器启动或准备失败，请检查安装目录";
            case UpdateActivity.PrepareTimeout: return "安装准备超时，请检查网络后重试";
            case UpdateActivity.StopFailed: return "认证退出未确认，已取消安装";
            case UpdateActivity.ServicePending: return "服务操作待确认，请先核对服务状态";
            case UpdateActivity.Busy: return "安装未交接，请检查认证和服务状态";
            case UpdateActivity.Space: return "安装空间不足";
            case UpdateActivity.Permissions: return "安装位置权限异常";
            case UpdateActivity.Handoff: return "已交接，安装结果待确认";
            case UpdateActivity.HandoffCancelled: return "安装交接已取消";
            case UpdateActivity.Installed: return "更新已提交，启动检查通过";
            case UpdateActivity.Restored: return "旧版本已恢复并通过启动检查";
            case UpdateActivity.Unchanged: return "更新未完成，已验证并启动原版本";
            case UpdateActivity.Confirmed: return "版本启动检查通过";
            default: return null;
        }
    }

    internal static string FailureText(UpdateActivity kind)
    {
        switch (kind)
        {
            case UpdateActivity.Checked: case UpdateActivity.Downloaded: case UpdateActivity.Cancelled:
            case UpdateActivity.Handoff: case UpdateActivity.Installed: case UpdateActivity.Confirmed:
                return null;
            default: return Describe(kind);
        }
    }

    internal static string Encode(UpdateActivity kind, string version, DateTime now)
    {
        return now.ToString("yyyyMMddHHmmss",CultureInfo.InvariantCulture)+"|"+kind+"|"+
            (version!=null && Regex.IsMatch(version,@"\A[0-9]{1,5}(\.[0-9]{1,5}){2}\z") ? version : "");
    }

    internal static string Decode(string raw)
    {
        if(String.IsNullOrEmpty(raw) || raw.Length>70) return null;
        var fields=raw.Split('|');
        UpdateActivity kind;
        DateTime time;
        if(fields.Length!=3 || !DateTime.TryParseExact(fields[0],"yyyyMMddHHmmss",CultureInfo.InvariantCulture,
            DateTimeStyles.None,out time) || !Enum.TryParse(fields[1],out kind) || Describe(kind)==null ||
            raw!=Encode(kind,fields[2],time)) return null;
        return time.ToString("MM-dd HH:mm")+"  "+Describe(kind)+(fields[2]=="" ? "" : " · "+fields[2]);
    }

    private static List<string> Read(RegistryKey key)
    {
        var rows=new List<string>();
        var stored=key==null ? null : key.GetValue(Name) as string[];
        if(stored!=null && stored.Length<=20)
            foreach(var line in stored) if(Decode(line)!=null) rows.Add(line);
        return rows;
    }

    internal static void Add(UpdateActivity activity,string version)
    {
        try
        {
            using(var key=Registry.CurrentUser.CreateSubKey(PreferenceStore.Path))
            {
                var rows=Read(key);
                rows.Insert(0,Encode(activity,version,DateTime.Now));
                if(rows.Count>20) rows.RemoveAt(20);
                key.SetValue(Name,rows.ToArray(),RegistryValueKind.MultiString);
            }
        }
        catch(Exception) { } // Optional history must not block installation or recovery.
    }

    internal static string Summary()
    {
        try
        {
            using(var key=Registry.CurrentUser.OpenSubKey(PreferenceStore.Path))
            {
                var rows=Read(key);
                return rows.Count==0 ? "暂无本机记录。" : String.Join("\r\n",rows.ConvertAll(Decode));
            }
        }
        catch(Exception) { return "无法读取本机更新记录。"; }
    }
}
#endif
