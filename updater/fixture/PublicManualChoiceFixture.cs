using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// No real updater, network, registry or installation. The helper is pinned by the test runner.
internal static class Program {
    internal static class DialogUI {
        internal static int Prompts;
        internal static DialogResult Reply;
        internal static Button ActionButton(string text,bool primary=false) { return new Button { Text=text }; }
        internal static void Frame(Form f,string title,int w,int h,Control body,params Button[] actions) {
            f.Controls.Add(body);
            foreach(var button in actions) f.Controls.Add(button);
        }
        internal static DialogResult Show(Form owner,string text,string title,MessageBoxButtons buttons,MessageBoxIcon icon,
            MessageBoxDefaultButton defaultButton=MessageBoxDefaultButton.Button1,string confirm=null) {
            Prompts++;
            return Reply;
        }
    }
}
internal sealed class DesktopUpdateSpaceException : IOException {}
internal static class ManualChoice {
    static T Field<T>(UpdatePanel panel,string name) {
        return (T)typeof(UpdatePanel).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).GetValue(panel);
    }
    static void Click(UpdatePanel p,string name) {
        Button button=Field<Button>(p,name);
        Require(button.Enabled,name+" disabled");
        typeof(Button).GetMethod("OnClick",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(button,new object[]{EventArgs.Empty});
    }
    static void Wait(UpdatePanel p) {
        var limit=DateTime.UtcNow.AddSeconds(10);
        while(Field<object>(p,"operation")!=null && DateTime.UtcNow<limit) { Application.DoEvents(); Thread.Sleep(10); }
        Require(Field<object>(p,"operation")==null,"timed out");
    }
    static void Require(bool b,string m) { if(!b) throw new Exception(m); }
    static void Check(UpdatePanel p,string mode,string expected) {
        Environment.SetEnvironmentVariable("MANUAL_FIXTURE",mode);
        Click(p,"check");
        var state=Field<Label>(p,"state");
        Require(state.Text.Contains("正在检查"),"missing pending state");
        Wait(p);
        Require(state.Text.Contains(expected),mode+" "+state.Text);
    }
    [STAThread] static int Main() {
        try {
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            var background=new TaskCompletionSource<bool>();
            using (var pending=new UpdatePanel(null,priorOperation:background.Task)) {
                Environment.SetEnvironmentVariable("MANUAL_FIXTURE","error");
                Click(pending,"check");
                Require(Field<Label>(pending,"state").Text.Contains("正在检查"),"blocked UI");
                Click(pending,"cancel");
                background.SetResult(true);
                Wait(pending);
                Require(pending.IsDisposed,"cancel pending check");
            }
            int installs=0;
            bool consent=true;
            using(var p=new UpdatePanel(null,null,o=>{ installs++;return Task.FromResult(false); },()=>consent)) {
                var layout=(TableLayoutPanel)p.Controls[0];
                Require(layout.GetControlFromPosition(0,0).Text.Contains(UpdateBuildInfo.Version),"current version");
                Check(p,"latest","已是最新版");
                Check(p,"error","重试");
                Check(p,"withdrawn","没有已发布版本");
                Check(p,"empty","最新版本 1.0.9");
                Require(Field<RichTextBox>(p,"notes").Text.Contains("暂无更新说明"),"fallback");
                Check(p,"offer","最新版本 1.0.9");
                Require(Field<RichTextBox>(p,"notes").Text.Contains("修复手动更新"),"notes");
                Require(Program.DialogUI.Prompts==0 && installs==0,"check had side effects");
                Program.DialogUI.Reply=DialogResult.No;
                Click(p,"download");
                Require(!File.Exists("staged") && !Field<Button>(p,"install").Enabled,"decline staged");
                Program.DialogUI.Reply=DialogResult.Yes;
                Click(p,"download"); Wait(p);
                Require(File.Exists("staged") && installs==0 && Field<Button>(p,"install").Enabled,"stage");
                Program.DialogUI.Reply=DialogResult.No;
                Click(p,"install"); Require(installs==0,"declined install");
                Program.DialogUI.Reply=DialogResult.Yes;
                Click(p,"install"); Require(installs==1 && Field<Label>(p,"state").Text.Contains("暂时无法交接"),"busy gate");
                consent=false; p.RevokeConsent();
                Require(!Field<Button>(p,"install").Enabled,"revoked");
            }
            using(var p=new UpdatePanel(null,checkOnly:true)) {
                var handle=Field<RichTextBox>(p,"notes").Handle; Check(p,"offer","最新版本");
                Click(p,"download");
                Require(Field<RichTextBox>(p,"notes").SelectedText==UpdateBuildInfo.ManualDownloadUrl,"official address");
                Require(!Field<Button>(p,"install").Enabled && installs==1,"portable install");
            }
            using(var p=new UpdatePanel(null)) {
                Check(p,"offer","最新版本");
                Click(p,"cancel");
                Require(p.IsDisposed && installs==1,"defer");
            }
            Console.WriteLine("PASS current, pending, latest, retry, withdrawn, notes, no notes, decline, stage, install confirmation, busy, revoke, manual URL, defer");
            return 0;
        } catch(Exception e) { Console.Error.WriteLine(e);return 1; }
    }
}
