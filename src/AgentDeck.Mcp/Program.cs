using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;

if (args is ["--browser-proxy", .. var which]) return await BrowserProxy.RunAsync(which);

// AgentDeck MCP server: lets Claude Code and Codex hand simple jobs to a local model.
// Speaks newline-delimited JSON-RPC 2.0 over stdio. Diagnostics go to stderr only.
Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
var stdout = Console.Out;
var versionLabel = Assembly.GetExecutingAssembly()
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
const string Protocol = "2025-06-18";

var tools = new JsonArray
{
    new JsonObject
    {
        ["name"] = "delegate_local",
        ["annotations"] = JsonNode.Parse("""{"readOnlyHint":true,"destructiveHint":false,"openWorldHint":false}"""),
        ["description"] = "Send a bounded, self-contained job (summary, extraction, log triage, boilerplate, small code proposal, short review) " +
            "to a local model instead of spending cloud usage. The model has no tools or history; include everything it needs in task " +
            "or attach text files. Check the result against the source before relying on it.",
        ["inputSchema"] = JsonNode.Parse("""
            {"type":"object","properties":{
              "task":{"type":"string","description":"Complete instructions and expected output format."},
              "project_root":{"type":"string","description":"Absolute project directory. Required when files are given."},
              "files":{"type":"array","items":{"type":"string"},"description":"Absolute paths of text files under project_root (each under 20 KB)."},
              "model":{"type":"string","description":"Optional installed model name from list_local_models. Defaults to qwen3.5:9b when installed, otherwise the first text model on this PC. Cloud models are refused."}},
             "required":["task"]}
            """)
    },
    new JsonObject
    {
        ["name"] = "list_agents",
        ["annotations"] = JsonNode.Parse("""{"readOnlyHint":true,"destructiveHint":false,"openWorldHint":false}"""),
        ["description"] = "List the agents AgentDeck can hand a job to (local models and installed CLI agents such as Codex, Claude Code, " +
            "Gemini CLI, Grok Build), whether each is available right now and why not, and what it can do through delegation.",
        ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{}}""")
    },
    new JsonObject
    {
        ["name"] = "delegate_task",
        ["annotations"] = JsonNode.Parse("""{"readOnlyHint":true,"destructiveHint":false,"openWorldHint":false}"""),
        ["description"] = "Hand a self-contained job to another agent through AgentDeck: a local model, or an installed CLI agent " +
            "(codex, claude, gemini, grok) running read-only with no shell or file writes. Use it for work another agent does better, " +
            "or for an independent review (say \"review\" and give the criteria in task). AgentDeck enforces the user's settings: " +
            "paused providers, local-only chains, a depth limit of 3 and no delegating back to an agent already on the job. " +
            "Results are unverified; check them before relying on them.",
        ["inputSchema"] = JsonNode.Parse("""
            {"type":"object","properties":{
              "task":{"type":"string","description":"Complete instructions, context and expected output. The agent sees nothing else."},
              "target":{"type":"string","description":"local (default), a local model name, codex, claude, gemini or grok."},
              "caller":{"type":"string","description":"Your own agent id (codex, claude, gemini, grok), so the job is never handed back to you."},
              "local_only":{"type":"boolean","description":"Keep this job and anything it delegates on local models."},
              "project_root":{"type":"string","description":"Absolute project directory. Required when files are given; CLI agents read it."},
              "files":{"type":"array","items":{"type":"string"},"description":"Absolute paths of text files under project_root (each under 20 KB)."}},
             "required":["task"]}
            """)
    },
    new JsonObject
    {
        ["name"] = "ask_agent",
        ["annotations"] = JsonNode.Parse("""{"readOnlyHint":true,"destructiveHint":false,"openWorldHint":false}"""),
        ["description"] = "Ask another agent one question through AgentDeck and get its answer, without handing over your task. Same targets and " +
            "limits as delegate_task: paused providers, local-only chains, a depth limit of 3 and never an agent already on the job. " +
            "The agent answers read-only and sees only question and context. The answer is unverified.",
        ["inputSchema"] = JsonNode.Parse("""
            {"type":"object","properties":{
              "agent":{"type":"string","description":"local, a local model name, codex, claude, gemini or grok."},
              "question":{"type":"string","maxLength":4000},
              "context":{"type":"string","maxLength":4000,"description":"Optional, short: the facts the question needs."},
              "caller":{"type":"string","description":"Your own agent id (codex, claude, gemini, grok), so you are never asked yourself."}},
             "required":["agent","question"]}
            """)
    },
    new JsonObject
    {
        ["name"] = "list_local_models",
        ["annotations"] = JsonNode.Parse("""{"readOnlyHint":true,"destructiveHint":false,"openWorldHint":false}"""),
        ["description"] = "List installed GGUF, local-server and Ollama models and their reported capabilities (completion, vision, tools, thinking). Cloud models are never listed.",
        ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{}}""")
    },
    new JsonObject
    {
        ["name"] = "jarvis_api",
        ["annotations"] = JsonNode.Parse("""{"readOnlyHint":false,"destructiveHint":false,"openWorldHint":true}"""),
        ["description"] = "Call the Jarvis V5 assistant's local backend, which AgentDeck runs as a localhost sidecar, to use any of its " +
            "capabilities: web search, weather, geocode, news, stock quotes, memory (remember/recall/forget), system stats, installed apps and " +
            "media control, automations, document ingestion, image generation, presentations, Home Assistant, 3D printers, CNC, CAD, security " +
            "cameras and more. Each is an HTTP route under /api. GET reads; POST acts (some actions control real hardware). Start with GET " +
            "/api/host-check. Needs the Jarvis app installed; set the JARVIS_BUNDLE environment variable if its bundle is not found automatically.",
        ["inputSchema"] = JsonNode.Parse("""
            {"type":"object","properties":{
              "route":{"type":"string","description":"API path, e.g. /api/web-search, /api/memory, /api/system-stats."},
              "method":{"type":"string","description":"HTTP method: GET (default), POST, etc."},
              "body":{"type":["object","string"],"description":"JSON request body for POST/PUT, as an object or a JSON string."}},
             "required":["route"]}
            """)
    }
};

