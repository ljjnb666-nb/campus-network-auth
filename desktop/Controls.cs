using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal sealed class ModernButton : Button
{
    private bool isHovered;
    private bool isPressed;
    private int cornerRadius = 6;
    private ButtonKind kind = ButtonKind.Normal;

    public ModernButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular);
    }

    public ButtonKind Kind
    {
        get { return kind; }
        set { if (kind != value) { kind = value; Invalidate(); } }
    }

    public int CornerRadius
    {
        get { return cornerRadius; }
        set { cornerRadius = value; Invalidate(); }
    }

    protected override void OnMouseEnter(EventArgs e) { isHovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { isHovered = false; isPressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { isPressed = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { isPressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : DesktopTheme.CardBgColor;
        e.Graphics.Clear(parentColor);

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        var colors = DesktopTheme.Button(kind, Enabled, isPressed, isHovered, Focused && ShowFocusCues, parentColor);
        using (var path = ControlDrawing.CreateRoundedPath(rect, cornerRadius))
        {
            using (var brush = new SolidBrush(colors.Background)) e.Graphics.FillPath(brush, path);
            if (colors.DrawBorder)
            {
                using (var pen = new Pen(colors.Border, 1f)) e.Graphics.DrawPath(pen, path);
            }
        }

        bool wrap=Height>=2*Font.Height && ControlDrawing.MeasureLine(e.Graphics,Text,Font).Width>rect.Width-8;
        if (wrap) rect.Inflate(-4,0);
        TextRenderer.DrawText(e.Graphics, Text, Font, rect, colors.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            (wrap ? TextFormatFlags.WordBreak : TextFormatFlags.SingleLine));
    }
}

internal sealed class ModernCard : Panel
{
    public ModernCard()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = DesktopTheme.CardBgColor;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : DesktopTheme.FormBgColor;
        e.Graphics.Clear(parentColor);

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = ControlDrawing.CreateRoundedPath(rect, 18))
        {
            using (var brush = new SolidBrush(BackColor)) e.Graphics.FillPath(brush, path);
            using (var pen = new Pen(DesktopTheme.Divider, 1f)) e.Graphics.DrawPath(pen, path);
        }
    }
}

internal sealed class AdaptiveDeviceCombo : ComboBox
{
    private const int CB_GETITEMHEIGHT = 0x0154;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    internal AdaptiveDeviceCombo()
    {
        FormattingEnabled = true;
        DropDownStyle = ComboBoxStyle.DropDownList;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        BackColor = DesktopTheme.CardBgColor;
        SelectedIndexChanged += delegate { Invalidate(); };
        DropDown += delegate { Invalidate(); };
        DropDownClosed += delegate { Invalidate(); };
        DrawMode = DrawMode.OwnerDrawFixed;
        AccessibleName = "设备类型";
        MaxDropDownItems = 5;
    }

    internal void ApplyItemMetrics(Graphics graphics)
    {
        int textHeight = ControlDrawing.MeasureLine(graphics, "Windows", Font).Height;
        foreach (object item in Items)
            textHeight = Math.Max(textHeight, ControlDrawing.MeasureLine(graphics, GetItemText(item), Font).Height);
        int padding = Math.Max(4, (int)Math.Ceiling(6 * graphics.DpiY / 96F));
        int needed = textHeight + padding;
        if (ItemHeight != needed) ItemHeight = needed;
        int dropHeight = needed * Math.Max(1, Math.Min(Items.Count, MaxDropDownItems)) + 4;
        if (DropDownHeight != dropHeight) DropDownHeight = dropHeight;
    }

    internal int ReadNativeItemHeight(int index)
    {
        if (!IsHandleCreated) return -1;
        return SendMessage(Handle, CB_GETITEMHEIGHT, new IntPtr(index), IntPtr.Zero).ToInt32();
    }

    // Paint the closed face without the native inner frame. Keep the
    // ComboBox window for selection, keyboard navigation and accessibility.
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        float scale = g.DpiX / 96f;
        var area = new Rectangle(0,0,Math.Max(1,Width-(int)(25*scale)),Height);
        TextRenderer.DrawText(g,Text,Font,area,Enabled ? ForeColor : SystemColors.GrayText,
            TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float x=Width-9*scale, y=Height/2f, dy=(DroppedDown ? -2 : 2)*scale;
        using (var pen = new Pen(Focused ? DesktopTheme.StatusInk(DesktopTheme.ToneBusy) : DesktopTheme.Secondary,1.6f*scale))
        {
            pen.StartCap=pen.EndCap=LineCap.Round;
            pen.LineJoin=LineJoin.Round;
            g.DrawLines(pen,new[]{new PointF(x-4*scale,y-dy),new PointF(x,y+dy),new PointF(x+4*scale,y-dy)});
        }
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count) return;
        bool selected=(e.State & DrawItemState.Selected)!=0;
        using(var fill=new SolidBrush(selected ? DesktopTheme.AccentSurface : DesktopTheme.CardBgColor))
            e.Graphics.FillRectangle(fill,e.Bounds);
        Rectangle area=e.Bounds;
        area.Inflate(-(int)Math.Ceiling(8*e.Graphics.DpiX/96),0);
        TextRenderer.DrawText(e.Graphics,GetItemText(Items[e.Index]),Font,area,
            selected ? DesktopTheme.StatusInk(DesktopTheme.ToneBusy) : ForeColor,TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine);
        base.OnDrawItem(e);
    }
}

