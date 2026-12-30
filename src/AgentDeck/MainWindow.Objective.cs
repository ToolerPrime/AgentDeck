using System.IO;
using System.Text.Json;
using System.Windows;

namespace AgentDeck;

public partial class MainWindow
{
    private static string ObjectiveKey(string projectId) => $"objective:{projectId}";
    private static string CodeStepsKey(string runId) => $"objective-code:{runId}";
    private static string RunLeadershipKey(string runId) => $"objective-lead:{runId}";
    private static string RunModeKey(string runId) => $"objective-mode:{runId}";

    /// <summary>A swarm implementation task's isolated worktree and the commit it left there. Integrated: already put up for review,
    /// and kept only so a task that starts after a resume can still build on it.</summary>
    internal sealed record CodeStep(string Worktree, string? Commit, string[] Changed, bool Integrated = false);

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
    internal bool IsLocalOnly(string id) => GoingDark.Turn.Local(id, settings.GoingDark || darkRuns.ContainsKey(id), id.Length > 0 && ChatLocalOnly(id));
    internal bool ChatLocalOnly(string id) => localOnlyChats.Contains(id) || RunSettingsFor(id).Execution == "Local only" || RoutingRules(id)?.Local == LocalPolicy.Strict;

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

    /// <summary>Whether an instruction added now can reach a task: a run is executing, or the saved one still has work left.
    /// A finished run takes none, and the next request starts a new run without it.</summary>
    internal bool TakesInstruction(string projectId) => liveObjectives.ContainsKey(projectId) ||
        store.Load<ObjectiveRun?>(ObjectiveKey(projectId), null) is { } saved && ObjectiveWorkflow.Resumable(saved);

    internal void PauseObjective(string projectId)
    {
        if (objectiveStops.TryGetValue(projectId, out var stop)) stop.Cancel();
    }

    private int objectivesRunning; // a rented GPU is not idle while one runs

    /// <summary>Starts a team run (context is the request) or resumes the saved one (context is null). mode is the mode the chat settled on
    /// for this request; without it a new run works it out from the mode chip and the request text.</summary>
    private async Task RunObjectiveAsync(Project owner, string? context, string? mode = null)
    {
        using var turn = context is not null && GoingDark.Turn.Owner == owner.Id ? null : new GoingDark.Turn(owner.Id, settings.GoingDark);
        objectivesRunning++;
        try { await RunObjectiveCoreAsync(owner, context, mode); }
        finally { objectivesRunning--; }
    }

