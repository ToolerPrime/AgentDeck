using System.Diagnostics;
using AgentDeck;

// The RAM button's optimiser: what it reports, and TrimOwnTree, which stays inside AgentDeck's own process tree. The button itself trims every
// process this user can open (TrimAll); that is not run here because it would touch the other apps on this PC.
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
        var summary = await MemoryOptimizer.FreeAsync(() => Task.FromResult(new[] { "qwen4" }), () => { released = true; return Task.CompletedTask; }, () => 3, () => free.Dequeue());
        Require(released && summary.StartsWith("Freed 3.2 GB: unloaded 1 model, trimmed 3 processes. 8.2 GB free now."), "Freeing unloads models, trims, and reports what it freed");
        summary = await MemoryOptimizer.FreeAsync(() => Task.FromResult(Array.Empty<string>()), () => Task.CompletedTask, () => 1, () => 6);
        Require(summary.StartsWith("Freed 0.0 GB: no model was loaded, trimmed 1 process."), "Nothing loaded is reported plainly and never as negative");

        using var me = Process.GetCurrentProcess();
        var before = me.WorkingSet64;
        var trimmed = MemoryOptimizer.TrimOwnTree();
        me.Refresh();
        Require(trimmed >= 1 && me.WorkingSet64 <= before, $"A real trim of this process works without admin ({before / 1048576} MB -> {me.WorkingSet64 / 1048576} MB)");
    }
}
