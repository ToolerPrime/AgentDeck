using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDeck;

/// <summary>One saved conversation with the real Claude Code or Codex, and the copy of the project it works in.</summary>
internal sealed record NativeSession(string Agent, string Id, string Worktree);

/// <summary>Something the program may not do by itself. Always: the person is asked in Full mode too. Once: no "Always allow".
/// Phone: Detail shows all of one single action, so the paired phone may answer too.</summary>
internal sealed record NativeAsk(string Title, string Detail, bool Always = false, bool Once = false, bool Phone = false);

/// <summary>What a full run of Claude Code or Codex needs from AgentDeck. Every callback may come from any thread.</summary>
internal sealed record NativeRun(string Worktree, string? Resume)
{
    /// <summary>The conversation's id, as soon as it is known.</summary>
    public Action<string> Started { get; init; } = _ => { };
    public required Func<NativeAsk, CancellationToken, Task<bool>> Approve { get; init; }
    /// <summary>A call to one of the program's own connectors: server, tool, arguments.</summary>
    public required Func<string, string, JsonElement, CancellationToken, Task<bool>> ApproveTool { get; init; }
    /// <summary>A multiple-choice question from the agent. Null: the person did not answer.</summary>
    public required Func<string, string[], CancellationToken, Task<string?>> Question { get; init; }
}

/// <summary>
/// Claude Code and Codex as themselves: their own file, shell, search and sub-agent tools, the person's own skills, connectors and settings, and a
/// conversation that can be continued. They work in a copy of the project. The programs' own permission checks stay on, and what those would ask
/// the person comes to AgentDeck instead: over the program's own input and output, so no answer means no.
/// </summary>
internal static class NativeAgent
{
    /// <summary>Tests put a recording program here. Null in the app.</summary>
    internal static Func<Agent, (string File, string[] First)>? StandIn { get; set; }

    internal static bool Takes(Agent agent) => agent is Agent.Codex or Agent.Claude or Agent.Acp;

    internal static ProviderProcess Start(Agent agent, string folder, IEnumerable<string> args)
    {
        var (file, first) = StandIn?.Invoke(agent) ?? (agent == Agent.Claude ? "claude" : "codex", []);
        // It has a shell of its own, so AgentDeck's connector keys never reach it. Its own connectors use its own sign-ins.
        return new ProviderProcess(file, folder, [.. first, .. args], withoutConnectorSecrets: true);
    }

    // ---- Claude Code ----

    // They leave the project copy, act after the run is over, or talk to the person's other sessions.
    private static readonly string[] ClaudeWithout = ["EnterWorktree", "ExitWorktree", "EnterPlanMode", "ExitPlanMode", "CronCreate", "CronDelete", "RemoteTrigger", "ScheduleWakeup",
        "PushNotification", "SendMessage", "ListAgents", "SendToProject", "SendToProjectContext"];

    // "user" only: a project's own .claude/settings.json can hold commands that run by themselves, and nobody has said yes to those. The project's CLAUDE.md
    // travels in the prompt instead.
    internal static string[] ClaudeArgs(string? model, string? effort, string session, bool resume) => ["--print", "--verbose", "--output-format", "stream-json", "--input-format", "stream-json",
        "--include-partial-messages", .. ClaudeClient.EffortArgs(model, effort), .. (model is null ? Array.Empty<string>() : ["--model", model]), "--setting-sources", "user",
        "--mcp-config", BrowserTool.GrokConfig, "--allowedTools", "mcp__" + DeckTools.Server, "--disallowedTools", string.Join(",", ClaudeWithout),
        "--no-chrome", "--permission-mode", "acceptEdits", "--permission-prompt-tool", "stdio", resume ? "--resume" : "--session-id", session];

