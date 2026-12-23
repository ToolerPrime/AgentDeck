using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

/// <summary>What one local model really did when asked to use a tool, apart from what its runtime advertises.</summary>
/// <param name="Fingerprint">Model digest (Ollama), file size and date (GGUF) or server address, plus the runtime version: a change re-probes.</param>
/// <param name="TypedCall">Called the offered function with an integer argument of the right value.</param>
/// <param name="FollowUp">Read the tool's result on the next turn and answered from it.</param>
/// <param name="MultiCall">Made two separate calls when asked to (one turn or two).</param>
/// <param name="Vision">Named the colour of a picture-only test image; null when vision is not advertised or not tested.</param>
internal sealed record ProbeResult(string ModelId, string Fingerprint, string Runtime, bool ToolsAdvertised, bool? TypedCall, bool? FollowUp, bool? MultiCall,
    bool VisionAdvertised, bool? Vision, int InvalidCalls, double Seconds, DateTimeOffset At)
{
    /// <summary>Tools count as working only when a typed call and the follow-up both worked. Multiple calls are reported, not required.</summary>
    public bool ToolsWork => TypedCall == true && FollowUp == true;
}

/// <summary>
/// First-use check (VerifyToolCalls, with optional extended testing via ProbeLocalModels) that a local model's advertised tool calling and vision really work, run once
/// on first use of a model and again when its digest, file or runtime version changes. Results are kept per exact model, never per
/// family, so one bad quantisation does not strip tools from its siblings. A manual override wins, with a warning, either way.
/// Ollama, managed GGUF and local servers are probed separately because they render and parse tool calls differently.
/// </summary>
internal static class CapabilityProbe
{
    public const string StoreKey = "capability-probes", OverrideKey = "capability-overrides";
    public static Func<bool> QuickCheck { get; set; } = () => false;
    public static Func<bool> Enabled { get; set; } = () => false;
    public static DeckStore? Store { get; set; }
    private static readonly ConcurrentDictionary<string, ProbeResult> Known = new();
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    /// <summary>Owner overrides by model id: the capabilities to use whatever was advertised or probed. Shown with a warning in the UI.</summary>
    public static Dictionary<string, string[]> Overrides { get; set; } = [];

    // 16x16 solid red PNG: the vision probe's only content, so no page text or other cue gives the answer away.
    private static readonly byte[] RedSquare = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAAAF0lEQVR4nGP4z8BAEiJN9aiGUQ1DSgMAkPn/Afnh+ngAAAAASUVORK5CYII=");

    public static string Runtime(LocalModel m) => m.GgufPath is not null ? "gguf" : m.Server is not null ? "server" : "ollama";

    public static string Fingerprint(LocalModel m, string runtimeVersion = "")
    {
        if (m.GgufPath is { } path && File.Exists(path)) { var info = new FileInfo(path); return $"gguf:{info.Length}:{info.LastWriteTimeUtc.Ticks}|{runtimeVersion}"; }
        if (m.Server is { } server) return $"server:{server.Base}{m.Name}|{runtimeVersion}";
        return $"ollama:{m.Digest ?? m.Name}|{runtimeVersion}";
    }

    public static void Load(DeckStore store)
    {
        Store = store;
        foreach (var r in store.Load<List<ProbeResult>>(StoreKey, [])) Known[r.ModelId] = r;
        Overrides = store.Load<Dictionary<string, string[]>>(OverrideKey, []);
    }

    public static ProbeResult? Cached(LocalModel m, string runtimeVersion = "") => Known.TryGetValue(m.Id, out var r) && r.Fingerprint == Fingerprint(m, runtimeVersion) ? r : null;

    /// <summary>The capabilities to route by: an owner override; else the advertised list minus what a probe of this exact build showed broken.</summary>
    public static LocalModel Apply(LocalModel m, ProbeResult? probe, IReadOnlyDictionary<string, string[]>? overrides = null)
    {
        if (overrides?.TryGetValue(m.Id, out var forced) == true) return m with { Capabilities = forced };
        if (probe is null) return m;
        var caps = m.Capabilities.AsEnumerable();
        if (probe.ToolsAdvertised && probe.TypedCall is not null && !probe.ToolsWork) caps = caps.Where(c => c != "tools");
        if (probe.VisionAdvertised && probe.Vision == false) caps = caps.Where(c => c != "vision");
        return m with { Capabilities = caps.ToArray() };
    }

    public static LocalModel[] Apply(LocalModel[] models) => models.Select(m => Apply(m, Cached(m), Overrides)).ToArray();

    /// <summary>Before a tool task: when probing is on and this build has no result yet, probe it. A model that cannot really call tools
    /// stops here with a missing-tool error, so routing moves on before any side effect.</summary>
    public static async Task EnsureToolsAsync(LocalModel model, Func<LocalModel, IEnumerable<object>, object[], CancellationToken, Task<(JsonElement, int?, int?)>> chat, CancellationToken ct)
    {
        var extended = Enabled();
        if (Overrides.ContainsKey(model.Id) || (!extended && (!QuickCheck() || UsagePreference.PaidApi(model) || RuntimeAttestation.RemoteModelName(model.Name)))) return;
        var result = Cached(model);
        bool NeedsTest(ProbeResult? previous) => previous is null || extended && previous.ToolsWork && previous.MultiCall is null;
        if (NeedsTest(result))
        {
            await OneAtATime.WaitAsync(ct);
            try
            {
                result = Cached(model);
                if (NeedsTest(result))
                {
                    result = await RunAsync(model, chat, null, ct, quick: !extended);
                    Remember(result);
                }
            }
            finally { OneAtATime.Release(); }
        }
        if (result?.ToolsWork != true) throw new InvalidOperationException($"{model.Name} does not support tools in practice: it advertises them but did not complete a real tool call when AgentDeck checked this build. Pick another model, or set an override if you know better.");
    }

