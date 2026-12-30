using System;
using System.Windows.Forms;

// The preview is transient. The caller always supplies the currently saved mode.
internal sealed class ThemeManager
{
    private readonly WindowThemePalette palette = new WindowThemePalette();
    private bool queued;
    internal ThemeMode? Preview { get; set; }

    internal bool Resolve(ThemeMode saved, Func<bool> systemDark, bool highContrast)
    {
        var mode = Preview ?? saved;
        return DesktopPreferences.ResolveDark(mode, mode == ThemeMode.SystemDefault && systemDark(), highContrast);
    }

    internal void Queue(Control owner, Action refresh)
    {
        if (queued || !owner.IsHandleCreated || owner.Disposing || owner.IsDisposed) return;
        queued = true;
        try
        {
            owner.BeginInvoke((Action)delegate {
                queued = false;
                if (!owner.IsDisposed && !owner.Disposing) refresh();
            });
        }
        catch (InvalidOperationException) { queued = false; }
    }

    internal void Apply(Control root, Control navigation, Control featured)
    {
        palette.Apply(root, navigation, featured);
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    internal void ApplyCaption(Form window)
    {
        if (!window.IsHandleCreated) return;
        int dark = DesktopTheme.Dark ? 1 : 0;
        try { DwmSetWindowAttribute(window.Handle, 20, ref dark, sizeof(int)); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }
}
