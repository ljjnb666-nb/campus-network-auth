using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal static class ControlDrawing
{
    internal static GraphicsPath CreateRoundedPath(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        if (rect.Width <= 0 || rect.Height <= 0) return path;
        if (radius <= 0)
        {
            path.AddRectangle(rect);
            return path;
        }
        int d = radius * 2;
        if (d > rect.Width) d = rect.Width;
        if (d > rect.Height) d = rect.Height;
        var arc = new Rectangle(rect.X, rect.Y, d, d);
        path.AddArc(arc, 180, 90);
        arc.X = rect.Right - d;
        path.AddArc(arc, 270, 90);
        arc.Y = rect.Bottom - d;
        path.AddArc(arc, 0, 90);
        arc.X = rect.X;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static Size MeasureLine(Graphics graphics, string value, Font font)
    {
        return TextRenderer.MeasureText(graphics, value ?? "", font, new Size(32767, 32767),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    internal static int MeasureWrapped(Graphics graphics, string value, Font font, int width)
    {
        return TextRenderer.MeasureText(graphics, value ?? "", font, new Size(Math.Max(1, width), 32767),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
    }
}
