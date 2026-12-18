using System.IO;
using System.Text.Json;
using System.Windows;

namespace AgentDeck;

public partial class MainWindow
{
    private static string ObjectiveKey(string projectId) => $"objective:{projectId}";
    private static string CodeStepsKey(string runId) => $"objective-code:{runId}";
    private static string RunLeadershipKey(string runId) => $"objective-lead:{runId}";

    /// <summary>A swarm implementation task's isolated worktree and the commit it left there.</summary>
    internal sealed record CodeStep(string Worktree, string? Commit, string[] Changed);

    private readonly Dictionary<string, ObjectiveWorkflow> liveObjectives = [];
    private readonly Dictionary<string, CancellationTokenSource> objectiveStops = [];
    private readonly Dictionary<string, ProjectRunSettings> runSettings = [];

    internal event Action<string, ObjectiveRun>? ObjectiveChanged; // project id, latest checkpoint: Mission Control redraws from it

    internal ProjectRunSettings RunSettingsFor(string? projectId)
    {
        if (FamilyOf(projectId) is not { } family) return new();
        if (!runSettings.TryGetValue(family, out var saved))
            runSettings[family] = saved = store.Load($"project-run:{family}", new ProjectRunSettings());
        return saved;
    }

    internal void SaveRunSettings(string projectId, ProjectRunSettings value)
    {
        if (FamilyOf(projectId) is not { } family) return;
        runSettings[family] = value;
        store.Save($"project-run:{family}", value);
    }

    // The chat's own local-only switch, or a project set to run on local models only.
    internal bool IsLocalOnly(string id) => localOnlyChats.Contains(id) || RunSettingsFor(id).Execution == "Local only";

    private async void ResumeObjective(object sender, RoutedEventArgs e)
    {
        if (project is null || activeRun is not null) return;
        await RunObjectiveAsync(project, null);
    }

    /// <summary>Applies a Mission Control action: to the live engine when the run is executing, otherwise to the saved checkpoint.</summary>
    internal void ControlObjective(string projectId, ObjectiveControl control)
    {
        if (liveObjectives.TryGetValue(projectId, out var engine)) { engine.Control(control); return; }
        if (store.Load<ObjectiveRun?>(ObjectiveKey(projectId), null) is not { } saved) return;
        var changed = ObjectiveWorkflow.Apply(saved, control);
        store.Save(ObjectiveKey(projectId), changed);
        ObjectiveChanged?.Invoke(projectId, changed);
    }

    internal void PauseObjective(string projectId)
    {
        if (objectiveStops.TryGetValue(projectId, out var stop)) stop.Cancel();
    }

    private int objectivesRunning; // a rented GPU is not idle while one runs

    private async Task RunObjectiveAsync(Project owner, string? context)
    {
        objectivesRunning++;
        try { await RunObjectiveCoreAsync(owner, context); }
        finally { objectivesRunning--; }
    }

