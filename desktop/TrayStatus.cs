using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

internal static partial class Program
{
    internal sealed partial class MainWindow
    {
        private ToolStripItem traySummary, trayConnect;
        private Icon stateIcon;
        private Color lastBadge;
        private string lastNotice;
        private long lastNoticeAt;
        private bool wasOffline, notifiedConnection, hideAfterStartup;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        private void RefreshTray()
        {
            if (resourcesDisposed || traySummary==null) return;
            bool online=state.Network==ConnectionStates.NetworkState.InternetAvailable;
            string title=state.PillText+(online ? " · 互联网可用" :
                state.Auth==ConnectionStates.AuthState.Authenticated ? " · 网络待确认" : "");
            traySummary.Text=title;
            string text="澈知 · "+title;
            if(counters.InSession) text+="\n在线 "+(int)onlineClock.Elapsed.TotalHours+" 小时 "+onlineClock.Elapsed.Minutes+" 分";
            if (lastHotspotCheck.HasValue) text+="\n"+hotspotSummary+" · "+lastHotspotCheck.Value.ToString("MM-dd HH:mm");
            tray.Text=text.Length<=63 ? text : text.Substring(0,62)+"…";
            Color badge=state.Auth==ConnectionStates.AuthState.Failed ? DesktopTheme.ToneFail :
                state.Auth==ConnectionStates.AuthState.RetryScheduled || (!online && counters.InSession) ? DesktopTheme.ToneWarn :
                state.PillBusy ? DesktopTheme.ToneBusy : online ? DesktopTheme.ToneOk : DesktopTheme.ToneInfo;
            if (isSelfTest || lastBadge==badge) return;
            try
            {
                using (var image=new Bitmap(32,32))
                using (var g=Graphics.FromImage(image))
                using (var brush=new SolidBrush(badge))
                {
                    g.DrawIcon(appIcon ?? SystemIcons.Application,new Rectangle(0,0,32,32));
                    g.FillEllipse(Brushes.White,15,15,17,17);
                    g.FillEllipse(brush,17,17,13,13);
                    var handle=image.GetHicon();
                    try
                    {
                        using (var source=Icon.FromHandle(handle))
                        {
                            var icon=(Icon)source.Clone();
                            var previous=stateIcon;
                            tray.Icon=stateIcon=icon;
                            if(previous!=null) previous.Dispose();
                            lastBadge=badge;
                        }
                    }
                    finally { DestroyIcon(handle); }
                }
            }
            catch (Exception) { ArchiveCoreEvent("tray_icon_failed"); lastBadge=badge; }
        }

        private void Notice(string text, bool warning=false)
        {
            if (isSelfTest || resourcesDisposed || exitRequested || !tray.Visible) return;
            long now=evidenceClock.ElapsedMilliseconds;
            if (text==lastNotice && now-lastNoticeAt<30000) return;
            lastNotice=text; lastNoticeAt=now;
            try {
                tray.BalloonTipTitle=warning ? "澈知 · 需要处理" : "澈知科技";
                tray.BalloonTipText=text;
                tray.BalloonTipIcon=warning ? ToolTipIcon.Warning : ToolTipIcon.Info;
                tray.ShowBalloonTip(4000);
            } catch (Exception) { ArchiveCoreEvent("tray_notice_failed"); }
        }

        private void ConfirmOnline()
        {
            if(wasOffline) lastRecovery="最近恢复 "+DateTime.Now.ToString("HH:mm");
            if (wasOffline && preferences.NotifyRestored) Notice("网络已恢复，互联网可用。");
            else if (!wasOffline && !notifiedConnection && preferences.NotifyConnected) Notice("互联网连接正常。");
            wasOffline=false; notifiedConnection=true;
            if(hideAfterStartup && preferences.QuietStart && Visible && workspace==Workspace.Home &&
                !detail.Visible && !isSelfTest && tray.Visible && !exitRequested) HideToTray();
            hideAfterStartup=false;
        }
    }
}
