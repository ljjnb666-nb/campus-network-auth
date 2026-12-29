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

#if CHEZHI_PUBLIC_FIRST_INSTALL
        private const string PrefPath = @"Software\CheZhiTech\CampusPublic\Desktop";
#else
        private const string PrefPath = @"Software\CheZhiTech\Campus\Desktop";
#endif
        private bool publicPing, autoConnect, chartEnabled = true, reconnect = true;
        private long lastIdleSample = -30000, lastHotspotSample = -15000;
        private readonly ThroughputGraph graph = new ThroughputGraph();
        private readonly Label totals = CreateMetricLabel("流量");
        private readonly Stopwatch onlineClock = new Stopwatch();
        private readonly TrafficCounters counters = new TrafficCounters(DateTime.Today);
        private long lastCounterSave;
        private Label hotspotReading;
        private Button recoverEntry;
        private string hotspotSummary = "热点待检查";
        private static FlowLayoutPanel SupportArea()
        {
            return new FlowLayoutPanel {Dock=DockStyle.Top,Visible=false,AutoSize=true,
                AutoSizeMode=AutoSizeMode.GrowAndShrink,FlowDirection=FlowDirection.TopDown,
                WrapContents=false,BackColor=FormBgColor,Padding=new Padding(0,10,0,0)};
        }
        private sealed class ThroughputGraph : Control
        {
            private const int Capacity = 60;
            private readonly Queue<PointF> samples = new Queue<PointF>(Capacity);
            private readonly GraphicsPath stroke = new GraphicsPath();
            private readonly Pen grid = new Pen(Color.FromArgb(226,232,240));
            private readonly Pen download = new Pen(ToneBusy, 2);
            private LinearGradientBrush downArea,upArea;
            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                if(downArea!=null) downArea.Dispose();
                if(upArea!=null) upArea.Dispose();
                var end=new Point(0,Math.Max(1,Height));
                downArea=new LinearGradientBrush(Point.Empty,end,Color.FromArgb(90,41,134,255),Color.FromArgb(6,41,134,255));
                upArea=new LinearGradientBrush(Point.Empty,end,Color.FromArgb(110,144,72,245),Color.FromArgb(10,144,72,245));
            }
            private readonly Pen upload = new Pen(Color.FromArgb(135,75,240), 2);
            protected override void Dispose(bool disposing)
            {
                if (disposing) { stroke.Dispose(); grid.Dispose(); if(downArea!=null) downArea.Dispose(); if(upArea!=null) upArea.Dispose(); download.Dispose(); upload.Dispose(); }
                base.Dispose(disposing);
            }
            internal ThroughputGraph()
            {
                DoubleBuffered = true; Dock = DockStyle.Fill; Margin = new Padding(16, 0, 16, 0);
                AccessibleName = "最近 60 秒的下载和上传速率";
            }
            internal void ResetGraph() { samples.Clear(); Invalidate(); }
            internal void Push(double down, double up)
            {
                if (samples.Count == Capacity) samples.Dequeue();
                samples.Enqueue(new PointF((float)down, (float)up)); Invalidate();
            }
            internal bool CheckDrawingForTest()
            {
                using (var bitmap = new Bitmap(512,60))
                using (var graphics = Graphics.FromImage(bitmap))
                using (var args = new PaintEventArgs(graphics,new Rectangle(0,0,512,60)))
                {
                    Size = bitmap.Size;
                    for (int i=0;i<Capacity+1;i++) { Push(i,i%7); OnPaint(args); }
                    if (samples.Count!=Capacity || samples.Peek().X!=1) return false;
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    for (int i=0;i<100;i++) { Push(i%11,i%7); OnPaint(args); }
                    long bytes = GC.GetAllocatedBytesForCurrentThread()-before;
                    Console.WriteLine("GRAPH_PAINT frames=100 managed_bytes="+bytes);
                    ResetGraph();
                    graphics.Clear(Color.White);
                    OnPaint(args);
                    return bytes<=65536 && samples.Count==0 && bitmap.GetPixel(0,15).ToArgb()==Color.White.ToArgb();
                }
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (Width < 5 || Height < 5 || downArea==null) return;
                if (samples.Count < 2)
                {
                    if (Height > 72)
                    {
                        for(int row=1;row<=3;row++) e.Graphics.DrawLine(grid,0,Height*row/4,Width,Height*row/4);
                        e.Graphics.FillRectangle(Brushes.White,Width/2-85,Height/2-17,170,34);
                        TextRenderer.DrawText(e.Graphics,"等待网速采样…",Font,ClientRectangle,ToneInfo,
                            TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter);
                    }
                    return;
                }
                float peak = 1;
                foreach (var sample in samples) peak = Math.Max(peak, Math.Max(sample.X, sample.Y));
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                for (int n=1;n<=3;n++) e.Graphics.DrawLine(grid,0,n*Height/4,Width,n*Height/4);
                for (int line=0;line<2;line++)
                {
                    stroke.Reset();
                    int first = Capacity - samples.Count;
                    int slot = first;
                    PointF previous = PointF.Empty;
                    foreach (var sample in samples)
                    {
                        var point = new PointF(slot*(Width-1)/(float)(Capacity-1),
                            Height-2-(Height-4)*(line==0 ? sample.X : sample.Y)/peak);
                        if (slot > first)
                            stroke.AddLine(previous,point);
                        previous = point;
                        slot++;
                    }
                    e.Graphics.DrawPath(line==0 ? download : upload,stroke);
                    stroke.AddLine(previous.X,previous.Y,previous.X,Height);
                    stroke.AddLine(previous.X,Height,first*(Width-1)/(float)(Capacity-1),Height);
                    stroke.CloseFigure();
                    e.Graphics.FillPath(line==0 ? downArea : upArea,stroke);
                }
            }
        }

        private bool ForegroundMetrics { get { return Visible && WindowState != FormWindowState.Minimized && !powerSuspended; } }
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
        private static string Bytes(long value)
        {
            return FormatRate(0, value, 1).Replace("/s","");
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
        private void RecordTraffic(LinkSample current)
        {
            if (!counters.Record(DateTime.Today, current.Route, current.Received, current.Sent)) return;
            if (!isSelfTest && evidenceClock.ElapsedMilliseconds-lastCounterSave >= 60000) SaveCounters();
        }
        private void SaveCounters()
        {
            if (isSelfTest) return;
            lastCounterSave = evidenceClock.ElapsedMilliseconds;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(PrefPath))
                    key.SetValue("Daily", counters.Day.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture)+"|"+counters.DownToday+"|"+counters.UpToday);
            }
            catch (Exception) { ArchiveCoreEvent("traffic_save_failed"); }
        }
        private void ReadPreferences()
        {
            if (isSelfTest) return;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(PrefPath))
                {
                    if (key==null) return;
                    publicPing = Object.Equals(key.GetValue("PublicPing"),1);
                    autoConnect = Object.Equals(key.GetValue("AutoConnect"),1);
                    chartEnabled = !Object.Equals(key.GetValue("Chart"),0);
                    reconnect = !Object.Equals(key.GetValue("Reconnect"),0);
                    string[] saved = Convert.ToString(key.GetValue("Daily","")).Split('|');
                    long down, up;
                    if (saved.Length==3 && saved[0]==counters.Day.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture)
                        && long.TryParse(saved[1],out down) && long.TryParse(saved[2],out up)
                        && down>=0 && up>=0 && down<long.MaxValue/2 && up<long.MaxValue/2)
                    { counters.DownToday=down; counters.UpToday=up; }
                }
            }
            catch (Exception) { ArchiveCoreEvent("preferences_read_failed"); }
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

        private static string FormatRate(long before, long after, double seconds)
        {
            if (before < 0 || after < before || seconds <= 0 || seconds > 5) return "—";
            double rate = (after - before) / seconds;
            string[] units = { "B/s", "KB/s", "MB/s", "GB/s", "TB/s" };
            int unit = 0;
            while (rate >= 1000 && unit < units.Length - 1) { rate /= 1000; unit++; }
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
                    ExpireNetworkEvidence(lastNetworkEvidence + NetworkEvidenceTtlMs);
                    if (state.Network != ConnectionStates.NetworkState.Unknown) return false;
                    send("network_online");
                    if (state.Network != ConnectionStates.NetworkState.InternetAvailable ||
                        state.PillText != "已联网" || status.Text != expectedSession) return false;
                    send("network_required"); send("online");
                    if (state.Auth != ConnectionStates.AuthState.AuthenticatedBySession ||
                        state.PillText != "已联网" || status.Text != expectedSession) return false;
                    SetStatus("保存失败", ToneFail); send("network_online");
                    if (status.Text != "保存失败") return false;
                    long before = heartbeatCount; int count = coreEvents.Count;
                    for (int i=0; i<220; i++) ArchiveCoreEvent("network_online");
                    if (coreEvents.Count != count || heartbeatCount != before + 220 || !coreEvents[coreEvents.Count-1].Contains("×")) return false;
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
            bool ok = FormatRate(1000, 3000, 2) == 1.0.ToString("0.0") + " KB/s" &&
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
            gatewayLatency.Text = (publicPing ? "公网延迟" : "网关延迟")+"\r\n—";
            sessionTime.Text="—"; hotspotValue.Text="待检查";
            daily.Text="今日下载  "+Bytes(counters.DownToday)+"    上传 "+Bytes(counters.UpToday);
            totals.Text = "在线 —    ·    今日下载 " + Bytes(counters.DownToday)+"   上传 "+Bytes(counters.UpToday)+"    ·    热点待检查";
        }

        private long lastTrafficPoll;
        private async Task ReadBackgroundTraffic()
        {
            lastTrafficPoll=evidenceClock.ElapsedMilliseconds;
            int generation=metricsGeneration;
            samplingLink=true;
            try
            {
                var current=await Task.Run(()=>ReadDefaultLink(null,false,false));
                if (resourcesDisposed || powerSuspended || generation!=metricsGeneration) return;
                if (current==null) { counters.ResetBaseline(); return; }
                RecordTraffic(current);
            }
            finally { samplingLink=false; }
        }
        private bool readingHotspot;
        private async void RefreshHotspotAsync()
        {
            if (readingHotspot || isSelfTest) return;
            readingHotspot = true;
            lastHotspotSample = evidenceClock.ElapsedMilliseconds;
            int epoch = System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0);
            try {
                string summary = await Task.Run((Func<string>)ReadHotspot);
                if (resourcesDisposed || hotspotReading.IsDisposed ||
                    epoch != System.Threading.Interlocked.CompareExchange(ref networkEvidenceEpoch, 0, 0)) return;
                hotspotSummary = summary;
                hotspotReading.Text = summary;
            }
            finally { readingHotspot = false; }
        }
        private async Task RefreshLinkMetricsAsync()
        {
            if (samplingLink || resourcesDisposed || !ForegroundMetrics) return;
            samplingLink = true;
            int generation = metricsGeneration;
            var previous = previousLinkSample;
            bool probe = previous == null || evidenceClock.ElapsedMilliseconds - lastGatewayProbe >= 5000;
            bool remote = publicPing && state.Network == ConnectionStates.NetworkState.InternetAvailable;
            if (evidenceClock.ElapsedMilliseconds - lastHotspotSample >= 15000) RefreshHotspotAsync();
            try
            {
                LinkSample current = await Task.Run(() => ReadDefaultLink(previous, probe, remote));
                if (resourcesDisposed || generation != metricsGeneration || powerSuspended) return;
                if (current == null) { ResetLinkMetrics(); counters.ResetBaseline(); return; }
                if (previous != null && previous.Route != current.Route && !current.ProbedGateway)
                {
                    gatewayLatency.Text=(publicPing ? "公网延迟" : "网关延迟")+"\r\n—";
                    lastGatewayProbe=-5000;
                }
                RecordTraffic(current);
                bool sameRoute = previous != null && previous.Route == current.Route;
                double seconds = sameRoute ? (current.Timestamp - previous.Timestamp) / (double)Stopwatch.Frequency : 0;
                downloadRate.Text = "下行\r\n" + (sameRoute ? FormatRate(previous.Received, current.Received, seconds) : "—");
                uploadRate.Text = "上行\r\n" + (sameRoute ? FormatRate(previous.Sent, current.Sent, seconds) : "—");
                if (chartEnabled && seconds>0 && seconds<2 && previous.Received<=current.Received && previous.Sent<=current.Sent)
                    graph.Push((current.Received-previous.Received)/seconds,(current.Sent-previous.Sent)/seconds);
                else graph.ResetGraph();
                TimeSpan elapsed = onlineClock.Elapsed;
                string time = counters.InSession ? ((int)elapsed.TotalHours).ToString("00")+elapsed.ToString(@"\:mm\:ss") : "—";
                sessionTime.Text=time; hotspotValue.Text=hotspotSummary.Replace("热点","").Trim();
                daily.Text="今日下载  "+Bytes(counters.DownToday)+"    上传 "+Bytes(counters.UpToday);
                totals.Text = "在线 " + time + "    ·    今日下载 " + Bytes(counters.DownToday) + "   上传 " + Bytes(counters.UpToday) + "    ·    " + hotspotSummary;
                if (current.ProbedGateway)
                {
                    lastGatewayProbe = evidenceClock.ElapsedMilliseconds;
                    gatewayLatency.Text = (publicPing ? "公网延迟" : "网关延迟") + "\r\n" + Latency(publicPing ? current.RemoteMs : current.LatencyMs);
                    tips.SetToolTip(gatewayLatency, "默认网关 " + Latency(current.LatencyMs) + (publicPing ? "。公网测量目标为 223.5.5.5。" : "。可在设置中启用公网延迟。") + " 无响应显示 —。");
                }
                previousLinkSample = current;
            }
            finally { samplingLink = false; }
        }
    }
}
