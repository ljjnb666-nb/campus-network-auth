internal sealed class NetworkReport
{
    internal string Adapter { get; set; }
    internal string Dns { get; set; }
    internal string Hotspot { get; set; }
    internal string Monitor { get; set; }
    internal bool HasRoute, Virtual, Resolved, RouteUnknown;

    internal string Advice(bool internet)
    {
        if(RouteUnknown) return "网卡状态待确认，请等系统查询结束后重测。";
        if(!HasRoute) return "未找到默认 IPv4 路由。先检查网线、Wi-Fi 和地址分配。";
        if(!Resolved) return "电脑 DNS 测试未通过。请检查网络接入和 DNS 配置后重测。";
        if(!internet) return "电脑 DNS 有响应，互联网可达性仍待确认。请核对校园网认证状态。";
        if(Hotspot=="热点已关闭") return "电脑互联网可用。如需共享，请在 Windows 设置中开启热点。";
        if(Hotspot=="热点 0 台") return "热点已开启，暂无设备。请核对手机连接的热点名称。";
        if(Virtual) return "默认路由为虚拟接口，请核对 Windows 实际共享来源和设备 DNS。";
        return "电脑互联网可用。若手机不能上网，请核对共享来源、手机地址与 DNS，并在手机上单独测试。";
    }
}
