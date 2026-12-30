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
        private static Size MeasureLine(Graphics graphics, string value, Font font)
        {
            return TextRenderer.MeasureText(graphics, value ?? "", font, new Size(32767, 32767),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        private static int MeasureWrapped(Graphics graphics, string value, Font font, int width)
        {
            return TextRenderer.MeasureText(graphics, value ?? "", font, new Size(Math.Max(1, width), 32767),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        }

        // Use a full-width vertical group only when the regular columns cannot
        // fit the actual font metrics. No controls are recreated during reflow.
        private static int ReflowButtonGroup(TableLayoutPanel grid, ModernButton[] buttons,
            string[] longestLabels, float[] weights, Graphics graphics, int available, int height, int padding)
        {
            bool stacked = false;
            for (int i = 0; i < buttons.Length; i++)
            {
                int needed = Math.Max(MeasureLine(graphics, buttons[i].Text, buttons[i].Font).Width,
                    MeasureLine(graphics, longestLabels[i], buttons[i].Font).Width) + padding * 2 +
                    (i == buttons.Length - 1 ? 0 : 8); // use the target horizontal margin, not the previous mode
                if (available * weights[i] / 100F < needed) stacked = true;
            }
            int rows = stacked ? buttons.Length : 1, columns = stacked ? 1 : buttons.Length;
            if (grid.RowCount != rows || grid.ColumnCount != columns)
            {
                grid.SuspendLayout();
                try
                {
                    grid.Controls.Clear();
                    grid.RowStyles.Clear(); grid.ColumnStyles.Clear();
                    grid.RowCount = rows; grid.ColumnCount = columns;
                    for (int i = 0; i < rows; i++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100F / rows));
                    for (int i = 0; i < columns; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, stacked ? 100F : weights[i]));
                    for (int i = 0; i < buttons.Length; i++) grid.Controls.Add(buttons[i], stacked ? 0 : i, stacked ? i : 0);
                }
                finally { grid.ResumeLayout(true); }
            }
            // Include a vertical gap in stacked mode; retain a stable horizontal margin.
            for (int i = 0; i < buttons.Length; i++)
                buttons[i].Margin = stacked ? new Padding(0, 0, 0, i == buttons.Length - 1 ? 0 : padding / 2) :
                    new Padding(0, 0, i == buttons.Length - 1 ? 0 : 8, 0);
            return rows * (height + (stacked ? padding / 2 : 0));
        }

        private void QueueAdaptiveLayout()
        {
            if (restoringWindow || iconic || layoutRefreshQueued || IsDisposed || Disposing || resourcesDisposed || !IsHandleCreated) return;
            layoutRefreshQueued = true;
            try { BeginInvoke((Action)delegate { layoutRefreshQueued = false; RefreshAdaptiveLayout(); }); }
            catch (InvalidOperationException) { layoutRefreshQueued = false; }
        }

        private void RefreshAdaptiveLayout()
        {
            if (!iconic && !IsDisposed && !Disposing && !resourcesDisposed && reflowLayout != null) reflowLayout();
        }


        // The home page projects the existing controls and domain state. It never
        // owns credentials, starts a second sampler or grants operation rights.
        private enum Workspace { Home, Account, Hotspot, All }
        private Workspace workspace;
        private sealed class WorkspaceSurface : Panel
        {
            internal WorkspaceSurface() { DoubleBuffered = true; ResizeRedraw = true; }
        }
        private readonly Panel home = new WorkspaceSurface { Dock=DockStyle.Fill, AutoScroll=true, BackColor=FormBgColor };
        // Buffer nested child windows only on the detail pages. The main form's
        // DoubleBuffered flag does not cover their native paint operations.
        private sealed class DetailHost : Panel
        {
            protected override CreateParams CreateParams
            {
                get
                {
                    const int WS_EX_COMPOSITED=0x02000000;
                    var cp=base.CreateParams;
                    cp.ExStyle|=WS_EX_COMPOSITED;
                    return cp;
                }
            }
        }
        private readonly Panel detail=new DetailHost {Dock=DockStyle.Fill,Visible=false,BackColor=FormBgColor};
        private readonly Panel rail = new Panel { Dock=DockStyle.Left, AutoScroll=false, BackColor=Color.FromArgb(218,224,255) };
        private readonly ModernButton mainAction = new ModernButton { CornerRadius=18 };
        private readonly Label connectionTitle = HomeLabel("",17,true);
        private readonly Label connectionDetail = HomeLabel("",10,false);
        private readonly Label sessionTime = HomeLabel("—",14,true);
        private readonly Label latency = HomeLabel("—",14,true);
        private readonly Label latencyTitle = HomeLabel("网关延迟",9,false);
        private readonly Label hotspotValue = HomeLabel("待检查",13,true);
        private sealed class SpeedReading : Control
        {
            private readonly bool upload;
            private readonly Font compactFont=new Font("Microsoft YaHei UI",10,FontStyle.Bold);
            internal SpeedReading(bool up)
            {
                upload=up;
                DoubleBuffered=true;
                ResizeRedraw=true;
                Text="—";
                AccessibleName=up ? "上传速度" : "下载速度";
                Font=new Font("Microsoft YaHei UI",13,FontStyle.Bold);
            }
            protected override void Dispose(bool disposing)
            {
                if(disposing) compactFont.Dispose();
                base.Dispose(disposing);
            }
            protected override void OnTextChanged(EventArgs e)
            {
                base.OnTextChanged(e); Invalidate();
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g=e.Graphics;
                string caption=upload ? "上传 " : "下载 ";
                // Both columns use the same width budget, independent of the live rates.
                Font face=TextRenderer.MeasureText(g,"下载 ",Font).Width+
                    TextRenderer.MeasureText(g,"1000.0 MB/s",Font).Width <= Width ? Font : compactFont;
                int label=TextRenderer.MeasureText(g,caption,face).Width;
                int value=TextRenderer.MeasureText(g,Text,face).Width;
                int x=Math.Max(0,(Width-label-value)/2);
                const TextFormatFlags flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine;
                TextRenderer.DrawText(g,caption,face,new Rectangle(x,0,label,Height),ForeColor,flags);
                x+=label;
                TextRenderer.DrawText(g,Text,face,new Rectangle(x,0,Math.Max(1,Width-x),Height),
                    Color.FromArgb(23,30,54),flags);
            }
        }
        private readonly SpeedReading received=new SpeedReading(false);
        private readonly SpeedReading sent=new SpeedReading(true);
        private readonly Label daily = HomeLabel("今日流量　—",10,false);
        private readonly Label pageTitle = HomeLabel("网络连接",18,true);
        private readonly Label chartTitle = HomeLabel("实时网速",10,true);
        private readonly Label chartPeriod = HomeLabel("最近 60 秒",9,false);
        private readonly Label[] railSections={
            HomeLabel("校园网络",9,false),HomeLabel("工具与授权",9,false),HomeLabel("应用",9,false)
        };
        private readonly Panel railFooter=new Panel {Dock=DockStyle.Bottom};
        private readonly Label railState=HomeLabel("未连接",10,true);
        private readonly Label railVersion=HomeLabel("",9,false);
        private readonly Label railIndicator=HomeLabel("●",12,true);
        private readonly Panel railRule=new Panel {BackColor=Color.FromArgb(189,200,232)};
        private readonly NavigationButton[] navigation = new NavigationButton[7];
        private TableLayoutPanel graphHost;
        private ModernCard speedCard, connectionCard;
        private bool placingHome;

        private static Label HomeLabel(string text, float size, bool bold)
        {
            return new Label { Text=text, AutoSize=false, UseMnemonic=false, TextAlign=ContentAlignment.MiddleLeft,
                ForeColor=bold ? Color.FromArgb(23,30,54) : Color.FromArgb(85,99,125),
                Font=new Font("Microsoft YaHei UI",size,bold ? FontStyle.Bold : FontStyle.Regular) };
        }

        private sealed class NavigationButton : Button
        {
            internal bool Selected;
            internal string Glyph;
            internal bool Compact;
            private readonly Font symbol=new Font("Segoe MDL2 Assets",14);
            internal NavigationButton()
            {
                FlatStyle=FlatStyle.Flat; FlatAppearance.BorderSize=0; Cursor=Cursors.Hand;
                Font=new Font("Microsoft YaHei UI",10.5F);
                SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw,true);
            }
            protected override void Dispose(bool disposing)
            {
                if(disposing) symbol.Dispose();
                base.Dispose(disposing);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g=e.Graphics;
                g.Clear(Parent.BackColor); g.SmoothingMode=SmoothingMode.AntiAlias;
                int pad=Math.Max(2,Height/3);
                if(Selected || ClientRectangle.Contains(PointToClient(Cursor.Position)) || Focused)
                    using(var path=CreateRoundedPath(new Rectangle(0,0,Width-1,Height-1),Height/4))
                    using(var brush=new SolidBrush(Selected ? Color.FromArgb(60,133,255) : Color.FromArgb(241,246,255)))
                        g.FillPath(brush,path);
                var color=Selected ? Color.White : Color.FromArgb(43,57,87);
                const TextFormatFlags style=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix;
                TextRenderer.DrawText(g,Glyph,symbol,new Rectangle(0,0,Compact ? Width : pad*3,Height),color,style|TextFormatFlags.HorizontalCenter);
                if(!Compact) TextRenderer.DrawText(g,Text,Font,new Rectangle(pad*3,0,Width-pad*3,Height),color,style);
                if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-4,-4));
            }
        }

        private void BuildWorkspace(TableLayoutPanel dashboard)
        {
            graphHost=dashboard;
            Controls.Add(home);
            Controls.Add(detail);
            detail.SizeChanged+=delegate { if(!restoringWindow) SizeDetail(null,EventArgs.Empty); };
            Controls.Add(rail);
            var brand=HomeLabel("澈知",16,true);
            var logo=new HeaderPanel {Dock=DockStyle.None};
            rail.Controls.AddRange(new Control[]{logo,brand});
            rail.Controls.AddRange(railSections);
            rail.Controls.Add(railFooter);
            railFooter.Controls.AddRange(new Control[]{railRule,railIndicator,railState,railVersion});
            railIndicator.TextAlign=ContentAlignment.MiddleCenter;
            railVersion.Text="版本  "+BuildLabel.Split(' ')[0];
            string[] names={"网络连接","校园网账号","移动热点","网络诊断","软件授权","偏好设置","关于澈知"};
            string[] glyphs={"\uE701","\uE77B","\uE968","\uE9D9","\uEA18","\uE713","\uE946"};
            for(int i=0;i<names.Length;i++)
            {
                int index=i;
                var button=new NavigationButton {Text=names[i], Glyph=glyphs[i], AccessibleName=names[i]};
                button.Click+=delegate {
                    switch(index)
                    {
                        case 0: Navigate(Workspace.Home); break;
                        case 1: Navigate(Workspace.Account); break;
                        case 2: Navigate(Workspace.Hotspot); break;
                        case 3: ShowNetworkPanel(); break;
                        case 4: ShowLicenseCenter(); break;
                        case 5: ShowPreferencesPage(false); break;
                        case 6: ShowAboutPage(); break;
                    }
                };
                navigation[i]=button; rail.Controls.Add(button); tips.SetToolTip(button,names[i]);
            }
            trayMenu.Items.Insert(trayMenu.Items.Count-1,new ToolStripMenuItem("全部操作",null,delegate {ShowFromTray(); Navigate(Workspace.All);}));
            connectionCard=new ModernCard {BackColor=Color.FromArgb(237,244,255)};
            speedCard=new ModernCard {BackColor=Color.White};
            var flowRule=new Panel {BackColor=Color.FromArgb(232,235,245)};
            speedCard.Controls.Add(flowRule);
            var duration=HomeLabel("在线时长",9,false);
            var hotspotTitle=HomeLabel("移动热点",9,false);
            var splitOne=new Panel {BackColor=Color.FromArgb(217,226,243)};
            var splitTwo=new Panel {BackColor=splitOne.BackColor};
            connectionCard.Controls.AddRange(new Control[]{splitOne,splitTwo});
            var rule=new Panel {BackColor=Color.FromArgb(215,227,247)};
            mainAction.Click+=delegate {
                if(stop.Enabled) { StopClicked(stop,EventArgs.Empty); return; }
                if(!connect.Enabled) return;
#if CHEZHI_LICENSED
                if(authorizationLocked) { ConnectClicked(connect,EventArgs.Empty); return; }
#endif
                if(String.IsNullOrWhiteSpace(account.Text) || password.TextLength==0)
                {
                    Navigate(Workspace.Account);
                    if(account.TextLength==0) account.Focus(); else password.Focus();
                    return;
                }
                ConnectClicked(connect,EventArgs.Empty);
            };
            home.Controls.AddRange(new Control[]{pageTitle,connectionCard,speedCard});
            connectionCard.Controls.AddRange(new Control[]{connectionTitle,connectionDetail,mainAction,rule,
                duration,sessionTime,latencyTitle,latency,hotspotTitle,hotspotValue});
            speedCard.Controls.AddRange(new Control[]{chartTitle,chartPeriod,received,sent,daily});
            chartPeriod.TextAlign=ContentAlignment.MiddleRight;
            received.ForeColor=ToneBusy; sent.ForeColor=Color.FromArgb(135,75,240);
            foreach(Control c in new Control[]{connect,stop})
            {
                c.EnabledChanged+=delegate { SyncMainAction(); };
                c.TextChanged+=delegate { SyncMainAction(); };
            }
            status.TextChanged+=delegate { connectionDetail.Text=status.Text; PlaceHome(); };
            connectionDetail.Text=status.Text;
            gatewayLatency.TextChanged+=delegate {
                latencyTitle.Text=preferences.PublicPing ? "公网延迟" : "网关延迟";
                latency.Text=gatewayLatency.Text.Split('\n').Last();
            };
            downloadRate.TextChanged+=delegate { received.Text=downloadRate.Text.Split('\n').Last(); };
            uploadRate.TextChanged+=delegate { sent.Text=uploadRate.Text.Split('\n').Last(); };
            arrangeCards=delegate(Graphics graphics,Func<int,int> px,int w,int header) {
                bool compact=w<px(525) || home.ClientSize.Height<px(440);
                int pad=px(compact ? 14 : 24), gap=px(compact ? 9 : 14), inner=w-2*pad;
                int left=pad;
                bool narrow=inner<px(410);
                int action=Math.Max(px(110),MeasureLine(graphics,mainAction.Text,mainAction.Font).Width+px(40)), textWidth=w-left-pad-(narrow ? 0 : action+gap);
                int titleHeight=Math.Max(px(35),MeasureWrapped(graphics,connectionTitle.Text,connectionTitle.Font,Math.Max(1,textWidth))+px(3));
                int detailHeight=Math.Max(px(22),MeasureWrapped(graphics,connectionDetail.Text,connectionDetail.Font,Math.Max(1,textWidth))+px(4));
                int extra=narrow ? 0 : Math.Max(0,Math.Min(px(10),(home.ClientSize.Height-px(640))/6));
                int start=pad+extra;
                int top=start+titleHeight+detailHeight;
                connectionTitle.SetBounds(left,start,textWidth,titleHeight);
                connectionDetail.SetBounds(left,start+titleHeight,textWidth,detailHeight);
                mainAction.SetBounds(narrow ? pad : w-pad-action,narrow ? top+gap : start+(top-start-px(44))/2,narrow ? inner : action,px(44));
                if(narrow) top+=gap+px(44);
                top+=px(compact ? 10 : 24)+extra; rule.SetBounds(pad,top,inner,1); top+=gap+extra/2;
                int col=inner/3;
                int inset=narrow ? 0 : col/5;
                if(col<px(110))
                {
                    // Long times and latency values need the full row in compact mode.
                    splitOne.Visible=splitTwo.Visible=false;
                    int row=px(29), label=px(110);
                    duration.SetBounds(pad,top,label,row);
                    sessionTime.SetBounds(pad+label,top,inner-label,row);
                    latencyTitle.SetBounds(pad,top+row,label,row);
                    latency.SetBounds(pad+label,top+row,inner-label,row);
                    hotspotTitle.SetBounds(pad,top+2*row,label,row);
                    hotspotValue.SetBounds(pad+label,top+2*row,inner-label,row);
                    connectionCard.Size=new Size(w,top+3*row+pad);
                }
                else
                {
                    splitOne.Visible=splitTwo.Visible=true;
                    splitOne.SetBounds(pad+col,top,1,px(60));
                    splitTwo.SetBounds(pad+2*col,top,1,px(60));
                    duration.SetBounds(pad,top,col,px(25)); sessionTime.SetBounds(pad,top+px(25),col,px(37));
                    latencyTitle.SetBounds(pad+col+inset,top,col-inset,px(25)); latency.SetBounds(pad+col+inset,top+px(25),col-inset,px(37));
                    hotspotTitle.SetBounds(pad+2*col+inset,top,col-inset,px(25)); hotspotValue.SetBounds(pad+2*col+inset,top+px(25),col-inset,px(37));
                    connectionCard.Size=new Size(w,top+px(62)+pad+extra);
                }
                int rates=narrow ? px(88) : px(54);
                int topBand=px(31);
                chartTitle.SetBounds(pad,px(8),inner/2,px(24));
                chartPeriod.SetBounds(pad+inner/2,px(8),inner/2,px(24));
                chartPeriod.Text=preferences.Chart ? "最近 60 秒" : "曲线已关闭";
                received.SetBounds(pad,topBand,narrow ? inner : inner/2,narrow ? rates/2 : rates);
                sent.SetBounds(narrow ? pad : pad+inner/2,topBand+(narrow ? rates/2 : 0),narrow ? inner : inner/2,narrow ? rates/2 : rates);
                rates+=topBand-px(10);
                int footer=Math.Max(px(32),MeasureWrapped(graphics,daily.Text,daily.Font,inner)+px(6));
                // Share the same bottom inset as the sidebar and the detail pages.
                int insetBottom=px(8);
                int reserved=header+px(14)+connectionCard.Height+rates+gap*2+footer+px(6)+insetBottom;
                int chart=preferences.Chart ? Math.Max(px(56),home.ClientSize.Height-reserved) : 0;
                graph.Visible=preferences.Chart;
                graph.SetBounds(pad,rates+gap,inner,chart);
                int bottom=rates+chart+gap*2;
                flowRule.SetBounds(pad,bottom-gap/2,inner,1);
                daily.SetBounds(pad,bottom,inner,footer);
                speedCard.Size=new Size(w,bottom+footer+px(6));

            };
            Resize+=delegate { if(!restoringWindow) LayoutRail(); };
            home.ClientSizeChanged+=delegate { if(!restoringWindow && !iconic) PlaceHome(); };
            home.VisibleChanged+=delegate { if(!restoringWindow) PlaceHome(); };
            LayoutRail(); Navigate(Workspace.Home); UpdateConnectionPill();
        }

        private bool arrangingRail;
        private void LayoutRail()
        {
            if(iconic || arrangingRail || resourcesDisposed || WindowState==FormWindowState.Minimized) return;
            arrangingRail=true;
            try { ArrangeNavigation(); }
            finally { arrangingRail=false; }
        }

        private void ArrangeNavigation()
        {
            if(rail.IsDisposed || navigation[0]==null) return;
            using(var g=CreateGraphics())
            {
                Func<int,int> px=n=>(int)Math.Ceiling(n*g.DpiX/96f);
                bool compact=ClientSize.Width<px(810);
                bool horizontal=ClientSize.Width<px(640) || ClientSize.Height<px(423);
                bool footer=!horizontal && !compact && ClientSize.Height>=px(476);
                bool groups=footer && ClientSize.Height>=px(554);
                foreach(var label in railSections) label.Visible=groups;
                railFooter.Visible=footer;
                rail.Dock=horizontal ? DockStyle.Top : DockStyle.Left;
                if(horizontal)
                {
                    rail.Height=px(50);
                    rail.Controls[0].Visible=rail.Controls[1].Visible=false;
                    int slot=rail.ClientSize.Width/navigation.Length;
                    for(int i=0;i<navigation.Length;i++)
                    {
                        navigation[i].Compact=true;
                        navigation[i].SetBounds(i*slot+2,px(4),slot-4,px(42));
                        navigation[i].Invalidate();
                    }
                    return;
                }
                rail.Controls[0].Visible=true;
                rail.Width=px(compact ? 64 : 192);
                int h=ClientSize.Height;
                int width=rail.ClientSize.Width;
                int top=h<px(520) ? px(66) : px(82);
                railFooter.Height=px(55);
                int bottom=h-(footer ? railFooter.Height : px(10));
                rail.Controls[0].SetBounds(px(compact ? 11 : 22),(top-px(46))/2,px(48),px(48));
                rail.Controls[1].Visible=!compact;
                rail.Controls[1].SetBounds(px(77),(top-px(46))/2,px(110),px(48));
                if(footer)
                {
                    railRule.SetBounds(px(16),0,width-px(32),1);
                    railIndicator.SetBounds(px(15),px(5),px(24),px(24));
                    railState.SetBounds(px(42),px(5),width-px(46),px(24));
                    railVersion.SetBounds(px(42),railFooter.Height-px(25),width-px(46),px(21));
                }
                // Distribute spare height across groups, keeping the last item
                // immediately above the status strip even on a maximized screen.
                int caption=groups ? px(26) : 0;
                int space=bottom-top-3*caption;
                int step=Math.Min(px(66),space/7);
                int between=(space-step*7)/2;
                int height=Math.Min(px(51),step-px(4));
                int y=top;
                for(int i=0;i<navigation.Length;i++)
                {
                    if(i==0 || i==3 || i==5)
                    {
                        if(i!=0) y+=between;
                        if(groups)
                        {
                            int group=i==0 ? 0 : i==3 ? 1 : 2;
                            railSections[group].SetBounds(px(22),y,width-px(30),caption);
                            y+=caption;
                        }
                    }
                    var b=navigation[i];
                    b.Compact=compact;
                    b.SetBounds(px(9),y+(step-height)/2,width-px(18),height);
                    b.Invalidate();
                    y+=step;
                }
            }
        }
        private Action<Graphics,Func<int,int>,int,int> arrangeCards;
        private void PlaceHome(bool beforeShow=false)
        {
            if(iconic || placingHome || arrangeCards==null || workspace!=Workspace.Home || resourcesDisposed || (!beforeShow && !home.Visible)) return;
            placingHome=true;
            try
            {
                using(var g=home.CreateGraphics())
                {
                    Func<int,int> px=n=>(int)Math.Ceiling(n*g.DpiX/96f);
                    // A scrollbar can change both the usable width and the scroll
                    // origin during this layout. Reconcile before painting the frame.
                    for (int pass = 0; pass < 3; pass++) {
                        Size viewport = home.ClientSize;
                        Point origin=home.AutoScrollPosition;
                        bool small=viewport.Width<px(560) || viewport.Height<px(440);
                        int pad=px(small ? 12 : 22), width=Math.Max(1,viewport.Width-pad*2);
                        int heading = Math.Max(px(42), pageTitle.Font.Height);
                        int header=Math.Max(px(small ? 51 : 69), heading + px(8));
                        pageTitle.SetBounds(origin.X+pad,origin.Y+(header-heading)/2,width,heading);
                        arrangeCards(g,px,width,header);
                        connectionCard.Location=new Point(origin.X+pad,origin.Y+header);
                        speedCard.Location=new Point(origin.X+pad,connectionCard.Bottom+px(14));
                        home.AutoScrollMinSize=new Size(0,speedCard.Bottom-origin.Y+px(8));
                        home.PerformLayout();
                        if (viewport == home.ClientSize && origin == home.AutoScrollPosition) break;
                    }
                }
            }
            finally { placingHome=false; }
        }

        private void SyncMainAction()
        {
            var source=stop.Enabled ? stop : connect;
            mainAction.Text=source.Text;
            mainAction.Enabled=source.Enabled;
            mainAction.Kind=source==stop && source.Kind==ButtonKind.Danger ? ButtonKind.Normal : source.Kind;
            PlaceHome();
        }

        private void Navigate(Workspace page)
        {
            workspace=page;
            password.UseSystemPasswordChar=true; reveal.Text="显示";
            bool overview=page==Workspace.Home;
            // Keep a destination visible before retiring the previous surface.
            if(overview) { home.Show(); scrollRoot.Hide(); }
            else { scrollRoot.Show(); home.Hide(); }
            detail.Hide();
            DisposeDetailContent(detail.Controls.Cast<Control>().ToArray());
            if(overview)
            {
                graph.Dock=DockStyle.None;
                if(graph.Parent!=speedCard) speedCard.Controls.Add(graph);
            }
            else if(graph.Parent!=graphHost)
            {
                graph.Dock=DockStyle.Fill; graphHost.Controls.Add(graph,0,1);
            }
            AcceptButton=page==Workspace.All ? connect : null;
            for(int i=0;i<navigation.Length;i++)
            {
                navigation[i].Selected=i==(int)page && page!=Workspace.All;
                navigation[i].Invalidate();
            }
            SyncMainAction();
            scrollRoot.AutoScrollPosition=Point.Empty; home.AutoScrollPosition=Point.Empty;
            RefreshAdaptiveLayout(); PlaceHome();
        }

        private void DisposeDetailContent(Control[] previous)
        {
#if CHEZHI_LICENSED
            refreshLicensePage=null;
#endif
            foreach(Control control in previous) control.Dispose();
        }

        private void SizeDetail(object sender,EventArgs args)
        {
            if(iconic || detail.Controls.Count<2 || resourcesDisposed || (!detail.Visible && !restoringWindow)) return;
            using(var g=detail.CreateGraphics())
            {
                float scale=g.DpiX/96f;
                bool compact=detail.Width<550*scale || detail.Height<440*scale;
                int pad=(int)Math.Ceiling((compact ? 10 : 20)*scale);
                detail.Padding=new Padding(pad,0,pad,(int)Math.Ceiling(10*scale));
                foreach(Control c in detail.Controls)
                    if(c is Label) c.Height=Math.Max((int)Math.Ceiling((compact ? 47 : 62)*scale), c.Font.Height + pad);
            }
        }

        private void ShowDetail(Form page,int index)
        {
            password.UseSystemPasswordChar=true;
            reveal.Text="显示";
            AcceptButton=null;
            for(int i=0;i<navigation.Length;i++)
            {
                navigation[i].Selected=i==index;
                navigation[i].Invalidate();
            }
            var heading=HomeLabel(navigation[index].Text,18,true);
            heading.Dock=DockStyle.Top;

            page.TopLevel=false;
            page.FormBorderStyle=FormBorderStyle.None;
            page.MinimumSize=Size.Empty;
            page.Dock=DockStyle.Fill;
            page.BackColor=FormBgColor;
            // Keep the host shown across detail-to-detail navigation. Batch
            // docking so no intermediate layout presents an empty header/body.
            var previous=detail.Controls.Cast<Control>().ToArray();
            detail.SuspendLayout();
            try
            {
                detail.Controls.Add(page);
                detail.Controls.Add(heading);
                detail.Show();
                SizeDetail(null,EventArgs.Empty);
                // Docking is suspended. Give the incoming HWND its final bounds
                // behind the outgoing controls before retiring those controls.
                Rectangle area=detail.DisplayRectangle;
                heading.SetBounds(area.X,area.Y,area.Width,heading.Height);
                page.SetBounds(area.X,heading.Bottom,area.Width,Math.Max(0,area.Height-heading.Height));
                page.Show();
                DisposeDetailContent(previous);
            }
            finally { detail.ResumeLayout(true); }
            home.Hide(); scrollRoot.Hide();
        }

