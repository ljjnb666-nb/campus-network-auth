using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal sealed class WorkspaceSurface : Panel
{
    internal WorkspaceSurface() { DoubleBuffered = true; ResizeRedraw = true; }
}
// Buffer nested child windows only on the detail pages. The main form's
// DoubleBuffered flag does not cover their native paint operations.
internal sealed class DetailHost : Panel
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
internal sealed class SpeedReading : Control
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
            DesktopTheme.Ink,flags);
    }
}
internal sealed class NavigationButton : Button
{
    internal bool Selected { get; set; }
    internal string Glyph { get; set; }
    internal bool Compact { get; set; }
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
            using(var path=ControlDrawing.CreateRoundedPath(new Rectangle(0,0,Width-1,Height-1),Height/4))
            using(var brush=new SolidBrush(Selected ? Color.FromArgb(60,133,255) : DesktopTheme.Dark ? Color.FromArgb(57,73,104) : Color.FromArgb(241,246,255)))
                g.FillPath(brush,path);
        var color=Selected ? Color.White : DesktopTheme.Dark ? DesktopTheme.Ink : Color.FromArgb(43,57,87);
        const TextFormatFlags style=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.NoPrefix;
        TextRenderer.DrawText(g,Glyph,symbol,new Rectangle(0,0,Compact ? Width : pad*3,Height),color,style|TextFormatFlags.HorizontalCenter);
        if(!Compact) TextRenderer.DrawText(g,Text,Font,new Rectangle(pad*3,0,Width-pad*3,Height),color,style);
        if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-4,-4));
    }
}
