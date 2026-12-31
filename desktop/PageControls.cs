using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// A group owns its controls. Text reflows before the action moves below
// it, keeping long authorization dates and diagnostic results readable.
internal sealed class PageGroup : Panel
{
    private sealed class Entry
    {
        internal Label Title, Description;
        internal Control Action;
        internal int Top;
    }
    private readonly FlowLayoutPanel owner;
    private readonly List<Entry> rows=new List<Entry>();
    private readonly Label heading;
    private bool arranging;
    private readonly bool hero;
    private readonly bool pair;

    internal PageGroup(FlowLayoutPanel body,string title,bool featured=false,bool pairColumns=false)
    {
        DoubleBuffered=true;
        ResizeRedraw=true;
        owner=body;
        hero=featured; pair=pairColumns;
        Margin=new Padding(2,1,2,10);
        RefreshSurface();
        heading=PageControls.HomeLabel(title,featured ? 16 : 11,true);
        Controls.Add(heading);
        body.Controls.Add(this);
        body.ClientSizeChanged+=ResizeToBody;
        ResizeToBody(body,EventArgs.Empty);
    }

    internal void RefreshSurface() { BackColor=hero ? DesktopTheme.AccentSurface : DesktopTheme.CardBgColor; }

    protected override void Dispose(bool disposing)
    {
        if (disposing && owner != null) owner.ClientSizeChanged -= ResizeToBody;
        base.Dispose(disposing);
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
            Title=PageControls.HomeLabel(title,10,true),Description=PageControls.HomeLabel(description,9,false),
            Action=action
        };
        rows.Add(entry);
        Controls.AddRange(new Control[]{entry.Title,entry.Description});
        if(action!=null)
        {
            action.AutoSize=false;
            Controls.Add(action);
            action.TextChanged+=delegate { Arrange(); };
            action.FontChanged+=delegate { Arrange(); };
        }
        entry.Description.TextChanged+=delegate { Arrange(); };
        entry.Description.FontChanged+=delegate { Arrange(); };
        entry.Title.FontChanged+=delegate { Arrange(); };
        Arrange();
        return entry.Description;
    }

    private void Arrange()
    {
        if(arranging || Width<120 || Parent==null || IsDisposed || Disposing) return;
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
                    int h=ControlDrawing.MeasureWrapped(g,heading.Text,heading.Font,width)+px(7);
                    heading.SetBounds(pad,y,width,h);
                    y+=h;
                }
                else heading.Visible=false;
                bool columns=ResponsiveLayout.UseColumns(rows.Count,pair,width,Parent.ClientSize.Height,g.DpiY);
                int cell=columns ? (width-gap)/2 : width;
                int rowBottom=y;
                foreach(var row in rows)
                {
                    row.Top=y;
                    int left=pad+(columns && row!=rows[0] ? cell+gap : 0);
                    int right=left+cell;
                    var button=row.Action;
                    var combo=button as AdaptiveDeviceCombo;
                    int labelWidth=button==null ? 0 : ControlDrawing.MeasureLine(g,button.Text,button.Font).Width;
                    if (combo!=null)
                    {
                        combo.ApplyItemMetrics(g);
                        foreach (object item in combo.Items)
                            labelWidth=Math.Max(labelWidth,ControlDrawing.MeasureLine(g,combo.GetItemText(item),combo.Font).Width);
                    }
                    int actionWidth=button==null ? 0 : button is CheckBox ? px(52) :
                        Math.Max(px(88),labelWidth+px(combo!=null ? 44 : 28));
                    var geometry = new ResponsiveLayout.PageRow(cell,actionWidth,gap,g.DpiY);
                    bool stack=geometry.Stacked;
                    actionWidth=geometry.ActionWidth;
                    int textWidth=geometry.TextWidth;
                    int measuredWidth=Math.Max(1,textWidth-px(10));
                    int th=Math.Max(row.Title.GetPreferredSize(new Size(measuredWidth,0)).Height,
                        ControlDrawing.MeasureWrapped(g,row.Title.Text,row.Title.Font,measuredWidth))+px(3);
                    int dh=row.Description.Text.Length==0 ? 0 :
                        Math.Max(row.Description.GetPreferredSize(new Size(measuredWidth,0)).Height,
                            ControlDrawing.MeasureWrapped(g,row.Description.Text,row.Description.Font,measuredWidth))+px(4);
                    int ah=button==null ? 0 : Math.Max(px(35),button.Font.Height+px(12));
                    if (combo!=null) ah=Math.Max(ah,combo.PreferredHeight);
                    if (button is ModernButton && actionWidth< labelWidth+px(28))
                        ah=Math.Max(ah,ControlDrawing.MeasureWrapped(g,button.Text,button.Font,Math.Max(1,actionWidth-px(16)))+px(14));
                    int breathing=Math.Min(px(16),Math.Max(0,(Parent.ClientSize.Height-px(525))/10));
                    int h=Math.Max(th+dh,stack ? 0 : ah)+px(14)+breathing;
                    int top=y+(h-th-dh)/2;
                    row.Title.SetBounds(left,top,textWidth,th);
                    row.Description.SetBounds(left,top+th,textWidth,dh);
                    if(button!=null)
                        button.SetBounds(stack ? left : right-actionWidth,stack ? y+h : y+(h-ah)/2,
                            actionWidth,ah);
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
        g.Clear(DesktopTheme.FormBgColor);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using(var path=ControlDrawing.CreateRoundedPath(new Rectangle(0,0,Width-1,Height-1),18))
        using(var fill=new SolidBrush(BackColor))
        using(var line=new Pen(DesktopTheme.Dark ? DesktopTheme.Divider : hero ? Color.FromArgb(213,228,250) : Color.FromArgb(227,232,243)))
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

internal static class PageControls
{
    internal static Label HomeLabel(string text, float size, bool bold)
    {
        return new Label { Text=text, AutoSize=false, UseMnemonic=false, TextAlign=ContentAlignment.MiddleLeft,
            ForeColor=bold ? DesktopTheme.Ink : DesktopTheme.Secondary,
            Font=new Font("Microsoft YaHei UI",size,bold ? FontStyle.Bold : FontStyle.Regular) };
    }

    internal static ModernButton PageButton(string caption,Action click,bool primary=false)
    {
        var button=new ModernButton { Text=caption, CornerRadius=10,
            Kind=primary ? ButtonKind.Primary : ButtonKind.Normal };
        button.Click+=delegate { click(); };
        return button;
    }

    internal static Button PanelButton(string caption, bool primary=false)
    {
        return new ModernButton { CornerRadius=10, Kind=primary ? ButtonKind.Primary : ButtonKind.Normal, Text=caption, AutoSize=true, Padding=new Padding(10,5,10,5), Margin=new Padding(0,6,10,6), UseVisualStyleBackColor=true };
    }
    internal static Form DetailPanel(string title, out FlowLayoutPanel body)
    {
        var window = new Form { Text=title, AutoScaleDimensions=new SizeF(96,96), AutoScaleMode=AutoScaleMode.Dpi, Font=new Font("Microsoft YaHei UI",10F),
            StartPosition=FormStartPosition.CenterParent, ClientSize=new Size(535,480),
            MinimumSize=new Size(360,300), BackColor=DesktopTheme.FormBgColor, MinimizeBox=false, ShowInTaskbar=false };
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
    internal static CheckBox Option(PageGroup group,string title,string hint,bool value)
    {
        var check=new PreferenceSwitch { AccessibleName=title, Checked=value };
        group.Add(title,hint,check);
        return check;
    }
}
