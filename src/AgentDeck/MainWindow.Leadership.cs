using System.IO;
using System.Windows;

namespace AgentDeck;

/// <summary>
/// Conversational orchestration: "have Opus orchestrate this project", "use Codex to review what Claude wrote", "don't spend
/// any more Claude usage" change the project's leadership policy (Leadership.cs) before any model runs. Only the user's own
/// typed message reaches here (OrchestrationIntent ignores tool, web, file and worker text). A named model that is missing,
/// paused or stopped is reported with eligible alternatives and is never swapped for another. A standing preference is saved
/// only after the user confirms it. A live run gets the change at its next safe checkpoint; finished tasks are kept.
/// </summary>
public partial class MainWindow
{
    internal const string StandingLeadershipKey = "leadership-standing";
    private static string LeadershipKey(string family) => $"project-lead:{family}";
    private readonly Dictionary<string, ProjectLeadership> nextRunLeadership = []; // task-scoped: applies to the next run only
    private readonly Dictionary<string, string[]> liveProviderNames = [];
    private FlightRecorder? flight;
    private FlightRecorder Flight => flight ??= new FlightRecorder(Path.Combine(data, "flight"));

    /// <summary>The policy the next run of this project uses: a one-run override, else the project's, else the confirmed standing preference.</summary>
    internal ProjectLeadership LeadershipFor(string projectId) =>
        nextRunLeadership.TryGetValue(projectId, out var once) ? once
        : store.Load<ProjectLeadership?>(LeadershipKey(FamilyOf(projectId) ?? projectId), null)
          ?? store.Load<ProjectLeadership?>(StandingLeadershipKey, null) ?? new ProjectLeadership();

    private void SaveLeadership(string projectId, ProjectLeadership value) => store.Save(LeadershipKey(FamilyOf(projectId) ?? projectId), value);

