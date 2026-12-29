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
                set { kind = value; Invalidate(); }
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
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : CardBgColor;
                e.Graphics.Clear(parentColor);

                var rect = new Rectangle(0, 0, Width - 1, Height - 1);
                Color back, border, text;
                bool drawBorder = true;

                if (!Enabled)
                {
                    back = Color.FromArgb(243, 244, 246);
                    border = Color.FromArgb(229, 231, 235);
                    text = Color.FromArgb(156, 163, 175);
                }
                else
                {
                    switch (kind)
                    {
                        case ButtonKind.Inline:
                            back = isPressed ? Color.FromArgb(220,233,255) :
                                isHovered || (Focused && ShowFocusCues) ? Color.FromArgb(235,242,255) : parentColor;
                            border = back;
                            drawBorder = false;
                            text = ToneBusy;
                            break;
                        case ButtonKind.Primary:
                            back = isPressed ? Color.FromArgb(23, 78, 174) : (isHovered ? Color.FromArgb(43, 114, 238) : Color.FromArgb(55, 128, 251));
                            border = back;
                            drawBorder = false;
                            text = Color.White;
                            break;
                        case ButtonKind.Danger:
                            back = isPressed ? Color.FromArgb(254, 202, 202) : (isHovered ? Color.FromArgb(254, 226, 226) : Color.FromArgb(255, 245, 245));
                            border = isHovered ? Color.FromArgb(248, 113, 113) : Color.FromArgb(252, 165, 165);
                            text = Color.FromArgb(220, 38, 38);
                            break;
                        case ButtonKind.DangerFilled:
                            back = isPressed ? Color.FromArgb(185, 28, 28) : (isHovered ? Color.FromArgb(239, 68, 68) : Color.FromArgb(220, 38, 38));
                            border = back;
                            drawBorder = false;
                            text = Color.White;
                            break;
                        default: // Normal
                            back = isPressed ? Color.FromArgb(229, 231, 235) : (isHovered ? Color.FromArgb(243, 244, 246) : Color.White);
                            border = isHovered ? Color.FromArgb(148, 163, 184) : Color.FromArgb(209, 213, 219);
                            text = Color.FromArgb(51, 65, 85);
                            break;
                    }
                }

                using (var path = CreateRoundedPath(rect, cornerRadius))
                {
                    using (var brush = new SolidBrush(back)) e.Graphics.FillPath(brush, path);
                    if (drawBorder)
                    {
                        using (var pen = new Pen(border, 1f)) e.Graphics.DrawPath(pen, path);
                    }
                }

                TextRenderer.DrawText(e.Graphics, Text, Font, rect, text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
        }

        internal sealed class ModernCard : Panel
        {
            public ModernCard()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = CardBgColor;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);

                var rect = new Rectangle(0, 0, Width - 1, Height - 1);
                using (var path = CreateRoundedPath(rect, 18))
                {
                    using (var brush = new SolidBrush(BackColor)) e.Graphics.FillPath(brush, path);
                    using (var pen = new Pen(Color.FromArgb(226, 232, 240), 1f)) e.Graphics.DrawPath(pen, path);
                }
            }
        }

        private sealed class AdaptiveDeviceCombo : ComboBox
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
                BackColor = CardBgColor;
                SelectedIndexChanged += delegate { Invalidate(); };
                DropDown += delegate { Invalidate(); };
                DropDownClosed += delegate { Invalidate(); };
                DrawMode = DrawMode.OwnerDrawFixed;
                AccessibleName = "设备类型";
                MaxDropDownItems = 5;
            }

            internal void ApplyItemMetrics(Graphics graphics)
            {
                int textHeight = MeasureLine(graphics, "Windows", Font).Height;
                foreach (object item in Items)
                    textHeight = Math.Max(textHeight, MeasureLine(graphics, GetItemText(item), Font).Height);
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
                using (var pen = new Pen(Focused ? ToneBusy : Color.FromArgb(90,106,134),1.6f*scale))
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
                using(var fill=new SolidBrush(selected ? Color.FromArgb(230,239,255) : CardBgColor))
                    e.Graphics.FillRectangle(fill,e.Bounds);
                Rectangle area=e.Bounds;
                area.Inflate(-(int)Math.Ceiling(8*e.Graphics.DpiX/96),0);
                TextRenderer.DrawText(e.Graphics,GetItemText(Items[e.Index]),Font,area,
                    selected ? ToneBusy : ForeColor,TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine);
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
                BackColor = CardBgColor;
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
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : CardBgColor;
                e.Graphics.Clear(parentColor);

                var rect = new Rectangle(0, 0, Width - 1, Height - 1);
                using (var path = CreateRoundedPath(rect, (int)Math.Round(10 * e.Graphics.DpiX / 96f)))
                {
                    using (var brush = new SolidBrush(CardBgColor)) e.Graphics.FillPath(brush, path);

                    Color border;
                    float penWidth = 1f;
                    if (isFocused) { border = Color.FromArgb(30, 96, 213); penWidth = 1.5f; }
                    else if (isHovered) { border = Color.FromArgb(148, 163, 184); }
                    else { border = Color.FromArgb(216, 225, 242); }

                    using (var pen = new Pen(border, penWidth)) e.Graphics.DrawPath(pen, path);
                }
            }
        }

        private sealed class StatusCard : Panel
        {
            private Color currentTone = ToneInfo;

            public StatusCard()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                BackColor = FormBgColor;
            }

            public Color GetBgColor()
            {
                if (currentTone == ToneOk) return Color.FromArgb(240, 253, 244);
                if (currentTone == ToneBusy) return Color.FromArgb(239, 246, 255);
                if (currentTone == ToneWarn) return Color.FromArgb(255, 251, 235);
                if (currentTone == ToneFail) return Color.FromArgb(254, 242, 242);
                return Color.FromArgb(248, 250, 252);
            }

            public Color GetBorderColor()
            {
                if (currentTone == ToneOk) return Color.FromArgb(187, 247, 208);
                if (currentTone == ToneBusy) return Color.FromArgb(191, 219, 254);
                if (currentTone == ToneWarn) return Color.FromArgb(253, 230, 138);
                if (currentTone == ToneFail) return Color.FromArgb(254, 202, 202);
                return Color.FromArgb(226, 232, 240);
            }

            public void SetTone(Color tone)
            {
                currentTone = tone;
                Color bg = GetBgColor();
                foreach (Control c in Controls)
                {
                    c.BackColor = bg;
                    foreach (Control sub in c.Controls) sub.BackColor = bg;
                }
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);
                var rect = new Rectangle(0, 0, Width - 1, Height - 1);

                using (var path = CreateRoundedPath(rect, 8))
                {
                    using (var brush = new SolidBrush(GetBgColor())) e.Graphics.FillPath(brush, path);
                    using (var pen = new Pen(GetBorderColor(), 1f)) e.Graphics.DrawPath(pen, path);
                }
            }
        }

        private sealed class StatusPill : Control
        {
            private Color color = ToneInfo;
            private string text = "未连接";

            public StatusPill()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Size = new Size(96, 28);
                BackColor = FormBgColor;
            }

            public void UpdateStatus(string pillText, Color pillColor)
            {
                text = pillText;
                AccessibleName=pillText;
                color = pillColor;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);
                Rectangle capsule=BadgeBounds(e.Graphics,text);
                if(capsule.Width<2 || capsule.Height<2) return;
                using(var path=CreateRoundedPath(capsule,capsule.Height/2))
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

        private sealed class HeaderPanel : Panel
        {
            public HeaderPanel()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Height = 52;
                Dock = DockStyle.Fill;
                BackColor = FormBgColor;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);

                int badgeSize = Math.Min(Math.Min(Width, Height) - 2, (int)Math.Round(44 * e.Graphics.DpiY / 96F));
                if (badgeSize < 12) return;
                float scale = badgeSize / 42F;
                int badgeY = (Height - badgeSize) / 2;
                var badgeRect = new Rectangle(0, badgeY, badgeSize, badgeSize);
                using (var path = CreateRoundedPath(badgeRect, Math.Max(1, (int)(10 * scale))))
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

        private static void ApplyButtonLook(Button button, ButtonKind kind)
        {
            var modern = button as ModernButton;
            if (modern != null) { modern.Kind = kind; return; }
            bool enabled = button.Enabled;
            button.FlatStyle = FlatStyle.Flat;
            button.Cursor = enabled ? Cursors.Hand : Cursors.Default;
            button.FlatAppearance.BorderSize = kind == ButtonKind.Primary || kind == ButtonKind.DangerFilled ? 0 : 1;
            if (!enabled)
            {
                button.BackColor = Color.FromArgb(243, 245, 248);
                button.ForeColor = Color.FromArgb(168, 175, 184);
                button.FlatAppearance.BorderColor = Color.FromArgb(226, 232, 240);
                return;
            }
            switch (kind)
            {
                case ButtonKind.Primary:
                    button.BackColor = Color.FromArgb(30, 96, 213);
                    button.ForeColor = Color.White;
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(43, 114, 238);
                    button.FlatAppearance.MouseDownBackColor = Color.FromArgb(23, 78, 174);
                    break;
                case ButtonKind.Danger:
                    button.BackColor = Color.FromArgb(255, 245, 245);
                    button.ForeColor = Color.FromArgb(220, 38, 38);
                    button.FlatAppearance.BorderColor = Color.FromArgb(252, 165, 165);
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(254, 226, 226);
                    button.FlatAppearance.MouseDownBackColor = Color.FromArgb(254, 202, 202);
                    break;
                case ButtonKind.DangerFilled:
                    button.BackColor = Color.FromArgb(220, 38, 38);
                    button.ForeColor = Color.White;
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(239, 68, 68);
                    button.FlatAppearance.MouseDownBackColor = Color.FromArgb(185, 28, 28);
                    break;
                default:
                    button.BackColor = Color.White;
                    button.ForeColor = Color.FromArgb(51, 65, 85);
                    button.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(243, 244, 246);
                    button.FlatAppearance.MouseDownBackColor = Color.FromArgb(229, 231, 235);
                    break;
            }
        }

        private static void ConfigureButton(Button button, string text, ButtonKind kind)
        {
            button.Text = text; button.Height = 36;
            button.Tag = kind;
            var modern = button as ModernButton;
            if (modern != null) modern.Kind = kind;
            else ApplyButtonLook(button, kind);
            button.EnabledChanged += delegate {
                if (modern != null) modern.Kind = (ButtonKind)button.Tag;
                else ApplyButtonLook(button, (ButtonKind)button.Tag);
            };
        }

        // 状态指示点: 底色圆点 + 进行中的呼吸脉冲外环
        private sealed class StatusDot : Control
        {
            private Color color = ToneInfo;
            private float pulse;

            public StatusDot()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Size = new Size(18, 18);
            }

            public void Set(Color value) { color = value; Invalidate(); }
            public void SetPulse(float value) { pulse = value; Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color parentColor = Parent != null && Parent.BackColor != Color.Transparent ? Parent.BackColor : FormBgColor;
                e.Graphics.Clear(parentColor);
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
    }
}
