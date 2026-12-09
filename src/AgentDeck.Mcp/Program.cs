using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;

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
              "model":{"type":"string","description":"Optional installed model name from list_local_models."}},
             "required":["task"]}
            """)
    },
    new JsonObject
    {
        ["name"] = "list_local_models",
        ["annotations"] = JsonNode.Parse("""{"readOnlyHint":true,"destructiveHint":false,"openWorldHint":false}"""),
        ["description"] = "List installed GGUF and Ollama models and their reported capabilities (completion, vision, tools, thinking).",
        ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{}}""")
    }
};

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
        continue; // Notifications such as notifications/initialized need no reply.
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
                Send(Result(id, await CallAsync(request?["params"])));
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
return 0;

async Task<JsonObject> CallAsync(JsonNode? call)
{
    var name = call?["name"]?.GetValue<string>();
    var args = call?["arguments"] as JsonObject ?? new JsonObject();
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
    try
    {
        if (name == "list_local_models")
        {
            var installed = await LocalInference.DiscoverAsync(timeout.Token);
            return Text(installed.Length == 0 ? "No local models are available. Add a GGUF model or start Ollama." : string.Join("\n", installed.Select(m => m.ToString())));
        }
        if (name != "delegate_local")
            return Text($"Unknown tool '{name}'.", true);

        var task = args["task"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(task) || task.Length > 12000)
            return Text("task is required and must be under 12,000 characters.", true);
        var wanted = args["model"]?.GetValue<string>();
        var prompt = new StringBuilder(task);
        var files = args["files"] as JsonArray ?? [];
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

        var models = await LocalInference.DiscoverAsync(timeout.Token);
        var model = (wanted is null
            ? models.FirstOrDefault(m => m.Name == "qwen3.5:9b" && m.Completion) ?? models.FirstOrDefault(m => m.Completion)
            : models.FirstOrDefault(m => m.Name == wanted && m.Completion))
            ?? throw new InvalidOperationException($"Local model '{wanted ?? "Automatic"}' is unavailable. Call list_local_models.");
        var result = await LocalInference.RunAsync(model, TextSafety.Clean(prompt.ToString()), [], _ => { }, timeout.Token);
        Journal(new Assignment(DateTimeOffset.Now, Agent.Ollama, 1, true, result.InputTokens, result.OutputTokens));
        var skillNames = prompt.Length <= 20000 ? string.Join(", ", LocalSkills.Select(task).Select(x => x.Name)) : "";
        return Text($"{result.Text}\n\n[local model {model.Name} · {result.InputTokens}/{result.OutputTokens} tokens · skills: {(skillNames.Length == 0 ? "none" : skillNames)} · unverified, review before use]");
    }
    catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or HttpRequestException or OperationCanceledException)
    {
        return Text(TextSafety.Clean(ex is OperationCanceledException ? "The local model timed out." : ex.Message), true);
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
    stdout.WriteLine(message.ToJsonString());
    stdout.Flush();
}