    // Recording is evidence, never a reason to fail the work.
    private void Record(string runId, FlightEvent e)
    {
        try { Flight.Record(runId, e); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>Models the user can name right now, from what is installed, signed in and switched on. Choice is the provider
    /// name a project run uses, so a policy maps onto a run without translation. Status comes from the same checks as /delegate.</summary>
    internal ModelCandidate[] LeadershipCatalog(Project? owner = null) => WithoutProjectRules(() => PlainCatalog(owner ?? project)); // a stopped or cloud model stays nameable, so it can be allowed again

    private ModelCandidate[] PlainCatalog(Project? owner)
    {
        var s = Effective();
        var r = EffectiveRoster();
        var list = new List<ModelCandidate>();
        static ModelCandidate With(ModelCandidate c, string? blocker) => blocker is null ? c : c with { Status = PickStatus.Unavailable, Reason = blocker };
        if (r.Codex) list.Add(With(new("Codex", Agent.Codex, null, "Codex", true), RoutingBlocker("Codex")));
        if (r.Claude)
        {
            var blocker = RoutingBlocker("Claude");
            list.Add(With(new("Claude Code", Agent.Claude, null, "Claude Code", true), blocker));
            foreach (var (id, label, _) in ModelCatalog.Claude)
                list.Add(With(new($"Claude {label}", Agent.Claude, id, $"Claude {label}", true, Premium: id.Contains("opus") || id.Contains("fable")), blocker));
        }
        foreach (var m in r.Models.Where(m => m.Completion && !m.Name.Contains("embed", StringComparison.OrdinalIgnoreCase)))
        {
            var name = m.Source == "local" ? m.Name : $"{m.Name} on {m.Device}";
            list.Add(With(new(name, Agent.Ollama, m.Name, name, false, Parameters: m.Parameters), s.LocalPaused ? "Local models are paused in Settings." : null));
        }
        if (UltronSettings.On) list.Add(With(new("Ultron", Agent.Ultron, null, Watts.Name, false), RoutingBlocker("Ultron")));
        if (ToolPath.Find("gemini") is not null) list.Add(With(new("Gemini CLI", Agent.Gemini, null, "Gemini CLI", true), RoutingBlocker("Gemini CLI")));
        if (ToolPath.Find("grok") is not null) list.Add(With(new("Grok Build", Agent.Grok, null, "Grok Build", true), RoutingBlocker("Grok Build")));
        // The project's own agents can lead, advise or review as themselves, not only the bare model behind them.
        foreach (var a in owner is null ? [] : ProjectRoster(owner).Select(id => agentProfiles.FirstOrDefault(p => p.Id == id)).OfType<AgentProfile>().Where(a => !a.Archived))
        {
            if (Thinker.Parse(a.Thinker) is { Auto: true }) { list.Add(new(a.Name, Agent.Ollama, null, a.Name, false)); continue; } // its model is picked when the run starts
            var ready = TryAgentProvider(a, false, out var p, out var why);
            var harness = p?.Agent ?? Thinker.Parse(a.Thinker)?.Agent ?? Agent.Ollama;
            list.Add(With(new(a.Name, harness, null, a.Name, p?.Cloud ?? harness is Agent.Claude or Agent.Codex, Parameters: p?.Model?.Parameters ?? 0), ready ? null : why));
        }
        return list.DistinctBy(c => c.Choice, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Handles a message about who leads, advises, reviews or works. Stop: nothing more to send. Otherwise Prompt is
    /// what to run (the task the message carried) and Orchestrate sends it to the project scheduler under the new policy.</summary>
    internal (bool Stop, string Prompt, bool Orchestrate) ApplyOrchestrationIntent(string prompt)
    {
        // A scheduled routine's saved text or a question card's answer is not a live instruction, so it never changes the policy.
        if (project is not { } chat || answerPrompt is not null || routineRunning) return (false, prompt, false);
        var catalog = LeadershipCatalog();
        if (OrchestrationIntent.Parse(prompt, catalog, jarvisWorking ? MessageOrigin.Voice : MessageOrigin.User) is not { } directive) return (false, prompt, false);
        if (directive.Question)
        {
            Prompt.Clear();
            Note(Leadership.Recommend(catalog, LeadershipFor(chat.Id), complex: true));
            return (true, "", false);
        }
        var task = directive.Task.Trim();
        // "Use Codex to review what Claude wrote" with nothing running: review the latest answer now through /review, which keeps
        // the reviewer read-only and reports a missing or paused reviewer as a blocker. Never saved for a later, unrelated run.
        if (task.Length == 0 && directive is { Reviewer: { } asked, Lead: null, Advisor: null, Workers: null, Stop: null, Scope: DirectiveScope.Task } &&
            !liveObjectives.ContainsKey(chat.Id))
        {
            var reviewer = Leadership.Resolve(asked, catalog);
            if (reviewer is not null && ReviewPick(reviewer) is { } pick && RoutingIntent.Parse("/review " + pick, RoutingChoices()) is { Target: not null } review)
                return (false, "/review " + review.Target, false);
            Prompt.Clear();
            Note(reviewer is null ? $"No model called {asked} is installed or signed in, so nothing was reviewed."
                : $"{reviewer.Label} cannot be picked for a chat review. Name it as a project's reviewer (\"{reviewer.Label} reviews this project\"), or type /review with another agent.");
            return (true, "", false);
        }
        var change = ChangeLeadership(chat, directive, catalog);
        if (change is null) { if (!FromPhone.Value) Prompt.Clear(); return (true, "", false); } // the phone gets its message back, with why
        if (task.Length > 0)
            return (false, task, change.Next.Mode != LeadershipMode.Automatic || directive.Decompose);
        Prompt.Clear();
        // "keep the current work going" with a paused or interrupted run: continue it under the new policy.
        if (directive.KeepGoing && !liveObjectives.ContainsKey(chat.Id) && activeRun is null &&
            store.Load<ObjectiveRun?>(ObjectiveKey(chat.Id), null) is { } paused &&
            (paused.Status is "Interrupted" or "Running" or "Planning" || paused.Status is "Failed" or "Partial" && ObjectiveWorkflow.Resumable(paused)))
            _ = RunObjectiveAsync(chat, null);
        return (true, "", false);
    }

    // The /review pick for a catalog model: Claude Opus and Sonnet map to the composer's Claude picks (the CLI's opus and sonnet
    // aliases, which are those models); a Claude model without a composer pick cannot be reviewed from chat.
    private static string? ReviewPick(ModelCandidate c) => c.Harness != Agent.Claude || c.ModelId is null ? c.Choice
        : c.ModelId.Contains("opus") ? "Claude Opus" : c.ModelId.Contains("sonnet") ? "Claude Sonnet" : null;

    /// <summary>Applies a directive to the project's policy (and to the live run, if one is executing). Used by chat and by
    /// Mission Control so both share one validation. Returns null when the user declined a confirmation.</summary>
    internal LeadershipChange? ChangeLeadership(Project owner, OrchestrationDirective directive, ModelCandidate[]? catalog = null)
    {
        catalog ??= LeadershipCatalog();
        var before = LeadershipFor(owner.Id);
        var change = Leadership.Apply(before, directive, catalog, DateTimeOffset.Now);
        if (FromPhone.Value && Looser(before, change.Next)) { ComposerStatus.Text = OnlyStricter; return null; }
        if (change.NeedsConfirmation && DeckBox.Show(this, change.Summary + "\n\nSave this for all your projects from now on?", "Standing preference",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
        {
            Note("Not saved. Nothing changed.");
            return null;
        }
        var next = change.Next;
        switch (next.Scope)
        {
            case DirectiveScope.Task: nextRunLeadership[owner.Id] = next; break;
            case DirectiveScope.Standing: store.Save(StandingLeadershipKey, next with { Scope = DirectiveScope.Project }); nextRunLeadership.Remove(owner.Id); SaveLeadership(owner.Id, next); break;
            default: nextRunLeadership.Remove(owner.Id); SaveLeadership(owner.Id, next); break;
        }
        // "use subagents to break up the work" makes the project plan its requests as parallel tasks; "go back to automatic" undoes it.
        var settings = RunSettingsFor(owner.Id);
        if (next.Scope != DirectiveScope.Task && directive.Decompose && settings.Execution is "Automatic" or "Single agent")
            SaveRunSettings(owner.Id, settings with { Execution = "Swarm" });
        else if (directive.Revert && settings.Execution == "Swarm")
            SaveRunSettings(owner.Id, settings with { Execution = "Automatic" });

        var live = Steer(owner, before, next, directive.Revert);
        var lines = new List<string> { change.Summary };
        lines.AddRange(change.Blockers);
        if (change.Alternatives.Length > 0) lines.Add("Available instead: " + string.Join(", ", change.Alternatives) + ".");
        if (live is { Length: > 0 }) lines.Add(live);
        Note(string.Join("\n", lines));
        var liveId = SameFamily(liveObjectives.Keys, owner.Id, FamilyOf, next.Scope != DirectiveScope.Task).FirstOrDefault();
        var runId = liveId is not null && store.Load<ObjectiveRun?>(ObjectiveKey(liveId), null) is { } saved ? saved.Id : "policy";
        Record(runId, FlightEvent.PolicyChange(change.Summary));
        if (before.Lead != next.Lead) Record(runId, FlightEvent.LeadChange(before.Lead ?? "automatic", next.Lead ?? "automatic", "user message"));
        if (tool == "Mission") RefreshMission(dynamicOnly: true);
        return change;
    }

    /// <summary>The chats with a run that a change typed in one chat reaches: its own first, then, unless the change is only for
    /// that request, every other chat of the same project family.</summary>
    internal static string[] SameFamily(IEnumerable<string> live, string typed, Func<string, string?> familyOf, bool wholeFamily) =>
        live.Where(id => id == typed || wholeFamily && familyOf(typed) is { } family && familyOf(id) == family)
            .OrderBy(id => id != typed).ToArray();

    // Sends the difference to the family's executing runs as controls; each scheduler applies them at its next checkpoint.
    private string? Steer(Project owner, ProjectLeadership before, ProjectLeadership next, bool revert)
    {
        var runs = SameFamily(liveObjectives.Keys, owner.Id, FamilyOf, next.Scope != DirectiveScope.Task);
        if (runs.Length == 0) return null;
        var later = new List<string>();
        foreach (var id in runs)
        {
            var engine = liveObjectives[id];
            if (FromPhone.Value && live.GetValueOrDefault(id) is { } run) run.Phone = true;
            var names = liveProviderNames.TryGetValue(id, out var known) ? known : [];
            void Send(string kind, string? value)
            {
                if (value is not null && kind is "lead" or "advisor" or "reviewer" && !names.Contains(value)) { later.Add(value); return; }
                engine.Control(new ObjectiveControl(kind, null, value));
            }
            var reset = revert || next.Mode != before.Mode;
            if (reset) Send("auto", null); // clears lead and advisor; the reviewer and stops stay
            if (next.Mode == LeadershipMode.Advisor && next.Advisor is { } advisor && (reset || advisor != before.Advisor)) Send("advisor", advisor);
            if (next.Lead is { } lead && (reset || lead != before.Lead)) Send("lead", lead);
            if (next.Reviewer != before.Reviewer) Send("reviewer", next.Reviewer);
            foreach (var family in (next.Stopped ?? []).Except(before.Stopped ?? [], StringComparer.OrdinalIgnoreCase)) Send("stop", family);
            foreach (var family in (before.Stopped ?? []).Except(next.Stopped ?? [], StringComparer.OrdinalIgnoreCase)) Send("allow", family);
        }
        var text = "The running project picks this up at its next step; finished tasks are kept.";
        if (later.Count > 0) text += $" {string.Join(", ", later.Distinct())} is not part of the running project, so that change applies from the next run.";
        if (!(next.Workers ?? []).SequenceEqual(before.Workers ?? []) || next.Local != before.Local) text += " Worker and local-model preferences apply from the next run.";
        return text;
    }

    internal (ObjectiveProvider[] Providers, RunLeadership Leadership, string? Refusal, string[] Notes) LeadRun(
        ProjectLeadership policy, ObjectiveProvider[] providers, Settings snapshot, bool localOnly, ModelCandidate[] catalog) =>
        Leadership.MapRun(policy, providers, catalog, localOnly, agent => ModeAllows(snapshot, agent), EffectiveRoster().Models, snapshot.Mode);

    /// <summary>The run's leadership in one line for Mission Control.</summary>
    internal static string DescribeRunLeadership(ObjectiveRun run, ProjectLeadership policy)
    {
        var parts = new List<string>
        {
            run.Leading switch
            {
                LeadershipMode.LeadDirected => $"Lead-directed by {run.Lead}",
                LeadershipMode.Advisor => $"Advisor mode: {run.Advisor} advises ({run.AdvisorCalls}/{Math.Clamp(policy.AdvisorCalls, 0, Leadership.MaxAdvisorCalls)} calls)" + (run.Lead is { } l ? $", {l} executes" : ""),
                _ => "Automatic",
            },
        };
        if (run.Reviewer is { } reviewer) parts.Add($"{reviewer} reviews");
        if (run.Stopped is { Length: > 0 } stopped) parts.Add("stopped: " + string.Join(", ", stopped));
        if (run.PlanVersion > 0) parts.Add($"plan v{run.PlanVersion}");
        if (run.Pivots > 0) parts.Add($"{run.Pivots} re-route{(run.Pivots == 1 ? "" : "s")}");
        return string.Join(" · ", parts);
    }
}
