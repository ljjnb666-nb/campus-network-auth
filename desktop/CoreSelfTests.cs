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
    private static int SampleHandles(int cycle)
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        using (Process self = Process.GetCurrentProcess())
        {
            int count = self.HandleCount;
            Console.WriteLine("RESOURCE_SAMPLE cycle=" + cycle + " handles=" + count +
                " private_bytes=" + self.PrivateMemorySize64 + " threads=" + self.Threads.Count);
            return count;
        }
    }

    private static int ResourceTests()
    {
        try
        {
            ExtractCore();
            using (OpenVerifiedCore())
            {
                bool writeDenied = false, deleteDenied = false;
                try { using (var writer = new FileStream(corePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } }
                catch (IOException) { writeDenied = true; }
                catch (UnauthorizedAccessException) { writeDenied = true; }
                try { File.Move(corePath, corePath + ".moved"); }
                catch (IOException) { deleteDenied = true; }
                catch (UnauthorizedAccessException) { deleteDenied = true; }
                if (!deleteDenied) File.Move(corePath + ".moved", corePath);
                if (!writeDenied || !deleteDenied) return 1;
            }
            Console.WriteLine("CORE_INTEGRITY_HANDLE_PASS");
            const int warmup = 10, measured = 100, budget = 32;
            int baseline = SampleHandles(-warmup), warm = 0, high = 0, finalCount = 0;
            int completed = 0;
            for (int cycle = 0; cycle < warmup + measured; cycle++)
            {
                Process child = null;
                try
                {
                    bool probe = cycle % 3 == 0;
                    using (var accepted = new System.Threading.ManualResetEvent(false))
                    {
                        Stream input = null, output = null, errors = null;
                        child = LaunchCore(probe ? "--ephemeral-probe" : "--ephemeral-check",
                            "dummy-user", "dummy-pass", 1, delegate(Process sender, string value) {
                                if (value == "stop_accepted") accepted.Set();
                            }, delegate(Stream i, Stream o, Stream e) { input = i; output = o; errors = e; });
                        // Capture before readers start: fast check mode can exit before LaunchCore returns.
                        if (probe && (!RequestStop(child) || !accepted.WaitOne(5000))) return 1;
                        if (!child.WaitForExit(10000) || child.ExitCode != 0 || !DrainCoreReaders(child, 5000)) return 1;
                        Task leftover;
                        if (CoreReaders.TryGetValue(child, out leftover) || input.CanWrite || output.CanRead || errors.CanRead)
                        {
                            Console.WriteLine("RESOURCE_STREAM_OPEN cycle=" + cycle);
                            return 1;
                        }
                    }
                    completed++;
                }
                finally { if (child != null) ReapOfflineOrFailedCore(child); }
                int progress = cycle + 1 - warmup;
                if (progress == 0) { warm = SampleHandles(0); high = warm; }
                else if (progress > 0 && progress % 25 == 0)
                {
                    finalCount = SampleHandles(progress);
                    high = Math.Max(high, finalCount);
                }
            }
            Console.WriteLine("RESOURCE_CYCLES=" + completed + " HANDLE_BASELINE=" + baseline +
                " HANDLE_WARM=" + warm + " HANDLE_FINAL=" + finalCount + " HANDLE_HIGH=" + high);
            // Bound post-warmup handle growth, not initial CLR allocations.
            if (high - warm > budget)
            {
                Console.WriteLine("CORE_RESOURCE_HANDLE_GROWTH_FAIL budget=" + budget);
                return 1;
            }
            Console.WriteLine("CORE_RESOURCE_PASS");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("CORE_RESOURCE_FAIL " + e.GetType().Name); return 1; }
        finally { CleanupCore(); }
    }

    private static int LogicTests()
    {
        bool ok = CanConnect(ServiceControllerStatus.Stopped, 0)
            && !CanConnect(ServiceControllerStatus.Stopped, 1)
            && !CanConnect(ServiceControllerStatus.Running, 0)
            && !CanConnect(ServiceControllerStatus.StopPending, 0)
            && ServiceError(22).Contains("认证进程")
            && ServiceError(23).Contains("热点")
            && ServiceGuard(false, 0, true, ServiceControllerStatus.Running, true, true) == 21
            && ServiceGuard(true, 1, true, ServiceControllerStatus.Running, true, true) == 22
            && ServiceGuard(true, 0, false, ServiceControllerStatus.Stopped, false, false) == 23
            && ServiceGuard(true, 0, true, ServiceControllerStatus.StopPending, false, true) == 24
            && ServiceGuard(true, 0, true, ServiceControllerStatus.Running, false, true) == 24
            && ServiceGuard(true, 0, true, ServiceControllerStatus.Running, true, true) == 0
            && ServiceGuard(true, 0, true, ServiceControllerStatus.Stopped, false, false) == 0
            && ValidateAuthInput("a", "b", 1) == null
            && ValidateAuthInput(new string('a', 16), "b", 1) != null
            && ValidateAuthInput("a", new string('b', 128), 1) != null
            && ValidateAuthInput("a", "b", 0) != null
            && ValidateAuthInput("a", "b\0", 1) != null
            && OperationPermissionInvariants() && ServiceGateInvariants() && CleanupScopeInvariants() && ServicePathInvariants() && HandoffInvariants() && StateMachineInvariants() && CoreEventInvariants() && ServiceJournal.SelfTest() && BootSequenceInvariants() && ServiceIdentity.NativeLayoutIsValid() && ServiceIdentity.IsKnownPublisher("中数通信息有限公司", "")
            && ServiceIdentity.DescribeTrustFailure(unchecked((int)0x800B0101)) == "signature_certificate_time_invalid"
            && ServiceIdentity.DescribeTrustFailure(unchecked((int)0x800B010A)) == "signature_chain_untrusted"
            && ServiceIdentity.DescribeTrustFailure(unchecked((int)0x80096010)) == "signature_digest_mismatch"
            && ServiceIdentity.DescribeTrustFailure(null) == "signature_unavailable"
            && ReviewedServiceStopInvariants()
            && ClassifyDirectAdapter(null, OperationalStatus.Down) == DirectAdapterState.Idle
            && ClassifyDirectAdapter(null, OperationalStatus.Up) == DirectAdapterState.Active
            && ClassifyDirectAdapter(null, null) == DirectAdapterState.Unknown
            && ClassifyDirectAdapter(null, OperationalStatus.Dormant) == DirectAdapterState.Unknown
            && ClassifyDirectAdapter(2, OperationalStatus.Down) == DirectAdapterState.Active
            && HotspotStatusText(0, true, DirectAdapterState.Active) == "热点 0 台"
            && HotspotStatusText(null, true, DirectAdapterState.Active) == "热点状态未知"
            && HotspotStatusText(null, true, DirectAdapterState.Unknown) == "热点状态未知"
            && HotspotStatusText(null, true, DirectAdapterState.Idle) == "热点已关闭"
            && HotspotStatusText(null, false, DirectAdapterState.Idle) == "热点状态未知"
            && !ServiceIdentity.IsKnownPublisher("fake telecom", "CN=fake telecom");
        Console.WriteLine(ok ? "LOGIC_PASS" : "LOGIC_FAIL");
        return ok ? 0 : 1;
    }

    private static bool ReviewedServiceStopInvariants()
    {
        const string reviewed = "23B08C4C0CF6BEC198A6DF5C6CF86754BD64260207685F9595B42415B843F97F";
        const int certificateTime = unchecked((int)0x800B0101);
        return ServiceIdentity.IsReviewedLegacyStopDigest(certificateTime, reviewed) &&
            !ServiceIdentity.IsReviewedLegacyStopDigest(certificateTime, new string('0', 64)) &&
            !ServiceIdentity.IsReviewedLegacyStopDigest(unchecked((int)0x80096010), reviewed) &&
            !ServiceIdentity.IsReviewedLegacyStopDigest(unchecked((int)0x800B0109), reviewed) &&
            !ServiceIdentity.IsReviewedLegacyStopDigest(null, reviewed);
    }

    // 状态机不变量（7.2）：合法迁移被接受、非法迁移被拒绝；操作结果不改变连接状态；
    // 任何路径都不能"跳过认证直接变成已认证"；停止/登出后回到 Idle 而非保持已认证。
    private static bool ServicePathInvariants()
    {
        string reason;
        bool ok = ParseServiceImage("\"C:\\Program Files\\Vendor\\ESurfingSvr.exe\" -service", out reason)
            == @"C:\Program Files\Vendor\ESurfingSvr.exe" && reason == "resolved";
        ok &= ParseServiceImage(@"D:\Vendor\ESurfingSvr.exe -service", out reason)
            == @"D:\Vendor\ESurfingSvr.exe" && reason == "resolved";
        ok &= ParseServiceImage(@"C:\Program Files\Vendor\ESurfingSvr.exe -service", out reason) == null
            && reason == "unquoted_service_path";
        ok &= ParseServiceImage("\"C:\\Vendor\\ESurfingSvr.exe\"invalid", out reason) == null;
        ok &= ParseServiceImage(@"C:\Vendor\ESurfingSvr.exe.fake", out reason) == null;
        ok &= ParseServiceImage(@"ESurfingSvr.exe", out reason) == null;
        ok &= ParseServiceImage(@"\\server\share\ESurfingSvr.exe", out reason) == null;
        ok &= ParseServiceImage(@"C:\Vendor\Other.exe -arg ESurfingSvr.exe", out reason) == null;
        Console.WriteLine(ok ? "SERVICE_PATH_PASS" : "SERVICE_PATH_FAIL");
        return ok;
    }

    private static bool HandoffInvariants()
    {
        var c = ConnectionStates.HandoffIntent.Connect;
        var p = ConnectionStates.HandoffIntent.Prepare;
        var r = ConnectionStates.HandoffIntent.Restore;
        var running = ConnectionStates.ServiceState.Running;
        var stopped = ConnectionStates.ServiceState.Stopped;
        var absent = ConnectionStates.ServiceState.NotInstalled;
        var moving = ConnectionStates.ServiceState.Transitioning;
        var unknown = ConnectionStates.ServiceState.Unknown;
        bool ok = true;
        foreach (var intent in new[] { c, p, r })
        {
            ok &= ConnectionStates.DecideHandoff(intent, unknown, 0) == ConnectionStates.HandoffDecision.BlockUnknown;
            ok &= ConnectionStates.DecideHandoff(intent, running, -1) == ConnectionStates.HandoffDecision.BlockUnknown;
            ok &= ConnectionStates.DecideHandoff(intent, moving, 0) == ConnectionStates.HandoffDecision.WaitForService;
            ok &= ConnectionStates.DecideHandoff(intent, stopped, 1) == ConnectionStates.HandoffDecision.WaitForClient;
        }
        ok &= ConnectionStates.DecideHandoff(c, running, 1) == ConnectionStates.HandoffDecision.WaitForClient;
        ok &= ConnectionStates.DecideHandoff(c, running, 0) == ConnectionStates.HandoffDecision.NeedStopService;
        ok &= ConnectionStates.DecideHandoff(c, stopped, 0) == ConnectionStates.HandoffDecision.Ready;
        ok &= ConnectionStates.DecideHandoff(p, stopped, 0) == ConnectionStates.HandoffDecision.Ready;
        ok &= ConnectionStates.DecideHandoff(p, absent, 0) == ConnectionStates.HandoffDecision.Ready;
        ok &= ConnectionStates.DecideHandoff(r, running, 0) == ConnectionStates.HandoffDecision.LaunchClient;
        ok &= ConnectionStates.DecideHandoff(r, running, 1, true) == ConnectionStates.HandoffDecision.ExistingClient;
        ok &= ConnectionStates.DecideHandoff(r, running, 1, false) == ConnectionStates.HandoffDecision.WaitForClient;
        ok &= ConnectionStates.DecideHandoff(r, stopped, 0) == ConnectionStates.HandoffDecision.NeedStartService;
        var model = new ConnectionState();
        foreach (ConnectionStates.HandoffState phase in Enum.GetValues(typeof(ConnectionStates.HandoffState)))
        { model.SetHandoff(phase); ok &= model.Auth == ConnectionStates.AuthState.Idle && model.PillText != "认证失败"; }
        Console.WriteLine(ok ? "HANDOFF_PASS" : "HANDOFF_FAIL");
        return ok;
    }

    private static int SignatureTests(string signedPath)
    {
        // Read-only verification of an external signed fixture, never execute it.
        string dir = Path.Combine(Path.GetTempPath(), "ChezhiSignatureTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            if (!ServiceIdentity.NativeLayoutIsValid()) { Console.WriteLine("SIGNATURE_LAYOUT_FAIL"); return 1; }
            if (!ServiceIdentity.HasValidSignature(signedPath)) { Console.WriteLine("SIGNATURE_VALID_FIXTURE_FAIL"); return 1; }
            string damaged = Path.Combine(dir, "damaged.exe");
            File.Copy(signedPath, damaged);
            using (var fs = new FileStream(damaged, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                if (fs.Length < 128) return 1;
                fs.Position = 64;
                int original = fs.ReadByte();
                fs.Position = 64; fs.WriteByte((byte)(original ^ 1));
            }
            string unsigned = Path.Combine(dir, "unsigned.txt");
            File.WriteAllText(unsigned, "unsigned fixture");
            if (ServiceIdentity.HasValidSignature(damaged)) { Console.WriteLine("SIGNATURE_TAMPERED_ACCEPTED"); return 1; }
            if (ServiceIdentity.HasValidSignature(unsigned)) { Console.WriteLine("SIGNATURE_UNSIGNED_ACCEPTED"); return 1; }
            if (!ServiceIdentity.HasValidSignature(signedPath)) { Console.WriteLine("SIGNATURE_REPEAT_FAIL"); return 1; }
            Console.WriteLine("SIGNATURE_PASS");
            return 0;
        }
        catch { return 1; }
        finally { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
    }

    private static bool CoreEventInvariants()
    {
        string valid = "EPHEMERAL_EVENT {\"v\":1,\"pid\":42,\"event\":\"auth_ok\",\"code\":0,\"error\":\"unknown\"}";
        return ParseCoreEvent(valid, 42) == "auth_ok" && ParseCoreEvent(valid, 43) == null
            && ParseCoreEvent(valid.Replace("\"v\":1", "\"v\":2"), 42) == null
            && ParseCoreEvent(valid.Replace("unknown", "secret"), 42) == null
            && ParseCoreEvent(valid.Replace("auth_ok", "secret"), 42) == null
            && ParseCoreEvent(valid.Replace("auth_ok", "auth_retry_wait"), 42) == null
            && ParseCoreEvent(valid.Replace("auth_ok", "auth_retry_wait").Replace("\"code\":0", "\"code\":3"), 42) == "auth_retry_wait:3"
            && ParseCoreEvent(valid.Replace("auth_ok", "auth_retry_wait").Replace("\"code\":0", "\"code\":36"), 42) == null
            && ParseCoreEvent(valid.Replace("\"code\":0", "\"code\":\"0\""), 42) == null
            && ParseCoreEvent(valid + new string('x', 512), 42) == null
            && ParseCoreEvent("EPHEMERAL_AUTH_OK", 42) == null && BoundedReaderInvariants();
    }

    private static bool BoundedReaderInvariants()
    {
        var lines = new List<string>();
        using (var reader = new StringReader(new string('x', 65536) + "\nvalid\r\npartial"))
            ReadBoundedEvents(reader, lines.Add);
        return lines.Count == 1 && lines[0] == "valid";
    }

    private static bool StateMachineInvariants()
    {
        var m = new ConnectionState();
        bool ok = true;

        // 正常链路：Idle → Authenticating → Authenticated → LoggingOut → Idle
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticating, "connect");
        ok &= m.Auth == ConnectionStates.AuthState.Authenticating;
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticated, "auth_ok");
        ok &= m.PillText == "已认证";
        ok &= m.TrySetAuth(ConnectionStates.AuthState.LoggingOut, "stop_accepted");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Idle, "exited");
        ok &= m.PillText == "未连接";

        // 非法迁移：Idle 不能直接跳到"已认证"（未认证不得显示已连接）
        ok &= !m.TrySetAuth(ConnectionStates.AuthState.Authenticated, "short-circuit");
        ok &= m.Auth == ConnectionStates.AuthState.Idle;
        // 已认证态不能"不经停止直接回等待网络"（须先停止/失败）
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticating, "retry") && m.TrySetAuth(ConnectionStates.AuthState.Authenticated, "ok");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.WaitingForNetwork, "network-lost");
        ok &= !m.TrySetAuth(ConnectionStates.AuthState.RetryScheduled, "invalid-direct-retry");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticated, "auth-after-wait");

        // 失败链路：Authenticating → Failed →（重新认证）Authenticating
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Failed, "auth_failed");
        ok &= m.PillText == "认证失败";
        m.Failure = ConnectionStates.FailureKind.Network;
        ok &= m.PillText == "网络异常";
        m.Failure = ConnectionStates.FailureKind.Runtime;
        ok &= m.PillText == "运行中断";
        m.Failure = ConnectionStates.FailureKind.Authentication;
        ok &= m.TrySetAuth(ConnectionStates.AuthState.Authenticating, "manual-retry");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.WaitingForNetwork, "wait");
        ok &= m.TrySetAuth(ConnectionStates.AuthState.AuthenticatedBySession, "online");
        m.SetNetwork(ConnectionStates.NetworkState.InternetAvailable);
        ok &= m.PillText == "已联网";
        m.SetNetwork(ConnectionStates.NetworkState.Unknown);
        ok &= m.PillText == "网络待确认";

        // 操作结果不变量：保存/删除/服务切换成功不得改变连接状态
        ConnectionStates.AuthState before = m.Auth;
        m.RecordOperation(ConnectionStates.OpResult.Success, "save-credentials");
        m.RecordOperation(ConnectionStates.OpResult.Success, "forget-credentials");
        m.RecordOperation(ConnectionStates.OpResult.Warning, "service-transition");
        ok &= m.Auth == before;

        // 非法迁移必须被记录（供诊断）
        ok &= m.RejectedTransitions.Count >= 2;
        return ok;
    }

    private static int ObserveTests()
    {
        try
        {
            Console.WriteLine("ServiceInstalled=" + ServiceInstalled());
            Console.WriteLine("ServiceIdentity=" + IsExpectedService());
            Console.WriteLine("OtherClients=" + ClientCount());
            var direct = DirectAdaptersState();
            Console.WriteLine("DirectIdle=" + (direct == DirectAdapterState.Idle));
            Console.WriteLine("DirectState=" + direct);
            Console.WriteLine("ConnectAllowed=" + (CheckBeforeConnect() == null));
            return 0;
        }
        catch (Exception e) { Console.WriteLine("OBSERVE_ERROR " + e.GetType().Name); return 1; }
    }

    private static SavedCredential DummyCredential(string fixtureDirectory)
    {
        // Derive non-secret test data from this test's unique temporary directory.
        // Reproduce the same sample across the offline child process and UI reload.
        string sample = Path.GetFileName(Path.GetFullPath(fixtureDirectory));
        if (string.IsNullOrEmpty(sample)) throw new ArgumentException("Missing fixture directory");
        string sampleText = string.Format("synthetic:{0}:\"\\中文", sample);
        return new SavedCredential { Username = "测试12", Password = sampleText, Channel = 3 };
    }

    private static bool SameCredential(SavedCredential a, SavedCredential b)
    {
        return a != null && b != null && a.Username == b.Username && a.Password == b.Password && a.Channel == b.Channel;
    }

    private static int CredentialReadTest(string dir)
    {
        try { return SameCredential(new CredentialStore(dir).Load(), DummyCredential(dir)) ? 0 : 1; }
        catch { return 1; }
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length) return false;
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) j++;
            if (j == needle.Length) return true;
        }
        return false;
    }

    private static int CredentialTests()
    {
        string dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "ChezhiCredTest-" + Guid.NewGuid().ToString("N"));
        var store = new CredentialStore(dir);
        try
        {
            SavedCredential value = DummyCredential(dir);
            store.Save(value);
            byte[] bytes = File.ReadAllBytes(store.FilePath);
            if (ContainsBytes(bytes, Encoding.UTF8.GetBytes(value.Username)) ||
                ContainsBytes(bytes, Encoding.UTF8.GetBytes(value.Password)) ||
                ContainsBytes(bytes, Encoding.Unicode.GetBytes(value.Username)) ||
                ContainsBytes(bytes, Encoding.Unicode.GetBytes(value.Password)) ||
                !SameCredential(store.Load(), value)) return 1;
            var start = new ProcessStartInfo {
                FileName = Application.ExecutablePath,
                Arguments = "--self-test-credential-read \"" + dir + "\"",
                UseShellExecute = false, CreateNoWindow = true
            };
            using (var child = Process.Start(start))
            {
                if (child == null || !child.WaitForExit(10000) || child.ExitCode != 0) return 1;
            }
            value.Password = "another-dummy-password";
            store.Save(value);
            if (!SameCredential(store.Load(), value)) return 1;
            using (var heldLease = new FileStream(store.LeasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                bool busy = false;
                try { store.Load(); } catch (CredentialStoreBusyException) { busy = true; }
                if (!busy) return 1;
            }
            if (!SameCredential(store.Load(), value)) return 1;
            byte[] invalid = Encoding.ASCII.GetBytes("UNKNOWN-RECORD");
            File.WriteAllBytes(store.FilePath, invalid);
            bool refused = false;
            try { store.Save(value); } catch { refused = true; }
            if (!refused || !File.ReadAllBytes(store.FilePath).SequenceEqual(invalid)) return 1;
            refused = false;
            try { store.Forget(); } catch (InvalidDataException) { refused = true; }
            if (!refused || !File.ReadAllBytes(store.FilePath).SequenceEqual(invalid)) return 1;
            File.WriteAllBytes(store.FilePath, Encoding.ASCII.GetBytes("CZT1"));
            store.Forget();
            if (store.Load() != null) return 1;
            File.WriteAllBytes(store.FilePath, new byte[65537]);
            refused = false;
            try { store.Load(); } catch (InvalidDataException) { refused = true; }
            if (!refused || new FileInfo(store.FilePath).Length != 65537) return 1;
            using (var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                refused = false;
                try { store.Load(); } catch (IOException) { refused = true; }
                if (!refused) return 1;
            }
            File.Delete(store.FilePath);
            if (store.Load() != null) return 1;
            // Derive the deliberately invalid value from the existing offline
            // fixture, never from a real credential.
            value.Password = DummyCredential(dir).Password + '\0';
            refused = false;
            try { store.Save(value); } catch (InvalidDataException) { refused = true; }
            if (!refused || File.Exists(store.FilePath)) return 1;
            Console.WriteLine("CREDENTIAL_BOUNDED_READ_PASS");
            Console.WriteLine("CREDENTIALS_PASS");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("CREDENTIALS_ERROR " + e.GetType().Name); return 1; }
        finally
        {
            try { if (File.Exists(store.FilePath)) File.Delete(store.FilePath); } catch { }
            try { File.Delete(store.LeasePath); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, false); } catch { }
        }
    }

