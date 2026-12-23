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

        await Memory((s, p) => Make(s, p), Sample());

        var live = await ResourceGovernor.Shared.RefreshAsync(default);
        Console.WriteLine($"LIVE: VRAM {live.VramFreeGb:0.0} GB free of {live.VramTotalGb:0.0} GB, GPU {live.GpuPercent?.ToString("0.0") ?? "n/a"}%, CPU {live.CpuPercent:0.0}%, RAM {live.RamFreeGb:0.0} of {live.RamTotalGb:0.0} GB free, loaded [{string.Join(", ", live.LoadedModels)}]");
        Require(live.RamTotalGb > 0, "The real sampler reads this PC's RAM");
    }

    /// <summary>What a model takes on the card, with numbers measured on a 16 GB card: a 12.9 GB file that needs 12.0 GiB with a 32k context.</summary>
    static async Task Memory(Func<ResourceSample, ResourceProfile, ResourceGovernor> make, ResourceSample sample)
    {
        const double gib = 1073741824d;
        var file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "agentdeck-memory-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        var before = ModelMemory.File;
        try
        {
            ModelMemory.Reset(file);
            using var shape = System.Text.Json.JsonDocument.Parse("""{"qwen35.block_count":65,"qwen35.attention.head_count":32,"qwen35.attention.head_count_kv":4,"qwen35.attention.key_length":256,"qwen35.attention.value_length":256,"qwen35.full_attention_interval":4,"qwen35.vision.block_count":27}""");
            Require(ModelMemory.KvBytesPerToken(shape.RootElement) == 17 * 4 * 512 * 2 && ModelMemory.Layers(shape.RootElement) == 65, "The cache size comes from the model's own shape: every 4th layer of a hybrid model, not its picture part");
            var model = new LocalModel("qwen:iq3", ["completion"], Bytes: (long)(11.2 * gib), ContextTokens: 262144) { KvBytesPerToken = ModelMemory.KvBytesPerToken(shape.RootElement), Layers = 65 };
            var need = ModelMemory.Need(model, 32768);
            Require(need > 13 && need < 14.6 && ModelMemory.Need(model, 16384) < need, $"A model never loaded here is worked out from its file and shape ({need:0.0} GB)");
            ModelMemory.Observe("qwen:iq3", 32768, (long)(12.0 * gib), (long)(12.0 * gib));
            ModelMemory.Reset(file);
            Require(Math.Abs(ModelMemory.Need(model, 32768) - 12.25) < 0.01, "What Ollama reported last time is remembered across restarts and wins over the estimate");
            Require(OllamaClient.ContextCeiling(model, 13.3) == 16384 && OllamaClient.ContextCeiling(model, 14) == 32768 && OllamaClient.ContextCeiling(model, 6) == 2048 && OllamaClient.ContextCeiling(model with { KvBytesPerToken = 0 }, 13.3) == 2048,
                "A plan or chat gets the room the model's real size leaves, not what a flat estimate per token leaves");
            ModelMemory.Observe("qwen:iq3", 16384, (long)(300 * gib), (long)(300 * gib));
            Require(ModelMemory.Need(model, 16384) < 13, "A size that cannot belong to this file is ignored");

            var fits = ModelMemory.Fits(model, 32768, 24576, 16384);
            Require(fits.Length == 3 && ModelMemory.Choose(fits, 65, 14, 20) is { Context: 32768, GpuLayers: null }, "With room, the largest context runs whole on the card");
            Require(ModelMemory.Choose(fits, 65, fits[1].VramGb + 0.01, 20) is { Context: 24576, GpuLayers: null }, "A little short, it holds less conversation before anything leaves the card");
            var part = ModelMemory.Choose(fits, 65, 10, 20);
            Require(part is { Context: 16384, VramGb: 10, GpuLayers: > 40 and < 65 } && part.GpuLayers < 66 * 10 / fits[2].VramGb, $"Short of that, some layers stay in system memory and the reserve is kept ({part?.GpuLayers} of 66)");
            Require(ModelMemory.Choose(fits, 65, 4, 20) is null && ModelMemory.Choose(fits, 65, 10, 0.5) is null && ModelMemory.Choose(fits, 0, 10, 20) is null, "Not when over half would leave the card, system memory is short, or the server decides that itself");

            ResourceNeed Task(string label) => new(label, true, fits[0].VramGb, 2, "qwen:iq3") { Fits = fits, Layers = 65 };
            var g = make(sample with { VramFreeGb = 14.0 }, ResourceProfile.Balanced);
            using (await g.AdmitAsync(Task("lead"), default).WaitAsync(TimeSpan.FromSeconds(5)))
                Require(g.FitFor("qwen:iq3") is { GpuLayers: null } fit && fit.VramGb <= 12.5, "The model that was refused as too big is admitted under Balanced, with its 1.5 GB reserve kept");
            g = make(sample with { VramFreeGb = 1.5, HeldVramGb = 12, LoadedModels = ["other:9b"] }, ResourceProfile.Balanced);
            using (await g.AdmitAsync(Task("swap"), default).WaitAsync(TimeSpan.FromSeconds(5))) Require(g.Active.Count == 1, "Memory an idle Ollama model holds counts as free, because Ollama puts it out");
            g = make(sample with { VramFreeGb = 1.5, HeldVramGb = 12, LoadedModels = [OllamaClient.NamesOf("qwen:iq3")[2] + "32k"] }, ResourceProfile.Balanced);
            using (await g.AdmitAsync(Task("again"), default).WaitAsync(TimeSpan.FromSeconds(5))) Require(g.Active.Single() is { VramGb: 0, Fit: null }, "A model loaded under Ultron's own name for it is recognised as loaded");
        }
        finally { ModelMemory.Reset(before); System.IO.File.Delete(file); }
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
