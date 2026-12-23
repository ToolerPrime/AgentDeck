using System.IO;
using System.Runtime.InteropServices;

namespace AgentDeck;

// Real readings for ResourceGovernor: CPU (SystemPulse), RAM, GPU memory through DXGI (works on AMD and Intel, where
// nvidia-smi does not exist), GPU 3D load through a PDH counter, and the models Ollama holds in memory. Never throws.
internal static class HardwareSampler
{
    private static readonly SystemPulse Pulse = new();
    private static IntPtr gpuQuery, gpuCounter;
    private static bool gpuTried;

    public static async Task<ResourceSample> SampleAsync(CancellationToken ct)
    {
        var held = await OllamaClient.LoadedAsync(ct);
        foreach (var m in held) ModelMemory.Observe(m.Name, m.Context, m.Bytes, m.OnCard);
        double cpu; double? gpu;
        // shortcut: the first reading after start is 0% CPU (SystemPulse needs two samples), fine because the governor re-samples every 2 s.
        lock (Pulse) { cpu = TryCpu(); gpu = GpuPercent(); }
        var (ramTotal, ramFree) = ComputeHost.Memory();
        var (vramTotal, vramFree) = Vram();
        return new ResourceSample(DateTimeOffset.Now, cpu, ramTotal, ramFree, vramTotal, vramFree, gpu, null, [.. held.Select(m => m.Name)]) { HeldVramGb = held.Sum(m => m.OnCard) / 1073741824d };
    }

    private static double TryCpu() { try { return Pulse.Sample().Cpu; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return 0; } }

    /// <summary>Total and free dedicated GPU memory in GB on the largest hardware adapter; free is -1 when unknown.</summary>
    internal static (double Total, double Free) Vram()
    {
        const double Gb = 1073741824d;
        var adapters = new List<object>();
        try
        {
            if (CreateDXGIFactory1(typeof(IDXGIFactory1).GUID, out var factory) < 0) throw new COMException("CreateDXGIFactory1 failed");
            adapters.Add(factory);
            IDXGIAdapter1? best = null; ulong bestBytes = 0; long luid = 0;
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter) >= 0; i++)
            {
                adapters.Add(adapter);
                if (adapter.GetDesc1(out var desc) >= 0 && (desc.Flags & 2) == 0 && desc.DedicatedVideoMemory > bestBytes) (best, bestBytes, luid) = (adapter, desc.DedicatedVideoMemory, desc.Luid); // 2 = DXGI_ADAPTER_FLAG_SOFTWARE
            }
            // Budget - CurrentUsage is this process's share; the OS shrinks Budget only under pressure, so on this PC it ignored 1.4 GB
            // other programs held. The adapter's system-wide dedicated usage counter is subtracted too, and the smaller free wins.
            if (best is IDXGIAdapter3 three && three.QueryVideoMemoryInfo(0, 0, out var info) >= 0 && info.Budget > 0)
            {
                var free = (double)info.Budget - info.CurrentUsage;
                if (DedicatedUsage($@"\GPU Adapter Memory(luid_0x{(uint)(luid >> 32):X8}_0x{(uint)luid:X8}_phys_0)\Dedicated Usage") is { } used) free = Math.Min(free, bestBytes - used);
                return (bestBytes / Gb, Math.Max(0, free) / Gb);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException) { }
        finally { foreach (var com in adapters) Marshal.FinalReleaseComObject(com); }
        try
        {
            var hw = MainWindow.DetectHardware(); // nvidia-smi, then the registry total with free unknown
            return (hw.VramGb, hw.VramGb > 0 && hw.AvailableVram >= 0 ? hw.AvailableVram : -1);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { return (0, -1); }
    }

