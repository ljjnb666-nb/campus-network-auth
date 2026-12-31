using System;

// One center per desktop session. Delivery and tray lifetime belong to the view.
internal sealed class NotificationCenter
{
    private bool offline, announced;
    internal string LastRecovery { get; private set; }

    internal void BeginConnection()
    {
        offline = announced = false;
        LastRecovery = null;
    }

    internal string Disconnected(DesktopPreferences settings, int attempts)
    {
        offline = true;
        return settings.NotifyOffline && settings.Reconnect && attempts < ConnectionRecovery.Limit ?
            "网络探测失败，等待认证进程退出后重试。" : null;
    }

    internal string Online(DesktopPreferences settings, DateTime time)
    {
        if (offline) LastRecovery = "最近恢复 " + time.ToString("HH:mm");
        string message = offline && settings.NotifyRestored ? "网络已恢复，互联网可用。" :
            !offline && !announced && settings.NotifyConnected ? "互联网连接正常。" : null;
        offline = false;
        announced = true;
        return message;
    }

    private string last;
    private long lastAt;
    internal bool Admit(string text, long now)
    {
        if (String.IsNullOrEmpty(text) || (last == text && now >= lastAt && now-lastAt < 30000)) return false;
        last = text;
        lastAt = now;
        return true;
    }
}
