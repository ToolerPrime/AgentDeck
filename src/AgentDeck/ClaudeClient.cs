using System.Net.Http;
using System.IO;
using System.Text.Json;

namespace AgentDeck;

internal static class ClaudeClient
{
    // Latest limit reports from Claude Code runs, keyed by rateLimitType (five_hour, seven_day, ...).
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LimitWindow> Limits = new();

    internal static readonly AsyncLocal<string?> Effort = new();
    internal static string[] EffortArgs(string? model, string? effort) =>
        model is "sonnet" or "opus" && effort is "low" or "medium" or "high" or "xhigh"
            ? ["--effort", model == "sonnet" && effort == "xhigh" ? "high" : effort] : [];

    internal const string SignIn = "Not signed in. Click here to sign in with your Claude subscription.";

    public static async Task VerifyAsync(string workspace, CancellationToken ct)
    {
        Directory.CreateDirectory(workspace);
        using var cli = new ProviderProcess("claude", workspace, ["auth", "status", "--json"]);
        var result = await cli.ReadAllAsync(ct);
        if (await cli.ExitAsync(ct) != 0)
            throw new InvalidOperationException(SignIn);
        using var document = JsonDocument.Parse(result);
        var account = document.RootElement;
        if (!account.True("loggedIn"))
            throw new InvalidOperationException(SignIn);
        // claude.ai = `claude auth login`, oauth_token = `claude setup-token`; both use the subscription, never API credits.
        if (account.Str("apiProvider") != "firstParty" || account.Str("authMethod") is not ("claude.ai" or "oauth_token"))
            throw new InvalidOperationException($"Signed in with {account.Str("authMethod") ?? "an API key"}, not a Claude subscription. {SignIn}");
    }

    // Set per run by an agent profile ("opus", "sonnet"); null keeps Claude Code's default model.
    public static readonly AsyncLocal<string?> Model = new();

    internal static string[] Args(string? usable, string? effort, bool useTools) => ["--print", "--verbose", "--output-format", "stream-json",
        "--include-partial-messages", .. EffortArgs(usable, effort), .. (usable is { } model ? new[] { "--model", model } : []), "--setting-sources", "", "--strict-mcp-config", "--mcp-config", useTools ? BrowserTool.ClaudeConfig : """{"mcpServers":{}}""",
        .. (useTools ? ClaudeApproval.Arguments() : []), "--tools", "", "--disable-slash-commands", "--no-chrome", "--no-session-persistence", "--permission-mode", "dontAsk"];

    public static async Task<AgentResult> RunAsync(string workspace, string prompt, Action<string> delta, CancellationToken ct, bool useTools = true)
    {
        await VerifyAsync(workspace, ct);
        var usable = MainWindow.ClaudeModelWithRoom(Model.Value);
        using var cli = new ProviderProcess("claude", workspace, Args(usable, Effort.Value, useTools));
        await cli.WriteAndCloseAsync(prompt, ct);
        AgentResult? result = null;
        while (await cli.ReadLineAsync(ct) is string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            using var document = JsonDocument.Parse(line);
            var message = document.RootElement;
            if (message.Str("type") == "stream_event" && message.Get("event").Get("delta").Str("text") is string chunk)
                delta(chunk);
            AgentActivity.FromClaude(message);
            if (message.Str("type") == "rate_limit_event")
                RecordLimit(message.Get("rate_limit_info"));
            if (message.Str("type") != "result")
                continue;
            result = Answer(message);
        }
        if (await cli.ExitAsync(ct) != 0 || result is null)
            throw await cli.FailureAsync("Claude Code", ct);
        return result;
    }

    /// <summary>The answer in a stream's closing "result" message, or its error.</summary>
    internal static AgentResult Answer(JsonElement message)
    {
        var text = message.Str("result") ?? message.Get("errors").Items().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e))
            ?? "Claude Code did not return an answer.";
        if (message.True("is_error") || message.Str("subtype") != "success")
            throw new InvalidOperationException(TextSafety.Clean(text));
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Claude Code did not return an answer.");
        var usage = message.Get("usage");
        return new AgentResult(TextSafety.Clean(text), usage.Int("input_tokens"), usage.Int("output_tokens"));
    }

    // ponytail: field names follow the Agent SDK rate_limit_event; not yet seen live from this CLI. Unknown shapes are ignored.
    internal static void RecordLimit(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Object || info.Str("rateLimitType") is not string type)
            return;
        double? used = info.Get("utilization") is { ValueKind: JsonValueKind.Number } u
            ? (u.GetDouble() <= 1 ? u.GetDouble() * 100 : u.GetDouble()) : null;
        DateTimeOffset? resets = info.Get("resetsAt") is { ValueKind: JsonValueKind.Number } r ? LimitWindow.FromUnix(r.GetDouble()) : null;
        Limits[type] = new LimitWindow(LimitLabel(type), used, resets, info.Str("status"));
    }

    private static string LimitLabel(string type) => type switch
    {
        "five_hour" => "5-hour limit",
        "seven_day" => "Weekly · all models",
        "seven_day_opus" => "Weekly · Opus",
        "seven_day_sonnet" => "Weekly · Sonnet",
        _ => type.Replace('_', ' '),
    };

    private static readonly HttpClient UsageHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    // The live plan usage Claude Code's /usage shows, read with the CLI's own sign-in. An expired token is left alone:
    // Claude Code rotates it on its next run, and AgentDeck reads again after every run.
    internal static async Task<bool> ReadPlanUsageAsync(CancellationToken ct)
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");
            using var creds = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
            var oauth = creds.RootElement.Get("claudeAiOauth");
            if (oauth.Str("accessToken") is not string token
                || oauth.Get("expiresAt") is { ValueKind: JsonValueKind.Number } exp && LimitWindow.FromUnix(exp.GetDouble()) <= DateTimeOffset.Now)
                return false;
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
            request.Headers.Authorization = new("Bearer", token);
            request.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            using var response = await UsageHttp.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return ApplyPlanUsage(doc.RootElement);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }

    // five_hour / seven_day* objects carry utilization in percent; a null window is not running, so it shows as gone, not as an old number.
    internal static bool ApplyPlanUsage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("seven_day", out _)) return false;
        Limits.Clear();
        foreach (var p in root.EnumerateObject().Where(p => p.Name is "five_hour" || p.Name.StartsWith("seven_day", StringComparison.Ordinal)))
        {
            if (p.Value.Get("utilization") is not { ValueKind: JsonValueKind.Number } u) continue;
            DateTimeOffset? resets = p.Value.Get("resets_at") switch
            {
                { ValueKind: JsonValueKind.String } s when DateTimeOffset.TryParse(s.GetString(), out var at) => at,
                { ValueKind: JsonValueKind.Number } n => LimitWindow.FromUnix(n.GetDouble()),
                _ => null,
            };
            Limits[p.Name] = new LimitWindow(LimitLabel(p.Name), u.GetDouble(), resets);
        }
        return true;
    }
}
