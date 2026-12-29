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
    private static int ClientCount() { bool visible; return ReadClients(out visible); }

    private static int ReadClients(out bool visible)
    {
        visible = false;
        // At handoff no live owned core is permitted; count even stale extracted cores.
        Process[] matches = Process.GetProcessesByName("ESurfingClient");
        try
        {
            int count = 0;
            foreach (Process process in matches)
            {
                try { if (process.HasExited) continue; } catch { count++; continue; }
                count++;
                // The window alone is not proof of official identity.
                try
                {
                    if (process.MainWindowHandle != IntPtr.Zero &&
                        ServiceIdentity.VerifyExpectedService(process.MainModule.FileName)) visible = true;
                }
                catch { }
            }
            return count;
        }
        finally { foreach (Process process in matches) process.Dispose(); }
    }

    private static bool CanConnect(ServiceControllerStatus service, int count)
    { return service == ServiceControllerStatus.Stopped && count == 0; }

    private sealed class HandoffObservation
    {
        internal readonly ConnectionStates.ServiceState Service;
        internal readonly int Clients;
        internal readonly bool VisibleClient;
        internal HandoffObservation(ConnectionStates.ServiceState service, int clients, bool visible = false) { Service = service; Clients = clients; VisibleClient = visible; }
        internal ConnectionStates.HandoffDecision Decide(ConnectionStates.HandoffIntent intent)
        { return ConnectionStates.DecideHandoff(intent, Service, Clients, VisibleClient); }
    }
    private static ConnectionStates.ServiceState MapServiceState(string value)
    {
        switch (value)
        {
            case "Running": return ConnectionStates.ServiceState.Running;
            case "Stopped": return ConnectionStates.ServiceState.Stopped;
            case "NotInstalled": return ConnectionStates.ServiceState.NotInstalled;
            case "StartPending": case "StopPending": case "PausePending": case "ContinuePending":
                return ConnectionStates.ServiceState.Transitioning;
            default: return ConnectionStates.ServiceState.Unknown;
        }
    }
    private static HandoffObservation ObserveHandoff()
    {
        try { bool visible; int count = ReadClients(out visible); return new HandoffObservation(MapServiceState(CurrentServiceState()), count, visible); }
        catch { return new HandoffObservation(ConnectionStates.ServiceState.Unknown, -1); }
    }
    private static string HandoffMessage(ConnectionStates.HandoffDecision decision)
    {
        switch (decision)
        {
            case ConnectionStates.HandoffDecision.WaitForClient: return "仍检测到天翼或旧认证进程。请在客户端断开并退出；程序不会强制结束进程。";
            case ConnectionStates.HandoffDecision.WaitForService: return "天翼服务正在切换，请等待系统完成后重试。";
            case ConnectionStates.HandoffDecision.NeedStopService:
#if CHEZHI_LICENSED
                return "天翼后台服务仍在运行。点「立即连接」可在管理员确认后停止服务并继续连接。";
#else
                return "天翼客户端已退出，后台服务仍运行。请授权准备连接。";
#endif
            case ConnectionStates.HandoffDecision.NeedStartService: return "天翼服务已停止，需要授权恢复。";
            case ConnectionStates.HandoffDecision.ExistingClient: return "检测到现有天翼或同名认证进程；未重复启动，请检查天翼窗口或托盘。";
            default: return "暂时无法确认天翼服务或进程状态，未执行切换。";
        }
    }
    private static string CheckBeforeConnect()
    {
        var decision = ObserveHandoff().Decide(ConnectionStates.HandoffIntent.Connect);
        return decision == ConnectionStates.HandoffDecision.Ready ? null : HandoffMessage(decision);
    }

    private static void QueryService(out int count, out string path)
    {
        count = 0;
        path = null;
        using (var query = new ManagementObjectSearcher("SELECT PathName FROM Win32_Service WHERE Name='ESurfingSvr'"))
        {
            query.Options.Timeout = TimeSpan.FromSeconds(5); // WMI 冷启动可达数秒, 不设限会卡 UI 线程
            using (ManagementObjectCollection rows = query.Get())
            {
                foreach (ManagementObject row in rows)
                    using (row) { count++; path = Convert.ToString(row["PathName"]); }
            }
        }
    }

    private static bool ServiceInstalled()
    {
        int count;
        string path;
        QueryService(out count, out path);
        return count > 0;
    }

    // 服务事务记录用：当前服务状态快照（读不到=unknown）
    private static string CurrentServiceState()
    {
        try
        {
            using (var service = new ServiceController(ServiceName))
            {
                service.Refresh();
                return service.Status.ToString();
            }
        }
        catch { try { if (!ServiceInstalled()) return "NotInstalled"; } catch { } return "unknown"; }
    }

    // Resolve the executable token without silently truncating a service path
    // at the first space. Privileged actions must reject ambiguous unquoted
    // paths rather than assume Windows would launch the intended executable.
    private static string ParseServiceImage(string command, out string reason)
    {
        reason = "path_unresolved";
        if (String.IsNullOrWhiteSpace(command)) return null;
        string raw = Environment.ExpandEnvironmentVariables(command.Trim());
        string path;
        if (raw[0] == '"')
        {
            int end = raw.IndexOf('"', 1);
            if (end <= 1 || (end + 1 < raw.Length && !Char.IsWhiteSpace(raw[end + 1]))) return null;
            path = raw.Substring(1, end - 1);
        }
        else
        {
            int end = raw.IndexOf("ESurfingSvr.exe", StringComparison.OrdinalIgnoreCase);
            if (end < 0) return null;
            end += "ESurfingSvr.exe".Length;
            if (end < raw.Length && !Char.IsWhiteSpace(raw[end])) return null;
            path = raw.Substring(0, end);
            if (path.Any(Char.IsWhiteSpace))
            {
                reason = "unquoted_service_path";
                return null;
            }
        }
        // Absolute local drive paths only: no relative, UNC or device paths.
        if (path.Length < 4 || !Char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.IndexOfAny(new[] { '"', '\r', '\n', '\0', '%' }) >= 0) return null;
        try
        {
            path = Path.GetFullPath(path);
            if (!String.Equals(Path.GetFileName(path), "ESurfingSvr.exe", StringComparison.OrdinalIgnoreCase)) return null;
        }
        catch { return null; }
        reason = "resolved";
        return path;
    }

    private static string ServiceExePath(out string reason)
    {
        int count;
        string path;
        QueryService(out count, out path);
        reason = count == 0 ? "service_missing" : "path_unresolved";
        return count == 1 ? ParseServiceImage(path, out reason) : null;
    }

    private static string ServiceExePath()
    {
        string reason;
        return ServiceExePath(out reason);
    }

    private static string ServiceVerificationReason()
    {
        try
        {
            string reason;
            string path = ServiceExePath(out reason);
            return path == null ? reason : ServiceIdentity.VerificationReason(path);
        }
        catch { return "path_unresolved"; }
    }

    private static bool IsExpectedService()
    {
        // A14：文件名匹配 + Authenticode 签名链验证 + 签名者厂商核对（电信系）。
        // 任一不满足即身份不符，提权子进程 fail-closed（guard 21 拒绝操作）。
        string path = ServiceExePath();
        return path != null && ServiceIdentity.VerifyExpectedService(path);
    }

    // 优先从天翼服务所在目录找原客户端 (用户可能装在任意位置), 再兜底官方默认路径
    private static string FindOfficialClient()
    {
        try
        {
            string serviceExe = ServiceExePath();
            if (serviceExe != null)
            {
                string candidate = Path.Combine(Path.GetDirectoryName(serviceExe), "ESurfingClient.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return File.Exists(OfficialExe) ? OfficialExe : null;
    }

    private enum DirectAdapterState { Idle, Active, Unknown }

    private static string HotspotStatusText(uint? clients, bool upstreamOff, DirectAdapterState direct)
    {
        if (clients.HasValue) return "热点 " + clients.Value + " 台";
        return upstreamOff && direct == DirectAdapterState.Idle ? "热点已关闭" : "热点状态未知";
    }

    private static DirectAdapterState DirectAdaptersState()
    {
        try
        {
            NetworkInterface[] interfaces = null;
            var overall = DirectAdapterState.Idle;
            using (var query = new ManagementObjectSearcher("SELECT Name, InterfaceIndex, NetConnectionStatus FROM Win32_NetworkAdapter WHERE Name LIKE '%Wi-Fi Direct%'"))
            {
                query.Options.Timeout = TimeSpan.FromSeconds(5);
                using (ManagementObjectCollection rows = query.Get())
                {
                    foreach (ManagementObject row in rows)
                    using (row)
                    {
                        int? legacy = row["NetConnectionStatus"] == null ? (int?)null : Convert.ToInt32(row["NetConnectionStatus"]);
                        OperationalStatus? current = null;
                        if (!legacy.HasValue && row["InterfaceIndex"] != null)
                        {
                            if (interfaces == null) interfaces = NetworkInterface.GetAllNetworkInterfaces();
                            current = MatchingDirectAdapterStatus(interfaces, Convert.ToInt32(row["InterfaceIndex"]), row["Name"] as string);
                        }
                        var state = ClassifyDirectAdapter(legacy, current);
                        if (state == DirectAdapterState.Active) return state;
                        if (state == DirectAdapterState.Unknown) overall = state;
                    }
                }
            }
            return overall;
        }
        catch { return DirectAdapterState.Unknown; }
    }

    private static OperationalStatus? MatchingDirectAdapterStatus(NetworkInterface[] interfaces, int index, string description)
    {
        if (index <= 0 || String.IsNullOrEmpty(description)) return null;
        OperationalStatus? result = null;
        foreach (var adapter in interfaces)
        {
            if (!String.Equals(adapter.Description, description, StringComparison.OrdinalIgnoreCase)) continue;
            var properties = adapter.GetIPProperties();
            var ipv4 = properties.GetIPv4Properties();
            var ipv6 = properties.GetIPv6Properties();
            if ((ipv4 == null || ipv4.Index != index) && (ipv6 == null || ipv6.Index != index)) continue;
            if (result.HasValue) return null;
            result = adapter.OperationalStatus;
        }
        return result;
    }

    private static DirectAdapterState ClassifyDirectAdapter(int? legacy, OperationalStatus? current)
    {
        switch (legacy)
        {
            case 0: case 4: case 5: case 6: case 7: return DirectAdapterState.Idle;
            case 1: case 2: case 3: case 8: case 9: case 10: case 11: case 12: return DirectAdapterState.Active;
            case null:
                if (current == OperationalStatus.Down || current == OperationalStatus.NotPresent) return DirectAdapterState.Idle;
                if (current == OperationalStatus.Up) return DirectAdapterState.Active;
                break;
        }
        return DirectAdapterState.Unknown;
    }

    private static int ServiceGuard(bool identityOk, int clients, bool directIdle, ServiceControllerStatus state, bool canStop, bool prepare)
    {
        if (!identityOk) return 21;
        if (clients != 0) return 22;
        if (!directIdle) return 23;
        if (prepare && state == ServiceControllerStatus.Stopped) return 0;
        if (!prepare && state == ServiceControllerStatus.Running) return 0;
        if (prepare && (state != ServiceControllerStatus.Running || !canStop)) return 24;
        if (!prepare && state != ServiceControllerStatus.Stopped) return 24;
        return 0;
    }

    // Only invoked in an explicitly elevated child after the user clicks a service action.
    // Fail closed if the original service identity, other client processes, or Wi-Fi Direct state cannot be checked.
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size, out UIntPtr bytesRead);

    // KUSER_SHARED_DATA.BootId is a loader-incremented sequence, NOT the
    // BCD BootIdentifier GUID. The Windows 10+ user-mode mapping is read-only.
    // ReadProcessMemory avoids an unsafe pointer dereference if the layout is unavailable.
    // https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddk/ns-ntddk-kuser_shared_data
    // https://geoffchappell.com/studies/windows/km/ntoskrnl/inc/api/ntexapi_x/kuser_shared_data/index.htm
    private static long ReadBootSequence()
    {
        try
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || Environment.OSVersion.Version.Major != 10) return 0;
            using (Process self = Process.GetCurrentProcess())
            {
                byte[] buffer = new byte[4];
                UIntPtr read;
                if (!ReadProcessMemory(self.Handle, new IntPtr(0x7ffe02c4), buffer, new UIntPtr(4U), out read) ||
                    read.ToUInt64() != 4) return 0;
                return BitConverter.ToUInt32(buffer, 0);
            }
        }
        catch { return 0; }
    }

    private sealed class BootEvidence
    {
        internal readonly long Ticks, Sequence;
        internal BootEvidence(long ticks, long sequence) { Ticks = ticks; Sequence = sequence; }
    }

    private static BootEvidence ReadBootEvidence()
    {
        long sequence = ReadBootSequence();
        long ticks = ReadBootTicks();
        return sequence > 0 && ticks > 0 && sequence == ReadBootSequence() ? new BootEvidence(ticks, sequence) : null;
    }

    private static bool BootSequenceInvariants()
    {
        long sequence = ReadBootSequence();
        if (sequence <= 0 || sequence != ReadBootSequence())
        { Console.WriteLine("BOOT_SEQUENCE_UNAVAILABLE"); return false; }
        var start = new ProcessStartInfo {
            FileName = Application.ExecutablePath,
            Arguments = "--self-test-boot-sequence " + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
            UseShellExecute = false, CreateNoWindow = true
        };
        using (var child = Process.Start(start))
        {
            if (child == null || !child.WaitForExit(10000) || child.ExitCode != 0)
            { Console.WriteLine("BOOT_SEQUENCE_CROSS_PROCESS_FAIL"); return false; }
        }
        var evidence = ReadBootEvidence();
        bool ok = evidence != null && evidence.Sequence == sequence && evidence.Ticks > 0;
        Console.WriteLine(ok ? "BOOT_SEQUENCE_PASS" : "BOOT_SEQUENCE_EVIDENCE_FAIL");
        return ok;
    }

    private static long ReadBootTicks()
    {
        try
        {
            using (var query = new ManagementObjectSearcher("SELECT LastBootUpTime FROM Win32_OperatingSystem"))
            using (var results = query.Get())
            {
                long ticks = 0; int count = 0;
                foreach (ManagementObject item in results)
                using (item)
                {
                    count++;
                    var value = item["LastBootUpTime"] as string;
                    if (String.IsNullOrEmpty(value)) return 0;
                    ticks = ManagementDateTimeConverter.ToDateTime(value).ToUniversalTime().Ticks;
                }
                return count == 1 && ticks <= DateTime.UtcNow.Ticks ? ticks : 0;
            }
        }
        catch { return 0; }
    }

    private static int ChangeService(bool prepare, string operation = null, string userSid = null)
    {
#if CHEZHI_LICENSED
        Guid request;
        if (prepare && (operation == null || !Guid.TryParseExact(operation, "N", out request) || request == Guid.Empty ||
            String.IsNullOrEmpty(userSid) || userSid.Length > 184)) return 28;
#endif
        try
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                if (!(new WindowsPrincipal(identity)).IsInRole(WindowsBuiltInRole.Administrator)) return 20;
#if CHEZHI_LICENSED
                if (prepare && (identity.User == null || userSid != identity.User.Value)) return 29;
#endif
            }
            return WithServiceMutationGate(@"Global\CheZhiCampus-ServiceMutation-v1", () => ChangeServiceUnderGate(prepare, operation));
        }
        catch { return 25; }
    }

    private static int WithServiceMutationGate(string name, Func<int> operation)
    {
        try
        {
            using (var gate = new System.Threading.Mutex(false, name))
            {
                bool owned = false;
                try
                {
                    try { owned = gate.WaitOne(0); }
                    catch (System.Threading.AbandonedMutexException) { owned = true; return 27; }
                    if (!owned) return 27;
                    return operation();
                }
                finally { if (owned) gate.ReleaseMutex(); }
            }
        }
        catch { return 27; }
    }

    private static bool OperationPermissionInvariants()
    {
        bool ok = true;
        // Exhaust all combinations of the eight ownership inputs, including inconsistent snapshots.
        for (int mask = 0; mask < 256; mask++)
        {
            bool service = (mask & 1) != 0, check = (mask & 2) != 0, retry = (mask & 4) != 0,
                core = (mask & 8) != 0, stopping = (mask & 16) != 0, force = (mask & 32) != 0,
                exiting = (mask & 64) != 0, cancelled = (mask & 128) != 0;
            var rights = ConnectionStates.DecideOperations(service, check, retry, core, stopping, force, exiting, cancelled);
            bool idle = !service && !check && !retry && !core && !stopping && !exiting;
            ok &= rights.CanConnect == idle && rights.CanSwitch == idle && rights.CanRecover == idle;
            if (service) ok &= rights.Stop == ConnectionStates.StopIntent.None;
            if (rights.Stop == ConnectionStates.StopIntent.ForceCore) ok &= core && stopping && force && !service;
            if (rights.Stop == ConnectionStates.StopIntent.CancelConnection) ok &= check && !cancelled && !service && !core && !exiting;
            if (rights.CanPrepareForConnection) ok &= check && !cancelled && !service && !core && !exiting;
            if (rights.Stop == ConnectionStates.StopIntent.CancelRetry) ok &= retry && !check && !core && !service && !exiting;
        }
        Console.WriteLine(ok ? "OPERATION_MATRIX_PASS cases=256" : "OPERATION_MATRIX_FAIL");
        return ok;
    }

    private static bool ServiceGateInvariants()
    {
        Guid id = Guid.NewGuid();
        string name = @"Local\CheZhiTest-" + id.ToString("N");
        Func<int> launch = delegate {
            using (Process child = Process.Start(new ProcessStartInfo { FileName = Application.ExecutablePath,
                Arguments = "--self-test-service-gate " + id.ToString("N"), UseShellExecute = false, CreateNoWindow = true }))
            {
                if (child == null) return -1;
                if (!child.WaitForExit(5000)) { child.Kill(); child.WaitForExit(5000); return -1; }
                return child.ExitCode;
            }
        };
        bool ok = WithServiceMutationGate(name, launch) == 27 && launch() == 0;
        Console.WriteLine(ok ? "SERVICE_GATE_PASS" : "SERVICE_GATE_FAIL");
        return ok;
    }

    private static int ChangeServiceUnderGate(bool prepare, string operation = null)
    {
#if CHEZHI_LICENSED
        if (prepare && !MatchesServiceStopRequest(operation)) return 28;
#endif
        try
        {
            if (!ServiceInstalled())
            {
                // 没装天翼客户端就没有后台服务: “准备连接”无事可做直接成功, “恢复天翼”无从恢复
                return prepare ? 0 : 26;
            }
            string verifiedPath = ServiceExePath();
            bool identityOk = verifiedPath != null && VerifyServiceMutationIdentity(verifiedPath, prepare);
            int clients = ClientCount();
            DirectAdapterState direct = DirectAdaptersState();
            using (var service = new ServiceController(ServiceName))
            {
                service.Refresh();
                ServiceControllerStatus current = service.Status;
                bool canStop = current == ServiceControllerStatus.Running && service.CanStop;
                int guard = ServiceGuard(identityOk, clients, direct == DirectAdapterState.Idle, current, canStop, prepare);
                if (guard == 23 && direct == DirectAdapterState.Unknown) return 33;
                if (guard != 0) return guard;
#if CHEZHI_LICENSED
                if (prepare && !AuthorizeServiceStop()) return 28;
#endif
                // Narrow the external race window without claiming atomic SCM identity binding.
                if (!String.Equals(verifiedPath, ServiceExePath(), StringComparison.OrdinalIgnoreCase) ||
                    !VerifyServiceMutationIdentity(verifiedPath, prepare)) return 21;
                if (ClientCount() != 0) return 22;
                direct = DirectAdaptersState();
                if (direct != DirectAdapterState.Idle) return direct == DirectAdapterState.Active ? 23 : 33;
                service.Refresh();
                if (service.Status != current) return 24;
                if (prepare)
                {
                    if (current == ServiceControllerStatus.Stopped) return 0;
#if CHEZHI_LICENSED
                    if (!MatchesServiceStopRequest(operation)) return 28;
                    int stopResult = RequestServiceStop();
                    if (stopResult != 0) return stopResult;
#else
                    service.Stop();
#endif
                    service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
                else
                {
                    if (current == ServiceControllerStatus.Running) return 0;
                    service.Start();
                    service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                }
            }
            return 10; // confirmed change, distinct from idempotent no-op
        }
        catch (System.ServiceProcess.TimeoutException) { return 31; }
        catch (Win32Exception error) { return error.NativeErrorCode == 5 ? 32 : 25; }
        catch { return 25; }
    }

    private static bool VerifyServiceMutationIdentity(string servicePath, bool prepare)
    {
#if CHEZHI_LICENSED
        if (prepare) return ServiceIdentity.VerifyExpectedServiceForStop(servicePath);
#endif
        return ServiceIdentity.VerifyExpectedService(servicePath);
    }

#if CHEZHI_LICENSED
    private static bool MatchesServiceStopRequest(string operation)
    {
#if CHEZHI_LICENSE_UI_TEST || CHEZHI_LICENSED_TEST
        return false;
#else
        if (operation == null) return false;
        var journal = ServiceJournal.Load(ServiceJournal.DefaultPath());
        return journal.MatchesPendingPrepare(operation, ReadBootSequence(), DateTime.UtcNow);
#endif
    }

    private static bool AuthorizeServiceStop()
    {
#if CHEZHI_LICENSE_UI_TEST || CHEZHI_LICENSED_TEST
        return false;
#else
        using (var gate = new DesktopLicenseGate()) return gate.HasSavedServiceAuthorization();
#endif
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeServiceStatus
    {
        internal uint Type, State, ControlsAccepted, Win32ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    }

    private sealed class NativeServiceHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public NativeServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() { return CloseServiceHandle(handle); }
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern NativeServiceHandle OpenSCManager(string machine, string database, uint access);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern NativeServiceHandle OpenService(NativeServiceHandle manager, string service, uint access);

    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ControlService(NativeServiceHandle service, uint control, out NativeServiceStatus status);

    private static int RequestServiceStop()
    {
        const uint ConnectToScm = 0x0001, StopAccess = 0x0020, ServiceControlStop = 1;
        using (var manager = OpenSCManager(null, null, ConnectToScm))
        {
            if (manager.IsInvalid) return ServiceStopError(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            using (var service = OpenService(manager, ServiceName, StopAccess))
            {
                if (service.IsInvalid) return ServiceStopError(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                NativeServiceStatus status;
                return ControlService(service, ServiceControlStop, out status) ? 0 :
                    ServiceStopError(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            }
        }
    }

    private static int ServiceStopError(int error)
    {
        switch (error)
        {
            case 5: return 32;
            case 1051: return 30;
            case 1053: return 31;
            case 1061: return 24;
            default: return 25;
        }
    }
#endif

        private static string ServiceError(int code)
        {
            switch (code)
            {
                case 20: return "未获得管理员权限，操作已取消。";
                case 21: return "天翼服务文件路径或数字签名身份未通过验证；未执行切换。请核对官方客户端。";
                case 26: return "未安装天翼后台服务，请检查官方客户端安装。";
                case 27: return "另一个服务切换正在执行，或无法确认切换互斥状态；未执行新的服务修改。";
                case 28: return "服务切换请求或本机离线授权未通过复验。请联网核验已保存的卡密和离线授权后重试。";
                case 29: return "管理员确认使用了不同的 Windows 账号。切换需要当前持有离线授权的账号完成提权。";
                case 30: return "有其他正在运行的服务依赖天翼服务，Windows 拒绝停止。";
                case 31: return "Windows 未在规定时间内确认服务切换，请核对服务状态后重试。";
                case 32: return "Windows 拒绝访问天翼服务。请核对该账号的服务控制权限（错误 5）。";
                case 22: return "仍有天翼客户端或认证进程在运行，请先断开并完全退出。";
                case 23: return "Windows 检测到移动热点或 Wi-Fi Direct 连接仍在使用，请先关闭热点或断开无线投屏。";
                case 33: return "Windows 未能确认 Wi-Fi Direct 网卡已断开，已暂停天翼服务切换。";
                case 24: return "天翼服务正在切换中，请稍后再试。";
                default: return "操作未完成，请检查服务状态后重试。";
            }
        }
}
