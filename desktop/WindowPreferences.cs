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

        private ThemeMode? previewTheme;

        private bool WantsDarkTheme()
        {
            var theme = previewTheme ?? preferences.Theme;
            return DesktopPreferences.ResolveDark(theme, theme == ThemeMode.SystemDefault && PreferenceStore.SystemDark(), SystemInformation.HighContrast);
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
            RefreshThemeColors();
            ApplyCaptionTheme();
            Invalidate(true);
        }

        private void RefreshThemeColors()
        {
            bool dark = DesktopTheme.Dark;
            statusCard.RefreshTone();
            received.ForeColor = DesktopTheme.StatusInk(DesktopTheme.ToneBusy);
            sent.ForeColor = dark ? Color.FromArgb(202,161,255) : Color.FromArgb(135,75,240);
            UpdateConnectionPill();
        }

        private readonly WindowThemePalette palette = new WindowThemePalette();
        private void ApplyWindowTheme(Control control) { palette.Apply(control); }
    }
}