    public static async Task<AgentResult> RunClaudeAsync(NativeRun run, string prompt, Attachment[] images, Action<string> delta, CancellationToken ct)
    {
        if (StandIn is null) await ClaudeClient.VerifyAsync(run.Worktree, ct);
        var id = run.Resume ?? Guid.NewGuid().ToString();
        using var cli = Start(Agent.Claude, run.Worktree, ClaudeArgs(MainWindow.ClaudeModelWithRoom(ClaudeClient.Model.Value), ClaudeClient.Effort.Value, id, run.Resume is not null));
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = TextSafety.Clean(prompt) });
        foreach (var image in images)
            content.Add(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64",
                ["media_type"] = Path.GetExtension(image.Path).ToLowerInvariant() == ".png" ? "image/png" : "image/jpeg", ["data"] = Convert.ToBase64String(await File.ReadAllBytesAsync(image.Path, ct)) } });
        // Who pays is asked before any work is sent: the person's own Claude settings can hold an API key, and that is billed by use.
        await cli.SendAsync(new { type = "control_request", request_id = "account", request = new { subtype = "initialize" } }, ct);
        var sent = false;
        AgentResult? result = null;
        var wrote = false;
        while (await cli.ReadLineAsync(ct) is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            var message = document.RootElement;
            switch (message.Str("type"))
            {
                case "control_response" when !sent && message.Get("response").Str("request_id") == "account":
                    var account = message.Get("response").Get("response").Get("account");
                    if (message.Get("response").Str("subtype") != "success") throw new InvalidOperationException("Claude Code did not say which account it uses, so AgentDeck stopped it. Update Claude Code and try again.");
                    Subscription(account.Str("apiKeySource"), account.Str("apiProvider"));
                    await cli.SendAsync(new { type = "user", message = new { role = "user", content } }, ct);
                    sent = true;
                    break;
                case "system" when message.Str("subtype") == "init":
                    Subscription(message.Str("apiKeySource"), null);
                    run.Started(id);
                    break;
                case "stream_event" when message.Str("parent_tool_use_id") is null: // a sub-agent's words are not the answer
                    if (message.Get("event") is var step && step.Str("type") == "content_block_start" && step.Get("content_block").Str("type") == "text" && wrote) delta("\n\n");
                    if (step.Get("delta").Str("text") is string chunk) { wrote = true; delta(chunk); }
                    break;
                case "assistant":
                    AgentActivity.FromClaude(message);
                    break;
                case "rate_limit_event":
                    ClaudeClient.RecordLimit(message.Get("rate_limit_info"));
                    break;
                case "control_request":
                    var request = message.Get("request");
                    object answer = request.Str("subtype") == "can_use_tool" ? await ClaudeAnswerAsync(run, request, ct) : new { };
                    await cli.SendAsync(new { type = "control_response", response = new { subtype = "success", request_id = message.Str("request_id"), response = answer } }, ct);
                    break;
                case "result":
                    var first = result is null;
                    result = ClaudeClient.Answer(message);
                    if (first) await cli.WriteAndCloseAsync("", ct); // one message per run: with its input closed the program ends
                    break;
            }
        }
        if (await cli.ExitAsync(ct) != 0 || result is null) throw await cli.FailureAsync("Claude Code", ct);
        return result;
    }

    private static void Subscription(string? key, string? provider)
    {
        if (key is null or "none" or "oauth" && (provider is null or "firstParty")) return;
        throw new InvalidOperationException($"Claude Code is set to use {(key is null or "none" or "oauth" ? provider : "an API key (" + key + ")")}, which is billed by use, not your subscription. AgentDeck stopped before sending it anything. Remove that from your Claude Code settings, then try again.");
    }

    private static async Task<object> ClaudeAnswerAsync(NativeRun run, JsonElement request, CancellationToken ct)
    {
        var tool = request.Str("tool_name") ?? "";
        var input = request.Get("input").Clone();
        const string refused = "The person did not allow this in AgentDeck. Do not retry it. Go on without it, or say what you would do instead.";
        if (tool == "AskUserQuestion")
        {
            var answers = new Dictionary<string, string>();
            foreach (var question in input.Get("questions").Items())
                if (question.Str("question") is { Length: > 0 } text)
                {
                    if (await run.Question(text, question.Get("options").Items().Select(o => o.Str("label") ?? "").Where(o => o.Length > 0).ToArray(), ct) is not { } said)
                        return new { behavior = "deny", message = "The person chose not to answer. Go on with your best judgment, or say what is left." };
                    answers[text] = said;
                }
            var filled = JsonNode.Parse(input.GetRawText())!.AsObject();
            filled["answers"] = JsonSerializer.SerializeToNode(answers);
            return new { behavior = "allow", updatedInput = filled };
        }
        var ok = tool.StartsWith("mcp__", StringComparison.Ordinal) && tool.Split("__", 3) is [_, var server, var name]
            ? server == DeckTools.Server || await run.ApproveTool(server, name, input, ct) // AgentDeck's own tools ask for themselves
            : ClaudeAsk(tool, input, run.Worktree) is not { } ask || await run.Approve(ask, ct);
        return ok ? new { behavior = "allow", updatedInput = input } : new { behavior = "deny", message = refused };
    }

    /// <summary>What to ask the person about a tool Claude Code itself would not run without a yes. Null: nothing to ask.</summary>
    internal static NativeAsk? ClaudeAsk(string tool, JsonElement input, string worktree)
    {
        string Path() => input.Str("file_path") ?? input.Str("notebook_path") ?? input.Str("path") ?? "";
        return tool switch
        {
            "Bash" or "PowerShell" or "Monitor" => new("Claude Code wants to run a command", input.Str("command") ?? input.GetRawText(),
                Phone: tool != "Monitor" && input.Str("command") is { Length: > 0 } && Only(input, "command", "description", "timeout", "run_in_background")),
            "Skill" or "Task" or "Agent" or "WebSearch" or "WebFetch" => null, // reading the web needs no card anywhere in AgentDeck, and what a skill or sub-agent then does is asked about itself
            "Read" or "Glob" or "Grep" or "LS" => new("Claude Code wants to read outside its copy of the project", Path(), Always: true,
                Phone: tool == "Read" && Path().Length > 0 && Only(input, "file_path", "offset", "limit", "pages")),
            "Edit" or "Write" or "MultiEdit" or "NotebookEdit" => new(Inside(worktree, Path()) ? "Claude Code wants to change a protected file" : "Claude Code wants to change a file outside its copy of the project", Path(), Always: true),
            _ => new($"Claude Code wants to use {tool}", input.GetRawText() is var raw && raw.Length > 2000 ? raw[..2000] + "…" : raw, Always: true),
        };
    }

    // The card shows one part of a request. Any other part could widen the yes without being seen, so unless each one is known to be harmless only this PC may answer.
    private static bool Only(JsonElement request, params string[] known) => request.ValueKind == JsonValueKind.Object && request.EnumerateObject().All(p => p.Value.ValueKind == JsonValueKind.Null || known.Contains(p.Name));

    internal static bool Inside(string folder, string path)
    {
        if (path.Length == 0) return false;
        try
        {
            var relative = System.IO.Path.GetRelativePath(System.IO.Path.GetFullPath(folder), System.IO.Path.GetFullPath(path, System.IO.Path.GetFullPath(folder)));
            return relative != ".." && !relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(relative);
        }
        catch (ArgumentException) { return false; }
    }

    // ---- Codex ----

    // Codex's own screen and browser control would act on this PC without AgentDeck's cards. AgentDeck supplies both itself.
    private static readonly string[] CodexWithout = ["computer_use", "browser_use", "browser_use_external", "browser_use_full_cdp_access"];
    private static readonly string[] CodexServersOff = ["node_repl", "cua_repl"]; // JavaScript outside Codex's sandbox, used by the two above

    internal static string[] CodexArgs(IEnumerable<string> servers, string worktree) => ["app-server", "--listen", "stdio://", .. CodexWithout.SelectMany(f => new[] { "-c", $"features.{f}=false" }),
        "-c", "mcp_servers={ " + DeckTools.CodexServer + string.Concat(servers.Intersect(CodexServersOff).Select(name => $", {name} = {{ enabled = false }}")) + " }",
        "-c", "projects={ " + string.Join(", ", Untrusted(worktree)) + " }", "-c", "model_provider='openai'", "-c", "forced_login_method='chatgpt'"];

    // Codex marks every folder it may write in as trusted, in the person's own config, and then runs what a project's .codex/config.toml says. Nobody has said yes
    // to that. For a Git worktree it looks at the main checkout too.
    private static IEnumerable<string> Untrusted(string worktree)
    {
        var folders = new List<string> { Path.GetFullPath(worktree) };
        if (Path.Combine(worktree, ".git") is var link && File.Exists(link) && File.ReadAllText(link).Trim() is var text && text.StartsWith("gitdir: ", StringComparison.Ordinal))
            folders.Add(Path.GetFullPath(Path.Combine(worktree, text[8..], "..", "..", "..")));
        return folders.SelectMany(p => new[] { p, p.ToLowerInvariant() }).Distinct().Select(p => JsonSerializer.Serialize(p) + " = { trust_level = \"untrusted\" }");
    }

    /// <summary>What to ask the person when Codex wants something its sandbox does not allow.</summary>
    internal static NativeAsk? CodexAsk(string method, JsonElement p, IReadOnlyCollection<string> files, string? worktree = null) => method switch
    {
        "item/commandExecution/requestApproval" => new("Codex wants to run a command outside its sandbox", string.Join("\n\n", new[] { p.Str("command") ?? p.Get("networkApprovalContext").Str("host"), p.Str("reason") }.Where(t => !string.IsNullOrWhiteSpace(t))),
            Phone: p.Str("command") is { Length: > 0 } && worktree is not null && Inside(worktree, p.Str("cwd") ?? "") // the card does not name another folder
                && (p.Str("kind") == "command" || p.Get("kind").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                && Only(p, "threadId", "turnId", "itemId", "approvalId", "startedAtMs", "kind", "command", "commandActions", "cwd", "reason", "proposedExecpolicyAmendment", "proposedNetworkPolicyAmendments")),
        "item/fileChange/requestApproval" => new("Codex wants to change files outside its copy of the project", string.Join("\n", files.Append(p.Str("grantRoot")).Append(p.Str("reason")).Where(t => !string.IsNullOrWhiteSpace(t))), Always: true),
        _ => null,
    };
}
