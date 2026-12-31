using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Standalone panel fixture. Never invokes the real helper, downloads or installs.
internal static class UpdateBuildInfo { internal const string Version = "fixture"; }
internal class DesktopUpdateSpaceException : Exception { }
internal class DesktopUpdatePermissionsException : Exception { }
internal static class UpdateHelper
{
    internal static int Scenario;
    internal static Task AwaitCancellation(Task prior,CancellationToken token) { return prior; }
    internal static Task<UpdateOffer> QueryCore(UpdateOffer approved,IProgress<UpdateTransfer> progress,
        CancellationToken token,Action<UpdateCheckResult> report)
    {
        if (Scenario == 0) throw new System.IO.IOException();
        if (Scenario == 1) throw new OperationCanceledException();
        report(new UpdateCheckResult { result="no-release" });
        return Task.FromResult(Scenario == 2 ? null :
            new UpdateOffer { version="fixture",offer_sha256=Scenario==3 ? "same" : "changed" });
    }
}

internal static class UpdateRetentionSmoke
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    [STAThread] static int Main()
    {
        for (int i=0; i<5; i++)
        {
            UpdateHelper.Scenario=i;
            var offer = new UpdateOffer { version="fixture",offer_sha256="same" };
            using (var panel = new UpdatePanel(offer, onInstall: value => Task.FromResult(false)))
            {
                panel.ShowInTaskbar=false;
                panel.Opacity=0;
                panel.Show();
#if CHEZHI_LICENSED
                var state=(Label)typeof(UpdatePanel).GetField("state",Hidden).GetValue(panel);
                var notes=(RichTextBox)typeof(UpdatePanel).GetField("notes",Hidden).GetValue(panel);
                panel.Size=panel.MinimumSize;
                foreach (bool dark in new[]{true,false})
                {
                    DesktopTheme.Dark=dark;
                    state.Text="更新已核验，正在停止认证。正常退出后将自动安装，交接剩余约 125 秒。请等待当前认证任务正常退出。";
                    state.Parent.PerformLayout();
                    if (state.Height<state.GetPreferredSize(new System.Drawing.Size(state.Width,0)).Height ||
                        state.Bottom>notes.Top || notes.Height<notes.Font.Height || notes.BackColor!=DesktopTheme.CardBgColor ||
                        notes.ForeColor!=DesktopTheme.Ink || state.BackColor!=notes.BackColor)
                        throw new Exception("Update status clipped or stale palette: "+state.Bounds+" notes "+notes.Bounds);
                    int expanded=state.Height;
                    state.Text="正在检查";
                    state.Parent.PerformLayout();
                    if (state.Height>=expanded) throw new Exception("Update status did not shrink");
                }
#endif
                var install=(Button)typeof(UpdatePanel).GetField("install",Hidden).GetValue(panel);
                install.Visible=install.Enabled=true;
                var check=(Task)typeof(UpdatePanel).GetMethod("Check",Hidden).Invoke(panel,null);
                if (!check.IsCompleted || check.IsFaulted || install.Enabled != (i==0 || i==1 || i==3)) return 1;
                panel.RevokeConsent();
                if (install.Enabled) return 2;
            }
        }
        for (int i=0; i<5; i++)
        {
            UpdateHelper.Scenario=i;
            using (var panel = new UpdatePanel(null, onInstall: value => Task.FromResult(false)))
            {
                bool cleared=false;
                panel.SaveDownload=value => cleared=value==null;
                panel.RestoreDownload(new UpdateOffer {version="fixture",offer_sha256="same"});
                panel.ShowInTaskbar=false;
                panel.Opacity=0;
                panel.Show();
                Application.DoEvents();
                var install=(Button)typeof(UpdatePanel).GetField("install",Hidden).GetValue(panel);
                if (install.Enabled != (i==3) || cleared != (i==2 || i==4)) return 3;
                if (i==0 || i==1)
                {
                    UpdateHelper.Scenario=3;
                    var check=(Task)typeof(UpdatePanel).GetMethod("Check",Hidden).Invoke(panel,null);
                    if (!check.IsCompleted || check.IsFaulted || !install.Enabled) return 4;
                }
                panel.RevokeConsent();
                if (install.Enabled || !cleared) return 5;
            }
        }
        Console.WriteLine("UPDATE_RETENTION_PASS cases=10");
        return 0;
    }
}
