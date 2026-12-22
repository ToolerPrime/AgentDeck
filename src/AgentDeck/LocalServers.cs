using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentDeck;

/// <summary>A model served by an OpenAI-compatible server on this PC (LM Studio, Lemonade, llama.cpp's llama-server).</summary>
// Key is set only for a hosted API (Venice); local servers never carry one.
internal sealed record OpenAiServer(string Profile, Uri Base, string Model, string? Key = null);

/// <summary>Local OpenAI-compatible servers, off until the user lists one in Settings. Idea and default ports from OpenJarvis
/// (engine/openai_compat_engines.py at 5d8352a, Apache-2.0); this is a fresh C# implementation. Only loopback addresses are accepted
/// and redirects are refused, so a listed server can never turn into a cloud call.</summary>
internal static class LocalServers
{
    public static readonly (string Profile, string Url)[] Known =
    [
        ("LM Studio", "http://127.0.0.1:1234/v1/"),
        ("Lemonade", "http://127.0.0.1:13305/v1/"),
        ("Lemonade", "http://127.0.0.1:8000/api/v1/"),
        // Magnitude's control node serves the same OpenAI-compatible API on 8080; it runs on Apple Silicon, so on Windows it arrives over a tunnel to 127.0.0.1.
        // The name stays: it is part of each model's id, and saved OffModels entries match on it.
        ("llama.cpp server", "http://127.0.0.1:8080/v1/"),
    ];

    /// <summary>Addresses from Settings. Empty means the feature is off.</summary>
    public static string[] Urls { get; set; } = [];

