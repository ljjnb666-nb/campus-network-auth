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
                var install=(Button)typeof(UpdatePanel).GetField("install",Hidden).GetValue(panel);
                install.Visible=install.Enabled=true;
                var check=(Task)typeof(UpdatePanel).GetMethod("Check",Hidden).Invoke(panel,null);
                if (!check.IsCompleted || check.IsFaulted || install.Enabled != (i==0 || i==1 || i==3)) return 1;
                panel.RevokeConsent();
                if (install.Enabled) return 2;
            }
        }
        Console.WriteLine("UPDATE_RETENTION_PASS cases=5");
        return 0;
    }
}
