using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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

    // Stable picks plus recent tool-capable releases from known publisher namespaces.
    internal static readonly string[] Picks = ["amazon/ergo-1.0", "moonshotai/kimi-k3.1-pro", "~moonshotai/kimi-pro-latest", "deepseek/deepseek-v4.1-flash-1214",
        "~deepseek/deepseek-pro-latest", "z-ai/glm-5.4", "minimax/minimax-m4", "qwen/qwen4-max", "mistralai/mistral-large-4-0", "x-ai/grok-4.7",
        "mistralai/mistral-5-nano", "mistralai/mistral-5-flash", "nvidia/nemotron-3-nano-30b-a3b", "~deepseek/deepseek-flash-latest"];

    private static bool Recent(string id, JsonElement m)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return m.TryGetProperty("created", out var created) && created.ValueKind == JsonValueKind.Number &&
            created.TryGetInt64(out var epoch) && epoch <= now && epoch >= now - 30 * 86400 &&
            System.Text.RegularExpressions.Regex.IsMatch(id, @"^(deepseek/deepseek-v|qwen/qwen|nvidia/nemotron-|mistralai/mistral-|anthropic/claude-|openai/gpt-|google/gemini-|x-ai/grok-)[a-z0-9.-]+$") &&
            m.Get("supported_parameters").Items().Any(p => p.GetString() == "tools") &&
            m.Get("architecture").Get("output_modalities").Items().Any(p => p.GetString() == "text");
    }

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
        [.. list.Get("data").Items().Select(m => (Id: m.Str("id"), M: m)).Where(m => m.Id is not null && (Picks.Contains(m.Id) || Recent(m.Id, m.M))).DistinctBy(m => m.Id)
            .OrderBy(m => Array.IndexOf(Picks, m.Id) is >= 0 and var index ? index : Picks.Length).Take(Picks.Length + 24)
            .Select(m => new LocalModel($"OpenRouter · {m.Id!.TrimStart('~')}",
                // Vision is left off, as for Venice: the hosted text route sends no images.
                m.M.Get("supported_parameters").Items().Any(p => p.GetString() == "tools") ? ["completion", "tools"] : ["completion"],
                Source: Source, Device: "OpenRouter API (cloud)", ContextTokens: m.M.Int("context_length") ?? 0)
                { Server = new("OpenRouter", Base, m.Id, key), UsdPerMillion = UsagePreference.Blend(PerMillion(m.M, "prompt"), PerMillion(m.M, "completion")) })];

    // OpenRouter lists prices as text, in USD for one token.
    private static double? PerMillion(JsonElement model, string part) =>
        double.TryParse(model.Get("pricing").Str(part), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var usd) ? usd * 1_000_000 : null;

    // One click instead of a pasted key: OpenRouter's PKCE sign-in mints a key on the person's own account. A localhost callback on any port is allowed.
    internal static async Task<string> SignInAsync(Action<Uri> openBrowser, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var verifier = B64(RandomNumberGenerator.GetBytes(32));
        var challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = B64(RandomNumberGenerator.GetBytes(16));
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var callback = $"http://localhost:{port}/callback";
        openBrowser(new Uri($"https://openrouter.ai/auth?callback_url={Uri.EscapeDataString(callback)}&code_challenge={challenge}&code_challenge_method=S256&key_label=AgentDeck&state={state}"));
        string? code = null;
        using (ct.Register(listener.Stop))
            while (code is null)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { ct.ThrowIfCancellationRequested(); throw; }
                var q = ctx.Request.QueryString;
                var denied = q["error"] is { Length: > 0 };
                if (ctx.Request.Url?.AbsolutePath == "/callback" && q["state"] == state && q["code"] is { Length: > 0 } got) code = got;
                var page = Encoding.UTF8.GetBytes("<p style='font-family:Segoe UI,sans-serif'>" + (code is not null ? "AgentDeck is connected to OpenRouter. You can close this tab."
                    : denied ? "OpenRouter sign-in was cancelled." : "Waiting for OpenRouter sign-in.") + "</p>");
                ctx.Response.ContentType = "text/html; charset=utf-8";
                await ctx.Response.OutputStream.WriteAsync(page, ct);
                ctx.Response.Close();
                if (denied) throw new InvalidOperationException("OpenRouter sign-in was cancelled.");
            }
        using var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(20);
        using var response = await http.PostAsync("https://openrouter.ai/api/v1/auth/keys",
            JsonContent.Create(new { code, code_verifier = verifier, code_challenge_method = "S256" }), ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"OpenRouter refused the sign-in ({(int)response.StatusCode}). Try again.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.Str("key") ?? throw new InvalidOperationException("OpenRouter sent no key. Try again.");
    }

    internal static bool Hosted(OpenAiServer server) => server.Key is not null && server.Base.Host == Base.Host;

    internal static HttpClient Client(string key, TimeSpan timeout, HttpMessageHandler? handler = null) => Venice.Client(key, timeout, handler, Base);
}
