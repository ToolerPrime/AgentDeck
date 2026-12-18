using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentDeck;

/// <summary>
/// AgentDeck's own memory optimiser. By default it frees what AgentDeck itself holds, never other apps: it unloads local models
/// (Ollama and AgentDeck's GGUF server; a request in progress finishes first) and trims the working sets of AgentDeck's process
/// tree (WebView2, Ultron and Hermes workers). Trimming the whole PC is a separate choice the person makes each time.
/// No drivers, no input hooks.
/// </summary>
internal static class MemoryOptimizer
{
    // shortcut: fixed warning line; make it a setting if 32 GB is not the usual machine.
    internal const double LowGb = 4;

    internal static bool Low(double freeGb) => freeGb > 0 && freeGb < LowGb;

    internal static string Label(double freeGb) => freeGb > 0 ? $"RAM {freeGb:0.0} GB" : "RAM";

    internal static string Tip(double freeGb, double totalGb, IReadOnlyCollection<string> loaded) =>
        $"{freeGb:0.0} of {totalGb:0.0} GB RAM free" + (Low(freeGb) ? " (low)" : "") +
        (loaded.Count > 0 ? $"\nLoaded: {string.Join(", ", loaded)}" : "\nNo local model loaded") +
        "\nClick to free memory: unloads local models and trims AgentDeck's own processes. Right-click for the whole PC.";

    internal static string Summary(double beforeGb, double afterGb, int models, int trimmed, bool? standby = null, int othersKept = 0) =>
        $"Freed {Math.Max(0, afterGb - beforeGb):0.0} GB: {(models == 0 ? "no model was loaded" : models == 1 ? "unloaded 1 model" : $"unloaded {models} models")}, " +
        (othersKept > 0 ? $"left {othersKept} model{(othersKept == 1 ? "" : "s")} other apps loaded in Ollama, " : "") +
        $"trimmed {trimmed} process{(trimmed == 1 ? "" : "es")}" +
        standby switch { true => ", purged the standby cache", false => " (run AgentDeck as administrator to also purge the standby cache)", _ => "" } +
        $". {afterGb:0.0} GB free now. The next local reply loads its model again.";

    /// <summary>Unloads local models, trims, and returns the summary line. Every part is replaceable for tests. release returns what it
    /// really unloaded; when it does not say (null), every loaded model is counted as before.</summary>
    internal static async Task<string> FreeAsync(Func<Task<string[]>> loaded, Func<Task<string[]?>> release, Func<int> trim, Func<double> freeGb, Func<bool>? purge = null)
    {
        var before = freeGb();
        var all = await loaded();
        var dropped = await release() ?? all;
        var trimmed = trim();
        var standby = purge?.Invoke();
        await Task.Delay(500); // Windows moves trimmed, unloaded and purged pages to the free list shortly after
        return Summary(before, freeGb(), dropped.Length, trimmed, standby, all.Except(dropped, StringComparer.OrdinalIgnoreCase).Count());
    }

    /// <summary>The header button. wholePc also trims other apps and, when elevated, purges the standby cache.</summary>
    internal static Task<string> FreeAsync(bool wholePc = false)
    {
        var (trim, purge) = Scope(wholePc);
        // Ollama is shared: a click drops the models AgentDeck loaded; the whole-PC choice also drops other apps' models, and the summary says so.
        return FreeAsync(() => OllamaClient.LoadedModelsAsync(default), async () => await OllamaClient.ReleaseGpuAsync(shared: wholePc), trim, () => ComputeHost.Memory().Available, purge);
    }

    /// <summary>What one press may touch: AgentDeck's own process tree, or every process plus the standby cache.</summary>
    internal static (Func<int> Trim, Func<bool>? Purge) Scope(bool wholePc) => wholePc ? (TrimAll, PurgeStandby) : (TrimOwnTree, null);

    /// <summary>Empties the working sets of this process and every process it started, directly or not. Returns how many were trimmed.</summary>
    internal static int TrimOwnTree()
    {
        var all = Process.GetProcesses();
        try
        {
            // Windows reuses process ids. A "parent" that started after its child is another program that got the old id.
            static DateTime Started(Process p) { try { return p.StartTime; } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return DateTime.MaxValue; } }
            var started = all.ToDictionary(p => p.Id, Started);
            var parents = all.ToDictionary(p => p.Id, p => ExternalCli.ParentOf(p) is var id && started.TryGetValue(id, out var at) && at <= started[p.Id] ? id : -1);
            var mine = Descendants(Environment.ProcessId, parents);
            var trimmed = 0;
            foreach (var p in all.Where(p => mine.Contains(p.Id)))
            {
                try { if (EmptyWorkingSet(p.Handle)) trimmed++; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } // exited or not ours to open
            }
            return trimmed;
        }
        finally { foreach (var p in all) p.Dispose(); }
    }

    /// <summary>The root and everything below it in a pid to parent-pid map.</summary>
    internal static HashSet<int> Descendants(int root, IReadOnlyDictionary<int, int> parents)
    {
        var found = new HashSet<int> { root };
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var (pid, parent) in parents)
                if (parent != pid && found.Contains(parent) && found.Add(pid)) grew = true;
        }
        return found;
    }

    /// <summary>Empties the working set of every process this user can open. Returns how many were trimmed; system and protected processes are skipped.</summary>
    internal static int TrimAll()
    {
        var trimmed = 0;
        foreach (var p in Process.GetProcesses())
        {
            try { if (EmptyWorkingSet(p.Handle)) trimmed++; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } // exited, or not ours to open
            finally { p.Dispose(); }
        }
        return trimmed;
    }

    /// <summary>Purges the system standby (cached) memory list, like Wise Memory Optimizer or RAMMap. Needs the profile privilege (administrator); returns false when it is not held.</summary>
    internal static bool PurgeStandby()
    {
        try
        {
            if (!EnableProfilePrivilege()) return false;
            var command = 4; // MemoryPurgeStandbyList
            return NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int)) == 0; // STATUS_SUCCESS
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>Enables SeProfileSingleProcessPrivilege on this process token so the standby list can be purged. True only if the privilege is held and now enabled.</summary>
    private static bool EnableProfilePrivilege()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) return false;
        try
        {
            if (!LookupPrivilegeValue(null, "SeProfileSingleProcessPrivilege", out var luid)) return false;
            var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            return AdjustTokenPrivileges(token, false, ref privileges, 0, nint.Zero, nint.Zero) && Marshal.GetLastWin32Error() == 0;
        }
        finally { CloseHandle(token); }
    }

    private const int SystemMemoryListInformation = 0x50;
    private const uint SE_PRIVILEGE_ENABLED = 0x2, TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8;

    [StructLayout(LayoutKind.Sequential)] private struct LUID { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    [DllImport("ntdll.dll")] private static extern int NtSetSystemInformation(int infoClass, ref int info, int length);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(nint token, bool disableAll, ref TOKEN_PRIVILEGES newState, int bufferLength, nint previous, nint returnLength);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet", SetLastError = true)] private static extern bool EmptyWorkingSet(nint process);
}
