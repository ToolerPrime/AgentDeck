using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AgentDeck;

/// <summary>Venice (venice.ai): a hosted, OpenAI-compatible model API, reached with the VENICE_API_KEY from Settings > API keys.
/// Its models join the roster as cloud models (Source "venice"), so local-only chats and Going Dark leave them out.</summary>
internal static class Venice
{
    internal const string KeyName = "VENICE_API_KEY";
    internal const string Source = "venice";
    internal static readonly Uri Base = new("https://api.venice.ai/api/v1/");

    /// <summary>Text models the key can use, read from GET /models at runtime (Venice rotates model ids). Empty with no key or no answer.</summary>
    public static async Task<LocalModel[]> DiscoverAsync(string? key, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return [];
        try
        {
            using var http = Client(key, TimeSpan.FromSeconds(8), handler);
            using var json = JsonDocument.Parse(await http.GetStringAsync("models?type=text", ct));
            return Models(json.RootElement, key);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException) { return []; }
    }

    internal static LocalModel[] Models(JsonElement list, string key) =>
        [.. list.Get("data").Items().Where(m => m.Str("type") is null or "text").Select(m => (Id: m.Str("id"), Spec: m.Get("model_spec")))
            .Where(m => m.Id is { Length: > 0 and <= 200 }).DistinctBy(m => m.Id)
            .Select(m => new LocalModel($"Venice · {m.Id}",
                // Vision is left off: the text route sends no images, so a vision task would fail here instead of finding a model that sees.
                m.Spec.Get("capabilities").Get("supportsFunctionCalling").ValueKind == JsonValueKind.True ? ["completion", "tools"] : ["completion"],
                Source: Source, Device: "Venice API (cloud)", ContextTokens: m.Spec.Int("availableContextTokens") ?? 0)
                { Server = new("Venice", Base, m.Id!, key), UsdPerMillion = UsagePreference.Blend(Usd(m.Spec, "input"), Usd(m.Spec, "output")) })];

    // Venice lists text prices as numbers, already in USD per million tokens.
    private static double? Usd(JsonElement spec, string part) =>
        spec.Get("pricing").Get(part).Get("usd") is { ValueKind: JsonValueKind.Number } usd && usd.TryGetDouble(out var value) ? value : null;

    internal static bool Hosted(OpenAiServer server) => server.Key is not null && server.Base.Host == Base.Host;

    // Leave room for clarification on ambiguous jobs. After a tool result (including denial)
    // always allow a normal final answer. Never turn an existing conversation into a new call.
    internal static bool RequireCall(TaskNeeds? needs, int tools, System.Text.Json.Nodes.JsonArray history) =>
        needs is { Tools: true, ExecutionRequired: true } && tools > 0 &&
        (tools == 1 || history.LastOrDefault()?["content"]?.ToString() == LocalWorkspace.MissingCall) &&
        !history.Any(m => m?["role"]?.ToString() == "tool" || m?["tool_calls"] is not null);

    internal static HttpClient Client(string key, TimeSpan timeout, HttpMessageHandler? handler = null, Uri? baseUri = null)
    {
        var http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = baseUri ?? Base, Timeout = timeout };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }
}
