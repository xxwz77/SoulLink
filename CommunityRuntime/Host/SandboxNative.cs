using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.CommunityRuntime;

internal static class SandboxNative
{
    internal const uint CreateSuspended = 0x00000004;
    internal const uint CreateUnicodeEnvironment = 0x00000400;
    internal const uint ExtendedStartupInfoPresent = 0x00080000;
    internal const uint DetachedProcess = 0x00000008;
    internal const uint StartfUseStdHandles = 0x00000100;
    internal const int HandleListAttribute = 0x00020002;
    internal const int SecurityCapabilitiesAttribute = 0x00020009;
    internal const int JobListAttribute = 0x0002000D;
    internal const int ChildProcessPolicyAttribute = 0x0002000E;
    internal const int AllApplicationPackagesPolicyAttribute = 0x0002000F;

    internal static SafeFileHandle CreateRestrictedJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            var failure = LastError("无法为社区模块创建作业对象。");
            job.Dispose();
            throw failure;
        }

        const uint limitActiveProcess = 0x00000008;
        const uint limitJobMemory = 0x00000200;
        const uint limitKillOnJobClose = 0x00002000;
        var limits = new ExtendedJobLimits
        {
            BasicLimits = new BasicJobLimits
            {
                LimitFlags = limitActiveProcess | limitJobMemory | limitKillOnJobClose,
                ActiveProcessLimit = 1,
            },
            JobMemoryLimit = new UIntPtr(256u * 1024 * 1024),
        };
        const uint cpuRateControlEnable = 0x1;
        const uint cpuRateControlHardCap = 0x4;
        var cpu = new JobCpuRateLimits { Flags = cpuRateControlEnable | cpuRateControlHardCap, Rate = 2000 };
        const uint limitOtherProcessHandles = 1;
        const uint limitReadClipboard = 2;
        const uint limitWriteClipboard = 4;
        const uint limitSystemParameters = 8;
        const uint limitDisplaySettings = 16;
        const uint limitGlobalAtoms = 32;
        const uint limitDesktops = 64;
        const uint limitExitWindows = 128;
        uint ui = limitOtherProcessHandles | limitReadClipboard | limitWriteClipboard | limitSystemParameters |
            limitDisplaySettings | limitGlobalAtoms | limitDesktops | limitExitWindows;
        if (SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedJobLimits>()) &&
            SetInformationJobObject(job, 15, ref cpu, (uint)Marshal.SizeOf<JobCpuRateLimits>()) &&
            SetInformationJobObject(job, 4, ref ui, sizeof(uint)))
            return job;

        var error = LastError("无法限制社区模块作业对象。");
        job.Dispose();
        throw error;
    }

    internal static SafeFileHandle OpenInheritableNullOutput()
    {
        var attributes = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = true,
        };
        var handle = CreateFile(@"\\.\NUL", 0x40000000u, 3, ref attributes, 3, 0x80, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;

        var error = LastError("无法重定向社区模块标准错误流。");
        handle.Dispose();
        throw error;
    }

    private static Win32Exception LastError(string message) => new(Marshal.GetLastWin32Error(), message);

    internal sealed class AttributeList : IDisposable
    {
        private readonly List<IntPtr> _values = new();
        internal IntPtr Handle { get; }

        internal AttributeList(int count)
        {
            IntPtr bytes = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref bytes);
            if (bytes == IntPtr.Zero)
                throw LastError("无法确定社区模块的进程属性大小。");

            Handle = Marshal.AllocHGlobal(bytes);
            if (!InitializeProcThreadAttributeList(Handle, count, 0, ref bytes))
            {
                var error = LastError("无法创建社区模块的进程属性。");
                Marshal.FreeHGlobal(Handle);
                throw error;
            }
        }

        internal void Add<T>(int attribute, T value) where T : struct
        {
            int bytes = Marshal.SizeOf<T>();
            var address = AllocateValue(bytes);
            Marshal.StructureToPtr(value, address, false);
            Update(attribute, address, bytes);
        }

        internal void AddHandles(int attribute, params IntPtr[] handles)
        {
            int bytes = handles.Length * IntPtr.Size;
            var address = AllocateValue(bytes);
            Marshal.Copy(handles, 0, address, handles.Length);
            Update(attribute, address, bytes);
        }

        private IntPtr AllocateValue(int bytes)
        {
            var address = Marshal.AllocHGlobal(bytes);
            _values.Add(address);
            return address;
        }

        private void Update(int attribute, IntPtr address, int bytes)
        {
            if (!UpdateProcThreadAttribute(Handle, 0, (IntPtr)attribute, address, (IntPtr)bytes, IntPtr.Zero, IntPtr.Zero))
                throw LastError("无法设置社区模块的隔离进程属性。");
        }

        public void Dispose()
        {
            DeleteProcThreadAttributeList(Handle);
            foreach (IntPtr value in _values)
                Marshal.FreeHGlobal(value);
            Marshal.FreeHGlobal(Handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SecurityCapabilities
    {
        internal IntPtr AppContainerSid;
        internal IntPtr Capabilities;
        internal uint CapabilityCount;
        internal uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct StartupInfo
    {
        internal int Size;
        internal string? Reserved;
        internal string? Desktop;
        internal string? Title;
        internal int X, Y, Width, Height, CharColumns, CharRows, FillAttribute;
        internal uint Flags;
        internal short ShowWindow, ReservedByteCount;
        internal IntPtr ReservedBytes, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfoEx
    {
        internal StartupInfo StartupInfo;
        internal IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ProcessInformation
    {
        internal IntPtr Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Length;
        internal IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] internal bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicJobLimits
    {
        internal long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        internal uint LimitFlags;
        internal UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        internal uint ActiveProcessLimit;
        internal UIntPtr Affinity;
        internal uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobIoCounters
    {
        internal ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        internal ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedJobLimits
    {
        internal BasicJobLimits BasicLimits;
        internal JobIoCounters IoCounters;
        internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobCpuRateLimits
    {
        internal uint Flags, Rate;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int CreateAppContainerProfile(string name, string displayName, string description,
        IntPtr capabilities, uint capabilityCount, out IntPtr appContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern int DeleteAppContainerProfile(string name);

    [DllImport("advapi32.dll")]
    internal static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory,
        ref StartupInfoEx startupInfo, out ProcessInformation processInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetExitCodeProcess(SafeFileHandle process, out uint exitCode);

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref ExtendedJobLimits information, uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref JobCpuRateLimits information, uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass,
        ref uint information, uint informationLength);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint shareMode,
        ref SecurityAttributes securityAttributes, uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr attributeList, int attributeCount, int flags,
        ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr attributeList, uint flags, IntPtr attribute, IntPtr value,
        IntPtr size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);
}
