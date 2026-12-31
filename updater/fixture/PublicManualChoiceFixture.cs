using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// No real updater, network, registry or installation. The helper is pinned by the test runner.
internal static class DialogUI {
    internal static int Prompts;
    internal static string LastPrompt;
    internal static DialogResult Reply;
    internal static Button ActionButton(string text,bool primary=false) { return new Button { Text=text }; }
    internal static void Frame(Form f,string title,int w,int h,Control body,params Button[] actions) {
        f.AccessibleName = title;
        f.ClientSize = new System.Drawing.Size(w,h);
        f.Controls.Add(body);
        foreach(var button in actions) f.Controls.Add(button);
    }
    internal static DialogResult Show(Form owner,string text,string title,MessageBoxButtons buttons,MessageBoxIcon icon,
        MessageBoxDefaultButton defaultButton=MessageBoxDefaultButton.Button1,string confirm=null) {
        LastPrompt=text; Prompts++;
        return Reply;
    }
}
internal sealed class DesktopUpdateSpaceException : IOException {}
internal sealed class DesktopUpdatePermissionsException : IOException {}
internal static class ManualChoice {
    static T Field<T>(Form panel,string name) {
        return (T)panel.GetType().GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).GetValue(panel);
    }
    static void Click(UpdatePanel p,string name) {
        Button button=Field<Button>(p,name);
        Require(button.Enabled,name+" disabled");
        typeof(Button).GetMethod("OnClick",BindingFlags.Instance|BindingFlags.NonPublic).Invoke(button,new object[]{EventArgs.Empty});
    }
    static void Wait(UpdatePanel p, int seconds=10) {
        Until(() => Field<object>(p,"operation")==null,seconds,"timed out");
    }
    static void Until(Func<bool> done,int seconds,string message) {
        var elapsed=Stopwatch.StartNew();
        while(!done() && elapsed.Elapsed.TotalSeconds<seconds) { Application.DoEvents(); Thread.Sleep(10); }
        Require(done(),message);
    }
    static void Download(UpdatePanel panel, Action<Form> assertAndClose) {
        Exception failure = null;
        using (var watch = new System.Windows.Forms.Timer { Interval = 30 }) {
            watch.Tick += delegate {
                var dialog = Field<Form>(panel,"downloadDialog");
                if (dialog == null || !dialog.Visible) return;
                watch.Stop();
                try { assertAndClose(dialog); } catch (Exception ex) { failure = ex; }
                finally { dialog.Close(); }
            };
            watch.Start();
            Click(panel,"download");
        }
        if (failure != null) throw failure;
    }
    static bool HelperIdle() {
        return (int)typeof(UpdateHelper).GetField("helperInUse",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null)==0;
    }
    static void StartHangingCheck(UpdatePanel panel,int starts) {
        Environment.SetEnvironmentVariable("MANUAL_FIXTURE","hang");
        Click(panel,"check");
        Until(() => File.Exists("helper-starts") && File.ReadAllLines("helper-starts").Length==starts,5,"child did not start");
    }
    static void CheckTermination() {
        using(var panel=new UpdatePanel(null)) {
            StartHangingCheck(panel,1);
            var elapsed=Stopwatch.StartNew();
            Click(panel,"cancel");
            Require(panel.IsDisposed && elapsed.ElapsedMilliseconds<750,"closing blocked on real helper cleanup");
            Until(HelperIdle,5,"real termination did not release helper");
        }
        var queued=new TaskCompletionSource<bool>();
        using(var stopEntered=new ManualResetEventSlim())
        using(var finishStop=new ManualResetEventSlim())
        using(var panel=new UpdatePanel(null,priorOperation:queued.Task)) {
            UpdateHelper.FixtureTerminateHelper=process => {
                stopEntered.Set();
                finishStop.Wait(TimeSpan.FromSeconds(10));
                throw new System.ComponentModel.Win32Exception(5);
            };
            try {
                var elapsed=Stopwatch.StartNew();
                Task.Delay(2000).ContinueWith(_ => queued.SetResult(true));
                StartHangingCheck(panel,2);
                Wait(panel,20);
                Require(elapsed.Elapsed.TotalSeconds>=14 && elapsed.Elapsed.TotalSeconds<17,"check missed its deadline");
                Require(Field<Label>(panel,"state").Text.Contains("检查超时"),"missing timeout");
                Until(() => stopEntered.IsSet,3,"background termination was not attempted");
                Require(!HelperIdle(),"helper was unlocked before exit");
                var retry=Stopwatch.StartNew();
                Click(panel,"check");
                Require(Field<object>(panel,"operation")==null && retry.ElapsedMilliseconds<750 &&
                    Field<Label>(panel,"state").Text.Contains("仍在结束"),"retry did not return promptly");
                Require(File.ReadAllLines("helper-starts").Length==2,"duplicate process");
                finishStop.Set();
                File.WriteAllText("helper-release","");
                Until(HelperIdle,5,"helper did not release after exit");
                Require(Field<RichTextBox>(panel,"notes").Text.Length==0 &&
                    Field<Label>(panel,"state").Text.Contains("仍在结束") &&
                    !Field<Button>(panel,"download").Enabled,"late result was adopted");
                Console.WriteLine("PASS real child termination, stalled and failed termination, queue and process share one deadline, responsive retry gate");
                Check(panel,"same","已是最新版");
            } finally {
                finishStop.Set();
                File.WriteAllText("helper-release","");
                Until(HelperIdle,5,"fixture child still active");
                UpdateHelper.FixtureTerminateHelper=null;
            }
        }
    }
    static void Require(bool b,string m) { if(!b) throw new Exception(m); }
    static void Check(UpdatePanel p,string mode,string expected) {
        Environment.SetEnvironmentVariable("MANUAL_FIXTURE",mode);
        Click(p,"check");
        var state=Field<Label>(p,"state");
        Require(state.Text.Contains("正在检查"),"missing pending state");
        Require(!Field<Button>(p,"check").Enabled && !Field<Button>(p,"download").Enabled,"actions enabled during check");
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
            var held=new TaskCompletionSource<bool>();
            using (var pending=new UpdatePanel(null,priorOperation:held.Task)) {
                var elapsed=Stopwatch.StartNew();
                Click(pending,"check");
                Wait(pending,20);
                Require(!held.Task.IsCompleted && Field<Label>(pending,"state").Text.Contains("检查超时"),"background wait did not time out");
                Console.WriteLine("Pending background check timed out after {0:F2}s",elapsed.Elapsed.TotalSeconds);
                Click(pending,"check");
                Require(Field<object>(pending,"operation")==null && Field<Label>(pending,"state").Text.Contains("仍在结束"),"queued retry did not return promptly");
                held.SetResult(true);
                Check(pending,"same","已是最新版");
            }
            int installs=0;
            bool consent=true;
            using(var p=new UpdatePanel(null,null,o=>{ installs++;return Task.FromResult(false); },()=>consent)) {
                var layout=(TableLayoutPanel)p.Controls[0];
                Require(layout.GetControlFromPosition(0,0).Text.Contains(UpdateBuildInfo.Version),"current version");
                Check(p,"latest","已是最新版");
                var notes=Field<RichTextBox>(p,"notes");
                Check(p,"same","已是最新版");
                Require(notes.Text.Contains("版本 1.0.8") && notes.Text.Contains("修复托盘恢复；新增手动更新选择"),"current notes");
                Require(!Field<Button>(p,"download").Enabled && !Field<Button>(p,"install").Enabled && !File.Exists("staged"),"current release became actionable");
                Check(p,"same-empty","已是最新版");
                Require(notes.Text.Contains("暂无更新说明"),"missing current notes fallback");
                Check(p,"wrong-current","重试");
                Require(notes.Text.Length==0,"mismatched notes leaked");
                Check(p,"not-applicable","没有适用的更新");
                Require(notes.Text.Contains("暂无更新说明"),"ineligible release notes");
                Check(p,"withdrawn","没有已发布版本");
                Check(p,"empty","最新版本 1.0.9");
                Require(Field<RichTextBox>(p,"notes").Text.Contains("暂无更新说明"),"fallback");
                Check(p,"offer","最新版本 1.0.9");
                Require(notes.Text.Contains("修复手动更新") && !notes.Text.Contains("修复托盘恢复"),"new release notes");
                Check(p,"error","重试");
                Require(notes.Text.Length==0,"stale notes survived failed check");
                Check(p,"offer","最新版本 1.0.9");
                Require(DialogUI.Prompts==0 && installs==0,"check had side effects");
                Require(!notes.Text.Contains("example.invalid") && !notes.Text.Contains("https://"),"URL in notes");
                Require(Field<Button>(p,"download").Text=="下载更新","incorrect download action");
                Environment.SetEnvironmentVariable("MANUAL_FIXTURE","interrupted");
                Download(p, dialog => {
                    Until(() => Field<Label>(dialog,"networkState").Text.Contains("秒后重连"),3,"no reconnection status");
                    Require(Field<ProgressBar>(dialog,"transferBar").Value==500 && Field<Label>(dialog,"transferDetail").Text.Contains("50"),"incorrect progress");
                    Require(!Field<Button>(dialog,"primary").Visible,"unexpected progress action");
                });
                Until(() => File.Exists("stage-cancelled") && HelperIdle(),3,"helper did not receive cancel signal");
                Require(!File.Exists("staged") && Field<Button>(p,"download").Enabled,"cancel did not offer download resume");
                Environment.SetEnvironmentVariable("MANUAL_FIXTURE","invalid");
                Download(p, dialog => {
                    Until(() => Field<Label>(dialog,"networkState").Text.Contains("签名校验"),3,"missing signature failure");
                    var retry = Field<Button>(dialog,"primary");
                    Require(retry.Visible && retry.Text=="重试下载" && !Field<Button>(p,"install").Enabled,"invalid package became installable");
                    Environment.SetEnvironmentVariable("MANUAL_FIXTURE","offer");
                    retry.PerformClick();
                    Until(() => Field<Label>(dialog,"networkState").Text.Contains("校验通过"),3,"retry did not finish");
                });
                Require(File.Exists("staged") && installs==0 && DialogUI.Prompts==0 && Field<Button>(p,"install").Enabled,"stage");
                DialogUI.Reply=DialogResult.No;
                Click(p,"install"); Require(installs==0,"declined install");
                Require(DialogUI.LastPrompt.Contains("断网") && DialogUI.LastPrompt.Contains("自动停止认证") &&
                    DialogUI.LastPrompt.Contains("安装并重启"), "disconnect warning");
                DialogUI.Reply=DialogResult.Yes;
                Click(p,"install"); Require(installs==1 && Field<Label>(p,"state").Text.Contains("暂时无法交接"),"busy gate");
                consent=false; p.RevokeConsent();
                Require(!Field<Button>(p,"install").Enabled,"revoked");
            }
            using(var p=new UpdatePanel(null,checkOnly:true)) {
                var handle=Field<RichTextBox>(p,"notes").Handle; Check(p,"offer","最新版本");
                Require(!Field<Button>(p,"download").Enabled && !Field<RichTextBox>(p,"notes").Text.Contains("https://"),"portable URL or action");
                Require(!Field<Button>(p,"install").Enabled && installs==1,"portable install");
            }
            using(var p=new UpdatePanel(null)) {
                Check(p,"offer","最新版本");
                Click(p,"cancel");
                Require(p.IsDisposed && installs==1,"defer");
            }
            CheckTermination();
            Console.WriteLine("PASS check-only modes, URL removal, real progress, reconnect, cancellation, retry, integrity failure, stage, install confirmation, busy, revoke, and defer");
            return 0;
        } catch(Exception e) { Console.Error.WriteLine(e);return 1; }
    }
}
