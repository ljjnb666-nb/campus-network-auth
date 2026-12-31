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
    internal async Task<bool> ManageOfflineAsync(IWin32Window owner,int action)
    {
        if(closed||busy)return false;
        busy=true;int epoch=generation;
        try{return await ManageOfflineCoreAsync(owner,action,epoch);}
        finally{busy=false;}
    }
    private async Task<bool> ManageOfflineCoreAsync(IWin32Window owner,int action,int epoch)
    {
        if(closed||!busy||epoch!=generation)return false;
        byte[] digest=null;
        OfflineOperationStage stage=OfflineOperationStage.Selection;
        bool enrolling=false;
        bool alreadyImported=false;
        try
        {
            string path=null;
            if(action==0)
            {
#if CHEZHI_LICENSE_UI_TEST
                if(FixtureOfflinePath!=null)path=FixtureOfflinePath;
                else
#endif
                {
                using(var picker=new SaveFileDialog{Filter="离线授权申请 (*.czrequest)|*.czrequest",
                    DefaultExt="czrequest",AddExtension=true,OverwritePrompt=false,
                    FileName="chezhi-"+Guid.NewGuid().ToString("N")+".czrequest"})
                {
                    if(picker.ShowDialog(owner)!=DialogResult.OK||closed||epoch!=generation)return false;
                    path=picker.FileName;
                }
                if(File.Exists(path))
                {
                    DialogUI.Show(owner,"申请文件已存在，请使用新的文件名。原文件未覆盖。","导出离线授权申请",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                    return false;
                }
                if(DialogUI.Show(owner,"新申请会替换之前尚未完成的申请，旧申请对应的授权文件可能无法再导入。若正在等待客服回复，请取消并继续等待。要导出新申请吗？",
                    "导出离线授权申请",MessageBoxButtons.YesNo,MessageBoxIcon.Information,MessageBoxDefaultButton.Button2)!=DialogResult.Yes||
                    closed||epoch!=generation)return false;
                }
                stage=OfflineOperationStage.Device;
                enrolling=await Task.Run(delegate{return IsFirstUse();});
                if(closed||epoch!=generation)return false;
                if(enrolling)
                {
#if CHEZHI_LICENSE_UI_TEST
                    if(FixtureOfflinePath!=null)
                    {
                        FixtureConfirmationCount++;
                        if(!FixtureConfirmFirst)return false;
                    }
                    else
#endif
                    {
                        if(DialogUI.Show(owner,"导出前会为当前 Windows 账号登记本机设备。是否继续？",
                            "登记本机并导出申请",MessageBoxButtons.OKCancel,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)
                            !=DialogResult.OK||closed||epoch!=generation)return false;
                    }
                }
            }
            else if(action==1)
            {
#if CHEZHI_LICENSE_UI_TEST
                if(FixtureOfflinePath!=null)path=FixtureOfflinePath;
                else
#endif
                using(var picker=new OpenFileDialog{Filter="离线授权文件 (*.czlicense)|*.czlicense",CheckFileExists=true})
                {
                    if(picker.ShowDialog(owner)!=DialogResult.OK||closed||epoch!=generation)return false;
                    path=picker.FileName;
                }
            }
            else if(action==3)
            {
                using(var dialog=new ActivationDialog(true))
                {
                    try
                    {
                        if(dialog.ShowDialog(owner)!=DialogResult.OK||closed||epoch!=generation)return false;
                        if(!LicenseCardInput.TryDigest(dialog.Card,out digest))return false;
                    }
                    finally{dialog.ClearCard();}
                }
            }
            else if(action!=2)return false;
            // The saved state belongs only to the current Windows user/device/trust scope.
            LicenseMetadata claims=await Task.Run(delegate{
                stage=OfflineOperationStage.Sdk;
                var sdk=CreateClient();
                stage=OfflineOperationStage.Device;
                using(var key=action==0?OpenForActivation(enrolling):Enrollment().OpenExisting())
                {
                    stage=OfflineOperationStage.Store;
#if CHEZHI_LICENSE_UI_TEST
                    var store=OfflineLicenseStore.Fixture(fixture,key.Fingerprint,CandidateTrust.Scope);
#else
                    var store=new OfflineLicenseStore(key.Fingerprint,CandidateTrust.Scope,CandidateTrust.DeploymentScopedStorage);
#endif
                    stage=OfflineOperationStage.Transfer;
                    if(action==0){store.Export(sdk,key,path);return null;}
                    if(action==3)return store.VerifyStoredForRevalidation(sdk,key,digest);
                    return action==1?store.ImportOrVerifySaved(sdk,key,path,out alreadyImported):store.VerifyStored(sdk,key);
                }
            });
            if(closed||epoch!=generation)return false;
            if(action==1&&claims!=null&&!alreadyImported)offlineAdmission=null;
            string message=action==0?"申请已导出。把文件交给授权管理员；它不含你的卡密。新申请会替换旧的待处理申请。":
                claims==null?"还没有已保存的离线授权。":
                (alreadyImported?"这份授权文件已保存，现有授权已重新验签。\r\n\r\n":"")+LicenseDisplay.OfflineVerificationMessage(claims,action==3);
#if CHEZHI_LICENSE_UI_TEST
            if(FixtureOfflinePath==null)
#endif
            DialogUI.Show(owner,message,"离线授权",MessageBoxButtons.OK,MessageBoxIcon.Information);
            return action==0||claims!=null;
        }
        catch(Exception error)
        {
            if(!closed&&epoch==generation)
            {
                string message=OfflineFailureMessage(action,stage,enrolling,error);
#if CHEZHI_LICENSE_UI_TEST
                if(FixtureOfflinePath==null)
#endif
                DialogUI.Show(owner,message,"离线授权",MessageBoxButtons.OK,MessageBoxIcon.Warning);
            }
            return false;
        }
        finally{if(digest!=null)Array.Clear(digest,0,digest.Length);}
    }
    internal enum OfflineOperationStage { Selection,Sdk,Device,Store,Transfer }
    // Fixed, non-sensitive support codes. Never show exception text, paths,
    // key identifiers or trust material from an unexpected exception.
    internal static string OfflineFailureMessage(int action,OfflineOperationStage stage,bool enrolling,Exception error)
    {
        if(stage==OfflineOperationStage.Sdk)
            return "授权组件加载或完整性校验失败。请核对安装包与 SDK 是否配套，不要单独替换 DLL。（L01）";
        if(stage==OfflineOperationStage.Device)
            return enrolling?"无法登记本机设备。请使用同一 Windows 账号重试；不要删除设备身份。（L02）":
                "无法打开当前 Windows 用户的设备身份。请确认使用原 Windows 账号并联系客服，不要重新登记或删除密钥。（L03）";
        if(error is OfflineClockException)
            return "Windows 时间早于上次授权记录。请核对系统日期、时间及同步状态后重试。（L04）";
        if(error is System.Security.SecurityException||error is System.Security.Cryptography.CryptographicException||stage==OfflineOperationStage.Store)
            return "本地授权记录或其安全校验未通过。请保留原记录并联系客服。（L05）";
        if(action==0&&error is IOException&&(((error.HResult&0xffff)==80)||((error.HResult&0xffff)==183)))
            return "申请文件已存在，请改用新的文件名。原文件不会被覆盖。（L06）";
        if(action==1&&error is InvalidOperationException&&error.Message=="No pending offline request.")
            return "没有待处理的设备申请。若已导入，请检查已保存的离线授权；否则重新导出申请并仅导入对应的新授权文件。（L07）";
        if(action==1&&error is InvalidDataException&&
            (error.Message=="Wrong offline grant length."||error.Message=="Unexpected trailing data."))
            return "授权文件格式或长度不正确，请确认是管理员签发的原始 .czlicense 文件。（L08）";
        if(error is InvalidDataException&&error.Message=="Offline authorization has an unresolved online verification.")
            return "上次在线复核尚未确认，已暂停使用这份离线授权。请保持联网并重新核验当前卡密。（L09）";
        if(error is InvalidDataException&&error.Message=="Offline authorization was denied online.")
            return "这份离线授权有服务端拒绝记录。请联网核验当前卡密或联系客服，保留原授权记录。（L09）";
        if(error is InvalidDataException&&
            (error.Message=="Grant must advance beyond signed denial floor."||
             error.Message=="Restricted offline revision requires newer signed grant."||
             error.Message=="Offline grant does not match the last verified checkpoint for this card."))
            return "本地授权存在历史限制或待确认记录。请联网复核或联系客服，不要清除授权记录。（L09）";
        if(error is InvalidDataException&&error.Message=="Stored offline grant was not verified.")
            return "已保存的离线授权未通过当前验证。请核对设备和 Windows 时间，或联网复核后重试。请保留原记录。（L10）";
        if(action==1&&error is InvalidDataException&&error.Message=="Offline grant was not verified.")
            return "授权文件未通过验证。请核对是否对应最新设备申请、当前设备、授权期限及签发服务。（L10）";
        if(error is IOException&&error.Message=="Offline authorization store busy.")
            return "另一个授权操作正在使用本地记录。请稍候重试，原记录未被替换。（L11）";
        if(error is IOException||error is UnauthorizedAccessException)
            return "无法读取或写入文件或本地授权记录。请检查文件权限、占用状态及可用空间后重试。（L11）";
        return "离线授权操作未完成。请保留原记录并联系客服，提供此错误编号。（L12）";
    }
}
#endif
