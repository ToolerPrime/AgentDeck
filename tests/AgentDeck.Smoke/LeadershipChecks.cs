using AgentDeck;

/// <summary>Phase II leadership: the routing authority, conversational policy changes (the eight examples from the brief) and the
/// scheduler's lead, advisor, verifier and stop rules. No network: every provider is a labelled fake (MOCK) that returns canned
/// answers, so these checks show the policy and scheduling logic, not model quality.</summary>
internal static class LeadershipChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException("FAIL: " + message); Console.WriteLine("PASS: " + message); }

    // MOCK catalog: what the desktop builds from installed and signed-in providers.
    private static readonly ModelCandidate Opus = new("Claude · claude-opus-5-5", Agent.Claude, "claude-opus-5-5", "Claude Opus 5.5", true, Premium: true);
    private static readonly ModelCandidate Sonnet = new("Claude · claude-sonnet-5-5", Agent.Claude, "claude-sonnet-5-5", "Claude Sonnet 5.5", true);
    private static readonly ModelCandidate ClaudeDefault = new("Claude", Agent.Claude, null, "Claude Code", true);
    private static readonly ModelCandidate CodexC = new("Codex", Agent.Codex, null, "Codex", true);
    private static readonly ModelCandidate Qwen = new("GGUF · Qwen3.5-4B", Agent.Ollama, "GGUF · Qwen3.5-4B", "GGUF · Qwen3.5-4B", false, Parameters: 4e9);
    private static readonly ModelCandidate Qwen9 = new("Ollama · qwen3.5:9b", Agent.Ollama, "qwen3.5:9b", "qwen3.5:9b", false, Parameters: 9e9);
    private static readonly ModelCandidate UltronC = new("Ultron", Agent.Ultron, null, "Ultron", false);
    private static readonly ModelCandidate[] Catalog = [Opus, Sonnet, ClaudeDefault, CodexC, Qwen, Qwen9, UltronC];

    public static async Task RunAsync(CancellationToken ct)
    {
        Authority();
        Conversations();
        MapRun();
        await LeadDirectedAsync(ct);
        await AdvisorAsync(ct);
        await SwitchAndStopAsync(ct);
        await ReviewerAndLeadFailureAsync(ct);
        await PivotPreferAndDeadlockAsync(ct);
        await ProjectAgentsAsync(ct);
    }

    private static void Authority()
    {
        var options = new[] { new RouteOption("a", "local", false, 5), new RouteOption("b", "claude", true, 9), new RouteOption("c", "codex", true, double.NegativeInfinity) };
        var d = RoutingAuthority.Decide("Routine", options, new RouteRules(StoppedFamilies: ["claude"]));
        Check(d.Chosen == "a" && d.Rejected.Any(r => r.Id == "b" && r.Rejected == "stopped by the user") && d.Rejected.Any(r => r.Id == "c" && r.Rejected!.Contains("rested")),
            "Authority: a stopped family and a provider ruled out by history are rejected with their reasons");
        Check(RoutingAuthority.Decide("Planning", options, new RouteRules(Pinned: "c")).Chosen == "c", "Authority: a pin overrides history but nothing else is eligible");
        Check(RoutingAuthority.Decide("Planning", options, new RouteRules(Pinned: "b", StoppedFamilies: ["claude"])).Chosen is null, "Authority: a pin never overrides a hard rule (stopped family)");
        Check(RoutingAuthority.Decide("Routine", options, new RouteRules(Local: LocalPolicy.Strict)).Ranked.All(v => v.Id == "a"), "Authority: local only rejects every cloud candidate");
        var prefer = RoutingAuthority.Decide("Routine", options.Take(2), new RouteRules(Local: LocalPolicy.Prefer));
        Check(prefer.Chosen == "a" && prefer.Rejected.Any(r => r.Id == "b"), "Authority: prefer local keeps cloud out until a local attempt fails");
        Check(RoutingAuthority.Decide("Routine", options.Take(2), new RouteRules(Local: LocalPolicy.Prefer, Escalated: true, Excluded: new Dictionary<string, string> { ["a"] = "already tried" })).Chosen == "b",
            "Authority: after the local attempt failed, prefer local escalates to cloud");
        var (advised, ignored) = RoutingAuthority.Advise(d, new RouteAdvice(["b", "zzz", "a"], "fits"));
        Check(advised.Chosen == "a" && ignored.SequenceEqual(["b", "zzz"]), "Authority: advice (Ultron's recommendation) cannot pick a rejected or unknown candidate");
        Check(RoutingAuthority.Decide("Routine", options.Take(2), new RouteRules(Preferred: ["a"])).Ranked[0].Score > 5, "Authority: the user's named workers rank higher");
        var tie = RoutingAuthority.Decide("Routine", [new RouteOption("z", "local", false, 1, Order: 0), new RouteOption("y", "local", false, 1, Order: 1)], new RouteRules());
        Check(tie.Chosen == "z", "Authority: ties break by the caller's order, then id (deterministic)");
    }

    private static LeadershipChange Say(string text, ProjectLeadership? current = null, IReadOnlyList<ModelCandidate>? catalog = null)
    {
        var cat = catalog ?? Catalog;
        var directive = OrchestrationIntent.Parse(text, cat) ?? throw new InvalidOperationException("FAIL: not parsed as an orchestration directive: " + text);
        return Leadership.Apply(current ?? new ProjectLeadership(), directive, cat, DateTimeOffset.UnixEpoch);
    }

    private static void Conversations()
    {
        var c1 = Say("Have Opus orchestrate this project and use subagents to break up the work.");
        Check(c1.Next.Mode == LeadershipMode.LeadDirected && c1.Next.Lead == Opus.Choice && c1.Blockers.Length == 0 && c1.Summary.Contains("Claude Opus 5.5 leads"),
            "Conversation 1: \"Have Opus orchestrate...\" resolves the installed Opus model and makes it the project lead");
        var unavailable = Catalog.Select(c => c == Opus ? c with { Status = PickStatus.QuotaLimited, Reason = "5-hour limit reached" } : c).ToArray();
        var c1b = Say("Have Opus orchestrate this project and use subagents to break up the work.", catalog: unavailable);
        Check(c1b.Next.Lead is null && c1b.Blockers.Any(b => b.Contains("usage limit")) && c1b.Alternatives.Length > 0 && !c1b.Alternatives.Contains("Claude Opus 5.5"),
            "Conversation 1 (Opus over its limit): explains why, offers eligible alternatives, never substitutes silently");
        var noOpus = Catalog.Where(c => c != Opus).ToArray();
        var c1c = Say("Have Opus orchestrate this project and use subagents to break up the work.", catalog: noOpus);
        Check(c1c.Next.Lead is null && c1c.Next.Mode == LeadershipMode.Automatic, "Conversation 1 (no Opus installed): the lead stays unset rather than becoming another model");

        var c2 = Say("I've got plenty of Claude usage left, let Opus lead and have Sonnet and Qwen handle the boring stuff.");
        Check(c2.Next.Lead == Opus.Choice && c2.Next.Workers!.Contains(Sonnet.Choice) && c2.Next.Workers!.Any(w => w.Contains("Qwen", StringComparison.OrdinalIgnoreCase)) && c2.Next.Headroom,
            "Conversation 2: Opus leads, Sonnet and Qwen are the preferred workers, headroom recorded as a preference");
        Check(c2.Summary.Contains("not treat that as a measured quota"), "Conversation 2: user-reported usage is a preference, not a measured quota");

        var c3 = Say("Ultron, pick the best AI for each part of this project and keep it local unless you get stuck.");
        Check(c3.Next.Mode == LeadershipMode.Automatic && c3.Next.Local == LocalPolicy.Prefer && c3.Next.Lead is null,
            "Conversation 3: automatic selection with local preferred (not strict local only)");

        var c4 = Say("Use Codex to review what Claude wrote.");
        Check(c4.Next.Reviewer == CodexC.Choice && c4.Summary.Contains("read-only") && c4.Next.Scope == DirectiveScope.Task, "Conversation 4: Codex becomes the independent, read-only reviewer for this request");

        var c5 = Say("Switch the lead to Opus, keep the current work going.", c3.Next);
        Check(c5.Next.Lead == Opus.Choice && c5.Next.Local == LocalPolicy.Prefer && c5.Summary.Contains("finished tasks are kept"),
            "Conversation 5: lead switch keeps the rest of the policy and says work continues from the checkpoint");

        var c6 = Say("Don't spend any more Claude usage; finish with local models.", c2.Next);
        Check(c6.Next.Stops("claude") && c6.Next.Lead is null && c6.Next.Mode == LeadershipMode.Automatic && c6.Next.Workers!.All(w => !w.StartsWith("Claude")) &&
            c6.Blockers.Any(b => b.Contains("Claude Opus 5.5")), "Conversation 6: Claude is stopped, the Opus lead and Sonnet worker are dropped and the user is told");
        Check(Leadership.Eligible(LeadRole.Worker, Catalog, c6.Next).All(c => c.Family != "claude"), "Conversation 6: no Claude model stays eligible for any role");

        var c7 = Say("Use Opus only for planning and final review; let the cheaper agents do the work.", c1.Next);
        Check(c7.Next.Mode == LeadershipMode.Advisor && c7.Next.Advisor == Opus.Choice && c7.Next.Lead is null && c7.Next.AdvisorCalls == Leadership.DefaultAdvisorCalls,
            "Conversation 7: advisor mode, Opus advises and no longer leads (it never judges its own plan)");

        var reviews = Leadership.Apply(c7.Next, new OrchestrationDirective(false, Reviewer: "Opus"), Catalog, DateTimeOffset.UnixEpoch);
        var advises = Leadership.Apply(reviews.Next, new OrchestrationDirective(false, Advisor: "Opus", Mode: LeadershipMode.Advisor), Catalog, DateTimeOffset.UnixEpoch);
        Check(reviews.Next.Reviewer == Opus.Choice && reviews.Next.Advisor is null && reviews.Next.Mode == LeadershipMode.Automatic && reviews.Blockers.Any(b => b.Contains("was the advisor")) &&
            advises.Next.Advisor == Opus.Choice && advises.Next.Reviewer is null && advises.Blockers.Any(b => b.Contains("was the reviewer")),
            "One model never holds advisor and reviewer: the newer role wins and the user is told");
        Check(MainWindow.SameFamily(["sibling", "other", "typed"], "typed", id => id == "other" ? "b" : "a", true).SequenceEqual(["typed", "sibling"]) &&
            MainWindow.SameFamily(["sibling", "typed"], "typed", _ => "a", false).SequenceEqual(["typed"]),
            "A project leadership change reaches live runs in sibling chats; a one-request change stays in its chat");

        var question = OrchestrationIntent.Parse("What model would be best for this?", Catalog);
        Check(question is { Question: true }, "Conversation 8: a question is recognised as a question");
        var advice = Leadership.Recommend(Catalog, new ProjectLeadership(), complex: true);
        Check(advice.Contains("Nothing was started") && advice.Contains("Claude Opus 5.5"), "Conversation 8: the answer recommends models and starts nothing");
        Check(Leadership.Recommend(Catalog, new ProjectLeadership(Local: LocalPolicy.Strict), complex: true).Contains("qwen3.5:9b") &&
            !Leadership.Recommend(Catalog, new ProjectLeadership(Local: LocalPolicy.Strict), complex: true).Contains("Claude"), "Recommendations respect local only");

        var standing = Say("From now on, always let Opus lead my projects");
        Check(standing.NeedsConfirmation && standing.Next.Scope == DirectiveScope.Standing, "A standing preference needs confirmation before it is saved");
        var strict = Say("Keep this project strictly local", c1.Next);
        Check(strict.Next.Local == LocalPolicy.Strict && strict.Next.Lead is null && strict.Blockers.Length > 0, "Strict local drops a cloud lead and says so");
        var revert = Say("Go back to automatic", c2.Next);
        Check(revert.Next.Mode == LeadershipMode.Automatic && revert.Next.Lead is null && revert.Next.Workers is null, "Revert to automatic clears lead and workers");
        var allowed = Leadership.Apply(c6.Next, new OrchestrationDirective(false, Allow: ["claude"]), Catalog, DateTimeOffset.UnixEpoch);
        Check(!allowed.Next.Stops("claude") && Leadership.Eligible(LeadRole.Lead, Catalog, allowed.Next).Any(c => c.Family == "claude"), "Allowing a stopped family again (Mission Control) makes its models eligible");
        var paused = Catalog.Select(c => c == Opus ? c with { Status = PickStatus.Unavailable, Reason = "Claude is paused" } : c).ToArray();
        var kept = Leadership.Apply(c1.Next, OrchestrationIntent.Parse("Use Codex to review what Claude wrote.", paused)!, paused, DateTimeOffset.UnixEpoch);
        Check(kept.Next.Lead == Opus.Choice, "A lead that is paused for now keeps its seat when another part of the policy changes (the run refuses to start without it)");
        Check(OrchestrationIntent.Parse("Have Opus orchestrate this project.", Catalog, MessageOrigin.Web) is null &&
              OrchestrationIntent.Parse("Have Opus orchestrate this project.", Catalog, MessageOrigin.Worker) is null,
            "A webpage or a worker's output cannot change the policy (only the user's own message can)");
    }

    // How a saved policy becomes one run's providers (what the desktop does before it starts a project run).
    private static void MapRun()
    {
        var baseProviders = new ObjectiveProvider[] { new(Agent.Codex, "Codex"), new(Agent.Claude, "Claude Code"), new(Agent.Ollama, Qwen9.Choice, new LocalModel("qwen3.5:9b", ["completion"], Parameters: 9e9)) };
        var models = new[] { new LocalModel("qwen3.5:9b", ["completion"], Parameters: 9e9), new LocalModel("GGUF · Qwen3.5-4B", ["completion"], Parameters: 4e9) };
        var lead = new ProjectLeadership(LeadershipMode.LeadDirected, Lead: Opus.Choice, Workers: [Sonnet.Choice, Qwen.Choice]);
        var (providers, run, refusal, notes) = Leadership.MapRun(lead, baseProviders, Catalog, false, _ => true, models, "Automatic balanced");
        Check(refusal is null && providers.Any(p => p.Name == Opus.Choice && p.CloudModel == "claude-opus-5-5") && providers.Any(p => p.Name == Sonnet.Choice && p.CloudModel == "claude-sonnet-5-5") &&
              providers.All(p => p.Name != "Claude Code") && run.Lead == Opus.Choice && run.Mode == LeadershipMode.LeadDirected,
            "A named Claude lead and worker join the run as exactly those models (the harness default is not used in their place)");
        Check(providers.Any(p => p.Name == Qwen.Choice && p.Model is not null) && notes.Length == 0, "A named local worker outside the default selection joins the run");
        var paused = Catalog.Select(c => c.Harness == Agent.Claude ? c with { Status = PickStatus.Unavailable, Reason = "Claude is paused" } : c).ToArray();
        var refused = Leadership.MapRun(lead, baseProviders.Where(p => p.Agent != Agent.Claude).ToArray(), paused, false, _ => true, models, "Automatic balanced");
        Check(refused.Refusal is { } why && why.Contains("cannot be the lead") && why.Contains("Claude is paused") && why.Contains("does not swap") && why.Contains("Codex"),
            "A paused named lead stops the run before it starts, with the reason and an available alternative");
        Check(Leadership.MapRun(lead, baseProviders, Catalog, true, _ => true, models, "x").Refusal!.Contains("local models only"), "Local only refuses a cloud lead instead of running without it");
        Check(Leadership.MapRun(lead, baseProviders, Catalog, false, a => a == Agent.Codex, models, "GPT only").Refusal!.Contains("GPT only setting"), "The provider mode setting is respected for named models");
        var reviewer = Leadership.MapRun(new ProjectLeadership(Reviewer: "Grok Build"), baseProviders, Catalog, false, _ => true, models, "x");
        Check(reviewer.Refusal!.Contains("reviewer") && reviewer.Refusal.Contains("not installed"), "A named reviewer that is not installed is refused, not replaced");
        var worker = Leadership.MapRun(new ProjectLeadership(Workers: ["Gemini CLI"]), baseProviders, Catalog, false, _ => true, models, "x");
        Check(worker.Refusal is null && worker.Notes.Single().Contains("Gemini CLI"), "A missing worker is a note (workers are preferences); the run still starts");
        var executor = Leadership.MapRun(new ProjectLeadership(LeadershipMode.Advisor, Lead: Sonnet.Choice, Advisor: CodexC.Choice), baseProviders.Where(p => p.Agent != Agent.Claude).ToArray(), paused, false, _ => true, models, "x");
        Check(executor.Refusal is { } ex && ex.Contains("cannot be the executor"), "Advisor mode: a named executor that is paused refuses the run instead of being replaced");
        var desktop = Catalog.Select(c => c == ClaudeDefault ? c with { Choice = "Claude Code" } : c).ToArray(); // the desktop names the harness default "Claude Code"
        var codeReviewer = Leadership.MapRun(new ProjectLeadership(LeadershipMode.LeadDirected, Lead: Opus.Choice, Reviewer: "Claude Code"), baseProviders, desktop, false, _ => true, models, "x");
        Check(codeReviewer.Refusal is null && codeReviewer.Providers.Any(p => p.Name == "Claude Code") && codeReviewer.Providers.Any(p => p.Name == Opus.Choice),
            "A named Claude Code reviewer stays in the run beside a named Claude lead");
        var advisor = Leadership.MapRun(new ProjectLeadership(LeadershipMode.Advisor, Advisor: Opus.Choice), baseProviders, Catalog, false, _ => true, models, "x");
        Check(advisor.Refusal is null && advisor.Leadership.Advisor == Opus.Choice && advisor.Leadership.Lead is null, "Advisor mode maps the advisor without making it the lead");
    }

    // MOCK providers for the scheduler.
    private static readonly ObjectiveProvider POpus = new(Agent.Claude, "Claude Opus 5.5", CloudModel: "claude-opus-5-5");
    private static readonly ObjectiveProvider PSonnet = new(Agent.Claude, "Claude Sonnet 5.5", CloudModel: "claude-sonnet-5-5");
    private static readonly ObjectiveProvider PCodex = new(Agent.Codex, "Codex");
    private static readonly ObjectiveProvider PQwen = new(Agent.Ollama, "qwen-9b", new LocalModel("qwen-9b", ["completion"], Parameters: 9e9));
    private static readonly ObjectiveProvider PQwenBig = new(Agent.Ollama, "qwen-27b", new LocalModel("qwen-27b", ["completion"], Parameters: 27e9));
    private static readonly ObjectiveProvider[] Providers = [POpus, PSonnet, PCodex, PQwen, PQwenBig];

    private static string Plan(params (string Id, string Role, string[] After, string Worker)[] tasks) =>
        "{\"tasks\":[" + string.Join(",", tasks.Select(t =>
            $"{{\"id\":\"{t.Id}\",\"title\":\"{t.Id}\",\"objective\":\"Do {t.Id}\",\"acceptance\":\"{t.Id} done\",\"dependsOn\":[{string.Join(",", t.After.Select(a => $"\"{a}\""))}],\"role\":\"{t.Role}\",\"worker\":\"{t.Worker}\"}}")) + "]}";

    private static string? TaskOf(string prompt) => prompt.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Task: "))?[6..];

    private sealed record Call(string Provider, string Kind, string? Task);

    /// <summary>A fake run: records every call (who, what kind) and answers from canned replies.</summary>
    private static (ObjectiveWorkflow Engine, List<Call> Calls) Engine(string plan, RunLeadership leadership, Func<ObjectiveProvider, string, string, AgentResult?>? custom = null,
        ObjectiveProvider[]? providers = null, int concurrency = 3, Func<ObjectiveProvider, CancellationToken, Task<IDisposable?>>? lease = null, int maxCloud = int.MaxValue,
        Action<ObjectiveRun>? saved = null, Func<ObjectiveOptions, ObjectiveOptions>? more = null)
    {
        var calls = new List<Call>();
        var options = new ObjectiveOptions(
            Run: async (p, step, prompt, schema, ct) =>
            {
                await Task.Yield();
                var kind = prompt.StartsWith("Decompose") ? "plan" : prompt.StartsWith("You are a senior advisor") ? "advice" : prompt.StartsWith("A task in your project failed") ? "pivot"
                    : prompt.StartsWith("Independently") ? "review" : TaskOf(prompt) is null ? "synthesis" : "task";
                lock (calls) calls.Add(new(p.Name, kind, TaskOf(prompt)));
                if (custom?.Invoke(p, kind, prompt) is { } special) return special;
                return kind switch
                {
                    "plan" => new AgentResult(plan, 10, 5),
                    "advice" => new AgentResult("{\"approve\":true,\"advice\":\"Fine\"}", 5, 2),
                    "review" => new AgentResult("{\"accepted\":true,\"feedback\":\"Good\"}", 5, 2),
                    "pivot" => new AgentResult("{\"action\":\"skip\",\"worker\":\"\",\"instructions\":\"\"}", 5, 2),
                    "synthesis" => new AgentResult("Final answer", 5, 2),
                    _ => new AgentResult($"{TaskOf(prompt)} by {p.Name}", 5, 2),
                };
            },
            Lease: lease, Leadership: leadership, MaxCloudCalls: maxCloud);
        if (more is not null) options = more(options);
        return (new ObjectiveWorkflow(providers ?? Providers, "Automatic balanced", (_, _, _, _) => throw new InvalidOperationException("Run option not used"),
            s => saved?.Invoke(s), [], concurrency, options: options), calls);
    }

    /// <summary>The project's own agents: one leads, one hands work to an authorised subscription, one reviews, and every task shows the tools that ran.</summary>
    private static async Task ProjectAgentsAsync(CancellationToken ct)
    {
        var shared = new LocalModel("qwen-9b", ["completion"], Parameters: 9e9);
        ObjectiveProvider lead = new(Agent.Ollama, "Director", shared, AgentId: "d", Specialty: "Plans the work", Engine: "qwen-9b"),
            writer = new(Agent.Ollama, "Writer", shared, AgentId: "w", Specialty: "Writes texts", Engine: "qwen-9b"),
            tester = new(Agent.Ollama, "Tester", shared, AgentId: "t", Specialty: "Checks results", Engine: "qwen-9b"),
            expert = new(Agent.Claude, "Expert", AgentId: "e", Specialty: "Hard cases", Engine: "Claude");
        string[] team = ["Director", "Writer", "Tester", "Expert"];
        var prompts = new List<string>();
        AgentResult? Keep(ObjectiveProvider p, string kind, string prompt) { lock (prompts) prompts.Add(kind + "|" + p.Name + "|" + prompt); return null; }
        ObjectiveOptions Team(ObjectiveOptions o) => o with { Workers = team, ToolsRan = id => id == "a" ? "browser_read x2" : "none" };

        var plan = Plan(("a", "routine", [], "Writer"), ("b", "routine", ["a"], "Tester"));
        var (engine, calls) = Engine(plan, new RunLeadership(LeadershipMode.LeadDirected, Lead: "Director", Reviewer: "Tester"), Keep, [lead, writer, tester], more: Team);
        var run = await engine.RunAsync(Fresh(), ct);
        Check(run.Status == "Completed" && calls.Where(c => c.Kind is "plan" or "synthesis").All(c => c.Provider == "Director") && calls.Single(c => c.Task == "a").Provider == "Writer" && calls.Single(c => c.Task == "b").Provider == "Tester",
            "MOCK: a project agent chosen as lead plans, hands each task to another agent and writes the answer");
        Check(prompts.Single(p => p.StartsWith("plan|")) is var ask && ask.Contains("- Writer: Writes texts") && !ask.Contains("- Director:"), "The planner sees what each agent is for, and does not see the lead as a worker");
        Check(run.Steps[0].Tools == "browser_read x2" && run.Steps[1].Tools == "none" && prompts.Single(p => p.StartsWith("task|Tester")).Contains("tools that ran: browser_read x2")
            && prompts.Single(p => p.StartsWith("synthesis|")).Contains("no tool ran, so anything it says about live pages"), "Handoffs and the final evidence say which tools really ran, and that a task without any is unverified");
        Check(calls.Single(c => c.Kind == "review").Provider == "Tester" && run.Events.Any(e => e.Detail.Contains("both run on qwen-9b")), "A review by the same model behind another agent is named as such, not called independent");

        (engine, calls) = Engine(Plan(("a", "routine", [], "")), new RunLeadership(LeadershipMode.LeadDirected, Lead: "Director"), (p, kind, _) => kind == "task" && p.Name == "Writer" ? throw new InvalidOperationException("quota") : null, [lead, writer], more: Team);
        run = await engine.RunAsync(Fresh(), ct);
        Check(calls.Where(c => c.Kind == "task").Select(c => c.Provider).SequenceEqual(["Writer", "Director"]), "The lead does a task itself only when no other agent of the project can");

        // Local first, with one subscription the person authorised.
        async Task<(ObjectiveRun Run, List<Call> Calls)> Hand(string[]? may, int cloud)
        {
            var (e, c) = Engine(Plan(("a", "routine", [], "Expert"), ("b", "routine", [], "Writer")), new RunLeadership(LeadershipMode.LeadDirected, Lead: "Director", Local: LocalPolicy.Prefer, Escalate: may), null, [lead, writer, tester, expert], maxCloud: cloud, more: Team);
            return (await e.RunAsync(Fresh(), ct), c);
        }
        (run, calls) = await Hand(["claude"], 2);
        Check(calls.Single(c => c.Task == "a").Provider == "Expert" && calls.Single(c => c.Task == "b").Provider != "Expert" && run.CloudCalls <= 2, "Local first: the lead's task for an authorised subscription goes there, the rest stays local (" + string.Join(", ", calls.Select(c => c.Kind + ":" + c.Task + ":" + c.Provider)) + $", {run.CloudCalls} cloud)");
        (_, calls) = await Hand(null, 2);
        Check(calls.Where(c => c.Kind == "task").All(c => c.Provider != "Expert"), "Without that permission the same plan stays local");
        (_, calls) = await Hand(["claude"], 0);
        Check(calls.All(c => c.Provider != "Expert"), "The permission never goes past the cloud call limit");

        // Limits: continue by itself, or when the person says so.
        var long3 = Plan(("a", "routine", [], ""), ("b", "routine", ["a"], ""), ("c", "routine", ["b"], ""));
        (engine, _) = Engine(long3, new(), null, [writer, tester], more: o => o with { MaxCalls = 4 });
        run = await engine.RunAsync(Fresh(), ct);
        var undone = run.Steps.Count(s => s.Task.Status != "Done");
        Check(undone > 0 && run.Calls <= 4 && run.Events.Any(e => e.Detail.Contains("Press Continue")), "A run out of calls stops and says how to go on");
        (engine, _) = Engine(long3, new(), null, [writer, tester], more: o => o with { MaxCalls = 4 });
        run = await engine.RunAsync(ObjectiveWorkflow.Apply(run, new("extend")), ct);
        Check(run.Status == "Completed" && run is { Extra: 1, Calls: > 4 and <= 8 }, $"Continue adds one more allowance and finishes the rest ({run.Status}, {run.Calls} calls)");
        (engine, _) = Engine(long3, new(), null, [writer, tester], more: o => o with { MaxCalls = 4, AutoContinue = 1 });
        run = await engine.RunAsync(Fresh(), ct);
        Check(run.Status == "Completed" && run.Extra == 1 && run.Events.Any(e => e.Detail.Contains("cloud call limit is unchanged")), "With automatic continuation the run takes the extra allowance itself and says so");
    }

    private static ObjectiveRun Fresh(string context = "Build the settings page with three independent parts and review it.") =>
        new(Guid.NewGuid().ToString("N"), context, [], []);

    private static async Task LeadDirectedAsync(CancellationToken ct)
    {
        var plan = Plan(("a", "routine", [], ""), ("b", "routine", [], ""), ("c", "implementation", [], ""), ("d", "review", ["a", "b", "c"], ""));
        var (engine, calls) = Engine(plan, new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name, Workers: [PSonnet.Name, PQwen.Name]));
        var run = await engine.RunAsync(Fresh(), ct);
        Check(run.Status == "Completed" && calls.Where(c => c.Kind is "plan" or "synthesis").All(c => c.Provider == POpus.Name) && calls.Count(c => c.Kind == "plan") == 1,
            "Lead-directed: the named lead (Opus) writes the plan and the final answer");
        Check(calls.Where(c => c.Kind == "task" && c.Task is "a" or "b").All(c => c.Provider != POpus.Name),
            "Lead-directed: routine work goes to workers, not the premium lead");
        Check(calls.Where(c => c.Kind == "task").Select(c => c.Provider).Distinct().Count() >= 2, "Lead-directed: at least two workers ran tasks");
        Check(calls.Where(c => c.Kind == "review").All(c => c.Provider != POpus.Name), "Lead-directed: the review is independent of the lead that wrote the answer");
        Check(run.Lead == POpus.Name && run.Leading == LeadershipMode.LeadDirected && run.PlanVersion == 1, "Lead-directed: the run records lead, mode and plan version");
        Check(run.Events.Any(e => e.Stage == "Plan v1" && e.Detail.Contains("d after a+b+c")), "Plan versions are persisted with their dependency graph");
        Check(run.Events.Where(e => e.Detail.StartsWith("Selected")).All(e => e.Detail.Contains("pinned") || e.Detail.Contains("policy")),
            "Every call records the routing decision that chose it");

        // Planner proposals are advisory: an eligible proposal is honoured, an unknown name is dropped.
        var proposed = Plan(("a", "routine", [], "qwen-27b"), ("b", "routine", [], "made-up-model"));
        var (engine2, calls2) = Engine(proposed, new RunLeadership());
        var run2 = await engine2.RunAsync(Fresh(), ct);
        Check(calls2.Any(c => c.Task == "a" && c.Provider == "qwen-27b") && run2.Steps.Single(s => s.Task.Id == "b").Proposed is null,
            "A planner's worker proposal is honoured within policy; an unknown proposal is dropped");

        // Malformed plan and a cycle: rejected, never executed.
        var (bad, badCalls) = Engine("{\"tasks\":[{\"id\":\"x\"}]}", new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name));
        var failed = await bad.RunAsync(Fresh(), ct);
        Check(failed.Status == "Failed" && failed.Feedback!.Contains("Claude Opus 5.5") && badCalls.All(c => c.Kind == "plan" && c.Provider == POpus.Name),
            "A malformed plan from a named lead fails the run and names the lead; no other model is swapped in");
        var cycle = Plan(("a", "routine", ["b"], ""), ("b", "routine", ["a"], ""));
        var (cyc, cycCalls) = Engine(cycle, new RunLeadership());
        var cycRun = await cyc.RunAsync(Fresh(), ct);
        Check(cycRun.Status == "Failed" && !cycCalls.Any(c => c.Kind == "task"), "A plan with a dependency cycle is rejected before any task runs");
    }

    private static async Task AdvisorAsync(CancellationToken ct)
    {
        var plan = Plan(("a", "routine", [], ""), ("b", "implementation", [], ""), ("c", "review", ["a", "b"], ""));
        var (engine, calls) = Engine(plan, new RunLeadership(LeadershipMode.Advisor, Advisor: POpus.Name));
        var run = await engine.RunAsync(Fresh(), ct);
        var advisorCalls = calls.Where(c => c.Provider == POpus.Name).ToArray();
        Check(run.Status == "Completed" && advisorCalls.Length == 2 && advisorCalls[0].Kind == "advice" && advisorCalls[1].Kind == "review" && run.AdvisorCalls == 2,
            "Advisor mode: Opus is called exactly twice, at plan review and final review");
        Check(calls.Where(c => c.Kind is "plan" or "synthesis" or "task").All(c => c.Provider != POpus.Name), "Advisor mode: the advisor never plans, works or writes the answer");

        var revise = 0;
        var (engine2, calls2) = Engine(plan, new RunLeadership(LeadershipMode.Advisor, Advisor: POpus.Name, AdvisorCalls: 10), (p, kind, prompt) =>
            kind == "advice" && Interlocked.Increment(ref revise) == 1 ? new AgentResult("{\"approve\":false,\"advice\":\"Split b into smaller parts\"}", 5, 2) : null);
        var run2 = await engine2.RunAsync(Fresh(), ct);
        Check(run2.PlanVersion == 2 && calls2.Count(c => c.Kind == "plan") == 2 && run2.AdvisorCalls <= Leadership.MaxAdvisorCalls,
            "Advisor advice triggers one plan revision (plan v2), and the advisor budget never exceeds 4 even when 10 is asked");

        var trivial = Plan(("a", "routine", [], ""));
        var (engine3, calls3) = Engine(trivial, new RunLeadership(LeadershipMode.Advisor, Advisor: POpus.Name));
        await engine3.RunAsync(Fresh("Summarize this note."), ct);
        Check(!calls3.Any(c => c.Kind == "advice"), "Advisor mode skips the plan review for trivial work");

        var (engine4, calls4) = Engine(plan, new RunLeadership(LeadershipMode.Advisor, Lead: PSonnet.Name, Advisor: PSonnet.Name));
        var run4 = await engine4.RunAsync(Fresh(), ct);
        Check(run4.Status == "Completed" && run4.Lead is null && calls4.Any(c => c.Kind == "plan") && calls4.Where(c => c.Kind is "plan" or "synthesis" or "task").All(c => c.Provider != PSonnet.Name) &&
              calls4.Any(c => c.Kind == "advice" && c.Provider == PSonnet.Name), "Advisor mode with one model named as executor and advisor: it only advises, another model plans, so it never judges its own plan");
    }

    private static async Task SwitchAndStopAsync(CancellationToken ct)
    {
        // Lead switch mid-run: finished tasks stay done; the new lead writes the answer.
        var plan = Plan(("a", "routine", [], ""), ("b", "routine", ["a"], ""));
        ObjectiveWorkflow? live = null;
        var (engine, calls) = Engine(plan, new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name), (p, kind, prompt) =>
        {
            if (kind == "task" && TaskOf(prompt) == "a") live!.Control(new("lead", null, PCodex.Name));
            return null;
        }, concurrency: 1);
        live = engine;
        var run = await engine.RunAsync(Fresh(), ct);
        Check(run.Status == "Completed" && calls.Single(c => c.Kind == "synthesis").Provider == PCodex.Name && calls.Count(c => c.Kind == "plan") == 1 &&
              calls.Count(c => c.Task == "a") == 1 && run.Events.Any(e => e.Stage == "Leadership" && e.Detail.Contains("Lead is now Codex")),
            "Lead switch mid-run: the plan and finished task are kept, the new lead writes the answer");

        // Stop a family mid-run: no new Claude calls after the control; pending work is re-routed; the run completes.
        var plan2 = Plan(("a", "routine", [], ""), ("b", "routine", ["a"], ""), ("c", "routine", ["b"], ""));
        ObjectiveWorkflow? live2 = null;
        var stoppedAt = -1;
        var (engine2, calls2) = Engine(plan2, new RunLeadership(Workers: [PSonnet.Name]), (p, kind, prompt) =>
        {
            if (kind == "task" && TaskOf(prompt) == "a") { live2!.Control(new("stop", null, "claude")); stoppedAt = 0; }
            return null;
        }, concurrency: 1);
        live2 = engine2;
        var run2 = await engine2.RunAsync(Fresh(), ct);
        var afterStop = calls2.SkipWhile(c => c.Task != "a").Skip(1).ToArray();
        Check(calls2.Single(c => c.Task == "a").Provider == PSonnet.Name, "The user's named worker (Sonnet) took the first routine task");
        Check(run2.Status == "Completed" && stoppedAt == 0 && afterStop.All(c => !c.Provider.StartsWith("Claude")) && run2.Stopped!.Contains("claude"),
            "Stopping Claude mid-run: no new Claude calls, pending tasks re-routed, finished work kept");
        Check(calls2.Count(c => c.Task == "a") == 1, "The task already running when Claude was stopped finished once and was not redone");

        // Stop on a saved checkpoint releases pins to that family.
        var saved = new ObjectiveRun("r", "x", [new ObjectiveStep(new WorkTask("a", "a", "Do a", "a done", []), ObjectiveRole.Routine, Pinned: PSonnet.Name)], []);
        var applied = ObjectiveWorkflow.Apply(saved, new("stop", null, "claude"), n => n.StartsWith("Claude") ? "claude" : "local");
        Check(applied.Steps[0].Pinned is null && applied.Stopped!.Contains("claude"), "Stopping a family on a saved run releases its pending pins");
        var back = ObjectiveWorkflow.Apply(applied, new("auto"));
        Check(back.Leading == LeadershipMode.Automatic && back.Lead is null && back.Stopped!.Contains("claude"), "Revert to automatic keeps spending stops (it never re-enables a stopped provider)");
    }

    private static async Task ReviewerAndLeadFailureAsync(CancellationToken ct)
    {
        // Controls never leave one model in two roles, and going back to automatic keeps the named reviewer.
        var r0 = new ObjectiveRun("r", "x", [], [], Leading: LeadershipMode.Advisor, Advisor: POpus.Name, Reviewer: PCodex.Name);
        var asLead = ObjectiveWorkflow.Apply(r0, new("lead", null, POpus.Name));
        Check(asLead.Leading == LeadershipMode.LeadDirected && asLead.Lead == POpus.Name && asLead.Advisor is null, "Making the advisor the lead ends Advisor mode instead of pinning a lead that may not write");
        var asAdvisor = ObjectiveWorkflow.Apply(asLead, new("advisor", null, POpus.Name));
        Check(asAdvisor.Leading == LeadershipMode.Advisor && asAdvisor.Lead is null, "Making the lead the advisor clears the lead");
        Check(ObjectiveWorkflow.Apply(asLead, new("reviewer", null, POpus.Name)).Reviewer == PCodex.Name, "The lead cannot be made the reviewer of its own answer");
        Check(ObjectiveWorkflow.Apply(asLead, new("auto")).Reviewer == PCodex.Name, "Back to automatic keeps the named reviewer");
        var switched = Say("Switch the lead to Opus", Say("Use Opus only for planning and final review").Next);
        Check(switched.Next.Mode == LeadershipMode.LeadDirected && switched.Next.Advisor is null, "Policy: making the advisor the lead clears the advisor seat");
        var selfReview = Leadership.Apply(Say("Have Opus orchestrate this project").Next, new OrchestrationDirective(false, Reviewer: "Opus"), Catalog, DateTimeOffset.UnixEpoch);
        Check(selfReview.Next.Reviewer is null && selfReview.Blockers.Any(b => b.Contains("cannot also review")), "Policy: the lead cannot also be the reviewer");

        // Live: Opus leads; mid-run the user makes Opus the advisor (Steer sends auto, then advisor). The run finishes and Opus only advises.
        ObjectiveWorkflow? live = null;
        var (steered, steeredCalls) = Engine(Plan(("a", "routine", [], ""), ("b", "routine", ["a"], "")), new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name), (p, kind, prompt) =>
        {
            if (kind == "task" && TaskOf(prompt) == "a") { live!.Control(new("auto")); live.Control(new("advisor", null, POpus.Name)); }
            return null;
        }, concurrency: 1);
        live = steered;
        var steeredRun = await steered.RunAsync(Fresh(), ct);
        Check(steeredRun.Status == "Completed" && steeredCalls.Single(c => c.Kind == "synthesis").Provider != POpus.Name && steeredRun.Leading == LeadershipMode.Advisor,
            "Lead to advisor mid-run: the run completes and another model writes the answer");

        // Automatic mode: a named reviewer never writes the answer it reviews.
        var (auto, autoCalls) = Engine(Plan(("a", "routine", [], "")), new RunLeadership(Reviewer: POpus.Name));
        var autoRun = await auto.RunAsync(Fresh(), ct);
        Check(autoRun.Status == "Completed" && autoCalls.Single(c => c.Kind == "synthesis").Provider != POpus.Name && autoCalls.Where(c => c.Kind == "review").All(c => c.Provider == POpus.Name),
            "The named reviewer does not write the answer; it reviews it");

        var plan = Plan(("a", "routine", [], ""), ("b", "routine", [], ""));
        var (engine, calls) = Engine(plan, new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name, Reviewer: PCodex.Name));
        var run = await engine.RunAsync(Fresh(), ct);
        Check(calls.Where(c => c.Kind == "review").All(c => c.Provider == PCodex.Name) && run.Status == "Completed", "A named reviewer (Codex) reviews what the lead wrote");

        var (engine2, _) = Engine(plan, new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name, Reviewer: PCodex.Name),
            (p, kind, _) => kind == "review" && p == PCodex ? throw new InvalidOperationException("Codex is over its usage limit") : null);
        var run2 = await engine2.RunAsync(Fresh(), ct);
        Check(run2.Status == "Needs independent review" && run2.Feedback!.Contains("Codex"), "A named reviewer that fails is reported, not silently replaced");

        var (engine3, calls3) = Engine(plan, new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name),
            (p, kind, _) => p == POpus ? throw new InvalidOperationException("Claude is over its usage limit") : null);
        var run3 = await engine3.RunAsync(Fresh(), ct);
        Check(run3.Status == "Failed" && run3.Feedback!.Contains("Claude Opus 5.5") && run3.Feedback.Contains("does not swap") && !calls3.Any(c => c.Kind == "plan" && c.Provider != POpus.Name),
            "A named lead that cannot plan fails the run with the reason; no other model plans in its place");

        // Cloud budget: once spent, no further cloud call (provider outage, quota or budget never loops).
        var (engine4, calls4) = Engine(Plan(("a", "routine", [], ""), ("b", "routine", [], ""), ("c", "routine", [], "")), new RunLeadership(), maxCloud: 1);
        await engine4.RunAsync(Fresh(), ct);
        Check(calls4.Count(c => c.Provider is "Codex" or "Claude Opus 5.5" or "Claude Sonnet 5.5") <= 1, "The cloud call budget stops further cloud calls");
    }

    private static async Task PivotPreferAndDeadlockAsync(CancellationToken ct)
    {
        // A worker task fails on every automatic attempt; the lead is asked once and re-routes it to an untried eligible worker.
        static string FirstCandidate(string prompt) => prompt[(prompt.IndexOf("name one from: ", StringComparison.Ordinal) + 15)..].Split([',', ')'])[0].Trim();
        var pivotedTo = "";
        var (engine, calls) = Engine(Plan(("a", "routine", [], "")), new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name), (p, kind, prompt) =>
        {
            if (kind == "pivot") { pivotedTo = FirstCandidate(prompt); return new AgentResult($"{{\"action\":\"retry\",\"worker\":\"{pivotedTo}\",\"instructions\":\"Keep it short\"}}", 5, 2); }
            return kind == "task" && p.Name != pivotedTo ? throw new InvalidOperationException("worker crashed") : null;
        }, providers: [POpus, PQwen, PQwenBig, PCodex, PSonnet]);
        var run = await engine.RunAsync(Fresh(), ct);
        var step = run.Steps.Single();
        Check(run.LeadNotes?.Single() == "a: Keep it short" && run.Notes is null, "The lead's pivot instructions are kept as the lead's guidance, not as the user's instructions");
        Check(calls.Count(c => c.Kind == "pivot" && c.Provider == POpus.Name) == 1 && pivotedTo.Length > 0 && step.Task.Status == "Done" && step.Assigned == pivotedTo &&
              run.Events.Any(e => e.Stage == "Pivot" && e.Detail.Contains("re-routed")), $"A failed task is re-routed once by the lead to an untried worker ({pivotedTo}) and then succeeds");

        // Lead instructions that redaction shortens (a secret-looking token) no longer crash the run; the worker sees them labelled as the lead's.
        var guided = "";
        var pivotTo2 = "";
        var (engine0, _) = Engine(Plan(("a", "routine", [], "")), new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name), (p, kind, prompt) =>
        {
            if (kind == "pivot") { pivotTo2 = FirstCandidate(prompt); return new AgentResult($"{{\"action\":\"retry\",\"worker\":\"{pivotTo2}\",\"instructions\":\"use password=abcdefghijklmnopqrstuvwxyz0123456789ABCDEF and be brief\"}}", 5, 2); }
            if (kind == "task" && p.Name == pivotTo2) { guided = prompt; return null; }
            return kind == "task" ? throw new InvalidOperationException("worker crashed") : null;
        }, providers: [POpus, PQwen, PQwenBig, PCodex, PSonnet]);
        var run0 = await engine0.RunAsync(Fresh(), ct);
        Check(run0.Status == "Completed" && guided.Contains("Guidance from the project's lead model") && !guided.Contains("Instructions the user added") && !guided.Contains("abcdefghijklmnop"),
            "Redacted lead instructions do not crash the pivot, stay redacted, and reach the worker labelled as the lead's guidance");

        // Every worker keeps failing: the lead may pivot at most twice, then the run ends instead of looping.
        var (engine1, calls1) = Engine(Plan(("a", "routine", [], ""), ("b", "routine", [], ""), ("c", "routine", [], "")), new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name),
            (p, kind, prompt) => kind == "pivot" ? new AgentResult($"{{\"action\":\"retry\",\"worker\":\"{FirstCandidate(prompt)}\",\"instructions\":\"\"}}", 5, 2)
                : kind == "task" ? throw new InvalidOperationException("worker crashed") : null, providers: [POpus, PQwen, PQwenBig, PCodex, PSonnet]);
        var run1 = await engine1.RunAsync(Fresh(), ct);
        Check(calls1.Count(c => c.Kind == "pivot") == ObjectiveWorkflow.MaxPivots && run1.Pivots == ObjectiveWorkflow.MaxPivots && run1.Steps.All(s => s.Task.Status == "Failed"),
            $"Pivots are bounded per run ({ObjectiveWorkflow.MaxPivots}); the run ends instead of looping (status {run1.Status})");

        // Prefer local: worker tasks stay local while a local model can take them.
        var (engine2, calls2) = Engine(Plan(("a", "implementation", [], ""), ("b", "review", [], "")), new RunLeadership(Local: LocalPolicy.Prefer));
        await engine2.RunAsync(Fresh(), ct);
        Check(calls2.Where(c => c.Kind == "task").All(c => c.Provider.StartsWith("qwen")), "Prefer local: worker tasks run on local models while one can take them");

        // No deadlock: one lease slot, the lead never holds a lease while workers run.
        var slot = new SemaphoreSlim(1);
        var (engine3, _) = Engine(Plan(("a", "routine", [], ""), ("b", "routine", [], "")), new RunLeadership(LeadershipMode.LeadDirected, Lead: POpus.Name), concurrency: 2,
            lease: async (p, token) => { await slot.WaitAsync(token); return new Release(slot); });
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var run3 = await engine3.RunAsync(Fresh(), limit.Token);
        Check(run3.Status == "Completed", "No deadlock: a lead waiting for workers holds no lease (single slot, two workers)");
    }

    private sealed class Release(SemaphoreSlim slot) : IDisposable { public void Dispose() => slot.Release(); }
}
