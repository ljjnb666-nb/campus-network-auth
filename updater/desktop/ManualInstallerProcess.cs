using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static class ManualInstallerProcess
{
    private const uint KillOnJobClose = 0x2000;
    private const uint JobExtendedLimits = 9;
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

    internal static uint Run(string setup, string installRoot = null)
    {
        using (var job = CreateJobObject(IntPtr.Zero, null))
        {
            if (job.IsInvalid) throw new Win32Exception();
            var limits = new JobExtendedLimitInfo();
            limits.Basic.Flags = KillOnJobClose;
            if (!SetInformationJobObject(job, JobExtendedLimits, ref limits, (uint)Marshal.SizeOf(typeof(JobExtendedLimitInfo))))
                throw new Win32Exception();
            return RunInJob(setup, installRoot, job);
        }
    }

    private static uint RunInJob(string setup, string installRoot, SafeFileHandle job)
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
                    uint code;
                    if (WaitForSingleObject(process, uint.MaxValue) != 0 || !GetExitCodeProcess(process, out code))
                        throw new Win32Exception();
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
