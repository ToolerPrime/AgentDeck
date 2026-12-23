using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Controls;
using AgentDeck;

// The recovery table: going in circles, making progress, a blocked step, and handing a stuck task on. SCRIPTED: canned models, no network. Slow downloads
// and slow forms are in ReleaseBrowserChecks, on a real page.
internal static class RecoveryChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
    private static readonly LocalModel Model = new("qwen3.5:9b", ["completion", "tools"]) { ContextTokens = 65536 };

    /// <summary>Runs the app's tool loop with a list of calls and what the page answers. Returns the calls that really ran.</summary>
    private static async Task<(List<string> Ran, string End, WorkspaceSession Session)> Play(string[] calls, Func<string, int, string> page)
    {
        var ran = new List<string>();
        using var session = new WorkspaceSession { Goal = "x", Needs = TaskNeeds.Analyze("Open the page in the browser and click through it", null, false), Invoke = (name, args, _) =>
        {
            var key = args["text"]?.GetValue<string>() ?? name;
            ran.Add(key);
            return Task.FromResult(page(key, ran.Count(r => r == key)));
        } };
        WorkspaceSession.Current.Value = session;
        var at = 0;
        try
        {
            // A scripted provider has a fixed window independent of free GPU memory.
            var result = await LocalWorkspace.RunAsync(Model with { Source = "scripted" }, "go", [], _ => { }, CancellationToken.None, (_, _, _, _) =>
            {
                var call = at < calls.Length ? calls[at] : null; at++;
                if (call == "!") throw new InvalidOperationException("The local model reached its output limit before finishing this step."); // Ollama's own words for it
                var message = call is null ? new JsonObject { ["role"] = "assistant", ["content"] = "Finished." }
                    : new JsonObject { ["role"] = "assistant", ["content"] = "", ["tool_calls"] = new JsonArray(new JsonObject { ["function"] = new JsonObject { ["name"] = call.StartsWith("browser_") ? call : "browser_click", ["arguments"] = call.StartsWith("browser_") ? [] : new JsonObject { ["text"] = call } } }) };
                return Task.FromResult((JsonDocument.Parse(message.ToJsonString()).RootElement.Clone(), (int?)1, (int?)1));
            });
            return (ran, result.Text, session);
        }
        catch (InvalidOperationException ex) { return (ran, RouteFailure.Classify(ex) + ": " + ex.Message, session); }
    }

    /// <summary>Local-first recovery: which local model, if any, gets the next try after one acted wrongly while a paid route is on.</summary>
    private static void LocalFirst()
    {
        var failed = new LocalModel("qwen3.5:9b", ["completion", "tools"]);
        var proven = new LocalModel("gemma4:12b", ["completion", "tools"]) { Bytes = 8 };
        var provenSmall = new LocalModel("qwen3:4b", ["completion", "tools"]) { Bytes = 3 };
        var untried = new LocalModel("mistral:7b", ["completion", "tools"]);
        var noTools = new LocalModel("chat:3b", ["completion"]);
        var remote = new LocalModel("big:70b", ["completion", "tools"], Source: "pc-2");
        var record = new Dictionary<string, (int, int)> { ["gemma4:12b"] = (4, 1), ["qwen3:4b"] = (4, 1), ["chat:3b"] = (9, 0), ["pc-2::big:70b"] = (9, 0), ["mistral:7b"] = (0, 0) };
        LocalModel[] Keep(FailureKind kind, int used = 0, bool on = true, double minutes = 10, params LocalModel[] left) =>
            LocalFirstRecovery.Keep(kind, left.Length > 0 ? left : [proven, provenSmall, untried, noTools, remote], failed, used, on, TimeSpan.FromMinutes(minutes), m => record.GetValueOrDefault(m.Id));
        Check(Keep(FailureKind.FalseClaim) is [{ Name: "qwen3:4b" }], "SCRIPTED: after a false claim, one other local tool model with verified runs gets the next try (best record, then smallest)");
        Check(Keep(FailureKind.Stalled, used: 1).Length == 0, "SCRIPTED: local-first switches at most once; the next failure goes to the paid route");
        Check(Keep(FailureKind.MissingTool, on: false).Length == 0, "SCRIPTED: with LocalFirstRecovery off, the paid route takes it at once (the old behaviour)");
        Check(Keep(FailureKind.FalseClaim, minutes: 1).Length == 0, "SCRIPTED: no local retry when under two minutes of the run are left");
        Check(Keep(FailureKind.FalseClaim, left: [untried, noTools, remote]).Length == 0, "SCRIPTED: an untried, tool-less or other-PC model is never guessed at");
        Check(Keep(FailureKind.PermissionDenied).Length == 0 && Keep(FailureKind.Network).Length == 0 && Keep(FailureKind.UsageLimit).Length == 0,
            "SCRIPTED: permission, network and plan-limit failures never trigger a local model swap");
        Check(new Settings().LocalFirstRecovery, "Local-first recovery is on by default and can be turned off in settings");
    }

    private static void Quota()
    {
        var settings = new Settings(ClaudePaused: false, ClaudeCreditsOff: true);
        var roster = new Roster(true, true, []);
        var task = TaskNeeds.Analyze("Summarize this note", null, false);
        (Agent Agent, LocalModel? Model)? Next(Settings? s = null, Roster? available = null, TaskNeeds? needs = null, int calls = 0, bool pinned = false) =>
            LimitHandoff.Backup(Agent.Codex, s ?? settings, available ?? roster, needs ?? task,
                new WorkspaceAccess(Browser: true, Connectors: true), calls, pinned, [], DateTimeOffset.UtcNow);
        Check(LimitHandoff.AtLimit(100, 100) && !LimitHandoff.AtLimit(99, 100) && LimitHandoff.AtLimit(90, 90)
            && !LimitHandoff.AtLimit(null, 90), "Plan exhaustion applies even when early switching is off");
        Check(LimitHandoff.WithPartialOutput(new string('c', 40000), "halfway there").EndsWith("halfway there"), "A large context still carries the partial answer to the backup");
        const string paused = "Subscription-only runs paused (limits unavailable, exhausted, or paid credits present).";
        Check(LimitHandoff.IsUsageLimit("100% used (300 min window) · " + paused) && !LimitHandoff.IsUsageLimit(paused)
            && LimitHandoff.IsUsageLimit("usage_limit_reached"), "Live account exhaustion is distinct from missing usage information");
        Check(Next()?.Agent == Agent.Claude && Next(settings with { ClaudeCreditsOff = false }) is null
            && Next(settings with { ClaudePaused = true }) is null, "An exhausted Codex plan only hands off to an eligible Claude subscription");
        Check(Next(settings with { Mode = "GPT only" }) is null && Next(pinned: true) is null &&
            Next(needs: task with { Connector = true }) is null && Next(calls: 1) is null,
            "A quota switch respects provider pins and never replays connectors or tool actions");
        var local = roster with { Claude = false, Models = [Model with { Source = "remote" }, Model] };
        Check(Next(available: local)?.Model == Model && Next(available: local, needs: task with { Vision = true }) is null &&
            Next(available: local, needs: task with { Pdf = true }) is null &&
            Next(available: local with { Models = [Model with { Parameters = 35 }] }) is null,
            "Quota handoff preserves device, memory, vision and document constraints");
        var claudeOnly = roster with { Codex = false };
        Check(CapabilityRouter.PlanReady(settings, claudeOnly, task) && !CapabilityRouter.PlanReady(settings, claudeOnly, task with { Vision = true })
            && !CapabilityRouter.PlanReady(settings with { ClaudeCreditsOff = false }, claudeOnly, task) && !CapabilityRouter.PlanReady(settings, roster, task with { Explicit = true })
            && CapabilityRouter.LargerWindow([Model, Model with { ContextTokens = 16384 }], Model with { ContextTokens = 16384 }) is [{ ContextTokens: 65536 }]
            && CapabilityRouter.LargerWindow([Model], Model with { ContextTokens = 40000 }).Length == 0,
            "A local model is only skipped for a plan that can take the task, and a context overflow only moves to a bigger window");
    }

    internal static void ChecklistChecks()
    {
        var checklist = new WorkChecklist();
        checklist.Start(TaskNeeds.Analyze("Hi", null, false));
        Check(checklist.Items.Length == 0, "No work plan on a greeting");
        checklist.Start(TaskNeeds.Analyze("Search my Gmail for the offer and verify the linked photos", null, false) with { Vision = true });
        Check(checklist.Update("gmail_lookup", "active") && checklist.Snapshot()![0].State == "unconfirmed" &&
            checklist.Update("gmail_lookup", "done") && checklist.Update("web_image", "blocked") &&
            checklist.Items[0].State == "done" && checklist.Items[1].State == "blocked", "Only successful tool calls check off a step");
        checklist.SetPlan(WorkChecklist.Parse(JsonSerializer.SerializeToElement(new[] {
            new {step="Set up worktree",status="completed"}, new {step="Load skills",status="inProgress"}, new {step="Test",status="pending"} })));
        Check(checklist.Items is [{State:"done"}, {State:"active"}, {State:"pending"}] && !checklist.Update("gmail_lookup","done"), "Codex plan takes precedence over tool hints");
        Check(WorkChecklist.Parse(JsonSerializer.SerializeToElement(new[] { new {content="Run tests",status="in_progress"} })) is [{State:"active"}],
            "Claude todo status uses the same checklist");
        checklist.SetTasks([new("a", "Prepare worktree", "", "", [], "Done"), new("b", "Build view", "", "", ["a"], "Running")]);
        Check(checklist.Items is [{ State: "done" }, { State: "active" }], "Worktree task updates drive the live plan");
    }

    public static async Task RunAsync()
    {
        var defaults = new Settings();
        var plans = defaults with { PreferSubscriptions = true };
        ChecklistChecks();
        const string searchBatch = """{"session_id":"same","sync_response_to_workbench":false,"tools":[{"tool_slug":"GMAIL_FETCH_EMAILS","arguments":{"query":"from:example","max_results":20,"verbose":true}}]}""";
        const string threadBatch = """{"session_id":"same","sync_response_to_workbench":false,"tools":[{"tool_slug":"GMAIL_FETCH_MESSAGE_BY_THREAD_ID","arguments":{"thread_id":"id"}},{"tool_slug":"GMAIL_FETCH_EMAILS","arguments":{"query":"subject:offer"}}]}""";
        static GmailRead? ParseBatch(string json) => GmailRead.Parse("composio", "COMPOSIO_MULTI_EXECUTE_TOOL", JsonSerializer.Deserialize<JsonElement>(json));
        var read = ParseBatch(searchBatch)!;
        var follow = ParseBatch(threadBatch)!;
        static WorkspaceSession MailTask() => new() { Needs = TaskNeeds.Analyze("Search my Gmail", null, false), Invoke = (_, _, _) => Task.FromResult("") };
        using var permitted = MailTask();
        using var unrelated = MailTask();
        Check(!permitted.CanReadGmail(read) && follow.Threads, "Gmail searches require a grant before reuse");
        permitted.AllowGmailReads(read);
        Check(permitted.CanReadGmail(follow) && !unrelated.CanReadGmail(read) && !permitted.CanReadGmail(read with { Session = "other" })
            && !permitted.CanReadGmail(read with { Server = "apps" }), "Gmail grant follows only the same task, server and connection session");
        Check(ParseBatch(threadBatch.Replace("GMAIL_FETCH_EMAILS", "GMAIL_SEND_EMAIL")) is null &&
            ParseBatch(searchBatch.Replace("false","true")) is null && ParseBatch(searchBatch.Replace("query","account_id")) is null &&
            ParseBatch(searchBatch.Replace("GMAIL_FETCH_EMAILS","GMAIL_DELETE_EMAIL")) is null,
            "Mixed writes, exports, account overrides and deletions cannot use Gmail read approval");
        permitted.Dispose();
        Check(!permitted.CanReadGmail(read), "Ended Gmail tasks release access");
        Check(ToolProgress.Command("git status -sb").Label == "Checking changed files" && ToolProgress.Command("npx playwright test").Brand == "Playwright"
            && ToolProgress.Connector("composio","COMPOSIO_MULTI_EXECUTE_TOOL", JsonSerializer.Deserialize<JsonElement>(threadBatch)).Brand == "Gmail"
            && ToolProgress.Site("https://mail.google.com.evil.example/") == "Browser", "Activity labels use observed commands and verified service domains");
        var pc = new Hardware(64, 12, "RTX 5070", 38, 10);
        var gb = WeeklyOllama.GiB;
        Check(WeeklyOllama.Fits(3 * gb, pc, 30 * gb) && !WeeklyOllama.Fits(7 * gb, pc, 30 * gb)
            && !WeeklyOllama.Fits(3 * gb, pc with { AvailableVram = 4 }, 30 * gb) && !WeeklyOllama.Fits(3 * gb, pc, 9 * gb)
            && !WeeklyOllama.Fits(3 * gb, pc with { AvailableRam = 5 }, 30 * gb), "Weekly downloads require disk, GPU and RAM headroom");
        Check(ModelCatalog.ProviderOf("llama-nemotron") == "NVIDIA" && ModelCatalog.RentalGb("mistral-5-nano:latest") == 64
            && ModelCatalog.RentalGb("qwen4:35b-a3b") == 48 && WeeklyOllama.Missing([], []).All(tag => ModelCatalog.RentalGb(tag) == 0), "Large rental presets stay outside weekly local pulls");
        Check(BlogWorkflow.Plan("Publish a Compr blog post about AI and comping", skills: ["seo", "compr-content"]) is { Publishing: true, Compr: true, Skills.Length: 2 }
            && BlogWorkflow.Plan("Find Eric's offer in Gmail") is null, "Publishing planner matches installed Compr skills without changing mail tasks");
        var photos = new System.Text.Json.Nodes.JsonArray();
        var seen = new HashSet<string>();
        DeckTools.AddPhoto(photos, seen, "image/jpeg", "/9j/");
        DeckTools.AddPhoto(photos, seen, "image/jpeg", "/9j/");
        Check(photos.Count == 3 && photos[1]?["type"]?.ToString() == "image" && photos[2]?["text"]?.ToString().Contains("duplicate") == true,
            "Duplicate photo links produce one image and explicit duplicate evidence");
        var inspect = TaskNeeds.Analyze("Search my Gmail for an offer. Open the linked photos to verify actual property pictures.", null, false);
        Check(WorkspaceSession.Names(inspect, null).Contains("web_image") && !WorkspaceSession.Names(inspect with { Vision = false }, null).Contains("web_image")
            && DeckTools.IsReadOnly("web_image") && DeckTools.IsOpenWorld("web_image") &&
            WebSearch.ImageSignature("image/jpeg", [255,216,255,1]) && !WebSearch.ImageSignature("image/jpeg", [60, 62]),
            "Direct photo verification has a scoped read-only image tool with signature checks");
        Check(inspect.Connector && inspect.Vision && !TaskNeeds.Analyze("Search my Gmail for photos, count only.", null, false).Vision,
            "Visual connector verification needs vision while metadata stays lightweight");
        Check(QuickReplies.WordTranslation("Translate the word sunrise into Spanish. Reply with one word.") &&
            !QuickReplies.WordTranslation("Translate this into Spanish and email it"), "Short word requests stay separate from workflow prompts");
        Check(CapabilityRouter.Select(plans, new Roster(true, false, [Model]), TaskNeeds.Analyze("Tell a joke", null, false),
            new WorkspaceAccess(), [], DateTimeOffset.Now).Agent == Agent.Codex, "Plan preference beats an eligible local chat model");
        var paid = plans with { AllowPaidApiAuto = true };
        var apiRoster = new Roster(true, false, [Model, Model with { Source = OpenRouter.Source }, Model with { Source = Venice.Source }]);
        Check(!defaults.AllowPaidApiAuto && !defaults.PreferSubscriptions &&
            UsagePreference.ForAuto(plans, apiRoster).Models is [{ Source: "local" }] &&
            UsagePreference.ForAuto(paid, apiRoster) == apiRoster && apiRoster.Models.Length == 3,
            "Subscription preference leaves paid APIs out by default and preserves explicit choices");
        Check(CapabilityRouter.Select(new Settings(AllowPaidApiAuto: true), new Roster(true, false, [Model with { Source = OpenRouter.Source }]), TaskNeeds.Analyze("Tell a joke", null, false),
            new WorkspaceAccess(), [], DateTimeOffset.Now).Agent == Agent.Codex, "An allowed paid API does not outrank a signed-in plan");
        Check(UsagePreference.Apply(plans, false) is { PreferSubscriptions: true, ClaudePaused: true, ClaudeCreditsOff: false }
            && UsagePreference.Apply(paid, true) is { PreferSubscriptions: false, AllowPaidApiAuto: false }
            && !UsagePreference.Apply(plans with { Mode = "Local-first" }, false).PreferSubscriptions
            && MainWindow.ChangeSetting(defaults, "AllowPaidApiAuto", "true", null).Error is not null,
            "Preference cannot unpause accounts, override local-only or let an agent enable API charges");
        Quota();
        LocalFirst();
        var same =await Play(["A", "A", "A", "A", "A", "A", "A", "A"], (_, _) => "Clicked. Page: same");
        Check(same.Ran.Count == 2 && same.End.StartsWith("Stalled"), $"SCRIPTED: two identical clicks without progress are the limit; the third does not run and the run ends as stalled, not completed ({same.End})");
        var turns = await Play(["A", "B", "A", "B", "A", "B", "A", "B", "A", "B", "A", "B"], (key, _) => "Clicked " + key);
        Check(string.Concat(turns.Ran) == "ABAB" && turns.End.StartsWith("Stalled"), "SCRIPTED: A-B-A-B without progress is caught before another A runs: " + string.Concat(turns.Ran) + " / " + turns.End);
        var rescued = await Play(["A", "A", "A", "browser_elements", "B"], (key, n) => key == "browser_elements" ? "[7] button \"Next\"" : key == "B" ? "Clicked B. Page: two" : "Clicked. Page: same");
        Check(string.Join(",", rescued.Ran) == "A,A,browser_elements,B" && rescued.End == "Finished.", "SCRIPTED: after the refusal the model can look again, take another way and finish");
        var forward = await Play(["A", "browser_read", "A", "browser_read", "A"], (key, n) => key + " page " + n);
        Check(forward.Ran.Count == 5 && forward.End == "Finished.", "SCRIPTED: the same click between real progress runs every time (A, progress, A, progress, A)");
        var blocked = await Play(["A", "B", "C", "D", "E", "F"], (_, _) => "Error: the user declined this download.");
        Check(blocked.End.Contains("permission") && RouteFailure.Next(RouteFailure.Classify(new InvalidOperationException(blocked.End)), 0) == NextStep.Stop && blocked.Ran.Count == 6, "SCRIPTED: a refused permission or sign-in ends as blocked, and no other model is tried: " + blocked.End);
        Check(RouteFailure.Next(FailureKind.Stalled, 0) == NextStep.SwitchRoute && RouteFailure.Next(FailureKind.MissingTool, 0) == NextStep.SwitchRoute && RouteFailure.Next(FailureKind.Network, 0) == NextStep.RetrySame && RouteFailure.Next(FailureKind.Network, 1) == NextStep.SwitchRoute
            && RouteFailure.Next(FailureKind.PermissionDenied, 0) == NextStep.Stop && RouteFailure.Next(FailureKind.Stalled, 0, 3, 2, 3) == NextStep.Stop, "Stalled and tool-less models are replaced, a network error is retried once, a permission is never worked around, and a spent budget stops");
        var cut = await Play(["A", "!", "B"], (key, _) => "Clicked " + key);
        var cutTwice = await Play(["A", "!", "!", "B"], (key, _) => "Clicked " + key);
        Check(string.Concat(cut.Ran) == "AB" && cut.End == "Finished." && cutTwice.Ran.Count == 1 && cutTwice.End.StartsWith("Stalled"), "SCRIPTED: a step cut off at the output limit is asked for again once, shorter; a second one counts as stuck");
        Checkpoint();
        WorkspaceSession.Current.Value = null;
        await Task.Run(Handoffs);
    }

    private static void Checkpoint()
    {
        using var session = new WorkspaceSession { Goal = "x", Needs = TaskNeeds.Analyze("Download the tool in the browser", null, false), Invoke = (name, _, _) => Task.FromResult(name == "browser_open" ? "Loaded: Tool page\nhttps://example.com/?token=abc123" : "Clicked https://example.com/?token=abc123") };
        foreach (var tool in new[] { "browser_open", "browser_click" }) session.CallAsync(tool, new() { ["url"] = "https://example.com/?token=abc123", ["text"] = "private words" }, default).GetAwaiter().GetResult();
        session.RecordDownload(new VerifiedDownload("C:\\Users\\someone\\tool.zip", 1, "x", "", 0));
        var text = session.Checkpoint("went in circles", TimeSpan.FromMinutes(12), 2);
        Check(text.Contains("Tool page") && text.Contains("tool.zip") && text.Contains("do not download again") && text.Contains("12 minutes") && text.Contains("Attempts left after this one: 2") && text.Contains("tab is still open")
            && !text.Contains("abc123") && !text.Contains("private words") && !text.Contains("someone"), "The state handed on has the steps, saved files, time and attempts left, and no address, token, typed text or private path");
    }

    private static void Handoffs()
    {
        TestWindow.IdlePc();
        var folder = Path.Combine(Path.GetTempPath(), "AgentDeck-recovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "The answer is 42.");
        var sent = new List<(Agent Agent, string? Model, string Prompt, string? Tab)>();
        Func<Agent, Exception?> fails = _ => null;
        Coordinator.Transport = async (agent, model, prompt, _, ct) =>
        {
            var session = WorkspaceSession.Current.Value;
            lock (sent) sent.Add((agent, model?.Name, prompt, session?.Id));
            if (session is not null && session.Allowed.Contains("file_read")) await session.CallAsync("file_read", new() { ["path"] = "notes.txt" }, ct); // real work before the trouble starts
            return fails(agent) is { } error ? throw error : new AgentResult("The answer is 42.", 1, 1);
        };
        try
        {
            TestWindow.Run(folder, async (window, store) =>
            {
                async Task<string> Send(string id, bool localOnly, Roster? available = null)
                {
                    lock (sent) sent.Clear();
                    window.SetProjectsForTests(new Project(id, id, folder, ""));
                    window.Field<HashSet<string>>("localOnlyChats").Clear();
                    if (localOnly) window.Field<HashSet<string>>("localOnlyChats").Add(id);
                    window.Field("roster", available ?? new Roster(true, true, [Model, new("gemma:12b", ["completion", "tools"])]));
                    window.Field<System.Collections.IList>("entries").Clear();
                    ((TextBox)window.FindName("Prompt")).Text = "Read the file notes.txt in this folder and tell me the answer in it";
                    var chat = (Panel)window.FindName("Conversation");
                    var before = chat.Children.Count;
                    var send = (Task)window.Invoke("SubmitPromptAsync")!;
                    var composer = (TextBox)window.FindName("Prompt");
                    Check(!send.IsCompleted && chat.Children.Count > before && composer.Text == "" && sent.Count == 0,
                        "The message appears and the composer clears before routing starts");
                    composer.Text = "Next draft";
                    await send;
                    Check(composer.Text == "Next draft" && window.Field<System.Collections.IList>("entries").Cast<Entry>().Count(e => e.Author == "You") == 1,
                        "The completed send keeps the next draft and records the message once");
                    return string.Join("\n", window.Field<System.Collections.IList>("entries").Cast<Entry>().Where(e => e.Author != "You").Select(e => e.Author + ": " + e.Text));
                }
                string Who() => string.Join(", ", sent.Select(s => s.Agent + "/" + s.Model));

                fails = agent => agent == Agent.Ollama ? new StalledException("The model repeated the same step.") : null;
                var hybrid = await Send("h1", false);
                Check(sent.Count == 2 && sent[0].Agent == Agent.Ollama && sent[1].Agent is Agent.Codex or Agent.Claude && hybrid.Contains("42"), $"SCRIPTED: a stalled local model hands the task on once, to one eligible stand-in ({Who()})");
                Check(sent[1].Prompt.Contains("went in circles") && sent[1].Prompt.Contains("file_read") && sent[1].Prompt.Contains("Attempts left") && sent[1].Tab == sent[0].Tab, "SCRIPTED: it goes on in the same tool session, with the steps that ran and the budget that is left");

                var strict = await Send("h2", true);
                Check(sent.Count >= 1 && sent.All(s => s.Agent == Agent.Ollama) && !strict.Contains("The answer is 42."), $"SCRIPTED: the same stall in a local-only chat makes no call outside this PC and is not reported as done ({Who()}) {strict}");

                fails = _ => new StalledException("The model repeated the same step.");
                var spent = await Send("h3", false);
                Check(sent.Count <= window.Field<Settings>("settings").MaxTotalAttempts && !spent.Contains("The answer is 42.") && sent.Count(s => s.Agent != Agent.Ollama) <= 1, $"SCRIPTED: when the stand-in is stuck too, the run ends within its attempts and says so ({Who()}) {spent}");

                fails = agent => agent == Agent.Ollama ? new InvalidOperationException("Stopped: the task needs your permission or a sign-in.") : null;
                var denied = await Send("h4", false);
                Check(sent.Count == 1 && denied.Contains("permission"), $"SCRIPTED: a task that waits for a permission or sign-in spends no cloud call ({Who()}) {denied}");

                // Saved agents keep their own model for tool work; automatic routing steps in only when that model cannot do it.
                fails = _ => null;
                string Trace() => window.Field<RouteTrace>("routeTrace").ToString()!;
                LocalModel other = Model with { Name = "gemma:12b" }, talker = new("talker:9b", ["completion"]) { ContextTokens = 65536 };
                window.Field<List<AgentProfile>>("agentProfiles").AddRange([new("opus1", "Opal", "Claude Opus"), new("qwen1", "Quill", "Ollama · " + Model.Name, other.Name),
                    new("gemma1", "Gem", "Ollama · " + other.Name, Model.Name), new("talk1", "Tally", "Ollama · " + talker.Name)]);
                window.Invoke("RefreshAgents", "Opal");
                await Send("p1", false);
                Check(sent.Count == 1 && sent[0].Agent == Agent.Claude, $"SCRIPTED: a saved Claude agent keeps a file task that automatic routing would give to a local model ({Who()})");
                foreach (var (name, model) in new[] { ("Quill", Model.Name), ("Gem", other.Name) })
                {
                    window.Invoke("RefreshAgents", name);
                    await Send("p-" + name, false, new Roster(true, true, [Model, other]));
                    Check(sent.Count == 1 && sent[0].Model == model, $"SCRIPTED: {name} keeps its own local model for a file task ({Who()})");
                }
                // With its own tool worker the saved model has no pin: a plain question still never leaves this PC.
                var allOn = window.Field<Settings>("settings");
                window.Field("settings", allOn with { PreferSubscriptions = true, Mode = new Settings().Mode }); // automatic routing would now pick a signed-in plan
                window.Invoke("RefreshAgents", "Quill");
                lock (sent) sent.Clear();
                window.SetProjectsForTests(new Project("p-off", "p-off", folder, ""));
                window.Field("roster", new Roster(true, true, [Model with { ContextTokens = 1024 }, other])); // too small a window for any task
                ((TextBox)window.FindName("Prompt")).Text = "What is the capital of France? Answer in one sentence.";
                await (Task)window.Invoke("SubmitPromptAsync")!;
                Check(sent.Count >= 1 && sent.All(s => s.Agent == Agent.Ollama), $"SCRIPTED: a saved model on this PC with its own tool worker never hands a plain question to a cloud agent ({Who()}) {((TextBlock)window.FindName("ComposerStatus")).Text}");
                window.Field("settings", allOn);
                window.Invoke("RefreshAgents", "Tally");
                await Send("p2", false, new Roster(true, true, [Model, talker]));
                Check(sent.Count == 1 && sent[0].Model == Model.Name && Trace().Contains(talker.Name) && Trace().Contains("Tool worker") && Trace().Contains("missing execution tools"), $"SCRIPTED: a saved model without tools gives way to one on this PC, and the trace names it and why ({Who()}) {Trace()}");
                lock (sent) sent.Clear();
                window.SetProjectsForTests(new Project("p3", "p3", folder, ""));
                window.Field("roster", new Roster(true, true, [talker]));
                ((TextBox)window.FindName("Prompt")).Text = "Read the file notes.txt in this folder and tell me the answer in it";
                await (Task)window.Invoke("SubmitPromptAsync")!;
                var refused = ((TextBlock)window.FindName("ComposerStatus")).Text;
                Check(sent.Count == 0 && refused.Contains("missing execution tools") && refused.Contains("nothing was sent"), $"SCRIPTED: a private saved model is never swapped for a cloud one: {refused}");
            }, new Settings(CodexPaused: false, ClaudePaused: false, ClaudeCreditsOff: true, SetupComplete: true, UpdateNotify: false, Mode: "Local-first"));
        }
        finally { Coordinator.Transport = null; }
    }
}