#if CHEZHI_LICENSED
        private Button LicenseAction(string caption, Func<Task> execute)
        {
            return PageButton(caption, async delegate {
                if (resourcesDisposed || IsDisposed || Disposing || exitRequested || powerSuspended) return;
                if (!licenseManagementPending && LicenseManagementContextValid())
                {
                    await execute();
                    return;
                }

                var intent = CurrentPermissions().Stop;
                if (!licenseManagementPending && !licenseGate.Busy && !stopping &&
                    (intent == ConnectionStates.StopIntent.StopCore ||
                     intent == ConnectionStates.StopIntent.CancelConnection ||
                     intent == ConnectionStates.StopIntent.CancelRetry))
                {
#if CHEZHI_LICENSED_TEST
                    // Simulate declining the stop prompt without interrupting a real session.
                    if (isSelfTest && licenseClickProbe != null) { licenseClickProbe("confirm:" + caption); return; }
#endif
                    int generation = taskGeneration;
                    string prompt = "“" + caption + "”需要先停止校园网认证，网络和热点可能中断。\n" +
                        "停止后，请在此页再次点击“" + caption + "”。\n\n现在停止认证吗？";
                    if (DialogUI.Show(this, prompt, "软件授权", MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2,"停止认证") == DialogResult.Yes &&
                        !resourcesDisposed && !IsDisposed && !Disposing && !exitRequested && !powerSuspended &&
                        !licenseManagementPending && !licenseGate.Busy && generation == taskGeneration &&
                        CurrentPermissions().Stop == intent)
                        StopClicked(stop, EventArgs.Empty);
                    return;
                }
                DialogUI.Show(this, stopping ? "正在停止认证，请在停止后重试。" :
                    serviceBusy ? "正在切换系统服务，请稍后重试。" :
                    licenseManagementPending || licenseGate.Busy ? "正在处理授权，请稍后重试。" :
                    "连接状态正在变化，请稍后重试。", "软件授权", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
        }
#endif
        private void ShowLicenseCenter()
        {
            FlowLayoutPanel body;
            var dialog=DetailPanel("软件授权",out body);
#if CHEZHI_LICENSED
            RefreshOperationPermissions();
            var online=new PageGroup(body,"本机授权",true);
            var activate=PageButton(trayLicenseActivate.Text,async delegate { await RunAuthorizationEntryAsync(true); });
            var summary=online.Add("授权状态","授权核验中…",activate);
            var cards=new PageGroup(body,"卡密管理");
            cards.Add("更换卡密","使用新卡密重新验证这台电脑。",LicenseAction("更换卡密",() => ManageLicenseAsync(false)));
            cards.Add("清除保存记录","移除本机保存的卡密，保留设备身份。",LicenseAction("清除卡密",() => ManageLicenseAsync(true)));
            var offline=new PageGroup(body,"离线授权");
            offline.Add("导出设备申请","通过可联网的设备将申请文件交给客服。",LicenseAction("导出申请",() => ManageOfflineLicenseAsync(0)));
            offline.Add("导入授权文件","在发起申请的电脑上导入客服签发的文件。",LicenseAction("导入文件",() => ManageOfflineLicenseAsync(1)));
            offline.Add("检查有效期","离线授权只验证软件使用权，校园网需单独认证。",LicenseAction("检查授权",() => ManageOfflineLicenseAsync(2)));
            offline.Add("核对卡密","确认卡密与已保存的离线授权一致。",LicenseAction("核对卡密",() => ManageOfflineLicenseAsync(3)));
#else
            new PageGroup(body,"本机授权",true).Add("当前构建未启用卡密授权","请使用授权版客户端管理卡密和离线授权。");
#endif
            ShowDetail(dialog,4);
#if CHEZHI_LICENSED
            refreshLicensePage=delegate {
                activate.Text=trayLicenseActivate.Text;
                activate.Enabled=trayLicenseActivate.Enabled && !loadingCredentials;
                summary.Text=licenseGate.DisplaySummary ?? licenseGate.Message;
            };
            refreshLicensePage();
#endif
        }


        private void FitInitialWindow()
        {
            RefreshAdaptiveLayout();
            Rectangle work = Screen.FromControl(this).WorkingArea;
            int height = Math.Min(work.Height, Height);
            int width = Math.Min(work.Width, Width);
            Size = new Size(width, height);
            Location = new Point(work.Left + Math.Max(0, (work.Width - Width) / 2),
                work.Top + Math.Max(0, (work.Height - Height) / 2));
        }

        private bool iconic, restoringWindow;
        private bool initialFramePrepared;
        private FormWindowState lastOpenState=FormWindowState.Normal;

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (initialFramePrepared) return;
            FitInitialWindow();
            ArrangeRestoredPage();
            initialFramePrepared = true;
        }

        protected override void OnShown(EventArgs e)
        {
            PresentRestoredPage();
            base.OnShown(e);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, uint flags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int command);

        [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct NativeWindowRect
        {
            internal int Left, Top, Right, Bottom;
            internal Rectangle Bounds { get { return Rectangle.FromLTRB(Left, Top, Right, Bottom); } }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out NativeWindowRect bounds);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);

        private void ArrangeRestoredPage()
        {
            LayoutRail();
            // Visible includes ancestor visibility. While hidden, the existing
            // detail children identify the page without rebuilding its controls.
            if(detail.Controls.Count!=0) SizeDetail(null,EventArgs.Empty);
            else if(workspace==Workspace.Home) PlaceHome(true);
            else RefreshAdaptiveLayout();
        }

        private void PresentRestoredPage()
        {
            if(!IsHandleCreated || IsDisposed || Disposing || !Visible || iconic) return;
            // Finish painting native children too, without a separate erase pass.
            const uint RDW_INVALIDATE=1, RDW_NOERASE=32, RDW_ALLCHILDREN=128, RDW_UPDATENOW=256;
            if(!RedrawWindow(Handle,IntPtr.Zero,IntPtr.Zero,RDW_INVALIDATE|RDW_NOERASE|RDW_ALLCHILDREN|RDW_UPDATENOW))
                Invalidate(true);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_DPICHANGED=0x02E0, WM_SIZE=5, SIZE_RESTORED=0, SIZE_MINIMIZED=1, SIZE_MAXIMIZED=2;
            const int WM_WINDOWPOSCHANGED = 0x0047;
            NativeWindowRect nativeRestore;
            if (m.Msg == WM_WINDOWPOSCHANGED && initialFramePrepared && Visible && !restoringWindow && !Disposing &&
                !resourcesDisposed && (iconic || lastOpenState == FormWindowState.Maximized) &&
                !IsIconic(m.HWnd) && !IsZoomed(m.HWnd) && GetWindowRect(m.HWnd, out nativeRestore))
            {
                // WinForms can reapply its saved client size after Windows has
                // restored the outer rectangle, using different frame metrics.
                // Keep the placement just applied by Windows and present once.
                restoringWindow = true;
                try
                {
                    base.WndProc(ref m);
                    if (WindowState == FormWindowState.Normal && Bounds != nativeRestore.Bounds)
                        Bounds = nativeRestore.Bounds;
                    ArrangeRestoredPage();
                    PresentRestoredPage();
                }
                finally { restoringWindow = false; }
                return;
            }
            if(m.Msg==WM_SIZE)
            {
                int size=m.WParam.ToInt32();
                bool restore=iconic && (size==SIZE_RESTORED || size==SIZE_MAXIMIZED);
                if(size==SIZE_MINIMIZED) iconic=true;
                else if(size==SIZE_RESTORED || size==SIZE_MAXIMIZED)
                {
                    iconic=false;
                    lastOpenState=size==SIZE_MAXIMIZED ? FormWindowState.Maximized : FormWindowState.Normal;
                }
                bool layoutFrame = size==SIZE_RESTORED || size==SIZE_MAXIMIZED;
                if(layoutFrame && !restoringWindow && initialFramePrepared && Visible && !Disposing && !resourcesDisposed)
                {
                    // Let Windows restore the saved bounds/maximized state first.
                    restoringWindow=true;
                    try
                    {
                        base.WndProc(ref m);
                        ArrangeRestoredPage();
                        if (restore) PresentRestoredPage();
                        else Invalidate(true);
                    }
                    finally { restoringWindow=false; }
                    return;
                }
            }
            if (m.Msg == WM_DPICHANGED && !restoringWindow && !iconic && IsHandleCreated && !IsDisposed && !Disposing && !resourcesDisposed)
            {
                restoringWindow = true;
                try { base.WndProc(ref m); ArrangeRestoredPage(); PresentRestoredPage(); }
                finally { restoringWindow = false; }
                return;
            }
            base.WndProc(ref m);
        }

        internal void ShowFromTray()
        {
            if (IsDisposed || Disposing || restoringWindow) return;
#if CHEZHI_LICENSED
            if (exitRequested) return;
#endif
            if(Visible)
            {
                const int SW_RESTORE=9;
                if(WindowState==FormWindowState.Minimized) ShowWindow(Handle,SW_RESTORE);
                else Activate();
                return;
            }
            restoringWindow=true;
            try
            {
                if(WindowState==FormWindowState.Minimized) WindowState=lastOpenState;
                iconic=false;
                ArrangeRestoredPage();
                Size prepared=ClientSize;
                Show();
                // Windows may move a maximized window to a different monitor.
                if(ClientSize!=prepared) ArrangeRestoredPage();
                PresentRestoredPage();
            }
            finally { restoringWindow=false; }
        }

        private void HideToTray()
        {
            password.UseSystemPasswordChar = true; reveal.Text = "显示";
            Hide();
            if (!isSelfTest) try { tray.ShowBalloonTip(1500, "澈知科技", "已最小化到托盘，程序仍在运行；双击图标可重新打开。", ToolTipIcon.Info); } catch { }
        }
    }
}