    private static double? DedicatedUsage(string path)
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out var query) != 0) return null;
        try { return PdhAddEnglishCounter(query, path, IntPtr.Zero, out var counter) == 0 && PdhCollectQueryData(query) == 0 && PdhGetFormattedCounterValue(counter, 0x200, out _, out var value) == 0 && value.Status <= 1 ? value.Value : null; }
        finally { PdhCloseQuery(query); }
    }

    // Sum of every process's 3D engine load; null when the counter is unavailable.
    private static double? GpuPercent()
    {
        try
        {
            if (!gpuTried)
            {
                gpuTried = true;
                if (PdhOpenQuery(null, IntPtr.Zero, out gpuQuery) != 0 || PdhAddEnglishCounter(gpuQuery, @"\GPU Engine(*engtype_3D)\Utilization Percentage", IntPtr.Zero, out gpuCounter) != 0) { gpuCounter = IntPtr.Zero; return null; }
                PdhCollectQueryData(gpuQuery); // a rate counter needs a previous collection
            }
            if (gpuCounter == IntPtr.Zero || PdhCollectQueryData(gpuQuery) != 0) return null;
            uint bytes = 0;
            if (PdhGetFormattedCounterArray(gpuCounter, 0x200, ref bytes, out _, IntPtr.Zero) != unchecked((int)0x800007D2) || bytes == 0) return null; // PDH_MORE_DATA
            var buffer = Marshal.AllocHGlobal((int)bytes);
            try
            {
                if (PdhGetFormattedCounterArray(gpuCounter, 0x200, ref bytes, out var count, buffer) != 0) return null;
                double sum = 0;
                for (var i = 0; i < count; i++) // PDH_FMT_COUNTERVALUE_ITEM_W: name pointer, status, padding, double
                    if (Marshal.ReadInt32(buffer, i * 24 + 8) <= 1) sum += BitConverter.Int64BitsToDouble(Marshal.ReadInt64(buffer, i * 24 + 16));
                return Math.Round(Math.Clamp(sum, 0, 100), 1);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public ulong DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory; // SIZE_T, x64 only (both projects target x64)
        public long Luid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)] private struct CounterValue { public uint Status; public double Value; }
    [StructLayout(LayoutKind.Sequential)] private struct VideoMemoryInfo { public ulong Budget, CurrentUsage, AvailableForReservation, CurrentReservation; }

    // COM vtables in declaration order; the underscore slots are inherited methods never called here.
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        void _SetPrivateData(); void _SetPrivateDataInterface(); void _GetPrivateData(); void _GetParent(); // IDXGIObject
        void _EnumAdapters(); void _MakeWindowAssociation(); void _GetWindowAssociation(); void _CreateSwapChain(); void _CreateSoftwareAdapter(); // IDXGIFactory
        [PreserveSig] int EnumAdapters1(uint index, out IDXGIAdapter1 adapter);
        void _IsCurrent();
    }

    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        void _SetPrivateData(); void _SetPrivateDataInterface(); void _GetPrivateData(); void _GetParent();
        void _EnumOutputs(); void _GetDesc(); void _CheckInterfaceSupport(); // IDXGIAdapter
        [PreserveSig] int GetDesc1(out AdapterDesc1 desc);
    }

    [ComImport, Guid("645967a4-1392-4310-a798-8053ce3e93fd"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter3
    {
        void _SetPrivateData(); void _SetPrivateDataInterface(); void _GetPrivateData(); void _GetParent();
        void _EnumOutputs(); void _GetDesc(); void _CheckInterfaceSupport();
        void _GetDesc1(); // IDXGIAdapter1
        void _GetDesc2(); // IDXGIAdapter2
        void _RegisterHardwareContentProtectionTeardownStatusEvent(); void _UnregisterHardwareContentProtectionTeardownStatus();
        [PreserveSig] int QueryVideoMemoryInfo(uint node, int segmentGroup, out VideoMemoryInfo info); // 0 = DXGI_MEMORY_SEGMENT_GROUP_LOCAL
    }

    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(in Guid riid, out IDXGIFactory1 factory);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhOpenQuery(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] private static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] private static extern int PdhCloseQuery(IntPtr query);
    [DllImport("pdh.dll")] private static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out CounterValue value);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern int PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bytes, out uint count, IntPtr buffer);
}
