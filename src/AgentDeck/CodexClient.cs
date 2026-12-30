using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal sealed class CodexClient : IDisposable
{
    private readonly ProviderProcess process;
    private int nextId;
    internal Action<JsonElement>? Observe { get; init; }
    private bool imageRun;
    /// <summary>Runs on the plan even with purchased credits on the account, stopping while every window is still under 90% (PlanHasRoom), as image runs do.</summary>
    internal bool PlanFirst { get; init; }

    private static readonly string[] Isolation = ["--disable", "shell_tool", "--disable", "hooks",
        "--disable", "apps", "--disable", "plugins", "--disable", "multi_agent",
        "--disable", "multi_agent_v2", "--disable", "skill_mcp_dependency_install", "-c", "mcp_servers={}",
        "-c", "features.sleep_tool=false"]; // asked for a check in an hour, Codex slept through its turn instead of scheduling it. As a setting, because an older Codex refuses a --disable it does not know

    // ponytail: "-c mcp_servers={}" merges instead of clearing ~/.codex/config.toml servers, so each one is switched off by name.
    // Listed once per app session (about a second); a failed listing retries next time and Codex does not start.
    private static readonly Lazy<string[]> UserServers = new(ListUserServers, LazyThreadSafetyMode.PublicationOnly);

    private readonly bool tools = true;

    public CodexClient(string workspace, (string Id, string Url)? connector = null, bool useTools = true)
    {
        tools = useTools;
        Directory.CreateDirectory(workspace);
        process = new ProviderProcess("codex", workspace,
            ["app-server", "--listen", "stdio://", .. Isolation, "-c", McpConfig(UserServers.Value, connector, useTools),
             "-c", "web_search='disabled'", "-c", "model_provider='openai'", "-c", "forced_login_method='chatgpt'"]);
    }

    private readonly NativeRun? native;
    private readonly Dictionary<string, string[]> changes = []; // the files of each edit, for the card that asks about it

    /// <summary>Codex as itself, in a copy of the project: its own tools, skills, connectors and settings, with its sandbox on.</summary>
    public CodexClient(NativeRun run)
    {
        native = run;
        process = NativeAgent.Start(Agent.Codex, run.Worktree, NativeAgent.CodexArgs(NativeAgent.StandIn is null ? UserServers.Value : [], run.Worktree));
    }

    internal static string McpConfig(IEnumerable<string> names, (string Id, string Url)? connector = null, bool useTools = true)
    {
        if (!useTools)
            return "mcp_servers={ " + string.Join(", ", names.Select(name => $"{JsonSerializer.Serialize(name)} = {{ enabled = false }}")) + " }";
        var managed = (BrowserTool.CodexConnectors ? Connectors.CodexIds : []).Append(DeckTools.Server).Concat(BrowserTool.AttachChrome ? [BrowserTool.Server] : Array.Empty<string>()).ToHashSet();
        if (BrowserTool.Globe is not null) managed.Add("gods-eye"); // named by BrowserTool.CodexConfig; the person's own entry must not also be switched off
        var extra = connector is { } c && !managed.Contains(c.Id) ? $", {JsonSerializer.Serialize(c.Id)} = {{ url = {JsonSerializer.Serialize(c.Url)}, enabled = true, startup_timeout_sec = 30 }}" : "";
        if (connector is { } candidate) managed.Add(candidate.Id);
        // One override: repeated mcp_servers overrides replace each other. Inline TOML also preserves dotted names.
        return BrowserTool.CodexConfig[..^2] + extra + string.Concat(names.Where(name => !managed.Contains(name))
            .Select(name => $", {JsonSerializer.Serialize(name)} = {{ enabled = false }}")) + " }";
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
        var exited = cli.WaitForExit(30_000);
        if (!exited) try { cli.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        if (!exited || cli.ExitCode != 0)
            throw new InvalidOperationException("Codex could not list its MCP servers, so AgentDeck did not start it.");
        using var list = JsonDocument.Parse(output.Result);
        return list.RootElement.EnumerateArray().Select(x => x.GetProperty("name").GetString()!).ToArray();
    }

    public async Task<string> InitializeAsync(CancellationToken ct)
    {
        await RequestAsync("initialize", new { clientInfo = new { name = "agentdeck", title = "AgentDeck", version = typeof(CodexClient).Assembly.GetName().Version!.ToString(3) } }, ct);
        await process.SendAsync(new { method = "initialized" }, ct);
        var result = await RequestAsync("account/read", new { refreshToken = false }, ct);
        var account = result.Get("account");
        if (account.Str("type") != "chatgpt")
            throw new InvalidOperationException("Not signed in with ChatGPT. Click here to sign in.");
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

    /// <summary>Clear plan quota left. With purchased credits on the account, Codex starts spending them only once the plan runs out, so an image run stops well before that.</summary>
    internal static bool PlanHasRoom(LimitWindow[] windows) => windows.Length > 0 && windows.All(w => w.UsedPercent < 90);

    /// <summary>One image from Codex's own image tool, on the ChatGPT plan. References are pictures to edit or follow.</summary>
    public static async Task<byte[]> GenerateImageAsync(string workspace, string prompt, Attachment[] references, CancellationToken ct)
    {
        Effort.Value = "low"; UserInput.Value = null; McpApproval.Value = null; // this run only draws: it asks nothing and may approve nothing
        string? png = null, failure = null;
        using var codex = new CodexClient(workspace, useTools: false)
        {
            imageRun = true,
            Observe = message =>
            {
                var item = message.Get("params").Get("item");
                if (message.Str("method") != "item/completed" || item.Str("type") != "imageGeneration") return;
                if (item.Str("result") is { Length: > 0 } data) png = data;
                else failure = item.Get("failure").ValueKind == JsonValueKind.String ? item.Str("failure") : item.Get("failure").Str("message");
            }
        };
        await codex.InitializeAsync(ct);
        var said = "";
        try
        {
            said = (await codex.RunAsync("Use the built-in image_gen tool exactly once, then reply with the word done. Do nothing else. " +
                (references.Length > 0 ? "The attached pictures are the images to edit or use as references. " : "") + "The image to make:\n" + prompt, references, null, _ => { }, ct)).Text;
        }
        catch (InvalidOperationException) when (png is not null) { } // the picture is done; only the closing word was lost
        return Convert.FromBase64String(png ?? throw new InvalidOperationException("Codex did not make an image: " + TextSafety.Clean(failure ?? said)));
    }

    // Set per run by Smart routing; null keeps the old fixed medium effort.
    public static readonly AsyncLocal<string?> Effort = new();
    public static readonly AsyncLocal<string?> Model = new(); // the model picked in the composer; null lets Codex choose
    internal static bool IsUnsupportedModel(string message) => message.Contains("model is not supported", StringComparison.OrdinalIgnoreCase);

    /// <summary>The models this Codex sign-in offers, from the app-server's model/list.</summary>
    public async Task<(string Id, string Label)[]> ListModelsAsync(CancellationToken ct)
    {
        var list = await RequestAsync("model/list", new { }, ct);
        return list.Get("data").Items().Select(m => (Id: m.Str("model") ?? m.Str("id") ?? "", Label: m.Str("displayName") ?? m.Str("model") ?? ""))
            .Where(m => m.Id.Length > 0).ToArray();
    }
    public static readonly AsyncLocal<Func<JsonElement, CancellationToken, Task<JsonElement>>?> UserInput = new();
    public static readonly AsyncLocal<Func<JsonElement, CancellationToken, Task<bool>>?> McpApproval = new();
    internal static string ApprovalPolicy => UserInput.Value is null && McpApproval.Value is null ? "never" : "on-request";
    internal static async Task<bool> ReviewMcpAsync(JsonElement request, CancellationToken ct) => request.Str("mode") == "form" &&
        request.Get("_meta").Str("codex_approval_kind") == "mcp_tool_call" && McpApproval.Value is { } approve && await approve(request.Clone(), ct);

    public async Task<AgentResult> RunAsync(string prompt, Attachment[] images, object? schema,
        Action<string> delta, CancellationToken ct)
    {
        var limits = await GetLimitsAsync(ct);
        if (!limits.CanRun && !((imageRun || PlanFirst) && PlanHasRoom(limits.Windows)))
            throw new InvalidOperationException(limits.Display);
        var started = native is not null ? await OpenNativeAsync(native, ct) : await RequestAsync("thread/start", Model.Value is { } model
            ? new { ephemeral = true, approvalPolicy = ApprovalPolicy, sandbox = "read-only", model }
            : (object)new { ephemeral = true, approvalPolicy = ApprovalPolicy, sandbox = "read-only" }, ct);
        var id = started.Get("thread").Str("id") ?? throw new InvalidOperationException("Codex did not return a thread ID.");
        native?.Started(id);
        var input = new List<object> { new { type = "text", text = (tools ? DeckTools.CodexGuide(WorkspaceSession.Current.Value?.Allowed) : "") + prompt } };
        input.AddRange(images.Select(image => new { type = "localImage", path = image.Path }));
        var output = new StringBuilder();
        var finalMessages = new List<string>();
        int? inputTokens = null;
        int? outputTokens = null;
        string? failure = null;
        string? turnId = null, speaking = null;
        // A full run keeps the effort and sandbox its conversation was opened with, unless the person picked an effort.
        var request = await SendAsync("turn/start", native is not null ? Effort.Value is { } level ? new { threadId = id, input, effort = level } : (object)new { threadId = id, input }
            : new { threadId = id, input, effort = Effort.Value ?? "medium",
            approvalPolicy = ApprovalPolicy, sandboxPolicy = new { type = "readOnly", networkAccess = false }, outputSchema = schema }, ct);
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
                case "turn/plan/updated":
                    WorkChecklist.Updates.Value?.Invoke(WorkChecklist.Parse(p.Get("plan")));
                    break;
                case "item/agentMessage/delta":
                    if (p.Str("delta") is string chunk)
                    {
                        if (native is not null && speaking is not null && speaking != p.Str("itemId")) delta("\n\n"); // it talks between its steps
                        speaking = p.Str("itemId");
                        output.Append(chunk);
                        if (output.Length > 120000)
                            throw new InvalidOperationException("Codex output exceeded the task limit.");
                        delta(chunk);
                    }
                    break;
                case "item/started":
                    var starting = p.Get("item");
                    if (starting.Str("type") == "mcpToolCall" && starting.Str("server") is { } server && server != DeckTools.Server)
                        ToolProgress.Current.Value?.Invoke(ToolProgress.Connector(server, starting.Str("tool") ?? "", starting.Get("arguments")));
                    else if (starting.Str("type") == "webSearch") ToolProgress.Current.Value?.Invoke(new("Browser", "Searching the web"));
                    if (p.Get("item") is { } begun && begun.Str("type") == "commandExecution")
                        ActivityFeed.Current.Value?.Invoke(new ActivityItem(begun.Str("id") ?? "", TextSafety.Clean(begun.Str("command") ?? ""), null, null, false));
                    break;
                case "item/completed":
                    var item = p.Get("item");
                    AgentActivity.FromCodex(item);
                    if (item.Str("type") == "mcpToolCall" && item.Str("server") is { } source && source != DeckTools.Server &&
                        item.Str("status") is "completed" or "failed")
                    {
                        var service = ToolProgress.Connector(source, item.Str("tool") ?? "", item.Get("arguments"));
                        WorkChecklist.ConnectorFinished.Value?.Invoke(service.Brand, item.Str("status") == "completed" &&
                            !item.Get("result").True("isError") && item.Get("error").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null);
                    }
                    if (item.Str("type") == "commandExecution")
                        ActivityFeed.Current.Value?.Invoke(new ActivityItem(item.Str("id") ?? "", TextSafety.Clean(item.Str("command") ?? ""),
                            TextSafety.Clean((item.Str("aggregatedOutput") ?? "")[..Math.Min((item.Str("aggregatedOutput") ?? "").Length, 6000)]), item.Int("exitCode"), true));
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
                    var text = finalMessages.LastOrDefault(m => !string.IsNullOrWhiteSpace(m)) ?? output.ToString(); // it may end on an empty message, as when told to speak up only if something is wrong
                    if (string.IsNullOrWhiteSpace(text))
                        throw new InvalidOperationException("Codex returned an empty response.");
                    return new AgentResult(TextSafety.Clean(text), inputTokens, outputTokens);
            }
        }
    }

    /// <summary>Continues the saved conversation, or starts one when there is none or Codex no longer has it.</summary>
    private async Task<JsonElement> OpenNativeAsync(NativeRun run, CancellationToken ct)
    {
        var options = new Dictionary<string, object> { ["cwd"] = run.Worktree, ["approvalPolicy"] = "on-request", ["sandbox"] = "workspace-write" };
        if (Model.Value is { } model) options["model"] = model;
        if (run.Resume is { } earlier)
            try { return await RequestAsync("thread/resume", new Dictionary<string, object>(options) { ["threadId"] = earlier }, ct); }
            catch (InvalidOperationException) when (!process.Ended) { } // its history was cleared: the chat's own context still goes along
        return await RequestAsync("thread/start", options, ct);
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
            Observe?.Invoke(message.Clone());
            if (native is not null && message.Str("method") == "item/started" && message.Get("params").Get("item") is var edit && edit.Str("type") == "fileChange" && edit.Str("id") is { } editId)
                changes[editId] = edit.Get("changes").Items().Select(c => c.Str("path") ?? "").ToArray();
            if (message.Str("method") is string method && message.Get("id").ValueKind is JsonValueKind.Number or JsonValueKind.String)
            {
                if (method == "mcpServer/elicitation/request")
                {
                    var parameters = message.Get("params");
                    var approved = native is null || parameters.Str("serverName") == DeckTools.Server ? await ReviewMcpAsync(parameters, ct)
                        : parameters.Str("mode") == "form" && parameters.Get("_meta") is var call && call.Str("codex_approval_kind") == "mcp_tool_call" &&
                            await native.ApproveTool(parameters.Str("serverName") ?? "", call.Str("tool_name") ?? "", call.Get("tool_params"), ct);
                    await process.SendAsync(new { id = message.Get("id"), result = new { action = approved ? "accept" : "decline", content = approved ? new { } : null } }, ct);
                    continue;
                }
                if (method is "item/tool/requestUserInput" or "tool/requestUserInput")
                {
                    var answer = UserInput.Value is { } ask ? await ask(message.Get("params").Clone(), ct) : JsonSerializer.SerializeToElement(new { answers = new { } });
                    await process.SendAsync(new { id = message.Get("id"), result = answer }, ct);
                    continue;
                }
                if (native is not null && NativeAgent.CodexAsk(method, message.Get("params"), changes.GetValueOrDefault(message.Get("params").Str("itemId") ?? "") ?? [], native.Worktree) is { } wanted)
                {
                    var allowed = await native.Approve(wanted, ct);
                    await process.SendAsync(new { id = message.Get("id"), result = new { decision = allowed ? "accept" : "decline" } }, ct);
                    continue;
                }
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
