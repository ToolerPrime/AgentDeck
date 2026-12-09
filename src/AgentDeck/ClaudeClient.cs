using System.IO;
using System.Text.Json;

namespace AgentDeck;

internal static class ClaudeClient
{
    // Latest limit reports from Claude Code runs, keyed by rateLimitType (five_hour, seven_day, ...).
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LimitWindow> Limits = new();

    public static async Task VerifyAsync(string workspace, CancellationToken ct)
    {
        Directory.CreateDirectory(workspace);
        using var cli = new ProviderProcess("claude", workspace, ["auth", "status", "--json"]);
        var result = await cli.ReadAllAsync(ct);
        if (await cli.ExitAsync(ct) != 0)
            throw new InvalidOperationException("Claude Code needs a subscription login. Run claude auth login in a terminal and refresh health.");
        using var document = JsonDocument.Parse(result);
        var account = document.RootElement;
        if (!account.True("loggedIn") || account.Str("authMethod") != "claude.ai" || account.Str("apiProvider") != "firstParty")
            throw new InvalidOperationException("Claude Code did not report a first-party Claude subscription login.");
    }

    // Set per run by an agent profile ("opus", "sonnet"); null keeps Claude Code's default model.
    public static readonly AsyncLocal<string?> Model = new();

    public static async Task<AgentResult> RunAsync(string workspace, string prompt, Action<string> delta, CancellationToken ct)
    {
        await VerifyAsync(workspace, ct);
        var allowed = BrowserTool.ClaudeAllowedTools;
        using var cli = new ProviderProcess("claude", workspace, ["--print", "--verbose", "--output-format", "stream-json",
            "--include-partial-messages", .. (Model.Value is { } model ? new[] { "--model", model } : []), "--setting-sources", "", "--strict-mcp-config", "--mcp-config", BrowserTool.ClaudeConfig,
            .. (allowed.Length > 0 ? new[] { "--allowedTools", string.Join(",", allowed) } : []), "--tools", "", "--disable-slash-commands", "--no-chrome", "--no-session-persistence", "--permission-mode", "dontAsk"], useWorkspaceTools: true);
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
            if (message.Str("type") == "rate_limit_event")
                RecordLimit(message.Get("rate_limit_info"));
            if (message.Str("type") != "result")
                continue;
            var text = message.Str("result") ?? "Claude Code did not return an answer.";
            if (message.True("is_error") || message.Str("subtype") != "success")
                throw new InvalidOperationException(TextSafety.Clean(text));
            var usage = message.Get("usage");
            result = new AgentResult(TextSafety.Clean(text), usage.Int("input_tokens"), usage.Int("output_tokens"));
        }
        if (await cli.ExitAsync(ct) != 0 || result is null)
            throw await cli.FailureAsync("Claude Code", ct);
        return result;
    }

    // ponytail: field names follow the Agent SDK rate_limit_event; not yet seen live from this CLI. Unknown shapes are ignored.
    internal static void RecordLimit(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Object || info.Str("rateLimitType") is not string type)
            return;
        double? used = info.Get("utilization") is { ValueKind: JsonValueKind.Number } u
            ? (u.GetDouble() <= 1 ? u.GetDouble() * 100 : u.GetDouble()) : null;
        DateTimeOffset? resets = info.Get("resetsAt") is { ValueKind: JsonValueKind.Number } r ? LimitWindow.FromUnix(r.GetDouble()) : null;
        Limits[type] = new LimitWindow(type switch
        {
            "five_hour" => "5-hour limit",
            "seven_day" => "Weekly · all models",
            "seven_day_opus" => "Weekly · Opus",
            "seven_day_sonnet" => "Weekly · Sonnet",
            _ => type.Replace('_', ' '),
        }, used, resets, info.Str("status"));
    }
}