    /// <summary>The server's base address with a trailing slash, or null when it is not an http address on this PC.</summary>
    public static Uri? Parse(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !uri.IsLoopback || uri.UserInfo.Length > 0) return null;
        var path = uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath : uri.AbsolutePath + "/";
        return new UriBuilder(uri.Scheme, uri.Host, uri.Port, path).Uri;
    }

    public static string ProfileOf(Uri server) =>
        Known.FirstOrDefault(k => Parse(k.Url) is { } known && known.Port == server.Port && known.AbsolutePath == server.AbsolutePath).Profile ?? "Local server";

    private static HttpClient Client(Uri server, TimeSpan timeout) =>
        new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = server, Timeout = timeout };

    /// <summary>Models each listed server offers. A server that is down or answers with something else is skipped, never replaced.</summary>
    public static async Task<LocalModel[]> DiscoverAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        var servers = urls.Select(Parse).OfType<Uri>().DistinctBy(u => u.AbsoluteUri).ToArray();
        var found = await Task.WhenAll(servers.Select(server => ModelsAsync(server, ct)));
        return [.. found.SelectMany(models => models)];
    }

    private static async Task<LocalModel[]> ModelsAsync(Uri server, CancellationToken ct)
    {
        try
        {
            using var http = Client(server, TimeSpan.FromSeconds(3));
            var list = await http.GetFromJsonAsync<JsonElement>("models", ct);
            var profile = ProfileOf(server);
            // TensorFold shares port 8080 with llama.cpp. Never rename an existing server based on its port.
            var tensor = list.Get("data").Items().Where(m => m.Get("capabilities").Get("context_fitted").ValueKind is JsonValueKind.True or JsonValueKind.False &&
                m.Get("capabilities").Get("folded_memory").ValueKind is JsonValueKind.True or JsonValueKind.False).ToArray();
            if (tensor.Length > 0) profile = "TensorFold";
            var details = profile == "LM Studio" ? await LmStudioDetailsAsync(http, ct) : [];
            var owned = profile == "LM Studio" ? managedStudio : null;
            foreach (var entry in tensor)
            {
                if (entry.Str("id") is not { } id) continue;
                var caps = entry.Get("capabilities");
                var tools = caps.True("call_gates") && !caps.True("plain_only");
                var context = entry.Int("context_length") is int length && length > 0 ? Math.Min(length, MaxContext) : 8192;
                details[id] = new(caps.True("text_generation"), tools ? ["completion", "tools"] : ["completion"], context, 0, false);
            }
            return [.. list.Get("data").Items().Select(m => m.Str("id")).OfType<string>().Select(id => id == owned?.Id ? owned.Key : id).Where(id => id.Length is > 0 and <= 200).Distinct()
                .Where(id => !details.TryGetValue(id, out var d) || d.Chat)
                .Select(id => details.TryGetValue(id, out var d)
                    ? new LocalModel($"{profile} · {id}", d.Capabilities, Device: profile + " on this PC", Parameters: Size(id), ContextTokens: d.Context, Bytes: d.Bytes, Loaded: d.Loaded) { Server = new(profile, server, id) }
                    : new LocalModel($"{profile} · {id}", ["completion"], Device: profile + " on this PC") { Server = new(profile, server, id) })];
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException or OperationCanceledException) { return []; } // the caller checks its own cancellation
    }

    internal sealed record StudioModel(bool Chat, string[] Capabilities, int Context, long Bytes, bool Loaded);
    internal static Dictionary<string, StudioModel> StudioDetails(JsonElement list, bool legacy)
    {
        var result = new Dictionary<string, StudioModel>();
        foreach (var m in list.Get(legacy ? "data" : "models").Items())
        {
            if (m.Str(legacy ? "id" : "key") is not { Length: > 0 } id) continue;
            var type = m.Str("type");
            var context = m.Get("max_context_length").ValueKind == JsonValueKind.Number ? Math.Min(m.Get("max_context_length").GetInt32(), MaxContext) : 8192;
            var loaded = legacy ? m.Str("state") == "loaded" : m.Get("loaded_instances").Items().Any();
            var size = m.Get("size_bytes");
            var caps = new List<string> { "completion" };
            if (legacy || m.Get("capabilities").True("trained_for_tool_use")) caps.Add("tools");
            if (type == "vlm" || m.Get("capabilities").True("vision")) caps.Add("vision");
            result.TryAdd(id, new StudioModel(type is "llm" or "vlm", caps.ToArray(), context,
                size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) ? bytes : 0, loaded));
        }
        return result;
    }

    private static async Task<Dictionary<string, StudioModel>> LmStudioDetailsAsync(HttpClient http, CancellationToken ct)
    {
        foreach (var legacy in new[] { false, true })
        {
            try
            {
                var list = await http.GetFromJsonAsync<JsonElement>(legacy ? "../api/v0/models" : "../api/v1/models", ct);
                var models = StudioDetails(list, legacy);
                if (models.Count > 0) return models;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException) { }
        }
        return [];
    }

    internal static double Size(string id) => System.Text.RegularExpressions.Regex.Match(id, @"(\d+(?:\.\d+)?)b\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } m
        ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;

    /// <summary>One tool-calling step on an OpenAI-compatible server, in the message shape LocalWorkspace reads (Ollama's).
    /// Ollama-style history is translated: tool results get the id of the call they answer, images become data URLs.</summary>
    public static async Task<(JsonElement, int?, int?)> ToolChatAsync(LocalModel model, IEnumerable<object> messages, object[] tools, CancellationToken ct)
    {
        var server = model.Server ?? throw new InvalidOperationException("This model is not served by a local server.");
        if (!HostedApi(server) && Parse(server.Base.AbsoluteUri) is null) throw new UnauthorizedAccessException("Local servers must be on this PC.");
        var input = messages.ToArray();
        var history = OpenAiHistory(input);
        using var slot = HostedApi(server) ? null : await OllamaClient.AcquireInferenceSlotAsync(ct, "server");
        using var http = HostedApi(server) ? Venice.Client(server.Key!, Timeout.InfiniteTimeSpan, baseUri: server.Base) : Client(server.Base, Timeout.InfiniteTimeSpan);
        var target = server.Profile == "LM Studio" ? await EnsureContextAsync(model, http, OllamaClient.EstimateTokens(input, tools), ct) : server.Model;
        var venice = Venice.Hosted(server);
        var require = venice && Venice.RequireCall(WorkspaceSession.Current.Value?.Needs, tools.Length, history);
        object choice = tools is [System.Text.Json.Nodes.JsonObject tool] && tool["function"]?["name"]?.ToString() is { } name
            ? new { type = "function", function = new { name } } : "required";
        object request = venice && tools.Length == 0
            ? new { model = target, messages = history, max_tokens = 2048, temperature = 0.1, stream = false }
            : require
            ? new { model = target, messages = history, tools, tool_choice = choice, max_tokens = 2048, temperature = 0.1, stream = false }
            : new { model = target, messages = history, tools, temperature = 0.2, stream = false };
        if (venice) http.Timeout = TimeSpan.FromSeconds(require || tools.Length == 0 ? 35 : 90);
        using var response = await http.PostAsJsonAsync("chat/completions", request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{server.Profile} returned {(int)response.StatusCode}: {TextSafety.Clean(body.Length > 300 ? body[..300] : body)}");
        using var json = JsonDocument.Parse(body);
        // As in LocalInference.ToolChatAsync: a cut-off step can carry half a tool call or file.
        if (json.RootElement.Get("choices").Items().FirstOrDefault().Str("finish_reason") == "length")
            throw new InvalidOperationException("The model reached its output limit before finishing this step. Ask for a smaller change, or split the task.");
        var usage = json.RootElement.Get("usage");
        return (json.RootElement.Get("choices").Items().FirstOrDefault().Get("message").Clone(), usage.Int("prompt_tokens"), usage.Int("completion_tokens"));
    }

    /// <summary>Ollama-style tool-chat history in OpenAI shape: calls get ids, arguments become JSON text, tool results name the call they answer, images become data URLs.</summary>
    internal static System.Text.Json.Nodes.JsonArray OpenAiHistory(IEnumerable<object> messages)
    {
        var history = new System.Text.Json.Nodes.JsonArray(); var pending = new Queue<string>(); var n = 0;
        foreach (var raw in messages)
        {
            var message = JsonSerializer.SerializeToNode(raw)!.AsObject();
            if (message["tool_calls"] is System.Text.Json.Nodes.JsonArray calls)
                foreach (var call in calls.OfType<System.Text.Json.Nodes.JsonObject>())
                {
                    var id = call["id"]?.GetValue<string>() ?? "call_" + n++;
                    call["id"] = id; call["type"] = "function"; pending.Enqueue(id);
                    if (call["function"]?["arguments"] is System.Text.Json.Nodes.JsonObject args) call["function"]!["arguments"] = args.ToJsonString();
                }
            if (message["role"]?.GetValue<string>() == "tool") { message.Remove("tool_name"); message["tool_call_id"] = pending.Count > 0 ? pending.Dequeue() : "call_" + n++; }
            if (message["images"] is System.Text.Json.Nodes.JsonArray images)
            {
                message.Remove("images");
                if (images.Count > 0)
                {
                    var parts = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["type"] = "text", ["text"] = message["content"]?.GetValue<string>() ?? "" });
                    foreach (var image in images) parts.Add(new System.Text.Json.Nodes.JsonObject { ["type"] = "image_url", ["image_url"] = new System.Text.Json.Nodes.JsonObject { ["url"] = "data:image/png;base64," + image!.GetValue<string>() } });
                    message["content"] = parts;
                }
            }
            history.Add(message);
        }
        return history;
    }

    internal const int MaxContext = 65536;

    /// <summary>Venice or OpenRouter: a keyed cloud API, so no loopback rule and no local GPU slot.</summary>
    internal static bool HostedApi(OpenAiServer server) => Venice.Hosted(server) || OpenRouter.Hosted(server);

    // Only resize an instance this process started. A user-managed instance may serve other clients.
    private sealed record StudioInstance(string Key, string Id, int Window);
    private static StudioInstance? managedStudio;
    internal static int StudioWindow(int tokens, int loaded, int ceiling)
    {
        var want = OllamaClient.NextWindow(tokens, loaded, ceiling);
        if (tokens > want - 1024)
            throw new InvalidOperationException("This request exceeds the available context budget. Shorten it or use a larger-context model.");
        return want;
    }

    private static async Task<string> EnsureContextAsync(LocalModel model, HttpClient http, int tokens, CancellationToken ct)
    {
        var key = model.Server!.Model;
        if (ToolPath.Find("lms") is not { } lms) return key;
        JsonElement info;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try { info = (await http.GetFromJsonAsync<JsonElement>("../api/v1/models", timeout.Token)).Get("models").Items().FirstOrDefault(m => m.Str("key") == key); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return key; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException) { return key; }
        if (info.Int("max_context_length") is not int cap || cap <= 0) return key;
        var active = managedStudio;
        foreach (var instance in info.Get("loaded_instances").Items())
        {
            if (instance.Str("id") is not { Length: > 0 } id) continue;
            var window = instance.Get("config").Int("context_length") ?? (id == active?.Id ? active.Window : 0);
            if (window <= 0 || tokens <= window - 1024) return id;
        }
        if (info.Get("loaded_instances").Items().Any(m => m.Str("id") != active?.Id))
            throw new InvalidOperationException("The existing LM Studio instance has a smaller context limit. Increase its context or choose another model.");
        if (active != null) await UnloadAsync();
        ct.ThrowIfCancellationRequested();
        var ceiling = OllamaClient.ContextCeiling(model with { ContextTokens = cap }, OllamaClient.FreeVram());
        var want = StudioWindow(tokens, 0, ceiling);
        var alias = "agentdeck-" + Guid.NewGuid().ToString("N");
        if (key.StartsWith('-') || !await LmsAsync(lms, TimeSpan.FromMinutes(5), ct, "load", key, "-c",
            want.ToString(System.Globalization.CultureInfo.InvariantCulture), "--identifier", alias, "--ttl", "120", "-y"))
            throw new InvalidOperationException("LM Studio could not load the requested context within the local memory budget.");
        managedStudio = new(key, alias, want);
        return alias;
    }

    private static async Task<bool> LmsAsync(string lms, TimeSpan limit, CancellationToken ct, params string[] args)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(lms) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var run = System.Diagnostics.Process.Start(start);
            if (run is null) return false;
            _ = run.StandardOutput.ReadToEndAsync(CancellationToken.None); _ = run.StandardError.ReadToEndAsync(CancellationToken.None); // lms prints load progress; an unread pipe would stall it
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(limit);
            try { await run.WaitForExitAsync(timeout.Token); return run.ExitCode == 0; } catch (OperationCanceledException) { run.Kill(true); ct.ThrowIfCancellationRequested(); }
        }
        catch (System.ComponentModel.Win32Exception) { }
        return false;
    }

    /// <summary>What to ask LM Studio to drop: every model when all is asked for, else only the one AgentDeck loaded. Null: nothing to ask.
    /// Only a running LM Studio is asked for all, because lms starts it when it is not.</summary>
    internal static string[]? UnloadArgs(bool all, bool running, string? own) => all && running ? ["unload", "--all"] : own is null ? null : ["unload", own];

    public static async Task UnloadAsync(bool all = false)
    {
        var id = Interlocked.Exchange(ref managedStudio, null);
        var running = all && new[] { "LM Studio", "llmster" }.Any(n => System.Diagnostics.Process.GetProcessesByName(n).Length > 0);
        if (UnloadArgs(all, running, id?.Id) is { } args && ToolPath.Find("lms") is { } lms)
            await LmsAsync(lms, TimeSpan.FromSeconds(15), CancellationToken.None, args);
    }

    /// <summary>The known servers that answer right now, for the Detect button.</summary>
    public static async Task<string[]> DetectAsync(CancellationToken ct)
    {
        var answered = await Task.WhenAll(Known.Select(async k => (await ModelsAsync(Parse(k.Url)!, ct)).Length > 0 ? k.Url : null));
        return [.. answered.OfType<string>()];
    }

    public static async Task<AgentResult> RunAsync(LocalModel model, string prompt, Attachment[] images, Action<string> delta, CancellationToken ct, object? schema)
    {
        var server = model.Server ?? throw new InvalidOperationException("This model is not served by a local server.");
        if (images.Length != 0) throw new InvalidOperationException("This local server route supports text input.");
        if (!HostedApi(server) && Parse(server.Base.AbsoluteUri) is null) throw new UnauthorizedAccessException("Local servers must be on this PC.");
        using var slot = HostedApi(server) ? null : await OllamaClient.AcquireInferenceSlotAsync(ct, "server"); // one GPU: never two local generations or resident models at once
        using var http = HostedApi(server) ? Venice.Client(server.Key!, Timeout.InfiniteTimeSpan, baseUri: server.Base) : Client(server.Base, Timeout.InfiniteTimeSpan);
        var content = LocalSkills.Augment(prompt);
        var target = server.Profile == "LM Studio" ? await EnsureContextAsync(model, http, (content.Length + 3) / 4 + 16, ct) : server.Model;
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = target,
                messages = new[] { new { role = "user", content } },
                stream = true,
                stream_options = new { include_usage = true },
                temperature = 0.2,
                response_format = schema is null ? null : new { type = "json_schema", json_schema = new { name = "result", schema } }
            }, options: new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull })
        };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            string? message = null;
            try { message = JsonDocument.Parse(body).RootElement.Get("error") is var e && e.ValueKind == JsonValueKind.String ? e.GetString() : e.Str("message"); }
            catch (JsonException) { }
            // A context overflow is told apart from a missing ability (OpenJarvis' typed context-length error); nothing is retried here silently.
            var text = $"{server.Profile}: {TextSafety.Clean(message ?? response.ReasonPhrase ?? response.StatusCode.ToString())}";
            if (message?.Contains("context", StringComparison.OrdinalIgnoreCase) == true) throw new InvalidOperationException(text + " (context length)");
            throw new HttpRequestException($"{server.Profile}: {TextSafety.Clean(message ?? response.ReasonPhrase ?? response.StatusCode.ToString())}", null, response.StatusCode);
        }
        return await LocalInference.ReadCompletionAsync(response, delta, ct, server.Profile, schema is not null);
    }
}
