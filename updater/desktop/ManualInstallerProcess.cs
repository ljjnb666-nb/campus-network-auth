using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static class ManualInstallerProcess
{
    private const uint KillOnJobClose = 0x2000;
    private const uint JobExtendedLimits = 9;
    private const uint JobBasicAccounting = 1;
    private const uint WaitTimeout = 258;
    private const uint SetupTimeoutMilliseconds = 10 * 60 * 1000;

    // Do not run rollback while any installer process could still be writing.
    internal sealed class SetupStopUnconfirmedException : IOException
    {
        internal SetupStopUnconfirmedException() : base("安装程序未能确认已停止。已保留恢复记录；请重启 Windows 后再运行同一安装包。") {}
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccountingInfo
    {
        internal long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        internal uint PageFaults, ProcessCount, ActiveProcesses, TerminatedProcesses;
    }
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private static readonly IntPtr JobListAttribute = new IntPtr(0x0002000d);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimits
    {
        internal long ProcessTime, JobTime;
        internal uint Flags;
        internal UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        internal uint ActiveProcessLimit;
        internal UIntPtr Affinity;
        internal uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimitInfo
    {
        internal JobBasicLimits Basic;
        internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal uint Size;
        internal IntPtr Reserved, Desktop, Title;
        internal uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        internal ushort ShowWindow, ReservedSize;
        internal IntPtr ReservedData, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedStartupInfo
    {
        internal StartupInfo Startup;
        internal IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, uint kind, ref JobExtendedLimitInfo info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, uint kind, out JobAccountingInfo info,
        uint length, IntPtr returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute,
        IntPtr value, IntPtr size, IntPtr previous, IntPtr returnedSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string workingDirectory,
        ref ExtendedStartupInfo startup, out ProcessInformation process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);

    private static string JobName(string id)
    {
        Guid value;
        if (!Guid.TryParseExact(id, "N", out value)) throw new SetupStopUnconfirmedException();
        return @"Global\CheZhiCampusPublic-Setup-" + value.ToString("N");
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle OpenJobObject(uint access, bool inherit, string name);

    // After a parent crash the primary image alone cannot attest to descendant exit.
    internal static void RequireStoppedJob(string id)
    {
        using (var job = OpenJobObject(4 /* JOB_OBJECT_QUERY */, false, JobName(id)))
        {
            int error = Marshal.GetLastWin32Error();
            if (job.IsInvalid && error == 2) return; // job no longer exists
            JobAccountingInfo info;
            if (job.IsInvalid || !QueryInformationJobObject(job, JobBasicAccounting, out info,
                (uint)Marshal.SizeOf(typeof(JobAccountingInfo)), IntPtr.Zero) || info.ActiveProcesses != 0)
                throw new SetupStopUnconfirmedException();
        }
    }

    internal static uint Run(string setup, string installRoot = null, string jobId = null)
    {
        return RunBounded(setup, installRoot, SetupTimeoutMilliseconds, jobId);
    }

    internal static uint RunBounded(string setup, string installRoot, uint timeout, string jobId = null)
    {
        if (timeout == 0 || timeout > SetupTimeoutMilliseconds) throw new ArgumentOutOfRangeException("timeout");
        using (var job = CreateJobObject(IntPtr.Zero, jobId == null ? null : JobName(jobId)))
        {
            int error = Marshal.GetLastWin32Error();
            if (job.IsInvalid || (jobId != null && error == 183)) throw new Win32Exception(error);
            var limits = new JobExtendedLimitInfo();
            limits.Basic.Flags = KillOnJobClose;
            if (!SetInformationJobObject(job, JobExtendedLimits, ref limits, (uint)Marshal.SizeOf(typeof(JobExtendedLimitInfo))))
                throw new Win32Exception();
            return RunInJob(setup, installRoot, job, timeout);
        }
    }

    private static void StopAndConfirm(SafeFileHandle job)
    {
        if (!TerminateJobObject(job, WaitTimeout)) throw new SetupStopUnconfirmedException();
        var clock = Stopwatch.StartNew();
        do
        {
            JobAccountingInfo info;
            if (!QueryInformationJobObject(job, JobBasicAccounting, out info,
                (uint)Marshal.SizeOf(typeof(JobAccountingInfo)), IntPtr.Zero))
                throw new SetupStopUnconfirmedException();
            if (info.ActiveProcesses == 0) return;
            Thread.Sleep(50);
        } while (clock.ElapsedMilliseconds < 5000);
        throw new SetupStopUnconfirmedException();
    }

    private static uint RunInJob(string setup, string installRoot, SafeFileHandle job, uint timeout)
    {
        IntPtr bytes = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref bytes);
        if (bytes == IntPtr.Zero) throw new Win32Exception();
        IntPtr attributes = Marshal.AllocHGlobal(bytes);
        IntPtr jobList = IntPtr.Zero;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes)) throw new Win32Exception();
            try
            {
                jobList = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(jobList, job.DangerousGetHandle());
                if (!UpdateProcThreadAttribute(attributes, 0, JobListAttribute, jobList, new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();
                var startup = new ExtendedStartupInfo { Attributes = attributes };
                startup.Startup.Size = (uint)Marshal.SizeOf(typeof(ExtendedStartupInfo));
                // Assign the job at creation so the child cannot start writing outside it.
                var command = new StringBuilder("\"" + setup + "\" --silent");
                if (installRoot != null)
                    command.Append(" --installto \"").Append(installRoot).Append('"');
                ProcessInformation child;
                if (!CreateProcess(setup, command, IntPtr.Zero, IntPtr.Zero, false, ExtendedStartupInfoPresent,
                    IntPtr.Zero, Path.GetDirectoryName(setup), ref startup, out child)) throw new Win32Exception();
                using (var thread = new SafeFileHandle(child.Thread, true))
                using (var process = new SafeFileHandle(child.Process, true))
                {
                    uint wait = WaitForSingleObject(process, timeout);
                    if (wait == WaitTimeout)
                    {
                        StopAndConfirm(job);
                        throw new TimeoutException("安装等待超时，安装程序已停止。原安装状态将尝试恢复。");
                    }
                    uint code;
                    if (wait != 0 || !GetExitCodeProcess(process, out code))
                    {
                        int error = Marshal.GetLastWin32Error();
                        StopAndConfirm(job);
                        throw new Win32Exception(error);
                    }
                    // WaitForSingleObject only confirms the primary process.
                    // Keep the existing policy of not letting job children
                    // survive; confirm the whole tree is quiescent first.
                    StopAndConfirm(job);
                    return code;
                }
            }
            finally { DeleteProcThreadAttributeList(attributes); }
        }
        finally
        {
            Marshal.FreeHGlobal(jobList);
            Marshal.FreeHGlobal(attributes);
        }
    }
}
