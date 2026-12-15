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

        var planner = new List<string>();
        await Engine(new ObjectiveOptions(Planner: "qwen-27b", Run: (p, s, prompt, schema, token) =>
        {
            if (prompt.StartsWith("Decompose")) planner.Add(p.Name);
            return Fake(duplicate, (_, task, _) => Task.FromResult(new AgentResult(task, 1, 1)))(p, s, prompt, schema, token);
        })).RunAsync(new ObjectiveRun("plan", "Plan it.", [], []), ct);
        Check(planner.SequenceEqual(["qwen-27b"]), "The configured planner (Ultron's model when it is on) writes the plan");
    }

    private static bool Status(ObjectiveRun run, string id, string status) => run.Steps.Single(s => s.Task.Id == id).Task.Status == status;

    private sealed class Release(Action release) : IDisposable { public void Dispose() => release(); }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
    }
}
