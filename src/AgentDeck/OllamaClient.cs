using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentDeck;

internal sealed record LocalModel(string Name, string[] Capabilities, string? Family = null, string Source = "local", string Device = "This computer", long Bytes = 0, double Parameters = 0, int ContextTokens = 0, bool Loaded = false, double LatencyMs = 0)
{
    public string Id => Source == "local" ? Name : Source + "::" + Name;
    /// <summary>Set for a .gguf file run by AgentDeck's own llama.cpp runtime, with no Ollama involved.</summary>
    public string? GgufPath { get; init; }
    /// <summary>Ollama's content digest for this tag; a new digest means a different build of the model.</summary>
    public string? Digest { get; init; }
    internal int ResidentContext { get; init; }
    internal long ResidentVram { get; init; }
    /// <summary>The model's own shape, for ModelMemory: cache bytes per token and number of layers. 0 when it does not say.</summary>
    internal long KvBytesPerToken { get; init; }
    internal int Layers { get; init; }
    internal long SampledAt { get; init; }
    /// <summary>Set for a model served by an OpenAI-compatible server on this PC (LocalServers).</summary>
    public OpenAiServer? Server { get; init; }
    /// <summary>List price of a paid API model in USD per million tokens, blended 3 input to 1 output. Null when unknown.</summary>
    public double? UsdPerMillion { get; init; }
    /// <summary>False for the plain GGUF runtime and local servers, which have no Ollama tool calling or model management.</summary>
    public bool ViaOllama => GgufPath is null && Server is null;
    public string Label => Source == "local" ? Name : Name + " @ " + Device;
    public bool Vision => Capabilities.Contains("vision");
    public bool Completion => Capabilities.Contains("completion");
    // Imported Gemma 4 GGUFs can accept think=false without advertising thinking.
    public bool CanDisableThinking => Capabilities.Contains("thinking") || Family == "gemma4";
    public override string ToString() => $"{Name}  ·  {string.Join(", ", Capabilities)}";
}

