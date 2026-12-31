using System;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

// Captured on the UI thread before probing. Never relabel a result with a
// newer authentication state, even if the interface itself did not change.
internal struct DiagnosticContext
{
    internal readonly int Epoch;
    private readonly int generation;
    private readonly ConnectionStates.AuthState auth;
    private readonly ConnectionStates.NetworkState network;
    internal readonly bool Online, Suspended;
    internal DiagnosticContext(int epoch, int generation, ConnectionStates.AuthState auth,
        ConnectionStates.NetworkState network, bool online, bool suspended)
    {
        Epoch=epoch; this.generation=generation; this.auth=auth; this.network=network;
        Online=online; Suspended=suspended;
    }
    internal bool Matches(DiagnosticContext current)
    {
        return !Suspended && !current.Suspended && Epoch==current.Epoch && generation==current.generation &&
            auth==current.auth && network==current.network && Online==current.Online;
    }
}

internal sealed class NetworkDiagnostics
{
    internal readonly NetworkSampler<LinkSample> Links=new NetworkSampler<LinkSample>();
    internal readonly NetworkSampler<string> Hotspots=new NetworkSampler<string>();
    private readonly NetworkSampler<bool?> dnsSampler=new NetworkSampler<bool?>();
    private readonly NetworkSampler<string> monitorSampler=new NetworkSampler<string>();
    private readonly Func<LinkSample> readLink;
    private readonly Func<string> readHotspot,readMonitor;
    private readonly Func<bool?> resolve;
    internal NetworkDiagnostics(Func<LinkSample> link, Func<string> hotspot, Func<string> monitor, Func<bool?> dns)
    {
        readLink=link; readHotspot=hotspot; readMonitor=monitor; resolve=dns;
    }

    private Task<NetworkReport> pending;
    private DiagnosticContext source;
    private long recorded;
    private string reportText;
    internal bool Busy { get { return pending!=null && !pending.IsCompleted; } }
    internal void Invalidate() { reportText=null; pending=null; }
    internal Task<NetworkReport> Start(DiagnosticContext context)
    {
        if (Busy || context.Suspended) return Task.FromResult<NetworkReport>(null);
        Invalidate();
        source=context;
        return pending=QueryAsync(context.Epoch);
    }

    internal bool Publish(Task<NetworkReport> work, DiagnosticContext current, long now, string text)
    {
        if (work==null || work!=pending || work.Status!=TaskStatus.RanToCompletion) return false;
        pending=null;
        if (work.Result==null || !source.Matches(current)) return false;
        recorded=now;
        reportText=text;
        return true;
    }

    internal string Current(DiagnosticContext current, long now)
    {
        if (!source.Matches(current) || (reportText!=null && (now<recorded || now-recorded>=60000))) Invalidate();
        return reportText;
    }

    internal static string Latency(long? ms)
    {
        return !ms.HasValue ? "—" : ms.Value == 0 ? "<1 ms" : ms.Value + " ms";
    }
    private async Task<NetworkReport> QueryAsync(int epoch)
    {
        var report=new NetworkReport { Adapter="未读到默认 IPv4 路由" };
        var route=Links.ReadAsync(readLink,epoch);
        var hotspot=Hotspots.ReadAsync(readHotspot,epoch);
        var monitor=monitorSampler.ReadAsync(readMonitor,epoch);
        var dns=dnsSampler.ReadAsync(resolve,epoch,3000);
        var link=await route;
        report.RouteUnknown=link==null && (Links.TimedOut || Links.Busy);
        if (report.RouteUnknown) report.Adapter="网卡查询尚未完成，无法确认路由";
        if(link!=null)
        {
            var type=link.Type;
            report.HasRoute=true;
            report.Virtual=type==NetworkInterfaceType.Tunnel || (int)type==53;
            report.Adapter="默认 IPv4 路由 · "+(report.Virtual ? "虚拟接口 " : "接口 ")+link.Index+
                (link.ProbedGateway ? " · 网关延迟 "+Latency(link.LatencyMs) : " · 本次未测网关延迟");
        }
        bool? resolved=await dns;
        report.Resolved=resolved==true;
        report.Dns=report.Resolved ? "测试域名解析成功" : resolved==false ? "未返回地址" :
            dnsSampler.TimedOut ? "响应超时" : "解析失败";
        report.Hotspot=await hotspot ?? "热点查询超时或尚未完成";
        report.Monitor=await monitor ?? "热点监控查询超时或尚未完成";
        return report;
    }
    private static string SampleStatus<T>(NetworkSampler<T> slot)
    {
        string status=slot.Busy && slot.WaitingSeconds>0 ? (slot.TimedOut ? "超时，等待系统返回 " : "采样中 ")+slot.WaitingSeconds+" 秒" :
            slot.TimedOut ? "超时，等待重新采样" : "空闲";
        return status+"（累计超时 "+slot.Timeouts+" 次）";
    }

    internal string SamplingSummary()
    {
        return "网卡 "+SampleStatus(Links)+" · 热点 "+SampleStatus(Hotspots)+
            "\r\nDNS "+SampleStatus(dnsSampler)+" · 热点监控 "+SampleStatus(monitorSampler);
    }
}
