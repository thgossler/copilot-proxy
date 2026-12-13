// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CopilotProxy.Services.BackgroundService;

internal sealed class WindowsServiceProcessJob : IDisposable
{
    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformationClass = 9;
    private SafeFileHandle? _jobHandle;

    public WindowsServiceProcessJob()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows process jobs are only available on Windows.");
        }

        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the Windows service process job.");
        }

        _jobHandle = new SafeFileHandle(handle, ownsHandle: true);
        var limits = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = KillOnJobClose
            }
        };

        if (!SetInformationJobObject(
            _jobHandle,
            ExtendedLimitInformationClass,
            ref limits,
            (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            _jobHandle.Dispose();
            _jobHandle = null;
            throw new Win32Exception(error, "Could not configure the Windows service process job.");
        }

        if (!AssignProcessToJobObject(_jobHandle, GetCurrentProcess()))
        {
            var error = Marshal.GetLastWin32Error();
            _jobHandle.Dispose();
            _jobHandle = null;
            throw new Win32Exception(error, "Could not assign Copilot Proxy to the Windows service process job.");
        }

        AppDomain.CurrentDomain.UnhandledException += HandleLastChanceCleanup;
    }

    private void HandleLastChanceCleanup(object? sender, UnhandledExceptionEventArgs args)
    {
        if (args.IsTerminating)
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.UnhandledException -= HandleLastChanceCleanup;
        Interlocked.Exchange(ref _jobHandle, null)?.Dispose();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle job,
        int informationClass,
        ref JobObjectExtendedLimitInformation information,
        uint informationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
