using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentDeck;

/// <summary>A Windows Job Object that kills its processes when AgentDeck exits or crashes, so its model servers and sidecars cannot outlive the app. No-op elsewhere.</summary>
internal static class ProcessJob
{
    private static readonly object Gate = new();
    private static IntPtr job;
    private static bool failed;

    /// <summary>Process.Start for a background server AgentDeck owns: it ends with AgentDeck, even after a crash or a forced kill.</summary>
    public static Process? Start(ProcessStartInfo start)
    {
        var process = Process.Start(start);
        if (process is not null) Assign(process); // a failed assignment is not a failed start
        return process;
    }

    /// <summary>Adds the process to the job. Returns false (never throws) when that is not possible; the process then runs as before.</summary>
    public static bool Assign(Process process)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return AssignWindows(process); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.WriteLine("ProcessJob: could not assign the process (" + ex.GetType().Name + ")");
            return false;
        }
    }

    private static bool AssignWindows(Process process)
    {
        var handle = EnsureJob();
        if (handle == IntPtr.Zero) return false;
        if (AssignProcessToJobObject(handle, process.Handle)) return true;
        Trace.WriteLine("ProcessJob: AssignProcessToJobObject failed, error " + Marshal.GetLastWin32Error());
        return false;
    }

    private static IntPtr EnsureJob()
    {
        lock (Gate)
        {
            if (job != IntPtr.Zero || failed) return job;
            var created = CreateJobObjectW(IntPtr.Zero, null);
            if (created == IntPtr.Zero) { failed = true; Trace.WriteLine("ProcessJob: CreateJobObject failed, error " + Marshal.GetLastWin32Error()); return IntPtr.Zero; }
            var info = new ExtendedLimitInformation { BasicLimitInformation = new BasicLimitInformation { LimitFlags = KillOnJobClose } };
            var size = Marshal.SizeOf<ExtendedLimitInformation>();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(created, ExtendedLimitInformationClass, buffer, (uint)size))
                {
                    failed = true;
                    Trace.WriteLine("ProcessJob: SetInformationJobObject failed, error " + Marshal.GetLastWin32Error());
                    CloseHandle(created);
                    return IntPtr.Zero;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            job = created; // never closed: the handle lives as long as AgentDeck, and closing it is what kills the children
            return job;
        }
    }

    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
