using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDeck;

/// <summary>Jev decisions and code mode. No network: Jev answers are canned, tools are fakes.</summary>
internal static class JevChecks
{
    public static async Task RunAsync()
    {
        static JsonElement Answers(string json) => JsonDocument.Parse("{\"answers\":" + json + "}").RootElement;
        var root = Answers("{\"safe\":{\"type\":\"noul\",\"noul\":0.93},\"difficulty\":{\"type\":\"score\",\"score\":1.4,\"confidence\":0.5}}");
        Require(Jev.Noul(root, "safe") == 0.93 && Jev.Noul(root, "missing") is null && Jev.Noul(null, "safe") is null, "Jev boolean answers read, missing ones are null");
        Require(Jev.Score(root, "difficulty") == (1.4, 0.5), "Jev score answers read with confidence");
        Require(Jev.ApprovalVerdict(0.95).Allow && !Jev.ApprovalVerdict(0.89).Allow && !Jev.ApprovalVerdict(null).Allow, "Jev review allows only at 0.9 or above, and never when Jev is silent");
        Require(Jev.Flag("page text", 0.8).StartsWith(Jev.InjectionWarning) && Jev.Flag("page text", 0.5) == "page text" && Jev.Flag("page text", null) == "page text", "Injection screen warns at 0.7 and leaves text alone otherwise");
        Require(await Jev.InjectionAsync("browser_open", "opened https://example.com", default) is null && await Jev.InjectionAsync("terminal_read", "PS> dir", default) is null, "Only pages, files and messages are screened; terminal output never leaves");
        Require(Jev.ScreenedTools.Order().SequenceEqual(new[] { "browser_elements", "browser_read", "browser_run_js", "communications", "file_read" }), "Pages, page scripts, files and messages are all screened");
        var reshaped = JsonDocument.Parse("{\"answers\":{\"safe\":0.9,\"injection\":[1]}}").RootElement;
        Require(Jev.Noul(reshaped, "safe") is null && Jev.Score(reshaped, "injection") is null && Jev.Noul(JsonDocument.Parse("[]").RootElement, "safe") is null, "A reshaped Jev reply reads as no answer instead of throwing");

        // Code mode: tools are fakes that echo, count, or fail.
        var calls = new List<string>();
        Task<string> Fake(string tool, JsonObject args, CancellationToken ct)
        {
            calls.Add(tool + args.ToJsonString());
            return Task.FromResult(tool switch
            {
                "file_read" => JsonSerializer.Serialize(new { path = args["path"]?.ToString(), lines = 3 }),
                "files_list" => "a.txt\nb.txt",
                _ => "Error: not allowed",
            });
        }
        string[] tools = ["files_list", "file_read"];
        var batch = await CodeRunner.RunAsync("""
            const names = tools.files_list({}).split('\n');
            const read = names.map(n => tools.file_read({ path: n }));
            console.log('read', read.length);
            read.reduce((sum, r) => sum + r.lines, 0)
            """, tools, Fake, default);
        Require(batch.Contains("Tool calls: 3") && batch.EndsWith("Result:\n6") && batch.Contains("read 2") && calls.Count == 3, "run_code chains tools, parses JSON results and returns the last expression");
        Require(calls[1] == "file_read{\"path\":\"a.txt\"}", "run_code passes arguments through as JSON");

        calls.Clear();
        var loop = await CodeRunner.RunAsync("let n = 0; while (true) { tools.files_list({}); n++ }", tools, Fake, default);
        Require(loop.Contains($"allows {CodeRunner.MaxCalls} tool calls") && calls.Count == CodeRunner.MaxCalls, "run_code stops at its tool-call budget");
        Require((await CodeRunner.RunAsync("while (true) {}", tools, Fake, default)).Contains("Error: the script stopped"), "An endless loop is stopped");
        Require((await CodeRunner.RunAsync("let x = ;", tools, Fake, default)).Contains("Result:\nError: Unexpected token"), "A syntax error comes back as text");
        Require((await CodeRunner.RunAsync("typeof System + typeof importNamespace + typeof require + typeof fetch", tools, Fake, default)).EndsWith("undefinedundefinedundefinedundefined"), "Scripts get no .NET, module or network access");
        Require((await CodeRunner.RunAsync("typeof tools.run_code + typeof tools.terminal_run", ["files_list", CodeRunner.Tool], Fake, default)).EndsWith("undefinedundefined"), "Scripts see only the task's tools and never run_code itself");
        Require((await CodeRunner.RunAsync("tools.terminal_run", tools, Fake, default)).EndsWith("(no result)") , "A tool outside the task is simply absent");
        var chatty = await CodeRunner.RunAsync("for (let i = 0; i < 100000; i++) console.log('x'.repeat(100)); 'done'", tools, Fake, default);
        Require(chatty.Contains("[log truncated]") && chatty.Length <= CodeRunner.MaxOutput + 20, "console.log is capped while the script runs");
        Task<string> Hang(string tool, JsonObject args, CancellationToken ct) => new TaskCompletionSource<string>().Task; // a tool that ignores its token
        using (var soon = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var hung = "";
            try { hung = await CodeRunner.RunAsync("tools.files_list({})", tools, Hang, soon.Token); } catch (OperationCanceledException) { hung = "cancelled"; }
            Require(watch.Elapsed < TimeSpan.FromSeconds(5) && (hung == "cancelled" || hung.Contains("stopped")), "Stopping the task ends a script stuck in a tool that ignores cancellation");
        }
        using var stopped = new CancellationTokenSource(); stopped.Cancel();
        var cancelled = "";
        try { cancelled = await CodeRunner.RunAsync("1", tools, Fake, stopped.Token); } catch (OperationCanceledException) { cancelled = "cancelled"; }
        Require(cancelled == "cancelled", "A stopped task does not start a script");

#if !JEV_CORE // the Linux harness compiles Jev.cs and CodeRunner.cs alone; these need the whole app
        static TaskNeeds FilesOnly() => new(false, false, true, false, false, false, false, Tier.Light, ToolTarget.Embedded);
        var plain = new WorkspaceSession { Needs = FilesOnly(), Root = System.IO.Path.GetTempPath(), Invoke = (_, _, _) => Task.FromResult("") };
        var compact = await CompactGmail.ProjectAsync("""{"results":[{"data":{"messages":[{"messageId":"123","threadId":"789","messageText":"price: 140000 https://example.org/1.jpg","payload":"secret"}],"nextPageToken":"page2"}}]}""", default);
        Require(compact.Contains("140000") && compact.Contains("1.jpg") && !compact.Contains("secret") && compact.Contains("page2"), "Cloudflare Code Mode projects only Gmail evidence in Jint: " + compact[..Math.Min(compact.Length,160)]);
        Require(CompactGmail.Request(new JsonObject { ["query"] = "from:x", ["action"] = "send" }) is null &&
            CompactGmail.Request(new JsonObject { ["query"] = "from:x" })?["tool_slug"]?.ToString() == "GMAIL_FETCH_EMAILS", "Compact connector only constructs read operations");
        var coded = new WorkspaceSession { Needs = FilesOnly(), Root = System.IO.Path.GetTempPath(), CodeMode = true, Invoke = (n, a, c) => Fake(n, a, c) };
        Require(!plain.Allowed.Contains(CodeRunner.Tool) && coded.Allowed.Contains(CodeRunner.Tool), "run_code is offered only when code mode is on");
        var shots = new WorkspaceSession { Needs = new(true, false, false, false, false, false, false, Tier.Light, ToolTarget.Embedded), CodeMode = true, Invoke = (n, a, c) => Fake(n, a, c) };
        Require(shots.Allowed.Contains("browser_screenshot") && (await shots.CallAsync(CodeRunner.Tool, new JsonObject { ["code"] = "typeof tools.browser_screenshot + typeof tools.browser_read" }, default)).EndsWith("undefinedfunction"), "Screenshots stay direct calls, outside run_code");
        var screen = new WorkspaceSession { Needs = FilesOnly() with { Desktop = true }, CodeMode = true, Invoke = (n, a, c) => Fake(n, a, c) };
        Require(screen.Allowed.Contains("computer_screenshot") && (await screen.CallAsync(CodeRunner.Tool, new JsonObject { ["code"] = "typeof tools.computer_screenshot + typeof tools.computer_windows" }, default)).EndsWith("undefinedfunction"), "Computer screenshots stay direct calls too");
        Require(HermesClient.Config()["mcp_servers"]![DeckTools.Server]!["timeout"]!.GetValue<int>() == 3600 && DeckTools.CodexServer.Contains("tool_timeout_sec = 3600"), "Hermes and Codex wait as long as the slowest AgentDeck tool");
        calls.Clear();
        var viaSession = await coded.CallAsync(CodeRunner.Tool, new JsonObject { ["code"] = "tools.file_read({ path: 'x' }).path" }, default);
        Require(viaSession.EndsWith("Result:\nx") && coded.Calls == 1, "run_code goes through the session, so each inner call is counted and scoped");
        Require(DeckTools.Definitions([CodeRunner.Tool]).Count == 1, "run_code is in the MCP tool list for Codex and Claude");
        string Code(string file) => System.IO.File.ReadAllText(RoutingIntentChecks.SourceFile(file));
        Require(Code("MainWindow.Runtime.cs").Contains("LocalOnly || gpuSelected ? settings with { JevRouting = false } : settings") && Code("MainWindow.Tools.cs").Contains("!Jev.Ready || DelegationChain.LocalOnlyRun.Value")
            && Code("MainWindow.Approvals.cs").Contains("reviewer == Approvals.JevReview && DelegationChain.LocalOnlyRun.Value"), "A local-only chat never sends its prompt, pages or actions to Jev");
        Require(LocalServers.ProfileOf(LocalServers.Parse("http://127.0.0.1:8080/v1")!) == "llama.cpp server", "The 8080 profile name, part of saved model ids, is unchanged");
#endif
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
