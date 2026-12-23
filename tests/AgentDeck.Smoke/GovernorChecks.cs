using AgentDeck;

/// <summary>ResourceGovernor admission against a fake sampler, plus one live reading of this PC.</summary>
internal static class GovernorChecks
{
    public static async Task RunAsync()
    {
        static ResourceSample Sample(double vramFree = 12, double cpu = 10, double ramFree = 24, params string[] loaded) => new(DateTimeOffset.Now, cpu, 32, ramFree, 16, vramFree, null, null, loaded);
        static ResourceGovernor Make(ResourceSample sample, ResourceProfile profile = ResourceProfile.Balanced) => new(_ => Task.FromResult(sample with { At = DateTimeOffset.Now }), profile);
        static async Task<bool> Waits(Task task) { await Task.Delay(150); return !task.IsCompleted; }

        var g = Make(Sample());
        var first = await g.AdmitAsync(new("first", true, 4, Model: "a"), default);
        var second = g.AdmitAsync(new("second", true, 2, Model: "b"), default);
        Require(await Waits(second) && g.Queued.Count == 1 && g.Active.Count == 1, "A second local need waits while the first holds the only local slot");
        Require(g.Refusal(new("third", true, 1))?.StartsWith("Queue:") == true && g.Refusal(new("cloud", false)) is null, "A later local need queues behind the waiting one; a non-local need does not");
        first.Dispose();
        using var second1 = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Require(g.Queued.Count == 0 && g.Active.Single().Label == "second", "Disposing the first lease admits the waiting need");

        g = Make(Sample(vramFree: 1, loaded: "llama"));
        await g.RefreshAsync(default);
        Require(g.Refusal(new("new", true, 6, Model: "qwen"))?.StartsWith("GPU memory: needs 6.0 GB") == true, "Saturated GPU memory blocks a model that is not loaded");
        using (await g.AdmitAsync(new("warm", true, 6, Model: "llama"), default).WaitAsync(TimeSpan.FromSeconds(5)))
            Require(g.Active.Single().VramGb == 0, "An already-loaded model is admitted and claims no extra GPU memory");

        g = Make(Sample(vramFree: 12), ResourceProfile.Performance);
        using (await g.AdmitAsync(new("big", true, 8, Model: "a"), default))
            Require(g.Refusal(new("big2", true, 8, Model: "b")) == "GPU memory: needs 8.0 GB, 3.0 GB free after the 1.0 GB reserve", "A lease admitted after the sample reduces effective free GPU memory");

        try { await g.AdmitAsync(new("huge", true, 30), default); Require(false, "An impossible need throws"); }
        catch (InvalidOperationException ex) { Require(ex.Message.StartsWith("GPU memory: needs 30.0 GB, but the card has 16.0 GB") && g.Queued.Count == 0, "A need larger than the card throws with the reason instead of waiting"); }

        var eco = ResourceGovernor.LimitsFor(ResourceProfile.Eco);
        var perf = ResourceGovernor.LimitsFor(ResourceProfile.Performance);
        var max = ResourceGovernor.LimitsFor(ResourceProfile.Unrestricted);
        Require(eco != perf && eco.MaxLocal == 1 && perf.MaxLocal == 2 && eco.RamReserveGb > perf.RamReserveGb && eco.CpuCeiling < perf.CpuCeiling, "Eco and Performance limits differ");
        Require(max.RamReserveGb > 0 && max.VramReserveGb > 0 && max.CpuCeiling < 100, "Unrestricted still keeps safety reserves");

        g = Make(Sample(vramFree: 0), ResourceProfile.Eco);
        var a = await g.AdmitAsync(new("cloud1", false, 50), default);
        using var b = await g.AdmitAsync(new("cloud2", false, 50), default);
        var c = g.AdmitAsync(new("cloud3", false, 50), default);
        Require(await Waits(c) && g.Refusal(new("cloud4", false))!.StartsWith("Queue:"), "Non-local needs ignore GPU memory but obey the parallel limit");
        a.Dispose();
        (await c.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        Require(g.Refusal(new("cloud4", false)) is null, "A freed parallel slot admits the queued non-local need");

        g = Make(Sample());
        using (await g.AdmitAsync(new("holder", true, 1), default))
        {
            using var cancel = new CancellationTokenSource();
            var queued = g.AdmitAsync(new("cancelled", true, 1), cancel.Token);
            await Waits(queued);
            cancel.Cancel();
            try { await queued.WaitAsync(TimeSpan.FromSeconds(5)); Require(false, "Cancelling a queued need throws"); }
            catch (OperationCanceledException) { Require(g.Queued.Count == 0, "Cancelling while queued removes the need from the queue"); }
        }

        g = Make(Sample(cpu: 95));
        await g.RefreshAsync(default);
        Require(g.Refusal(new("cpu", true)) == "CPU: 95% busy, the ceiling is 80%", "A busy CPU refusal names the CPU");
        g = Make(Sample(ramFree: 7));
        await g.RefreshAsync(default);
        Require(g.Refusal(new("ram", true, RamGb: 4)) == "RAM: needs 4.0 GB, 1.0 GB free after the 6.0 GB reserve", "A RAM refusal names RAM");

        g = Make(Sample(vramFree: 0.5, ramFree: 4));
        await g.RefreshAsync(default);
        Require(g.Refusal(new("Local model", true)) is null, "A chat that states no size is not held when memory is under the reserve");

        var live = await ResourceGovernor.Shared.RefreshAsync(default);
        Console.WriteLine($"LIVE: VRAM {live.VramFreeGb:0.0} GB free of {live.VramTotalGb:0.0} GB, GPU {live.GpuPercent?.ToString("0.0") ?? "n/a"}%, CPU {live.CpuPercent:0.0}%, RAM {live.RamFreeGb:0.0} of {live.RamTotalGb:0.0} GB free, loaded [{string.Join(", ", live.LoadedModels)}]");
        Require(live.RamTotalGb > 0, "The real sampler reads this PC's RAM");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
