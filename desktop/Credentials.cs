using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using Microsoft.Win32;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static partial class Program
{
    internal sealed partial class MainWindow
    {
        private ModernButton accountAction;
        private Label accountSummary;
        private string storedAccount, startupNote;
        private int savedRevision = -1;

        private static string MaskAccount(string value)
        {
            if (String.IsNullOrEmpty(value)) return "无";
            return value.Length < 7 ? "****" : value.Substring(0, 2) + "****" + value.Substring(value.Length - 3);
        }

        private void RecordSaved(string username, int revision)
        {
            storedAccount = MaskAccount(username);
            savedRevision = revision;
            loadedCredential = true;
            credentialLoadError = null;
            RefreshAccount();
        }

        private void RefreshAccount()
        {
            if (accountSummary == null || resourcesDisposed) return;
            bool switching = activeTask != null && (activeTask.Username != account.Text ||
                activeTask.Password != password.Text || activeTask.Channel != channel.SelectedIndex + 1);
            accountAction.Text = switching ? "停止后切换" : connect.Text;
            accountAction.Enabled = switching ? CurrentPermissions().Stop == ConnectionStates.StopIntent.StopCore : connect.Enabled;
            accountSummary.Text = "当前任务  " + (activeTask == null ? "无" : MaskAccount(activeTask.Username)) +
                "    已保存  " + (storedAccount ?? "无") + "\r\n" +
                (switching ? "编辑或保存不会切换当前任务。停止后请确认新账号并连接。" :
                credentialLoadError ?? (loadedCredential && savedRevision == credentialChanges ? "已加密保存。" :
                remember.Checked ? "明确认证成功后保存。沿用已有会话时请手动保存。" : "当前输入未确认保存。"));
        }

        private async void AccountActionClicked()
        {
            if (!accountAction.Enabled) return;
            if (activeTask != null)
            {
                var task = activeTask;
                if (CurrentPermissions().Stop == ConnectionStates.StopIntent.StopCore &&
                    DialogUI.Show(this, "切换账号会中断当前认证和热点联网。停止后请再次点击连接。", "切换账号",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, confirm:"停止认证") == DialogResult.Yes &&
                    !resourcesDisposed && activeTask == task && CurrentPermissions().Stop == ConnectionStates.StopIntent.StopCore)
                    StopClicked(stop, EventArgs.Empty);
                return;
            }
            string invalid = ValidateAuthInput(account.Text, password.Text, channel.SelectedIndex + 1);
            if (invalid != null)
            {
                SetStatus(invalid, DesktopTheme.ToneWarn);
                if (String.IsNullOrWhiteSpace(account.Text)) account.Focus(); else password.Focus();
                return;
            }
            Navigate(Workspace.Home);
            await ConnectCommandAsync();
        }

        private async Task<bool> SaveCredentialsAsync(bool announce)
        {
            if (account.Text.Length == 0 || password.Text.Length == 0)
            {
                SetStatus("请输入校园网账号和密码。", DesktopTheme.ToneWarn);
                if (announce && !isSelfTest) DialogUI.Show(this, status.Text, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            if (credentials == null)
            {
                SetStatus("无法访问 Windows 用户配置目录，未保存账号。", DesktopTheme.ToneFail);
                if (announce && !isSelfTest) DialogUI.Show(this, status.Text, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            try
            {
                var value = new SavedCredential { Username = account.Text, Password = password.Text, Channel = channel.SelectedIndex + 1 };
                int revision = ++credentialChanges;
                System.Threading.Interlocked.Increment(ref autoSaveGeneration);
                if (activeTask != null) rememberRevoked = true;
                await RunCredentialWriteAsync(() => credentials.Save(value));
                if (resourcesDisposed) return true;
                RecordSaved(value.Username, revision);
                if (announce) SetStatus("已加密保存，仅当前 Windows 用户可读取。", DesktopTheme.ToneOk);
                return true;
            }
            catch (InvalidDataException)
            {
                SetStatus("保存失败：账号过长，或旧记录无法读取（可先用托盘菜单“清除已保存账号”处理）。", DesktopTheme.ToneFail);
            }
            catch (CredentialStoreBusyException) { SetStatus("保存的账号正在被另一个操作使用，请稍后重试保存。", DesktopTheme.ToneWarn); }
            catch { SetStatus("加密保存失败，原有记录未改动。", DesktopTheme.ToneFail); }
            if (announce && !isSelfTest) DialogUI.Show(this, status.Text, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private async void SaveAccountClicked()
        {
            if(!save.Enabled || resourcesDisposed) return;
            save.Enabled=false;
            try { await SaveCredentialsAsync(true); }
            finally { if(!resourcesDisposed) save.Enabled=true; }
        }

        private async void ForgetCredentials()
        {
            if (credentials == null) { SetStatus("无法访问已保存的账号。", DesktopTheme.ToneWarn); return; }
            if (DialogUI.Show(this, "确定删除已保存的账号和密码？（不影响当前连接）", "清除已保存账号", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, confirm:"清除账号") != DialogResult.Yes) return;
            try
            {
                rememberRevoked = true;
                System.Threading.Interlocked.Increment(ref autoSaveGeneration);
                int version = ++credentialChanges;
                await RunCredentialWriteAsync(() => credentials.Forget());
                if (resourcesDisposed) return;
                loadedCredential = false; storedAccount = null; savedRevision = -1; RefreshAccount();
                if (credentialChanges != version) { SetStatus("已删除保存记录，保留当前输入。", DesktopTheme.ToneOk); return; }
                remember.Checked = false; account.Clear(); password.Clear();
                password.UseSystemPasswordChar = true; reveal.Text = "显示";
                credentialLoadError = null; loadedCredential = false;
                SetStatus("已删除保存的账号密码。", DesktopTheme.ToneOk);
            }
            catch (CredentialStoreBusyException) { SetStatus("保存的账号正在被另一个操作使用，请稍后重试删除。", DesktopTheme.ToneWarn); }
            catch { SetStatus("删除失败：无法安全访问保存的账号。", DesktopTheme.ToneFail); }
        }

        private static void AddField(TableLayoutPanel layout, string text, Control field, int row)
        {
            var rowTable = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, BackColor = DesktopTheme.CardBgColor };
            rowTable.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            rowTable.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88));
            rowTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var label = new Label { Text = text, Dock = DockStyle.Fill, Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(71, 85, 105), Font = new Font("Microsoft YaHei UI", 9.5F), BackColor = DesktopTheme.CardBgColor };
            field.Dock = DockStyle.Fill;
            rowTable.Controls.Add(label, 0, 0);
            rowTable.Controls.Add(field, 1, 0);
            layout.Controls.Add(rowTable, 0, row);
        }

        private async void SaveAfterAuth()
        {
            if (savedAfterAuth) return;
            savedAfterAuth = true;
            if (activeTask == null || !activeTask.Remember || rememberRevoked || !remember.Checked || credentials == null) return;
            if (!String.Equals(activeTask.Username, account.Text, StringComparison.Ordinal) ||
                !String.Equals(activeTask.Password, password.Text, StringComparison.Ordinal) ||
                activeTask.Channel != channel.SelectedIndex + 1) return;
            try
            {
                var value = new SavedCredential { Username = activeTask.Username, Password = activeTask.Password, Channel = activeTask.Channel };
                int revision = credentialChanges;
                int version = System.Threading.Interlocked.Increment(ref autoSaveGeneration);
                await RunCredentialWriteAsync(() => credentials.Save(value,
                    () => System.Threading.Volatile.Read(ref autoSaveGeneration) == version));
                if (resourcesDisposed || version != autoSaveGeneration) return;
                RecordSaved(value.Username, revision);
            }
            catch (CredentialStoreBusyException)
            {
                if (resourcesDisposed) return;
                DialogUI.Show(this, "连接成功。另一个操作正在使用保存的账号，请稍后手动保存。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch
            {
                if (resourcesDisposed) return;
                DialogUI.Show(this, "连接成功，但账号密码未能加密保存（可能是本地记录损坏或目录不可写）。\r\n本次连接不受影响；如需保存请先用托盘菜单“清除已保存账号”。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