internal sealed class InputContainer : Panel
{
    private bool isFocused;
    private bool isHovered;

    public InputContainer(Control child)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = DesktopTheme.CardBgColor;
        Controls.Add(child);
        if (child is TextBox || child is ComboBox) { child.Dock = DockStyle.None; child.Anchor = AnchorStyles.Left | AnchorStyles.Right; }
        AttachEvents(child);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (Controls.Count != 1) return;
        Control child = Controls[0];
        int height = child is TextBox ? ((TextBox)child).PreferredHeight :
            child is ComboBox ? ((ComboBox)child).PreferredHeight : 0;
        if (height <= 0) return;
        Rectangle area = DisplayRectangle;
        Rectangle bounds = new Rectangle(area.X, area.Y + Math.Max(0, (area.Height - height) / 2),
            Math.Max(1, area.Width), height);
        if (child.Bounds != bounds) child.Bounds = bounds;
        // Native single-line inputs can impose their own actual height.
        // Center the result after Windows applies that constraint.
        int top = area.Y + Math.Max(0, (area.Height - child.Height) / 2);
        if (child.Top != top) child.Top = top;
    }

    private void AttachEvents(Control c)
    {
        c.MouseEnter += delegate { isHovered = true; Invalidate(); };
        c.MouseLeave += delegate { isHovered = false; Invalidate(); };
        c.Enter += delegate { isFocused = true; Invalidate(); };
        c.Leave += delegate { isFocused = false; Invalidate(); };
        foreach (Control sub in c.Controls) AttachEvents(sub);
    }

    protected override void OnMouseEnter(EventArgs e) { isHovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { isHovered = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : DesktopTheme.CardBgColor;
        e.Graphics.Clear(parentColor);

        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using (var path = ControlDrawing.CreateRoundedPath(rect, (int)Math.Round(10 * e.Graphics.DpiX / 96f)))
        {
            using (var brush = new SolidBrush(DesktopTheme.CardBgColor)) e.Graphics.FillPath(brush, path);

            Color border;
            float penWidth = 1f;
            if (isFocused) { border = DesktopTheme.StatusInk(DesktopTheme.ToneBusy); penWidth = 1.5f; }
            else if (isHovered) { border = Color.FromArgb(148, 163, 184); }
            else { border = DesktopTheme.Divider; }

            using (var pen = new Pen(border, penWidth)) e.Graphics.DrawPath(pen, path);
        }
    }
}

internal sealed class StatusCard : Panel
{
    private Color currentTone = DesktopTheme.ToneInfo;

    public StatusCard()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = DesktopTheme.FormBgColor;
    }

    public Color GetBgColor() { return DesktopTheme.StatusBackground(currentTone); }
    public Color GetBorderColor() { return DesktopTheme.StatusBorder(currentTone); }

    public void RefreshTone() { SetTone(currentTone); }

    public void SetTone(Color tone)
    {
        currentTone = tone;
        Color bg = GetBgColor();
        ApplySurface(this, bg);
        Invalidate();
    }

    private static void ApplySurface(Control parent, Color background)
    {
        foreach (Control child in parent.Controls)
        {
            if (child.BackColor != background) child.BackColor = background;
            if (child.HasChildren) ApplySurface(child, background);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : DesktopTheme.FormBgColor;
        e.Graphics.Clear(parentColor);
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);

        using (var path = ControlDrawing.CreateRoundedPath(rect, 8))
        {
            using (var brush = new SolidBrush(GetBgColor())) e.Graphics.FillPath(brush, path);
            using (var pen = new Pen(GetBorderColor(), 1f)) e.Graphics.DrawPath(pen, path);
        }
    }
}

internal sealed class StatusPill : Control
{
    private Color tone = DesktopTheme.ToneInfo;
    private string text = "未连接";

