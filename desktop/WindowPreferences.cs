using System;
using System.Drawing;
using System.Windows.Forms;

internal static partial class Program
{
    internal sealed partial class MainWindow
    {
        private readonly Timer revealTimer=new Timer { Interval=10000 };
        private void MaskPassword()
        {
            if(resourcesDisposed || password.IsDisposed) return;
            revealTimer.Stop();
            password.UseSystemPasswordChar=true;
            reveal.Text="显示";
        }

        private void SaveWindowBounds()
        {
            if(isSelfTest || !preferences.RememberWindow || !initialFramePrepared) return;
            try
            {
                var b=WindowState==FormWindowState.Normal ? Bounds : RestoreBounds;
                if(b.Width>0 && b.Height>0) PreferenceStore.SaveBounds(String.Join("|",b.X,b.Y,b.Width,b.Height));
            }
            catch(Exception) { ArchiveCoreEvent("window_bounds_save_failed"); }
        }

        private void RestoreWindowBounds()
        {
            if(isSelfTest || !preferences.RememberWindow) return;
            try
            {
                string saved=PreferenceStore.WindowBounds();
                if(String.IsNullOrEmpty(saved)) return;
                var parts=saved.Split('|');
                int x,y,w,h;
                if(parts.Length!=4 || !Int32.TryParse(parts[0],out x) || !Int32.TryParse(parts[1],out y) ||
                    !Int32.TryParse(parts[2],out w) || !Int32.TryParse(parts[3],out h) ||
                    w<320 || h<240 || w>32768 || h>32768 || Math.Abs((long)x)>100000 || Math.Abs((long)y)>100000) return;
                var area=Screen.FromRectangle(new Rectangle(x,y,w,h)).WorkingArea;
                w=Math.Min(area.Width,Math.Max(MinimumSize.Width,w));
                h=Math.Min(area.Height,Math.Max(MinimumSize.Height,h));
                Bounds=new Rectangle(Math.Max(area.Left,Math.Min(x,area.Right-w)),
                    Math.Max(area.Top,Math.Min(y,area.Bottom-h)),w,h);
            }
            catch(Exception) { ArchiveCoreEvent("window_bounds_load_failed"); }
        }

        private bool WantsDarkTheme()
        {
            return preferences.UseDark(preferences.FollowTheme && PreferenceStore.SystemDark(), SystemInformation.HighContrast);
        }

        private bool themeQueued;
        private void QueueThemeRefresh()
        {
            if (isSelfTest || themeQueued || !IsHandleCreated || resourcesDisposed || Disposing) return;
            themeQueued = true;
            BeginInvoke((Action)delegate { themeQueued = false; RefreshTheme(); });
        }

        private void RefreshTheme()
        {
            if (!isSelfTest && !resourcesDisposed && !Disposing && !IsDisposed)
                SetWindowTheme(WantsDarkTheme());
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private void ApplyCaptionTheme()
        {
            if (!IsHandleCreated || isSelfTest) return;
            int dark = DesktopTheme.Dark ? 1 : 0;
            try { DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        private void SetWindowTheme(bool dark)
        {
            if (DesktopTheme.Dark == dark) return;
            DesktopTheme.Dark = dark;
            ApplyWindowTheme(this);
            ApplyCaptionTheme();
            UpdateConnectionPill();
            Invalidate(true);
        }

        // Detail pages are replaced on navigation. Keep their original colors only
        // while their controls are live, including pages first created in dark mode.
        private sealed class LightColors
        {
            internal Color Back, Fore, Link;
        }
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, LightColors> lightColors =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Control, LightColors>();

        private void ApplyWindowTheme(Control control)
        {
            // Capture inherited colors before changing the parent.
            foreach (Control child in control.Controls) ApplyWindowTheme(child);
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
}
