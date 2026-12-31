using System.Drawing;
using System.Windows.Forms;

internal sealed class ThemeDivider : Panel { }

// Resolve the current role every time. A child uses its live parent's surface,
// including when a new detail page is constructed while dark mode is active.
internal sealed class WindowThemePalette
{
    internal void Apply(Control control, Control navigation, Control featured)
    {
        var group = control as PageGroup;
        var graph = control as ThroughputGraph;
        if (group != null) group.RefreshSurface();
        else if (graph != null) graph.RefreshPalette();
        else if (control == navigation) control.BackColor = DesktopTheme.Navigation;
        else if (control == featured) control.BackColor = DesktopTheme.AccentSurface;
        else if (control is ThemeDivider) control.BackColor = DesktopTheme.Divider;
        else if (control is Form || control is WorkspaceSurface || control is DetailHost)
            control.BackColor = DesktopTheme.FormBgColor;
        else if (control is ModernCard || control is InputContainer || control is TextBoxBase || control is ComboBox)
            control.BackColor = DesktopTheme.CardBgColor;
        else if (control.Parent != null && !(control is Button))
            control.BackColor = control.Parent.BackColor;

        var link = control as LinkLabel;
        if (link != null)
        {
            link.LinkColor = DesktopTheme.StatusInk(DesktopTheme.ToneBusy);
            link.ActiveLinkColor = DesktopTheme.StatusInk(DesktopTheme.ToneFail);
            link.VisitedLinkColor = DesktopTheme.Upload;
        }
        control.ForeColor = control is Label && !control.Font.Bold ? DesktopTheme.Secondary : DesktopTheme.Ink;
        foreach (Control child in control.Controls) Apply(child, navigation, featured);
    }
}