    public static void Remember(ProbeResult result)
    {
        Known[result.ModelId] = result;
        Store?.Save(StoreKey, Known.Values.OrderBy(r => r.ModelId).ToList());
    }

    private static readonly object[] Tools =
    [
        new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "record_number", ["description"] = "Stores one whole number.",
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["n"] = new JsonObject { ["type"] = "integer" } }, ["required"] = new JsonArray("n") } } }
    ];

    private static IEnumerable<(string Name, JsonNode? Args)> Calls(JsonElement message) => message.Get("tool_calls").Items().Select(c =>
    {
        var f = c.Get("function");
        var raw = f.Get("arguments");
        JsonNode? args = null;
        try { args = raw.ValueKind == JsonValueKind.String ? JsonNode.Parse(raw.GetString()!) : raw.ValueKind == JsonValueKind.Object ? JsonNode.Parse(raw.GetRawText()) : null; }
        catch (JsonException) { }
        return (f.Str("name") ?? "", args);
    });

    private static int? Number(JsonNode? args) => args?["n"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : null;

    /// <summary>Runs the probe through the same chat function the tool loop uses. see answers a picture question (vision probe); null skips it.</summary>
    public static async Task<ProbeResult> RunAsync(LocalModel model, Func<LocalModel, IEnumerable<object>, object[], CancellationToken, Task<(JsonElement, int?, int?)>> chat,
        Func<string, CancellationToken, Task<string>>? see, CancellationToken ct, string runtimeVersion = "", bool quick = false)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var invalid = 0;
        bool? typed = null, follow = null, multi = null, vision = null;
        var advertised = model.Capabilities.Contains("tools");
        if (advertised)
        {
            const string system = "You can call functions. When asked to use a function, call it with the exact arguments; do not describe the call in text.";
            var messages = new List<object> { new { role = "system", content = system }, new { role = "user", content = "Call record_number with n set to 7." } };
            var (first, _, _) = await chat(model, messages, Tools, ct);
            var calls = Calls(first).ToArray();
            invalid += calls.Count(c => c.Name != "record_number" || Number(c.Args) is null);
            typed = calls.Any(c => c.Name == "record_number" && Number(c.Args) == 7);
            if (typed == true)
            {
                messages.Add(new { role = "assistant", content = first.Str("content") ?? "", tool_calls = first.Get("tool_calls") });
                messages.Add(new { role = "tool", tool_name = "record_number", content = "Stored. Confirmation code: ZEBRA-41" });
                messages.Add(new { role = "user", content = "What confirmation code did the tool return? Answer with the code only." });
                var (second, _, _) = await chat(model, messages, Tools, ct);
                follow = (second.Str("content") ?? "").Contains("ZEBRA-41", StringComparison.OrdinalIgnoreCase);
            }
            if (quick)
                return new ProbeResult(model.Id, Fingerprint(model, runtimeVersion), Runtime(model), advertised, typed, follow, null,
                    model.Vision, null, invalid, Math.Round(clock.Elapsed.TotalSeconds, 1), DateTimeOffset.Now);
            var twice = new List<object> { new { role = "system", content = system }, new { role = "user", content = "Call record_number twice: once with n = 3 and once with n = 5." } };
            var seen = new HashSet<int>();
            for (var turn = 0; turn < 2 && seen.Count < 2; turn++)
            {
                var (reply, _, _) = await chat(model, twice, Tools, ct);
                var made = Calls(reply).ToArray();
                if (made.Length == 0) break;
                invalid += made.Count(c => c.Name != "record_number" || Number(c.Args) is null);
                foreach (var c in made) if (Number(c.Args) is int n) seen.Add(n);
                twice.Add(new { role = "assistant", content = reply.Str("content") ?? "", tool_calls = reply.Get("tool_calls") });
                foreach (var c in made) twice.Add(new { role = "tool", tool_name = c.Name, content = "Stored." });
            }
            multi = seen.SetEquals([3, 5]);
        }
        if (model.Vision && see is not null)
        {
            var file = Path.Combine(Path.GetTempPath(), "agentdeck-probe-" + Guid.NewGuid().ToString("N") + ".png");
            await File.WriteAllBytesAsync(file, RedSquare, ct);
            try { vision = (await see(file, ct)).Contains("red", StringComparison.OrdinalIgnoreCase); }
            finally { File.Delete(file); }
        }
        return new ProbeResult(model.Id, Fingerprint(model, runtimeVersion), Runtime(model), advertised, typed, follow, multi, model.Vision, vision, invalid, Math.Round(clock.Elapsed.TotalSeconds, 1), DateTimeOffset.Now);
    }
}
