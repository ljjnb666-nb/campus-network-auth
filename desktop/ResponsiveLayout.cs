using System;

// Only pixel measurements enter these decisions. No control handles or screen
// resolution queries are required to evaluate a resize.
internal static class ResponsiveLayout
{
    internal static int Pixels(int logical, float dpi)
    {
        return (int)Math.Ceiling(logical * dpi / 96f);
    }

    internal struct Navigation
    {
        internal readonly bool Horizontal, Compact, Footer, Groups;
        internal readonly int Top, FooterHeight, Caption, Step, Between, ButtonHeight;

        internal Navigation(int width, int height, float dpi, int count)
        {
            if (count < 1) throw new ArgumentOutOfRangeException("count");
            Horizontal = width < Pixels(640, dpi) || height < Pixels(423, dpi);
            Compact = Horizontal || width < Pixels(810, dpi);
            Footer = !Compact && height >= Pixels(476, dpi);
            Groups = Footer && height >= Pixels(554, dpi);
            Top = height < Pixels(520, dpi) ? Pixels(66, dpi) : Pixels(82, dpi);
            FooterHeight = Pixels(55, dpi);
            Caption = Groups ? Pixels(26, dpi) : 0;
            int bottom = height - (Footer ? FooterHeight : Pixels(10, dpi));
            int available = Math.Max(0, bottom - Top - 3 * Caption);
            Step = Math.Min(Pixels(66, dpi), available / count);
            Between = (available - Step * count) / 2;
            ButtonHeight = Math.Max(0, Math.Min(Pixels(51, dpi), Step - Pixels(4, dpi)));
        }
    }

    internal static bool UseColumns(int count, bool pair, int width, int height, float dpi)
    {
        return count == 2 && (pair ? width >= Pixels(490, dpi) :
            width >= Pixels(835, dpi) && height < Pixels(660, dpi));
    }

    internal struct PageRow
    {
        internal readonly bool Stacked;
        internal readonly int TextWidth, ActionWidth;

        internal PageRow(int cellWidth, int requested, int gap, float dpi)
        {
            ActionWidth = Math.Max(0, Math.Min(requested, cellWidth));
            Stacked = ActionWidth != 0 && cellWidth - ActionWidth < Pixels(145, dpi);
            TextWidth = Math.Max(1, cellWidth - (Stacked || ActionWidth == 0 ? 0 : ActionWidth + gap));
        }
    }

    internal static bool ButtonFits(int available, float weight, int actual, int longest,
        int padding, int margin)
    {
        return available * weight / 100F >= Math.Max(actual, longest) + padding * 2 + margin;
    }
}
