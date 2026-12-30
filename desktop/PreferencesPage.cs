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
    private readonly CheckBox QuietStart, CloseToTray, TrayHint, NotifyConnected, NotifyOffline, NotifyFailed, NotifyRestored;
    internal readonly ComboBox Theme;
    internal readonly CheckBox ExtendedWait;
    private readonly CheckBox rememberWindow, binaryUnits, latency, chart, retry, auto;

    internal PreferencesPage(DesktopPreferences preferences, bool startup,
        bool? updateSelection, bool updatesConfigured, string summary, string startupStatus, Action openAccount)
    {
        Window = PageControls.DetailPanel("偏好设置", out Body);
        var connection = new PageGroup(Body, "启动与连接");
        Login = PageControls.Option(connection, "登录时启动", "登录 Windows 后打开澈知。", startup);
        auto = PageControls.Option(connection, "自动连接", "启动后使用已保存的账号。切换服务仍需确认。", preferences.AutoConnect);
        retry = PageControls.Option(connection, "断线重试", "网络探测失败后最多重试两次。", preferences.Reconnect);
        ExtendedWait = PageControls.Option(connection,"延长断网等待","重试时若网线或 Wi-Fi 未恢复，最长等待从 1 分钟延长至 5 分钟。",preferences.ExtendedWait);
        ExtendedWait.Enabled=retry.Checked;
        retry.CheckedChanged+=delegate { ExtendedWait.Enabled=retry.Checked; };
        connection.Add("启动检查",startupStatus,PageControls.PageButton("账号设置",openAccount));
        var display = new PageGroup(Body, "外观与网络显示");
        Theme = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "界面主题" };
        Theme.Items.AddRange(new object[] { "明亮", "暗夜", "跟随系统" });
        Theme.SelectedIndex = (int)preferences.Theme;
        display.Add("界面主题", "选择后预览，保存后保留。跟随系统时同步 Windows 应用模式。", Theme);
        chart = PageControls.Option(display, "实时网速", "在主页显示最近 60 秒的上传和下载曲线。", preferences.Chart);
        rememberWindow=PageControls.Option(display,"记住窗口位置","在可用显示器上恢复上次窗口大小和位置。",preferences.RememberWindow);
        binaryUnits = PageControls.Option(display,"二进制流量单位","开启使用 KiB、MiB，关闭使用 KB、MB。",preferences.BinaryUnits);
        latency = PageControls.Option(display, "公网延迟", "联网时每 5 秒探测 223.5.5.5，关闭后显示网关延迟。", preferences.PublicPing);
        if (updateSelection.HasValue)
        {
            var updates = new PageGroup(Body, "软件更新");
            Updates = PageControls.Option(updates, "自动检查更新", "发现新版本时通知。下载与安装由你确认。", updateSelection.Value);
            Updates.Enabled = updatesConfigured;
        }
        var tray = new PageGroup(Body,"托盘与通知");
        QuietStart = PageControls.Option(tray,"启动后收进托盘","启动检查完成后收起，需确认或连接失败时保留窗口。",preferences.QuietStart);
        CloseToTray = PageControls.Option(tray,"关闭时收进托盘","关闭此项后，点击窗口关闭按钮将请求退出。",preferences.CloseToTray);
        TrayHint = PageControls.Option(tray,"首次收起提示","仅在首次收进托盘时提醒如何打开。",preferences.TrayHint);
        NotifyConnected = PageControls.Option(tray,"连接成功","首次确认互联网可用时通知。",preferences.NotifyConnected);
        NotifyOffline = PageControls.Option(tray,"断线提醒","网络探测耗尽时通知。",preferences.NotifyOffline);
        NotifyFailed = PageControls.Option(tray,"恢复失败","重试停止或认证失败时通知。",preferences.NotifyFailed);
        NotifyRestored = PageControls.Option(tray,"恢复成功","断线后重新联网时通知。",preferences.NotifyRestored);
        if (!String.IsNullOrEmpty(summary))
            new PageGroup(Body, "").Add("自动连接所需授权", summary);
        Body.Controls.Add(new Panel { Size = new Size(1, Body.Padding.Bottom + 10), Margin = Padding.Empty });
        Apply = PageControls.PanelButton("保存设置", primary:true);
        Cancel = PageControls.PanelButton("取消");
        foreach (var option in new[] {Login,Updates,QuietStart,CloseToTray,TrayHint,NotifyConnected,
            NotifyOffline,NotifyFailed,NotifyRestored,rememberWindow,binaryUnits,latency,chart,retry,auto,ExtendedWait})
            if (option != null) option.CheckedChanged += delegate { Apply.Text="保存设置"; };
        Theme.SelectedIndexChanged += delegate { Apply.Text="保存设置"; };
        var footer = new FlowLayoutPanel {
            Dock=DockStyle.Bottom, AutoSize=true, AutoSizeMode=AutoSizeMode.GrowAndShrink,
            WrapContents=false, Padding=new Padding(20,4,12,6), FlowDirection=FlowDirection.RightToLeft
        };
        footer.Controls.Add(Apply);
        footer.Controls.Add(Cancel);
        Window.Controls.Add(footer);
    }

    internal bool Changed(DesktopPreferences saved, bool login, bool? updates)
    {
        var draft=Selection();
        return login!=Login.Checked || (Updates!=null && updates!=Updates.Checked) ||
            saved.AutoConnect!=draft.AutoConnect || saved.Reconnect!=draft.Reconnect || saved.ExtendedWait!=draft.ExtendedWait ||
            saved.Chart!=draft.Chart || saved.PublicPing!=draft.PublicPing ||
            saved.QuietStart!=draft.QuietStart || saved.CloseToTray!=draft.CloseToTray ||
            saved.NotifyConnected!=draft.NotifyConnected || saved.NotifyOffline!=draft.NotifyOffline ||
            saved.NotifyFailed!=draft.NotifyFailed || saved.NotifyRestored!=draft.NotifyRestored ||
            saved.TrayHint!=draft.TrayHint || saved.BinaryUnits!=draft.BinaryUnits ||
            saved.RememberWindow!=draft.RememberWindow || saved.Theme!=draft.Theme;
    }

    internal DesktopPreferences Selection()
    {
        return new DesktopPreferences(latency.Checked, chart.Checked, retry.Checked, auto.Checked,
            quietStart:QuietStart.Checked, closeToTray:CloseToTray.Checked, trayHint:TrayHint.Checked,
            notifyConnected:NotifyConnected.Checked, notifyOffline:NotifyOffline.Checked,
            notifyFailed:NotifyFailed.Checked, notifyRestored:NotifyRestored.Checked, binaryUnits:binaryUnits.Checked,
            rememberWindow:rememberWindow.Checked, theme:(ThemeMode)Theme.SelectedIndex, extendedWait:ExtendedWait.Checked);
    }

    internal void Reload(DesktopPreferences preferences)
    {
        QuietStart.Checked = preferences.QuietStart;
        CloseToTray.Checked = preferences.CloseToTray;
        TrayHint.Checked = preferences.TrayHint;
        NotifyConnected.Checked = preferences.NotifyConnected;
        NotifyOffline.Checked = preferences.NotifyOffline;
        NotifyFailed.Checked = preferences.NotifyFailed;
        NotifyRestored.Checked = preferences.NotifyRestored;
        rememberWindow.Checked = preferences.RememberWindow;
        Theme.SelectedIndex = (int)preferences.Theme;
        binaryUnits.Checked = preferences.BinaryUnits;
        latency.Checked = preferences.PublicPing;
        chart.Checked = preferences.Chart;
        retry.Checked = preferences.Reconnect;
        ExtendedWait.Checked = preferences.ExtendedWait;
        auto.Checked = preferences.AutoConnect;
    }
}
