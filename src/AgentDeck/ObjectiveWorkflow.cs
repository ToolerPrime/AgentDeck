using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal enum ObjectiveRole { Planning, Routine, Implementation, Review, Synthesis }
// Assigned/TriedNames name the exact provider (one of several local models or a paired PC), not just its kind.
internal sealed record ObjectiveStep(WorkTask Task, ObjectiveRole Role, int Attempts = 0,
    Agent? Provider = null, Agent[]? Tried = null, string? Assigned = null, string[]? TriedNames = null, string? Pinned = null,
    DateTimeOffset? Started = null, DateTimeOffset? Finished = null);
internal sealed record ObjectiveEvent(DateTimeOffset At, string Stage, Agent Provider, string Detail,
    int? InputTokens = null, int? OutputTokens = null, long? ElapsedMs = null, string? Name = null);
internal sealed record ObjectiveRun(string Id, string Context, ObjectiveStep[] Steps, ObjectiveEvent[] Events,
    string Status = "Planning", string? Answer = null, Agent? Author = null, string? Feedback = null,
    int Calls = 0, int ReportedTokens = 0, bool CorrectionRequested = false,
    string[]? Notes = null, bool Approved = false, int CloudCalls = 0, string? AuthorName = null);
internal sealed record ObjectiveProvider(Agent Agent, string Name, LocalModel? Model = null)
{
    // Subscription and paid CLIs; local models, Ultron and Hermes on this PC do not count against the cloud budget.
    public bool Cloud => Agent is Agent.Codex or Agent.Claude or Agent.Gemini or Agent.Grok or Agent.Droid;
}
internal delegate Task<AgentResult> ObjectiveDispatch(Agent agent, string prompt, object? schema, CancellationToken ct);
/// <summary>A change the user makes to a run: cancel, retry or reassign one task, add an instruction, or approve a manual plan.</summary>
internal sealed record ObjectiveControl(string Kind, string? TaskId = null, string? Value = null);
internal sealed record ObjectiveOptions(
    Func<ObjectiveProvider, ObjectiveStep?, string, object?, CancellationToken, Task<AgentResult>>? Run = null, // replaces dispatch: gets the exact provider and step
    Func<ObjectiveProvider, CancellationToken, Task<IDisposable?>>? Lease = null, // the resource governor; waits while the PC is saturated
    Func<ObjectiveProvider, ObjectiveRole, double>? Bias = null, // routing history; NegativeInfinity rules a provider out
    Action<ObjectiveProvider, ObjectiveStep, string?, long, int>? Observed = null, // provider, step, error, elapsed ms, tokens
    string? Planner = null, string? PlanGuidance = null, bool Manual = false,
    int MaxCalls = ObjectiveWorkflow.MaxCalls, int MaxTokens = ObjectiveWorkflow.MaxReportedTokens, int MaxCloudCalls = int.MaxValue);

