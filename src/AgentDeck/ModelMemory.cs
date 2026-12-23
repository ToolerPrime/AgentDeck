using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

/// <summary>One way to run a local model: how much conversation it holds, what that takes on the graphics card, and how many layers go there (null: all of them).</summary>
internal sealed record ModelFit(int Context, double VramGb, int? GpuLayers = null);

/// <summary>
/// What a local model takes on the graphics card. The size Ollama reported the last time it was loaded wins; before that it is worked out from the file,
/// its quantization included, and the model's own shape. A file size with a flat surcharge called a model that fits too big for the card.
/// </summary>
internal static class ModelMemory
{
    private const double Gib = 1073741824d;
    private const double Beside = 0.25;     // measured: the card holds about this much more than Ollama reports
    private const double Unmeasured = 0.6;  // working buffers of a model that was never loaded here
    private static readonly object Gate = new();
    private static Dictionary<string, long>? seen; // "name|context" to bytes

    internal static string? File { get; set; } = Path.Combine(LocalInference.DataDirectory, "model-memory.json");
    private static string Key(string name, int context) => name + "|" + context;

    private static Dictionary<string, long> Seen()
    {
        if (seen is not null) return seen;
        try { if (File is { } path && System.IO.File.Exists(path)) seen = JsonSerializer.Deserialize<Dictionary<string, long>>(System.IO.File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return seen ??= [];
    }

    /// <summary>Forgets what was read, so a test can use its own file.</summary>
    internal static void Reset(string? file) { lock (Gate) { File = file; seen = null; } }

    /// <summary>Notes a loaded model from Ollama's own list. Split over card and processor it needs extra buffers, about a twentieth, that it does not need whole.</summary>
    internal static void Observe(string name, int context, long bytes, long onCard)
    {
        if (context <= 0 || bytes <= 0 || onCard <= 0) return;
        if (onCard < bytes) bytes = (long)(bytes * 0.95);
        lock (Gate)
        {
            var all = Seen();
            if (all.TryGetValue(Key(name, context), out var known) && Math.Abs(known - bytes) < known / 100) return;
            all[Key(name, context)] = bytes;
            if (all.Count > 200) all.Remove(all.Keys.First());
            try { if (File is { } path) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); System.IO.File.WriteAllText(path, JsonSerializer.Serialize(all)); } }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // measured again next time
        }
    }

    /// <summary>GB of graphics memory this model takes at a context size.</summary>
    internal static double Need(LocalModel model, int context)
    {
        var weights = model.Bytes / Gib;
        var perToken = model.KvBytesPerToken > 0 ? model.KvBytesPerToken : 160 * 1024L;
        lock (Gate)
        {
            // Ultron and Hermes run it under AgentDeck's own names, which share the weights. The nearest larger context measured is the safest start.
            var names = OllamaClient.NamesOf(model.Name);
            var measured = Seen().Select(s => (Name: s.Key[..s.Key.LastIndexOf('|')], Context: int.TryParse(s.Key[(s.Key.LastIndexOf('|') + 1)..], out var c) ? c : 0, s.Value))
                .Where(s => names.Any(n => s.Name == n || n.EndsWith(':') && s.Name.StartsWith(n, StringComparison.Ordinal)) && s.Value / Gib > weights * 0.6 && s.Value / Gib < weights * 2)
                .OrderBy(s => s.Context < context).ThenBy(s => Math.Abs(s.Context - context)).FirstOrDefault();
            // Between two sizes the shape gives the difference; half of it when shrinking, because the cache may be stored compactly.
            if (measured.Value > 0) return measured.Value / Gib + Beside + (context - measured.Context) * perToken / Gib * (context < measured.Context ? 0.5 : 1);
        }
        return weights + perToken * (double)context / Gib + Unmeasured;
    }

    /// <summary>The sizes to try, largest first: less conversation before fewer layers, because a model partly on the processor runs at half speed or less.</summary>
    internal static ModelFit[] Fits(LocalModel model, params int[] contexts) =>
        [.. contexts.Where(c => model.ContextTokens <= 0 || c <= model.ContextTokens).DefaultIfEmpty(contexts[^1]).Select(c => new ModelFit(c, Need(model, c)))];

    /// <summary>
    /// The first size that fits in vramFree, else the smallest one with part of its layers in system memory, else null. At least half has to fit on the card.
    /// The number of layers is what keeps the reserve: left to itself, Ollama fills the card.
    /// </summary>
    internal static ModelFit? Choose(IReadOnlyList<ModelFit> fits, int layers, double vramFree, double ramFree)
    {
        if (fits.Count == 0) return null;
        if (fits.FirstOrDefault(f => f.VramGb <= vramFree) is { } whole) return whole;
        var last = fits[^1];
        if (layers <= 0 || vramFree < last.VramGb / 2 || last.VramGb - vramFree > ramFree) return null;
        return last with { VramGb = vramFree, GpuLayers = Math.Max(1, (int)((layers + 1) * vramFree / last.VramGb) - 1) };
    }

    /// <summary>Bytes of conversation cache per token, from the model's own description; 0 when it does not say. Only every nth layer keeps one in a hybrid model.</summary>
    internal static long KvBytesPerToken(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Object) return 0;
        long Number(string end) => info.EnumerateObject().Where(p => Regex.IsMatch(p.Name, @"^[^.]+\." + Regex.Escape(end) + "$") && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out _)).Select(p => p.Value.GetInt64()).FirstOrDefault();
        var (layers, heads, kvHeads) = (Number("block_count"), Number("attention.head_count"), Number("attention.head_count_kv"));
        if (layers <= 0 || kvHeads <= 0) return 0;
        var key = Number("attention.key_length") is > 0 and var k ? k : heads > 0 ? Number("embedding_length") / heads : 0;
        var value = Number("attention.value_length") is > 0 and var v ? v : key;
        var every = Math.Max(1, Number("full_attention_interval"));
        return (layers + every - 1) / every * kvHeads * (key + value) * 2;
    }

    internal static int Layers(JsonElement info) => info.ValueKind != JsonValueKind.Object ? 0 :
        info.EnumerateObject().Where(p => Regex.IsMatch(p.Name, @"^[^.]+\.block_count$") && p.Value.ValueKind == JsonValueKind.Number).Select(p => p.Value.TryGetInt32(out var n) ? n : 0).FirstOrDefault();
}
