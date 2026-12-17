namespace AgentDeck;

/// <summary>How the managed llama-server should be launched. GpuLayers is null when llama.cpp's own default offload is left alone.</summary>
internal sealed record RuntimePlan(int ContextTokens, int? GpuLayers, bool FullOffload, int BatchSize, string KvCacheType, bool Fits, string Reason)
{
    /// <summary>False when free VRAM was unknown and the plan is today's fixed behaviour.</summary>
    public bool Measured { get; init; }
}

/// <summary>Pure sizing of a model's context, GPU offload, batch and KV cache from its GGUF header and the memory that is free now.
/// It never exceeds the model's own context length, a per-model ceiling or the user's override, and it shrinks context before it offloads fewer layers.</summary>
internal static class RuntimePlanner
{
    internal const int DefaultContext = 16384, AutoCeiling = 32768, MinContext = 4096, PreferredContext = 8192, DefaultBatch = 2048, SmallBatch = 512;
    internal const long Mib = 1024 * 1024;
    private const double Q8Bytes = 34d / 32d; // q8_0 stores 32 values in 34 bytes
    private const long FallbackKvBytesPerToken = 160 * 1024, RamHeadroom = 1024 * Mib;

    public static RuntimePlan Plan(GgufInfo? meta, long fileBytes, long? freeVramBytes, long freeRamBytes,
        int? userContext = null, int? ceiling = null, double marginFraction = 0.10, long marginBytes = 512 * Mib)
    {
        var upper = userContext is > 0 ? userContext.Value : AutoCeiling;
        if (meta?.ContextLength is { } trained and > 0) upper = (int)Math.Min(upper, Math.Min(trained, int.MaxValue));
        if (ceiling is > 0) upper = Math.Min(upper, ceiling.Value);
        upper = Math.Max(upper, 256);

        if (freeVramBytes is not { } free || free <= 0)
        {
            var context = Math.Min(DefaultContext, upper);
            return new RuntimePlan(context, null, false, DefaultBatch, "f16", true,
                $"Free GPU memory is unknown, so the server keeps the default offload with a {context}-token context.");
        }

        var layers = Math.Max(meta?.BlockCount ?? 32, 1);
        var usable = free - (long)(free * marginFraction) - marginBytes;
        var floor = Math.Min(MinContext, upper);
        var kvTypes = new[] { "f16", "q8_0" };

        // Full offload: the largest context at least PreferredContext that fits, f16 before q8_0 at each size.
        foreach (var context in Sizes(upper, floor))
            foreach (var kv in kvTypes)
            {
                var batch = context < PreferredContext ? SmallBatch : DefaultBatch;
                if (fileBytes + KvBytes(meta, context, kv) + Compute(batch) <= usable)
                    return new RuntimePlan(context, null, true, batch, kv, true,
                        $"Full offload at {context} tokens with a {kv} KV cache fits in free GPU memory.") { Measured = true };
            }

        // Partial offload at the floor context with the compact KV cache, as many layers as the free GPU memory holds.
        const string Kv = "q8_0";
        var smallBatch = SmallBatch;
        var kvAll = KvBytes(meta, floor, Kv);
        var weightPerLayer = fileBytes * 0.95 / layers;
        var perLayer = weightPerLayer + (double)kvAll / layers;
        var gpuLayers = (int)Math.Clamp(Math.Floor((usable - Compute(smallBatch) - fileBytes * 0.05) / perLayer), 0, layers - 1);
        var gpuBytes = gpuLayers * perLayer;
        var cpuBytes = fileBytes + kvAll - gpuBytes;
        if (cpuBytes > freeRamBytes - RamHeadroom)
            return new RuntimePlan(floor, gpuLayers, false, smallBatch, Kv, false,
                $"The model needs about {cpuBytes / Mib} MiB of system memory beside {gpuLayers} GPU layers and only {Math.Max(0, freeRamBytes - RamHeadroom) / Mib} MiB is free.") { Measured = true };
        return new RuntimePlan(floor, gpuLayers, false, smallBatch, Kv, true,
            $"Not enough free GPU memory for a full offload, so {gpuLayers} of {layers} layers go to the GPU at {floor} tokens.") { Measured = true };
    }

    /// <summary>The plan to try after an allocation failure: half the context, and less free GPU memory once the context is already at its floor. Null when there is nothing smaller.</summary>
    public static RuntimePlan? Smaller(RuntimePlan failed, GgufInfo? meta, long fileBytes, long? freeVramBytes, long freeRamBytes, int? userContext = null, int? ceiling = null)
    {
        if (failed.ContextTokens <= 2048 && failed.GpuLayers == 0) return null;
        var next = Math.Min(ceiling ?? int.MaxValue, Math.Max(failed.ContextTokens / 2, 2048));
        var vram = freeVramBytes is { } f && f > 0 ? (long)(f * 0.85) : (long?)null;
        var plan = Plan(meta, fileBytes, vram, freeRamBytes, userContext, next);
        return plan.ContextTokens < failed.ContextTokens || plan.GpuLayers < failed.GpuLayers || (failed.GpuLayers is null && plan.GpuLayers is not null) ? plan : null;
    }

    /// <summary>KV cache bytes per token: keys plus values for every layer's KV heads.</summary>
    internal static long KvBytesPerToken(GgufInfo? meta, string kv)
    {
        if (meta?.BlockCount is not { } layers || meta.HeadCountKv is not { } kvHeads || kvHeads <= 0)
            return kv == "q8_0" ? (long)(FallbackKvBytesPerToken / 2 * Q8Bytes) : FallbackKvBytesPerToken;
        var keyLength = meta.KeyLength ?? (meta.EmbeddingLength is { } e && meta.HeadCount is { } h && h > 0 ? e / h : 128);
        var valueLength = meta.ValueLength ?? keyLength;
        var bytes = kv == "q8_0" ? Q8Bytes : 2d;
        return (long)Math.Ceiling((double)layers * kvHeads * (keyLength + valueLength) * bytes);
    }

    private static long KvBytes(GgufInfo? meta, int context, string kv) => KvBytesPerToken(meta, kv) * context;

    private static long Compute(int batch) => 256 * Mib + batch * 128L * 1024;

    /// <summary>The context sizes to try, largest first: the upper bound itself, then powers of two below it down to the floor.</summary>
    internal static IEnumerable<int> Sizes(int upper, int floor)
    {
        yield return upper;
        for (var size = 1 << (31 - int.LeadingZeroCount(upper)); size >= floor; size >>= 1)
            if (size < upper) yield return size;
        if (floor < upper && floor != 0 && (floor & (floor - 1)) != 0) yield return floor;
    }
}