// Tool calls run beside the read loop so notifications/cancelled can reach them. Delegations still take turns: each one
// writes the child's chain into this process's environment, so the chain we were started with is read once, here.
var chain = DelegationChain.Current;
var oneDelegation = new SemaphoreSlim(1, 1);
var running = new ConcurrentDictionary<string, CancellationTokenSource>();
var calls = new List<Task>();
var sending = new object();

while (Console.ReadLine() is string line)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    JsonNode? request;
    try { request = JsonNode.Parse(line); }
    catch (JsonException) { Send(Error(null, -32700, "Parse error")); continue; }
    if (request is not JsonObject envelope || envelope["method"] is not JsonValue methodValue ||
        !methodValue.TryGetValue<string>(out var method) || envelope["jsonrpc"] is not JsonValue version ||
        !version.TryGetValue<string>(out var protocol) || protocol != "2.0")
    {
        Send(Error(null, -32600, "Invalid Request"));
        continue;
    }
    if (!envelope.TryGetPropertyValue("id", out var requestId))
    {
        // Notifications need no reply; a cancellation stops its call and the agent that call started.
        if (method == "notifications/cancelled" && envelope["params"] is JsonObject cancelled && cancelled["requestId"] is { } target &&
            running.TryGetValue(target.ToJsonString(), out var stop)) stop.Cancel();
        continue;
    }
    if (requestId is not JsonValue value ||
        (!value.TryGetValue<string>(out _) && !value.TryGetValue<long>(out _)))
    {
        Send(Error(null, -32600, "Invalid request ID"));
        continue;
    }
    var id = requestId.DeepClone();
    try
    {
        switch (method)
        {
            case "initialize":
                Send(Result(id, new JsonObject
                {
                    ["protocolVersion"] = request?["params"]?["protocolVersion"]?.GetValue<string>() ?? Protocol,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "agentdeck", ["version"] = versionLabel },
                    ["instructions"] = "Use delegate_local for routine work a small local model can do, then check its output."
                }));
                break;
            case "ping":
                Send(Result(id, new JsonObject()));
                break;
            case "tools/list":
                Send(Result(id, new JsonObject { ["tools"] = tools.DeepClone() }));
                break;
            case "tools/call":
                var call = envelope["params"];
                var cancel = running[id.ToJsonString()] = new CancellationTokenSource();
                calls.Add(Task.Run(() => RespondAsync(id, call, cancel.Token)));
                break;
            default:
                Send(Error(id, -32601, $"Method not found: {method}"));
                break;
        }
    }
    catch (Exception ex)
    {
        Send(Error(id, -32603, TextSafety.Clean(ex.Message)));
    }
}
await Task.WhenAll(calls);
LocalInference.Shutdown(force: true); // the warm llama-server is not tied to this process, so stop it when the client disconnects
return 0;

