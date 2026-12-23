using System.IO;
using AgentDeck;

/// <summary>The project scheduler (ObjectiveWorkflow): several local models and cloud agents in one run, the resource lease,
/// live controls, duplicate tasks, partial results, manual approval and the cloud budget. No network: providers are fakes.</summary>
internal static class SchedulerChecks
{
    private static readonly ObjectiveProvider Small = new(Agent.Ollama, "qwen-9b", new LocalModel("qwen-9b", ["completion"], Parameters: 9e9));
    private static readonly ObjectiveProvider Big = new(Agent.Ollama, "qwen-27b", new LocalModel("qwen-27b", ["completion"], Parameters: 27e9));
    private static readonly ObjectiveProvider Codex = new(Agent.Codex, "Codex");
    private static readonly ObjectiveProvider Claude = new(Agent.Claude, "Claude Code");
    private static readonly ObjectiveProvider[] All = [Small, Big, Codex, Claude];

    private static string Plan(params (string Id, string Role, string[] After)[] tasks) =>
        "{\"tasks\":[" + string.Join(",", tasks.Select(t =>
            $"{{\"id\":\"{t.Id}\",\"title\":\"{t.Id}\",\"objective\":\"Do {t.Id}\",\"acceptance\":\"{t.Id} done\",\"dependsOn\":[{string.Join(",", t.After.Select(a => $"\"{a}\""))}],\"role\":\"{t.Role}\"}}")) + "]}";

    private static string? TaskOf(string prompt) =>
        prompt.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Task: "))?[6..];

    // Plan, synthesis and review answers shared by every fake; step answers come from the test.
    private static Func<ObjectiveProvider, ObjectiveStep?, string, object?, CancellationToken, Task<AgentResult>> Fake(string plan,
        Func<ObjectiveProvider, string, CancellationToken, Task<AgentResult>> step) => async (p, s, prompt, schema, ct) =>
    {
        if (prompt.StartsWith("Decompose")) return new AgentResult(plan, 10, 5);
        if (prompt.StartsWith("Independently")) return new AgentResult("{\"accepted\":true,\"feedback\":\"Good\"}", 10, 3);
        if (TaskOf(prompt) is null) return new AgentResult("Final answer", 10, 4);
        return await step(p, TaskOf(prompt)!, ct);
    };

    private static ObjectiveWorkflow Engine(ObjectiveOptions options, int concurrency = 4, ObjectiveProvider[]? providers = null) =>
        new(providers ?? All, "Automatic balanced", (_, _, _, _) => throw new InvalidOperationException("Run option not used"),
            _ => { }, [], concurrency, options: options);

    public static async Task RunAsync(CancellationToken ct)
    {
        await LeaseAndParallelAsync(ct);
        await ReplaceAndPinAsync(ct);
        await LiveControlsAsync(ct);
        await PlanShapeAsync(ct);
        await CallLimitAsync(ct);
    }

    // Two local models share one governor slot; cloud agents run beside them. Local work never overlaps, cloud work does.
    private static async Task LeaseAndParallelAsync(CancellationToken ct)
    {
        var plan = Plan(("a", "routine", []), ("b", "routine", []), ("c", "implementation", []), ("d", "review", []), ("e", "review", ["a", "b", "c", "d"]));
        var localSlot = new SemaphoreSlim(1);
        int local = 0, localPeak = 0, total = 0, totalPeak = 0, leases = 0;
        var observed = new List<string>();
        var options = new ObjectiveOptions(
            Run: Fake(plan, async (p, task, token) =>
            {
                var now = Interlocked.Increment(ref total);
                var mine = p.Model is null ? 0 : Interlocked.Increment(ref local);
                lock (observed) { totalPeak = Math.Max(totalPeak, now); localPeak = Math.Max(localPeak, mine); }
                try { await Task.Delay(60, token); return new AgentResult($"{task} by {p.Name}", 10, 5); }
                finally { Interlocked.Decrement(ref total); if (p.Model is not null) Interlocked.Decrement(ref local); }
            }),
            Lease: async (p, token) =>
            {
                if (p.Model is null) return null;
                await localSlot.WaitAsync(token);
                Interlocked.Increment(ref leases);
                return new Release(() => localSlot.Release());
            },
            Observed: (p, step, error, ms, tokens) => { lock (observed) observed.Add($"{step.Task.Id}:{p.Name}:{error is null}"); });
        var run = await Engine(options).RunAsync(new ObjectiveRun("lease", "Five steps.", [], []), ct);
        Check(run.Status == "Completed" && run.Steps.All(s => s.Task.Status == "Done"), "A five-task swarm with two local models and two cloud agents completes");
        Check(localPeak == 1 && leases >= 2, $"The resource lease keeps local inference to one at a time (peak {localPeak}, {leases} leases)");
        Check(totalPeak >= 2, $"Independent tasks run at the same time across agents (peak {totalPeak})");
        Check(run.Steps.Select(s => s.Assigned).Distinct().Count() >= 2 && run.Steps.All(s => s.Started is not null && s.Finished >= s.Started),
            "Work spreads across providers and each task records when it ran");
        Check(observed.Count == 5 && observed.All(o => o.EndsWith(":True")), "Every finished task reports its outcome for routing history");
        Check(run.Steps.First(s => s.Task.Id == "e").Task.Result!.Contains("by"), "The dependent task waited for all four prerequisites");
    }

    // A task that uses tools may need far longer than a text answer, so it can bring its own time limit.
    private static async Task CallLimitAsync(CancellationToken ct)
    {
        var options = new ObjectiveOptions(
            Run: Fake(Plan(("download", "routine", []), ("text", "routine", [])), async (_, task, token) => { await Task.Delay(900, token); return new AgentResult(task, 10, 5); }),
            Limit: (_, step) => step?.Task.Id == "download" ? TimeSpan.FromSeconds(30) : null);
        var run = await new ObjectiveWorkflow(All, "Automatic balanced", (_, _, _, _) => throw new InvalidOperationException(), _ => { }, [], 4, TimeSpan.FromMilliseconds(300), options: options)
            .RunAsync(new ObjectiveRun("limit", "Two steps.", [], []), ct);
        Check(run.Steps.First(s => s.Task.Id == "download").Task.Status == "Done" && run.Steps.First(s => s.Task.Id == "text").Task.Status == "Failed",
            "A task with its own time limit outlives the default one, and other tasks still time out");
    }

    // A model that cannot do the work is replaced; routing history can rule a provider out; the user's pick wins anyway.
    private static async Task ReplaceAndPinAsync(CancellationToken ct)
    {
        var plan = Plan(("fix", "implementation", []));
        var calls = new List<string>();
        var options = new ObjectiveOptions(
            Run: Fake(plan, (p, task, _) =>
            {
                lock (calls) calls.Add(p.Name);
                return p.Name == "Codex" ? throw new InvalidOperationException("Codex does not have the tool this task needs.")
                    : Task.FromResult(new AgentResult("fixed by " + p.Name, 10, 5));
            }),
            Bias: (p, role) => p.Name == "Claude Code" ? double.NegativeInfinity : 0);
        var run = await Engine(options).RunAsync(new ObjectiveRun("replace", "Fix it.", [], []), ct);
        var fix = run.Steps.Single();
        Check(run.Status == "Completed" && calls.First() == "Codex" && fix.Assigned != "Codex" && fix.TriedNames!.Contains("Codex"),
            $"A failing agent is replaced automatically ({string.Join(" then ", calls)})");
        Check(!calls.Contains("Claude Code"), "An executor ruled out by routing history is not picked");

        calls.Clear();
        var planned = await Engine(options with { Manual = true }).RunAsync(new ObjectiveRun("pin", "Fix it.", [], []), ct);
        Check(planned.Status == "Awaiting approval" && calls.Count == 0 && planned.Steps.Length == 1, "Manual mode stops after planning with no task started");
        var pinned = ObjectiveWorkflow.Apply(ObjectiveWorkflow.Apply(planned, new("reassign", "fix", "Claude Code")), new("approve"));
        var done = await Engine(options with { Manual = true }).RunAsync(pinned, ct);
        Check(done.Status == "Completed" && done.Steps.Single().Assigned == "Claude Code" && calls.SequenceEqual(["Claude Code"]),
            "The user's reassignment overrides routing, even for a provider history ruled out");

        calls.Clear();
        var local = await Engine(options with { MaxCloudCalls = 0, Bias = null }).RunAsync(new ObjectiveRun("budget", "Fix it.", [], []), ct);
        Check(local.Status == "Completed" && calls.All(c => c.StartsWith("qwen")) && local.CloudCalls == 0, $"A cloud budget of zero keeps every call on local models ({local.Status}, {string.Join(",", calls)}, cloud {local.CloudCalls}, {local.Feedback})");
    }

    // Cancel a running task, watch its dependent block and the run finish as Partial, then retry it to completion.
    private static async Task LiveControlsAsync(CancellationToken ct)
    {
        var plan = Plan(("slow", "routine", []), ("quick", "review", []), ("after", "review", ["slow"]), ("last", "review", ["quick"]));
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var noteSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var quickGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var block = true;
        ObjectiveWorkflow? engine = null;
        var options = new ObjectiveOptions(Run: async (p, s, prompt, schema, token) =>
        {
            if (prompt.StartsWith("Decompose")) return new AgentResult(plan, 10, 5);
            if (prompt.StartsWith("Independently")) return new AgentResult("{\"accepted\":true,\"feedback\":\"Good\"}", 10, 3);
            switch (TaskOf(prompt))
            {
                case null: return new AgentResult("Final answer", 10, 4);
                case "slow" when block:
                    slowStarted.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    break;
                case "quick":
                    await quickGate.Task.WaitAsync(token);
                    break;
                case "last":
                    noteSeen.TrySetResult(prompt.Contains("Mention the release date"));
                    break;
            }
            return new AgentResult(TaskOf(prompt) + " done", 10, 5);
        });
        engine = Engine(options);
        var running = engine.RunAsync(new ObjectiveRun("live", "Four steps.", [], []), ct);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        engine.Control(new("note", Value: "Mention the release date"));
        engine.Control(new("cancel", "slow"));
        await Task.Delay(100, ct); // let the engine apply the note before "quick" frees "last"
        quickGate.TrySetResult();
        var partial = await running.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Check(Status(partial, "slow", "Cancelled") && Status(partial, "after", "Blocked") && Status(partial, "last", "Done") && partial.Status == "Partial",
            $"Cancelling a running task blocks only its dependents; the rest finish and the run is Partial ({partial.Status})");
        Check(await noteSeen.Task.WaitAsync(TimeSpan.FromSeconds(1), ct), "An instruction added mid-run reaches the tasks that start after it");
        Check(partial.Answer == "Final answer", "A partial run still produces a verified result from the finished tasks");

        block = false;
        var retried = ObjectiveWorkflow.Apply(partial, new("retry", "slow"));
        Check(Status(retried, "slow", "Pending") && Status(retried, "after", "Pending") && retried.Answer is null, "Retry reopens the task and unblocks what waited on it");
        var finished = await Engine(options).RunAsync(retried, ct);
        Check(finished.Status == "Completed" && finished.Steps.All(s => s.Task.Status == "Done") &&
            finished.Steps.Single(s => s.Task.Id == "quick").Attempts == 1, "The retried run completes without redoing finished tasks");
    }

    private static async Task PlanShapeAsync(CancellationToken ct)
    {
        var duplicate = """
            {"tasks":[
              {"id":"scan","title":"Scan code","objective":"Scan the code for X.","acceptance":"List","dependsOn":[],"role":"routine"},
              {"id":"scan-2","title":"Scan code","objective":"Scan the code for X","acceptance":"List","dependsOn":[],"role":"routine"},
              {"id":"report","title":"Report","objective":"Write the report","acceptance":"Report","dependsOn":["scan-2"],"role":"review"}
            ]}
            """;
        var run = await Engine(new ObjectiveOptions(Run: Fake(duplicate, (p, task, _) => Task.FromResult(new AgentResult(task + " ok", 1, 1)))))
            .RunAsync(new ObjectiveRun("dupe", "Scan and report.", [], []), ct);
        Check(run.Steps.Length == 2 && run.Steps.Single(s => s.Task.Id == "report").Task.DependsOn.SequenceEqual(["scan"]),
            "Duplicate tasks in a plan are merged and their dependents re-pointed");

        // The write-up fails after every task finished: nothing is redone on resume, and long work reaches the writer whole.
        var (down, worked, evidence) = (true, 0, "");
        var report = string.Concat(Enumerable.Repeat("fact ", 1000)) + "END";
        var two = Fake(Plan(("a", "routine", []), ("b", "routine", [])), (_, _, _) => { Interlocked.Increment(ref worked); return Task.FromResult(new AgentResult(report, 1, 1)); });
        var writer = new ObjectiveOptions(Run: (p, s, prompt, schema, token) =>
        {
            if (s is null && schema is null) evidence = prompt;
            return down && s is null && schema is null ? throw new InvalidOperationException("writer down") : two(p, s, prompt, schema, token);
        });
        var stranded = await Engine(writer).RunAsync(new ObjectiveRun("stranded", "Two parts.", [], []), ct);
        down = false;
        var written = await Engine(writer).RunAsync(stranded, ct);
        Check(stranded.Status == "Failed" && ObjectiveWorkflow.Resumable(stranded) && written.Status == "Completed" && worked == 2, "A failed write-up resumes without redoing finished tasks");
        Check(evidence.Split("END").Length == 3 && !evidence.Contains("[truncated]"), "The writer sees each task's whole result, not its first lines");

        // The call limit stops new tasks early enough to write up and review the finished ones; the rest resume later.
        var three = new ObjectiveOptions(MaxCalls: 5, Run: Fake(Plan(("a", "routine", []), ("b", "routine", []), ("c", "routine", [])), (_, task, _) => Task.FromResult(new AgentResult(task, 1, 1))));
        var capped = await Engine(three).RunAsync(new ObjectiveRun("capped", "Three parts.", [], []), ct);
        Check(capped is { Status: "Partial", Answer: "Final answer", Calls: 5 } && Status(capped, "c", "Pending"), $"The call limit leaves room for the write-up and review ({capped.Status}, {capped.Calls} calls)");
        var rest = await Engine(three with { MaxCalls = 24 }).RunAsync(capped, ct);
        Check(rest.Status == "Completed" && rest.Calls == 8, $"A higher limit finishes the rest and writes the answer again ({rest.Status}, {rest.Calls} calls)");

        var planner = new List<string>();
        await Engine(new ObjectiveOptions(Planner: "qwen-27b", Run: (p, s, prompt, schema, token) =>
        {
            if (prompt.StartsWith("Decompose")) planner.Add(p.Name);
            return Fake(duplicate, (_, task, _) => Task.FromResult(new AgentResult(task, 1, 1)))(p, s, prompt, schema, token);
        })).RunAsync(new ObjectiveRun("plan", "Plan it.", [], []), ct);
        Check(planner.SequenceEqual(["qwen-27b"]), "The configured planner (Ultron's model when it is on) writes the plan");
    }

    /// <summary>Live acceptance run with real agents: Codex and two local Ollama models, the real resource governor and SQLite.
    /// Interrupts the run after its first finished task, resumes it from the database, and includes a provider that cannot work.</summary>
    public static async Task RunLiveAsync(string directory, CancellationToken ct)
    {
        var models = await OllamaClient.DiscoverAsync(ct);
        var small = models.First(m => m.Name == "qwen3.5:4b");
        var agent = models.FirstOrDefault(m => m.Name == "qwen9b-agent:latest") ?? models.First(m => m.Name.StartsWith("qwen") && m.Name != small.Name && m.Completion);
        var broken = new LocalModel("agentdeck-missing-model:1b", ["completion"]);
        ObjectiveProvider[] providers = [new(Agent.Codex, "Codex"), new(Agent.Ollama, small.Name, small), new(Agent.Ollama, agent.Name, agent), new(Agent.Ollama, broken.Name, broken)];
        var governor = ResourceGovernor.Shared;
        var sample = await governor.RefreshAsync(ct);
        Console.WriteLine($"LIVE: VRAM {sample.VramFreeGb:0.0}/{sample.VramTotalGb:0.0} GB free, RAM {sample.RamFreeGb:0.0}/{sample.RamTotalGb:0.0} GB, CPU {sample.CpuPercent:0}%, loaded [{string.Join(", ", sample.LoadedModels)}]");

        var huge = new ResourceNeed("70B model", true, VramGb: 64, Model: "llama-70b");
        var refused = false;
        try { using var never = await governor.AdmitAsync(huge, ct); } catch (InvalidOperationException) { refused = true; }
        Check(refused && governor.Refusal(huge) is { } why && why.Contains("GB"), $"Live: a model that cannot fit this GPU is refused before it loads ({governor.Refusal(huge)})");
        using (var first = await governor.AdmitAsync(new ResourceNeed("first local", true, 1), ct))
        {
            var second = governor.Refusal(new ResourceNeed("second local", true, 1));
            Check(second is not null, $"Live: while the PC's local slot is busy a second local model is held back ({second})");
        }
        Check(governor.Refusal(new ResourceNeed("second local", true, 1)) is null, "Live: the held-back model is admitted once the slot frees");

        var db = Path.Combine(directory, "swarm-live.db");
        using var store = new DeckStore(db);
        var calls = new List<string>();
        var leases = 0;
        ObjectiveOptions Options() => new(
            Run: async (p, step, prompt, schema, token) =>
            {
                lock (calls) calls.Add($"{step?.Task.Id ?? "-"}:{p.Name}");
                ResourceGovernor.Covered.Value = p.Model is not null;
                return await Coordinator.ExecuteAsync(p.Agent, p.Model, "live", prompt, [], schema, directory, _ => { }, _ => { }, token);
            },
            Lease: async (p, token) =>
            {
                Interlocked.Increment(ref leases);
                return await governor.AdmitAsync(new ResourceNeed(p.Name, p.Model is not null, p.Model is { Bytes: > 0 } m ? ModelMemory.Need(m, 16384) : 0, p.Model is null ? 0 : 2, p.Model?.Name), token);
            },
            // The missing model looks best on paper, so the scheduler tries it first and has to replace it.
            Bias: (p, role) => p.Name == broken.Name && role is ObjectiveRole.Routine or ObjectiveRole.Implementation ? 50 : 0,
            PlanGuidance: "Agents have only the supplied context. They must not edit, run commands, use tools or contact services. Use 3 or 4 tasks: " +
                "the independent explanations as routine tasks that do not depend on each other, and one review task that depends on them.",
            MaxCalls: 30, MaxTokens: 400_000);
        const string objective = "Write a short engineering note on choosing a sorting algorithm. Explain the time complexity and stability of quicksort, " +
            "of merge sort, and of heapsort, each in two or three sentences, then recommend one for sorting a nearly sorted list of 10 million records and say why.";
        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void Save(ObjectiveRun r)
        {
            store.Save("live-objective", r);
            if (r.Steps.Count(s => s.Task.Status == "Done") >= 1 && !interrupt.IsCancellationRequested) interrupt.Cancel(); // stop after the first finished task
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { await new ObjectiveWorkflow(providers, "Automatic balanced", (_, _, _, _) => throw new InvalidOperationException(), Save, [], 4, TimeSpan.FromMinutes(4), options: Options())
            .RunAsync(new ObjectiveRun("live", objective, [], []), interrupt.Token); }
        catch (OperationCanceledException) when (interrupt.IsCancellationRequested) { }
        var stopped = store.Load<ObjectiveRun?>("live-objective", null)!;
        var doneBefore = stopped.Steps.Where(s => s.Task.Status == "Done").Select(s => s.Task.Id).ToArray();
        Check(stopped.Status == "Interrupted" && doneBefore.Length >= 1 && stopped.Steps.Length >= 3,
            $"Live: the run was interrupted after {doneBefore.Length} of {stopped.Steps.Length} tasks and its state was saved ({stopped.Status})");

        using var reopened = new DeckStore(db);
        var resumeFrom = reopened.Load<ObjectiveRun?>("live-objective", null)!;
        calls.Clear();
        var finished = await new ObjectiveWorkflow(providers, "Automatic balanced", (_, _, _, _) => throw new InvalidOperationException(),
            r => reopened.Save("live-objective", r), [], 4, TimeSpan.FromMinutes(4), options: Options()).RunAsync(resumeFrom, ct);
        Console.WriteLine($"LIVE: {finished.Status} in {clock.Elapsed.TotalSeconds:0}s · {finished.Calls} calls ({finished.CloudCalls} cloud) · {finished.ReportedTokens:N0} tokens · {leases} governor leases");
        foreach (var s in finished.Steps) Console.WriteLine($"LIVE:   {s.Task.Id} · {s.Role} · {s.Task.Status} · {s.Assigned} · after [{string.Join(",", s.Task.DependsOn)}] · tried [{string.Join(",", s.TriedNames ?? [])}]");
        Console.WriteLine("LIVE: answer: " + (finished.Answer ?? "").Replace("\n", " ")[..Math.Min(400, (finished.Answer ?? "").Length)]);
        Check(finished.Steps.All(s => s.Task.Status == "Done") && finished.Status is "Completed" or "Needs correction",
            $"Live: the resumed run finished every task and reached independent review ({finished.Status})");
        Check(!calls.Any(c => doneBefore.Any(d => c.StartsWith(d + ":"))), "Live: resuming did not redo tasks that finished before the interruption");
        var names = finished.Events.Select(e => e.Name).Where(n => n is not null).Distinct().ToArray();
        Check(names.Contains("Codex") && names.Any(n => n == small.Name || n == agent.Name), $"Live: local and cloud agents both worked on the run ({string.Join(", ", names)})");
        Check(finished.Steps.Any(s => s.TriedNames?.Contains(broken.Name) == true) || stopped.Steps.Any(s => s.TriedNames?.Contains(broken.Name) == true),
            "Live: the provider that could not run was replaced automatically");
        Check(finished.Events.Any(e => e.Stage == "Independent review" && e.Name != finished.AuthorName && e.Detail == "Succeeded"),
            $"Live: a different model ({finished.Events.Last(e => e.Stage == "Independent review").Name}) verified the result written by {finished.AuthorName}");
        var parallel = finished.Steps.Concat(stopped.Steps).Where(s => s.Started is not null && s.Finished is not null).ToArray();
        var overlap = parallel.Any(a => parallel.Any(b => a.Task.Id != b.Task.Id && a.Started < b.Finished && b.Started < a.Finished));
        Console.WriteLine($"LIVE: tasks overlapped in time: {overlap}");
    }

    private static bool Status(ObjectiveRun run, string id, string status) => run.Steps.Single(s => s.Task.Id == id).Task.Status == status;

    private sealed class Release(Action release) : IDisposable { public void Dispose() => release(); }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
