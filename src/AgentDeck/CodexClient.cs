using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal sealed class CodexClient : IDisposable
{
    private readonly ProviderProcess process;
    private int nextId;

    private static readonly string[] Isolation = ["--disable", "shell_tool", "--disable", "hooks",
        "--disable", "apps", "--disable", "plugins", "--disable", "multi_agent",
        "--disable", "multi_agent_v2", "--disable", "skill_mcp_dependency_install", "-c", "mcp_servers={}"];

    // ponytail: "-c mcp_servers={}" merges instead of clearing ~/.codex/config.toml servers, so each one is switched off by name.
    // Listed once per app session (about a second); a failed listing retries next time and Codex does not start.
    private static readonly Lazy<string[]> UserServers = new(ListUserServers, LazyThreadSafetyMode.PublicationOnly);

    public CodexClient(string workspace)
    {
        Directory.CreateDirectory(workspace);
        var off = UserServers.Value.SelectMany(name => System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9_-]+$")
            ? new[] { "-c", $"mcp_servers.{name}.enabled=false" }
            : throw new InvalidOperationException($"Codex has an MCP server AgentDeck cannot switch off ({name}), so AgentDeck did not start it."));
        process = new ProviderProcess("codex", workspace,
            ["app-server", "--listen", "stdio://", .. Isolation, "-c", BrowserTool.CodexConfig, .. off,
             .. (GitHubConnector.Configured ? Array.Empty<string>() : new[] { "-c", $"mcp_servers.{GitHubConnector.Server}.enabled=false" }),
             .. (BrowserTool.EmbeddedPipe is null ? new[] { "-c", $"mcp_servers.{EmbeddedBrowserMcp.Name}.enabled=false" } : []),
             "-c", "web_search='disabled'", "-c", "model_provider='openai'", "-c", "force_login_method='chatgpt'"], useWorkspaceTools: true);
    }

    internal static string[] ListUserServers()
    {
        var exe = ToolPath.Find("codex") ?? throw new InvalidOperationException("Codex CLI was not found.");
        var start = new System.Diagnostics.ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in (string[])["mcp", "list", "--json", .. Isolation])
            start.ArgumentList.Add(arg);
        using var cli = System.Diagnostics.Process.Start(start)!;
        _ = cli.StandardError.ReadToEndAsync();
        var output = cli.StandardOutput.ReadToEndAsync();
        if (!cli.WaitForExit(30_000) || cli.ExitCode != 0)
            throw new InvalidOperationException("Codex could not list its MCP servers, so AgentDeck did not start it.");
        using var list = JsonDocument.Parse(output.Result);
        return list.RootElement.EnumerateArray().Select(x => x.GetProperty("name").GetString()!).Where(x => x != BrowserTool.Server && x != GitHubConnector.Server && x != EmbeddedBrowserMcp.Name).ToArray();
    }

    public async Task<string> InitializeAsync(CancellationToken ct)
    {
        await RequestAsync("initialize", new { clientInfo = new { name = "agentdeck", title = "AgentDeck", version = "0.1.0" } }, ct);
        await process.SendAsync(new { method = "initialized" }, ct);
        var result = await RequestAsync("account/read", new { refreshToken = false }, ct);
        var account = result.Get("account");
        if (account.Str("type") != "chatgpt")
            throw new InvalidOperationException("Codex needs a ChatGPT login. Run codex login in a terminal, then refresh health.");
        return account.Str("planType") ?? "ChatGPT";
    }

    public async Task<(bool CanRun, string Display, LimitWindow[] Windows)> GetLimitsAsync(CancellationToken ct)
    {
        var result = await RequestAsync("account/rateLimits/read", new { }, ct);
        var windows = result.Get("rateLimits");
        var percentages = new List<string>();
        var parsed = new List<LimitWindow>();
        var exhausted = false;
        foreach (var name in new[] { "primary", "secondary" })
        {
            var window = windows.Get(name);
            if (window.Get("usedPercent") is { ValueKind: JsonValueKind.Number } used)
            {
                var percent = used.GetDouble();
                exhausted |= percent >= 100;
                percentages.Add($"{percent:0.#}% used ({window.Int("windowDurationMins")?.ToString() ?? "?"} min window)");
                parsed.Add(new LimitWindow(LimitWindow.Name(window.Int("windowDurationMins")), percent,
                    window.Get("resetsAt") is { ValueKind: JsonValueKind.Number } at ? LimitWindow.FromUnix(at.GetDouble()) : null));
            }
        }
        var canRun = percentages.Count > 0 && !exhausted && !windows.Get("credits").True("hasCredits");
        if (!canRun)
            percentages.Add("Subscription-only runs paused (limits unavailable, exhausted, or paid credits present).");
        return (canRun, string.Join(" · ", percentages), parsed.ToArray());
    }

    public async Task<AgentResult> RunAsync(string prompt, Attachment[] images, object? schema,
        Action<string> delta, CancellationToken ct)
    {
        var limits = await GetLimitsAsync(ct);
        if (!limits.CanRun)
            throw new InvalidOperationException(limits.Display);
        var started = await RequestAsync("thread/start",
            new { ephemeral = true, approvalPolicy = "never", sandbox = "read-only" }, ct);
        var id = started.Get("thread").Str("id") ?? throw new InvalidOperationException("Codex did not return a thread ID.");
        var input = new List<object> { new { type = "text", text = prompt } };
        input.AddRange(images.Select(image => new { type = "localImage", path = image.Path }));
        var output = new StringBuilder();
        var finalMessages = new List<string>();
        int? inputTokens = null;
        int? outputTokens = null;
        string? failure = null;
        string? turnId = null;
        var request = await SendAsync("turn/start", new { threadId = id, input, effort = "medium",
            approvalPolicy = "never", sandboxPolicy = new { type = "readOnly", networkAccess = false }, outputSchema = schema }, ct);
        while (true)
        {
            var message = await ReadAsync(ct);
            if (message.Int("id") == request && message.Str("method") is null)
            {
                ThrowRpcError(message);
                turnId = message.Get("result").Get("turn").Str("id");
                continue;
            }

            var p = message.Get("params");
            if (p.Str("threadId") != id || (turnId is not null && p.Str("turnId") is string eventTurn && eventTurn != turnId))
                continue;
            switch (message.Str("method"))
            {
                case "item/agentMessage/delta":
                    if (p.Str("delta") is string chunk)
                    {
                        output.Append(chunk);
                        if (output.Length > 120000)
                            throw new InvalidOperationException("Codex output exceeded the task limit.");
                        delta(chunk);
                    }
                    break;
                case "item/completed":
                    var item = p.Get("item");
                    if (item.Str("type") == "agentMessage" && item.Str("text") is string answer)
                        finalMessages.Add(answer);
                    break;
                case "thread/tokenUsage/updated":
                    var total = p.Get("tokenUsage").Get("total");
                    inputTokens = total.Int("inputTokens");
                    outputTokens = total.Int("outputTokens");
                    break;
                case "error":
                    failure = p.Get("error").Str("message") ?? failure;
                    break;
                case "turn/completed":
                    var turn = p.Get("turn");
                    if (turn.Str("status") != "completed")
                        throw new InvalidOperationException(TextSafety.Clean(turn.Get("error").Str("message") ?? failure ?? "Codex turn did not complete."));
                    var text = finalMessages.LastOrDefault() ?? output.ToString();
                    if (string.IsNullOrWhiteSpace(text))
                        throw new InvalidOperationException("Codex returned an empty response.");
                    return new AgentResult(TextSafety.Clean(text), inputTokens, outputTokens);
            }
        }
    }

    public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken ct)
    {
        var id = await SendAsync(method, parameters, ct);
        while (true)
        {
            var message = await ReadAsync(ct);
            if (message.Int("id") != id || message.Str("method") is not null)
                continue;
            ThrowRpcError(message);
            return message.Get("result");
        }
    }

    private async Task<int> SendAsync(string method, object parameters, CancellationToken ct)
    {
        var id = ++nextId;
        await process.SendAsync(new { id, method, @params = parameters }, ct);
        return id;
    }

    private async Task<JsonElement> ReadAsync(CancellationToken ct)
    {
        while (await process.ReadLineAsync(ct) is string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            using var document = JsonDocument.Parse(line);
            var message = document.RootElement;
            if (message.Str("method") is string method && message.Get("id").ValueKind is JsonValueKind.Number or JsonValueKind.String)
            {
                object response = method switch
                {
                    "item/commandExecution/requestApproval" or "item/fileChange/requestApproval" => new { id = message.Get("id"), result = new { decision = "decline" } },
                    _ => new { id = message.Get("id"), error = new { code = -32601, message = "AgentDeck does not grant this request." } }
                };
                await process.SendAsync(response, ct);
                continue;
            }
            return message.Clone();
        }
        throw await process.FailureAsync("Codex app-server", ct);
    }

    private static void ThrowRpcError(JsonElement message)
    {
        if (message.Get("error").Str("message") is string error)
            throw new InvalidOperationException(TextSafety.Clean(error));
    }

    public void Dispose() => process.Dispose();
}
