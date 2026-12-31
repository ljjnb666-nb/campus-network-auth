using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal sealed class ThroughputGraph : Control
{
    private const int Capacity = 60;
    private readonly Queue<PointF> samples = new Queue<PointF>(Capacity);
    private readonly GraphicsPath stroke = new GraphicsPath();
    private readonly Pen grid = new Pen(Color.FromArgb(226,232,240));
    private readonly Pen download = new Pen(DesktopTheme.ToneBusy, 2);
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
    internal void RefreshPalette()
    {
        BackColor = DesktopTheme.CardBgColor;
        grid.Color = DesktopTheme.Divider;
        download.Color = DesktopTheme.StatusInk(DesktopTheme.ToneBusy);
        upload.Color = DesktopTheme.Upload;
        Invalidate();
    }
    internal void ResetGraph() { samples.Clear(); Invalidate(); }
    internal void Push(double down, double up)
    {
        if (samples.Count == Capacity) samples.Dequeue();
        samples.Enqueue(new PointF((float)down, (float)up)); Invalidate();
    }
    internal void Gap(int seconds)
    {
        for(int i=0;i<Math.Min(seconds,Capacity);i++)
        {
            if(samples.Count==Capacity) samples.Dequeue();
            samples.Enqueue(new PointF(-1,-1));
        }
        Invalidate();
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
                using(var background=new SolidBrush(BackColor))
                    e.Graphics.FillRectangle(background,Width/2-85,Height/2-17,170,34);
                TextRenderer.DrawText(e.Graphics,"等待网速采样…",Font,ClientRectangle,DesktopTheme.Secondary,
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
            int slot=Capacity-samples.Count;
            PointF previous=PointF.Empty;
            float first=-1;
            foreach(var sample in samples)
            {
                float x=slot++*(Width-1)/(float)(Capacity-1);
                if(sample.X<0)
                {
                    DrawSegment(e.Graphics,line,first,previous);
                    first=-1;
                    continue;
                }
                var point=new PointF(x,Height-2-(Height-4)*(line==0 ? sample.X : sample.Y)/peak);
                if(first<0) first=x;
                else stroke.AddLine(previous,point);
                previous=point;
            }
            DrawSegment(e.Graphics,line,first,previous);
        }
    }

    private void DrawSegment(Graphics graphics,int line,float first,PointF previous)
    {
        if(stroke.PointCount==0) return;
        graphics.DrawPath(line==0 ? download : upload,stroke);
        stroke.AddLine(previous.X,previous.Y,previous.X,Height);
        stroke.AddLine(previous.X,Height,first,Height);
        stroke.CloseFigure();
        graphics.FillPath(line==0 ? downArea : upArea,stroke);
        stroke.Reset();
    }
}