// A cancelled request gets no reply.
async Task RespondAsync(JsonNode id, JsonNode? call, CancellationToken client)
{
    try
    {
        var result = await CallAsync(call, client);
        if (!client.IsCancellationRequested) Send(Result(id, result));
    }
    catch (Exception ex)
    {
        if (!client.IsCancellationRequested) Send(Error(id, -32603, TextSafety.Clean(ex.Message)));
    }
    finally { running.TryRemove(id.ToJsonString(), out _); }
}

async Task<JsonObject> CallAsync(JsonNode? call, CancellationToken client)
{
    var name = call?["name"]?.GetValue<string>();
    var args = call?["arguments"] as JsonObject ?? new JsonObject();
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(client);
    timeout.CancelAfter(TimeSpan.FromMinutes(6));
    var turn = false;
    string? worker = null;
    try
    {
        if (name == "list_local_models")
        {
            var installed = (await LocalInference.DiscoverAsync(timeout.Token)).Where(McpAgents.OnUserHardware).ToArray();
            return Text(installed.Length == 0 ? "No local models are available. Add a GGUF model or start Ollama." : string.Join("\n", installed.Select(m => m.ToString())));
        }
        if (name == "list_agents")
        {
            LocalModel[] local;
            try { local = await LocalInference.DiscoverAsync(timeout.Token); } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { local = []; }
            var settings = Settings();
            var lines = McpAgents.Describe(settings, local, chain);
            return Text(string.Join("\n", lines) + $"\n\nDelegation depth {chain.Depth} of {DelegationChain.MaxDepth}" +
                (chain.Visited.Length > 0 ? $"; already on this job: {string.Join(" > ", chain.Visited)}" : "") + (chain.LocalOnly ? "; local models only" : "") + ".");
        }
        if (name == "jarvis_api")
        {
            var route = args["route"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(route)) return Text("route is required, e.g. /api/web-search.", true);
            var httpMethod = args["method"]?.GetValue<string>() ?? "GET";
            var body = args["body"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonNode n => n.ToJsonString(),
                _ => null
            };
            var (status, text) = await JarvisBridge.CallAsync(route!, httpMethod, body, timeout.Token);
            var trimmed = text.Length > 60000 ? text[..60000] + "\n…(truncated)" : text;
            return Text($"HTTP {status}\n{trimmed}", status >= 400);
        }
        if (name is not ("delegate_local" or "delegate_task" or "ask_agent"))
            return Text($"Unknown tool '{name}'.", true);

        // A consult takes the delegation path below, so every limit on delegate_task holds for it unchanged.
        var consult = name == "ask_agent";
        var task = args["task"]?.GetValue<string>() ?? "";
        var target = (args[name == "delegate_local" ? "model" : consult ? "agent" : "target"]?.GetValue<string>() ?? (consult ? "" : "local")).Trim();
        if (consult)
        {
            var question = (args["question"]?.GetValue<string>() ?? "").Trim();
            var context = (args["context"]?.GetValue<string>() ?? "").Trim();
            if (Consult.Refusal(target, question, context) is { } bad) return Text(bad, true);
            var asker = args["caller"]?.GetValue<string>()?.Trim().ToLowerInvariant() is { } named && DelegationChain.CliAgents.Contains(named)
                ? named : chain.Visited.LastOrDefault() ?? "another agent";
            task = Consult.Prompt(asker, question, context);
        }
        else if (string.IsNullOrWhiteSpace(task) || task.Length > 12000)
            return Text("task is required and must be under 12,000 characters.", true);
        var prompt = new StringBuilder(task);
        var files = consult ? new JsonArray() : args["files"] as JsonArray ?? [];
        if (files.Count > 0)
        {
            var root = args["project_root"]?.GetValue<string>() ?? throw new InvalidOperationException("project_root is required with files.");
            if (files.Count > 6) throw new InvalidOperationException("Attach at most six files.");
            foreach (var file in files)
            {
                // Same screening as the desktop app: inside the project, no hidden or credential files, text under 20 KB.
                var full = ProjectFiles.VerifyTextFile(root, file?.GetValue<string>() ?? "");
                prompt.Append($"\n\nFile {Path.GetRelativePath(root, full)}:\n{await File.ReadAllTextAsync(full, timeout.Token)}");
            }
        }
        if (prompt.Length > 40000) throw new InvalidOperationException("Task plus files exceed 40,000 characters. Split the job.");

        // Both tools resolve under the user's settings: paused, switched-off and default local models, and chain limits.
        timeout.CancelAfter(Timeout.InfiniteTimeSpan); // the clock is off while this job waits its turn, or it would start already timed out
        await oneDelegation.WaitAsync(client);
        turn = true;
        timeout.CancelAfter(TimeSpan.FromMinutes(6)); // the wait for a turn does not count against this job
        var delegation = name == "delegate_local" ? chain : Consult.WithCaller(chain, args["caller"]?.GetValue<string>());
        // local_only covers this job too, not only what it delegates: a cloud agent named with it is refused.
        if (args["local_only"]?.GetValue<bool>() == true) delegation = delegation with { LocalOnly = true };
        LocalModel[] found;
        try { found = await LocalInference.DiscoverAsync(timeout.Token); } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { found = []; }
        var pick = McpAgents.Resolve(target, Settings(), found, delegation, ToolPath.Find);
        if (name == "delegate_local" && pick.Id != "local") return Text("delegate_local only runs local models. Use delegate_task for other agents.", true);
        if (pick.Refusal is { } refusal) return Text(refusal, true);
        worker = pick.Model is null ? pick.Label : "The local model";
        if (pick.Model is not { } model)
        {
            var root = consult ? null : args["project_root"]?.GetValue<string>();
            var workspace = root is not null && Directory.Exists(root) ? Path.GetFullPath(root) : Path.GetTempPath();
            // The child sees a deeper chain: its own delegate_task calls are checked against it, and it cannot undo local-only.
            using (delegation.Child(pick.Id, args["local_only"]?.GetValue<bool>() == true).Apply())
            {
                var delegated = await Coordinator.ExecuteAsync(pick.Agent, null, "MCP delegation", TextSafety.Clean(prompt.ToString()), [], null, workspace,
                    _ => { }, Journal, timeout.Token);
                var answer = consult ? Consult.Answer(pick.Label, delegated.Text) : delegated.Text;
                return Text($"{answer}\n\n[{pick.Label} via AgentDeck, read-only · {delegated.InputTokens}/{delegated.OutputTokens} tokens · depth {delegation.Depth + 1} of {DelegationChain.MaxDepth} · unverified, review before use]");
            }
        }

        // A local-only chain also checks where the request would actually go, as the desktop does at dispatch.
        if (delegation.LocalOnly && await RuntimeAttestation.LocalDispatchBlockerAsync(model, OllamaClient.Address, timeout.Token) is { } leaves) return Text(leaves, true);

        // Local models are text only: no tools.
        var result = await LocalInference.RunAsync(model, TextSafety.Clean(prompt.ToString()), [], _ => { }, timeout.Token);
        Journal(new Assignment(DateTimeOffset.Now, Agent.Ollama, 1, true, result.InputTokens, result.OutputTokens));
        var skillNames = prompt.Length <= 20000 ? string.Join(", ", LocalSkills.Select(task).Select(x => x.Name)) : "";
        var reply = consult ? Consult.Answer(model.Name, result.Text) : result.Text;
        return Text($"{reply}\n\n[local model {model.Name} · {result.InputTokens}/{result.OutputTokens} tokens · skills: {(skillNames.Length == 0 ? "none" : skillNames)} · unverified, review before use]");
    }
    catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or HttpRequestException or OperationCanceledException)
    {
        return Text(TextSafety.Clean(ex is OperationCanceledException ? $"{worker ?? "The call"} timed out." : ex.Message), true);
    }
    finally { if (turn) oneDelegation.Release(); }
}

