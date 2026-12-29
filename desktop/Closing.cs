using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using Microsoft.Win32;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class Program
{
    internal sealed partial class MainWindow
    {
        private void OnClosing(object sender, FormClosingEventArgs e)
        {
#if CHEZHI_DESKTOP_HANDOFF
            if (updateHandoff != null)
            {
                var handoff = updateHandoff;
                updateHandoff = null;
                using (handoff)
                {
                    if (e.CloseReason == CloseReason.UserClosing && exitRequested && IsIdleForUpdate()
#if CHEZHI_PUBLIC_FIRST_INSTALL
                        && PublicChoiceValid(publicHandoffConsent)
#endif
                        )
                    {
                        try
                        {
                            handoff.ApproveExit();
                            userStopped = true;
                            taskGeneration++;
                            return;
                        }
                        catch (IOException) { }
                        catch (InvalidOperationException) { }
                    }
                }
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    exitRequested = false;
                    SetStatus("安装交接已取消。请结束认证或服务操作后重试。", ToneWarn);
                    return;
                }
            }
#endif
            if (e.CloseReason == CloseReason.UserClosing && !exitRequested)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            if (e.CloseReason == CloseReason.WindowsShutDown || e.CloseReason == CloseReason.TaskManagerClosing)
            {
                userStopped = true; taskGeneration++; retryTimer.Stop(); activeTask = null;
                try { if (running != null && !running.HasExited) RequestStop(running); } catch { }
                return;
            }
            if (serviceBusy) { e.Cancel = true; exitRequested = false; RefreshOperationPermissions(); SetStatus("正在处理服务操作，请稍候……", ToneWarn, true); return; }
            if (running == null || running.HasExited) { userStopped = true; taskGeneration++; retryTimer.Stop(); activeTask = null; return; }
            e.Cancel = true;
            if (!stopping && DialogUI.Show(this, "退出将断开校园网认证，共享的热点也会断网。确定退出？", "退出澈知科技", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, confirm:"退出") != DialogResult.Yes) { exitRequested = false; RefreshOperationPermissions(); return; }
            // 核心可能在确认框期间已自行退出 (确认框会泵消息): 此时无需再等待, 直接放行关闭
            if (running.HasExited) { stopping = false; e.Cancel = false; return; }
            userStopped = true; retryTimer.Stop(); // 确认退出=停止意图：取消待执行的自动重试
            closingAfterStop = true;
            ShowFromTray();
            try { BeginStop(); } catch { exitRequested = false; closingAfterStop = false; RefreshOperationPermissions(); SetStatus("停止请求发送失败，窗口将保持开启。", ToneFail); }
        }
    }
}
