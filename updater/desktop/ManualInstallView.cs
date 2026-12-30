using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static partial class ManualInstaller
{
    private static Form InstallWindow(string title, int height)
    {
        return new Form {
            Text = "澈知科技", AccessibleName = title, StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(500, height), Padding = new Padding(20, 12, 20, 20),
            AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi,
            BackColor = Color.FromArgb(247, 248, 255), ForeColor = Color.FromArgb(23, 30, 54),
            Font = new Font("Microsoft YaHei UI", 10F), FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false
        };
    }

    private static Label InstallHeading(string title)
    {
        return new Label { Dock = DockStyle.Top, Height = 46, Text = title,
            Font = new Font("Microsoft YaHei UI", 14F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
    }

    private static bool ConfirmInstallation(string title, string root, Version installed, bool repairing)
    {
        using (var window = InstallWindow(title, 285)) {
            var card = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = Color.White, Padding = new Padding(18) };
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            card.Controls.Add(new Label { Dock = DockStyle.Fill, Text = "安装位置", TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            card.Controls.Add(new TextBox { Text = root, ReadOnly = true, Dock = DockStyle.Fill,
                Multiline = true, ScrollBars = ScrollBars.Vertical, TabStop = false }, 0, 1);
            string details = installed == null ? "安装完成后，可从开始菜单打开澈知科技。" :
                (repairing ? "将修复当前安装。" : "当前版本 " + installed + "。") + "将保留原安装以供恢复。";
            card.Controls.Add(new Label { Text = details, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 2);
            var apply = new Button { Text = repairing ? "修复" : installed == null ? "安装" : "更新", DialogResult = DialogResult.OK,
                AutoSize = true, MinimumSize = new Size(94, 36), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(55, 126, 245), ForeColor = Color.White };
            apply.FlatAppearance.BorderSize = 0;
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(94, 36) };
            var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true, Padding = new Padding(0, 10, 0, 0) };
            footer.Controls.Add(apply);
            footer.Controls.Add(cancel);
            window.Controls.Add(card);
            window.Controls.Add(footer);
            window.Controls.Add(InstallHeading(title));
            window.AcceptButton = apply;
            window.CancelButton = cancel;
            window.ActiveControl = cancel;
            return window.ShowDialog() == DialogResult.OK;
        }
    }

    private sealed class InstallMeter : Control
    {
        private int pulse = 24;
        internal bool Complete;
        internal bool Restoring;

        internal InstallMeter() { DoubleBuffered = true; AccessibleRole = AccessibleRole.ProgressBar; AccessibleName = "安装阶段进度"; }

        internal void Animate() { pulse = (pulse + 3) % 134; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            int height = Math.Max(6, Font.Height / 2);
            var track = new Rectangle(0, (Height - height) / 2, Width, height);
            using (var pale = new SolidBrush(Color.FromArgb(225, 233, 250))) e.Graphics.FillRectangle(pale, track);
            var band = Complete ? track : Rectangle.Intersect(track,
                new Rectangle(Math.Min(pulse, 134 - pulse) * Width / 100, track.Y, Width / 3, height));
            using (var fill = new SolidBrush(Restoring ? Color.FromArgb(181, 105, 32) : Color.FromArgb(55, 126, 245)))
                if (!band.IsEmpty) e.Graphics.FillRectangle(fill, band);
        }
    }

    internal static void ShowInstallProgress(string title, Action<Action<string>> install, bool standaloneRecovery = false)
    {
        Exception error = null;
        bool finished = false;
        using (var window = InstallWindow(title, 283))
        using (var icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
        using (var emblem = icon == null ? null : icon.ToBitmap())
        using (var animation = new System.Windows.Forms.Timer { Interval = 35 })
        {
            window.ControlBox = false;
            if (icon != null) window.Icon = icon;
            var header = new TableLayoutPanel { Dock = DockStyle.Top, Height = 60, ColumnCount = 2, RowCount = 1 };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.Controls.Add(new PictureBox { Image = emblem, Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.CenterImage }, 0, 0);
            var heading = InstallHeading(title);
            heading.Dock = DockStyle.Fill;
            header.Controls.Add(heading, 1, 0);
            var card = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                BackColor = Color.White, Padding = new Padding(18), Margin = Padding.Empty };
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
            card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
            string[] names = { "准备", "安装", "核验", "完成" };
            var stages = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = names.Length, RowCount = 1, Margin = Padding.Empty };
            var labels = new Label[names.Length];
            for (int i = 0; i < names.Length; i++) {
                stages.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
                labels[i] = new Label { Text = names[i], Dock = DockStyle.Fill, Margin = new Padding(0, 0, 6, 3), TextAlign = ContentAlignment.MiddleCenter };
                stages.Controls.Add(labels[i], i, 0);
            }
            var detail = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            var bar = new InstallMeter { Dock = DockStyle.Fill };
            var note = new Label { Dock = DockStyle.Fill, ForeColor = Color.FromArgb(77, 94, 131), Text = "请保持澈知科技关闭，直到安装完成。",
                TextAlign = ContentAlignment.MiddleLeft };
            card.Controls.Add(stages, 0, 0);
            card.Controls.Add(detail, 0, 1);
            card.Controls.Add(bar, 0, 2);
            card.Controls.Add(note, 0, 3);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(0, 8, 0, 0), Visible = false };
            var close = new Button { Text = "完成", MinimumSize = new Size(94, 34), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(55, 126, 245), ForeColor = Color.White };
            close.FlatAppearance.BorderSize = 0;
            close.Click += delegate { window.Close(); };
            footer.Controls.Add(close);
            window.Controls.Add(card);
            window.Controls.Add(footer);
            window.Controls.Add(header);
            Action<string, int, bool> render = (text, active, restoring) => {
                detail.Text = text;
                bar.Restoring = restoring;
                bar.Invalidate();
                for (int i = 0; i < labels.Length; i++) {
                    labels[i].BackColor = i == active ? Color.FromArgb(55, 126, 245) : Color.FromArgb(235, 240, 253);
                    labels[i].ForeColor = i == active ? Color.White : Color.FromArgb(52, 71, 109);
                }
            };
            render(standaloneRecovery ? "正在准备恢复" : "正在准备安装", standaloneRecovery ? -1 : 0, standaloneRecovery);
            animation.Tick += delegate { bar.Animate(); };
            window.FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (!finished) e.Cancel = true;
            };
            window.Shown += async delegate {
                animation.Start();
                var progress = new Progress<string>(stage => {
                    if (finished) return;
                    int step = stage == ApplyingFiles ? 1 : stage == VerifyingFiles ? 2 : stage == FinalizingFiles ? 3 : 0;
                    bool restoring = standaloneRecovery || stage == RestoringFiles;
                    render(stage, restoring ? -1 : step, restoring);
                });
                try {
                    await Task.Run(() => install(((IProgress<string>)progress).Report));
                    finished = true;
                    bar.Complete = true;
                    render(standaloneRecovery ? "已恢复安装前的状态" : "安装完成", standaloneRecovery ? -1 : 3, false);
                    note.Text = standaloneRecovery ? "如需升级，请重新运行安装包。" : "可从开始菜单打开澈知科技。";
                    footer.Visible = true;
                    window.AcceptButton = close;
                    close.Focus();
                } catch (Exception ex) { error = ex; finished = true; window.Close(); }
                finally { animation.Stop(); }
            };
            Application.Run(window);
        }
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
