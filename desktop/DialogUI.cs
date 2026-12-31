using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal static class DialogUI
{
    internal static Button ActionButton(string caption, bool primary=false, DialogResult result=DialogResult.None)
    {
        return new ModernButton {
            Text=caption, DialogResult=result, CornerRadius=10,
            Kind=primary ? ButtonKind.Primary : ButtonKind.Normal,
            Size=new Size(104,38), Margin=new Padding(8,0,0,4)
        };
    }

    internal static CheckBox RememberSwitch()
    {
        return new PreferenceSwitch { Dock=DockStyle.Top, Height=40, BackColor=DesktopTheme.CardBgColor };
    }

    internal static Control CardField(TextBox input)
    {
        input.BorderStyle=BorderStyle.None;
        input.BackColor=DesktopTheme.CardBgColor;
        input.ForeColor=DesktopTheme.Ink;
        input.Font=new Font("Microsoft YaHei UI",11F);
        input.AccessibleName="授权卡密";
        return new InputContainer(input) {
            Dock=DockStyle.Top, Height=46, Padding=new Padding(12,4,12,4), Margin=new Padding(0,6,0,6) };
    }

    // Keep the scroll style fixed while WinForms creates the native window.
    // RichEdit shows its vertical scroll bar only when the content overflows.
    internal static RichTextBox Reading(string value)
    {
        return new RichTextBox {
            DetectUrls=false, ReadOnly=true, Multiline=true, BorderStyle=BorderStyle.None,
            BackColor=DesktopTheme.CardBgColor, ForeColor=DesktopTheme.Ink, Dock=DockStyle.Fill,
            ScrollBars=RichTextBoxScrollBars.Vertical, WordWrap=true, TabStop=false,
            Margin=Padding.Empty, Text=value ?? "" };
    }

    internal static void Frame(Form form, string heading, int width, int height, Control content, params Button[] actions)
    {
        form.SuspendLayout();
        form.AutoScaleDimensions=new SizeF(96,96);
        form.AutoScaleMode=AutoScaleMode.Dpi;
        form.Text="澈知科技";
        form.AccessibleName=heading;
        form.ShowIcon=false;
        form.ShowInTaskbar=false;
        form.MinimizeBox=form.MaximizeBox=false;
        form.StartPosition=FormStartPosition.CenterParent;
        form.Font=new Font("Microsoft YaHei UI",10F);
        form.BackColor=DesktopTheme.FormBgColor;
        form.ForeColor=DesktopTheme.Ink;
        form.ClientSize=new Size(width,height);
        form.Padding=new Padding(20,12,20,16);
        var title=new Label { Text=heading, Dock=DockStyle.Top, Height=46, TextAlign=ContentAlignment.MiddleLeft,
            Font=new Font("Microsoft YaHei UI",14F,FontStyle.Bold), AutoEllipsis=true };
        var footer=new FlowLayoutPanel { Dock=DockStyle.Bottom, FlowDirection=FlowDirection.RightToLeft,
            AutoSize=true, AutoSizeMode=AutoSizeMode.GrowAndShrink, Padding=new Padding(0,14,0,0) };
        foreach(Button button in actions) footer.Controls.Add(button);
        var card=new ModernCard { Dock=DockStyle.Fill, Padding=new Padding(18), BackColor=DesktopTheme.CardBgColor };
        content.Dock=DockStyle.Fill;
        card.Controls.Add(content);
        form.Controls.Add(card);
        form.Controls.Add(footer);
        form.Controls.Add(title);
        form.ResumeLayout(true);
        // Modal windows run a nested message loop and are outside the main control tree.
        var themes=new ThemeManager();
        Action repaint=delegate {
            if (form.IsDisposed || form.Disposing) return;
            themes.Apply(form,null,null);
            themes.ApplyCaption(form);
            form.Invalidate(true);
        };
        form.HandleCreated+=delegate { themes.ApplyCaption(form); };
        DesktopTheme.Changed+=repaint;
        form.Disposed+=delegate { DesktopTheme.Changed-=repaint; };
        repaint();
        form.Load+=delegate {
            Size limit=Screen.FromControl(form).WorkingArea.Size;
            form.Size=new Size(Math.Min(limit.Width,form.Width),Math.Min(limit.Height,form.Height));
            form.MinimumSize=new Size((int)(form.Width*0.9),(int)(form.Height*0.9));
        };
    }

    internal static DialogResult Show(string text,string title,MessageBoxButtons buttons,MessageBoxIcon icon)
    {
        return Show(null,text,title,buttons,icon);
    }

    internal static DialogResult Show(IWin32Window owner,string text,string title,MessageBoxButtons buttons,
        MessageBoxIcon icon,MessageBoxDefaultButton defaultButton=MessageBoxDefaultButton.Button1,string confirm=null)
    {
        bool yesNo=buttons==MessageBoxButtons.YesNo;
        bool choice=yesNo || buttons==MessageBoxButtons.OKCancel;
        bool warning=icon==MessageBoxIcon.Warning || icon==MessageBoxIcon.Error;
        using(var form=new Form())
        {
            var accept=ActionButton(confirm ?? (choice ? "继续" : "确定"),true,yesNo ? DialogResult.Yes : DialogResult.OK);
            if(warning && choice) ((ModernButton)accept).Kind=ButtonKind.DangerFilled;
            var cancel=choice ? ActionButton("取消",false,yesNo ? DialogResult.No : DialogResult.Cancel) : accept;
            var body=Reading(text);
            using(var font=new Font("Microsoft YaHei UI",10F))
            using(var g=Graphics.FromHwnd(IntPtr.Zero))
            {
                int lines=TextRenderer.MeasureText(g,body.Text,font,new Size((int)(365*g.DpiX/96),Int32.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl).Height;
                int h=Math.Max(195,Math.Min(470,170+(int)Math.Ceiling(lines*96/g.DpiY)));
                body.TabStop=h==470;
                Frame(form,title,478,h,body,choice ? new[]{accept,cancel} : new[]{accept});
            }
            if(owner==null) { form.StartPosition=FormStartPosition.CenterScreen; form.ShowInTaskbar=true; }
            form.FormBorderStyle=FormBorderStyle.FixedDialog;
            form.CancelButton=cancel;
            form.AcceptButton=defaultButton==MessageBoxDefaultButton.Button2 || (choice && warning) ? cancel : accept;
            form.ActiveControl=(Control)form.AcceptButton;
            form.Shown+=delegate { ((Control)form.AcceptButton).Focus(); };
            var result=form.ShowDialog(owner);
            return result==DialogResult.Cancel ? cancel.DialogResult : result;
        }
    }

    internal static Form UnsavedSettings()
    {
        var form=new Form { FormBorderStyle=FormBorderStyle.FixedDialog };
        var save=ActionButton("保存并离开",true,DialogResult.Yes);
        var discard=ActionButton("放弃修改",false,DialogResult.No);
        var stay=ActionButton("继续编辑",false,DialogResult.Cancel);
        Frame(form,"未保存的设置",478,220,Reading("要保存本次修改吗？放弃修改会恢复已保存的设置和主题。"),
            save,discard,stay);
        form.AcceptButton=form.CancelButton=stay;
        form.ActiveControl=stay;
        return form;
    }

    internal static DialogResult Document(IWin32Window owner,string heading,string text,bool save)
    {
        using(var form=new Form())
        {
            var close=ActionButton(save ? "取消" : "关闭",!save,DialogResult.Cancel);
            var actions=save ? new[]{ActionButton("保存诊断文件",true,DialogResult.OK),close} : new[]{close};
            var body=Reading(text);
            body.TabStop=true;
            Frame(form,heading,save ? 620 : 720,save ? 480 : 580,body,actions);
            form.CancelButton=close;
            form.Shown+=delegate { body.Select(0,0); };
            return form.ShowDialog(owner);
        }
    }
}
