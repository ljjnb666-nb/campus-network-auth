#if CHEZHI_LICENSED
using System;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Chezhi.Licensing;

internal sealed class OfflineActivationDialog : Form
{
    private readonly Button export=DialogUI.ActionButton("导出设备申请",true),
        import=DialogUI.ActionButton("导入授权文件"),cancel=DialogUI.ActionButton("取消",false,DialogResult.Cancel);
    internal int SelectedAction {get;private set;}
    internal OfflineActivationDialog()
    {
        SelectedAction=-1;
        var instructions=DialogUI.Reading("1. 在这台电脑上导出设备申请，通过可联网的设备将文件交给客服。\r\n\r\n2. 收到授权文件后，回到这台电脑导入文件，再输入购买的卡密。\r\n\r\n授权服务恢复后会复核。连接校园网仍需单独认证。");
        export.Click+=delegate{SelectedAction=0;DialogResult=DialogResult.OK;Close();};
        import.Click+=delegate{SelectedAction=1;DialogResult=DialogResult.OK;Close();};
        DialogUI.Frame(this,"离线激活",510,330,instructions,import,export,cancel);
        CancelButton=cancel;
    }
#if CHEZHI_LICENSE_UI_TEST
    internal void FixtureChoose(int action)
    {
        if(action==0)export.PerformClick();
        else if(action==1)import.PerformClick();
        else cancel.PerformClick();
    }
#endif
}
internal sealed class ActivationDialog : Form
{
    private readonly TextBox card=new TextBox();
    private readonly CheckBox remember=DialogUI.RememberSwitch();
    private readonly Button offline=DialogUI.ActionButton("离线激活");
    internal bool Remember {get{return remember.Checked;}}
    internal string Card {get{return card.Text.Trim();}}
    internal void ClearCard(){card.Clear();}
#if CHEZHI_LICENSE_UI_TEST
    // Test-only response to the confirmation prompt. The production
    // binary never contains this delegate or the scripted UI input.
    internal Func<bool> FixtureConfirmEnrollment;
    internal void FixtureChooseOffline(){offline.PerformClick();}
    internal void FixtureFill(string value,bool save,bool cancel)
    {
        card.Text=value;remember.Checked=save;
        if(cancel){CancelButton.PerformClick();return;}
        AcceptButton.PerformClick();
        // Declining a confirmation should leave the dialog open.
        // Close it via the actual cancel button to finish the test.
        if(DialogResult!=DialogResult.OK&&!IsDisposed)CancelButton.PerformClick();
    }
#endif
    internal ActivationDialog(bool identityOnly=false,bool offlineImported=false,string reason=null,bool firstUse=false)
    {
        var panel=new TableLayoutPanel{Dock=DockStyle.Fill,BackColor=DesktopTheme.CardBgColor,ColumnCount=1,RowCount=5};
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        for(int i=0;i<4;i++)panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        panel.Controls.Add(new Label{Text="请输入 25 位授权卡密",AutoSize=true},0,0);
        card.UseSystemPasswordChar=true;card.MaxLength=100;
        panel.Controls.Add(DialogUI.CardField(card),0,1);
        if(firstUse&&!identityOnly)
            panel.Controls.Add(new Label{Text="将为当前 Windows 账号登记设备",AutoSize=true},0,2);
        remember.Text="授权验证成功后加密保存卡密";remember.AutoSize=false;remember.Checked=!identityOnly;
        panel.Controls.Add(remember,0,3);
        if(identityOnly)remember.Visible=false;
        panel.Controls.Add(DialogUI.Reading(identityOnly?"仅在本机核对卡密与离线授权是否一致。不保存卡密，不进行联网验证或授予连接权限。":
            offlineImported?"授权文件已导入。请填写购买的卡密继续验证。联网不可用时按已签发授权规则处理。":
            (String.IsNullOrEmpty(reason)?"":reason+"\n\n")+"已有有效离线授权时，可以直接验证。无法联网且没有授权文件时，请选择“离线激活”。程序会自动识别本机设备身份。"),0,4);
        var ok=DialogUI.ActionButton(identityOnly?"核对卡密":"验证",true);
        var cancel=DialogUI.ActionButton("取消",false,DialogResult.Cancel);
        ok.Click+=delegate{
            byte[] normalized;
            if(!LicenseCardInput.TryNormalize(card.Text,out normalized))
            {
                DialogUI.Show(this,"请输入完整的 25 位授权卡密。","软件授权",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                return;
            }
            Array.Clear(normalized,0,normalized.Length);
            if(firstUse&&!identityOnly)
            {
#if CHEZHI_LICENSE_UI_TEST
                if(FixtureConfirmEnrollment==null||!FixtureConfirmEnrollment())return;
#else
                if(DialogUI.Show(this,"继续后将在当前 Windows 账号上创建本机设备身份。是否继续？","设备登记",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;
#endif
            }
            DialogResult=DialogResult.OK;Close();
        };
        offline.Click+=delegate{DialogResult=DialogResult.Retry;Close();};
        if(identityOnly)offline.Dispose();
        DialogUI.Frame(this,identityOnly?"核对离线卡密":"软件授权",530,identityOnly?330:420,panel,
            identityOnly ? new[]{ok,cancel} : new[]{ok,cancel,offline});
        // The installer identifies the real activation window by its native caption.
        Text=identityOnly?"澈知科技 · 核对离线卡密":"澈知科技 · 软件授权";
        AcceptButton=ok;CancelButton=cancel;
        ActiveControl=card;
    }
}
#endif
