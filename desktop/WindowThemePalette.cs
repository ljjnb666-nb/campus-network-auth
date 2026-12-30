using System.Drawing;
using System.Windows.Forms;

internal sealed class WindowThemePalette
{
    // Detail pages are replaced on navigation. Keep their original colors only
    // while their controls are live, including pages first created in dark mode.
    private sealed class LightColors
    {
        internal Color Back, Fore, Link;
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, LightColors> lightColors =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Control, LightColors>();

    internal void Apply(Control control)
    {
        // Capture inherited colors before changing the parent.
        foreach (Control child in control.Controls) Apply(child);
        var link = control as LinkLabel;
        LightColors original;
        if (!DesktopTheme.Dark)
        {
            if (!lightColors.TryGetValue(control, out original)) return;
            control.BackColor = original.Back;
            control.ForeColor = original.Fore;
            if (link != null) link.LinkColor = original.Link;
            lightColors.Remove(control);
            return;
        }
        if (lightColors.TryGetValue(control, out original)) return;
        var back = control.BackColor;
        var fore = control.ForeColor;
        original = new LightColors {
            Back = back == DesktopTheme.FormBgColor ? Color.FromArgb(247,248,255) :
                back == DesktopTheme.CardBgColor ? Color.White :
                back == DesktopTheme.AccentSurface ? Color.FromArgb(237,244,255) : back,
            Fore = fore == DesktopTheme.Ink ? Color.FromArgb(23,30,54) : fore,
            Link = link == null ? Color.Empty : link.LinkColor
        };
        lightColors.Add(control, original);
        if (control is ThroughputGraph) control.BackColor = DesktopTheme.CardBgColor;
        else if (back.A != 0 && back.GetBrightness() > 0.65f)
            control.BackColor = back == Color.FromArgb(247,248,255) ? DesktopTheme.FormBgColor :
                back.B - back.R > 14 ? DesktopTheme.AccentSurface : DesktopTheme.CardBgColor;
        if (fore.GetBrightness() < 0.57f) control.ForeColor = DesktopTheme.Ink;
        if (link != null) link.LinkColor = Color.LightSkyBlue;
    }
}
