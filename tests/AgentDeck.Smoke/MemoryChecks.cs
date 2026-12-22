using System.Diagnostics;
using AgentDeck;

// The RAM button's optimiser: what it reports, and TrimOwnTree, which stays inside AgentDeck's own process tree and is all a click does.
// The advanced whole-PC trim (TrimAll, PurgeStandby) is not run here because it would touch the other apps on this PC.
internal static class MemoryChecks
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"FAIL: {message}");
        Console.WriteLine($"PASS: {message}");
    }

    public static async Task RunAsync()
    {
        Require(MemoryOptimizer.Low(3.9) && !MemoryOptimizer.Low(4.1) && !MemoryOptimizer.Low(0), "Low memory is under 4 GB free; an unreadable 0 is not a warning");
        Require(MemoryOptimizer.Label(5.94) == "RAM 5.9 GB" && MemoryOptimizer.Label(0) == "RAM", "The button shows free RAM to one decimal");

        var parents = new Dictionary<int, int> { [10] = 1, [11] = 10, [12] = 11, [13] = 1, [14] = 13, [0] = 0 };
        var tree = MemoryOptimizer.Descendants(10, parents);
        Require(tree.SetEquals([10, 11, 12]), "Only the root and its children and grandchildren are trimmed, never siblings or other apps");

        var released = false;
        var free = new Queue<double>([5.0, 8.2]);
        var summary = await MemoryOptimizer.FreeAsync(() => Task.FromResult(new[] { "qwen4" }), () => { released = true; return Task.FromResult<string[]?>(null); }, () => 3, () => free.Dequeue());
        Require(released && summary.StartsWith("Freed 3.2 GB: unloaded 1 model, trimmed 3 processes. 8.2 GB free now."), "Freeing unloads models, trims, and reports what it freed");
        summary = await MemoryOptimizer.FreeAsync(() => Task.FromResult(Array.Empty<string>()), () => Task.FromResult<string[]?>([]), () => 1, () => 6);
        Require(summary.StartsWith("Freed 0.0 GB: no model was loaded, trimmed 1 process."), "Nothing loaded is reported plainly and never as negative");
        summary = await MemoryOptimizer.FreeAsync(() => Task.FromResult(new[] { "qwen4", "other-app-model" }), () => Task.FromResult<string[]?>(["qwen4"]), () => 1, () => 6);
        Require(summary.Contains("unloaded 1 model, left 1 model other apps loaded in Ollama"), "A click unloads only AgentDeck's own Ollama models and says what it left for other apps: " + summary);
        Require(OllamaClient.Unloadable(["mine", "theirs"], shared: false, ["mine"]).SequenceEqual(["mine"]) && OllamaClient.Unloadable(["mine", "theirs"], shared: true, ["mine"]).Length == 2,
            "Shared Ollama unload touches other apps' models only when asked for explicitly");
        Require(LocalServers.UnloadArgs(all: true, running: true, own: "agentdeck-1")!.SequenceEqual(["unload", "--all"]) && LocalServers.UnloadArgs(true, true, null) is ["unload", "--all"]
            && LocalServers.UnloadArgs(true, false, null) is null && LocalServers.UnloadArgs(false, true, "agentdeck-1")!.SequenceEqual(["unload", "agentdeck-1"]) && LocalServers.UnloadArgs(false, true, null) is null,
            "Quit unloads every LM Studio model, a model switch only AgentDeck's own, and a closed LM Studio is not started to ask it");

        var (trim, purge) = MemoryOptimizer.Scope(wholePc: false);
        Require(trim.Method.Name == nameof(MemoryOptimizer.TrimOwnTree) && purge is null && MemoryOptimizer.Tip(8, 32, []).Contains("AgentDeck's own processes"),
            "A click trims AgentDeck's own processes only and never the standby cache");
        (trim, purge) = MemoryOptimizer.Scope(wholePc: true);
        Require(trim.Method.Name == nameof(MemoryOptimizer.TrimAll) && purge?.Method.Name == nameof(MemoryOptimizer.PurgeStandby), "The whole-PC trim exists only behind its own explicit choice");
        // A real second process: started by us it is in the tree, and its own pid alone never pulls in its parent.
        using (var child = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "ping -n 20 127.0.0.1 >nul" }, CreateNoWindow = true, UseShellExecute = false })!)
        {
            var live = Process.GetProcesses();
            var map = live.ToDictionary(p => p.Id, ExternalCli.ParentOf);
            foreach (var p in live) p.Dispose();
            var ours = MemoryOptimizer.Descendants(Environment.ProcessId, map);
            var explorer = Process.GetProcessesByName("explorer").FirstOrDefault()?.Id;
            var inTree = ours.Contains(child.Id);
            child.Kill(true);
            Require(inTree && (explorer is null || !ours.Contains(explorer.Value)) && ours.Count < map.Count, $"Against the real process list the trim covers {ours.Count} of {map.Count} processes: ours, not the rest of the PC");
        }

        using var me = Process.GetCurrentProcess();
        var before = me.WorkingSet64;
        var trimmed = MemoryOptimizer.TrimOwnTree();
        me.Refresh();
        Require(trimmed >= 1 && me.WorkingSet64 <= before, $"A real trim of this process works without admin ({before / 1048576} MB -> {me.WorkingSet64 / 1048576} MB)");
    }
}
