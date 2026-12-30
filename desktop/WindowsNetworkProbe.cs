using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using Microsoft.Win32;

internal sealed class LinkSample
{
    internal string Route;
    internal long Timestamp, Received, Sent;
    internal bool ProbedGateway;
    internal long? LatencyMs, RemoteMs;
    internal NetworkInterface Adapter;
    internal NetworkInterfaceType Type;
    internal System.Net.IPAddress Gateway;
    internal uint Index;
}

internal static class WindowsNetworkProbe
{
    [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
    private static extern uint GetBestInterface(uint destination, out uint index);

    internal static string ReadHotspot(Func<uint?,string> formatStatus)
    {
        try
        {
            const string winrt = ", Windows, ContentType=WindowsRuntime";
            Type network = Type.GetType("Windows.Networking.Connectivity.NetworkInformation" + winrt, true);
            Type profileType = Type.GetType("Windows.Networking.Connectivity.ConnectionProfile" + winrt, true);
            Type adapterType = Type.GetType("Windows.Networking.Connectivity.NetworkAdapter" + winrt, true);
            Type manager = Type.GetType("Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager" + winrt, true);
            var create = manager.GetMethods().First(m=>m.Name=="CreateFromConnectionProfile" && m.GetParameters().Length==1);
            var getAdapter = profileType.GetProperty("NetworkAdapter");
            var getIanaType = adapterType.GetProperty("IanaInterfaceType");
            var getMode = manager.GetProperty("TetheringOperationalState");
            bool upstreamOff = false, transitioning = false;
            var profiles = (System.Collections.IEnumerable)network.GetMethod("GetConnectionProfiles").Invoke(null, null);
            // The preferred Internet profile can be a TUN even while Windows shares Ethernet.
            // A confirmed On wins across profiles, regardless of their Internet reachability.
            foreach (object profile in profiles)
            {
                try
                {
                    object instance = create.Invoke(null, new[] { profile });
                    string mode = getMode.GetValue(instance, null).ToString();
                    if (mode == "On")
                    {
                        try
                        {
                            uint clients = Convert.ToUInt32(manager.GetProperty("ClientCount").GetValue(instance, null));
                            return formatStatus(clients);
                        }
                        catch (Exception) { return "热点已开启"; }
                    }
                    object adapter = getAdapter.GetValue(profile, null);
                    if (adapter == null) continue;
                    uint ianaType = Convert.ToUInt32(getIanaType.GetValue(adapter, null));
                    if (mode == "Off" && (ianaType == 6 || ianaType == 71)) upstreamOff = true;
                    if (mode == "InTransition") transitioning = true;
                }
                catch (Exception) { }
            }
            if (!transitioning && upstreamOff) return formatStatus(null);
        }
        catch (Exception) { }
        return "热点状态未知";
    }

    private static long? ProbeAddress(System.Net.IPAddress address)
    {
        if (address==null) return null;
        try
        {
            using (var ping = new Ping())
            {
                PingReply reply = ping.Send(address,650);
                if (reply.Status==IPStatus.Success) return reply.RoundtripTime;
            }
        }
        catch (PingException) { }
        catch (System.Net.Sockets.SocketException) { }
        catch (InvalidOperationException) { }
        return null;
    }

    internal static LinkSample ReadDefaultLink(LinkSample previous, bool probe, bool remote)
    {
        try
        {
            uint index;
            if (GetBestInterface(0, out index) != 0) return null;
            if (!probe && previous!=null && previous.Index==index && previous.Adapter!=null)
                return ReadCounters(previous.Adapter,index,previous.Gateway,previous.Route);
            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (adapter.OperationalStatus!=OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4)) continue;
                    var props = adapter.GetIPProperties();
                    var ipv4 = props.GetIPv4Properties();
                    if (ipv4==null || ipv4.Index!=index) continue;
                    var gateway = props.GatewayAddresses.Select(x=>x.Address).FirstOrDefault(address =>
                        address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork &&
                        !address.Equals(System.Net.IPAddress.Any));
                    var sample = ReadCounters(adapter,index,gateway,adapter.Id+"|"+gateway);
                    sample.ProbedGateway = probe;
                    if (probe)
                    {
                        sample.LatencyMs = ProbeAddress(gateway);
                        if (remote) sample.RemoteMs = ProbeAddress(System.Net.IPAddress.Parse("223.5.5.5"));
                    }
                    return sample;
                }
                catch (NetworkInformationException) { }
                catch (NotSupportedException) { }
                catch (InvalidOperationException) { }
            }
        }
        catch (Exception) { }
        return null;
    }
    private static LinkSample ReadCounters(NetworkInterface adapter,uint index,System.Net.IPAddress gateway,string route)
    {
        var counters = adapter.GetIPStatistics();
        return new LinkSample { Route = route, Timestamp=Stopwatch.GetTimestamp(),
            Index=index, Type=adapter.NetworkInterfaceType, Adapter=adapter, Gateway=gateway, Received=counters.BytesReceived, Sent=counters.BytesSent };
    }

    internal static string MonitorSummary()
    {
        try
        {
            using (var key=Registry.LocalMachine.OpenSubKey(@"SOFTWARE\CheZhiTech\HotspotDnsMonitor"))
            {
                if (key==null) return "未检测到热点 DNS 监控配置";
                var outcome=key.GetValue("LastOutcome") as string;
                string text;
                switch (outcome)
                {
                    case "healthy": text="已匹配，解析正常"; break;
                    case "recovered": text="已恢复"; break;
                    case "hotspot-not-enrolled": text="热点或上游与登记不符"; break;
                    case "hotspot-inactive-or-unsupported": text="未开启或不支持"; break;
                    case "upstream-unavailable": text="上游解析异常"; break;
                    case "automatic-repair-already-attempted": case "automatic-repair-cooldown": text="已尝试恢复，等待复查"; break;
                    case null: return "检测到监控配置，尚无新版检查记录";
                    default: text="未确认恢复，请检查热点"; break;
                }
                DateTimeOffset time,repair;
                string stamp=DateTimeOffset.TryParse(key.GetValue("LastCheckUtc") as string,out time) ?
                    time.LocalDateTime.ToString("MM-dd HH:mm") : "时间未知";
                return "热点 DNS 上次检查 "+stamp+" · "+text+
                    (DateTimeOffset.TryParse(key.GetValue("LastAttemptUtc") as string,out repair) ?
                    "\r\n上次尝试恢复 "+repair.LocalDateTime.ToString("MM-dd HH:mm") : "");
            }
        }
        catch (Exception) { return "无法读取热点监控状态"; }
    }
}
