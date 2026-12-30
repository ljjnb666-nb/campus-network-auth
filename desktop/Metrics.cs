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
        private sealed class LinkSample
        {
            internal string Route;
            internal long Timestamp, Received, Sent;
            internal bool ProbedGateway;
            internal long? LatencyMs, RemoteMs;
            internal NetworkInterface Adapter;
            internal System.Net.IPAddress Gateway;
            internal uint Index;
        }

        [System.Runtime.InteropServices.DllImport("iphlpapi.dll")]
        private static extern uint GetBestInterface(uint destination, out uint index);

        private long lastIdleSample = -30000, lastHotspotSample = -15000;
        private readonly NetworkSampler<LinkSample> linkSampler = new NetworkSampler<LinkSample>();
        private readonly NetworkSampler<string> hotspotSampler = new NetworkSampler<string>();
        private long lastTrafficSuccess = -1, lastHotspotSuccess = -1;
        private readonly ThroughputGraph graph = new ThroughputGraph();
        private readonly Label totals = CreateMetricLabel("流量");
        private readonly Stopwatch onlineClock = new Stopwatch();
        private readonly TrafficCounters counters = new TrafficCounters(DateTime.Today);
        private long lastCounterSave;
        private Label hotspotReading, hotspotHealth;
        private void UpdateHotspotHealth()
        {
            if(hotspotHealth==null || resourcesDisposed) return;
            bool online=state.Network==ConnectionStates.NetworkState.InternetAvailable;
            hotspotHealth.Text=(online ? "电脑互联网可用。" : "电脑联网待确认，请先检查校园网连接。")+
                (hotspotSummary=="热点已关闭" ? "如需共享，请开启移动热点。" :
                 hotspotSummary=="热点 0 台" ? "暂无设备，请核对手机连接的热点名称。" : "请核对共享来源，手机联网尚未验证。");
        }
        private Button recoverEntry;
        private DateTime? lastHotspotCheck;
        private string hotspotSummary = "热点待检查";
        private static FlowLayoutPanel SupportArea()
        {
            return new FlowLayoutPanel {Dock=DockStyle.Top,Visible=false,AutoSize=true,
                AutoSizeMode=AutoSizeMode.GrowAndShrink,FlowDirection=FlowDirection.TopDown,
                WrapContents=false,BackColor=DesktopTheme.FormBgColor,Padding=new Padding(0,10,0,0)};
        }
        private bool ForegroundMetrics { get { return Visible && WindowState != FormWindowState.Minimized && !operations.Suspended; } }
        private void SyncSampling()
        {
            if (resourcesDisposed || isSelfTest) return;
            metricsTimer.Stop();
            if (!ForegroundMetrics) { ResetLinkMetrics(); animTimer.Stop(); return; }
            metricsTimer.Start();
            if (pulseRequested) animTimer.Start();
            if (activeTask == null && !loadingCredentials) RefreshIdleOnShow();
        }
        private async void RefreshIdleOnShow()
        {
            if (!resourcesDisposed && !isSelfTest) await RunPreConnectCheckAsync(false,true);
        }
        private bool pulseRequested;
        private static string Latency(long? ms)
        {
            return !ms.HasValue ? "—" : ms.Value == 0 ? "<1 ms" : ms.Value + " ms";
        }
        private string Bytes(long value)
        {
            return FormatRate(0, value, 1, preferences.BinaryUnits).Replace("/s","");
        }
        private void StartCounting()
        {
            if (counters.InSession) return;
            counters.Start();
            onlineClock.Restart();
        }
        private void EndCounting()
        {
            counters.End();
            onlineClock.Reset();
        }
        private string trafficSource="尚无网卡采样";
        private Action refreshTraffic;
        private void RecordTraffic(LinkSample current)
        {
            lastTrafficSuccess=evidenceClock.ElapsedMilliseconds;
            trafficSource="默认接口 "+current.Index+" · "+DateTime.Now.ToString("MM-dd HH:mm:ss");
            if (!counters.Record(DateTime.Today, current.Route, current.Received, current.Sent)) return;
            if (refreshTraffic!=null) refreshTraffic();
            if (!isSelfTest && evidenceClock.ElapsedMilliseconds-lastCounterSave >= 60000) SaveCounters();
        }
        private void SaveCounters()
        {
            if (isSelfTest) return;
            lastCounterSave = evidenceClock.ElapsedMilliseconds;
            try
            {
                PreferenceStore.SaveDaily(counters);
            }
            catch (Exception) { ArchiveCoreEvent("traffic_save_failed"); }
        }

        private static string ReadHotspot()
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
                                return HotspotStatusText(clients, false, DirectAdapterState.Unknown);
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
                if (!transitioning && upstreamOff) return HotspotStatusText(null, true, DirectAdaptersState());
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

        private static LinkSample ReadDefaultLink(LinkSample previous, bool probe, bool remote)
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
                Index=index, Adapter=adapter, Gateway=gateway, Received=counters.BytesReceived, Sent=counters.BytesSent };
        }

        private static string FormatRate(long before, long after, double seconds, bool binary=false)
        {
            if (before < 0 || after < before || seconds <= 0 || seconds > 5) return "—";
            double rate = (after - before) / seconds;
            int divisor=binary ? 1024 : 1000;
            string[] units = binary ? new[] { "B/s", "KiB/s", "MiB/s", "GiB/s", "TiB/s" } : new[] { "B/s", "KB/s", "MB/s", "GB/s", "TB/s" };
            int unit = 0;
            while (rate >= divisor && unit < units.Length - 1) { rate /= divisor; unit++; }
            return rate.ToString(unit == 0 ? "0" : "0.0") + " " + units[unit];
        }

        internal bool CheckRecoveryProjection()
        {
            using (var sender = Process.GetCurrentProcess())
            {
                running = sender;
                try
                {
                    Action<string> send = token => { OnCoreStatus(sender, token); Application.DoEvents(); };
                    send("auth_start"); send("auth_ok"); send("network_online");
                    send("network_unknown"); send("network_online");
                    if (state.Auth != ConnectionStates.AuthState.Authenticated || !status.Text.Contains("互联网可达"))
                    { Console.WriteLine("RECOVERY_LOST_AUTH"); return false; }
                    send("network_required"); send("network_online");
                    const string expectedSession = "网络连接正常，已自动沿用现有校园网会话。";
                    if (state.Auth != ConnectionStates.AuthState.AuthenticatedBySession ||
                        state.PillText != "已联网" || status.Text != expectedSession) return false;
                    ExpireNetworkEvidence(networkEvidence.LastReceived + NetworkEvidence.LifetimeMs);
                    if (state.Network != ConnectionStates.NetworkState.Unknown) return false;
                    send("network_online");
                    if (state.Network != ConnectionStates.NetworkState.InternetAvailable ||
                        state.PillText != "已联网" || status.Text != expectedSession) return false;
                    send("network_required"); send("online");
                    if (state.Auth != ConnectionStates.AuthState.AuthenticatedBySession ||
                        state.PillText != "已联网" || status.Text != expectedSession) return false;
                    SetStatus("保存失败", DesktopTheme.ToneFail); send("network_online");
                    if (status.Text != "保存失败") return false;
                    long before = diagnostics.HeartbeatCount; int count = diagnostics.Count;
                    for (int i=0; i<220; i++) ArchiveCoreEvent("network_online");
                    if (diagnostics.Count != count || diagnostics.HeartbeatCount != before + 220 || !diagnostics.Events.Last().Contains("×")) return false;
                    Console.WriteLine("RECOVERY_PROJECTION_PASS");
                    return true;
                }
                finally { running = null; }
            }
        }

        internal bool CheckNetworkMetricsForTest()
        {
            using (var chart = new ThroughputGraph())
                if (!chart.CheckDrawingForTest()) return false;
            bool ok = FormatRate(0,1024,1,true) == 1.0.ToString("0.0")+" KiB/s" &&
                FormatRate(1000, 3000, 2) == 1.0.ToString("0.0") + " KB/s" &&
                FormatRate(1000, 1000, 1) == "0 B/s" && FormatRate(1000, 10, 1) == "—" &&
                FormatRate(1000, 3000, 0) == "—" && FormatRate(1000, 3000, 6) == "—" &&
                downloadRate.Text == "下行\r\n—" && uploadRate.Text == "上行\r\n—" &&
                gatewayLatency.Text == "网关延迟\r\n—" && !metricsTimer.Enabled;
            if (!ok || Latency(0)!="<1 ms" || Latency(null)!="—" || Latency(31)!="31 ms") return false;
            StartCounting();
            RecordTraffic(new LinkSample { Route="test", Received=100, Sent=200 });
            RecordTraffic(new LinkSample { Route="test", Received=350, Sent=280 });
            RecordTraffic(new LinkSample { Route="other", Received=30000, Sent=1230 });
            RecordTraffic(new LinkSample { Route="other", Received=0, Sent=0 });
            if (counters.DownToday!=250 || counters.UpToday!=80 || counters.DownSession!=250 || counters.UpSession!=80) return false;
            counters.RollDay(DateTime.Today.AddDays(-1));
            RecordTraffic(new LinkSample { Route="other", Received=30, Sent=14 });
            EndCounting();
            if (counters.DownToday!=0 || counters.UpToday!=0 || counters.DownSession!=280 || counters.UpSession!=94) return false;
            counters.ResetBaseline();
            lastTrafficSuccess=lastHotspotSuccess=0;
            lastHotspotCheck=DateTime.Now;
            previousLinkSample=new LinkSample();
            downloadRate.Text="fixture";
            ExpireSamples(30001);
            if (lastTrafficSuccess!=-1 || lastHotspotSuccess!=-1 || lastHotspotCheck.HasValue ||
                previousLinkSample!=null || downloadRate.Text!="下行\r\n—" || hotspotValue.Text!="待检查") return false;
            Console.WriteLine("SAMPLE_EXPIRY_PASS");
            Console.WriteLine("NETWORK_METRICS_PASS");
            return ok;
        }

        private void ResetLinkMetrics()
        {
            metricsGeneration++;
            graph.ResetGraph();
            previousLinkSample = null;
            lastGatewayProbe = 0;
            downloadRate.Text = "下行\r\n—";
            uploadRate.Text = "上行\r\n—";
            gatewayLatency.Text = (preferences.PublicPing ? "公网延迟" : "网关延迟")+"\r\n—";
            RefreshSessionMetrics();
        }

        private void RefreshSessionMetrics()
        {
            TimeSpan elapsed = onlineClock.Elapsed;
            string time = counters.InSession ? ((int)elapsed.TotalHours).ToString("00")+elapsed.ToString(@"\:mm\:ss") : "—";
            sessionTime.Text=time;
            hotspotValue.Text=lastHotspotCheck.HasValue ? hotspotSummary.Replace("热点","").Trim() : "待检查";
            daily.Text="今日设备估算 ↓  "+Bytes(counters.DownToday)+"    上传 "+Bytes(counters.UpToday);
            totals.Text = "在线 " + time + "    ·    今日设备估算 ↓ " + Bytes(counters.DownToday) + "   上传 " + Bytes(counters.UpToday) + "    ·    " + hotspotSummary;
        }

        private long lastTrafficPoll;
        private void InvalidateSamples()
        {
            lastDiagnostic = null;
            lastHotspotSample = -15000;
            ClearTrafficSample("网络环境已变化，等待网卡采样。");
            ClearHotspotSample("热点待检查");
            if (refreshTraffic!=null) refreshTraffic();
        }
        private void ClearTrafficSample(string reason)
        {
            if (lastTrafficSuccess >= 0 || previousLinkSample != null) ResetLinkMetrics();
            lastTrafficSuccess = -1;
            counters.ResetBaseline();
            trafficSource = reason;
        }

        private void ClearHotspotSample(string reason)
        {
            lastHotspotSuccess = -1;
            lastHotspotCheck = null;
            hotspotSummary = reason;
            hotspotReading.Text = reason;
            RefreshSessionMetrics();
            UpdateHotspotHealth();
            RefreshTray();
        }

        private void ExpireSamples(long now)
        {
            if (lastTrafficSuccess >= 0 && now-lastTrafficSuccess >= (ForegroundMetrics ? 8000 : 30000))
                ClearTrafficSample("网卡采样已过期，正在等待新数据。");
            if (lastHotspotSuccess >= 0 && now-lastHotspotSuccess >= 30000)
                ClearHotspotSample("热点状态已过期，请刷新。");
        }

        private async Task ReadBackgroundTraffic()
        {
            lastTrafficPoll=evidenceClock.ElapsedMilliseconds;
            int generation=metricsGeneration;
            samplingLink=true;
            try
            {
                int epoch=networkEvidence.Epoch;
                var current=await linkSampler.ReadAsync(()=>ReadDefaultLink(null,false,false),epoch);
                if (resourcesDisposed || operations.Suspended || generation!=metricsGeneration || epoch!=networkEvidence.Epoch) return;
                if (current==null) { ClearTrafficSample(linkSampler.TimedOut ? "网卡采样超时" : "暂无有效网卡采样"); return; }
                RecordTraffic(current);
            }
            finally { samplingLink=false; }
        }
        private bool readingHotspot;
        private async void RefreshHotspotAsync()
        {
            if (readingHotspot || isSelfTest || resourcesDisposed || operations.Suspended) return;
            readingHotspot = true;
            lastHotspotSample = evidenceClock.ElapsedMilliseconds;
            int epoch = networkEvidence.Epoch;
            try {
                string summary = await hotspotSampler.ReadAsync(ReadHotspot,epoch);
                if (resourcesDisposed || operations.Suspended || hotspotReading.IsDisposed ||
                    epoch != networkEvidence.Epoch) return;
                if (summary == null || summary == "热点状态未知")
                {
                    ClearHotspotSample(hotspotSampler.TimedOut ? "热点查询超时，等待系统响应。" : "热点状态未知");
                    return;
                }
                lastHotspotSuccess = evidenceClock.ElapsedMilliseconds;
                hotspotSummary = summary;
                lastHotspotCheck = DateTime.Now;
                hotspotReading.Text = summary+" · "+lastHotspotCheck.Value.ToString("HH:mm:ss");
                RefreshSessionMetrics();
                RefreshTray();
                UpdateHotspotHealth();
            }
            finally { readingHotspot = false; }
        }
        private async Task RefreshLinkMetricsAsync()
        {
            if (resourcesDisposed || !ForegroundMetrics) return;
            RefreshSessionMetrics();
            if (evidenceClock.ElapsedMilliseconds - lastHotspotSample >= 15000) RefreshHotspotAsync();
            if (samplingLink || (linkSampler.TimedOut && linkSampler.Busy)) return;
            samplingLink = true;
            int generation = metricsGeneration;
            var previous = previousLinkSample;
            bool probe = previous == null || evidenceClock.ElapsedMilliseconds - lastGatewayProbe >= 5000;
            bool remote = preferences.PublicPing && state.Network == ConnectionStates.NetworkState.InternetAvailable;
            try
            {
                int epoch=networkEvidence.Epoch;
                LinkSample current = await linkSampler.ReadAsync(() => ReadDefaultLink(previous, probe, remote),epoch);
                if (resourcesDisposed || generation != metricsGeneration || operations.Suspended || epoch!=networkEvidence.Epoch) return;
                if (current == null) { ClearTrafficSample(linkSampler.TimedOut ? "网卡采样超时" : "暂无有效网卡采样"); return; }
                if (previous != null && previous.Route != current.Route && !current.ProbedGateway)
                {
                    gatewayLatency.Text=(preferences.PublicPing ? "公网延迟" : "网关延迟")+"\r\n—";
                    lastGatewayProbe=-5000;
                }
                RecordTraffic(current);
                bool sameRoute = previous != null && previous.Route == current.Route;
                double seconds = sameRoute ? (current.Timestamp - previous.Timestamp) / (double)Stopwatch.Frequency : 0;
                downloadRate.Text = "下行\r\n" + (sameRoute ? FormatRate(previous.Received, current.Received, seconds, preferences.BinaryUnits) : "—");
                uploadRate.Text = "上行\r\n" + (sameRoute ? FormatRate(previous.Sent, current.Sent, seconds, preferences.BinaryUnits) : "—");
                if (preferences.Chart && seconds>0 && seconds<2 && previous.Received<=current.Received && previous.Sent<=current.Sent)
                    graph.Push((current.Received-previous.Received)/seconds,(current.Sent-previous.Sent)/seconds);
                else if (preferences.Chart && sameRoute && seconds>=2)
                    graph.Gap((int)Math.Min(60, Math.Round(seconds)));
                else graph.ResetGraph();
                if (current.ProbedGateway)
                {
                    lastGatewayProbe = evidenceClock.ElapsedMilliseconds;
                    gatewayLatency.Text = (preferences.PublicPing ? "公网延迟" : "网关延迟") + "\r\n" + Latency(preferences.PublicPing ? current.RemoteMs : current.LatencyMs);
                    tips.SetToolTip(gatewayLatency, "默认网关 " + Latency(current.LatencyMs) + (preferences.PublicPing ? "。公网测量目标为 223.5.5.5。" : "。可在设置中启用公网延迟。") + " 无响应显示 —。");
                }
                previousLinkSample = current;
            }
            finally { samplingLink = false; }
        }
    }
}