    public StatusPill()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Size = new Size(96, 28);
        BackColor = DesktopTheme.FormBgColor;
    }

    public void UpdateStatus(string pillText, Color pillColor)
    {
        if (text == pillText && tone == pillColor && AccessibleName == pillText) return;
        text = pillText;
        AccessibleName=pillText;
        tone = pillColor;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : DesktopTheme.FormBgColor;
        e.Graphics.Clear(parentColor);
        Color color = DesktopTheme.StatusInk(tone);
        Rectangle capsule=BadgeBounds(e.Graphics,text);
        if(capsule.Width<2 || capsule.Height<2) return;
        using(var path=ControlDrawing.CreateRoundedPath(capsule,capsule.Height/2))
        using(var fill=new SolidBrush(Color.FromArgb(24,color)))
        using(var border=new Pen(Color.FromArgb(90,color)))
        {
            e.Graphics.FillPath(fill,path);
            e.Graphics.DrawPath(border,path);
        }
        int dot=(int)Math.Ceiling(6*e.Graphics.DpiX/96f);
        int gap=(int)Math.Ceiling(6*e.Graphics.DpiX/96f);
        int inset=(int)Math.Ceiling(10*e.Graphics.DpiX/96f);
        using(var brush=new SolidBrush(color))
            e.Graphics.FillEllipse(brush,capsule.Left+inset,capsule.Top+(capsule.Height-dot)/2,dot,dot);
        var label=Rectangle.FromLTRB(capsule.Left+inset+dot+gap,capsule.Top,capsule.Right-inset,capsule.Bottom);
        TextRenderer.DrawText(e.Graphics,text,Font,label,color,TextFormatFlags.HorizontalCenter |
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    internal Rectangle BadgeBounds(Graphics g,string caption)
    {
        Size measured=TextRenderer.MeasureText(g,caption,Font,new Size(32767,32767),
            TextFormatFlags.SingleLine|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix);
        int width=Math.Min(Width-2,measured.Width+2*(int)Math.Ceiling(10*g.DpiX/96f)+2*(int)Math.Ceiling(6*g.DpiX/96f));
        int height=Math.Min(Height-2,measured.Height+(int)Math.Ceiling(9*g.DpiY/96f));
        return new Rectangle(Width-width-1,(Height-height)/2,width,height);
    }
}

internal sealed class HeaderPanel : Panel
{
    public HeaderPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 52;
        Dock = DockStyle.Fill;
        BackColor = DesktopTheme.FormBgColor;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : DesktopTheme.FormBgColor;
        e.Graphics.Clear(parentColor);

        int badgeSize = Math.Min(Math.Min(Width, Height) - 2, (int)Math.Round(44 * e.Graphics.DpiY / 96F));
        if (badgeSize < 12) return;
        float scale = badgeSize / 42F;
        int badgeY = (Height - badgeSize) / 2;
        var badgeRect = new Rectangle(0, badgeY, badgeSize, badgeSize);
        using (var path = ControlDrawing.CreateRoundedPath(badgeRect, Math.Max(1, (int)(10 * scale))))
        using (var brush = new LinearGradientBrush(badgeRect, Color.FromArgb(84,174,255), Color.FromArgb(41,105,255), 45f))
            e.Graphics.FillPath(brush, path);
        using (var pen = new Pen(Color.White, 2.2f * scale))
        {
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
            float cx = badgeRect.X + badgeSize / 2F;
            float cy = badgeRect.Y + badgeSize / 2F + 7 * scale;
            using (var dotBrush = new SolidBrush(Color.White)) e.Graphics.FillEllipse(dotBrush, cx - 2 * scale, cy - 2 * scale, 4 * scale, 4 * scale);
            e.Graphics.DrawArc(pen, cx - 7 * scale, cy - 7 * scale, 14 * scale, 14 * scale, 215, 110);
            e.Graphics.DrawArc(pen, cx - 13 * scale, cy - 13 * scale, 26 * scale, 26 * scale, 215, 110);
        }

    }
}

// 状态指示点: 底色圆点 + 进行中的呼吸脉冲外环
internal sealed class StatusDot : Control
{
    private Color tone = DesktopTheme.ToneInfo;
    private float pulse;

    public StatusDot()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Size = new Size(18, 18);
    }

    public void Set(Color value) { if (tone != value) { tone = value; Invalidate(); } }
    public void SetPulse(float value) { if (pulse != value) { pulse = value; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : DesktopTheme.FormBgColor;
        e.Graphics.Clear(parentColor);
        Color color = DesktopTheme.StatusInk(tone);
        int cx = Width / 2;
        int cy = Height / 2;
        if (pulse > 0f)
        {
            float radius = 4f + (7f * pulse);
            using (var ring = new Pen(Color.FromArgb((int)(140 * (1f - pulse)), color), 1.8f))
                e.Graphics.DrawEllipse(ring, cx - radius, cy - radius, radius * 2, radius * 2);
        }
        using (var brush = new SolidBrush(color))
            e.Graphics.FillEllipse(brush, cx - 4, cy - 4, 8, 8);
    }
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
            int lines=ControlDrawing.MeasureWrapped(g,Text,Font,width);
            TextRenderer.DrawText(g,Text,Font,new Rectangle(0,Math.Max(0,(Height-lines)/2),width,lines),
                Enabled ? ForeColor : SystemColors.GrayText,TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix);
        }
        using(var track=ControlDrawing.CreateRoundedPath(new Rectangle(x,y,w,h),h/2))
        using(var fill=new SolidBrush(Checked ? Color.FromArgb(27,167,88) : DesktopTheme.Dark ? DesktopTheme.Divider : Color.FromArgb(205,212,226)))
            g.FillPath(fill,track);
        g.FillEllipse(Brushes.White,Checked ? x+w-h+2 : x+2,y+2,h-4,h-4);

        if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,ClientRectangle);
    }
}
