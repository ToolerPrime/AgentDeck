using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;

// What each model really gets and what its calls really do. The model itself is replaced at the last point before it would run: a stand-in HTTP server for
// local models, a stand-in process for Hermes and Ultron, and for Codex and Claude the exact tool server from the configuration AgentDeck hands their CLI.
// Everything behind that point is real: tool filtering, the pipe, the permission check, the browser, the download and its verification.
internal static class ProviderChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }

    private sealed record Step(string Operation, string Tool, JsonObject Args);
    private sealed record Seen(string[] Offered, string[] Replies);
    private const string Denied = "routine_create"; // never part of a download task
    private const string Ask = "Download the file from the page in the browser, and the mod from Nexus";

    private static Step[] Script(string site) =>
    [
        new("browser", "browser_open", new() { ["url"] = site + "/one" }),
        new("browser", "browser_elements", []),
        new("browser download", "browser_download", new() { ["click"] = "Save it" }),
        new("direct download", "download_file", new() { ["url"] = site + "/blob/arm" }),
        new("Nexus", "nexus_download", new() { ["mod"] = "https://www.nexusmods.com/testgame/mods/1", ["file"] = "11" }),
        new("not allowed", Denied, new() { ["title"] = "x", ["prompt"] = "x", ["interval_minutes"] = 60, ["agent"] = "smart" }),
    ];

    private sealed class FakeNexus(string cdn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri!.AbsolutePath.EndsWith("download_link.json") ? $"[{{\"URI\":\"{cdn}/blob/two?key=private-token\"}}]"
                : $$"""{"files":[{"file_id":11,"name":"Mod","file_name":"Mod-1.0.zip","version":"1.0","category_name":"MAIN","is_primary":true,"uploaded_timestamp":1,"size_in_bytes":{{ReleaseFixture.Arm.Length}}}]}""", Encoding.UTF8, "application/json"),
        });
    }

    /// <summary>Answers as Ollama (/api/chat) and as an OpenAI-compatible server (/v1/chat/completions): one scripted call per turn, then an answer.</summary>
    private sealed class FakeModels : IDisposable
    {
        private readonly HttpListener server = new();
        public string Url { get; }
        public Step[] Steps = [];
        public string[] Offered = [];
        public List<string> Replies = [];
        public FakeModels(int port)
        {
            Url = $"http://127.0.0.1:{port}";
            server.Prefixes.Add(Url + "/"); server.Start();
            _ = Task.Run(async () => { while (server.IsListening) { HttpListenerContext c; try { c = await server.GetContextAsync(); } catch { return; } await AnswerAsync(c); } });
        }
        private async Task AnswerAsync(HttpListenerContext context)
        {
            var path = context.Request.Url!.AbsolutePath;
            JsonNode reply = new JsonObject { ["models"] = new JsonArray(), ["data"] = new JsonArray() };
            if (path is "/api/chat" or "/v1/chat/completions")
            {
                var body = JsonNode.Parse(await new StreamReader(context.Request.InputStream, Encoding.UTF8).ReadToEndAsync())!;
                Offered = body["tools"]!.AsArray().Select(t => t!["function"]!["name"]!.GetValue<string>()).ToArray();
                Replies = body["messages"]!.AsArray().Where(m => m!["role"]!.GetValue<string>() == "tool").Select(m => m!["content"]!.GetValue<string>()).ToList();
                var at = Replies.Count;
                var open = path.StartsWith("/v1");
                var message = new JsonObject { ["role"] = "assistant", ["content"] = at < Steps.Length ? "" : "Done." };
                if (at < Steps.Length)
                    message["tool_calls"] = new JsonArray(new JsonObject { ["id"] = "c" + at, ["type"] = "function", ["function"] = new JsonObject { ["name"] = Steps[at].Tool, ["arguments"] = open ? JsonValue.Create(Steps[at].Args.ToJsonString()) : Steps[at].Args.DeepClone() } });
                reply = open ? new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = message }), ["usage"] = new JsonObject() } : new JsonObject { ["message"] = message, ["done"] = true, ["done_reason"] = "stop" };
            }
            context.Response.ContentType = "application/json";
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(reply.ToJsonString()));
            context.Response.Close();
        }
        public void Dispose() => server.Close();
    }

    public static void Run()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        Environment.SetEnvironmentVariable("OLLAMA_HOST", $"http://127.0.0.1:{port}"); // before anything touches OllamaClient
        TestWindow.IdlePc(); // the stand-in model needs no memory; a busy test PC must not make each turn wait out the governor's admission
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-providers", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using var site = new ReleaseFixture();
        using var models = new FakeModels(port);
        using var nexus = NexusApi.UseForTests(new FakeNexus(site.Site));
        var rows = new List<string>();
        MainWindow.TestDownloads = Path.Combine(folder, "downloads");
        NativeTools.AllowPrivateHosts = true;
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                Vault.SaveKey(store, "NEXUS_API_KEY", "test-key-not-real");
                window.SetProjectsForTests(new Project("p", "P", folder, ""));
                var steps = Script(site.Site);
                models.Steps = steps;
                foreach (var (name, how, run) in Paths(window, folder, models, steps))
                {
                    var needs = TaskNeeds.Analyze(Ask, null, false);
                    WorkspaceSession session = null!;
                    session = new() { ToolPipe = window.Field<string>("taskToolPipe"), Root = folder, ProjectId = "p", Goal = Ask, Permission = "Full", Needs = needs, ToolNeeds = name == "Ultron" ? UltronClient.Kit(needs) : null,
                        Invoke = (tool, args, ct) => window.Dispatcher.InvokeAsync(() => window.ToolForTests(tool, args, session, ct)).Task.Unwrap(),
                        Hermes = Hermes(folder), HermesHome = Path.Combine(folder, "hermes-home"), Ultron = Ultron(folder), UltronHome = Path.Combine(folder, "ultron-home") };
                    window.Field("workspaceSession", session); // what SessionTool looks a pipe call up by
                    Seen seen;
                    var denied = ToolAudit.Denied;
                    try { seen = await Task.Run(async () => { WorkspaceSession.Current.Value = session; return await run(); }).WaitAsync(TimeSpan.FromSeconds(90)); }
                    finally { window.Field("workspaceSession", null); }
                    var files = session.Downloads;
                    for (var i = 0; i < steps.Length; i++)
                    {
                        var (step, reply) = (steps[i], seen.Replies.ElementAtOrDefault(i) ?? "(no reply)");
                        if (step.Tool == "browser_open") continue;
                        var effect = step.Operation switch { "browser" => reply.Contains("\"Save it\"") ? "page opened and its button listed" : null, "browser download" => Proof(files, ReleaseFixture.Zip, "asset"), "direct download" => Proof(files, ReleaseFixture.Arm, "toolkit"), "Nexus" => Proof(files, ReleaseFixture.Arm, "Mod-1.0"), _ => window.routines.Count == 0 ? "nothing created" : null };
                        var refused = reply.Contains("outside this task's allowed capabilities");
                        rows.Add($"| {name} | {step.Operation} ({step.Tool}) | {(seen.Offered.Contains(step.Tool) ? "yes" : "no")} | {(refused ? "no" : reply.StartsWith("Error") ? "failed" : "yes")} | {(refused ? "refused: not part of this task" : "allowed (Full)")} | {effect ?? "NONE"} | {how} |");
                        if (effect is null || refused != (step.Tool == Denied) || seen.Offered.Contains(step.Tool) == (step.Tool == Denied)) throw new InvalidOperationException($"{name}: {step.Tool} offered={seen.Offered.Contains(step.Tool)} reply={reply}");
                    }
                    Check(files.Length == 3 && seen.Offered.Order().SequenceEqual((name == "Ultron" ? UltronClient.DeckNames(session) : session.Allowed).Order()), $"{name}: the model is offered exactly this task's {seen.Offered.Length} tools, three kinds of download are verified on disk, and a tool outside the task is refused");
                    session.Dispose();
                    window.Invoke("CloseBrowserTab", 0);
                }
                UltronClient.Stop();
                OneShots(rows);
            }, new Settings(CodexPaused: true, LocalPaused: true, SetupComplete: true, UpdateNotify: false, VerifyToolCalls: false), show: true); // the stub cannot answer the first-use tool probe; ProbeChecks covers that
        }
        finally { MainWindow.TestDownloads = null; NativeTools.AllowPrivateHosts = false; UltronClient.Stop(); }
        Console.WriteLine("\n| Provider/path | Operation | Exposed | Callable | Permission decision | Verified effect | Evidence |\n|---|---|---|---|---|---|---|");
        foreach (var row in rows) Console.WriteLine(row);
    }

    private static string? Proof(VerifiedDownload[] files, byte[] bytes, string name) => files.FirstOrDefault(f => Path.GetFileName(f.Path).StartsWith(name, StringComparison.OrdinalIgnoreCase)) is { } file
        && File.ReadAllBytes(file.Path).SequenceEqual(bytes) && file.Sha256 == ReleaseFixture.Hash(bytes) ? $"file on disk, {bytes.Length} bytes, SHA-256 matches" : null;

    // Gemini CLI, Grok Build and Factory droid take one prompt and give one answer. They get none of AgentDeck's tools, so work that needs tools must never reach them.
    private static void OneShots(List<string> rows)
    {
        var step = new ObjectiveStep(new WorkTask("a", "Get it", "Download the installer from the page", "Saved", []), ObjectiveRole.Routine);
        foreach (var (agent, name, args) in new[] { (Agent.Gemini, "Gemini CLI", CliAgent.Gemini.Args), (Agent.Grok, "Grok Build", CliAgent.Grok.Args), (Agent.Droid, "Factory droid", []) })
        {
            var why = MainWindow.CannotDo(false, new ObjectiveProvider(agent, name), step);
            Check(why is not null && !args.Any(a => a.Contains("mcp", StringComparison.OrdinalIgnoreCase)), $"{name}: gets no AgentDeck tools, and a download task is not given to it: {why}");
            rows.Add($"| {name} | browser, downloads, Nexus | no | no | not routed here: {why} | none, by design | command line has no tool server; CLI not started |");
        }
    }

    private static HermesOptions Hermes(string folder)
    {
        var source = Path.Combine(folder, "hermes-stub");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "run_agent.py"), "");
        return new(true, source, Environment.ProcessPath!, "stub", "http://127.0.0.1:9/v1");
    }
    internal static UltronOptions Ultron(string folder)
    {
        var source = Path.Combine(folder, "ultron-stub");
        Directory.CreateDirectory(Path.Combine(source, "src", "ultron", "server"));
        File.WriteAllText(Path.Combine(source, "src", "ultron", "server", "ultron_brain.py"), "");
        return new(true, source, Environment.ProcessPath!, "stub", "http://127.0.0.1:9/v1");
    }

    private static IEnumerable<(string Name, string How, Func<Task<Seen>> Run)> Paths(MainWindow window, string folder, FakeModels models, Step[] steps)
    {
        void Save(string where) => File.WriteAllText(Path.Combine(folder, where, "script.json"), JsonSerializer.Serialize(steps.Select(s => new { s.Tool, s.Args })));
        async Task<Seen> Local(LocalModel model)
        {
            await Coordinator.ExecuteAsync(Agent.Ollama, model, "Answer", Ask, [], null, folder, _ => { }, _ => { }, CancellationToken.None);
            return new(models.Offered, models.Replies.ToArray());
        }
        yield return ("Ollama model", "request body at a stand-in Ollama", () => Local(new("stub", ["completion", "tools"])));
        yield return ("Local server (GGUF via LM Studio, llama.cpp)", "request body at a stand-in OpenAI server", () => Local(new("stub", ["completion", "tools"]) { Server = new OpenAiServer("llama.cpp", new Uri(models.Url + "/v1/"), "stub") }));
        yield return ("Hermes", "real HermesClient and tool server; stand-in runtime process", async () =>
        {
            Directory.CreateDirectory(Path.Combine(folder, "hermes-stub")); Save("hermes-stub");
            await Coordinator.ExecuteAsync(Agent.Hermes, null, "Answer", Ask, [], null, folder, _ => { }, _ => { }, CancellationToken.None);
            return JsonSerializer.Deserialize<Seen>(File.ReadAllText(Path.Combine(folder, "hermes-stub", "seen.json")))!;
        });
        yield return ("Ultron", "real UltronClient; stand-in worker process", async () =>
        {
            Directory.CreateDirectory(Path.Combine(folder, "ultron-stub")); Save("ultron-stub");
            await Coordinator.ExecuteAsync(Agent.Ultron, null, "Answer", Ask, [], null, folder, _ => { }, _ => { }, CancellationToken.None);
            return JsonSerializer.Deserialize<Seen>(File.ReadAllText(Path.Combine(folder, "ultron-stub", "seen.json")))!;
        });
        yield return ("Codex", "real tool server from Codex's own configuration; CLI not started", () => TalkAsync(CodexServer(BrowserTool.CodexConfig), steps));
        yield return ("Claude Code", "real tool server from Claude's own configuration; CLI not started", () => TalkAsync(JsonNode.Parse(BrowserTool.ClaudeConfig)!["mcpServers"]!["agentdeck"]!, steps));
    }

    // Codex's configuration is TOML; the agentdeck entry is one inline table, which differs from JSON only in "=" and bare keys.
    private static JsonNode CodexServer(string toml)
    {
        var at = toml.IndexOf("agentdeck = { command", StringComparison.Ordinal);
        var entry = toml[(at + "agentdeck = ".Length)..];
        var depth = 0; var quoted = false; var end = 0;
        for (; end < entry.Length; end++)
        {
            if (entry[end] == '\\') { end++; continue; }
            if (entry[end] == '"') quoted = !quoted;
            if (quoted) continue;
            if (entry[end] == '{') depth++;
            if (entry[end] == '}' && --depth == 0) break;
        }
        return JsonNode.Parse(System.Text.RegularExpressions.Regex.Replace(entry[..(end + 1)], @"(?<=[{,]\s*)(\w+) = ", "\"$1\": "))!;
    }

    /// <summary>Starts a tool server exactly as configured, lists its tools, and makes the scripted calls.</summary>
    private static async Task<Seen> TalkAsync(JsonNode server, Step[] steps)
    {
        var start = new ProcessStartInfo(server["command"]!.GetValue<string>()) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
        foreach (var arg in server["args"]!.AsArray()) start.ArgumentList.Add(arg!.GetValue<string>());
        foreach (var (key, value) in server["env"]!.AsObject()) start.Environment[key] = value!.GetValue<string>();
        using var process = Process.Start(start)!;
        _ = process.StandardError.ReadToEndAsync();
        async Task<JsonNode> Say(JsonObject request) { await process.StandardInput.WriteLineAsync(request.ToJsonString()); await process.StandardInput.FlushAsync(); return JsonNode.Parse(await process.StandardOutput.ReadLineAsync() ?? throw new IOException("The tool server closed."))!; }
        try
        {
            var list = await Say(new() { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" });
            var replies = new List<string>();
            foreach (var step in steps)
            {
                var reply = await Say(new() { ["jsonrpc"] = "2.0", ["id"] = 2 + replies.Count, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = step.Tool, ["arguments"] = step.Args.DeepClone() } });
                replies.Add(reply["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? "Error: " + reply.ToJsonString());
            }
            return new(list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToArray(), [.. replies]);
        }
        finally { process.StandardInput.Close(); if (!process.WaitForExit(3000)) process.Kill(entireProcessTree: true); }
    }

    /// <summary>This test program standing in for the Python that runs Hermes (bridge.py) or Ultron (host.py). Returns null when started as anything else.</summary>
    public static async Task<int?> StandInAsync(string[] args)
    {
        if (args.FirstOrDefault(a => a.EndsWith("bridge.py", StringComparison.Ordinal)) is not null)
        {
            var source = args[1];
            await Console.In.ReadToEndAsync();
            var config = JsonNode.Parse(File.ReadAllText(Path.Combine(Environment.GetEnvironmentVariable("HERMES_HOME")!, "config.yaml")))!;
            File.WriteAllText(Path.Combine(source, "seen.json"), JsonSerializer.Serialize(await TalkAsync(config["mcp_servers"]!["agentdeck"]!, Load(source))));
            Console.WriteLine("""{"type":"result","text":"Done.","exit_code":0,"input":1,"output":1}""");
            return 0;
        }
        if (args.FirstOrDefault(a => a.EndsWith("host.py", StringComparison.Ordinal)) is null) return null;
        async Task<JsonNode?> Read() => await Console.In.ReadLineAsync() is { } line ? JsonNode.Parse(line) : null;
        var home = "";
        while (await Read() is { } message)
        {
            if (message["type"]!.GetValue<string>() == "init") { home = message["source"]!.GetValue<string>(); Console.WriteLine("""{"type":"ready"}"""); continue; }
            var offered = message["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToArray();
            File.WriteAllText(Path.Combine(home, "run.json"), message.ToJsonString()); // what the worker was sent, for VoicesChecks
            var replies = new List<string>();
            foreach (var step in Load(home))
            {
                Console.WriteLine(new JsonObject { ["type"] = "call", ["name"] = step.Tool, ["args"] = step.Args }.ToJsonString());
                replies.Add((await Read())!["text"]!.GetValue<string>());
            }
            File.WriteAllText(Path.Combine(home, "seen.json"), JsonSerializer.Serialize(new Seen(offered, [.. replies])));
            Console.WriteLine("""{"type":"done","text":"Done."}""");
        }
        return 0;
    }
    private static Step[] Load(string source) => JsonNode.Parse(File.ReadAllText(Path.Combine(source, "script.json")))!.AsArray().Select(s => new Step("", s!["Tool"]!.GetValue<string>(), (JsonObject)s["Args"]!.DeepClone())).ToArray();
}
