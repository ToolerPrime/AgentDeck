using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgentDeck;

/// <summary>
/// AgentDeck's own memory optimiser: frees what AgentDeck itself holds, never other apps. It unloads local models (Ollama and
/// AgentDeck's GGUF server; a request in progress finishes first) and trims the working sets of AgentDeck's process tree
/// (WebView2, Ultron and Hermes workers). No admin, no drivers, no input hooks.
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
        "\nClick to free memory: unloads local models and trims AgentDeck's own processes.";

    internal static string Summary(double beforeGb, double afterGb, int models, int trimmed) =>
        $"Freed {Math.Max(0, afterGb - beforeGb):0.0} GB: {(models == 0 ? "no model was loaded" : models == 1 ? "unloaded 1 model" : $"unloaded {models} models")}, " +
        $"trimmed {trimmed} AgentDeck process{(trimmed == 1 ? "" : "es")}. {afterGb:0.0} GB free now. The next local reply loads its model again.";

    /// <summary>Unloads local models and trims AgentDeck's processes; returns the summary line. <paramref name="release"/> is replaceable for tests.</summary>
    internal static async Task<string> FreeAsync(Func<Task<string[]>> loaded, Func<Task> release, Func<int> trim, Func<double> freeGb)
    {
        var before = freeGb();
        var models = (await loaded()).Length;
        await release();
        var trimmed = trim();
        await Task.Delay(500); // Windows moves trimmed and unloaded pages to the free list shortly after
        return Summary(before, freeGb(), models, trimmed);
    }

    internal static Task<string> FreeAsync() => FreeAsync(() => OllamaClient.LoadedModelsAsync(default), () => OllamaClient.ReleaseGpuAsync(), TrimOwnTree, () => ComputeHost.Memory().Available);

    /// <summary>Empties the working sets of this process and every process it started, directly or not. Returns how many were trimmed.</summary>
    internal static int TrimOwnTree()
    {
        var all = Process.GetProcesses();
        try
        {
            var parents = all.ToDictionary(p => p.Id, ExternalCli.ParentOf);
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

    /// <summary>The root and everything below it in a pid to parent-pid map. Pids reused by Windows after a parent exits are not followed past the root.</summary>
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

    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet", SetLastError = true)] private static extern bool EmptyWorkingSet(nint process);
}