// The user's saved settings, read-only: delegation obeys paused providers and the Claude credits gate exactly as the desktop does.
static Settings Settings()
{
    try
    {
        var db = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck", "agentdeck.db");
        if (!File.Exists(db)) return new Settings();
        using var store = new DeckStore(db);
        return store.Load("settings", new Settings());
    }
    catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException)
    {
        Console.Error.WriteLine($"settings unreadable, using defaults: {TextSafety.Clean(ex.Message)}");
        return new Settings();
    }
}

// Report-back: the desktop app's monitor reads these rows. Failure to record never fails the delegation.
static void Journal(Assignment item)
{
    try
    {
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDeck");
        Directory.CreateDirectory(data);
        using var store = new DeckStore(Path.Combine(data, "agentdeck.db"));
        store.Append("mcp-delegation", item);
    }
    catch (Exception ex) { Console.Error.WriteLine($"usage record skipped: {TextSafety.Clean(ex.Message)}"); }
}

static JsonObject Text(string text, bool error = false) => new()
{
    ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
    ["isError"] = error
};

static JsonObject Result(JsonNode id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

static JsonObject Error(JsonNode? id, int code, string message) =>
    new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

void Send(JsonObject message)
{
    lock (sending)
    {
        stdout.WriteLine(message.ToJsonString());
        stdout.Flush();
    }
}
