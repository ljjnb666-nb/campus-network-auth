using System;
using System.Drawing;
using System.Windows.Forms;

// The host owns navigation and persistence. This page only edits a draft.
internal sealed class PreferencesPage
{
    internal readonly Form Window;
    internal readonly FlowLayoutPanel Body;
    internal readonly Button Apply, Cancel;
    internal readonly CheckBox Login, Updates;
    private readonly CheckBox latency, chart, retry, auto;

    internal PreferencesPage(DesktopPreferences preferences, bool startup,
        bool? updateSelection, bool updatesConfigured, string summary)
    {
        Window = PageControls.DetailPanel("偏好设置", out Body);
        var connection = new PageGroup(Body, "启动与连接");
        Login = PageControls.Option(connection, "登录时启动", "登录 Windows 后打开澈知。", startup);
        auto = PageControls.Option(connection, "自动连接", "启动后使用已保存的账号。切换服务仍需确认。", preferences.AutoConnect);
        retry = PageControls.Option(connection, "断线重试", "网络探测失败后最多重试两次。", preferences.Reconnect);
        var display = new PageGroup(Body, "网络显示");
        chart = PageControls.Option(display, "实时网速", "在主页显示最近 60 秒的上传和下载曲线。", preferences.Chart);
        latency = PageControls.Option(display, "公网延迟", "联网时每 5 秒探测 223.5.5.5，关闭后显示网关延迟。", preferences.PublicPing);
        if (updateSelection.HasValue)
        {
            var updates = new PageGroup(Body, "软件更新");
            Updates = PageControls.Option(updates, "自动检查更新", "发现新版本时通知。下载与安装由你确认。", updateSelection.Value);
            Updates.Enabled = updatesConfigured;
        }
        if (!String.IsNullOrEmpty(summary))
            new PageGroup(Body, "").Add("自动连接所需授权", summary);
        Body.Controls.Add(new Panel { Size = new Size(1, Body.Padding.Bottom + 10), Margin = Padding.Empty });
        Apply = PageControls.PanelButton("保存设置", primary:true);
        Cancel = PageControls.PanelButton("取消");
        var footer = new FlowLayoutPanel {
            Dock=DockStyle.Bottom, AutoSize=true, AutoSizeMode=AutoSizeMode.GrowAndShrink,
            WrapContents=false, Padding=new Padding(20,4,12,6), FlowDirection=FlowDirection.RightToLeft
        };
        footer.Controls.Add(Apply);
        footer.Controls.Add(Cancel);
        Window.Controls.Add(footer);
    }

    internal DesktopPreferences Selection()
    {
        return new DesktopPreferences(latency.Checked, chart.Checked, retry.Checked, auto.Checked);
    }

    internal void Reload(DesktopPreferences preferences)
    {
        latency.Checked = preferences.PublicPing;
        chart.Checked = preferences.Chart;
        retry.Checked = preferences.Reconnect;
        auto.Checked = preferences.AutoConnect;
    }
}
