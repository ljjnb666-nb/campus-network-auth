using System;
using System.Drawing;

// Pure layout and palette checks. No windows, adapters or real display required.
internal static class DesktopLayoutSmoke
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static void CheckScale(float dpi)
    {
        Func<int, int> px = x => (int)Math.Ceiling(x * dpi / 96.0);
        Check(new ResponsiveLayout.Navigation(px(640)-1, px(600), dpi, 7).Horizontal, "narrow rail");
        Check(new ResponsiveLayout.Navigation(px(900), px(423)-1, dpi, 7).Horizontal, "short rail");
        var compact = new ResponsiveLayout.Navigation(px(640), px(423), dpi, 7);
        Check(!compact.Horizontal && compact.Compact && !compact.Footer, "compact threshold");
        var full = new ResponsiveLayout.Navigation(px(810), px(476), dpi, 7);
        Check(!full.Compact && full.Footer && !full.Groups, "footer threshold");
        Check(new ResponsiveLayout.Navigation(px(810), px(554), dpi, 7).Groups, "heading threshold");
        for (int height = px(423); height <= px(1200); height++)
        {
            var n = new ResponsiveLayout.Navigation(px(900), height, dpi, 7);
            int end = n.Top + 3*n.Caption + 7*n.Step + 2*n.Between;
            Check(n.ButtonHeight > 0 && n.Step >= n.ButtonHeight && n.Between >= 0, "rail overlap");
            Check(end <= height - (n.Footer ? n.FooterHeight : px(10)), "footer collision");
        }
        Check(!ResponsiveLayout.UseColumns(2, true, px(490)-1, px(800), dpi) &&
            ResponsiveLayout.UseColumns(2, true, px(490), px(800), dpi), "pair threshold");
        Check(ResponsiveLayout.UseColumns(2, false, px(835), px(660)-1, dpi) &&
            !ResponsiveLayout.UseColumns(2, false, px(835), px(660), dpi) &&
            !ResponsiveLayout.UseColumns(3, true, px(900), px(500), dpi), "column policy");
        var narrow = new ResponsiveLayout.PageRow(px(150), px(300), px(11), dpi);
        Check(narrow.Stacked && narrow.ActionWidth == px(150) && narrow.TextWidth == px(150), "long action");
        int cell = px(145) + px(88);
        var regular = new ResponsiveLayout.PageRow(cell, px(88), px(11), dpi);
        Check(!regular.Stacked && regular.TextWidth + regular.ActionWidth + px(11) == cell, "inline action");
        Check(new ResponsiveLayout.PageRow(cell-1, px(88), px(11), dpi).Stacked, "stack threshold");
        Check(new ResponsiveLayout.PageRow(cell, 0, px(11), dpi).TextWidth == cell, "text only");
    }

    private static double Luminance(Color c)
    {
        Func<double,double> linear = v => v <= 0.04045 ? v/12.92 : Math.Pow((v+0.055)/1.055,2.4);
        return 0.2126*linear(c.R/255.0)+0.7152*linear(c.G/255.0)+0.0722*linear(c.B/255.0);
    }

    private static void Main()
    {
        foreach (float dpi in new float[] {96, 120, 144, 168, 192, 240, 288}) CheckScale(dpi);
        Check(ResponsiveLayout.ButtonFits(256, 50, 80, 100, 10, 8) &&
            !ResponsiveLayout.ButtonFits(255, 50, 80, 100, 10, 8) &&
            !ResponsiveLayout.ButtonFits(256, 50, 101, 80, 10, 8), "button label threshold");
        var primary = DesktopTheme.Button(ButtonKind.Primary, true, false, false, false, Color.White);
        var danger = DesktopTheme.Button(ButtonKind.DangerFilled, true, false, false, false, Color.White);
        Check(primary.Background == Color.FromArgb(55,128,251) && primary.Text == Color.White &&
            danger.Background == DesktopTheme.ToneFail && !danger.DrawBorder, "primary and danger");
        foreach (ButtonKind kind in Enum.GetValues(typeof(ButtonKind)))
        {
            var disabled = DesktopTheme.Button(kind, false, true, true, true, Color.Black);
            Check(disabled.DrawBorder && disabled.Background == Color.FromArgb(243,244,246), "disabled palette");
        }
        Check(DesktopTheme.StatusBackground(DesktopTheme.ToneFail) != DesktopTheme.StatusBackground(DesktopTheme.ToneOk),
            "failure and success tones");
        foreach (bool dark in new[] { false,true })
        {
            DesktopTheme.Dark = dark;
            foreach (Color tone in new[] { DesktopTheme.ToneInfo, DesktopTheme.ToneBusy, DesktopTheme.ToneOk,
                DesktopTheme.ToneWarn, DesktopTheme.ToneFail })
            {
                double ink = Luminance(DesktopTheme.StatusInk(tone));
                foreach (Color surface in new[] { DesktopTheme.Navigation, DesktopTheme.AccentSurface,
                    DesktopTheme.StatusBackground(tone), DesktopTheme.CardBgColor })
                {
                    double bg = Luminance(surface);
                    Check((Math.Max(ink,bg)+0.05)/(Math.Min(ink,bg)+0.05) >= 4.5, "status contrast "+tone+" "+surface);
                }
            }
            Check(DesktopTheme.StatusBackground(DesktopTheme.ToneOk)!=DesktopTheme.StatusBackground(DesktopTheme.ToneFail),
                "status surfaces");
        }
        Console.WriteLine("STATUS_CONTRAST_PASS cases=40 minimum=4.5");
        Console.WriteLine("PASS layout thresholds at seven scales, rail bounds, long actions and palette");
    }
}
