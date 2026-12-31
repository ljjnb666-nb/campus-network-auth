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
        private long lastIdleSample = -30000, lastHotspotSample = -15000;
        private static string ReadHotspot()
        {
            return WindowsNetworkProbe.ReadHotspot(clients=>HotspotStatusText(clients,!clients.HasValue,
                clients.HasValue ? DirectAdapterState.Unknown : DirectAdaptersState()));
        }
        private readonly NetworkDiagnostics networkDiagnostics=new NetworkDiagnostics(
            ()=>WindowsNetworkProbe.ReadDefaultLink(null,true,false), ReadHotspot, WindowsNetworkProbe.MonitorSummary,
            ()=>System.Net.Dns.GetHostAddresses("www.apple.com.cn").Length>0);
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
                    const string expectedSession = "正在沿用已有校园网会话，本次未重新验证账号密码。";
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
            if (!ok || NetworkDiagnostics.Latency(0)!="<1 ms" || NetworkDiagnostics.Latency(null)!="—" || NetworkDiagnostics.Latency(31)!="31 ms") return false;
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
            networkDiagnostics.Invalidate();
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
                var current=await networkDiagnostics.Links.ReadAsync(()=>WindowsNetworkProbe.ReadDefaultLink(null,false,false),epoch);
                if (resourcesDisposed || operations.Suspended || generation!=metricsGeneration || epoch!=networkEvidence.Epoch) return;
                if (current==null) { ClearTrafficSample(networkDiagnostics.Links.TimedOut ? "网卡采样超时" : "暂无有效网卡采样"); return; }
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
                string summary = await networkDiagnostics.Hotspots.ReadAsync(ReadHotspot,epoch);
                if (resourcesDisposed || operations.Suspended || hotspotReading.IsDisposed ||
                    epoch != networkEvidence.Epoch) return;
                if (summary == null || summary == "热点状态未知")
                {
                    ClearHotspotSample(networkDiagnostics.Hotspots.TimedOut ? "热点查询超时，等待系统响应。" : "热点状态未知");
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
            if (samplingLink || (networkDiagnostics.Links.TimedOut && networkDiagnostics.Links.Busy)) return;
            samplingLink = true;
            int generation = metricsGeneration;
            var previous = previousLinkSample;
            bool probe = previous == null || evidenceClock.ElapsedMilliseconds - lastGatewayProbe >= 5000;
            bool remote = preferences.PublicPing && state.Network == ConnectionStates.NetworkState.InternetAvailable;
            try
            {
                int epoch=networkEvidence.Epoch;
                LinkSample current = await networkDiagnostics.Links.ReadAsync(() => WindowsNetworkProbe.ReadDefaultLink(previous, probe, remote),epoch);
                if (resourcesDisposed || generation != metricsGeneration || operations.Suspended || epoch!=networkEvidence.Epoch) return;
                if (current == null) { ClearTrafficSample(networkDiagnostics.Links.TimedOut ? "网卡采样超时" : "暂无有效网卡采样"); return; }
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
                    gatewayLatency.Text = (preferences.PublicPing ? "公网延迟" : "网关延迟") + "\r\n" + NetworkDiagnostics.Latency(preferences.PublicPing ? current.RemoteMs : current.LatencyMs);
                    tips.SetToolTip(gatewayLatency, "默认网关 " + NetworkDiagnostics.Latency(current.LatencyMs) + (preferences.PublicPing ? "。公网测量目标为 223.5.5.5。" : "。可在设置中启用公网延迟。") + " 无响应显示 —。");
                }
                previousLinkSample = current;
            }
            finally { samplingLink = false; }
        }
    }
}
