using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal static class ButtonLayout
{
    // Use a full-width vertical group only when the regular columns cannot
    // fit the actual font metrics. No controls are recreated during reflow.
    internal static int ReflowButtonGroup(TableLayoutPanel grid, ModernButton[] buttons,
        string[] longestLabels, float[] weights, Graphics graphics, int available, int height, int padding)
    {
        bool stacked = false;
        for (int i = 0; i < buttons.Length; i++)
        {
            if (!ResponsiveLayout.ButtonFits(available, weights[i],
                ControlDrawing.MeasureLine(graphics, buttons[i].Text, buttons[i].Font).Width,
                ControlDrawing.MeasureLine(graphics, longestLabels[i], buttons[i].Font).Width,
                padding, i == buttons.Length - 1 ? 0 : 8))
            {
                stacked = true;
                break;
            }
        }
        int rows = stacked ? buttons.Length : 1, columns = stacked ? 1 : buttons.Length;
        if (grid.RowCount != rows || grid.ColumnCount != columns)
        {
            grid.SuspendLayout();
            try
            {
                grid.Controls.Clear();
                grid.RowStyles.Clear(); grid.ColumnStyles.Clear();
                grid.RowCount = rows; grid.ColumnCount = columns;
                for (int i = 0; i < rows; i++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100F / rows));
                for (int i = 0; i < columns; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, stacked ? 100F : weights[i]));
                for (int i = 0; i < buttons.Length; i++) grid.Controls.Add(buttons[i], stacked ? 0 : i, stacked ? i : 0);
            }
            finally { grid.ResumeLayout(true); }
        }
        // Include a vertical gap in stacked mode; retain a stable horizontal margin.
        for (int i = 0; i < buttons.Length; i++)
            buttons[i].Margin = stacked ? new Padding(0, 0, 0, i == buttons.Length - 1 ? 0 : padding / 2) :
                new Padding(0, 0, i == buttons.Length - 1 ? 0 : 8, 0);
        return rows * (height + (stacked ? padding / 2 : 0));
    }

    internal static void ApplyButtonLook(Button button, ButtonKind kind)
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

    internal static void ConfigureButton(Button button, string text, ButtonKind kind)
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
}