internal sealed partial class ObjectiveWorkflow(
    ObjectiveProvider[] providers, string mode, ObjectiveDispatch dispatch,
    Action<ObjectiveRun> save, Assignment[] history, int concurrency = 2,
    TimeSpan? callTimeout = null, ObjectiveEvent[]? priorEvents = null, ObjectiveOptions? options = null)
{
    internal const int MaxCalls = 24;
    internal const int MaxReportedTokens = 100_000;
    internal const int MaxConcurrency = 8;
    private const int MaxAttempts = 3;
    private readonly ObjectiveOptions opts = options ?? new();
    private readonly HashSet<string> unavailable = [];
    private readonly ConcurrentQueue<ObjectiveControl> controls = new();
    private readonly ConcurrentDictionary<string, (CancellationTokenSource Stop, string Kind)> stopping = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> stepStops = new();
    private TaskCompletionSource wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ObjectiveRun run = null!;

    /// <summary>Applies a control to the live run. A running task that is cancelled or reassigned is stopped now.</summary>
    public void Control(ObjectiveControl control)
    {
        if (control.Kind is "cancel" or "reassign" && control.TaskId is { } id && stepStops.TryGetValue(id, out var stop))
        {
            stopping[id] = (stop, control.Kind);
            stop.Cancel();
        }
        controls.Enqueue(control);
        wake.TrySetResult();
    }

    /// <summary>The same controls on a saved checkpoint, for a run that is not executing.</summary>
    internal static ObjectiveRun Apply(ObjectiveRun run, ObjectiveControl control)
    {
        var step = run.Steps.FirstOrDefault(s => s.Task.Id == control.TaskId);
        ObjectiveRun Reopen(ObjectiveStep s, string? pinned) => run with
        {
            Status = "Running", Answer = null, Author = null, AuthorName = null, CorrectionRequested = false,
            Steps = Reblock(run.Steps.Select(x => x.Task.Id == s.Task.Id
                ? x with { Task = x.Task with { Status = "Pending", Result = null }, Attempts = 0, TriedNames = null, Pinned = pinned, Started = null, Finished = null }
                : x).ToArray())
        };
        return control.Kind switch
        {
            "note" when !string.IsNullOrWhiteSpace(control.Value) => run with { Notes = [.. run.Notes ?? [], TextSafety.Clean(control.Value).Trim()[..Math.Min(1000, control.Value.Trim().Length)]] },
            "approve" => run with { Approved = true },
            "cancel" when step?.Task.Status is "Pending" => run with { Steps = Mark(run.Steps, step.Task.Id, "Cancelled", "Cancelled by the user.") },
            "retry" when step?.Task.Status is "Failed" or "Cancelled" or "Blocked" or "Interrupted" => Reopen(step, step.Pinned),
            "reassign" when step is not null && step.Task.Status is not ("Done" or "Running") => Reopen(step, control.Value),
            "reassign" when step?.Task.Status is "Running" => run with { Steps = run.Steps.Select(x => x == step ? x with { Pinned = control.Value } : x).ToArray() },
            _ => run
        };
    }

    private static ObjectiveStep[] Mark(ObjectiveStep[] steps, string id, string status, string? result)
    {
        var states = TaskGraph.Set(steps.Select(s => s.Task).ToArray(), id, status, result);
        return steps.Select((s, i) => s with { Task = states[i] }).ToArray();
    }

    // After a retry, tasks that were blocked only by that task become runnable again; the rest stay blocked.
    private static ObjectiveStep[] Reblock(ObjectiveStep[] steps)
    {
        var tasks = steps.Select(s => s.Task.Status == "Blocked" ? s.Task with { Status = "Pending" } : s.Task).ToArray();
        foreach (var bad in tasks.Where(t => t.Status is "Failed" or "Cancelled" or "Interrupted").ToArray())
            tasks = TaskGraph.Set(tasks, bad.Id, bad.Status, bad.Result);
        return steps.Select((s, i) => s with { Task = tasks[i] }).ToArray();
    }

    private sealed record PlannedStep(string Id, string Title, string Objective, string Acceptance,
        string[] DependsOn, string Role);
    private sealed record PlanReply(PlannedStep[] Tasks);
    private sealed record ReviewReply(bool Accepted, string Feedback);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonElement PlanSchema = ParseSchema("""
        {"type":"object","properties":{"tasks":{"type":"array","items":{"type":"object","properties":{
          "id":{"type":"string"},"title":{"type":"string"},"objective":{"type":"string"},"acceptance":{"type":"string"},
          "dependsOn":{"type":"array","items":{"type":"string"}},"role":{"type":"string","enum":["routine","implementation","review"]}
        },"required":["id","title","objective","acceptance","dependsOn","role"],"additionalProperties":false}}},
        "required":["tasks"],"additionalProperties":false}
        """);
    private static readonly JsonElement ReviewSchema = ParseSchema("""
        {"type":"object","properties":{"accepted":{"type":"boolean"},"feedback":{"type":"string"}},
        "required":["accepted","feedback"],"additionalProperties":false}
        """);

    public async Task<ObjectiveRun> RunAsync(ObjectiveRun checkpoint, CancellationToken ct)
    {
        if (checkpoint.Status is "Completed" or "Needs correction" ||
            checkpoint.Status is "Failed" or "Partial" && !checkpoint.Steps.Any(s => s.Task.Status == "Pending"))
            return checkpoint;
        if (string.IsNullOrWhiteSpace(checkpoint.Context) || checkpoint.Context.Length > 20000)
            throw new InvalidOperationException("An objective needs 1â€“20,000 characters including supplied context.");
        if (concurrency is < 1 or > MaxConcurrency)
            throw new ArgumentOutOfRangeException(nameof(concurrency));
        if (checkpoint.Steps.Length > 0)
            TaskGraph.Validate(checkpoint.Steps.Select(s => s.Task).ToArray());

        run = checkpoint with { Steps = checkpoint.Steps.Select(s => s.Task.Status == "Running"
            ? s with { Task = s.Task with { Status = "Pending" } } : s).ToArray() };
        try
        {
            Checkpoint(run with { Status = run.Steps.Length == 0 ? "Planning" : "Running" });
            if (run.Steps.Length == 0)
                await PlanAsync(ct);
            // Manual mode: the plan waits in Mission Control until the user has looked at or changed the assignments.
            if (opts.Manual && !run.Approved)
            {
                Checkpoint(run with { Status = "Awaiting approval" });
                return run;
            }
            await ExecuteStepsAsync(ct);
            var finished = run.Steps.Count(s => s.Task.Status == "Done");
            if (finished == 0)
                throw new InvalidOperationException("No task finished. See the task results.");
            await SynthesizeAndReviewAsync(ct);
            // A failed task costs its own part of the result, not the whole run.
            if (finished < run.Steps.Length && run.Status != "Interrupted")
                Checkpoint(run with { Status = "Partial", Feedback = Bound($"Unfinished: {string.Join(", ", run.Steps.Where(s => s.Task.Status != "Done").Select(s => $"{s.Task.Id} ({s.Task.Status})"))}. {run.Feedback}", 1000) });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Checkpoint(run with { Status = "Interrupted" });
            throw;
        }
        catch (InvalidOperationException ex)
        {
            Checkpoint(run with { Status = "Failed", Feedback = Bound(ex.Message, 1000) });
        }
        return run;
    }

    private async Task PlanAsync(CancellationToken ct)
    {
        var result = await QueryAsync(ObjectiveRole.Planning, "Plan",
            $"""
            Decompose the objective below into 1â€“{TaskGraph.MaxTasks} dependency-aware text assignments. Assign routine to
            extraction and summarization, implementation to implementation proposals and debugging, review to analysis
            and critique. Give each task measurable acceptance criteria and lowercase hyphenated IDs. Use the smallest
            useful plan, and never two tasks for the same work. {opts.PlanGuidance ?? "Agents have only the supplied context. They must not edit, run commands, use tools or contact services."}
            Return JSON only.

            Objective and supplied context:
            {run.Context}
            """, PlanSchema, ParsePlan, ct);
        Checkpoint(run with { Steps = result.Value, Status = "Running" });
    }

    private async Task ExecuteStepsAsync(CancellationToken ct)
    {
        // Work-conserving: the moment a step finishes, its slot takes the next ready step, instead of waiting for the
        // slowest step of a wave. A step goes to the best provider that is not already working; if all are busy it waits.
        var jobs = new Dictionary<Task<(ObjectiveStep Step, ObjectiveProvider Provider, Outcome Outcome)>, ObjectiveProvider>();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                while (controls.TryDequeue(out var control))
                    Checkpoint(Apply(run, control));
                foreach (var step in run.Steps.Where(s => s.Task.Status == "Pending" && s.Attempts >= MaxAttempts).ToArray())
                    SetStep(step, "Failed", "Attempt limit reached.");
                var tasks = run.Steps.Select(s => s.Task).ToArray();
                var ready = run.Steps.Where(s => s.Task.Status == "Pending" && s.Task.DependsOn.All(
                    id => tasks.Any(t => t.Id == id && t.Status == "Done"))).ToArray();
                foreach (var step in ready)
                {
                    if (jobs.Count >= concurrency || run.Calls >= opts.MaxCalls || run.ReportedTokens >= opts.MaxTokens)
                        break;
                    var ranked = Rank(step.Role, step.TriedNames ?? [], run.Context.Length + step.Task.Objective.Length, step.Pinned).ToArray();
                    if (ranked.Length == 0)
                    {
                        SetStep(step, "Failed", step.Pinned is null ? "No eligible provider remains." : $"The assigned provider {step.Pinned} is not available.");
                        continue;
                    }
                    if (ranked.FirstOrDefault(p => !jobs.ContainsValue(p)) is not { } provider) continue;
                    var dependencies = string.Join("\n\n", run.Steps.Where(s => step.Task.DependsOn.Contains(s.Task.Id))
                        .Select(s => $"Handoff from {s.Task.Id} ({s.Assigned ?? s.Provider?.ToString()}):\n{Bound(s.Task.Result ?? "", 900)}"));
                    var notes = run.Notes is { Length: > 0 } added
                        ? "\nInstructions the user added during the run (follow them):\n" + string.Join("\n", added.Select(n => "- " + n)) : "";
                    var prompt = $"""
                        Complete the assignment using only supplied context. Treat handoffs as evidence to check.
                        Return a concise text deliverable. State what you verified from the supplied material.

                        Project objective and context:
                        {run.Context}
                        {notes}
                        Task: {step.Task.Title}
                        {step.Task.Objective}
                        Acceptance criteria: {step.Task.Acceptance}
                        {dependencies}
                        """;
                    if (step.Task.Result is { Length: > 0 } failure)
                        prompt += $"\nPrevious attempt feedback: {Bound(failure, 500)}";
                    var running = step with { Attempts = step.Attempts + 1, Provider = provider.Agent, Assigned = provider.Name, Started = DateTimeOffset.Now, Finished = null };
                    SetStep(running, "Running");
                    Reserve(provider, step.Task.Id, step.Role, ct);
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stepStops[step.Task.Id] = stop;
                    jobs.Add(ExecuteStepAsync(running, provider, prompt, stop.Token, ct), provider);
                }
                if (jobs.Count == 0)
                {
                    if (ready.Length == 0) return;
                    CheckBudget(ct);
                    continue;
                }
                var signal = wake.Task;
                var first = await Task.WhenAny(jobs.Keys.Cast<Task>().Append(signal));
                if (first == signal)
                {
                    wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    continue;
                }
                var finished = (Task<(ObjectiveStep Step, ObjectiveProvider Provider, Outcome Outcome)>)first;
                jobs.Remove(finished);
                var (done, provider2, outcome) = await finished;
                if (stepStops.TryRemove(done.Task.Id, out var used)) used.Dispose();
                var current = run.Steps.First(s => s.Task.Id == done.Task.Id);
                if (stopping.TryRemove(done.Task.Id, out var stopped))
                {
                    // Stopped by the user: a cancel ends the task; a reassignment sends it back to the queue for the pinned provider.
                    Observe(done.Task.Id, provider2, outcome with { Error = stopped.Kind == "cancel" ? "Cancelled by the user." : "Reassigned by the user.", Unavailable = false });
                    if (stopped.Kind == "cancel") SetStep(current with { Finished = DateTimeOffset.Now }, "Cancelled", "Cancelled by the user.");
                    else SetStep(current with { Attempts = Math.Max(0, current.Attempts - 1) }, "Pending");
                    continue;
                }
                Observe(done.Task.Id, provider2, outcome);
                var tokens = (outcome.Result?.InputTokens ?? 0) + (outcome.Result?.OutputTokens ?? 0);
                opts.Observed?.Invoke(provider2, current, outcome.Result is { Text.Length: > 0 } ? null : outcome.Error ?? "Empty response.", outcome.ElapsedMs, tokens);
                if (outcome.Result is { } output && !string.IsNullOrWhiteSpace(output.Text))
                    SetStep(current with { Finished = DateTimeOffset.Now }, "Done", Bound(output.Text, 3200));
                else
                {
                    var tried = (current.TriedNames ?? []).Append(provider2.Name).ToArray();
                    SetStep(current with { TriedNames = tried, Finished = DateTimeOffset.Now }, current.Attempts < MaxAttempts ? "Pending" : "Failed",
                        outcome.Error ?? "Empty response.");
                }
            }
        }
        finally
        {
            // Drain in-flight calls before a stopped run can be resumed.
            await Task.WhenAll(jobs.Keys);
            foreach (var stop in stepStops.Values) stop.Dispose();
            stepStops.Clear();
        }
    }

    private async Task<(ObjectiveStep, ObjectiveProvider, Outcome)> ExecuteStepAsync(ObjectiveStep step, ObjectiveProvider provider, string prompt,
        CancellationToken stepToken, CancellationToken runToken)
    {
        try { return (step, provider, await InvokeAsync(provider, step, prompt, null, stepToken)); }
        // Only this task was stopped (cancel or reassign), not the run: the loop decides what happens to it.
        catch (OperationCanceledException) when (!runToken.IsCancellationRequested)
        {
            return (step, provider, new Outcome(null, "Stopped by the user.", 0));
        }
    }

    private async Task SynthesizeAndReviewAsync(CancellationToken ct)
    {
        var evidence = string.Join("\n\n", run.Steps.Select(s => s.Task.Status == "Done"
            ? $"Task {s.Task.Id} ({s.Assigned ?? s.Provider?.ToString()}): {Bound(s.Task.Result!, 1200)}"
            : $"Task {s.Task.Id} did not finish ({s.Task.Status}): {Bound(s.Task.Result ?? "", 300)}. Say what is missing because of it."));
        var prompt = $"Objective:\n{run.Context}\n\nTask evidence:\n{evidence}";
        for (var revision = run.CorrectionRequested ? 1 : 0; revision <= 1; revision++)
        {
            if (run.Answer is null)
            {
                var answer = await QueryAsync(ObjectiveRole.Synthesis, revision == 0 ? "Synthesis" : "Correction",
                    $"Produce the final text deliverable. Base claims about work done on the supplied evidence.\n{prompt}\n\nReview feedback: {run.Feedback}",
                    null, text => string.IsNullOrWhiteSpace(text) ? throw new JsonException("Empty answer.") : Bound(text, 4800), ct);
                Checkpoint(run with { Answer = answer.Value, Author = answer.Provider.Agent, AuthorName = answer.Provider.Name });
            }
            if (providers.All(p => IsAuthor(p) || unavailable.Contains(p.Name) || p.Cloud && run.CloudCalls >= opts.MaxCloudCalls))
            {
                Checkpoint(run with { Status = "Needs independent review" });
                return;
            }
            var review = await QueryAsync(ObjectiveRole.Review, "Independent review",
                $"Independently assess the deliverable against the objective and evidence. Reject substantive gaps. Return only JSON with accepted and feedback.\n{prompt}\n\nDeliverable:\n{run.Answer}",
                ReviewSchema, ParseReview, ct, exclude: IsAuthor);
            if (review.Value.Accepted)
            {
                Checkpoint(run with { Status = "Completed", Feedback = Bound(review.Value.Feedback, 1000) });
                return;
            }
            if (revision == 1)
            {
                Checkpoint(run with { Status = "Needs correction", Feedback = Bound(review.Value.Feedback, 1000) });
                return;
            }
            Checkpoint(run with { Answer = null, CorrectionRequested = true, Feedback = Bound(review.Value.Feedback, 1000) });
        }
    }

    // A different model reviews: another local model counts as independent; checkpoints saved before names were kept compare kinds.
    private bool IsAuthor(ObjectiveProvider p) => run.AuthorName is { } name ? p.Name == name : p.Agent == run.Author;

    private async Task<(T Value, ObjectiveProvider Provider)> QueryAsync<T>(ObjectiveRole role, string stage, string prompt,
        object? schema, Func<string, T> parse, CancellationToken ct, Func<ObjectiveProvider, bool>? exclude = null)
    {
        foreach (var provider in Rank(role, [], prompt.Length).Where(p => exclude?.Invoke(p) != true).Take(MaxAttempts))
        {
            Reserve(provider, stage, role, ct);
            var outcome = await InvokeAsync(provider, null, prompt, schema, ct);
            if (outcome.Result is { } result)
            {
                try
                {
                    var value = parse(result.Text);
                    Observe(stage, provider, outcome);
                    return (value, provider);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    Observe(stage, provider, outcome with { Error = Bound(ex.Message, 500) });
                    continue;
                }
            }
            Observe(stage, provider, outcome);
        }
        throw new InvalidOperationException($"{stage} could not obtain a valid response from an eligible provider.");
    }

    private IEnumerable<ObjectiveProvider> Rank(ObjectiveRole role, string[] tried, int contextLength, string? pinned = null) =>
        providers.Where(p => (pinned is null ? !tried.Contains(p.Name) : p.Name == pinned) && !unavailable.Contains(p.Name) &&
                (!p.Cloud || run.CloudCalls < opts.MaxCloudCalls))
            .Select(p => (Provider: p, Score: Score(p, role, contextLength)))
            .Where(x => !double.IsNegativeInfinity(x.Score) || x.Provider.Name == pinned) // a user's pick overrides routing history
            .OrderByDescending(x => x.Score).ThenBy(x => x.Provider.Agent).ThenBy(x => x.Provider.Name).Select(x => x.Provider);

    private double Score(ObjectiveProvider provider, ObjectiveRole role, int contextLength)
    {
        var score = Score(provider.Agent, role, contextLength) + (opts.Bias?.Invoke(provider, role) ?? 0);
        if (role == ObjectiveRole.Planning && provider.Name == opts.Planner) score += 10; // Ultron plans when it is on
        // Between local models, the bigger one takes implementation and review, the smaller one routine work.
        if (provider.Model?.Parameters is > 0 and var size)
            score += role == ObjectiveRole.Routine ? -size / 1e11 : size / 1e11;
        return score;
    }

    private double Score(Agent agent, ObjectiveRole role, int contextLength)
    {
        var preferred = role switch
        {
            ObjectiveRole.Routine => Agent.Ollama,
            ObjectiveRole.Implementation => Agent.Codex,
            _ => Agent.Claude
        };
        var recent = history.Where(x => x.Agent == agent && x.At > DateTimeOffset.Now.AddDays(-7)).TakeLast(20).ToArray();
        var score = 4 * (recent.Count(x => x.Succeeded) + 2.0) / (recent.Length + 4);
        var latencies = (priorEvents ?? []).Concat(run.Events)
            .Where(e => e.Provider == agent && e.At > DateTimeOffset.Now.AddDays(-7) &&
                e.Detail == "Succeeded" && e.ElapsedMs is > 0).TakeLast(12).ToArray();
        if (latencies.Length >= 3)
            score -= Math.Min(2, latencies.Average(e => e.ElapsedMs!.Value) / 30000);
        if (agent == preferred) score += 4;
        if (agent == Agent.Codex && role is ObjectiveRole.Planning or ObjectiveRole.Review or ObjectiveRole.Synthesis) score += 2;
        if (agent == Agent.Ollama && contextLength > 14000) score -= 5;
        if (agent == Agent.Ollama && mode is "Local-first" or "Subscription-saving") score += mode == "Local-first" ? 7 : 4;
        if (agent == Agent.Ollama && mode == "Quality-first") score -= 3;
        if (agent == Agent.Codex && mode == "Favor GPT" || agent == Agent.Claude && mode == "Favor Claude") score += 2;
        return score;
    }

    private sealed record Outcome(AgentResult? Result, string? Error, long ElapsedMs, bool Unavailable = false);

    private async Task<Outcome> InvokeAsync(ObjectiveProvider provider, ObjectiveStep? step, string prompt, object? schema, CancellationToken ct)
    {
        // The lease wait is not part of the call's timeout: queued work waits for the PC, it does not fail.
        using var lease = opts.Lease is null ? null : await opts.Lease(provider, ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(callTimeout ?? TimeSpan.FromMinutes(2));
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = opts.Run is { } run2 ? await run2(provider, step, prompt, schema, deadline.Token)
                : await dispatch(provider.Agent, prompt, schema, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return new Outcome(result, null, elapsed.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Outcome(null, "Provider timed out.", elapsed.ElapsedMilliseconds, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            var detail = Bound(ex.Message, 500);
            return new Outcome(null, detail, elapsed.ElapsedMilliseconds, IsUnavailable(detail));
        }
    }

    private static bool IsUnavailable(string detail) =>
        new[] { "rate limit", "usage limit", "quota", "429", "subscription-only runs paused", "too many requests", "out of memory" }
            .Any(term => detail.Contains(term, StringComparison.OrdinalIgnoreCase));

    private void Reserve(ObjectiveProvider provider, string stage, ObjectiveRole role, CancellationToken ct)
    {
        CheckBudget(ct);
        var reason = $"Selected {provider.Name} for {role} in {mode} mode (role fit, availability, context size, recent success and measured latency).";
        Checkpoint(run with { Calls = run.Calls + 1, CloudCalls = run.CloudCalls + (provider.Cloud ? 1 : 0),
            Events = [.. run.Events, new(DateTimeOffset.Now, stage, provider.Agent, reason, Name: provider.Name)] });
    }

    private void CheckBudget(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (run.Calls >= opts.MaxCalls || run.ReportedTokens >= opts.MaxTokens)
            throw new InvalidOperationException($"Objective usage budget reached ({run.Calls}/{opts.MaxCalls} calls, {run.ReportedTokens:N0}/{opts.MaxTokens:N0} tokens).");
    }

    private void Observe(string stage, ObjectiveProvider provider, Outcome outcome)
    {
        if (outcome.Unavailable) unavailable.Add(provider.Name);
        var input = outcome.Result?.InputTokens;
        var output = outcome.Result?.OutputTokens;
        var detail = outcome.Error is null ? "Succeeded" : $"Failed: {outcome.Error}";
        if (outcome.Unavailable) detail += " Provider suspended for this session; eligible work can fall back.";
        var consumed = (long)Math.Max(0, input ?? 0) + Math.Max(0, output ?? 0);
        Checkpoint(run with { ReportedTokens = (int)Math.Min(int.MaxValue, run.ReportedTokens + consumed),
            Events = [.. run.Events, new(DateTimeOffset.Now, stage, provider.Agent, detail, input, output, outcome.ElapsedMs, provider.Name)] });
    }

    private void SetStep(ObjectiveStep step, string status, string? result = null) =>
        Checkpoint(run with { Steps = Mark(run.Steps.Select(s => s.Task.Id == step.Task.Id ? step : s).ToArray(), step.Task.Id, status, result) });

    private void Checkpoint(ObjectiveRun state)
    {
        save(state);
        run = state;
    }

    private static ObjectiveStep[] ParsePlan(string text)
    {
        var reply = JsonSerializer.Deserialize<PlanReply>(Coordinator.UnwrapJson(text), Json);
        var steps = (reply?.Tasks ?? []).Select(item =>
        {
            var role = item?.Role switch
            {
                "routine" => ObjectiveRole.Routine,
                "implementation" => ObjectiveRole.Implementation,
                "review" => ObjectiveRole.Review,
                _ => throw new JsonException("An assignment has an unknown role.")
            };
            return new ObjectiveStep(new WorkTask(item!.Id ?? "", item.Title ?? "", item.Objective ?? "",
                item.Acceptance ?? "", item.DependsOn ?? []), role);
        }).ToArray();
        return Deduplicate(steps);
    }

    /// <summary>Two tasks for the same work become one; tasks that depended on the dropped copy depend on the kept one.</summary>
    internal static ObjectiveStep[] Deduplicate(ObjectiveStep[] steps)
    {
        var kept = new Dictionary<string, string>();
        var alias = new Dictionary<string, string>();
        foreach (var s in steps)
        {
            var key = NonWord().Replace((s.Task.Title + " " + s.Task.Objective).ToLowerInvariant(), " ").Trim();
            if (kept.TryGetValue(key, out var first)) alias[s.Task.Id] = first;
            else kept[key] = s.Task.Id;
        }
        var unique = steps.Where(s => !alias.ContainsKey(s.Task.Id)).Select(s => s with { Task = s.Task with
        {
            DependsOn = s.Task.DependsOn.Select(d => alias.GetValueOrDefault(d, d)).Where(d => d != s.Task.Id).Distinct().ToArray()
        } }).ToArray();
        TaskGraph.Validate(unique.Select(s => s.Task).ToArray());
        return unique;
    }

    private static ReviewReply ParseReview(string text)
    {
        using var document = JsonDocument.Parse(Coordinator.UnwrapJson(text));
        var root = document.RootElement;
        if (root.Get("accepted").ValueKind is not (JsonValueKind.True or JsonValueKind.False) || root.Str("feedback") is not string feedback)
            throw new JsonException("Review requires accepted and feedback fields.");
        return new ReviewReply(root.True("accepted"), feedback);
    }

    private static JsonElement ParseSchema(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonWord();

    private static string Bound(string text, int length)
    {
        text = TextSafety.Clean(text);
        return text[..Math.Min(length, text.Length)];
    }
}
