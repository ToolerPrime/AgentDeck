using System.IO;
using System.Text;
using AgentDeck;

// GGUF header reader, runtime planner and launch arguments. Synthetic files only; no llama-server is started.
internal static class RuntimePlanChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    private const long Gib = 1024L * 1024 * 1024;

    public static void Run()
    {
        var dir = Path.Combine(Path.GetTempPath(), "agentdeck-gguf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try { Metadata(dir); Planner(); Arguments(); }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    private static void Metadata(string dir)
    {
        var good = Path.Combine(dir, "tiny-8B.gguf");
        File.WriteAllBytes(good, Build(3, tensors: [[4096, 32], [64], [10, 20, 3]], tokens: 150_000));
        var info = GgufMetadata.Read(good);
        Check(info is not null && info.Architecture == "llama" && info.Name == "Tiny", "The reader returns architecture and name from a v3 header past a 150000-string tokenizer array");
        Check(info!.ContextLength == 131072 && info.BlockCount == 32 && info.EmbeddingLength == 4096 && info.HeadCount == 32 && info.HeadCountKv == 8 && info.FileType == 15,
            "The reader returns context length, blocks, embedding, heads, KV heads and file type");
        Check(info.ParameterCount == 4096 * 32 + 64 + 600 && info.TensorCount == 3, "The parameter count is the exact sum of the tensor shapes");
        Check(!info.HasVision, "A plain language model does not claim a vision projector");
        var v2 = Path.Combine(dir, "v2.gguf");
        File.WriteAllBytes(v2, Build(2, tensors: [[8]], tokens: 3));
        Check(GgufMetadata.Read(v2)?.ParameterCount == 8, "A v2 header is read too");
        var clip = Path.Combine(dir, "mmproj-x.gguf");
        File.WriteAllBytes(clip, Build(3, tensors: [[8]], tokens: 3, clip: true));
        Check(GgufMetadata.Read(clip)?.HasVision == true, "A vision projector is detected");

        var bytes = File.ReadAllBytes(good);
        var cut = Path.Combine(dir, "cut.gguf");
        File.WriteAllBytes(cut, bytes[..(bytes.Length / 2)]);
        Check(GgufMetadata.Read(cut) is null, "A truncated file gives null, not an exception");
        var magic = (byte[])bytes.Clone(); magic[0] = (byte)'X';
        var wrong = Path.Combine(dir, "magic.gguf"); File.WriteAllBytes(wrong, magic);
        Check(GgufMetadata.Read(wrong) is null, "A wrong magic gives null");
        var hugeTensors = (byte[])bytes.Clone(); BitConverter.GetBytes(ulong.MaxValue).CopyTo(hugeTensors, 8);
        var hugeKv = (byte[])bytes.Clone(); BitConverter.GetBytes(10_000_000UL).CopyTo(hugeKv, 16);
        File.WriteAllBytes(Path.Combine(dir, "t.gguf"), hugeTensors); File.WriteAllBytes(Path.Combine(dir, "k.gguf"), hugeKv);
        Check(GgufMetadata.Read(Path.Combine(dir, "t.gguf")) is null && GgufMetadata.Read(Path.Combine(dir, "k.gguf")) is null, "Absurd tensor and key counts give null");
        Check(GgufMetadata.Read(Path.Combine(dir, "missing.gguf")) is null && GgufMetadata.ReadCached(Path.Combine(dir, "missing.gguf")) is null, "A missing file gives null");
        var dims = Path.Combine(dir, "dims.gguf");
        File.WriteAllBytes(dims, Build(3, tensors: [[1, 1, 1, 1, 1, 1, 1, 1, 1]], tokens: 1));
        Check(GgufMetadata.Read(dims) is null, "A tensor with more than 8 dimensions gives null");
        Check(LocalInference.ParametersBillions(Path.Combine(dir, "nope-7B.gguf")) == 7, "An unreadable header falls back to the NB token in the file name");
    }

    private static GgufInfo Model8B(int context = 131072) =>
        new("llama", "x", context, 32, 4096, 32, 8, null, null, 15, 8_000_000_000, 291, false);

    private static void Planner()
    {
        var meta = Model8B();
        long file = 5 * Gib;
        var unknown = RuntimePlanner.Plan(meta, file, null, 32 * Gib);
        Check(unknown.ContextTokens == 16384 && !unknown.Measured && unknown.Fits && unknown.Reason.Contains("unknown"), "Unknown free VRAM keeps the 16384 context and says so");
        Check(RuntimePlanner.Plan(Model8B(8192), file, null, 32 * Gib).ContextTokens == 8192, "Unknown free VRAM still respects a smaller trained context");

        var roomy = RuntimePlanner.Plan(meta, file, 16 * Gib, 32 * Gib);
        Check(roomy.Fits && roomy.FullOffload && roomy.ContextTokens >= 8192 && roomy.ContextTokens <= 131072 && roomy.Measured, "16 GB free with an 8B model offloads fully with at least 8192 context");
        Check(RuntimePlanner.Plan(Model8B(8192), file, 16 * Gib, 32 * Gib).ContextTokens == 8192, "Context never exceeds the model's context length");

        var tight = RuntimePlanner.Plan(meta, file, 7 * Gib, 32 * Gib);
        Check(tight.FullOffload && tight.ContextTokens < roomy.ContextTokens && tight.ContextTokens >= 4096, "Tight VRAM shrinks the context before offloading fewer layers");
        var veryTight = RuntimePlanner.Plan(meta, file, (long)(4.5 * Gib), 32 * Gib);
        Check(veryTight.Fits && !veryTight.FullOffload && veryTight.GpuLayers is > 0 and < 32 && veryTight.ContextTokens == 4096, "Very tight VRAM offloads part of the layers at the floor context");
        Check(RuntimePlanner.Plan(meta, file, 16 * Gib, 32 * Gib, userContext: 4096).ContextTokens == 4096, "A user context override is respected");
        Check(RuntimePlanner.Plan(meta, file, 16 * Gib, 32 * Gib, ceiling: 8192).ContextTokens == 8192, "A per-model ceiling is respected");
        Check(RuntimePlanner.Plan(meta, file, 16 * Gib, 32 * Gib, userContext: 65536).ContextTokens <= 65536, "A user override above the automatic limit may be used but not exceeded");
        var none = RuntimePlanner.Plan(meta, 40 * Gib, 2 * Gib, 8 * Gib);
        Check(!none.Fits && none.Reason.Length > 0, "A model that cannot fit even in system memory is refused with a reason");
        Check(RuntimePlanner.Plan(null, file, 16 * Gib, 32 * Gib).Fits, "A model without readable metadata still gets a plan");

        var q8 = RuntimePlanner.KvBytesPerToken(meta, "q8_0");
        Check(RuntimePlanner.KvBytesPerToken(meta, "f16") == 2L * 32 * 8 * 128 * 2 && q8 < RuntimePlanner.KvBytesPerToken(meta, "f16") * 0.6, "KV bytes per token follow layers, KV heads and head size, and q8_0 about halves it");
        var smaller = RuntimePlanner.Smaller(roomy, meta, file, 16 * Gib, 32 * Gib);
        Check(smaller is not null && smaller.ContextTokens < roomy.ContextTokens, "After an allocation failure the next plan has a smaller context");
    }

    private static void Arguments()
    {
        var plain = LocalInference.PlanArgs(RuntimePlanner.Plan(Model8B(), 5 * Gib, null, 32 * Gib));
        Check(string.Join(' ', plain) == "--ctx-size 16384", "Without a GPU measurement only --ctx-size is passed, as before");
        var full = LocalInference.PlanArgs(new RuntimePlan(16384, null, true, 2048, "f16", true, "") { Measured = true });
        Check(string.Join(' ', full) == "--ctx-size 16384 --gpu-layers all --batch-size 2048", "A full offload passes --gpu-layers all and --batch-size");
        var part = LocalInference.PlanArgs(new RuntimePlan(4096, 20, false, 512, "q8_0", true, "") { Measured = true });
        Check(string.Join(' ', part) == "--ctx-size 4096 --gpu-layers 20 --batch-size 512 --cache-type-k q8_0 --cache-type-v q8_0 --flash-attn on", "A q8_0 KV cache passes both cache types and turns flash attention on");
        Check(LocalInference.LooksLikeAllocationFailure("ggml_vulkan: vk::Device::allocateMemory: ErrorOutOfDeviceMemory") && LocalInference.LooksLikeAllocationFailure("failed to allocate buffer of size 1")
            && !LocalInference.LooksLikeAllocationFailure("address already in use") && !LocalInference.LooksLikeAllocationFailure(null), "An out-of-memory exit is told apart from a port clash");
        Check(LocalInference.ServerKey.Of("a.gguf", 4096, part) != LocalInference.ServerKey.Of("a.gguf", 4096, full) && LocalInference.ServerKey.Of("a.gguf", 4096) == LocalInference.ServerKey.Of("A.GGUF", 4096), "Changed launch arguments change the server key");
        Check(!ProcessJobAssignsOffWindows(), "The process job is a no-op off Windows");
        if (OperatingSystem.IsWindows()) Check(SidecarIsInTheJob(), "A background server AgentDeck starts is in the job that ends it with the app");
    }

    private static bool SidecarIsInTheJob()
    {
        using var child = ProcessJob.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var job = (IntPtr)typeof(ProcessJob).GetField("job", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            return job != IntPtr.Zero && IsProcessInJob(child.Handle, job, out var inside) && inside;
        }
        finally { child.Kill(); }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] out bool inside);

    private static bool ProcessJobAssignsOffWindows()
    {
        if (OperatingSystem.IsWindows()) return false;
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return ProcessJob.Assign(self);
    }

    /// <summary>A GGUF file: a few scalar keys, a long string array to skip, and one tensor per shape in tensors.</summary>
    private static byte[] Build(int version, long[][] tensors, int tokens, bool clip = false)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        void Str(string s) { var b = Encoding.UTF8.GetBytes(s); w.Write((ulong)b.Length); w.Write(b); }
        var kvs = new List<Action>
        {
            () => { Str("general.architecture"); w.Write(8u); Str(clip ? "clip" : "llama"); },
            () => { Str("general.name"); w.Write(8u); Str("Tiny"); },
            () => { Str("general.file_type"); w.Write(4u); w.Write(15u); },
            () => { Str("llama.context_length"); w.Write(4u); w.Write(131072u); },
            () => { Str("llama.block_count"); w.Write(4u); w.Write(32u); },
            () => { Str("llama.embedding_length"); w.Write(4u); w.Write(4096u); },
            () => { Str("llama.attention.head_count"); w.Write(4u); w.Write(32u); },
            () => { Str("llama.attention.head_count_kv"); w.Write(4u); w.Write(8u); },
            () => { Str("tokenizer.ggml.tokens"); w.Write(9u); w.Write(8u); w.Write((ulong)tokens); for (var i = 0; i < tokens; i++) Str("tok" + i); },
            () => { Str("tokenizer.ggml.scores"); w.Write(9u); w.Write(6u); w.Write(3UL); w.Write(1f); w.Write(2f); w.Write(3f); }
        };
        if (clip) kvs.Add(() => { Str("clip.has_vision_encoder"); w.Write(7u); w.Write((byte)1); });
        w.Write(0x46554747u); w.Write((uint)version); w.Write((ulong)tensors.Length); w.Write((ulong)kvs.Count);
        foreach (var kv in kvs) kv();
        for (var i = 0; i < tensors.Length; i++)
        {
            Str("blk." + i + ".weight"); w.Write((uint)tensors[i].Length);
            foreach (var d in tensors[i]) w.Write((ulong)d);
            w.Write(0u); w.Write((ulong)(i * 64));
        }
        w.Write(new byte[256]);
        w.Flush();
        return ms.ToArray();
    }
}
