using System.Net.Http;
using System.Text.Json;

namespace AgentDeck;

/// <summary>OpenRouter (openrouter.ai): one OpenAI-compatible key for the big open-weight models no home GPU can hold (Amazon Ergo, Kimi,
/// DeepSeek, GLM, MiniMax, Qwen Max). Reached with OPENROUTER_API_KEY from Settings > API keys. Its models join the roster as cloud models
/// (Source "openrouter"): local-only chats and Going Dark leave them out, rentals allowed or not.</summary>
internal static class OpenRouter
{
    internal const string KeyName = "OPENROUTER_API_KEY";
    internal const string Source = "openrouter";
    internal static readonly Uri Base = new("https://openrouter.ai/api/v1/");

    // shortcut: a fixed pick of the strongest open models, checked against /models so a retired id just drops out; refresh the list when new flagships ship.
    internal static readonly string[] Picks = ["amazon/ergo-1.0", "moonshotai/kimi-k3.1-pro", "~moonshotai/kimi-pro-latest", "deepseek/deepseek-v4.1-flash-1214",
        "~deepseek/deepseek-pro-latest", "z-ai/glm-5.4", "minimax/minimax-m4", "qwen/qwen4-max", "mistralai/mistral-large-4-0", "x-ai/grok-4.7"];

    public static async Task<LocalModel[]> DiscoverAsync(string? key, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return [];
        try
        {
            using var http = Client(key, TimeSpan.FromSeconds(8), handler);
            using var json = JsonDocument.Parse(await http.GetStringAsync("models", ct));
            return Models(json.RootElement, key);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException) { return []; }
    }

    internal static LocalModel[] Models(JsonElement list, string key) =>
        [.. list.Get("data").Items().Select(m => (Id: m.Str("id"), M: m)).Where(m => m.Id is not null && Picks.Contains(m.Id)).DistinctBy(m => m.Id)
            .OrderBy(m => Array.IndexOf(Picks, m.Id))
            .Select(m => new LocalModel($"OpenRouter · {m.Id!.TrimStart('~')}",
                // Vision is left off, as for Venice: the hosted text route sends no images.
                m.M.Get("supported_parameters").Items().Any(p => p.GetString() == "tools") ? ["completion", "tools"] : ["completion"],
                Source: Source, Device: "OpenRouter API (cloud)", ContextTokens: m.M.Int("context_length") ?? 0) { Server = new("OpenRouter", Base, m.Id, key) })];

    internal static bool Hosted(OpenAiServer server) => server.Key is not null && server.Base.Host == Base.Host;

    internal static HttpClient Client(string key, TimeSpan timeout, HttpMessageHandler? handler = null) => Venice.Client(key, timeout, handler, Base);
}