internal static class OllamaClient
{
    // Ollama's own OLLAMA_HOST setting, so a custom port or address is found too; 0.0.0.0 means this PC.
    // Must stay above Http: static fields run top to bottom, and below it Http was built with no address, so no Ollama model was ever found.
    internal static Uri Address { get; } = Resolve(Environment.GetEnvironmentVariable("OLLAMA_HOST"));

    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        BaseAddress = Address, Timeout = Timeout.InfiniteTimeSpan
    };

    internal static Uri Resolve(string? host)
    {
        host = host?.Trim();
        if (string.IsNullOrEmpty(host)) return new Uri("http://127.0.0.1:11434/");
        if (!host.Contains("://")) host = "http://" + host;
        if (!Uri.TryCreate(host, UriKind.Absolute, out var uri)) return new Uri("http://127.0.0.1:11434/");
        var name = uri.Host is "0.0.0.0" or "::" or "[::]" ? "127.0.0.1" : uri.Host;
        var port = uri.IsDefaultPort && !host.Contains($":{uri.Port}") ? 11434 : uri.Port;
        return new Uri($"{uri.Scheme}://{name}:{port}/");
    }

    // Installed but not running (no tray app at sign-in): start the server once, quietly.
    private static bool startTried;
    private static async Task StartIfInstalledAsync(CancellationToken ct)
    {
        if (startTried || ToolPath.Find("ollama") is not { } exe) return;
        startTried = true;
        try { ProcessJob.Start(new System.Diagnostics.ProcessStartInfo(exe, "serve") { CreateNoWindow = true, UseShellExecute = false }); }
        catch (System.ComponentModel.Win32Exception) { return; }
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500, ct);
            try { using var r = await Http.GetAsync("api/version", ct); if (r.IsSuccessStatusCode) return; } catch (HttpRequestException) { }
        }
    }

    // Desktop and stdio MCP share a single local inference slot. Independent Ollama clients have their own limits.
    private static string? residentRuntime; // which runtime may still hold a model in GPU memory

    /// <summary>One local generation at a time, and one runtime's model in memory: switching between Ollama and a local server
    /// unloads the other first, so two big models never share 12-16 GB of VRAM.</summary>
    internal static async Task<IDisposable> AcquireInferenceSlotAsync(CancellationToken ct, string runtime = "ollama")
    {
        var admitted = await AdmitLocalAsync(ct);
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");
            Directory.CreateDirectory(folder);
            var slot = await LocalLease.AcquireAsync(Path.Combine(folder, "ollama-inference.lock"), ct);
            try
            {
                if (residentRuntime != runtime)
                {
                    if (residentRuntime == "gguf") await LocalInference.StopWhenFreeAsync(force: true, ct); // holding the slot, so no chat request uses it; waits for an Ultron lease; the warm llama-server holds its model in GPU memory
                    await (runtime == "ollama" ? LocalServers.UnloadAsync() : runtime == "gguf" ? Task.WhenAll(UnloadAllAsync(), LocalServers.UnloadAsync()) : UnloadAllAsync());
                }
                residentRuntime = runtime;
                return new Slot(slot, admitted);
            }
            catch { slot.Dispose(); throw; }
        }
        catch { admitted?.Dispose(); throw; }
    }

    private sealed class Slot(FileStream file, IDisposable? lease) : IDisposable
    {
        public void Dispose() { file.Dispose(); lease?.Dispose(); }
    }

    // The resource governor gates every local generation. A swarm task already holds its lease; the user's own chat waits
    // at most 30 s for the PC to free up and then runs anyway (the file lock still keeps it to one generation).
    private static async Task<IDisposable?> AdmitLocalAsync(CancellationToken ct)
    {
        if (ResourceGovernor.Covered.Value) return null;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await ResourceGovernor.Shared.AdmitAsync(new ResourceNeed("Local model", true), wait.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    /// <summary>Frees the GPU from both chat runtimes before another program (ComfyUI) needs it; the next chat call loads its model again.
    /// Ollama is a shared service: by default only models AgentDeck itself asked it to load are dropped. shared also drops models other apps
    /// loaded; the caller must say so to the person. A model another app also uses is dropped for it too, so this is never isolation.</summary>
    internal static async Task<string[]> ReleaseGpuAsync(CancellationToken ct = default, bool shared = false)
    {
        await LocalInference.StopWhenFreeAsync(force: false, ct); // refuses while Ultron holds the managed server
        var dropped = await UnloadAllAsync(shared);
        await LocalServers.UnloadAsync();
        residentRuntime = null;
        return dropped;
    }

    /// <summary>Models AgentDeck loaded through this PC's Ollama since it started: chatted to when the last model list showed them not resident. ponytail: that list can be minutes old, so a model another app loaded in between still counts as ours.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Owned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Which loaded models an unload may touch: all of them only when shared was asked for.</summary>
    internal static string[] Unloadable(IEnumerable<string> loaded, bool shared, ICollection<string> owned) => loaded.Where(n => shared || owned.Contains(n)).ToArray();

    /// <summary>Asks Ollama to drop loaded models now (keep_alive 0): AgentDeck's own, or every one when shared. Returns the names dropped.
    /// Ollama not running means nothing to free.</summary>
    internal static async Task<string[]> UnloadAllAsync(bool shared = false)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var loaded = await Http.GetFromJsonAsync<JsonElement>("api/ps", timeout.Token);
            var names = Unloadable(loaded.Get("models").Items().Select(m => m.Str("name")).OfType<string>(), shared, Owned.Keys);
            foreach (var name in names)
                (await Http.PostAsJsonAsync("api/generate", new { model = name, keep_alive = 0 }, timeout.Token)).Dispose();
            lock (contextLock) warm = default;
            return names;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or NotSupportedException) { return []; }
    }

    /// <summary>Names of the models Ollama holds in memory now; empty when Ollama is not answering within 1.5 s.</summary>
    internal static async Task<string[]> LoadedModelsAsync(CancellationToken ct) => [.. (await LoadedAsync(ct)).Select(m => m.Name)];

    /// <summary>The same with each model's size, how much of it is on the graphics card, and its context.</summary>
    internal static async Task<(string Name, long Bytes, long OnCard, int Context)[]> LoadedAsync(CancellationToken ct)
    {
        static long Bytes(JsonElement m, string key) => m.Get(key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var bytes) ? bytes : 0;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(1.5));
            return (await Http.GetFromJsonAsync<JsonElement>("api/ps", timeout.Token)).Get("models").Items().Where(m => m.Str("name") is not null)
                .Select(m => (m.Str("name")!, Bytes(m, "size"), Bytes(m, "size_vram"), m.Int("context_length") ?? 0)).ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or NotSupportedException) { return []; }
    }

    internal static async Task PullAsync(string model, Action<string> report, CancellationToken ct, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/pull") { Content = JsonContent.Create(new { model, stream = true }) };
        using var response = await (client ?? Http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Ollama download returned {(int)response.StatusCode}. Start Ollama, check the model's access requirements, and retry.");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Trim().Length == 0) continue;
            using var json = JsonDocument.Parse(line); var item = json.RootElement;
            if (item.Str("error") is { } error) throw new InvalidOperationException(TextSafety.Clean(error));
            var status = item.Str("status") ?? "Downloading…";
            var total = item.Get("total"); var completed = item.Get("completed");
            if (total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var bytes) && bytes > 0 && completed.ValueKind == JsonValueKind.Number && completed.TryGetInt64(out var done)) status += $" · {Math.Clamp(done * 100d / bytes, 0, 100):0}% · {done / 1073741824d:0.0}/{bytes / 1073741824d:0.0} GiB";
            report(status);
            if (item.Str("status") == "success") return;
        }
        throw new InvalidOperationException("Ollama's download stream ended without confirming success. Retry to resume cached layers.");
    }
    internal static async Task DeleteAsync(string model, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "api/delete") { Content = JsonContent.Create(new { model }) };
        using var response = await Http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }
    internal static Task<string> PrepareHermesModelAsync(string model, CancellationToken ct) => PrepareContextModelAsync(model, "hermes", 64000, ct);

    /// <summary>A copy of the model with a fixed context size (shares the weights), for engines that use Ollama's OpenAI endpoint, where a request cannot set it.</summary>
    internal static async Task<string> PrepareContextModelAsync(string model, string engine, int tokens, CancellationToken ct, int? gpuLayers = null)
    {
        if (ModelCatalog.RentalGb(model) > 0) throw new InvalidOperationException("Choose a rented GPU for this model.");
        using var response = await Http.PostAsJsonAsync("api/show", new { model }, ct); response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var context = data.Get("model_info").ValueKind == JsonValueKind.Object ? data.Get("model_info").EnumerateObject().Where(p => p.Name.EndsWith(".context_length", StringComparison.Ordinal)).Select(p => p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var n) ? n : 0).DefaultIfEmpty().Max() : 0;
        if (context < tokens) throw new InvalidOperationException($"This model does not advertise the {tokens / 1000}K context that {char.ToUpperInvariant(engine[0]) + engine[1..]} needs. Choose a compatible model.");
        var alias = AliasPrefix(model, engine) + $"{tokens / 1000}k" + (gpuLayers is { } part ? $"-g{part}" : "");
        object parameters = gpuLayers is { } layers ? new { num_ctx = tokens, num_gpu = layers } : new { num_ctx = tokens };
        using var created = await Http.PostAsJsonAsync("api/create", new { model = alias, from = model, parameters, stream = false }, ct);
        created.EnsureSuccessStatusCode();
        var result = await created.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (result.Str("status") != "success") throw new InvalidOperationException("Ollama did not confirm the model configuration: " + TextSafety.Clean(result.Str("error") ?? "unknown result"));
        return alias;
    }
    private static string AliasPrefix(string model, string engine) =>
        $"agentdeck-{engine}-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(model))).ToLowerInvariant()[..16] + ":";

    /// <summary>The names a model can be loaded under: its own, and the starts of AgentDeck's names for it (they end in a colon).</summary>
    internal static string[] NamesOf(string model) => [model, AliasPrefix(model, "hermes"), AliasPrefix(model, "ultron")];

    /// <summary>
    /// The name and context a team task's Ultron run uses. A loaded copy is reused as it is, so agents on the same model share it instead of loading it again;
    /// otherwise the size the task was admitted at. Outside a team run nothing changes: the full context.
    /// </summary>
    internal static async Task<(string Name, int Context)> UltronModelAsync(string model, int context, CancellationToken ct)
    {
        var governor = ResourceGovernor.Shared;
        if (governor.Holds(model))
        {
            var prefix = AliasPrefix(model, "ultron");
            if ((await LoadedAsync(ct)).FirstOrDefault(m => m.Name.StartsWith(prefix, StringComparison.Ordinal) && m.Context >= 16384) is { Name: { } loaded } held) return (loaded, Math.Min(context, held.Context));
            if (governor.FitFor(model) is { } fit) return (await PrepareContextModelAsync(model, "ultron", Math.Min(context, fit.Context), ct, fit.GpuLayers), Math.Min(context, fit.Context));
        }
        return (await PrepareContextModelAsync(model, "ultron", context, ct), context);
    }

    /// <summary>Hermes and Ultron run a model through AgentDeck's own alias of it (same weights), so a loaded alias is that model in memory.</summary>
    internal static bool HeldByAlias(string model, string[] loaded)
    {
        string hermes = AliasPrefix(model, "hermes"), ultron = AliasPrefix(model, "ultron");
        if (!loaded.Any(n => n.StartsWith(hermes, StringComparison.Ordinal) || n.StartsWith(ultron, StringComparison.Ordinal))) return false;
        Owned.TryAdd(model, 0); // the model now reads as loaded, so a direct chat would not claim it and an unload would skip it
        return true;
    }
    internal static async Task VerifyHermesContextAsync(string model, CancellationToken ct)
    {
        var state = await Http.GetFromJsonAsync<JsonElement>("api/ps", ct);
        var served = state.Get("models").Items().FirstOrDefault(m => m.Str("name") == model || m.Str("model") == model).Int("context_length");
        if (served is null or < 64000) throw new InvalidOperationException("Ollama did not report the required live 64K Hermes context. The response was not accepted as verified execution.");
    }

    public static async Task<LocalModel[]> DiscoverAsync(CancellationToken ct)
    {
        JsonElement list;
        try { list = await Http.GetFromJsonAsync<JsonElement>("api/tags", ct); }
        catch (HttpRequestException)
        {
            await StartIfInstalledAsync(ct);
            list = await Http.GetFromJsonAsync<JsonElement>("api/tags", ct);
        }
        var loaded = new Dictionary<string, (long Bytes, int Context)>();
        try { foreach (var item in (await Http.GetFromJsonAsync<JsonElement>("api/ps", ct)).Get("models").Items()) if (item.Str("name") is { } n) loaded[n] =
            (item.Get("size_vram") is { ValueKind: JsonValueKind.Number } size && size.TryGetInt64(out var used) ? used : 0, item.Int("context_length") ?? 0); }
        catch (HttpRequestException) { }
        var result = new List<LocalModel>();
        foreach (var model in list.Get("models").Items())
        {
            if (model.Str("name") is not string name || name.StartsWith("agentdeck-hermes-", StringComparison.Ordinal) || name.StartsWith("agentdeck-ultron-", StringComparison.Ordinal) || name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) || model.Str("remote_model") is { Length: > 0 })
                continue;
            using var response = await Http.PostAsJsonAsync("api/show", new { model = name }, ct);
            if (!response.IsSuccessStatusCode)
                continue;
            var metadata = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (metadata.Str("remote_model") is { Length: > 0 } || metadata.Str("remote_host") is { Length: > 0 })
                continue;
            var capabilities = Capabilities(metadata);
            var info = metadata.Get("model_info");
            var context = info.ValueKind == JsonValueKind.Object ? info.EnumerateObject().Where(p => p.Name.EndsWith(".context_length", StringComparison.Ordinal)).Select(p => p.Value.TryGetInt32(out var size) ? size : 0).DefaultIfEmpty(0).Max() : 0;
            var number = System.Text.RegularExpressions.Regex.Match(metadata.Get("details").Str("parameter_size") ?? "", @"([\d.]+)\s*([BM])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var parameters = number.Success && double.TryParse(number.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var count) ? count / (number.Groups[2].Value.Equals("M", StringComparison.OrdinalIgnoreCase) ? 1000 : 1) : 0;
            result.Add(new LocalModel(name, capabilities, metadata.Get("details").Str("family"), Bytes: model.Get("size") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var bytes) ? bytes : 0, Parameters: parameters, ContextTokens: context, Loaded: loaded.ContainsKey(name)) { Digest = model.Str("digest"), ResidentVram = loaded.GetValueOrDefault(name).Bytes, ResidentContext = loaded.GetValueOrDefault(name).Context, KvBytesPerToken = ModelMemory.KvBytesPerToken(info), Layers = ModelMemory.Layers(info), SampledAt = Environment.TickCount64 });
        }
        return result.ToArray();
    }

    private static readonly Lazy<double> GpuGb = new(() => { try { return HardwareSampler.Vram().Total; } catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException or DllNotFoundException) { return 0; } });
    private static bool? Mmap(LocalModel model) => model.Source == "local" ? Mmap(model.Bytes, GpuGb.Value) : null;

    /// <summary>False when the whole model fits the GPU: mapped weights would also stay in RAM (5 GB for a 9B), and RAM under the governor's reserve made every turn wait 30 s.
    /// Null, Ollama's default, for a model that needs RAM anyway. By total memory, not free, because a changed value reloads the model.</summary>
    internal static bool? Mmap(long bytes, double gpuGb) => bytes > 0 && bytes / 1073741824d + 2 <= gpuGb ? false : null;

    internal static string[] Capabilities(JsonElement metadata)
    {
        var capabilities = metadata.Get("capabilities").Items().Select(x => x.GetString()).OfType<string>();
        // Raw custom templates omit tool definitions and tool-call framing even when GGUF metadata advertises tools. Not so when Ollama formats
        // the prompt and reads the calls itself (qwen3.5, gemma4): then the template is only a placeholder that looks just as raw.
        var builtIn = metadata.Str("renderer") is { Length: > 0 } && metadata.Str("parser") is { Length: > 0 };
        if (!builtIn && System.Text.RegularExpressions.Regex.IsMatch(metadata.Str("template") ?? "", @"^\s*\{\{\s*\.Prompt\s*\}\}\s*$")) capabilities = capabilities.Where(c => c != "tools");
        return capabilities.ToArray();
    }

    // Ollama drops an idle model after 5 minutes, and reloading the 8B chat model took 29 s of every reply after a pause.
    // ReleaseGpuAsync still frees the card at once when an image or video job needs it.
    internal const string KeepAlive = "2m"; // Retain short follow-ups, then release local memory.

    // Small local models at low temperature can fall into a loop ("What now? You say: nothing." 300 times, 2026-12-12).
    // A mild penalty breaks most loops; LoopStart below stops the rest.
    private const double RepeatPenalty = 1.15;

    /// <summary>Where a reply started looping: the same block (8 to 400 characters) at the end, 4 times in a row and 400 characters
    /// or more in all, so a few identical table rows or code lines are not a loop. -1 when it isn't.</summary>
    internal static int LoopStart(string text)
    {
        for (var size = 8; size <= 400 && size * 4 <= text.Length; size++)
        {
            var block = text.AsSpan(text.Length - size);
            var copies = 1;
            while ((copies + 1) * size <= text.Length && text.AsSpan(text.Length - (copies + 1) * size, size).SequenceEqual(block)) copies++;
            if (copies >= 4 && copies * size >= 400) return text.Length - (copies - 1) * size; // keep one copy
        }
        return -1;
    }

    /// <summary>One non-streaming chat turn with tool definitions. Returns the assistant message.</summary>
    public static async Task<(JsonElement Message, int? Input, int? Output)> ChatAsync(LocalModel model, IEnumerable<object> messages,
        object[] tools, CancellationToken ct)
    {
        if (model.Source == "local" && ModelCatalog.RentalGb(model.Name) > 0) throw new InvalidOperationException("Choose a rented GPU for this model.");
        var content = messages.ToArray();
        using var remote = ComputeDevices.Client(model);
        using var slot = model.Source == "local" ? await AcquireInferenceSlotAsync(ct) : null;
        if (remote is null && !model.Loaded) Owned.TryAdd(model.Name, 0); // already resident when last listed: another app loaded it, so it is not ours to unload
        if (slot is not null) await MeasureContextAsync(model, ct);
        var estimated = EstimateTokens(content, tools);
        var window = PlannedContext(model, estimated);
        if (model.Source == "local" && estimated > window - 1024)
            throw new InvalidOperationException("This tool call exceeds the local context budget. Shorten the input or use a larger-context model.");
        using var response = await (remote ?? Http).PostAsJsonAsync("api/chat", new
        {
            model = model.Name, stream = false, keep_alive = KeepAlive, think = model.CanDisableThinking ? (bool?)false : null, messages = content, tools,
            options = new { temperature = 0.1, repeat_penalty = RepeatPenalty, repeat_last_n = 256, num_ctx = window, num_predict = 4096, use_mmap = Mmap(model), num_gpu = model.Source == "local" ? ResourceGovernor.Shared.FitFor(model.Name)?.GpuLayers : null }
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Ollama: " + TextSafety.Clean(MainWindow.Cap(await response.Content.ReadAsStringAsync(ct), 400)), null, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (body.Str("error") is not null || !response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama: {TextSafety.Clean(body.Str("error") ?? response.StatusCode.ToString())}");
        // A step cut off at the output cap may have lost its tool call (a half-written file). Never pass that on as a finished answer.
        if (body.Str("done_reason") == "length")
            throw new InvalidOperationException("The local model reached its output limit before finishing this step. Ask for a smaller change, or split the task.");
        return (body.Get("message").Clone(), body.Int("prompt_eval_count"), body.Int("eval_count"));
    }

    // Chat and tools share a warm window. Only grow it for a longer request, then
    // reassess free VRAM after Ollama's two-minute idle expiry or a model change.
    private static readonly object contextLock = new();
    private static (string Id, string? Digest, long Bytes, int Tokens, long At, int Ceiling, int Window) warm;

    internal static double? TestFreeVram; // scripted test models must not get a window sized by whatever this PC's GPU is doing
    internal static double FreeVram()
    {
        if (TestFreeVram is { } fixedFree) return fixedFree;
        try { return HardwareSampler.Vram().Free; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException or DllNotFoundException) { return -1; }
    }

    internal static int NextWindow(int tokens, int current, int ceiling) =>
        current > 0 && tokens <= current - 1024 ? current : Math.Min(ceiling, ContextSize(tokens, ceiling));

    // Call under contextLock.
    private static bool WarmFor(LocalModel model, long now) => warm.Id == model.Id && warm.Digest == model.Digest && warm.Bytes == model.Bytes &&
        warm.Tokens == model.ContextTokens && now - warm.At < 120000;

    private static bool Measured(LocalModel model)
    {
        if (TestFreeVram is not null) return true;
        lock (contextLock) return WarmFor(model, Environment.TickCount64);
    }

    /// <summary>Sizes the window for a caller that plans before its chat call takes the slot (the tool loop). Never call it while holding the slot.</summary>
    internal static async Task PrepareContextAsync(LocalModel model, CancellationToken ct)
    {
        if (Measured(model)) return;
        using var slot = await AcquireInferenceSlotAsync(ct);
        await MeasureContextAsync(model, ct);
    }

    // Runs inside the slot, after the other runtime was unloaded, so its memory reads as free. Ollama not answering leaves the estimate to PlannedContext.
    private static async Task MeasureContextAsync(LocalModel model, CancellationToken ct)
    {
        if (Measured(model)) return;
        JsonElement loaded;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(1.5));
            loaded = await Http.GetFromJsonAsync<JsonElement>("api/ps", timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException or JsonException or OperationCanceledException or NotSupportedException)) { return; }
        var (ceiling, window) = LiveContext(model, loaded, FreeVram());
        lock (contextLock) warm = (model.Id, model.Digest, model.Bytes, model.ContextTokens, Environment.TickCount64, ceiling, window);
    }

    /// <summary>The ceiling and current window from a live api/ps reading. Memory Ollama's models hold counts as free: this model reuses its own, and Ollama evicts the others to load it.</summary>
    internal static (int Ceiling, int Window) LiveContext(LocalModel model, JsonElement loaded, double freeVramGb)
    {
        double held = 0; var context = 0; var onGpu = false;
        foreach (var item in loaded.Get("models").Items())
        {
            if (item.Get("size_vram") is { ValueKind: JsonValueKind.Number } size && size.TryGetInt64(out var bytes)) held += bytes / 1073741824d;
            if (string.Equals(item.Str("name"), model.Name, StringComparison.OrdinalIgnoreCase))
            {
                context = item.Int("context_length") ?? 0;
                onGpu = item.Get("size") is { ValueKind: JsonValueKind.Number } all && all.TryGetInt64(out var total) && total > 0 &&
                    item.Get("size_vram") is { ValueKind: JsonValueKind.Number } gpu && gpu.TryGetInt64(out var used) && used >= total;
            }
        }
        var ceiling = ContextCeiling(model with { Loaded = false }, freeVramGb < 0 ? freeVramGb : freeVramGb + held); // Loaded off: its memory is already in held
        // A window already running fully on the GPU fits, whatever the estimate says.
        if (onGpu) ceiling = Math.Max(ceiling, Math.Min(context, model.ContextTokens > 0 ? Math.Min(model.ContextTokens, 32768) : 8192));
        return (ceiling, context <= ceiling ? context : 0);
    }

    internal static int PlannedContext(LocalModel model, int tokens = 0)
    {
        if (model.Source != "local") return Math.Min(model.ContextTokens > 0 ? model.ContextTokens : 8192, 32768);
        lock (contextLock)
        {
            var now = Environment.TickCount64;
            if (!WarmFor(model, now))
            {
                var ceiling = ContextCeiling(model, FreeVram());
                var resident = model.Loaded && now - model.SampledAt < 10000 ? model.ResidentContext : 0;
                if (model.Bytes > 0 && model.ResidentVram >= model.Bytes) ceiling = Math.Max(ceiling, Math.Min(resident, model.ContextTokens > 0 ? Math.Min(model.ContextTokens, 32768) : 8192)); // same rule as LiveContext
                var existing = resident > 0 && resident <= ceiling ? resident : 0;
                warm = (model.Id, model.Digest, model.Bytes, model.ContextTokens, now, ceiling, existing);
            }
            warm.At = now;
            // A team task was admitted with room for this much, part of the model in system memory if need be.
            if (ResourceGovernor.Shared.FitFor(model.Name) is { } fit) warm.Ceiling = Math.Max(warm.Ceiling, model.ContextTokens > 0 ? Math.Min(model.ContextTokens, fit.Context) : fit.Context);
            return warm.Window = NextWindow(tokens, warm.Window, warm.Ceiling);
        }
    }

    internal static int ContextCeiling(LocalModel model, double freeVramGb)
    {
        var cap = model.ContextTokens > 0 ? Math.Min(model.ContextTokens, 32768) : 8192;
        if (freeVramGb < 0) return Math.Min(cap, 8192);
        var weights = model.Bytes > 0 ? model.Bytes / 1073741824d : 4;
        // Conservative 160 KiB/token estimate. Admission still belongs to the hardware governor.
        // A fresh Ollama snapshot already includes this model's resident weights in used VRAM.
        var resident = model.Loaded && Environment.TickCount64 - model.SampledAt < 10000
            ? Math.Clamp(model.ResidentVram / 1073741824d, 0, weights) : 0;
        // A model whose shape is known is sized by what it really takes. The flat estimate below left a 12 GB model on a 16 GB card no room for a plan.
        if (model.KvBytesPerToken > 0) return Math.Min(cap, new[] { 32768, 16384, 8192, 4096 }.FirstOrDefault(c => ModelMemory.Need(model, c) <= (freeVramGb + resident) * 0.9, 2048));
        var budget = (freeVramGb + resident) * 0.9 - weights - 0.4;
        var fits = (int)Math.Clamp(budget * 1073741824d / 163840d, 2048, 32768);
        return Math.Min(cap, 1 << System.Numerics.BitOperations.Log2((uint)fits));
    }

    /// <summary>The context to ask Ollama for, in steps of 8K, 16K, 32K, 64K. Ollama reloads the whole model whenever num_ctx changes, so a size that follows the message length reloads it on every step of a tool task.</summary>
    internal static int ContextSize(int tokens, int capacity) =>
        Math.Min((int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(8192, tokens + 2048)), capacity > 0 ? Math.Clamp(capacity, 2048, 65536) : 8192);

    internal static int EstimateTokens(IEnumerable<object> messages, object[] tools)
    {
        // Conservative text estimate plus an image allowance. Base64 bytes are not text-context tokens.
        var serialized = JsonSerializer.SerializeToElement(messages);
        return JsonSerializer.Serialize(tools).Length / 4 + serialized.EnumerateArray().Sum(m =>
            ((m.Str("content")?.Length ?? 0) + (m.Get("tool_calls").ValueKind == JsonValueKind.Array ? m.Get("tool_calls").GetRawText().Length : 0)) / 4
            + m.Get("images").Items().Count() * 2048 + 16);
    }

    public static async Task<AgentResult> RunAsync(LocalModel model, string prompt, Attachment[] images,
        Action<string> delta, CancellationToken ct, object? schema = null, bool includeLocalSkills = true)
    {
        if (model.Source == "local" && ModelCatalog.RentalGb(model.Name) > 0) throw new InvalidOperationException("Choose a rented GPU for this model.");
        if (!model.Completion || (images.Length > 0 && !model.Vision))
            throw new InvalidOperationException($"{model.Name} does not report the required capabilities.");
        // Taken before the window is planned: it unloads the other runtime, whose memory this model then gets.
        using var slot = model.Source == "local" ? await AcquireInferenceSlotAsync(ct) : null;
        if (slot is not null) await MeasureContextAsync(model, ct);
        if (includeLocalSkills)
        {
            var augmented = LocalSkills.Augment(prompt, student: model);
            // Extra inferred guidance alone must never force a reload or displace the actual request.
            if (model.Source != "local" || (augmented.Length + 3) / 4 + images.Length * 2048 + 16 <= PlannedContext(model) - 1024)
                prompt = augmented;
        }
        var estimated = (prompt.Length + 3) / 4 + images.Length * 2048 + 16;
        // A remote machine keeps the tool loop's window (ChatAsync) unless the prompt needs more: a new num_ctx reloads the model.
        var window = model.Source == "local" ? PlannedContext(model, estimated) : Math.Max(PlannedContext(model), ContextSize(estimated, model.ContextTokens));
        if (model.Source == "local" && estimated > window - 1024)
            throw new InvalidOperationException("This task reached the selected model's context budget. Shorten the request or select a larger-context model.");
        var encoded = new List<string>();
        foreach (var image in images)
            encoded.Add(Convert.ToBase64String(await File.ReadAllBytesAsync(image.Path, ct)));
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(new
            {
                model = model.Name, stream = true, keep_alive = KeepAlive, format = schema, think = model.CanDisableThinking ? (bool?)false : null, messages = new[] { new { role = "user", content = prompt, images = encoded } },
                options = new { temperature = 0.2, repeat_penalty = RepeatPenalty, repeat_last_n = 256, num_ctx = window, num_predict = 4096, use_mmap = Mmap(model), num_gpu = model.Source == "local" ? ResourceGovernor.Shared.FitFor(model.Name)?.GpuLayers : null }
            }, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull })
        };
        using var remote = ComputeDevices.Client(model);
        if (remote is null && !model.Loaded) Owned.TryAdd(model.Name, 0); // already resident when last listed: another app loaded it, so it is not ours to unload
        using var response = await (remote ?? Http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        // Ollama says why in the body (a full GPU, a missing model); the router needs that to pick the next route.
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Ollama: " + TextSafety.Clean(MainWindow.Cap(await response.Content.ReadAsStringAsync(ct), 400)), null, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var text = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is string line)
        {
            using var doc = JsonDocument.Parse(line);
            var message = doc.RootElement;
            if (message.Str("error") is string error)
                throw new InvalidOperationException(TextSafety.Clean(error));
            if (message.Get("message").Str("content") is string chunk)
            {
                text.Append(chunk);
                if (chunk.Length > 0)
                    delta(chunk);
                if (schema is null && chunk.Contains('\n') && LoopStart(text.ToString()) is var loop and >= 0)
                {
                    const string stopped = "\n\n[The local model started repeating itself, so AgentDeck stopped it. Ask again, or pick a bigger model.]";
                    delta(stopped);
                    return new AgentResult(TextSafety.Clean(text.ToString(0, loop).TrimEnd() + stopped), message.Int("prompt_eval_count"), message.Int("eval_count"));
                }
            }
            if (message.True("done"))
            {
                if (string.IsNullOrWhiteSpace(text.ToString()))
                    throw new InvalidOperationException($"Ollama returned no answer ({message.Str("done_reason") ?? "no reason reported"}). Try a different local model.");
                if (message.Str("done_reason") == "length")
                {
                    if (schema is not null) throw new InvalidOperationException("The local model reached its output limit before finishing its structured reply. Try a smaller request or a different local model.");
                    const string cut = "\n\n[The local model reached its length limit, so this answer stops early. Ask it to continue.]";
                    text.Append(cut);
                    delta(cut);
                }
                return new AgentResult(TextSafety.Clean(text.ToString()), message.Int("prompt_eval_count"), message.Int("eval_count"));
            }
        }
        throw new InvalidOperationException("Ollama stream ended before completion.");
    }
}
