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
        private static string SourceRevision
        {
            get
            {
                var metadata = Assembly.GetExecutingAssembly().GetCustomAttributes(typeof(AssemblyMetadataAttribute),false).Cast<AssemblyMetadataAttribute>().FirstOrDefault(item => item.Key=="SourceCommit");
                return metadata!=null && metadata.Value!=null && metadata.Value.Length==40 ?
                    metadata.Value.Substring(0,10) : "未标记";
            }
        }
        private static string BuildLabel
        {
            get
            {
#if CHEZHI_UPDATE_PREVIEW
                string version = UpdateBuildInfo.Version;
#elif CHEZHI_LOCAL_PORTABLE_V1
                string version = LocalPortableVersion.Display;
#else
                string version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
#endif
#if CHEZHI_LICENSED
                return version + " · 授权候选版 · 核心 " + CoreHash.Substring(0, 10);
#else
                return version + " · 源码构建 · 核心 " + CoreHash.Substring(0, 10);
#endif
            }
        }

        private DesktopPreferences preferences = DesktopPreferences.Defaults;

        private void ReadPreferences()
        {
            if (isSelfTest) return;
            try { preferences = PreferenceStore.Load(); }
            catch (Exception) { ArchiveCoreEvent("preferences_read_failed"); }
            try
            {
                long down, up;
                if (DesktopPreferences.TryReadDaily(PreferenceStore.LoadDaily(),
                    counters.Day, out down, out up))
                {
                    counters.DownToday = down;
                    counters.UpToday = up;
                }
            }
            catch (Exception) { ArchiveCoreEvent("traffic_read_failed"); }
        }

        private void ApplyPreferences(DesktopPreferences saved)
        {
            preferences = saved;
            if (!saved.Reconnect && state.Auth == ConnectionStates.AuthState.RetryScheduled) BeginStop();
            ResetLinkMetrics();
        }

        // A group owns its controls. Text reflows before the action moves below
        // it, keeping long authorization dates and diagnostic results readable.
        private sealed class PageGroup : Panel
        {
            private sealed class Entry
            {
                internal Label Title, Description;
                internal Control Action;
                internal int Top;
            }
            private readonly List<Entry> rows=new List<Entry>();
            private readonly Label heading;
            private bool arranging;
            private readonly bool hero;
            private readonly bool pair;

            internal PageGroup(FlowLayoutPanel body,string title,bool featured=false,bool pairColumns=false)
            {
                DoubleBuffered=true;
                ResizeRedraw=true;
                hero=featured; pair=pairColumns;
                Margin=new Padding(2,1,2,10);
                BackColor=featured ? Color.FromArgb(235,242,255) : Color.White;
                heading=HomeLabel(title,featured ? 16 : 11,true);
                Controls.Add(heading);
                body.Controls.Add(this);
                body.ClientSizeChanged+=ResizeToBody;
                ResizeToBody(body,EventArgs.Empty);
            }

            private void ResizeToBody(object sender,EventArgs args)
            {
                if(IsDisposed || Disposing) return;
                var body=(FlowLayoutPanel)sender;
                int gutter=body.AutoScroll && !body.VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth : 0;
                Width=Math.Max(140,body.ClientSize.Width-body.Padding.Horizontal-Margin.Horizontal-gutter-2);
                Arrange();
            }

            internal Label Add(string title,string description,Control action=null)
            {
                var entry=new Entry {
                    Title=HomeLabel(title,10,true),Description=HomeLabel(description,9,false),
                    Action=action
                };
                rows.Add(entry);
                Controls.AddRange(new Control[]{entry.Title,entry.Description});
                if(action!=null)
                {
                    action.AutoSize=false;
                    Controls.Add(action);
                }
                entry.Description.TextChanged+=delegate { Arrange(); };
                Arrange();
                return entry.Description;
            }

            private void Arrange()
            {
                if(arranging || Width<120 || IsDisposed || Disposing) return;
                arranging=true;
                SuspendLayout();
                try
                {
                    using(var g=CreateGraphics())
                    {
                        Func<int,int> px=n=>(int)Math.Ceiling(n*g.DpiY/96f);
                        int pad=px(Width<px(480) ? 12 : 18), gap=px(11), width=Width-2*pad;
                        int y=px(7);
                        if(heading.Text.Length>0)
                        {
                            int h=MeasureWrapped(g,heading.Text,heading.Font,width)+px(7);
                            heading.SetBounds(pad,y,width,h);
                            y+=h;
                        }
                        else heading.Visible=false;
                        bool columns=rows.Count==2 && (pair ? width>=px(490) :
                            width>=px(835) && Parent.ClientSize.Height<px(660));
                        int cell=columns ? (width-gap)/2 : width;
                        int rowBottom=y;
                        foreach(var row in rows)
                        {
                            row.Top=y;
                            int left=pad+(columns && row!=rows[0] ? cell+gap : 0);
                            int right=left+cell;
                            var button=row.Action;
                            int actionWidth=button==null ? 0 : button is CheckBox ? px(52) :
                                Math.Min(width,Math.Max(px(88),MeasureLine(g,button.Text,button.Font).Width+px(28)));
                            bool stack=button!=null && right-left-actionWidth<px(145);
                            int textWidth=Math.Max(1,right-left-(stack || button==null ? 0 : actionWidth+gap));
                            int measuredWidth=Math.Max(1,textWidth-px(10));
                            int th=Math.Max(row.Title.GetPreferredSize(new Size(measuredWidth,0)).Height,
                                MeasureWrapped(g,row.Title.Text,row.Title.Font,measuredWidth))+px(3);
                            int dh=row.Description.Text.Length==0 ? 0 :
                                Math.Max(row.Description.GetPreferredSize(new Size(measuredWidth,0)).Height,
                                    MeasureWrapped(g,row.Description.Text,row.Description.Font,measuredWidth))+px(4);
                            int ah=button==null ? 0 : Math.Max(px(35),button.Font.Height+px(12));
                            int breathing=Math.Min(px(16),Math.Max(0,(Parent.ClientSize.Height-px(525))/10));
                            int h=Math.Max(th+dh,stack ? 0 : ah)+px(14)+breathing;
                            int top=y+(h-th-dh)/2;
                            row.Title.SetBounds(left,top,textWidth,th);
                            row.Description.SetBounds(left,top+th,textWidth,dh);
                            if(button!=null)
                                button.SetBounds(stack ? left : right-actionWidth,stack ? y+h : y+(h-ah)/2,
                                    stack ? Math.Min(actionWidth,right-left) : actionWidth,ah);
                            rowBottom=Math.Max(rowBottom,y+h+(stack ? ah+gap : 0));
                            if(!columns) y=rowBottom;
                        }
                        Height=rowBottom+px(7);
                    }
                }
                finally { ResumeLayout(false); arranging=false; }
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g=e.Graphics;
                g.Clear(FormBgColor);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                using(var path=CreateRoundedPath(new Rectangle(0,0,Width-1,Height-1),18))
                using(var fill=new SolidBrush(BackColor))
                using(var line=new Pen(hero ? Color.FromArgb(213,228,250) : Color.FromArgb(227,232,243)))
                {
                    g.FillPath(fill,path); g.DrawPath(line,path);
                    foreach(var row in rows)
                    {
                        if(row==rows[0]) continue;
                        if(row.Top==rows[0].Top) g.DrawLine(line,Width/2,row.Top+5,Width/2,Height-14);
                        else g.DrawLine(line,row.Title.Left,row.Top,Width-20,row.Top);
                    }
                }
            }
        }


        private static ModernButton PageButton(string caption,Action click,bool primary=false)
        {
            var button=new ModernButton { Text=caption, CornerRadius=10,
                Kind=primary ? ButtonKind.Primary : ButtonKind.Normal };
            button.Click+=delegate { click(); };
            return button;
        }

        private static Button PanelButton(string caption)
        {
            return new ModernButton { CornerRadius=10, Kind=caption=="保存设置" ? ButtonKind.Primary : ButtonKind.Normal, Text=caption, AutoSize=true, Padding=new Padding(10,5,10,5), Margin=new Padding(0,6,10,6), UseVisualStyleBackColor=true };
        }
        private static Form DetailPanel(string title, out FlowLayoutPanel body)
        {
            var window = new Form { Text=title, AutoScaleDimensions=new SizeF(96,96), AutoScaleMode=AutoScaleMode.Dpi, Font=new Font("Microsoft YaHei UI",10F),
                StartPosition=FormStartPosition.CenterParent, ClientSize=new Size(535,480),
                MinimumSize=new Size(360,300), BackColor=FormBgColor, MinimizeBox=false, ShowInTaskbar=false };
            body = new FlowLayoutPanel { Dock=DockStyle.Fill, Padding=new Padding(0,1,3,6), AutoScroll=true,
                FlowDirection=FlowDirection.TopDown, WrapContents=false };
            var content=body;
            bool pending=false;
            content.ClientSizeChanged+=delegate {
                if(pending || !content.IsHandleCreated || content.Disposing || content.IsDisposed) return;
                pending=true;
                content.BeginInvoke((MethodInvoker)delegate {
                    pending=false;
                    if(!content.IsDisposed && !content.Disposing) content.PerformLayout();
                });
            };
            window.Controls.Add(body);
            return window;
        }
        internal sealed class PreferenceSwitch : CheckBox
        {
            internal PreferenceSwitch()
            {
                SetStyle(ControlStyles.UserPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
                Cursor=Cursors.Hand;
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g=e.Graphics;
                g.Clear(BackColor);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                int h=(int)Math.Ceiling(25*g.DpiY/96),w=h*7/4;
                int x=Width-w-3,y=(Height-h)/2;
                if (!String.IsNullOrEmpty(Text))
                {
                    int width=Math.Max(1,x-(int)Math.Ceiling(10*g.DpiX/96));
                    int lines=MeasureWrapped(g,Text,Font,width);
                    TextRenderer.DrawText(g,Text,Font,new Rectangle(0,Math.Max(0,(Height-lines)/2),width,lines),
                        Enabled ? ForeColor : SystemColors.GrayText,TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix);
                }
                using(var track=CreateRoundedPath(new Rectangle(x,y,w,h),h/2))
                using(var fill=new SolidBrush(Checked ? Color.FromArgb(46,201,95) : Color.FromArgb(205,212,226)))
                    g.FillPath(fill,track);
                g.FillEllipse(Brushes.White,Checked ? x+w-h+2 : x+2,y+2,h-4,h-4);

                if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,ClientRectangle);
            }
        }

        private static CheckBox Option(PageGroup group,string title,string hint,bool value)
        {
            var check=new PreferenceSwitch { AccessibleName=title, Checked=value };
            group.Add(title,hint,check);
            return check;
        }

        private static void CheckSettingsLayout(Form dialog, FlowLayoutPanel body, Button apply)
        {
            dialog.Show();
            int cases=0;
            foreach (float scale in new float[] { 1F, 1.5F, 2F })
            {
                Font original=dialog.Font;
                using (var font=new Font(original.FontFamily, original.Size*scale, original.Style))
                {
                    dialog.Font=font;
                    foreach (var size in new[] { new Size(535,480), new Size(360,300), new Size(720,620) })
                    {
                        dialog.ClientSize=size;
                        Application.DoEvents();
                        Rectangle before=apply.Parent.RectangleToScreen(apply.Bounds);
                        foreach (int position in new[] { 0, body.VerticalScroll.Maximum })
                        {
                            body.AutoScrollPosition=new Point(0,position);
                            Application.DoEvents();
                            var bounds=apply.Parent.RectangleToScreen(apply.Bounds);
                            if (!apply.Visible || !apply.Enabled || bounds!=before ||
                                !dialog.RectangleToScreen(dialog.ClientRectangle).Contains(bounds) ||
                                !apply.Parent.RectangleToScreen(apply.Parent.ClientRectangle).Contains(bounds) ||
                                bounds.Top<body.RectangleToScreen(body.ClientRectangle).Bottom ||
                                (position>0 && body.Controls[body.Controls.Count-2].Bottom>body.ClientSize.Height) ||
                                bounds.Height<apply.GetPreferredSize(Size.Empty).Height || body.Height<=0)
                            {
                                Console.WriteLine("SETTINGS_LAYOUT_FAIL case={0} scale={1} scroll={2} client={3} body={4} last={5} before={6} save={7} preferred={8} footer={9}",
                                    cases,scale,position,dialog.ClientSize,body.ClientRectangle,body.Controls[body.Controls.Count-2].Bounds,
                                    before,bounds,apply.GetPreferredSize(Size.Empty),apply.Parent.ClientRectangle);
                                throw new InvalidOperationException("Settings save control clipped or scrolled.");
                            }
                            cases++;
                        }
                    }
                    dialog.Font=original;
                }
            }
            dialog.Hide();
            Console.WriteLine("SETTINGS_SAVE_VISIBLE_PASS cases="+cases);
        }

        internal void ShowPreferences() { ShowPreferencesPage(isSelfTest); }

        private void ShowPreferencesPage(bool checkLayout)
        {
            FlowLayoutPanel body;
            var dialog=DetailPanel("偏好设置",out body);

            bool startup=false;
            try { if (!isSelfTest) startup=PreferenceStore.LoginEnabled(Application.ExecutablePath); } catch (Exception) { }
            var startupGroup=new PageGroup(body,"启动与连接");
            var login=Option(startupGroup,"登录时启动","登录 Windows 后打开澈知。",startup);
            var auto=Option(startupGroup,"自动连接","启动后使用已保存的账号。切换服务仍需确认。",preferences.AutoConnect);
            var retry=Option(startupGroup,"断线重试","网络探测失败后最多重试两次。",preferences.Reconnect);
            var display=new PageGroup(body,"网络显示");
            var chart=Option(display,"实时网速","在主页显示最近 60 秒的上传和下载曲线。",preferences.Chart);
            var latency=Option(display,"公网延迟","联网时每 5 秒探测 223.5.5.5，关闭后显示网关延迟。",preferences.PublicPing);
#if CHEZHI_PUBLIC_FIRST_INSTALL
            var updatesGroup=new PageGroup(body,"软件更新");
            bool initialUpdates=!isSelfTest && PublicUpdatesEnabled;
            int settingsUpdateGeneration=publicUpdateConsentGeneration;
            var automaticUpdates=Option(updatesGroup,"自动检查更新","发现新版本时通知。下载与安装由你确认。",initialUpdates);
            automaticUpdates.Enabled=UpdateBuildInfo.PublicUpdatesConfigured;
#endif
#if CHEZHI_LICENSED
            string summary=isSelfTest ? null : licenseGate.DisplaySummary;
#else
            string summary=null;
#endif
            if (isSelfTest)
                summary="在线核验已通过。卡密实际有效期：永久有效。\r\n离线授权至 2026-12-19 12:18（剩余约 163 小时 36 分钟）";
            if(!String.IsNullOrEmpty(summary))
            {
                var authorization=new PageGroup(body,"");
                authorization.Add("自动连接所需授权",summary);
            }
            // Recalculate the scroll range after wrapped controls finish resizing.
            body.Controls.Add(new Panel { Size=new Size(1,body.Padding.Bottom+10), Margin=Padding.Empty });
            var apply=PanelButton("保存设置");
            var cancel=PanelButton("取消");
            cancel.Click+=delegate {Navigate(Workspace.Home);};
            var footer=new FlowLayoutPanel { Dock=DockStyle.Bottom, AutoSize=true,
                AutoSizeMode=AutoSizeMode.GrowAndShrink, WrapContents=false, Padding=new Padding(20,4,12,6) };
            footer.FlowDirection=FlowDirection.RightToLeft;
            footer.Controls.Add(apply); footer.Controls.Add(cancel);
            dialog.Controls.Add(footer);
            if (checkLayout) { using(dialog) CheckSettingsLayout(dialog,body,apply); return; }
            apply.Click+=delegate {
                if(resourcesDisposed || isSelfTest) return;
#if CHEZHI_PUBLIC_FIRST_INSTALL
                if (automaticUpdates.Checked!=initialUpdates &&
                    settingsUpdateGeneration!=publicUpdateConsentGeneration)
                {
                    initialUpdates=PublicUpdatesEnabled;
                    automaticUpdates.Checked=initialUpdates;
                    settingsUpdateGeneration=publicUpdateConsentGeneration;
                    DialogUI.Show(this,"更新检查设置已在其他入口更改。已显示最新值，请核对后再保存。",
                        "设置",MessageBoxButtons.OK,MessageBoxIcon.Information);
                    return;
                }
#endif
                try
                {
                    var requested = new DesktopPreferences(latency.Checked, chart.Checked, retry.Checked, auto.Checked);
                    if (login.Checked != startup)
                    {
                        PreferenceStore.ChangeLogin(login.Checked, Application.ExecutablePath);
                        startup = login.Checked;
                    }
                    PreferenceStore.Save(requested);
                    ApplyPreferences(requested);
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    bool updatesChanged=automaticUpdates.Checked!=initialUpdates &&
                        automaticUpdates.Checked!=PublicUpdatesEnabled;
                    if (updatesChanged && !SetPublicUpdatesEnabled(automaticUpdates.Checked))
                        throw new IOException("无法保存更新设置。");
#endif
                    Navigate(Workspace.Home);
#if CHEZHI_PUBLIC_FIRST_INSTALL
                    if (updatesChanged && PublicUpdatesEnabled) CheckStartupUpdate();
#endif
                }
                catch (Exception)
                {
                    bool reloaded = false;
                    try
                    {
                        ApplyPreferences(PreferenceStore.Load());
                        latency.Checked = preferences.PublicPing;
                        chart.Checked = preferences.Chart;
                        retry.Checked = preferences.Reconnect;
                        auto.Checked = preferences.AutoConnect;
                        startup = login.Checked = PreferenceStore.LoginEnabled(Application.ExecutablePath);
#if CHEZHI_PUBLIC_FIRST_INSTALL
                        initialUpdates = automaticUpdates.Checked = UpdateBuildInfo.PublicUpdatesConfigured && PreferenceStore.AutomaticUpdates();
                        settingsUpdateGeneration = publicUpdateConsentGeneration;
#endif
                        reloaded = true;
                    }
                    catch (Exception) { ArchiveCoreEvent("preferences_reload_failed"); }
                    DialogUI.Show(this, reloaded ? "部分设置未能保存，已重新读取当前值，请核对。" :
                        "部分设置未能保存或读取，请重新打开设置核对。","设置",MessageBoxButtons.OK,MessageBoxIcon.Warning);
                }
            };
            ShowDetail(dialog,5);
        }

        private static string MonitorSummary()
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
        private static string CheckNetworkNow()
        {
            var link=ReadDefaultLink(null,true,false);
            string lines = "未读到默认 IPv4 路由";
            if (link != null)
            {
                var type = link.Adapter.NetworkInterfaceType;
                const int proprietaryVirtualIanaType = 53;
                string kind = type == NetworkInterfaceType.Tunnel || (int)type == proprietaryVirtualIanaType
                    ? "虚拟接口" : "接口";
                lines = "默认 IPv4 路由 · " + kind + " " + link.Index + "，网关延迟 " + Latency(link.LatencyMs);
            }
            try
            {
                var query=System.Net.Dns.GetHostAddressesAsync("www.apple.com.cn");
                if (query.Wait(3000))
                    lines+=query.Result.Length>0?"\r\n电脑 DNS 解析成功":"\r\n电脑 DNS 未返回地址";
                else
                {
                    ObserveDnsAsync(query);
                    lines+="\r\n电脑 DNS 响应超时";
                }
            }
            catch (Exception) { lines+="\r\n电脑 DNS 解析失败"; }
            return lines+"\r\n"+ReadHotspot()+"\r\n"+MonitorSummary();
        }
        private static async void ObserveDnsAsync(Task query)
        {
            try { await query.ConfigureAwait(false); } catch (Exception) { }
        }
        private void ShowNetworkPanel()
        {
            FlowLayoutPanel body;
            var dialog=DetailPanel("网络诊断与流量",out body);
            var test=PanelButton("重新检测");
            var overview=new PageGroup(body,"",true);
            var statusLine=overview.Add("校园网连接",state.PillText,test);
            var traffic=new PageGroup(body,"流量统计",false,true);
            counters.RollDay(DateTime.Today);
            traffic.Add("本次连接","下载  "+Bytes(counters.DownSession)+"      上传  "+Bytes(counters.UpSession));
            traffic.Add("今日累计","下载  "+Bytes(counters.DownToday)+"      上传  "+Bytes(counters.UpToday));
            tips.SetToolTip(traffic,"按默认网卡估算，包含其他应用。休眠或切换网卡时可能少计。");
            var checks=new PageGroup(body,"检测结果");
            var adapter=checks.Add("网卡与网关","等待检测");
            var dns=checks.Add("电脑 DNS","等待检测");
            var sharing=checks.Add("移动热点","等待检测");
            checks.Add("诊断报告","导出前可预览脱敏内容。",PageButton("预览报告",delegate { ExportDiagnostics(); }));
            test.Click+=async delegate {
                test.Enabled=false;
                adapter.Text=dns.Text=sharing.Text="正在检测…";
                string result;
                try { result=await Task.Run((Func<string>)CheckNetworkNow); }
                catch (Exception) { result="未完成检测，请重试。"; }
                if (dialog.IsDisposed || !dialog.Visible || resourcesDisposed) return;
                statusLine.Text="当前状态    "+state.PillText+"    ·    "+
                    (state.Network==ConnectionStates.NetworkState.InternetAvailable ? "核心已确认互联网可达" :
                     state.Network==ConnectionStates.NetworkState.AuthenticationRequired ? "网络要求认证" : "暂无有效互联网探测结果");
                string[] parts=result.Split(new[]{"\r\n"},3,StringSplitOptions.None);
                adapter.Text=parts[0];
                dns.Text=parts.Length>1 ? parts[1] : "暂无结果";
                sharing.Text=parts.Length>2 ? parts[2] : "暂无结果";
                test.Enabled=true;
            };
            dialog.Shown+=delegate { if (!isSelfTest) test.PerformClick(); };
            ShowDetail(dialog,3);
        }

