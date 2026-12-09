using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentDeck;

internal sealed record LocalModel(string Name, string[] Capabilities, string? Family = null)
{
    public string? GgufPath { get; init; }
    public bool Vision => Capabilities.Contains("vision");
    public bool Completion => Capabilities.Contains("completion");
    // Imported Gemma 4 GGUFs can accept think=false without advertising thinking.
    public bool CanDisableThinking => Capabilities.Contains("thinking") || Family == "gemma4";
    public override string ToString() => $"{Name}  Â·  {string.Join(", ", Capabilities)}";
}

internal static class OllamaClient
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:11434/"), Timeout = Timeout.InfiniteTimeSpan
    };

    // Desktop and stdio MCP share a single local inference slot. Independent Ollama clients have their own limits.
    internal static async Task<FileStream> AcquireInferenceSlotAsync(CancellationToken ct)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");
        Directory.CreateDirectory(folder);
        return await LocalLease.AcquireAsync(Path.Combine(folder, "ollama-inference.lock"), ct);
    }

    public static async Task<string> ResidentStatusAsync(CancellationToken ct)
    {
        var state = await Http.GetFromJsonAsync<JsonElement>("api/ps", ct);
        var loaded = state.Get("models").Items().Take(4).Select(model =>
        {
            var vram = model.Get("size_vram");
            var memory = vram.ValueKind == JsonValueKind.Number && vram.TryGetInt64(out var bytes) ? $" / {bytes / 1073741824.0:0.0} GiB VRAM" : "";
            return $"{model.Str("name") ?? "Unnamed model"}{memory}";
        }).ToArray();
        return loaded.Length == 0 ? "No model loaded" : "Loaded: " + string.Join(", ", loaded);
    }

    public static async Task<LocalModel[]> DiscoverAsync(CancellationToken ct)
    {
        var list = await Http.GetFromJsonAsync<JsonElement>("api/tags", ct);
        var result = new List<LocalModel>();
        foreach (var model in list.Get("models").Items())
        {
            if (model.Str("name") is not string name || name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) || model.Str("remote_model") is { Length: > 0 })
                continue;
            using var response = await Http.PostAsJsonAsync("api/show", new { model = name }, ct);
            if (!response.IsSuccessStatusCode)
                continue;
            var metadata = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (metadata.Str("remote_model") is { Length: > 0 } || metadata.Str("remote_host") is { Length: > 0 })
                continue;
            var capabilities = metadata.Get("capabilities").Items().Select(x => x.GetString()).OfType<string>().ToArray();
            result.Add(new LocalModel(name, capabilities, metadata.Get("details").Str("family")));
        }
        return result.ToArray();
    }

    /// <summary>One non-streaming chat turn with tool definitions. Returns the assistant message.</summary>
    public static async Task<(JsonElement Message, int? Input, int? Output)> ChatAsync(LocalModel model, IEnumerable<object> messages,
        object[] tools, CancellationToken ct)
    {
        using var slot = await AcquireInferenceSlotAsync(ct);
        using var response = await Http.PostAsJsonAsync("api/chat", new
        {
            model = model.Name, stream = false, think = model.CanDisableThinking ? (bool?)false : null, messages, tools,
            options = new { temperature = 0.1, num_ctx = 16384, num_predict = 4096 }
        }, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }, ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (body.Str("error") is not null || !response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Ollama: {TextSafety.Clean(body.Str("error") ?? response.StatusCode.ToString())}");
        return (body.Get("message").Clone(), body.Int("prompt_eval_count"), body.Int("eval_count"));
    }

    public static async Task<AgentResult> RunAsync(LocalModel model, string prompt, Attachment[] images,
        Action<string> delta, CancellationToken ct, object? schema = null)
    {
        if (!model.Completion || (images.Length > 0 && !model.Vision))
            throw new InvalidOperationException($"{model.Name} does not report the required capabilities.");
        prompt = LocalSkills.Augment(prompt);
        var encoded = new List<string>();
        foreach (var image in images)
            encoded.Add(Convert.ToBase64String(await File.ReadAllBytesAsync(image.Path, ct)));
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(new
            {
                model = model.Name, stream = true, format = schema, think = model.CanDisableThinking ? (bool?)false : null, messages = new[] { new { role = "user", content = prompt, images = encoded } },
                options = new { temperature = 0.2, num_ctx = 8192, num_predict = 1536 }
            }, options: new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull })
        };
        using var slot = await AcquireInferenceSlotAsync(ct);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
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
            }
            if (message.True("done"))
            {
                if (string.IsNullOrWhiteSpace(text.ToString()))
                    throw new InvalidOperationException($"Ollama returned no answer ({message.Str("done_reason") ?? "no reason reported"}). Try a different local model.");
                return new AgentResult(TextSafety.Clean(text.ToString()), message.Int("prompt_eval_count"), message.Int("eval_count"));
            }
        }
        throw new InvalidOperationException("Ollama stream ended before completion.");
    }
}
