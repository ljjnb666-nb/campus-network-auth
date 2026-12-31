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
    private static void ExtractCore()
    {
        if (corePath != null) return;
        string root = Path.GetFullPath(Path.GetTempPath());
        string dir = Path.Combine(root, "Chezhi-" + Guid.NewGuid().ToString("N"));
        var current = WindowsIdentity.GetCurrent().User;
        if (current == null) throw new InvalidOperationException("No user identity.");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        acl.AddAccessRule(new FileSystemAccessRule(current, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(dir, acl);
        tempDir = dir;
        corePath = Path.Combine(dir, "ESurfingClient.exe");
        using (Stream input = Assembly.GetExecutingAssembly().GetManifestResourceStream(CoreResource))
        {
            if (input == null) throw new InvalidDataException("Missing core.");
            using (var output = new FileStream(corePath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) input.CopyTo(output);
        }
        VerifyCore();
    }

    private static FileStream OpenVerifiedCore()
    {
        if ((File.GetAttributes(tempDir) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(corePath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected core reparse point.");
        var stream = new FileStream(corePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            using (var sha = SHA256.Create())
            {
                string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
                if (!String.Equals(actual, CoreHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Core integrity check failed.");
            }
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static void VerifyCore()
    {
        using (OpenVerifiedCore()) { }
    }

    private static void CleanupCore()
    {
        // Only clean the directory allocated by this execution. Never recursively
        // delete arbitrary temp folders selected by a name prefix.
        if (tempDir != null) CleanupOwnedCoreDirectory(tempDir);
        corePath = null; tempDir = null;
    }

    private static void CleanupOwnedCoreDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
            string file = Path.Combine(dir, "ESurfingClient.exe");
            if (File.Exists(file))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return;
                File.Delete(file);
            }
            // Unknown contents must be preserved. A locked executable is also left alone.
            Directory.Delete(dir, false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool CleanupScopeInvariants()
    {
        string root = Path.Combine(Path.GetTempPath(), "ChezhiCleanupTest-" + Guid.NewGuid().ToString("N"));
        string owned = Path.Combine(root, "Chezhi-" + Guid.NewGuid().ToString("N"));
        string other = Path.Combine(root, "Chezhi-other");
        try
        {
            Directory.CreateDirectory(owned); Directory.CreateDirectory(other);
            string known = Path.Combine(owned, "ESurfingClient.exe");
            string unknown = Path.Combine(owned, "keep.txt");
            string unrelated = Path.Combine(other, "keep.txt");
            File.WriteAllText(known, "test"); File.WriteAllText(unknown, "preserve"); File.WriteAllText(unrelated, "preserve");
            CleanupOwnedCoreDirectory(owned);
            bool ok = !File.Exists(known) && File.Exists(unknown) && File.Exists(unrelated);
            File.Delete(unknown);
            CleanupOwnedCoreDirectory(owned);
            ok &= !Directory.Exists(owned) && File.Exists(unrelated);
            Console.WriteLine(ok ? "CLEANUP_SCOPE_PASS" : "CLEANUP_SCOPE_FAIL");
            return ok;
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // Parse only the authenticated child pipe's allowlisted protocol fields.
    // Never retain arbitrary JSON strings in diagnostics.
    private static string ParseCoreEvent(string line, int expectedPid)
    {
        const string prefix = "EPHEMERAL_EVENT ";
        if (String.IsNullOrEmpty(line) || line.Length > 512 || !line.StartsWith(prefix, StringComparison.Ordinal)) return null;
        try
        {
            var obj = new JavaScriptSerializer { MaxJsonLength = 512, RecursionLimit = 4 }
                .DeserializeObject(line.Substring(prefix.Length)) as System.Collections.Generic.Dictionary<string, object>;
            if (obj == null || obj.Count != 5 || !obj.ContainsKey("v") || !obj.ContainsKey("pid") ||
                !obj.ContainsKey("event") || !obj.ContainsKey("code") || !obj.ContainsKey("error") ||
                !(obj["v"] is int) || (int)obj["v"] != 1 || !(obj["pid"] is int) ||
                (int)obj["pid"] != expectedPid || !(obj["code"] is int) ||
                !String.Equals(obj["error"] as string, "unknown", StringComparison.Ordinal)) return null;
            string ev = obj["event"] as string;
            int code = (int)obj["code"];
            switch (ev)
            {
                case "auth_ok": case "wait_network": case "online": case "stop_accepted": case "stop_channel_failed":
                case "network_online": case "network_required": case "network_unknown": case "auth_start": case "probe_ready":
                    return code == 0 ? ev : null;
                case "auth_failed": case "core_failed": return code != 0 ? ev : null;
                case "auth_retry_wait": return code > 0 && code <= 35 ? ev + ":" + code.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                case "network_retry_exhausted": return code == 1 || code == 2 ? ev : null;
                case "test_crash": return code == 3 ? ev : null;
                case "exit": return ev;
                default: return null;
            }
        }
        catch { return null; }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Process, Task> CoreReaders =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Process, Task>();

    // A fixed-size reader enforces the bound before a complete line is allocated.
    private static void ReadBoundedEvents(TextReader reader, Action<string> receive)
    {
        char[] buffer = new char[256];
        var line = new StringBuilder(512);
        bool oversized = false;
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < count; i++)
            {
                char ch = buffer[i];
                if (ch == '\n')
                {
                    if (!oversized && receive != null) receive(line.ToString().TrimEnd('\r'));
                    line.Length = 0; oversized = false;
                }
                else if (!oversized)
                {
                    if (line.Length == 512) { line.Length = 0; oversized = true; }
                    else line.Append(ch);
                }
            }
        }
        // Incomplete final records are deliberately ignored.
    }

    private static string ValidateAuthInput(string username, string password, int channel)
    {
        if (String.IsNullOrEmpty(username) || String.IsNullOrEmpty(password)) return "请输入校园网账号和密码。";
        if (channel < 1 || channel > 5) return "请选择有效的设备类型。";
        if (username.IndexOf('\0') >= 0 || password.IndexOf('\0') >= 0) return "账号或密码含无效字符。";
        try
        {
            if (Utf8.GetByteCount(username) >= 16 || Utf8.GetByteCount(password) >= 128)
                return "账号需少于 16 字节、密码需少于 128 字节。";
            return null;
        }
        catch (EncoderFallbackException) { return "账号或密码含无效字符。"; }
    }

    private static Process LaunchCore(string mode, string username, string password, int channel, Action<Process, string> status,
        Action<Stream, Stream, Stream> captureStreams = null, Func<bool> licenseAdmission = null)
    {
#if CHEZHI_LICENSED
        if (mode == "--ephemeral-auth" && (licenseAdmission == null || !licenseAdmission()))
            throw new InvalidOperationException(LicenseRequiredMessage);
#endif
        string invalid = ValidateAuthInput(username, password, channel);
        if (invalid != null) throw new ArgumentException(invalid);
        string json = new JavaScriptSerializer().Serialize(new { username = username, password = password, channel = channel });
        if (Utf8.GetByteCount(json) + 1 >= 4096) throw new ArgumentException("输入过长，请检查账号和密码。");
        var si = new ProcessStartInfo {
            FileName = corePath, Arguments = mode, WorkingDirectory = tempDir,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        var p = new Process { StartInfo = si, EnableRaisingEvents = true };
        bool started = false;
        try
        {
        // Hold the verified file open without write/delete sharing until
        // CreateProcess returns; do not release it between hashing and launch.
        using (OpenVerifiedCore())
        {
            if (licenseAdmission != null && !licenseAdmission()) throw new OperationCanceledException();
            if (!p.Start()) throw new InvalidOperationException("Core failed to start.");
            started = true;
        }
        int pid = p.Id;
        StreamReader errors = p.StandardError;
        StreamReader output = p.StandardOutput;
        if (captureStreams != null) captureStreams(p.StandardInput.BaseStream, output.BaseStream, errors.BaseStream);
        Task stderrTask = Task.Run(delegate {
            using (errors)
                ReadBoundedEvents(errors, delegate(string line) {
                    string ev = ParseCoreEvent(line, pid);
                    if (ev != null && status != null) status(p, ev);
                });
        });
        Task stdoutTask = Task.Run(delegate {
            using (output)
            {
                char[] buffer = new char[256];
                while (output.Read(buffer, 0, buffer.Length) > 0) { }
            }
        });
        CoreReaders.Add(p, Task.WhenAll(stderrTask, stdoutTask));

            if (licenseAdmission != null && !licenseAdmission()) throw new OperationCanceledException();
            byte[] bytes = Utf8.GetBytes(json + "\n");
            try { p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length); p.StandardInput.BaseStream.Flush(); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
        catch
        {
            if (started) ReapOfflineOrFailedCore(p);
            else p.Dispose();
            throw;
        }
        return p;
    }

    private static bool DrainCoreReaders(Process p, int timeoutMs)
    {
        Task readers;
        if (!CoreReaders.TryGetValue(p, out readers)) return false;
        try { return readers.Wait(timeoutMs); }
        catch (AggregateException) { return false; }
        finally
        {
            if (readers.IsCompleted)
            {
                CoreReaders.Remove(p);
                try { if (p.HasExited) p.StandardInput.Dispose(); } catch { }
            }
        }
    }

    // For a failed launch or an explicitly offline test only; never use this
    // to terminate another client or a privileged service helper.
    private static void ReapOfflineOrFailedCore(Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                try { p.StandardInput.Close(); } catch { }
                if (!p.WaitForExit(5000))
                {
                    p.Kill();
                    p.WaitForExit(5000);
                }
            }
            DrainCoreReaders(p, 5000);
        }
        catch { }
        finally { DisposeCoreProcess(p); }
    }

    private static void DisposeCoreProcess(Process p)
    {
        if (p == null) return;
        // The caller owns redirected streams once it obtains them. Closing
        // stdin also signals EOF if Windows is shutting down.
        try { p.StandardInput.Dispose(); } catch { }
        try { if (p.HasExited) p.StandardOutput.Dispose(); } catch { }
        try { if (p.HasExited) p.StandardError.Dispose(); } catch { }
        p.Dispose();
    }

    private static bool RequestStop(Process p)
    {
        if (p == null || p.HasExited) return false;
        try
        {
            byte[] bytes = Encoding.ASCII.GetBytes("STOP\n");
            p.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
            p.StandardInput.BaseStream.Flush();
            return true;
        }
        catch (Exception e)
        {
            if (!(e is IOException) && !(e is ObjectDisposedException) && !(e is InvalidOperationException)) throw;
            try { p.StandardInput.Close(); } catch { }
            return false;
        }
    }
}