#if CHEZHI_LICENSED && CHEZHI_LICENSED_TEST
    // Negative-only fixture: no trusted DLL, card, CNG, service or network
    // calls. Never built into the production-shaped candidate.
    private static int LicensedBoundaryTests()
    {
        string dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "ChezhiLicenseUi-" + Guid.NewGuid().ToString("N"));
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // Each independent prepare boundary must deny before SCM/WMI.
            // This fixture must never exercise restore or real service mutation.
            if (ChangeService(true) != 28 || ChangeServiceUnderGate(true) != 28) return 1;
            bool denied = false;
            try { LaunchCore("--ephemeral-auth", "dummy-user", "dummy-pass", 1, null); }
            catch (InvalidOperationException ex) { denied = ex.Message == LicenseRequiredMessage; }
            if (!denied || corePath != null) return 1;
            using (var window = new MainWindow(dir, true))
            {
#if CHEZHI_DESKTOP_HANDOFF
                if (!window.CheckUpdateAdmissionForTest()) return 1;
#if CHEZHI_UPDATE_NATIVE_PROBE
                if (!window.CheckNativeCoreUpdateRefusalForTest()) return 1;
#endif
#endif
                window.Show(); Application.DoEvents();
                if (!window.CheckLicensedBoundaryForTest()) return 1;
                window.Dispose();
                if (!window.CheckDisposedResourcesForTest()) return 1;
            }
            return 0;
        }
        catch { return 1; }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