    /// <summary>Whether a team run's implementation tasks edit copies of the project: only in a Git folder, and never in Ask, which answers without edits.</summary>
    internal static bool TeamEdits(string? mode, string? root) =>
        mode != "Ask" && root is not null && (Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git")));

    /// <summary>The mode a team task's tools act in: the one its run started in, so a mode chosen later for another chat cannot make a running
    /// team stop asking. Turning the mode down still counts at once. A run saved before the mode was kept has none and follows the chip.</summary>
    internal static string TeamMode(string? started, string now, string? root) =>
        ChatMode(started is null || started == "Full" && now != "Full" ? now : started, root);

    private async Task RunObjectiveCoreAsync(Project owner, string? context, string? mode)
    {
        string key = ObjectiveKey(owner.Id);
        try
        {
            // The OS releases this lease even if the application is terminated.
            using var lease = new FileStream(Path.Combine(data, $"objective-{owner.Id}.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            var previous = store.Load<ObjectiveRun?>(key, null);
            if (context is null && (previous is null || !ObjectiveWorkflow.Resumable(previous)))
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
            var snapshot = WithoutProjectRules(() => Effective()); // local-only and over-limit providers count as paused here too; the plan below applies the project's own rules
            var ultron = UltronSettings;
            // A project with assigned agents is an orchestration chat: those agents are the only workers. Otherwise the scheduler draws
            // its pool from the roster. Who leads, advises and reviews follows one set of rules for both (LeadRun).
            var assigned = ProjectRoster(owner);
            var team = WithoutProjectRules(() => assigned.Length > 0 || TeamScoped(owner.Id)
                ? PlanTeam(assigned, policy, snapshot, localOnly, owner.Id) : PlanPool(policy, snapshot, localOnly));
            if (team.Refusal is { } refusal)
            {
                foreach (var line in team.Notes) Note(line);
                Note(refusal);
                ComposerStatus.Text = refusal;
                return;
            }
            var providers = team.Providers;
            var model = providers.FirstOrDefault(p => p.Model is not null)?.Model;
            var leadership = team.Leadership;
            var leadNotes = team.Notes;
            if (providers.Length == 0)
            {
                ComposerStatus.Text = "No eligible providers. Check Settings and refresh provider health.";
                return;
            }
            if (context is not null) nextRunLeadership.Remove(owner.Id); // a one-run choice is used by this run only
            foreach (var line in leadNotes) Note(line);

            var family = FamilyOf(owner.Id) ?? owner.Id;
            // BuildContext already included the family goal and project memory. Resume keeps the original snapshot.
            var current = context is null ? previous! : new ObjectiveRun(Guid.NewGuid().ToString("N"), context, [], []);
            if (context is not null) store.Save(RunLeadershipKey(current.Id), policy);
            if (context is not null && previous is not null)
                store.Save($"objective-run:{previous.Id}", previous);
            // The chat's mode is read once and kept with the run, so Resume and Approve plan act as the run began. Full with no folder, or for a
            // request that changes no files, is Ask, as in a normal chat. A run saved before modes were kept has none: it edits and asks as it did.
            var runMode = context is null ? store.Load<string?>(RunModeKey(current.Id), null)
                : mode ?? ChatMode(settings.PermissionMode, owner.Root, TaskNeeds.Analyze(Prompt.Text, Goal?.EndGoal ?? TaskNeeds.PreviousTask(entries), false).Edits);
            if (context is not null) store.Save(RunModeKey(current.Id), runMode);
            var code = TeamEdits(runMode, owner.Root);
            // One download or browser task may take 30 minutes (RunLimit), so the run around it needs longer. Calls, tokens and cloud calls are capped separately.
            using var cancellation = new CancellationTokenSource();
            objectiveStops[owner.Id] = cancellation;
            var chat = BeginRun(owner, entries, cancellation, true);
            // A team run is saved like any run, so the board can show how it ended.
            var asked = context is null ? runs.FirstOrDefault(r => r.Id == current.Id)?.Objective ?? "" : TextSafety.Clean(Prompt.Text.Trim());
            var record = new RunRecord(current.Id, owner.Id, asked[..Math.Min(180, asked.Length)], "Running", DateTimeOffset.Now, "Team", DateTimeOffset.Now);
            using var runClock = new CardClock(chat, cancellation, TimeSpan.FromMinutes(90)); // a card that waits on the person does not use up the run
            if (localOnly) DelegationChain.LocalOnlyRun.Value = true; // a local-only leadership policy counts like a local-only chat
            WattsEvent("thinking", current.Id);
            DelegationChain.StoppedRun.Value = policy.Stopped; // a one-run "without Claude" is already used up above, so BeginRun cannot see it
            ProjectsList.IsEnabled = false;
            try
            {
                UpdateRun(record); // inside the try: a failed save must still end the run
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
                    ExecutionStatus.Text = $"{state.Status} · {state.Calls}/{plan.MaxCalls * (1 + state.Extra)} calls";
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
                var states = new System.Collections.Concurrent.ConcurrentDictionary<string, StepState>();
                // An agent on Auto whose plan ran out during this run: the local model that does its work from then on.
                var standIns = new System.Collections.Concurrent.ConcurrentDictionary<string, ObjectiveProvider>();
                var spare = WithoutProjectRules(() => RunPool(snapshot, localOnly));
                ObjectiveProvider Seat(ObjectiveProvider p) => standIns.GetValueOrDefault(p.Name, p);
                var options = new ObjectiveOptions(
                    Run: async (worker, step, prompt, schema, ct) =>
                    {
                        var provider = Seat(worker);
                        Task<AgentResult> Step(CancellationToken stop) => RunObjectiveStepAsync(owner, current.Id, code, localOnly, provider, step, prompt + ProjectMemory.Handoff(store, family, cloud: !localOnly), schema, current.Steps, codeSteps, states, stop);
                        try { return await (ObjectiveCallLimit(code, provider, step) is { } limit ? WithinAsync(chat, limit, Step, ct) : Step(ct)); }
                        catch (Exception ex) when (LimitHandoff.IsUsageLimit(ex.Message) && agentProfiles.Any(a => a.Id == worker.AgentId && Thinker.Parse(a.Thinker) is { Auto: true })
                            && StandIn(provider, spare, snapshot, policy) is { } local)
                        {
                            standIns[worker.Name] = local;
                            throw new InvalidOperationException($"{Watts.Shown(provider.Agent)}{CarriesOn}{local.Model!.Name} for the rest of this run."); // the task is tried again, now on that model
                        }
                    },
                    Lease: (worker, ct) => LeaseFor(Seat(worker), ct),
                    // A tool task can wait on a card, so its time is kept above, by a clock a card pauses, and not by the scheduler. Text calls keep the scheduler's limit.
                    Limit: (provider, step) => ObjectiveCallLimit(code, Seat(provider), step) is null ? null : Timeout.InfiniteTimeSpan,
                    Bias: (worker, role) =>
                    {
                        var provider = Seat(worker);
                        var (executor, capability, now) = (RouteStats.Key(provider.Agent, provider.Model), SwarmCapability(role), DateTimeOffset.Now);
                        return RouteStats.Current.Rested(executor, capability, now) ? double.NegativeInfinity
                            : (RouteStats.Current.Score(executor, capability, now) - 0.5) * 6 + (snapshot.PreferSubscriptions && provider.Agent is Agent.Codex or Agent.Claude ? PlansFirst : 0);
                    },
                    Observed: (worker, step, error, ms, tokens) => { var provider = error?.Contains(CarriesOn) == true ? worker : Seat(worker); RecordOutcome(RouteStats.Key(provider.Agent, provider.Model), SwarmCapability(step.Role),
                        error is null, error is null && (codeSteps.TryGetValue(step.Task.Id, out var made) && made.Changed.Length > 0 || states.TryGetValue(step.Task.Id, out var own) && own.Files.Length > 0),
                        error is null ? FailureKind.None : states.TryGetValue(step.Task.Id, out var failed) && failed.Executor == provider.Name && failed.Failure != FailureKind.None ? failed.Failure
                            : RouteFailure.Classify(new InvalidOperationException(error)), ms / 1000.0, tokens); },
                    Planner: team.Planner,
                    PlanGuidance: (code ? "Implementation tasks run in their own isolated Git worktree of the project and may change files there; " +
                        "give parallel implementation tasks separate files so their changes merge cleanly. Routine and review tasks never change the project's files. " : "") +
                        "A task that needs a web page, the project's files or a file from the web gets AgentDeck's tools for it when its objective says so plainly. " +
                        "To fetch a file, use one routine task that starts with the word Download and names the page or URL, the exact file, version and platform; it counts as done only when that file is saved and verified. Every other task has only the supplied context.",
                    Cannot: (provider, step) => CannotDo(code, Seat(provider), step) ?? ReadOnlyBlocker(code, Seat(provider), step), Tooled: (provider, step) => ObjectiveToolNeeds(code, Seat(provider), step) is not null, Workers: team.Workers,
                    // A code task works in its own copy of the project, which has its own record of changed files.
                    ToolsRan: id => codeSteps.ContainsKey(id) ? null : ToolUse.Text(states.TryGetValue(id, out var seen) ? seen.Ran : []), AutoContinue: plan.AutoContinue,
                    Proved: id => states.TryGetValue(id, out var judged) ? judged.Proof : null,
                    Manual: plan.Execution == "Manual",
                    MaxCalls: plan.MaxCalls, MaxTokens: plan.MaxTokens, MaxCloudCalls: localOnly ? 0 : plan.MaxCloudCalls,
                    Leadership: leadership,
                    Decided: d => Record(current.Id, FlightEvent.Decide(d.Role, d.Chosen ?? "none", d.Ranked.Select(v => v.Id).ToArray(),
                        d.Rejected.Select(r => $"{r.Id}: {r.Rejected}").ToArray())));
                var engine = new ObjectiveWorkflow(providers, snapshot.Mode,
                    (agent, prompt, schema, ct) => Coordinator.ExecuteAsync(agent, agent == Agent.Ollama ? model : null,
                        "Objective", prompt, [], schema, Workspace, _ => { }, RecordAssignment, ct),
                    // Effort Low..Max fixes the team size; Auto takes the user's pick, never more than the resource governor allows at once.
                    Save, usage.ToArray(), Smart.Agents(snapshot, Math.Clamp(Math.Min(snapshot.ObjectiveConcurrency, ResourceGovernor.Shared.Limits.MaxParallel), 1, ObjectiveWorkflow.MaxConcurrency)),
                    code ? TimeSpan.FromMinutes(15) : null, context is null ? [] : previous?.Events, options);
                liveObjectives[owner.Id] = engine;
                liveProviderNames[owner.Id] = providers.Select(p => p.Name).ToArray();
                var started = DateTimeOffset.Now;
                try { await engine.RunAsync(current, cancellation.Token); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                finally { liveObjectives.Remove(owner.Id); liveProviderNames.Remove(owner.Id); }
                Record(current.Id, FlightEvent.Cost(current.Calls, current.ReportedTokens, current.CloudCalls, (long)(DateTimeOffset.Now - started).TotalMilliseconds));

                if (current.Status is "Completed" or "Partial" or "Needs independent review" or "Needs correction")
                {
                    foreach (var step in current.Steps.Where(s => s.Task.Status == "Done"))
                        if (LessonBlocks().Replace(step.Task.Result ?? "", "").Trim() is { Length: > 0 } found) // LearnFromRun saves the lesson blocks as their own entries
                            ProjectMemory.Add(store, family, "finding", $"{step.Task.Title}: {found[..Math.Min(600, found.Length)]}", step.Assigned ?? "agent", step.Task.Id, localOnly);
                    if (current.Answer is { } answer) ProjectMemory.Add(store, family, "artifact", answer[..Math.Min(1500, answer.Length)], current.AuthorName ?? "agent", local: localOnly); // a local-only run's results stay out of cloud prompts
                    LearnFromRun(current, owner.Id, localOnly);
                    _ = SaveCheckpointAsync(owner, chat.Entries, null, [], current.AuthorName ?? "agent", current.Status, current);
                }
                if (code && current.Status is not ("Interrupted" or "Running" or "Planning" or "Awaiting approval"))
                {
                    var proofs = new Dictionary<string, Proof>();
                    var problem = await IntegrateCodeStepsAsync(owner, current, codeSteps, family, proofs);
                    if (proofs.Count > 0) Save(current with { Steps = current.Steps.Select(s => proofs.TryGetValue(s.Task.Id, out var p) ? s with { Proof = p } : s).ToArray() });
                    if (problem is not null) Save(NotIntegrated(current, problem));
                }
                Record(current.Id, FlightEvent.Result($"{current.Status} · plan v{current.PlanVersion} · {DescribeRunLeadership(current, policy)}"));

                var status = $"{current.Status} · {current.Calls} calls ({current.CloudCalls} cloud) · {current.ReportedTokens:N0} reported tokens";
                var details = string.Join("\n", current.Steps.Select(s =>
                    $"{s.Task.Id} · {s.Task.Status} · {s.Assigned ?? s.Provider?.ToString()}{(s.Tools is { } ran ? " · tools: " + ran : "")}{(s.Proof is { } proof ? "\n" + proof.Label : "")}\n{(s.Task.Result is { Length: > 3200 } full ? full[..3200] + " [truncated, the full result is in Mission Control]" : s.Task.Result)}"));
                var summary = string.Join("\n\n", new[] { status, current.Answer, current.Feedback, details }
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
                AddEntry(new Entry("AgentDeck · Orchestrate", summary, []));
                ComposerStatus.Text = current.Status == "Awaiting approval" ? "Plan ready. Check the assignments in Mission Control, then Approve." : status;
            }
            finally
            {
                objectiveStops.Remove(owner.Id);
                WattsEvent(current.Status switch { "Completed" when current.Steps.Any(s => s.Proof is { Checked: true }) && current.Steps.All(s => s.Proof is null or { Checked: true }) => "done-verified", "Failed" => "error", "Interrupted" => "cancel", _ => "done-unverified" }, current.Id); // another model accepting it is not proof
                try
                {
                    var proofs = current.Steps.Select(s => s.Proof).OfType<Proof>().ToArray();
                    UpdateRun(record with { Status = current.Status, Updated = DateTimeOffset.Now, Did = BoardRules.Did(chat.Used), Proof = proofs.FirstOrDefault(p => !p.Checked) ?? proofs.LastOrDefault() }); // one task not proven: neither is the run
                    MarkUnread(owner.Id, null);
                }
                finally
                {
                    EndRun(owner.Id);
                    ProjectsList.IsEnabled = !ChatListLocked;
                }
            }
        }
        catch (Exception ex) { ComposerStatus.Text = ShortError(ex); }
    }

    /// <summary>The field-guide, decision, finding and issue blocks in a run's finished tasks and its answer, each once.</summary>
    internal static string[] RunLessons(ObjectiveRun run) => run.Steps.Where(s => s.Task.Status == "Done").Select(s => s.Task.Result ?? "").Append(run.Answer ?? "")
        .SelectMany(text => LessonBlocks().Matches(text).Select(m => m.Value)).Distinct().ToArray();

    /// <summary>Saves a run's lessons and decisions the way a normal chat reply does. The blocks already saved for this run are kept,
    /// so an answer that repeats a task's block, or a resumed run, adds nothing twice.</summary>
    private void LearnFromRun(ObjectiveRun run, string projectId, bool localOnly)
    {
        var key = $"objective-learned:{run.Id}";
        var saved = store.Load<string[]>(key, []);
        var fresh = RunLessons(run).Except(saved).ToArray();
        if (fresh.Length == 0) return;
        try { Learn(string.Join("\n", fresh), projectId, localOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"Orchestrate lessons not saved: {ShortError(ex)}"); return; }
        store.Save(key, saved.Concat(fresh).ToArray());
    }

    internal static string SwarmCapability(ObjectiveRole role) => "swarm-" + role.ToString().ToLowerInvariant();

    /// <summary>Every swarm call asks the resource governor first. Models on this PC are local work sized by what they really take (ModelMemory);
    /// cloud agents and paired PCs only count toward the parallel limit, since their own machine does the work.</summary>
    private async Task<IDisposable?> LeaseFor(ObjectiveProvider provider, CancellationToken ct)
    {
        var model = provider.Model ?? (provider.Agent == Agent.Ultron ? roster.Models.FirstOrDefault(m => m.Name == UltronFor(provider.AgentId).Model) : null);
        var local = model is { Source: "local" } || provider.Agent == Agent.Ultron;
        var fits = local && model is { Bytes: > 0 } ? ModelMemory.Fits(model, provider.Agent == Agent.Ultron ? [32768, 24576, 16384] : [16384, 8192]) : [];
        // Ollama can keep part of a model in system memory; other servers on this PC decide that for themselves.
        var lease = await ResourceGovernor.Shared.AdmitAsync(new ResourceNeed(provider.Name, local, fits.Length > 0 ? fits[0].VramGb : 0, local ? 2 : 0, model?.Name)
            { Fits = fits, Layers = model is { ViaOllama: true } ? model.Layers : 0, Background = unattended.Value }, ct);
        if (model is not null && ResourceGovernor.Shared.FitFor(model.Name) is { GpuLayers: { } layers })
            Log($"{provider.Name} · {model.Name} keeps {layers} of {model.Layers + 1} layers on the graphics card, so the {ResourceGovernor.Shared.Limits.VramReserveGb:0.#} GB reserve stays free. It runs slower; the Performance profile keeps less free.");
        return lease;
    }

    /// <summary>What one task has achieved across its attempts: files it saved, where a stuck model left off, and why the last attempt failed.</summary>
    internal sealed class StepState
    {
        public VerifiedDownload[] Files = [];
        public ArtifactExpectation[] Expected = [];
        public string Handoff = "";
        public List<ToolUse> Ran = []; // every tool of every attempt, so a retry does not hide what was really looked at
        public FailureKind Failure;
        public Proof? Proof; // what AgentDeck saw of the last attempt
        public bool SentBack; // a task is sent back for want of proof once at most
        public WorkspaceSession? Last; // whose browser tab the next attempt goes on in
        public string? Executor; // who the failure belongs to
        public (string Model, string Why)? Missed; // the model behind it and what went wrong, for the lesson the next one writes
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, WorkspaceSession> stepSessions = []; // sessions of team tasks, found by the tool bridge of Codex, Claude and Hermes

    private async Task<AgentResult> RunObjectiveStepAsync(Project owner, string runId, bool code, bool localOnly, ObjectiveProvider provider, ObjectiveStep? step,
        string prompt, object? schema, ObjectiveStep[] steps, Dictionary<string, CodeStep> codeSteps, System.Collections.Concurrent.ConcurrentDictionary<string, StepState> states, CancellationToken ct)
    {
        // The last look before anything is sent: settings can change while a run waits, and a local address can be a gateway to the cloud.
        if (localOnly && LocalBlocker(provider) is { } leaves) throw new InvalidOperationException(leaves);
        ResourceGovernor.Covered.Value = provider.Model is { Source: "local" } || provider.Agent == Agent.Ultron; // the lease above already admitted this call
        // A named cloud model ("Claude Opus 5.5") runs as exactly that model; the harness default otherwise. Flows only to this call.
        if (provider.Agent == Agent.Claude) ClaudeClient.Model.Value = provider.CloudModel;
        else if (provider.Agent == Agent.Codex) CodexClient.Model.Value = provider.CloudModel;
        // The worker's identity stays apart from the task text, so a local code task can shorten the task without cutting the identity.
        var intro = provider.Persona is { Length: > 0 } persona ? $"You are {provider.Name}, a specialist agent on this project. {persona}\n\n" : "";
        var ask = prompt;
        // A code task runs inside the same session as any other text call, so its model starts with no connectors, no Chrome and no AgentDeck tools.
        var codeStep = code && step is { Role: ObjectiveRole.Implementation } && StepNeeds(code, step) is null;
        var stage = step is null ? "Objective" : $"Objective · {step.Task.Id}";
        var state = step is null ? new StepState() : states.GetOrAdd(step.Task.Id, _ => new());
        (string Model, string Why)? Missed() => state.Missed is { } last && last.Model != ModelLessons.Key(provider.Agent, provider.Model) ? last : null;
        using var tools = ObjectiveToolSession(owner, code, provider, step, schema, step is null ? "Follow the instructions in the supplied context exactly and return only what they ask for."
            : $"{step.Task.Title}\n{step.Task.Objective}\nAcceptance criteria: {step.Task.Acceptance}", ct, store.Load<string?>(RunModeKey(runId), null), localOnly, runId); // the mode this run started in
        if (tools is not null)
        {
            // Saved and checked by an earlier attempt at this same task, and still on disk unchanged; a file deleted or changed since is owed again.
            foreach (var file in state.Files.Where(ArtifactLedger.StillValid)) tools.RecordDownload(file);
            foreach (var item in state.Expected) tools.Expect(item);
            ask += state.Handoff;
            if (Missed() is { } missed) ask += ModelLessons.Ask(missed.Model, missed.Why);
            if (state.Last is { } last)
                foreach (var tab in browserTabs.Where(t => ReferenceEquals(t.Owner, last)).OrderBy(t => t.Claimed).ToArray()) Claim(tab, tools);
            state.Last = tools;
            if (tools.Allowed.Contains("read_messages"))
                ask += $"\n\nTeam inbox: you are {provider.Name}. read_messages shows notes other members of this run left you" +
                    (tools.IsReadOnly?.Invoke() == true ? "." : $", and post_message leaves one for \"all\" or one of: {string.Join(", ", (liveProviderNames.GetValueOrDefault(owner.Id) ?? []).Where(n => n != provider.Name))}.");
            WorkspaceSession.Current.Value = tools; // AsyncLocal: flows only to this call
            stepSessions[tools.Id] = tools;
            if (provider.Agent == Agent.Codex && tools.Offers) // a text call has nothing to approve or ask, and keeps the approval policy it had without a session
            {
                CodexClient.McpApproval.Value = (request, ict) => Dispatcher.InvokeAsync(() => CodexMcpApproval(tools, request, ict)).Task.Unwrap();
                CodexClient.UserInput.Value = (request, ict) => Dispatcher.InvokeAsync(() => CodexUserInput(tools, request, ict)).Task;
            }
        }
        try
        {
            // The scheduler never gives a Read only agent a code task (Cannot); this is the last look before files are written and the validation command runs.
            if (codeStep && ReadOnlyBlocker(code, provider, step!) is { } readOnly) throw new InvalidOperationException($"{provider.Name} {readOnly}.");
            // A long profile must not push a text task past a small local model's window: keep its start, as a code task does.
            if (!codeStep && provider.Model is { Source: "local" } small && LocalCodePrompt(intro, "") is { LeftOut: { } dropped } cut &&
                (intro.Length + ask.Length) / 4 is var tokens && tokens > OllamaClient.PlannedContext(small, tokens) - 3072)
            {
                intro = cut.Text;
                Log($"{stage} · {provider.Name} is a local model with limited room, so it works without {dropped}.");
            }
            var result = codeStep ? await RunCodeStepAsync(owner, runId, provider, step!, intro, ask, steps, codeSteps, ct)
                : await Coordinator.ExecuteAsync(provider.Agent, provider.Model, stage, intro + ask, [], schema, Workspace, _ => { }, RecordAssignment, ct);
            // Each task proves its own download. A page that was read, or a file another task saved, is not this task's file.
            if (step is not null && OwesDownload(code, step) && tools?.DownloadMissing != false)
                throw new DownloadVerificationException($"No file was downloaded and verified in this task{(tools is { Downloads.Length: > 0 } ? " (missing: " + string.Join(", ", tools.MissingArtifacts.Select(m => m.ToString())) + ")" : "")}, so it is not done. {provider.Name} answered: {result.Text[..Math.Min(300, result.Text.Length)]}");
            if (schema is null && step is not null)
            {
                var changed = codeStep && codeSteps.TryGetValue(step.Task.Id, out var made) ? made.Changed : null;
                var answer = changed is null ? result.Text : result.Text.Split("\nChanged files: ")[0];
                // A code task that changed files is judged later, by the check on the combined result.
                state.Proof = changed is { Length: > 0 } || changed is null && tools is null ? null
                    : await ProofOfWork.CheckAsync(new(tools?.ToolNeeds ?? tools?.Needs ?? TextOnly, answer, tools, changed), ct);
                if (state.Proof is { SendBack: true } owed && !state.SentBack && !ct.IsCancellationRequested && step.Attempts < ObjectiveWorkflow.MaxAttempts
                    && (changed is not null ? tools is null || ProofOfWork.MaySendBackCopy(tools) : ProofOfWork.MaySendBack(tools!, provider.Agent)))
                {
                    state.SentBack = true;
                    state.Handoff = changed is not null ? "\n\nAn earlier attempt said it was done but changed no file. Make the change, or say plainly why it cannot be made."
                        : tools!.Checkpoint(owed.Text);
                    throw new UnexecutedToolTaskException($"Not proven: {owed.Text}.");
                }
            }
            if (Missed() is { } taught && ModelLessons.Split(result.Text) is { Lesson: not null, Text.Length: > 0 } split)
            {
                result = result with { Text = split.Text };
                await Dispatcher.InvokeAsync(() => TeachModel(taught.Model, split.Lesson, ModelLessons.Key(provider.Agent, provider.Model), owner.Id, localOnly));
            }
            if (schema is null && provider.AgentId != null && MemoryBlocks().IsMatch(result.Text))
            {
                var shared = MemoryBlocks().Replace(result.Text, "").Trim();
                if (shared.Length == 0) throw new InvalidOperationException("The worker returned only private memory and no task result.");
                if (agentProfiles.FirstOrDefault(a => a.Id == provider.AgentId) is { } member)
                    try
                    {
                        // A saved project team keeps its own notes. An agent put on a chat without one keeps its own MEMORY.md, as in its chats.
                        if (TeamScoped(owner.Id)) RememberTeam(member, result.Text, owner.Id);
                        else Remember(member, result.Text);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"{stage} · Memory not saved: {ShortError(ex)}"); } // a locked notes file must not lose the task result
                result = result with { Text = shared };
            }
            if (schema is null && tools?.NotDone(tools.ToolNeeds ?? tools.Needs) is { } refused)
                result = result with { Text = result.Text + $"\n\n[AgentDeck: {refused} was refused or failed and no action worked, so nothing this task says it changed was changed.]" };
            else if (schema is null && tools?.LastInputUnchanged == true)
                result = result with { Text = result.Text + "\n\n[AgentDeck: nothing changed on screen after this task's last mouse or keyboard input, so what it says it did there is unverified.]" };
            return result;
        }
        catch (Exception ex)
        {
            (state.Failure, state.Executor) = (RouteFailure.Classify(ex), provider.Name);
            state.Missed = RouteFailure.Blames(state.Failure) ? (ModelLessons.Key(provider.Agent, provider.Model), ShortError(ex)) : null;
            if (ex is StalledException && tools is not null && !codeStep) state.Handoff = tools.Checkpoint(RouteFailure.Label(FailureKind.Stalled)); // a code task's retry starts from a clean copy, with nothing to continue
            throw;
        }
        finally
        {
            if (tools is not null) { foreach (var use in tools.Ran) ToolUse.Add(state.Ran, use); if (tools.NativeCalls > 0) ToolUse.Add(state.Ran, new("built-in tools", tools.NativeCalls, 0)); state.Files = tools.Downloads; state.Expected = tools.Expected; stepSessions.TryRemove(tools.Id, out _); }
        }
    }

    /// <summary>The tool session for one team task, or null when the call works from text alone. Only a task gets tools: planning, review
    /// and synthesis write text. Needs come from the task itself, because the prompt around it repeats the whole objective and the agent's
    /// role. Each session has its own browser tab. Hermes and Ultron only run inside a session, so theirs exists for text calls too, with no tools in it. A local model gets the same
    /// empty session: without one its chat falls back to the browser-only loop, which would let a planning or review call act.
    /// Codex and Claude get it too: with no session they start with every connector, the person's Chrome when that switch is on, and all of AgentDeck's own tools.</summary>
    internal WorkspaceSession? ObjectiveToolSession(Project owner, bool code, ObjectiveProvider provider, ObjectiveStep? step, object? schema, string goal, CancellationToken ct, string? runMode = null, bool localOnly = false, string? runId = null)
    {
        if (WorkspaceSession.Current.Value is not null) return null;
        var needs = schema is null ? ObjectiveToolNeeds(code, provider, step) : null;
        if (needs is null && provider.Agent is not (Agent.Hermes or Agent.Ultron or Agent.Ollama or Agent.Codex or Agent.Claude)) return null;
        var text = needs is null;
        var agent = agentProfiles.FirstOrDefault(a => a.Id == provider.AgentId);
        var settings = Effective();
        var ultron = provider.Agent == Agent.Ultron ? UltronFor(agent) : null;
        var kit = WithComputer(code, agent, settings.ComputerUse, provider.Agent, needs);
        // The inbox goes to a task of a team of two or more whose model calls tools here. A code task works in its own copy, without them.
        // An independent reviewer does not get the inbox, so implementers' notes cannot steer its review.
        if (runId is not null && schema is null && step is not null && step.Role != ObjectiveRole.Review && !(code && step.Role == ObjectiveRole.Implementation && StepNeeds(code, step) is null)
            && (needs is not null || provider.Agent is Agent.Codex or Agent.Claude) && liveProviderNames.GetValueOrDefault(owner.Id) is { Length: > 1 })
            kit = (kit ?? needs ?? TextOnly) with { Inbox = true };
        WorkspaceSession session = null!;
        session = new WorkspaceSession
        {
            RunId = runId ?? "", Member = provider.Name, Trace = runId is null ? null : e => Record(runId, step is null ? e : e with { TaskIds = [step.Task.Id], Who = provider.Name }),
            LocalOnly = localOnly, ToolPipe = taskToolPipe, Root = owner.Root, ProjectId = owner.Id, AgentId = agent?.Id, ConnectionIds = IsLocalOnly(owner.Id) && GoingDark.Turn.Dark(settings.GoingDark) ? [] : agent?.Connections, Goal = goal,
            Needs = needs ?? TextOnly, ToolNeeds = kit, Permission = TeamMode(runMode, settings.PermissionMode, owner.Root), CodeMode = settings.CodeMode && !text, Stop = ct, IsReadOnly = () => AgentReadOnly(session),
            Hermes = provider.Agent == Agent.Hermes ? HermesFor(provider.CloudModel) : null, HermesHome = provider.Agent == Agent.Hermes ? HermesProfile(ScopedAgentId(agent?.Id, owner.Id), owner.Id + (step is null ? "" : ":" + step.Task.Id)) : null,
            Ultron = ultron, UltronHome = ultron is null ? null : UltronHome, UltronPicks = ultron is null ? null : UltronClient.Picks(ultron, settings, (needs ?? TextOnly).Tier),
            Approve = text ? (_, _, _, _) => Task.FromResult((false, "Error: this step only writes text, so it may not act.")) : (title, detail, ask, phone) => Dispatcher.InvokeAsync(() => ApproveForAsync(session, title, detail, ask, phone)).Task.Unwrap(),
            Invoke = (name, args, ict) => Dispatcher.InvokeAsync(() => WorkspaceTool(name, args, session, ict)).Task.Unwrap(),
        };
        return session;
    }

    private static readonly TaskNeeds TextOnly = new(false, false, false, false, false, false, false, Tier.Standard, ToolTarget.Embedded, ExecutionRequired: false);

    /// <summary>What a team task needs tools for, or null for text. In a Git project only the browser, reading files and downloads are
    /// offered, and an implementation task keeps its isolated worktree unless all it does is fetch a file: code changes never go through these tools.</summary>
    internal static TaskNeeds? StepNeeds(bool code, ObjectiveStep? step)
    {
        if (step is null || TaskNeeds.Analyze($"{step.Task.Title}\n{step.Task.Objective}", null, false) is not { Tools: true } needs) return null;
        if (step.Role == ObjectiveRole.Review) needs = needs with { Download = false }; // a reviewer checks the file, it does not fetch it again
        if (code)
        {
            if (needs.Target != ToolTarget.Embedded || step.Role == ObjectiveRole.Implementation && (needs.Edits || !Fetches(step))) return null;
            needs = TextOnly with { Browser = needs.Browser, Files = needs.Files, Download = needs.Download, Tier = needs.Tier, ExecutionRequired = needs.ExecutionRequired };
        }
        return needs.Tools ? needs : null;
    }

    /// <summary>An agent switched to use the mouse and keyboard gets the screen tools on top of a task's own tools, to click what the browser
    /// tools cannot; the task is still routed and checked on its own needs. Never for code work (worktrees stay isolated), a remote PC,
    /// Hermes or Ultron (their own switches), or with computer use off.</summary>
    internal static TaskNeeds? WithComputer(bool code, AgentProfile? agent, string computerUse, Agent provider, TaskNeeds? needs) =>
        !code && agent is { UseComputer: true } && computerUse != "never" && provider is Agent.Codex or Agent.Claude or Agent.Ollama
        && needs is { Tools: true, Edits: false, Desktop: false, Target: not ToolTarget.RemoteComputer } ? needs with { Desktop = true } : null;

    /// <summary>Whether the task itself says to fetch a file ("Download the installer"), and not only talks about one ("find the download link").</summary>
    internal static bool Fetches(ObjectiveStep step) => FetchOrder().IsMatch($"{step.Task.Title}\n{step.Task.Objective}");
    internal static bool OwesDownload(bool code, ObjectiveStep step) => Fetches(step) && StepNeeds(code, step) is { Download: true, ExecutionRequired: true };

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:^\s*|[.;:,]\s+|\b(?:and|then|must|should|please|also)\s+|(?<!\b(?:pages?|links?|where|how|buttons?|urls?|sites?|places?|ways?|options?)\s+)\bto\s+)(?:download|fetch and save|save a copy of)\b(?!\s+(?:links?|pages?|urls?|buttons?|sizes?|counts?|options?|instructions?|sites?|locations?|sections?|speeds?|folder|availability)\b)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex FetchOrder();

    // Gemini CLI, Grok Build and Factory droid run read-only and one-shot, with no AgentDeck tools.
    private static bool TakesTools(ObjectiveProvider p, TaskNeeds needs) => p switch
    {
        { Agent: Agent.Ollama, Model: { } m } => m.Capabilities.Contains("tools"),
        { Agent: Agent.Codex or Agent.Claude or Agent.Ultron } => true,
        { Agent: Agent.Hermes } => HermesClient.Supports(needs),
        _ => false,
    };

    /// <summary>What this provider gets tools for on this team task, or null when it works from text alone.</summary>
    private static TaskNeeds? ObjectiveToolNeeds(bool code, ObjectiveProvider provider, ObjectiveStep? step) =>
        StepNeeds(code, step) is { } needs && TakesTools(provider, needs) ? needs : null;

    /// <summary>Why this provider must not be given this task, or null. Text cannot save a file, so a download only goes to a model that has tools.</summary>
    internal static string? CannotDo(bool code, ObjectiveProvider provider, ObjectiveStep step) =>
        OwesDownload(code, step) && ObjectiveToolNeeds(code, provider, step) is null ? "has no tools here to download a file" : null;

    /// <summary>A tool task gets the time a normal chat gives the same work, because downloads count against it. Time spent waiting on a card does not.</summary>
    internal static TimeSpan? ObjectiveCallLimit(bool code, ObjectiveProvider provider, ObjectiveStep? step) =>
        ObjectiveToolNeeds(code, provider, step) is { } needs ? RunLimit(false, needs)
        : code && NativeAgent.Takes(provider.Agent) && step is { Role: ObjectiveRole.Implementation } && StepNeeds(code, step) is null ? TimeSpan.FromMinutes(30) : null;

    /// <summary>Why a call to this provider could leave this PC, or null when it stays here. Looks at the endpoint behind the name, not the name.</summary>
    internal string? LocalBlocker(ObjectiveProvider p) =>
        p.Cloud || p.Model is { } model && !GoingDark.OnPc(model) ? $"{p.Name} runs off this PC and this project is local only."
        : p.Agent == Agent.Ultron ? UltronClient.Blocker(UltronFor(p.AgentId), Effective(), true)
        : p.Agent == Agent.Hermes ? HermesClient.Blocker(HermesSettings, Effective(), true) : null;

    /// <summary>One run's models: everyone taking part, who may take tasks (null: anyone), the roles, and what to tell the person. A refusal means nothing is sent.</summary>
    internal sealed record RunTeam(ObjectiveProvider[] Providers, string[]? Workers, string? Planner, RunLeadership Leadership, string? Refusal, string[] Notes);

    private ObjectiveProvider[] RunPool(Settings snapshot, bool localOnly)
    {
        var pool = SelectObjectiveProviders(snapshot, FittingRoster(), !localOnly && ToolPath.Find("gemini") is not null, !localOnly && ToolPath.Find("grok") is not null,
            UltronSettings.On && UltronClient.Blocker(UltronSettings, snapshot, localOnly) is null).Providers;
        return localOnly ? pool.Where(p => LocalBlocker(p) is null).ToArray() : pool;
    }

    private RunTeam PlanPool(ProjectLeadership policy, Settings snapshot, bool localOnly)
    {
        // A named lead, advisor or reviewer that cannot take part stops the run before it starts: no other model takes that seat.
        var (providers, led, refusal, notes) = LeadRun(policy, RunPool(snapshot, localOnly), snapshot, localOnly, LeadershipCatalog());
        return new(providers, null, PoolPlanner(providers, snapshot), led, refusal, notes);
    }

    private const double PlansFirst = 10; // more than any other difference in a task's score, so a local model gets it only when no plan can take it
    private const string CarriesOn = " has no plan use left for now; this agent carries on with ";

    /// <summary>Who plans when no lead is named: with plans preferred over local models Codex, then Claude; otherwise, or when neither is available, Ultron.</summary>
    internal static string? PoolPlanner(ObjectiveProvider[] pool, Settings snapshot) =>
        (snapshot.PreferSubscriptions ? new[] { Agent.Codex, Agent.Claude, Agent.Ultron } : [Agent.Ultron]).Select(kind => pool.FirstOrDefault(p => p.Agent == kind)?.Name).FirstOrDefault(n => n is not null);

    /// <summary>The same agent on a local model of this run's pool, or null when none may take it or it already is on one.</summary>
    internal static ObjectiveProvider? StandIn(ObjectiveProvider worker, ObjectiveProvider[] pool, Settings snapshot, ProjectLeadership policy) =>
        !worker.Cloud ? null : AutomaticWorker(pool.Where(p => p.Model is not null && !p.Cloud).ToArray(), snapshot, policy) is { } local
            ? local with { AgentId = worker.AgentId, Name = worker.Name, Persona = worker.Persona, Specialty = worker.Specialty, Engine = local.Model!.Name } : null;

    // Resolve Auto once from the already local-only, mode and availability filtered run pool.
    // Preserve the worker identity for approvals and keep planning seats independent.
    internal static ObjectiveProvider? AutomaticWorker(ObjectiveProvider[] pool, Settings snapshot, ProjectLeadership policy)
    {
        var preferLocal = policy.Local == LocalPolicy.Prefer || snapshot.Mode is "Local-first" or "Subscription-saving";
        return pool.Where(p => !policy.Stops(p.Family) && ModeAllows(snapshot, p.Agent) &&
                (p.Model is not { } m || (snapshot.AllowPaidApiAuto || !UsagePreference.PaidApi(m)) &&
                 CapabilityRouter.Exclusion(m, snapshot, TextOnly) == null &&
                 (m.Source != "local" || ModelCatalog.RentalGb(m.Name) == 0)))
            .OrderByDescending(p => preferLocal && p.Model is { } m && GoingDark.OnPc(m))
            .ThenByDescending(p => p.Model?.Loaded == true && !snapshot.PreferSubscriptions)
            .FirstOrDefault();
    }

    /// <summary>A project's assigned agents as this run's workers. Agents that cannot run are named with the reason. The seats a person chose
    /// follow the same rules as any project run. With no lead chosen, Codex, Claude or Watts plans first and the team can take over the
    /// planning if it cannot answer. Nobody outside the team ever takes a task.</summary>
    internal RunTeam PlanTeam(string[] assigned, ProjectLeadership policy, Settings snapshot, bool localOnly, string? projectId = null)
    {
        RunTeam Refuse(string why, IEnumerable<string> notes) => new([], null, null, new(), why, notes.ToArray());
        var notes = new List<string>();
        var known = assigned.Select(id => agentProfiles.FirstOrDefault(a => a.Id == id)).OfType<AgentProfile>().ToArray();
        if (known.Length == 0) return Refuse("Not sent: the agents assigned to this project no longer exist. Right-click the chat and choose Agents in this chat to assign others.", notes);
        if (known.Length < assigned.Length) notes.Add($"{assigned.Length - known.Length} of this project's {assigned.Length} assigned agents no longer exist and take no part.");
        var pool = RunPool(snapshot, localOnly);
        var workers = new List<ObjectiveProvider>();
        foreach (var a in known)
        {
            ObjectiveProvider? p;
            if (!a.Archived && Thinker.Parse(a.Thinker) is { Auto: true })
            {
                var pick = AutomaticWorker(pool, snapshot, policy);
                if (pick is null) { notes.Add($"{a.Name} sits out this run: no allowed provider is available for Auto."); continue; }
                p = pick with { AgentId = a.Id, Name = a.Name, Persona = a.Role };
                notes.Add($"{a.Name} uses {Watts.Shown(pick.Name)} for this run.");
            }
            else if (!TryAgentProvider(a, localOnly, out p, out var why)) { notes.Add($"{a.Name} sits out this run: {why!.TrimEnd('.')}."); continue; }
            if (localOnly && LocalBlocker(p!) is { } leaves) notes.Add($"{a.Name} sits out this run: {leaves.TrimEnd('.')}.");
            else if (policy.Stops(p!.Family)) notes.Add($"{a.Name} sits out this run: you stopped {p.Family} for this project.");
            else if (!ModeAllows(snapshot, p.Agent)) notes.Add($"{a.Name} sits out this run: the {snapshot.Mode} setting leaves it out.");
            else
            {
                var leftOut = new List<string>();
                p = p with
                {
                    Specialty = Cap((a.Role ?? "").ReplaceLineEndings(" ").Trim(), 200),
                    Engine = p.Model?.Name ?? (p.Agent == Agent.Ultron ? UltronFor(a).Model : p.CloudModel) ?? p.Agent.ToString(),
                };
                var room = TeamSkillRoom(p.Agent);
                if (projectId != null && TeamScoped(projectId)) workers.Add(p with { Persona = TeamPersona(a, projectId, leftOut, room) });
                // An agent put on a chat without a saved team is itself, as in its own chats: soul, memory, notes and library files.
                // Its skills follow under the team's size rule (whole or not at all), so they are left out of the profile and added once here.
                else workers.Add(p with { Persona = AgentPrelude(a with { Skills = null }, projectId) + TeamSkills(a, leftOut, room) });
                if (leftOut.Count > 0) notes.Add($"{a.Name} works without these (skills too long together, changed or missing, or the end of a long soul): {string.Join(", ", leftOut)}.");
            }
        }
        if (workers.Count == 0) return Refuse("Not sent: none of this project's agents can run right now. Check Settings, or assign agents whose models are available.", notes);

        // One of the project's own agents can take a seat, as itself. A model with the same name comes first, as it always did.
        var own = workers.Where(w => pool.All(p => !p.Name.Equals(w.Name, StringComparison.OrdinalIgnoreCase))).DistinctBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var (seated, led, refusal, seatNotes) = LeadRun(policy with { Workers = null }, [.. pool, .. own], snapshot, localOnly, LeadershipCatalog(projects.FirstOrDefault(p => p.Id == projectId)));
        if (refusal is not null) return Refuse(refusal, notes);
        notes.AddRange(seatNotes);
        if (policy.Workers is { Length: > 0 }) notes.Add("This project's assigned agents do the work, so the preferred-worker setting is not used.");
        var auto = policy.Lead is null && policy.Mode != LeadershipMode.Advisor
            ? new[] { Agent.Codex, Agent.Claude, Agent.Ultron }.Select(kind => seated.FirstOrDefault(p => p.Agent == kind && p.AgentId is null && !policy.Stops(p.Family) && p.Name != policy.Reviewer)).FirstOrDefault(p => p is not null) : null;
        var seats = seated.Where(p => !own.Contains(p)).Where(p => p == auto || p.Name == policy.Lead && policy.Mode != LeadershipMode.Automatic || p.Name == policy.Reviewer || p.Name == policy.Advisor && policy.Mode == LeadershipMode.Advisor).ToArray();
        // The scheduler tells models apart by name, so a second agent called the same gets a number.
        var taken = seats.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < workers.Count; i++)
        {
            var name = workers[i].Name;
            for (var n = 2; !taken.Add(name); n++) name = $"{workers[i].Name} ({n})";
            workers[i] = workers[i] with { Name = name };
        }
        var names = workers.Select(p => p.Name).ToArray();
        if (policy.Lead is null && known.Where(a => LeadTitle().IsMatch(a.Name)).ToArray() is [var titled])
            notes.Add($"{titled.Name} is on this team but does not lead it. To have it plan and check the work, choose it as Lead in Mission Control.");
        notes.Add(led.Lead is { } lead && policy.Mode != LeadershipMode.Automatic ? $"{lead} leads; the project's agents do the work."
            : auto is not null ? $"{Watts.Shown(auto.Name)} plans first (no lead is named, so the team takes over if it cannot answer); the project's agents do the work."
            : "The project's agents plan and do the work.");
        return new([.. workers, .. seats], names, auto?.Name, led with { Workers = names }, null, notes.ToArray());
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:lead(?:er)?|director|orchestrator|coordinator|manager)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex LeadTitle();

    private static readonly JsonElement EditSchema = JsonDocument.Parse("""
        {"type":"object","properties":{"summary":{"type":"string"},"files":{"type":"array","items":{"type":"object","properties":{
          "path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"],"additionalProperties":false}}},
        "required":["summary","files"],"additionalProperties":false}
        """).RootElement.Clone();

    /// <summary>The commits of every finished task this one builds on, directly or through another task, in the order they are integrated.</summary>
    internal static (string Id, string Commit)[] EarlierCommits(ObjectiveStep[] steps, ObjectiveStep step, IReadOnlyDictionary<string, CodeStep> codeSteps)
    {
        var needed = new HashSet<string>();
        void Need(string id)
        {
            if (!needed.Add(id)) return;
            foreach (var before in steps.Where(s => s.Task.Id == id).SelectMany(s => s.Task.DependsOn)) Need(before);
        }
        foreach (var id in step.Task.DependsOn) Need(id);
        return steps.Where(s => needed.Contains(s.Task.Id) && codeSteps.TryGetValue(s.Task.Id, out var c) && c.Commit is not null)
            .OrderBy(s => s.Finished).Select(s => (s.Task.Id, codeSteps[s.Task.Id].Commit!)).ToArray();
    }

    /// <summary>The prompt of a code task for a local model. The worker's identity and the task text each get their own room, so a long task
    /// cannot cut the identity out of the middle. An identity that is too long keeps its start (soul and notes come before skills) and tells
    /// the model the rest was left out; the task text keeps its start and its end. LeftOut names what was shortened, for the activity log.</summary>
    internal static (string Text, string? LeftOut) LocalCodePrompt(string intro, string task)
    {
        const int room = 6000;
        var (longIntro, longTask) = (intro.Length > room, task.Length > room);
        if (longIntro)
        {
            var line = intro.LastIndexOf('\n', room - 1); // end on a whole line
            intro = intro[..(line > 0 ? line : room)] + "\n[The rest of your profile did not fit and was left out.]\n\n";
        }
        if (longTask) task = task[..2500] + "\n[…]\n" + task[^3400..];
        return (intro + task, longIntro && longTask ? "the end of its profile and the middle of the task text" : longIntro ? "the end of its profile" : longTask ? "the middle of the task text" : null);
    }

    /// <summary>One implementation task in its own worktree, on top of the code of the tasks it depends on. A local model with tools edits through the sandbox itself; other agents
    /// stay read-only and return whole files, which the same sandbox writes (so its path, build-file and size rules still apply).</summary>
    private async Task<AgentResult> RunCodeStepAsync(Project owner, string runId, ObjectiveProvider provider, ObjectiveStep step, string intro, string prompt,
        ObjectiveStep[] steps, Dictionary<string, CodeStep> codeSteps, CancellationToken ct)
    {
        var root = owner.Root!;
        if (codeSteps.Remove(step.Task.Id, out var stale)) await GitWorkspace.TryRemoveAsync(root, stale.Worktree, WorktreeStorage); // a retry starts clean
        var worktree = await GitWorkspace.CreateAtHeadAsync(root, await GitWorkspace.HeadCommitAsync(root, ct), WorktreeStorage, ct);
        try
        {
            foreach (var (id, earlier) in EarlierCommits(steps, step, codeSteps))
                try { await GitWorkspace.CherryPickAsync(worktree, WorktreeStorage, earlier, ct); }
                // Integration leaves the same commit out for the same reason, so the task goes on without it and is told.
                catch (InvalidOperationException) { prompt += $"\nThe code changes of {id} conflicted with another task's and are not in this copy of the project."; }
            var box = new WorkerSandbox(worktree, WorktreeStorage, owner.Validation);
            AgentResult result;
            if (provider.Model is { } model && LocalWorker.Supports(model))
            {
                var (objective, leftOut) = LocalCodePrompt(intro, prompt);
                if (leftOut is not null) Log($"{step.Task.Id} · {provider.Name} is a local model with limited room, so it works without {leftOut}.");
                result = await LocalWorker.RunAsync(model, box, step.Task with { Objective = objective }, [], line => Log($"{step.Task.Id} · {line}"), ct);
            }
            // Claude Code and Codex edit the copy themselves. A scripted model (tests) has no program to start.
            else if (NativeAgent.Takes(provider.Agent) && WorkspaceSession.Current.Value is { } session && (Coordinator.Transport is null || NativeAgent.StandIn is not null))
            {
                var from = await GitWorkspace.HeadCommitAsync(worktree, ct);
                try { result = await RunNativeProgramAsync(provider.Agent, NativeRunFor(provider.Agent, worktree, null, session), NativePrompt(intro + prompt, worktree, root, owner.Validation, null), [], _ => { }, ct); }
                catch { RecordAssignment(new Assignment(DateTimeOffset.Now, provider.Agent, 3, false, null, null)); throw; }
                RecordAssignment(new Assignment(DateTimeOffset.Now, provider.Agent, 3, true, result.InputTokens, result.OutputTokens));
                box.Changed.AddRange(await GitWorkspace.CollectAsync(worktree, WorktreeStorage, from, ct));
            }
            else
            {
                prompt = intro + prompt;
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
    /// task is left out and reported. The project's validation command runs on the combined result before the user reviews it.
    /// Returns why the combined change is not good, or null.</summary>
    private async Task<string?> IntegrateCodeStepsAsync(Project owner, ObjectiveRun run, Dictionary<string, CodeStep> codeSteps, string family, Dictionary<string, Proof> proofs)
    {
        var root = owner.Root!;
        var finished = run.Steps.Where(s => s.Task.Status == "Done" && codeSteps.TryGetValue(s.Task.Id, out var c) && c.Commit is not null)
            .OrderBy(s => s.Finished).ToArray();
        try
        {
            if (finished.All(s => codeSteps[s.Task.Id].Integrated)) return null; // no code, or none since the last review card
            var problems = new List<string>();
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
                    proofs[step.Task.Id] = new(false, "its changes clashed with another task and were left out");
                    ProjectMemory.Add(store, family, "issue", $"Swarm task {step.Task.Id} conflicted with other tasks' changes and was left out: {ShortError(ex)}", "AgentDeck", step.Task.Id);
                }
            }
            var report = new System.Text.StringBuilder($"Integrated {applied.Count} of {finished.Length} code tasks: {string.Join(", ", applied)}");
            if (conflicts.Count > 0) problems.Add($"{conflicts.Count} of {finished.Length} code tasks conflicted and were left out.");
            if (conflicts.Count > 0) report.Append("\nLeft out after a conflict:\n- " + string.Join("\n- ", conflicts));
            if (applied.Count > 0)
            {
                var box = new WorkerSandbox(integration, WorktreeStorage, owner.Validation);
                int? checkExit = null;
                if (box.Validation is not null && Approvals.AsksIn(TeamMode(store.Load<string?>(RunModeKey(run.Id), null), Effective().PermissionMode, root)) && changed.FirstOrDefault(WorkerSandbox.IsBuildDefinition) is { } recipe)
                    report.Append("\n\n" + NotValidated(box.Validation, recipe));
                else if (box.Validation is not null)
                {
                    var (exit, output) = await box.ValidateAsync(timeout.Token);
                    checkExit = exit;
                    if (exit != 0) problems.Add($"Validation of the combined changes exited {exit}.");
                    report.Append($"\n\nValidation `{box.Validation}` exited {exit}\n{output[^Math.Min(1500, output.Length)..]}");
                }
                else report.Append("\n\nNo validation command is set for this project, so the combined changes were not tested. Set one in the project tools.");
                foreach (var step in finished.Where(s => applied.Contains(s.Task.Id)))
                    if (await ProofOfWork.CheckAsync(new(TextOnly, "", Changed: codeSteps[step.Task.Id].Changed, CheckExit: checkExit, Check: owner.Validation), timeout.Token) is { } proof)
                        proofs[step.Task.Id] = proof;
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
            foreach (var step in finished) codeSteps[step.Task.Id] = codeSteps[step.Task.Id] with { Integrated = true };
            return problems.Count == 0 ? null : string.Join(" ", problems);
        }
        catch (Exception ex) // the only cancellation here is this method's own time limit
        {
            var failure = "Integration failed: " + ShortError(ex);
            AddEntry(new Entry("AgentDeck · Swarm changes", failure, []));
            return failure;
        }
        finally
        {
            foreach (var item in codeSteps.Values) await GitWorkspace.TryRemoveAsync(root, item.Worktree, WorktreeStorage);
            store.Save(CodeStepsKey(run.Id), KeptCodeSteps(run, codeSteps));
        }
    }

    /// <summary>What is kept of a run's code tasks once their worktrees are removed. A run with work left (stopped on its budget, say) keeps
    /// each task's commit, so a task that starts after Resume still builds on the code it depends on. A finished run keeps nothing.</summary>
    internal static Dictionary<string, CodeStep> KeptCodeSteps(ObjectiveRun run, Dictionary<string, CodeStep> codeSteps) =>
        ObjectiveWorkflow.Resumable(run) ? codeSteps : new Dictionary<string, CodeStep>();

    /// <summary>The review inside the run saw only text, so code that did not combine or validate overrides its verdict. A partial or failed run keeps its status, so it can still be resumed.</summary>
    internal static ObjectiveRun NotIntegrated(ObjectiveRun run, string problem) => run with
    {
        Status = run.Status is "Partial" or "Failed" ? run.Status : "Needs correction", Feedback = $"{problem} {run.Feedback}".TrimEnd()
    };

    // Gemini CLI and Grok Build join when installed: read-only, one-shot agents that suit research and drafting steps.
    // Several local models can join: the chosen one first, then the largest others, each a slot of its own.
    internal static (ObjectiveProvider[] Providers, LocalModel? Model) SelectObjectiveProviders(Settings settings, Roster roster, bool gemini = false, bool grok = false, bool ultron = false)
    {
        var chosen = settings.LocalModel ?? "qwen3.5:9b";
        var locals = settings.LocalPaused ? [] : UsagePreference.ForAuto(settings, roster).Models.Where(m => m.Completion && !m.Name.Contains("embed", StringComparison.OrdinalIgnoreCase))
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
