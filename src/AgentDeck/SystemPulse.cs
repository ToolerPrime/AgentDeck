using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace AgentDeck;

// Live PC readings for Jarvis's full-screen dashboard: CPU, memory, system disk, uptime, process count and network rates.
// Rates come from the difference between two samples, so the first sample reports 0 for CPU and network.
internal sealed record PulseSample(double Cpu, double MemoryUsedGb, double MemoryTotalGb, double DiskFreeGb, double DiskTotalGb,
    string Uptime, int Processes, double InKbps, double OutKbps, int Cores);

internal sealed class SystemPulse
{
    private long lastIdle, lastBusy, lastIn, lastOut;
    private long lastTicks = Stopwatch.GetTimestamp();

    public PulseSample Sample()
    {
        // CPU: share of non-idle time across all cores since the last sample.
        double cpu = 0;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            long busy = kernel + user, deltaBusy = busy - lastBusy, deltaIdle = idle - lastIdle; // kernel time includes idle
            if (lastBusy > 0 && deltaBusy > 0) cpu = Math.Clamp(100.0 * (deltaBusy - deltaIdle) / deltaBusy, 0, 100);
            (lastIdle, lastBusy) = (idle, busy);
        }

        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        GlobalMemoryStatusEx(ref memory);
        const double Gb = 1024d * 1024 * 1024;

        var system = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");

        long received = 0, sent = 0;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try { var stats = nic.GetIPStatistics(); received += stats.BytesReceived; sent += stats.BytesSent; }
            catch (NetworkInformationException) { } // an adapter going away mid-read
        }
        var now = Stopwatch.GetTimestamp();
        var seconds = Math.Max(0.001, (now - lastTicks) / (double)Stopwatch.Frequency);
        double inKbps = lastIn > 0 ? Math.Max(0, received - lastIn) / 1024d / seconds : 0, outKbps = lastOut > 0 ? Math.Max(0, sent - lastOut) / 1024d / seconds : 0;
        (lastIn, lastOut, lastTicks) = (received, sent, now);

        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var processes = Process.GetProcesses();
        foreach (var p in processes) p.Dispose();

        return new PulseSample(Math.Round(cpu, 1),
            Math.Round((memory.TotalPhys - memory.AvailPhys) / Gb, 1), Math.Round(memory.TotalPhys / Gb, 1),
            Math.Round(system.AvailableFreeSpace / Gb, 1), Math.Round(system.TotalSize / Gb, 1),
            up.Days > 0 ? $"{up.Days}d {up.Hours}h" : $"{up.Hours}h {up.Minutes}m", processes.Length,
            Math.Round(inKbps, 1), Math.Round(outKbps, 1), Environment.ProcessorCount);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
