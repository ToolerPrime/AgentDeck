using System.IO;
using AgentDeck;

return await RunAsync(args);

static async Task<int> RunAsync(string[] args)
{
    try
    {
        if (Array.IndexOf(args, "--gguf") is var ggufIndex && ggufIndex >= 0)
        {
            using var localTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var localModels = await LocalInference.DiscoverAsync(localTimeout.Token);
            var model = ggufIndex + 1 < args.Length
                ? localModels.Single(m => m.GgufPath is not null && m.Name == args[ggufIndex + 1])
                : localModels.First(m => m.GgufPath is not null);
            using var schema = System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{"answer":{"type":"string","enum":["MINT"]}},"required":["answer"],"additionalProperties":false}""");
            var streamed = new System.Text.StringBuilder();
            var result = await LocalInference.RunAsync(model, "Answer with an answer property containing MINT.",
                [], chunk => streamed.Append(chunk), localTimeout.Token, schema.RootElement);
            using var answer = System.Text.Json.JsonDocument.Parse(result.Text);
            Require(answer.RootElement.GetProperty("answer").GetString() == "MINT", "Portable GGUF returns schema-constrained text");
            Require(streamed.Length > 0, "Portable GGUF streams text");
            Require(result.InputTokens > 0 && result.OutputTokens > 0, "Portable GGUF reports token usage");
            Console.WriteLine($"{model.Name}: {result.Text} ({result.InputTokens}/{result.OutputTokens} tokens)");
            return 0;
        }
        WorkspaceUiChecks.Run();
        LocalSkillChecks.Run();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = timeout.Token;
        var directory = Path.Combine(Path.GetTempPath(), "AgentDeck-smoke", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var db = Path.Combine(directory, "test.db");
        using (var store = new DeckStore(db))
            store.Save("settings", new Settings(Mode: "Local-first"));
        using (var store = new DeckStore(db))
            Require(store.Load("settings", new Settings()).Mode == "Local-first", "SQLite settings persist after reopening");
        await EmbeddedBrowserChecks.RunAsync(ct);
        var nowForLimits = DateTimeOffset.Now;
        Require(LimitHandoff.NearLimit([new("5h", 95, nowForLimits.AddMinutes(5))], nowForLimits) &&
            !LimitHandoff.NearLimit([new("5h", 100, nowForLimits.AddMinutes(-1))], nowForLimits), "Handoff uses current usage windows only");
        Require(LimitHandoff.IsUsageLimit("Claude reached its usage limit") &&
            !LimitHandoff.IsUsageLimit("Output exceeded the task limit") &&
            LimitHandoff.WithPartialOutput("Original question", "Earlier draft").EndsWith("Earlier draft"), "Handoff preserves partial output only for provider limits");
        using (var vault = new DeckStore(db))
        {
            const string fakeToken = "github_pat_test_fixture_not_a_credential";
            GitHubConnector.Save(vault, fakeToken);
            Require(vault.Load<string>("credentials:github", "") != fakeToken, "Windows protects the saved GitHub credential");
            GitHubConnector.Load(vault);
            Require(GitHubConnector.Token == fakeToken && !BrowserTool.CodexConfig.Contains(fakeToken) &&
                !BrowserTool.ClaudeConfig.Contains(fakeToken) && BrowserTool.CodexConfig.Contains(GitHubConnector.Endpoint),
                "Both GitHub connector configurations reference a read-only endpoint without embedding the token");
            GitHubConnector.Save(vault, null);
            Require(!GitHubConnector.Configured, "Removing a credential disables GitHub");
        }
        Require(TextSafety.Clean("password=example-secret") == "password=[redacted]", "Basic secret redaction");

        var repo = Path.Combine(directory, "repo");
        Directory.CreateDirectory(repo);
        var file = Path.Combine(repo, "test.txt");
        await File.WriteAllTextAsync(file, "tracked", ct);
        Require(ProjectFiles.VerifyTextFile(repo, file) == file, "Project text file accepted");
        Denied(() => ProjectFiles.VerifyTextFile(repo, Path.Combine(directory, "outside.txt")), "Outside-project path blocked");
        var privateFile = Path.Combine(repo, ".env");
        await File.WriteAllTextAsync(privateFile, "password=example-secret", ct);
        Denied(() => ProjectFiles.VerifyTextFile(repo, privateFile), "Private project file blocked");

        var skill = Path.Combine(repo, ".agents", "skills", "sample");
        Directory.CreateDirectory(skill);
        await File.WriteAllTextAsync(Path.Combine(skill, "SKILL.md"), "---\nname: sample\ndescription: Example portable skill.\n---\nUse a compact answer.\n", ct);
        Directory.CreateDirectory(Path.Combine(repo, ".claude", "skills", "invalid"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".claude", "skills", "invalid", "SKILL.md"), "Invalid", ct);
        var skills = CapabilityRegistry.Discover(repo);
        Require(skills.Any(s => s.Ecosystem.EndsWith(" user") && s.Kind == "Skill"), "Installed skills discovered");
        Require(skills.Any(s => s.Name == "invalid" && s.Compatibility == "Unsupported"), "Invalid skill identified");
        Require(CapabilityRegistry.Instructions(skills.Single(s => s.Name == "sample" && s.Ecosystem == "Shared project")).Contains("Use a compact answer."),
            "Portable project skill loaded");
        Require(skills.Where(s => s.Kind == "Plugin").All(s => !s.Portable), "Provider plugin records are discovery-only");
        Console.WriteLine($"Discovered {skills.Length} capabilities ({skills.Count(s => s.Kind == "Plugin")} plugin entries).");

        var available = new Roster(true, true, [new LocalModel("smoke-local", ["completion"])]);
        var both = new Settings(ClaudePaused: false, ClaudeCreditsOff: true);
        var now = DateTimeOffset.Now;
        Require(Coordinator.Route(both, available, [], false, true, false, now).Agent == Agent.Ollama, "Simple request routes locally");
        Require(Coordinator.Route(both, available, [new Assignment(now, Agent.Codex, 2, true, null, null)], false, false, false, now).Agent
            == Agent.Claude, "Balanced routing gives Claude the next eligible assignment");
        Require(Coordinator.Route(both, available, [], true, false, false, now).Agent == Agent.Codex, "Vision route selects a compatible provider");

        await Git(repo, ct, "init", "-b", "main");
        await Git(repo, ct, "add", "test.txt");
        await Git(repo, ct, "-c", "user.name=AgentDeck Smoke", "-c", "user.email=smoke@example.invalid", "-c", "commit.gpgSign=false",
            "commit", "-m", "fixture");
        Require(Coordinator.Route(both with { ClaudeCreditsOff = false }, available,
                [new Assignment(now, Agent.Codex, 2, true, null, null)], false, false, false, now).Agent == Agent.Codex,
            "Credits gate applies even when a stale roster reports Claude ready");
        var localOnly = new Roster(false, false, [new LocalModel("qwen3.5:9b", ["completion", "tools"])]);
        Require(Coordinator.RouteWorktree(new Settings(), localOnly, [], false, now).Agent == Agent.Ollama,
            "Build routes to a tool-capable local planner when cloud providers are unavailable");

        var worktree = await GitWorkspace.CreateAsync(repo, "main", Path.Combine(directory, "worktrees"), ct);
        await File.WriteAllTextAsync(Path.Combine(worktree, "test.txt"), "isolated", ct);
        Require(await File.ReadAllTextAsync(file, ct) == "tracked", "Worktree changes leave main checkout untouched");
        Require((await GitWorkspace.ReviewAsync(worktree, ct)).Contains("+isolated"), "Git review includes worktree diff");

        var storage = Path.Combine(directory, "worktrees");
        var box = new WorkerSandbox(worktree, storage, null);
        Denied(() => new WorkerSandbox(repo, storage, null), "Sandbox refuses an unmanaged root such as the main checkout");
        Require(box.Read("test.txt") == "isolated" && box.List("").Contains("test.txt"), "Sandbox reads and lists worktree files");
        foreach (var path in new[] { "../outside.txt", Path.Combine(directory, "outside.txt"), ".git/config", "src/.env", "C:secret.txt",
            "test.txt:stream", "my-credentials.json", "sub\\..\\..\\x.txt", "GIT~1/config", "notes.txt.", "id_rsa.",
            "app.csproj", "Directory.Build.props", "package.json", "tests/conftest.py" })
            Denied(() => box.Write(path, "x"), $"Sandbox denies write to '{path}'");
        Denied(() => box.Write("tool.exe", "x"), "Sandbox denies executable file types");
        Denied(() => box.Write("notes.txt", "token: ghp_abcdefghijklmnopqrstuvwxyz0123"), "Sandbox denies credential-like content");
        box.Write("src/new.txt", "hello");
        Require(box.Changed.SequenceEqual(["src/new.txt"]) && !File.Exists(Path.Combine(repo, "src", "new.txt")), "Sandbox write stays in worktree");
        var validating = new WorkerSandbox(worktree, storage, "git status --short --untracked-files=all");
        Require((await validating.ValidateAsync(ct)) is (0, var status) && status.Contains("new.txt"), "Approved validation command runs in worktree");
        Require((await GitWorkspace.ReviewAsync(worktree, ct)).ReplaceLineEndings("\n").Contains("src/new.txt\nhello"), "Git review includes new text file contents");
        await File.WriteAllTextAsync(Path.Combine(worktree, "unrelated.txt"), "outside review", ct);
        await Git(worktree, ct, "add", "unrelated.txt");
        Require((await GitWorkspace.CommitAsync(worktree, storage, "smoke: keep", box.Changed, ct)).Contains("smoke: keep"), "Reviewed changes commit to worktree branch");
        using (var inspect = new ProviderProcess("git", worktree, ["diff", "--cached", "--name-only"]))
        {
            var staged = await inspect.ReadAllAsync(ct);
            Require(await inspect.ExitAsync(ct) == 0 && staged.Trim() == "unrelated.txt", "Review commit preserved unrelated staged edits");
        }

        var peers = await Task.WhenAll(GitWorkspace.CreateAsync(repo, "main", storage, ct),
            GitWorkspace.CreateAsync(repo, "main", storage, ct));
        await Task.WhenAll(peers.Select((peer, index) => Task.Run(() =>
            new WorkerSandbox(peer, storage, null).Write("test.txt", $"peer-{index}"), ct)));
        Require(File.ReadAllText(Path.Combine(peers[0], "test.txt")) == "peer-0" &&
            File.ReadAllText(Path.Combine(peers[1], "test.txt")) == "peer-1" && File.ReadAllText(file) == "tracked",
            "Concurrent worktrees isolated overlapping file edits from each other and main");
        box.Write("discard.txt", "drop");
        await GitWorkspace.DiscardAsync(worktree, storage, ct);
        Require(!File.Exists(Path.Combine(worktree, "discard.txt")) && File.Exists(Path.Combine(worktree, "src", "new.txt")), "Discard drops only uncommitted changes");
        try { await GitWorkspace.DiscardAsync(repo, storage, ct); Require(false, "Discard refuses the main checkout"); }
        catch (UnauthorizedAccessException) { Require(true, "Discard refuses the main checkout"); }

        WorkTask T(string id, params string[] deps) => new(id, id, "objective", "acceptance", deps);
        var graph = new[] { T("a"), T("b", "a"), T("c", "b"), T("d") };
        TaskGraph.Validate(graph);
        Require(TaskGraph.Next(graph)!.Id == "a", "Queue picks first ready task");
        var failed = TaskGraph.Set(graph, "a", "Failed");
        Require(failed.Single(t => t.Id == "c").Status == "Blocked" && TaskGraph.Next(failed)!.Id == "d", "Failure blocks dependents only");
        Require(TaskGraph.Next(TaskGraph.Set(graph, "a", "Done"))!.Id == "b", "Dependency release after completion");
        try { TaskGraph.Validate([T("a", "b"), T("b", "a")]); Require(false, "Cycle rejected"); }
        catch (InvalidOperationException) { Require(true, "Cycle rejected"); }
        var recovered = TaskGraph.Recover(new WorkPlan("r", "p", worktree, null, TaskGraph.Set(graph, "a", "Running"), DateTimeOffset.Now));
        Require(recovered.Tasks[0].Status == "Interrupted" && recovered.Tasks[1].Status == "Blocked" && TaskGraph.Next(recovered.Tasks) is { Id: "d" },
            "Restart marks running task interrupted and blocks its dependents");
        Require(TaskGraph.BlockRemaining(failed).All(t => t.Status is "Failed" or "Blocked"), "Executor can block all remaining tasks after a failure");
        using (var store = new DeckStore(db))
        {
            store.Save("plans", new List<WorkPlan> { recovered });
            Require(store.Load<List<WorkPlan>>("plans", [])[0].Tasks[2].DependsOn[0] == "b", "Plan persists in SQLite");
            for (var i = 0; i < 3; i++) store.Append("mcp-delegation", new Assignment(now.AddMinutes(i), Agent.Ollama, 1, true, i, 7));
            var journal = store.Journal<Assignment>("mcp-delegation", 2);
            Require(journal.Count == 2 && journal[0].Input == 1 && journal[1].Input == 2, "Journal returns the latest rows oldest first");
        }

        var noTools = new LocalModel("smoke-no-tools", ["completion"]);
        var starts = new List<string>();
        var retried = await Coordinator.ExecutePlanAsync(new WorkPlan("retry", "p", worktree, null, [T("a"), T("b", "a"), T("c")], DateTimeOffset.Now),
            new WorkerSandbox(worktree, storage, null), noTools, _ => { }, e => { if (e.Output is null) starts.Add(e.Stage); }, _ => { }, ct, () => null, directory);
        Require(starts.Count == 2 && retried.Tasks[0].Status == "Failed" && retried.Tasks.Skip(1).All(t => t.Status == "Blocked"),
            "Failed worker task retries once, then fails and blocks the rest when no senior is available");

        await ObjectiveChecks.RunAsync(db, Require, ct);
        if (args.Contains("--objective-local"))
            await ObjectiveChecks.RunLocalAsync(directory, Require, ct);

        using (var blockedReply = System.Text.Json.JsonDocument.Parse("""
            {"tool_calls":[{"function":{"name":"write_file","arguments":{"path":"../escaped.txt","content":"x"}}}]}
            """))
        {
            try
            {
                await LocalWorker.RunAsync(new LocalModel("scripted", ["tools", "completion"]), box,
                    T("denied"), [], _ => { }, ct, (_, _, _, _) =>
                        Task.FromResult<(System.Text.Json.JsonElement, int?, int?)>((blockedReply.RootElement, 1, 1)));
                Require(false, "Denied write must abort worker execution");
            }
            catch (UnauthorizedAccessException) { Require(true, "Denied write aborted the worker before any completion summary"); }
        }

        if (args.Contains("--execute"))
        {
            var worker = (await OllamaClient.DiscoverAsync(ct)).First(m => m.Name == "qwen3.5:9b");
            var planned = await Coordinator.PlanAsync(directory, Agent.Ollama,
                "Create a single task to write docs/hello.md containing exactly one line with the literal token QWEN_LOCAL_672 and no other content. Run the configured validation and make no other edits.",
                [], box.List(""), _ => { }, _ => { }, ct, worker);
            Require(planned.Length == 1, "Live Qwen generated the worktree edit plan");
            var plan = new WorkPlan("live", "smoke", worktree, "git status --short --untracked-files=all", planned, DateTimeOffset.Now);
            var saved = 0;
            var plannedBox = new WorkerSandbox(worktree, storage, plan.Validation);
            plan = await Coordinator.ExecutePlanAsync(plan, plannedBox, worker, _ => saved++,
                e => { if (e.Final) Console.WriteLine($"  [{e.Stage}] {new string((e.Output ?? "").ReplaceLineEndings(" ").Take(300).ToArray())}"); }, _ => { }, ct);
            Require(plan.Tasks[0].Status == "Done" && File.ReadAllText(Path.Combine(worktree, "docs", "hello.md")).TrimEnd('\r', '\n') == "QWEN_LOCAL_672",
                "Local worker edited a real file in the worktree");
            var (exit, evidence) = await plannedBox.ValidateAsync(ct);
            Require(exit == 0 && evidence.Contains("docs/hello.md") && plannedBox.Changed.SequenceEqual(["docs/hello.md"]),
                "Host validation verified the planned worktree edit and its file scope");
            Require(!File.Exists(Path.Combine(repo, "docs", "hello.md")), "Live worker did not modify the base checkout");
            Require(saved == 2, "Live worker task transitions were saved");
        }

        var runLocal = args.Contains("--local");
        var workflow = args.Contains("--workflow");
        var models = runLocal || workflow ? await OllamaClient.DiscoverAsync(ct) : [];
        if (models.Length > 0)
            Console.WriteLine($"{models.Length} local models with metadata; {models.Count(m => m.Vision)} advertise vision.");
        if (runLocal)
        {
            var model = models.First(m => m.Name == "qwen3.5:9b");
            var result = await OllamaClient.RunAsync(model, "Reply with only the word MINT.", [], _ => { }, ct);
            Require(result.Text.Trim().Trim('.') == "MINT", $"Actual Ollama response ({result.InputTokens}/{result.OutputTokens} input/output tokens)");
        }
        if (args.Contains("--codex"))
        {
            using var codex = new CodexClient(directory);
            var plan = await codex.InitializeAsync(ct);
            Console.WriteLine($"Codex account type: ChatGPT ({plan}).");
            var limits = await codex.GetLimitsAsync(ct);
            Console.WriteLine($"Codex limits: {limits.Display}.");
            var result = await codex.RunAsync("Reply with only the word MINT.", [], null, _ => { }, ct);
            Require(result.Text.Trim().Trim('.') == "MINT", $"Actual Codex response ({result.InputTokens}/{result.OutputTokens} input/output tokens)");
        }
        if (args.Contains("--claude"))
        {
            await ClaudeClient.VerifyAsync(directory, ct);
            var result = await ClaudeClient.RunAsync(directory, "Reply with only the word MINT.", _ => { }, ct);
            Require(result.Text.Trim().Trim('.') == "MINT", $"Actual Claude response ({result.InputTokens}/{result.OutputTokens} input/output tokens)");
        }
        foreach (var senior in new[] { (Flag: "--plan-codex", Agent: Agent.Codex), (Flag: "--plan-claude", Agent: Agent.Claude) }.Where(s => args.Contains(s.Flag)))
        {
            var tasks = await Coordinator.PlanAsync(directory, senior.Agent,
                "Add a docs/usage.md file that explains how to run the project's tests, then link to it from README.md.", [],
                new WorkerSandbox(worktree, storage, null).List(""), _ => { }, _ => { }, ct);
            Console.WriteLine(string.Join("\n", tasks.Select(t => $"  {t.Id} <- [{string.Join(",", t.DependsOn)}] {t.Title}")));
            Require(tasks.Length is > 0 and <= TaskGraph.MaxTasks, $"{senior.Agent} produced a valid task graph");
        }
        foreach (var senior in new[] { (Flag: "--escalate-codex", Agent: Agent.Codex), (Flag: "--escalate-claude", Agent: Agent.Claude) }.Where(s => args.Contains(s.Flag)))
        {
            var failedTask = new WorkTask("add-usage-doc", "Add usage doc", "Document how to run tests in docs/usage.md.", "docs/usage.md explains how to run tests.", []);
            var revised = await Coordinator.ReviseAsync(directory, senior.Agent, failedTask,
                "write_file docs/usage.md denied: content contains credential-like text (the worker pasted 'password=hunter2' as an example).", _ => { }, _ => { }, ct);
            Console.WriteLine($"  {revised.Objective.ReplaceLineEndings(" ")[..Math.Min(200, revised.Objective.Length)]}");
            Require(revised.Id == failedTask.Id && revised.Objective != failedTask.Objective, $"{senior.Agent} rewrote a failed worker task");
        }
        if (workflow)
        {
            var local = models.First(m => m.Name == "qwen3.5:9b" && m.Vision);
            var events = new List<RunEvent>();
            var assignments = new List<Assignment>();
            var reviewSkill = CapabilityRegistry.Instructions(skills.Single(s => s.Name == "concise-review"));
            await Coordinator.RunAsync(directory, (Agent.Codex, local),
                "Write a concise review of a build with one unused variable warning. Use the selected skill.\n\n" + reviewSkill,
                [], true, item => { if (item.Final) events.Add(item); }, assignments.Add, ct);
            var worker = events.FirstOrDefault(e => e.Agent == Agent.Ollama && e.Output is not null);
            Require(assignments.Any(a => a.Agent == Agent.Codex && a.Succeeded) && worker is not null, "Codex handoff executed by Ollama");
            Require(worker!.Output!.Contains("Finding", StringComparison.OrdinalIgnoreCase) &&
                worker.Output.Contains("Next step", StringComparison.OrdinalIgnoreCase), "Selected portable skill shaped the delegated answer");

            var imagePath = Path.Combine(directory, "vision.png");
            CreateImage(imagePath);
            var attachment = Media.Import(imagePath, directory);
            Require(attachment is { IsImage: true, Width: 96, Height: 96 }, "PNG attachment imported with dimensions");
            var vision = await OllamaClient.RunAsync(local, "What color fills most of the image? Answer in one word.", [attachment], _ => { }, ct);
            Require(vision.Text.Contains("red", StringComparison.OrdinalIgnoreCase), "Local vision model inspected the actual attached PNG");
        }
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(TextSafety.Clean(ex.Message));
        return 1;
    }
}

static void CreateImage(string path)
{
    var pixels = Enumerable.Range(0, 96 * 96).SelectMany(_ => new byte[] { 0, 0, 255, 255 }).ToArray();
    var image = System.Windows.Media.Imaging.BitmapSource.Create(96, 96, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 96 * 4);
    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
    encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
    using var stream = File.Create(path);
    encoder.Save(stream);
}

static async Task Git(string cwd, CancellationToken ct, params string[] args)
{
    using var process = new ProviderProcess("git", cwd, args);
    await process.ReadAllAsync(ct);
    if (await process.ExitAsync(ct) != 0)
        throw await process.FailureAsync("Git smoke fixture", ct);
}

static void Denied(Action operation, string check)
{
    try { operation(); }
    catch (UnauthorizedAccessException) { Require(true, check); return; }
    Require(false, check);
}

static void Require(bool condition, string check)
{
    if (!condition) throw new InvalidOperationException($"FAIL: {check}");
    Console.WriteLine($"PASS: {check}");
}