#if CHEZHI_LOCAL_PORTABLE_V1 && CHEZHI_LICENSE_UI_TEST
        internal void CheckLocalPortableVersionForTest()
        {
            RequireFixture(railVersion.Text == "版本  1.0.0", "local portable sidebar version");
            ShowAboutPage();
            RequireFixture(HasVersionLabel(this), "local portable About page version");
            Console.WriteLine("PASS rendered sidebar and About display 1.0.0");
        }

        private static bool HasVersionLabel(Control parent)
        {
            foreach (Control child in parent.Controls)
                if (child.Text.StartsWith("1.0.0 · 授权候选版", StringComparison.Ordinal) ||
                    HasVersionLabel(child)) return true;
            return false;
        }
#endif

        private void ShowAboutPage()
        {
            FlowLayoutPanel body;
            var page=DetailPanel("关于澈知",out body);
            var intro=new PageGroup(body,"澈知科技",true);
            intro.Add("校园网客户端",BuildLabel+"   ·   构建 "+SourceRevision);
            var support=new PageGroup(body,"帮助与维护");
#if CHEZHI_UPDATE_PREVIEW
#if CHEZHI_PUBLIC_FIRST_INSTALL
            if (!isSelfTest)
                automaticCheckLabel = support.Add("软件更新",automaticCheckSummary,PageButton("检查更新",ShowPublicUpdatePanel));
#else
            foreach(ToolStripItem entry in trayMenu.Items)
            {
                if(entry.Text!="检查更新") continue;
                var target=entry;
                support.Add("软件更新","查看当前版本与可用的更新信息。",PageButton("检查更新",delegate { target.PerformClick(); }));
            }
#endif
#endif
            support.Add("使用指南与许可","了解首次连接、服务恢复和第三方组件许可。",PageButton("阅读说明",ShowAbout));
            var app=new PageGroup(body,"");
            app.Add("退出澈知","退出会停止认证。只想收起窗口，请点击右上角的关闭按钮。",PageButton("退出程序",delegate { exitRequested=true; Close(); }));
            ShowDetail(page,6);
        }

        private void ShowAbout()
        {
            string text = "澈知科技 " + BuildLabel + " · 提交 " + SourceRevision + "\r\n\r\n使用指南\r\n\r\n【首次连接】\r\n1. 在天翼客户端里断开并完全退出，关闭移动热点；\r\n2. 输入校园网账号和密码，点击“立即连接”；\r\n3. 如提示天翼后台服务仍在运行，按提示确认管理员操作，程序会继续连接；\r\n4. 连接成功后，到 Windows 设置开启移动热点即可共享。\r\n\r\n【状态说明】\r\n· “正在等待接入校园网”：还没检测到校园网，请检查网线/Wi-Fi；\r\n· “已联网”：正在沿用现有校园网会话，可直接上网。本次未重新验证账号密码；\r\n  程序会保持运行，该会话失效后自动用你保存的账号重新认证；\r\n· “已认证”：本程序已完成认证并持续保持在线。\r\n\r\n【日常使用】\r\n· 关闭窗口＝最小化到托盘继续运行，双击托盘图标可重新打开；\r\n· 退出请用托盘菜单的“退出程序”；\r\n· 想换回官方客户端：先关热点、停止认证，再点“恢复天翼”；\r\n· 电脑重启后可直接点击“立即连接”。如需单独切换服务，可使用“准备连接”。\r\n\r\n【账号安全】\r\n· 账号密码用当前 Windows 用户加密保存，仅本人可读取；\r\n· 输入框右侧“显示”可查看密码，托盘菜单可删除保存记录；\r\n· 运行期间凭据仍会短暂存在于内存中。\r\n\r\n【风险须知】\r\n认证协议为明文 HTTP，密码的加密密钥内嵌于所有客户端中——同一校园网内的窃听者抓到登录报文即可还原密码。请勿在其它场合复用本密码。\r\n\r\n———— 以下为第三方组件许可 ————\r\n\r\n";
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(LicenseResource))
            using (var reader = s == null ? null : new StreamReader(s, Encoding.UTF8))
            {
                if (reader != null) text += reader.ReadToEnd(); // 资源缺失时仅显示使用指南
            }
            DialogUI.Document(this,"使用说明与开源许可",text,false);
        }
    }
}