#endif

#if CHEZHI_LICENSED && CHEZHI_LICENSE_UI_TEST
#if NATIVE_CORE_UPGRADE_FIXTURE
    internal static int RunInstalledUpdateWindowFixture(string root, Func<Form, int> receipt)
    {
        Guid id = Guid.Parse(File.ReadAllText(Path.Combine(root, "profile-id.txt")));
        string credentials = Path.Combine(root, "campus-credentials-fixture");
        using (var window = new MainWindow(credentials, true, licenseFixture: id))
        {
            int result = 32;
            window.Shown += async delegate {
                try
                {
                    if (await window.CheckInstalledUpdateWindowFixture())
                        result = receipt(window);
                }
                catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
                finally { Application.ExitThread(); }
            };
            Application.Run(window);
            window.Dispose();
            return window.CheckDisposedResourcesForTest() && corePath == null ? result : 32;
        }
    }
#endif

    internal static async Task CheckOnlineMainWindowFixture(Guid id, string card, string offlineMode)
    {
        string dir = Path.Combine(Path.GetTempPath(), "ChezhiOnlineMainWindow-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var window = new MainWindow(dir, true, skipStartupAutoConnect: true, licenseFixture: id))
            {
                window.Show();
                await window.CheckOnlineLicenseForTest(card);
#if CHEZHI_LOCAL_PORTABLE_V1
                window.CheckLocalPortableVersionForTest();
#endif
                window.Dispose();
                if (!window.CheckDisposedResourcesForTest() || corePath != null)
                    throw new InvalidOperationException("Online main-window fixture cleanup failed.");
            }
            using (var reopened = new MainWindow(dir, true, skipStartupAutoConnect: true, licenseFixture: id))
            {
                reopened.Show();
                File.WriteAllText(offlineMode, "unavailable");
                try { await reopened.CheckSavedStartupWithoutNetworkForTest(); }
                finally { File.Delete(offlineMode); }
                // Preserve the same window and its native transport backoff.
                await Task.Delay(5100);
                await reopened.CheckSavedStartupAutomaticRecoveryForTest();
                await reopened.CheckSavedStartupAuthorizationForTest();
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
#endif

    private static int UiTests()
    {
        // DoEvents alone can restore a plain SynchronizationContext between
        // windows. Run async continuations and WinForms timers on the UI thread.
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        int result = 1;
        EventHandler run = null;
        run = delegate {
            Application.Idle -= run;
            try { result = RunUiTests(); }
            finally { Application.ExitThread(); }
        };
        Application.Idle += run;
        Application.Run();
        return result;
    }

    private static int RunUiTests()
    {
        string dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "ChezhiUiTest-" + Guid.NewGuid().ToString("N"));
        var store = new CredentialStore(dir);
        try
        {
            using (var first = new MainWindow(dir, true))
            {
                first.Show(); Application.DoEvents();
                if (!first.CheckAdaptiveLayoutForTest()) return 1;
                first.ShowPreferences(); // Offline layout check only; never persist preferences.
                if (!first.CheckNetworkMetricsForTest()) return 1;
                using (var recovery = new MainWindow(dir, true))
                {
                    recovery.Show(); Application.DoEvents();
                    if (!recovery.CheckRecoveryProjection()) return 1;
                }
                if (!first.CheckHandoffCancellationForTest()) return 1;
                if (!first.CheckOperationProjectionForTest()) return 1;
                if (!first.CheckCredentialSaveOrderingForTest()) return 1;
                if (!first.CheckTrayAndSaveForTest()) return 1;
            }
            using (var second = new MainWindow(dir, true))
            {
                second.Show(); Application.DoEvents();
                if (!second.CheckCredentialReloadForTest()) return 1;
            }
            // P10/A06：崩溃注入——核心崩溃钩子模式下验证"有界自动恢复"被正确调度
            using (var third = new MainWindow(dir, true))
            {
                third.Show(); Application.DoEvents();
                if (!third.CheckAutoRetryForTest()) return 1;
            }
            using (var fourth = new MainWindow(dir, true))
            {
                fourth.Show(); Application.DoEvents();
                if (!fourth.CheckCoreEventLifecycleForTest()) return 1;
            }
            using (var fifth = new MainWindow(dir, true))
            {
                fifth.Show(); Application.DoEvents();
                if (!fifth.CheckServiceRecoveryForTest(dir)) return 1;
            }
            // Repeated direct Dispose must clean resources even without FormClosed.
            for (int i = 0; i < 5; i++)
            {
                var window = new MainWindow(dir, true);
                window.Show(); Application.DoEvents();
                window.Dispose();
                if (!window.CheckDisposedResourcesForTest()) return 1;
                window.Dispose();
            }
            Console.WriteLine("UI_DISPOSE_PASS");
            Console.WriteLine("UI_TRAY_PASS");
            return 0;
        }
        catch (Exception e) { Console.WriteLine("UI_TEST_ERROR " + e.GetType().Name); return 1; }
        finally
        {
            CleanupCore(); // 崩溃注入测试释放过核心，统一清理
            try { if (File.Exists(store.FilePath)) File.Delete(store.FilePath); } catch { }
            try { File.Delete(store.LeasePath); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, false); } catch { }
        }
    }

    private static int ApplicationLifecycleTests(bool uiStress = false)
    {
        string dir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), (uiStress ? "ChezhiUiStress-" : "ChezhiAppLifecycle-") + Guid.NewGuid().ToString("N"));
        int result = 1;
        try
        {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            Control.CheckForIllegalCrossThreadCalls = true;
            using (var window = new MainWindow(dir, true))
            {
                window.Shown += async delegate {
                    try
                    {
                        // A dedicated, real WinForms message loop owns all UI continuations.
                        if (!(System.Threading.SynchronizationContext.Current is WindowsFormsSynchronizationContext))
                            throw new InvalidOperationException("Missing WinForms synchronization context.");
                        bool ok = uiStress ? await window.CheckUiStressForTestAsync() : await window.CheckRepeatedApplicationLifecycleForTestAsync();
                        result = ok ? 0 : 1;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("APP_LIFECYCLE_ERROR " + ex.GetType().Name + "\n" + ex.StackTrace);
                    }
                    finally { Application.ExitThread(); }
                };
                Application.Run(window);
            }
            return result;
        }
        catch (Exception ex) { Console.WriteLine("APP_LIFECYCLE_HOST_ERROR " + ex.GetType().Name + "\n" + ex.StackTrace); return 1; }
        finally
        {
            CleanupCore();
            try { File.Delete(new CredentialStore(dir).LeasePath); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, false); } catch { }
        }
    }

    internal static int StubTestChild()
    {
        // Process.StandardInput may have written a UTF-8 preamble before
        // RequestStop writes the ASCII command directly to BaseStream.
        using (var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, true))
        {
            string line;
            while ((line=input.ReadLine())!=null) if (line=="STOP") return 0;
            return 1;
        }
    }

    private static int NativeNetTests()
    {
        try
        {
            ExtractCore();
            using (var child = new Process { StartInfo = new ProcessStartInfo {
                FileName = corePath, Arguments = "--self-test-net-resources", WorkingDirectory = tempDir,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true } })
            {
                bool started = false;
                try
                {
                    using (OpenVerifiedCore()) { started = child.Start(); }
                    if (!started) return 1;
                    var output = child.StandardOutput.ReadToEndAsync();
                    var errors = child.StandardError.ReadToEndAsync();
                    if (!child.WaitForExit(10000) || !Task.WaitAll(new Task[] { output, errors }, 5000)) return 1;
                    bool ok = child.ExitCode == 0 && errors.Result.Contains("NATIVE_NET_RESOURCE_PASS");
                    Console.WriteLine(ok ? "NATIVE_NET_RESOURCE_PASS" : "NATIVE_NET_RESOURCE_FAIL exit=" + child.ExitCode);
                    return ok ? 0 : 1;
                }
                finally
                {
                    if (started && !child.HasExited) { child.Kill(); child.WaitForExit(5000); }
                }
            }
        }
        catch (Exception ex) { Console.WriteLine("NATIVE_NET_RESOURCE_ERROR " + ex.GetType().Name); return 1; }
        finally { CleanupCore(); }
    }

    private static int NativeInputTests()
    {
        // Raw bytes exercise the native parser, bypassing GUI validation.
        // Every child is explicitly --ephemeral-check, never network auth.
        try
        {
            ExtractCore();
            string valid = new JavaScriptSerializer().Serialize(new { username = "dummy-user", password = "dummy-pass", channel = 1 });
            var cases = new List<KeyValuePair<byte[], bool>>();
            Action<string, bool> add = (value, ok) => cases.Add(new KeyValuePair<byte[], bool>(Utf8.GetBytes(value), ok));
            add(valid + "\n", true);
            add(valid + " \t\r\n", true);
            add(valid + " {}\n", false);
            add(valid.TrimEnd('}') + ",\"username\":\"duplicate\"}\n", false);
            add(valid.TrimEnd('}') + ",\"extra\":0}\n", false);
            add(valid.Replace("\"username\"", "\"Username\"") + "\n", false);
            add(valid.Replace("dummy-pass", "dummy-pass\\u0000suffix") + "\n", false);
            add(valid.Replace("dummy-pass", "dummy-pass\\\\u0000") + "\n", true);
            add(valid.Replace("dummy-pass", "dummy-pass\0suffix") + "\n", false);
            add(valid.Replace("dummy-pass", "dummy-pass\t") + "\n", false);
            add(valid.Replace("dummy-pass", "dummy-pass\\q") + "\n", false);
            add(valid.Replace("dummy-user", "测试12") + "\n", true);
            add(valid.Replace("dummy-user", new string('a', 16)) + "\n", false);
            add(valid.Replace("dummy-pass", new string('b', 128)) + "\n", false);
            add(valid.Replace("\"channel\":1", "\"channel\":1.5") + "\n", false);
            add(valid.Replace("\"channel\":1", "\"channel\":6") + "\n", false);
            add(valid, false);
            add(valid + new string(' ', 4096) + "\n", false);
            byte[] invalidUtf8 = Utf8.GetBytes(valid + "\n");
            int offset = Array.IndexOf(invalidUtf8, (byte)'d');
            invalidUtf8[offset] = 0xff;
            cases.Add(new KeyValuePair<byte[], bool>(invalidUtf8, false));
            int index = 0;
            foreach (var fixture in cases)
            {
                using (var child = new Process { StartInfo = new ProcessStartInfo {
                    FileName = corePath, Arguments = "--ephemeral-check", WorkingDirectory = tempDir,
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true } })
                {
                    bool started = false;
                    try
                    {
                        using (OpenVerifiedCore()) { started = child.Start(); }
                        if (!started) return 1;
                        var output = child.StandardOutput.ReadToEndAsync();
                        var errors = child.StandardError.ReadToEndAsync();
                        try { child.StandardInput.BaseStream.Write(fixture.Key, 0, fixture.Key.Length); }
                        catch (IOException) { } // an invalid frame may be rejected before the write completes
                        try { child.StandardInput.Close(); } catch (IOException) { }
                        if (!child.WaitForExit(10000) || !Task.WaitAll(new Task[] { output, errors }, 5000)) return 1;
                        if (child.ExitCode != (fixture.Value ? 0 : 1) ||
                            (errors.Result.Contains("EPHEMERAL_CONFIG_OK") != fixture.Value) ||
                            output.Result.Contains("dummy-pass") || errors.Result.Contains("dummy-pass"))
                        {
                            Console.WriteLine("NATIVE_INPUT_FAIL case=" + index + " exit=" + child.ExitCode + " expected_valid=" + fixture.Value);
                            return 1;
                        }
                    }
                    finally
                    {
                        if (started && !child.HasExited) { child.Kill(); child.WaitForExit(5000); }
                    }
                }
                index++;
            }
            Console.WriteLine("NATIVE_INPUT_PASS cases=" + index);
            return 0;
        }
        catch (Exception ex) { Console.WriteLine("NATIVE_INPUT_ERROR " + ex.GetType().Name); return 1; }
        finally { CleanupCore(); }
    }

    private static int CoreTest(bool stop)
    {
        Process p = null;
        try
        {
            ExtractCore();
            var accepted = new System.Threading.ManualResetEvent(false);
            // 结构化事件（协议 v1）端到端断言：probe 模式必须至少收到一行 EPHEMERAL_EVENT
            var sawEvent = new System.Threading.ManualResetEvent(false);
            p = LaunchCore(stop ? "--ephemeral-probe" : "--ephemeral-check", "dummy-user", "dummy-pass", 1,
                delegate(Process sender, string value)
                {
                    if (value == "stop_accepted") { accepted.Set(); sawEvent.Set(); }
                });
            bool ok;
            if (stop)
            {
                System.Threading.Thread.Sleep(500);
                ok = !p.HasExited && RequestStop(p) && accepted.WaitOne(5000) && sawEvent.WaitOne(5000) && p.WaitForExit(5000) && p.ExitCode == 0;
            }
            else ok = p.WaitForExit(10000) && p.ExitCode == 0;
            Console.WriteLine(ok ? (stop ? "STOP_PASS" : "CORE_PASS") : "CORE_FAIL");
            return ok ? 0 : 1;
        }
        catch (Exception e) { Console.WriteLine("CORE_ERROR " + e.GetType().Name); return 1; }
        finally
        {
            if (p != null) ReapOfflineOrFailedCore(p);
            CleanupCore();
        }
    }
}