    private async Task RunObjectiveCoreAsync(Project owner, string? context)
    {
        string key = ObjectiveKey(owner.Id);
        try
        {
            // The OS releases this lease even if the application is terminated.
            using var lease = new FileStream(Path.Combine(data, $"objective-{owner.Id}.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            var previous = store.Load<ObjectiveRun?>(key, null);
            if (context is null && (previous is null || previous.Status is "Completed" or "Needs correction" ||
                previous.Status is "Failed" or "Partial" && !previous.Steps.Any(s => s.Task.Status == "Pending")))
            {
                ComposerStatus.Text = "There is no resumable objective for this project.";
                return;
            }
            if (context is not null && previous?.Status is "Running" or "Planning" or "Interrupted" or "Awaiting approval" &&
                DeckBox.Show(this, "Replace the latest resumable objective? AgentDeck will archive its checkpoint.",
                    "Start a new objective", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            var plan = RunSettingsFor(owner.Id);
            var policy = LeadershipFor(owner.Id);
            // Resume or plan approval: keep the leadership the run started with (a one-task choice included) unless the project's
            // policy was changed after the run began.
            if (context is null && previous is not null && store.Load<ProjectLeadership?>(RunLeadershipKey(previous.Id), null) is { } atStart &&
                !(policy.Changed is { } changed && previous.Events.FirstOrDefault()?.At is { } began && changed > began))
                policy = atStart;
            var localOnly = IsLocalOnly(owner.Id) || policy.Local == LocalPolicy.Strict;
            var snapshot = Effective(); // local-only and over-limit providers count as paused here too
            var ultron = UltronSettings;
            // A project with assigned agents is an orchestration chat: those agents are the workers and a cloud planner (or Ultron)
            // leads. Otherwise the scheduler draws its pool from the roster and maps the leadership policy onto it.
            var team = (owner.Agents ?? []).Select(id => agentProfiles.FirstOrDefault(a => a.Id == id)).OfType<AgentProfile>().ToArray();
            ObjectiveProvider[] providers;
            LocalModel? model;
            RunLeadership leadership;
            var leadNotes = new List<string>();
            if (team.Length > 0)
            {
                var workers = new List<ObjectiveProvider>();
                foreach (var a in team)
                    if (TryAgentProvider(a, out var p, out var why)) workers.Add(p! with { AgentId = a.Id });
                    else leadNotes.Add($"{a.Name} sits out this run: {why}.");
                if (localOnly) workers = workers.Where(p => !p.Cloud).ToList();
                if (workers.Count == 0)
                {
                    ComposerStatus.Text = "None of this project's agents can run right now. Check Settings, or assign agents whose models are available.";
                    foreach (var line in leadNotes) Note(line);
                    return;
                }
                ObjectiveProvider? LeadProvider()
                {
                    var r = EffectiveRoster();
                    var codexOk = !localOnly && r.Codex && !snapshot.CodexPaused && ModeAllows(snapshot, Agent.Codex);
                    var claudeOk = !localOnly && r.Claude && !snapshot.ClaudePaused && snapshot.ClaudeCreditsOff && ModeAllows(snapshot, Agent.Claude);
                    if (policy.Lead is { } pl)
                    {
                        if (pl.StartsWith("Codex") && codexOk) return new(Agent.Codex, "Codex", CloudModel: pl.StartsWith("Codex · ") ? pl[8..] : null);
                        if (pl.StartsWith("Claude") && claudeOk) return new(Agent.Claude, pl, CloudModel: pl == "Claude Opus" ? "opus" : pl == "Claude Sonnet" ? "sonnet" : pl.StartsWith("Claude · ") ? pl[9..] : null);
                        if (pl == "Ultron" && ultron is { On: true }) return new(Agent.Ultron, "Ultron");
                    }
                    if (codexOk) return new(Agent.Codex, "Codex");
                    if (claudeOk) return new(Agent.Claude, "Claude Code");
                    if (ultron is { On: true }) return new(Agent.Ultron, "Ultron");
                    return null;
                }
                var lead = LeadProvider();
                var pool = workers.ToList();
                if (lead is not null && pool.All(p => p.Name != lead.Name)) pool.Add(lead);
                providers = pool.ToArray();
                model = workers.FirstOrDefault(p => p.Model is not null)?.Model;
                leadership = new RunLeadership(lead is null ? LeadershipMode.Automatic : LeadershipMode.LeadDirected, lead?.Name,
                    workers.Select(p => p.Name).ToArray(), Local: localOnly ? LocalPolicy.Strict : policy.Local);
                leadNotes.Add(lead is null ? "No cloud planner or Ultron is available, so AgentDeck routes the work across the agents automatically."
                    : $"{lead.Name} orchestrates; the project's agents do the work.");
            }
            else
            {
                var (pool, m) = SelectObjectiveProviders(snapshot, EffectiveRoster(),
                    !localOnly && ToolPath.Find("gemini") is not null, !localOnly && ToolPath.Find("grok") is not null,
                    ultron is { On: true } && (!localOnly || UltronClient.Blocker(ultron, snapshot, true) is null));
                if (localOnly) pool = pool.Where(p => !p.Cloud).ToArray();
                model = m;
                // Who leads, advises, reviews and works (set in chat or Mission Control). A named lead, advisor or reviewer that
                // cannot take part stops the run before it starts: no other model takes that seat.
                var (ledProviders, led, refusal, notes) = LeadRun(policy, pool, snapshot, localOnly, LeadershipCatalog());
                if (refusal is not null)
                {
                    Note(refusal);
                    ComposerStatus.Text = refusal;
                    return;
                }
                providers = ledProviders;
                leadership = led;
                leadNotes.AddRange(notes);
            }
            if (providers.Length == 0)
            {
                ComposerStatus.Text = "No eligible providers. Check Settings and refresh provider health.";
                return;
            }
            if (context is not null) nextRunLeadership.Remove(owner.Id); // a one-run choice is used by this run only
            foreach (var line in leadNotes) Note(line);

            var family = FamilyOf(owner.Id) ?? owner.Id;
            if (context is not null)
            {
                var memory = ProjectMemory.Context(store, family, context);
                context = context.Length + memory.Length <= 20000 ? context + memory : context;
            }
            var current = context is null ? previous! : new ObjectiveRun(Guid.NewGuid().ToString("N"), context, [], []);
            if (context is not null) store.Save(RunLeadershipKey(current.Id), policy);
            if (context is not null && previous is not null)
                store.Save($"objective-run:{previous.Id}", previous);
            var code = owner.Root is { } folder && (Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git")));
            // One download or browser task may take 30 minutes (RunLimit), so the run around it needs longer. Calls, tokens and cloud calls are capped separately.
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(90));
            objectiveStops[owner.Id] = cancellation;
            BeginRun(owner, entries, cancellation, true);
            ProjectsList.IsEnabled = false;
            try
            {
                if (context is not null)
                {
                    AddEntry(new Entry("You", TextSafety.Clean(Prompt.Text.Trim()), draft.ToArray()));
                    Prompt.Clear();
                    selectedSkills = [];
                    RefreshSkillsLabel();
                    draft.Clear();
                    RefreshDraft();
                }

                var eventCount = context is null ? current.Events.Length : 0;
                if (context is null)
                    foreach (var item in current.Events.TakeLast(16))
                        Log($"{item.Stage} · {item.Name ?? item.Provider.ToString()} · {item.Detail}");

                void Save(ObjectiveRun state)
                {
                    store.Save(key, state);
                    current = state;
                    ExecutionStatus.Text = $"{state.Status} · {state.Calls}/{plan.MaxCalls} calls";
                    foreach (var item in state.Events.Skip(eventCount))
                    {
                        Log($"{item.Stage} · {item.Name ?? item.Provider.ToString()} · {item.Detail}" +
                            (item.ElapsedMs is long elapsed ? $" · {elapsed:N0} ms" : ""));
                        if (item.Stage.StartsWith("Plan v") && int.TryParse(item.Stage[6..], out var version))
                            Record(state.Id, FlightEvent.Plan(version, state.Steps.Select(s => s.Task.Id).ToArray(),
                                state.Steps.SelectMany(s => s.Task.DependsOn.Select(d => $"{d}->{s.Task.Id}")).ToArray()));
                    }
                    eventCount = state.Events.Length;
                    ObjectiveTasks.Text = string.Join("\n", state.Steps.Select(s =>
                        $"{s.Task.Id} · {s.Task.Status}{(s.Assigned is { } who ? $" · {who}" : "")}" +
                        (s.Task.DependsOn.Length > 0 ? $" · after {string.Join(", ", s.Task.DependsOn)}" : "")));
                    ObjectiveChanged?.Invoke(owner.Id, state);
                }

                var codeSteps = store.Load<Dictionary<string, CodeStep>>(CodeStepsKey(current.Id), []);
                var options = new ObjectiveOptions(
                    Run: (provider, step, prompt, schema, ct) => RunObjectiveStepAsync(owner, current.Id, code, provider, step, prompt, schema, codeSteps, ct),
                    Lease: LeaseFor,
                    Limit: (provider, step) => ObjectiveCallLimit(code, provider, step),
                    Bias: (provider, role) =>
                    {
                        var (executor, capability, now) = (RouteStats.Key(provider.Agent, provider.Model), SwarmCapability(role), DateTimeOffset.Now);
                        return RouteStats.Current.Rested(executor, capability, now) ? double.NegativeInfinity
                            : (RouteStats.Current.Score(executor, capability, now) - 0.5) * 6;
                    },
                    Observed: (provider, step, error, ms, tokens) => RecordOutcome(RouteStats.Key(provider.Agent, provider.Model), SwarmCapability(step.Role),
                        error is null, error is null && codeSteps.ContainsKey(step.Task.Id),
                        error is null ? FailureKind.None : RouteFailure.Classify(new InvalidOperationException(error)), ms / 1000.0, tokens),
                    Planner: providers.FirstOrDefault(p => p.Agent == Agent.Ultron)?.Name,
                    PlanGuidance: code ? "Implementation tasks run in their own isolated Git worktree of the project and may change files there; " +
                        "give parallel implementation tasks separate files so their changes merge cleanly. Routine and review tasks are read-only and see only the supplied context." : null,
                    Manual: plan.Execution == "Manual",
                    MaxCalls: plan.MaxCalls, MaxTokens: plan.MaxTokens, MaxCloudCalls: localOnly ? 0 : plan.MaxCloudCalls,
                    Leadership: leadership,
                    Decided: d => Record(current.Id, FlightEvent.Decide(d.Role, d.Chosen ?? "none", d.Ranked.Select(v => v.Id).ToArray(),
                        d.Rejected.Select(r => $"{r.Id}: {r.Rejected}").ToArray())));
                var engine = new ObjectiveWorkflow(providers, snapshot.Mode,
                    (agent, prompt, schema, ct) => Coordinator.ExecuteAsync(agent, agent == Agent.Ollama ? model : null,
                        "Objective", prompt, [], schema, Workspace, _ => { }, RecordAssignment, ct),
                    Save, usage.ToArray(), Math.Clamp(ResourceGovernor.Shared.Limits.MaxParallel, 1, ObjectiveWorkflow.MaxConcurrency),
                    code ? TimeSpan.FromMinutes(15) : null, context is null ? [] : previous?.Events, options);
                liveObjectives[owner.Id] = engine;
                liveProviderNames[owner.Id] = providers.Select(p => p.Name).ToArray();
                var started = DateTimeOffset.Now;
                try { await engine.RunAsync(current, cancellation.Token); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                finally { liveObjectives.Remove(owner.Id); liveProviderNames.Remove(owner.Id); }
                Record(current.Id, FlightEvent.Cost(current.Calls, current.ReportedTokens, current.CloudCalls, (long)(DateTimeOffset.Now - started).TotalMilliseconds));
                Record(current.Id, FlightEvent.Result($"{current.Status} · plan v{current.PlanVersion} · {DescribeRunLeadership(current, policy)}"));

                if (current.Status is "Completed" or "Partial" or "Needs independent review" or "Needs correction")
                {
                    foreach (var step in current.Steps.Where(s => s.Task.Status == "Done"))
                        ProjectMemory.Add(store, family, "finding", $"{step.Task.Title}: {step.Task.Result![..Math.Min(600, step.Task.Result!.Length)]}", step.Assigned ?? "agent", step.Task.Id);
                    if (current.Answer is { } answer) ProjectMemory.Add(store, family, "artifact", answer[..Math.Min(1500, answer.Length)], current.AuthorName ?? "agent");
                }
                if (code && current.Status is not ("Interrupted" or "Running" or "Planning" or "Awaiting approval"))
                    await IntegrateCodeStepsAsync(owner, current, codeSteps, family);

                var status = $"{current.Status} · {current.Calls} calls ({current.CloudCalls} cloud) · {current.ReportedTokens:N0} reported tokens";
                var details = string.Join("\n", current.Steps.Select(s =>
                    $"{s.Task.Id} · {s.Task.Status} · {s.Assigned ?? s.Provider?.ToString()}\n{s.Task.Result}"));
                var summary = string.Join("\n\n", new[] { status, current.Answer, current.Feedback, details }
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
                AddEntry(new Entry("AgentDeck · Orchestrate", summary, []));
                ComposerStatus.Text = current.Status == "Awaiting approval" ? "Plan ready. Check the assignments in Mission Control, then Approve." : status;
            }
            finally
            {
                objectiveStops.Remove(owner.Id);
                EndRun(owner.Id);
                ProjectsList.IsEnabled = !ChatListLocked;
            }
        }
        catch (Exception ex) { ComposerStatus.Text = ShortError(ex); }
    }

    internal static string SwarmCapability(ObjectiveRole role) => "swarm-" + role.ToString().ToLowerInvariant();

    /// <summary>Every swarm call asks the resource governor first. Models on this PC are local work sized by their file;
    /// cloud agents and paired PCs only count toward the parallel limit, since their own machine does the work.</summary>
    private async Task<IDisposable?> LeaseFor(ObjectiveProvider provider, CancellationToken ct)
    {
        var model = provider.Model ?? (provider.Agent == Agent.Ultron ? roster.Models.FirstOrDefault(m => m.Name == UltronSettings.Model) : null);
        var local = model is { Source: "local" } || provider.Agent == Agent.Ultron;
        return await ResourceGovernor.Shared.AdmitAsync(new ResourceNeed(provider.Name, local,
            local && model is { Bytes: > 0 } ? model.Bytes / 1e9 * 1.15 + 1 : 0, local ? 2 : 0, model?.Name), ct);
    }

    private async Task<AgentResult> RunObjectiveStepAsync(Project owner, string runId, bool code, ObjectiveProvider provider, ObjectiveStep? step,
        string prompt, object? schema, Dictionary<string, CodeStep> codeSteps, CancellationToken ct)
    {
        ResourceGovernor.Covered.Value = provider.Model is { Source: "local" } || provider.Agent == Agent.Ultron; // the lease above already admitted this call
        // A named cloud model ("Claude Opus 5.5") runs as exactly that model; the harness default otherwise. Flows only to this call.
        if (provider.Agent == Agent.Claude) ClaudeClient.Model.Value = provider.CloudModel;
        else if (provider.Agent == Agent.Codex) CodexClient.Model.Value = provider.CloudModel;
        if (code && step is { Role: ObjectiveRole.Implementation })
            return await RunCodeStepAsync(owner, runId, provider, step, prompt, codeSteps, ct);
        var ask = provider.Persona is { Length: > 0 } persona ? $"You are {provider.Name}, a specialist agent on this project. {persona}\n\n{prompt}" : prompt;
        var stage = step is null ? "Objective" : $"Objective · {step.Task.Id}";
        using var tools = ObjectiveToolSession(owner, code, provider, step, schema, prompt, ct);
        if (tools is not null) WorkspaceSession.Current.Value = tools; // AsyncLocal: flows only to this call
        return await Coordinator.ExecuteAsync(provider.Agent, provider.Model, stage, ask, [], schema, Workspace, _ => { }, RecordAssignment, ct);
    }

    /// <summary>The tool session for a local model working on one team task, or null when the call gets no tools. Without one the
    /// Coordinator sends a local model to the browse-only loop or plain chat, so it could not download or read files. Only a task
    /// gets tools: planning, review and synthesis write text, and code runs promise the planner that non-implementation tasks are
    /// read-only. Needs come from the task itself, because the prompt around it repeats the whole objective and the agent's role.
    /// shortcut: parallel local browser tasks share the one Browser tab; serialize browser tools here if they collide.</summary>
    internal WorkspaceSession? ObjectiveToolSession(Project owner, bool code, ObjectiveProvider provider, ObjectiveStep? step, object? schema, string goal, CancellationToken ct)
    {
        if (schema is not null || WorkspaceSession.Current.Value is not null || ObjectiveToolNeeds(code, provider, step) is not { } needs) return null;
        var agent = agentProfiles.FirstOrDefault(a => a.Id == provider.AgentId);
        var settings = Effective();
        WorkspaceSession session = null!;
        session = new WorkspaceSession
        {
            Root = owner.Root, ProjectId = owner.Id, AgentId = agent?.Id, ConnectionIds = agent?.Connections, Goal = goal, Needs = needs,
            Permission = settings.PermissionMode, CodeMode = settings.CodeMode, Stop = ct, IsReadOnly = () => AgentReadOnly(session),
            Approve = (title, detail, ask) => Dispatcher.InvokeAsync(() => ApproveForAsync(session, title, detail, ask)).Task.Unwrap(),
            Invoke = (name, args, ict) => Dispatcher.InvokeAsync(() => WorkspaceTool(name, args, session, ict)).Task.Unwrap(),
        };
        return session;
    }

    /// <summary>What a local model needs tools for on this team task, or null when it works from text alone.</summary>
    private static TaskNeeds? ObjectiveToolNeeds(bool code, ObjectiveProvider provider, ObjectiveStep? step) =>
        !code && step is not null && provider is { Agent: Agent.Ollama, Model: not null } && TaskNeeds.Analyze($"{step.Task.Title}\n{step.Task.Objective}", null, false) is { Tools: true } needs ? needs : null;

    /// <summary>A local tool task gets the time a normal chat gives the same work, because downloads and approval cards count against it.</summary>
    internal static TimeSpan? ObjectiveCallLimit(bool code, ObjectiveProvider provider, ObjectiveStep? step) =>
        ObjectiveToolNeeds(code, provider, step) is { } needs ? RunLimit(false, needs) : null;

    private static readonly JsonElement EditSchema = JsonDocument.Parse("""
        {"type":"object","properties":{"summary":{"type":"string"},"files":{"type":"array","items":{"type":"object","properties":{
          "path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"],"additionalProperties":false}}},
        "required":["summary","files"],"additionalProperties":false}
        """).RootElement.Clone();

    /// <summary>One implementation task in its own worktree. A local model with tools edits through the sandbox itself; other agents
    /// stay read-only and return whole files, which the same sandbox writes (so its path, build-file and size rules still apply).</summary>
    private async Task<AgentResult> RunCodeStepAsync(Project owner, string runId, ObjectiveProvider provider, ObjectiveStep step, string prompt,
        Dictionary<string, CodeStep> codeSteps, CancellationToken ct)
    {
        var root = owner.Root!;
        if (codeSteps.Remove(step.Task.Id, out var stale)) await GitWorkspace.TryRemoveAsync(root, stale.Worktree, WorktreeStorage); // a retry starts clean
        var worktree = await GitWorkspace.CreateAtHeadAsync(root, await GitWorkspace.HeadCommitAsync(root, ct), WorktreeStorage, ct);
        try
        {
            var box = new WorkerSandbox(worktree, WorktreeStorage, owner.Validation);
            AgentResult result;
            if (provider.Model is { } model && LocalWorker.Supports(model))
                result = await LocalWorker.RunAsync(model, box, step.Task with { Objective = prompt[..Math.Min(6000, prompt.Length)] }, [], line => Log($"{step.Task.Id} · {line}"), ct);
            else
            {
                var mentioned = box.List("").Split('\n').Select(l => l.Trim()).Where(f => f.Length > 0 &&
                        (prompt.Contains(f, StringComparison.OrdinalIgnoreCase) || prompt.Contains(Path.GetFileName(f), StringComparison.OrdinalIgnoreCase)))
                    .Take(4).Select(f => { try { return $"--- {f}\n{box.Read(f)}"; } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException) { return ""; } });
                var ask = $"""
                    {prompt}

                    You are changing a copy of the project's Git repository. Reply with only JSON: a summary and the files to write,
                    each with its path relative to the repository root and its complete new content (a listed file is replaced whole).
                    Change only what this task needs. Build and project definition files cannot be changed.
                    Project files:
                    {box.List("")}
                    {string.Join("\n", mentioned)}
                    """;
                var reply = await Coordinator.ExecuteAsync(provider.Agent, provider.Model, $"Objective · {step.Task.Id}", ask, [], EditSchema, worktree, _ => { }, RecordAssignment, ct);
                using var edits = JsonDocument.Parse(Coordinator.UnwrapJson(reply.Text));
                foreach (var file in edits.RootElement.Get("files").Items().Take(20))
                    box.Write(file.Str("path") ?? "", file.Str("content") ?? throw new InvalidOperationException("A file edit had no content."));
                result = reply with { Text = edits.RootElement.Str("summary") ?? "" };
            }
            string? commit = null;
            if (box.Changed.Count > 0)
            {
                await GitWorkspace.CommitAsync(worktree, WorktreeStorage, $"agentdeck swarm {step.Task.Id}: {step.Task.Title}", box.Changed, ct);
                commit = await GitWorkspace.HeadCommitAsync(worktree, ct);
            }
            codeSteps[step.Task.Id] = new CodeStep(worktree, commit, box.Changed.ToArray());
            store.Save(CodeStepsKey(runId), codeSteps);
            return result with { Text = $"{result.Text}\nChanged files: {(box.Changed.Count == 0 ? "none" : string.Join(", ", box.Changed))}" };
        }
        catch
        {
            await GitWorkspace.TryRemoveAsync(root, worktree, WorktreeStorage);
            throw;
        }
    }

    /// <summary>Applies each finished task's commit one at a time in a fresh worktree, so no task overwrites another; a conflicting
    /// task is left out and reported. The project's validation command runs on the combined result before the user reviews it.</summary>
    private async Task IntegrateCodeStepsAsync(Project owner, ObjectiveRun run, Dictionary<string, CodeStep> codeSteps, string family)
    {
        var root = owner.Root!;
        var finished = run.Steps.Where(s => s.Task.Status == "Done" && codeSteps.TryGetValue(s.Task.Id, out var c) && c.Commit is not null)
            .OrderBy(s => s.Finished).ToArray();
        try
        {
            if (finished.Length == 0) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
            var head = await GitWorkspace.HeadCommitAsync(root, timeout.Token);
            var integration = await GitWorkspace.CreateAtHeadAsync(root, head, WorktreeStorage, timeout.Token);
            var applied = new List<string>();
            var conflicts = new List<string>();
            var changed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var step in finished)
            {
                var item = codeSteps[step.Task.Id];
                try
                {
                    await GitWorkspace.CherryPickAsync(integration, WorktreeStorage, item.Commit!, timeout.Token);
                    applied.Add(step.Task.Id);
                    changed.UnionWith(item.Changed);
                }
                catch (InvalidOperationException ex)
                {
                    conflicts.Add($"{step.Task.Id}: {ShortError(ex)}");
                    ProjectMemory.Add(store, family, "issue", $"Swarm task {step.Task.Id} conflicted with other tasks' changes and was left out: {ShortError(ex)}", "AgentDeck", step.Task.Id);
                }
            }
            var report = new System.Text.StringBuilder($"Integrated {applied.Count} of {finished.Length} code tasks: {string.Join(", ", applied)}");
            if (conflicts.Count > 0) report.Append("\nLeft out after a conflict:\n- " + string.Join("\n- ", conflicts));
            if (applied.Count > 0)
            {
                var box = new WorkerSandbox(integration, WorktreeStorage, owner.Validation);
                if (box.Validation is not null)
                {
                    var (exit, output) = await box.ValidateAsync(timeout.Token);
                    report.Append($"\n\nValidation `{box.Validation}` exited {exit}\n{output[^Math.Min(1500, output.Length)..]}");
                }
                else report.Append("\n\nNo validation command is set for this project, so the combined changes were not tested. Set one in the project tools.");
                await GitWorkspace.UnstageCommitsAsync(integration, WorktreeStorage, head, timeout.Token);
                var review = await GitWorkspace.ReviewAsync(integration, timeout.Token);
                report.Append($"\n\nWorktree: {integration}\n\n{review[..Math.Min(12000, review.Length)]}");
                AddReview(new Entry("AgentDeck · Review swarm changes", report.ToString(), []), integration, run.Context[..Math.Min(200, run.Context.Length)],
                    changed.ToList(), (root, head, null, $"objective-review:{run.Id}"));
            }
            else
            {
                await GitWorkspace.TryRemoveAsync(root, integration, WorktreeStorage);
                AddEntry(new Entry("AgentDeck · Swarm changes", report.ToString(), []));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { AddEntry(new Entry("AgentDeck · Swarm changes", "Integration failed: " + ShortError(ex), [])); }
        finally
        {
            foreach (var item in codeSteps.Values) await GitWorkspace.TryRemoveAsync(root, item.Worktree, WorktreeStorage);
            store.Save(CodeStepsKey(run.Id), new Dictionary<string, CodeStep>());
        }
    }

    // Gemini CLI and Grok Build join when installed: read-only, one-shot agents that suit research and drafting steps.
    // Several local models can join: the chosen one first, then the largest others, each a slot of its own.
    internal static (ObjectiveProvider[] Providers, LocalModel? Model) SelectObjectiveProviders(Settings settings, Roster roster, bool gemini = false, bool grok = false, bool ultron = false)
    {
        var chosen = settings.LocalModel ?? "qwen3.5:9b";
        var locals = settings.LocalPaused ? [] : roster.Models.Where(m => m.Completion && !m.Name.Contains("embed", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.Id == chosen || m.Name == chosen).ThenByDescending(m => m.Parameters).Take(3).ToArray();
        var model = locals.FirstOrDefault(m => m.Id == chosen || m.Name == chosen) ?? locals.FirstOrDefault();
        var providers = new List<ObjectiveProvider>();
        if (roster.Codex && !settings.CodexPaused) providers.Add(new(Agent.Codex, "Codex"));
        if (roster.Claude && !settings.ClaudePaused && settings.ClaudeCreditsOff) providers.Add(new(Agent.Claude, "Claude Code"));
        foreach (var local in locals)
            providers.Add(new(Agent.Ollama, local.Source == "local" ? local.Name : $"{local.Name} on {local.Device}", local));
        if (ultron) providers.Add(new(Agent.Ultron, "Ultron"));
        if (gemini) providers.Add(new(Agent.Gemini, "Gemini CLI"));
        if (grok) providers.Add(new(Agent.Grok, "Grok Build"));

        return (providers.Where(p => ModeAllows(settings, p.Agent)).ToArray(), model);
    }

    internal static bool ModeAllows(Settings settings, Agent agent) => settings.Mode switch
    {
        "GPT only" => agent == Agent.Codex,
        "Claude only" => agent == Agent.Claude,
        "Manual assignment" => agent == settings.ManualAgent,
        _ => true
    };
}
