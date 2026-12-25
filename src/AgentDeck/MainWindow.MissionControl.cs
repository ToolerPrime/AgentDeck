using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentDeck;

/// <summary>Mission Control: the project's real run state (tasks, agents, dependencies, events, usage), the resource governor,
/// project memory, and the controls to steer a run. Everything shown is read from the saved checkpoint and the live governor.</summary>
public partial class MainWindow
{
    private StackPanel? missionStatic, missionDynamic;
    private string? missionProject;
    private DispatcherTimer? missionTimer;
    private string[] missionProviders = [];
    private ModelCandidate[] missionCatalog = []; // read when the project opens: the catalog checks installs and sign-ins, too slow for the 2 s refresh

    private FrameworkElement MissionView()
    {
        missionStatic = new StackPanel();
        missionDynamic = new StackPanel();
        ObjectiveChanged += (id, _) => { if (tool == "Mission" && FamilyOf(id) == FamilyOf(project?.Id)) RefreshMission(); };
        // The governor is shared by every window: unsubscribe on close so a closed window never redraws from a closed database.
        var closed = false;
        Action onGovernor = () => Dispatcher.BeginInvoke(() => { if (!closed && tool == "Mission") RefreshMission(dynamicOnly: true); });
        ResourceGovernor.Shared.Changed += onGovernor;
        Closed += (_, _) => { closed = true; ResourceGovernor.Shared.Changed -= onGovernor; missionTimer?.Stop(); };
        // The governor samples only when asked; while the tab is open it shows a fresh reading every 2 seconds.
        missionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        missionTimer.Tick += async (_, _) =>
        {
            if (closed || tool != "Mission" || !IsVisible) return;
            RefreshBoard(); // step names and "2 min ago" move on their own
            try { await ResourceGovernor.Shared.RefreshAsync(CancellationToken.None); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
            RefreshMission(dynamicOnly: true);
        };
        missionTimer.Start();
        return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(8, 0, 4, 0),
            Content = new StackPanel { Margin = new Thickness(0, 0, 8, 12), Children = { boardView, missionStatic, missionDynamic } } };
    }

    private TextBlock Heading(string text) => new() { Text = text, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 16, 0, 6) };
    private TextBlock MissionNote(string text) => new() { Text = text, Foreground = Res("Muted"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 0, 4) };
    private Button Small(string text, Action click, bool enabled = true)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 6, 4), Padding = new Thickness(10, 3, 10, 3), FontSize = 12, IsEnabled = enabled };
        button.Click += (_, _) => click();
        return button;
    }

    private static Brush StatusBrush(string status) => new SolidColorBrush(status switch
    {
        "Done" or "Completed" => Color.FromRgb(0x6F, 0xD6, 0xA6),
        "Running" or "Planning" => Color.FromRgb(0xE5, 0xC0, 0x7B),
        "Failed" or "Cancelled" or "Interrupted" => Color.FromRgb(0xE0, 0x6C, 0x75),
        "Blocked" => Color.FromRgb(0x9A, 0x9A, 0x9A),
        _ => Color.FromRgb(0x8C, 0xA0, 0xB8),
    });

    internal void RefreshMission(bool dynamicOnly = false)
    {
        if (missionStatic is null || missionDynamic is null) return;
        if (!dynamicOnly) RefreshBoard();
        if (project is null)
        {
            missionStatic.Children.Clear();
            missionDynamic.Children.Clear();
            missionStatic.Children.Add(MissionNote("Open a project to see its Mission Control."));
            return;
        }
        if (!dynamicOnly || missionProject != project.Id) BuildMissionStatic();
        BuildMissionDynamic();
    }

    // Inputs live here and are rebuilt only when the project changes, so a refresh never wipes what the user is typing.
    private void BuildMissionStatic()
    {
        var owner = project!;
        missionProject = owner.Id;
        var family = FamilyOf(owner.Id) ?? owner.Id;
        missionStatic!.Children.Clear();
        missionStatic.Children.Add(new TextBlock { Text = "Mission Control", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 2) });
        missionStatic.Children.Add(MissionNote($"{Current(family).Name} · plans with Watts when it is on, runs independent tasks at the same time, and keeps this project's memory."));

        var plan = RunSettingsFor(owner.Id);
        var execution = new ComboBox { ItemsSource = Orchestration.Executions, SelectedItem = plan.Execution, Width = 130, Margin = new Thickness(0, 0, 8, 4) };
        var profile = new ComboBox { ItemsSource = Enum.GetNames<ResourceProfile>(), SelectedItem = ResourceGovernor.Shared.Profile.ToString(), Width = 120, Margin = new Thickness(0, 0, 8, 4) };
        TextBox Number(int value) => new() { Text = value.ToString(), Width = 70, Margin = new Thickness(0, 0, 8, 4) };
        var calls = Number(plan.MaxCalls);
        var tokens = Number(plan.MaxTokens);
        var cloud = Number(plan.MaxCloudCalls);
        var again = Number(plan.AutoContinue);
        again.ToolTip = "When the calls or tokens run out and work is left, take the same amount again this many times without asking. Cloud calls are never extended.";
        var saved = MissionNote("");
        void SaveLimits()
        {
            int Read(TextBox box, int min, int max, int fallback) => int.TryParse(box.Text, out var n) ? Math.Clamp(n, min, max) : fallback;
            var next = new ProjectRunSettings((string)execution.SelectedItem, Read(calls, 1, 2000, plan.MaxCalls), Read(tokens, 1000, 50_000_000, plan.MaxTokens), Read(cloud, 0, 200, plan.MaxCloudCalls), Read(again, 0, 20, plan.AutoContinue));
            SaveRunSettings(owner.Id, next);
            ResourceGovernor.Shared.Profile = Enum.Parse<ResourceProfile>((string)profile.SelectedItem);
            store.Save("resource-profile", ResourceGovernor.Shared.Profile);
            saved.Text = $"Saved. {next.Execution}; at most {next.MaxCalls} calls, {next.MaxTokens:N0} tokens and {next.MaxCloudCalls} cloud calls per run{(next.AutoContinue > 0 ? $", then up to {next.AutoContinue} more rounds of calls and tokens by itself" : "")}; {ResourceGovernor.Shared.Profile} resources.";
            plan = next;
        }
        missionStatic.Children.Add(Heading("How this project runs"));
        missionStatic.Children.Add(new WrapPanel { Children = { MissionNote("Execution"), execution, MissionNote("Resources"), profile } });
        missionStatic.Children.Add(new WrapPanel { Children = { MissionNote("Max calls"), calls, MissionNote("Max tokens"), tokens, MissionNote("Max cloud calls"), cloud, MissionNote("Continue by itself"), again, Small("Save", SaveLimits) } });
        missionStatic.Children.Add(saved);
        missionStatic.Children.Add(MissionNote("Automatic: one agent for simple requests, a swarm for requests with several independent parts. Local only keeps every call on this PC. Manual waits for you to approve the plan."));
        if (TeamScoped(owner.Id)) missionStatic.Children.Add(MissionNote("This project has a saved team, so Single agent does not apply here: the team takes every request."));
        else if (ProjectRoster(owner).Length > 0) missionStatic.Children.Add(MissionNote("With agents assigned to this project, Single agent sends each request to the first assigned agent alone."));

        var instruction = new TextBox { MinWidth = 220, Margin = new Thickness(0, 0, 8, 4), AcceptsReturn = false };
        var standing = new CheckBox { Content = "Keep for future runs", Margin = new Thickness(0, 4, 8, 4), Foreground = Res("Muted") };
        var added = MissionNote("");
        missionStatic.Children.Add(Heading("Add an instruction"));
        missionStatic.Children.Add(new WrapPanel { Children = { instruction, standing, Small("Add", () =>
        {
            var text = instruction.Text.Trim();
            if (text.Length == 0) return;
            var reaches = TakesInstruction(owner.Id);
            if (!reaches && standing.IsChecked != true)
            {
                // Nothing would read it: a finished run takes no more instructions and the next request starts a new run. The text stays in the box.
                added.Text = "Not added: no run is active or waiting to resume. Tick Keep for future runs to save it for the next one.";
                return;
            }
            if (reaches) ControlObjective(owner.Id, new ObjectiveControl("note", Value: text)); // reaches tasks that start after it
            if (standing.IsChecked == true) ProjectMemory.Add(store, family, "instruction", text, "You", local: ChatLocalOnly(owner.Id)); // typed for a local-only chat: kept out of cloud prompts like its other memory
            added.Text = reaches ? "" : "Saved for future runs.";
            instruction.Clear();
            RefreshMission(dynamicOnly: true);
        }) } });
        missionStatic.Children.Add(added);

        missionProviders = SelectObjectiveProviders(Effective(), FittingRoster(), !IsLocalOnly(owner.Id) && ToolPath.Find("gemini") is not null,
            !IsLocalOnly(owner.Id) && ToolPath.Find("grok") is not null, UltronSettings.On).Providers.Select(p => p.Name).ToArray();
        missionCatalog = LeadershipCatalog(owner);
    }

    private void BuildMissionDynamic()
    {
        var owner = project!;
        var family = FamilyOf(owner.Id) ?? owner.Id;
        var panel = missionDynamic!;
        panel.Children.Clear();
        var run = store.Load<ObjectiveRun?>(ObjectiveKey(owner.Id), null);
        var live = liveObjectives.ContainsKey(owner.Id);
        var plan = RunSettingsFor(owner.Id);

        LeadershipPanel(owner, panel, run);
        panel.Children.Add(Heading("Run"));
        if (run is null) panel.Children.Add(MissionNote("No run yet. Send a request with several parts (or set Execution to Swarm) to start one."));
        else
        {
            panel.Children.Add(new TextBlock { Text = (live ? "● " : "") + run.Status, Foreground = StatusBrush(run.Status), FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 2) });
            panel.Children.Add(MissionNote($"{run.Calls}/{(long)plan.MaxCalls * (1 + run.Extra)} calls · {run.CloudCalls}/{plan.MaxCloudCalls} cloud calls · {run.ReportedTokens:N0}/{(long)plan.MaxTokens * (1 + run.Extra):N0} reported tokens" +
                " · subscriptions and local models have no per-call price, so usage is counted in calls and tokens"));
            var resumable = !live && (run.Status is "Interrupted" or "Running" or "Planning" or "Awaiting approval" ||
                run.Status is "Failed" or "Partial" or "Needs independent review" && ObjectiveWorkflow.Resumable(run));
            var actions = new WrapPanel();
            if (live) actions.Children.Add(Small("Pause", () => PauseObjective(owner.Id)));
            if (run.Status == "Awaiting approval" && !run.Approved) actions.Children.Add(Small("Approve plan", () => { ControlObjective(owner.Id, new("approve")); _ = RunObjectiveAsync(owner, null); }));
            // Out of calls or tokens: a plain resume would stop again at once.
            var spent = run.Calls >= (long)plan.MaxCalls * (1 + run.Extra) - 2 || run.ReportedTokens >= (long)plan.MaxTokens * (1 + run.Extra);
            if (resumable && spent && run.Status != "Awaiting approval")
                actions.Children.Add(Small($"Continue (+{plan.MaxCalls} calls, +{plan.MaxTokens:N0} tokens)", () => { ControlObjective(owner.Id, new("extend")); _ = RunObjectiveAsync(owner, null); }, activeRun is null));
            else if (resumable && run.Status != "Awaiting approval") actions.Children.Add(Small("Resume", () => _ = RunObjectiveAsync(owner, null), activeRun is null));
            if (actions.Children.Count > 0) panel.Children.Add(actions);
            if (run.Notes is { Length: > 0 } notes) panel.Children.Add(MissionNote("Added instructions: " + string.Join(" · ", notes)));

            if (run.Steps.Length > 0)
            {
                panel.Children.Add(Heading("Task graph"));
                panel.Children.Add(GraphView(run));
                panel.Children.Add(Heading("Tasks"));
                foreach (var step in run.Steps) panel.Children.Add(TaskCard(owner, run, step, live));
            }
            if (run.Answer is { } answer)
            {
                panel.Children.Add(Heading($"Result{(run.AuthorName is { } author ? $" · written by {author}" : "")}"));
                panel.Children.Add(new TextBlock { Text = answer[..Math.Min(1500, answer.Length)], TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(2, 0, 0, 4) });
                if (run.Feedback is { } feedback) panel.Children.Add(MissionNote("Independent review: " + feedback));
            }
            panel.Children.Add(Heading("Agent messages"));
            foreach (var item in run.Events.TakeLast(12).Reverse())
                panel.Children.Add(MissionNote($"{item.At:HH:mm:ss} · {item.Stage} · {item.Name ?? item.Provider.ToString()} · {item.Detail[..Math.Min(220, item.Detail.Length)]}"));
        }

        panel.Children.Add(Heading("Hardware"));
        var governor = ResourceGovernor.Shared;
        var limits = governor.Limits;
        if (governor.Latest is { } sample)
            panel.Children.Add(MissionNote($"CPU {sample.CpuPercent:0}% · RAM {sample.RamFreeGb:0.0} of {sample.RamTotalGb:0.0} GB free · " +
                (sample.VramFreeGb >= 0 ? $"VRAM {sample.VramFreeGb:0.0} of {sample.VramTotalGb:0.0} GB free" : "VRAM not measurable") +
                (sample.GpuPercent is { } gpu ? $" · GPU {gpu:0}%" : "") + (sample.LoadedModels.Length > 0 ? $" · loaded: {string.Join(", ", sample.LoadedModels)}" : " · no model loaded")));
        else panel.Children.Add(MissionNote("Measuring…"));
        panel.Children.Add(MissionNote($"{governor.Profile}: up to {limits.MaxLocal} local and {limits.MaxParallel} total at once; keeps {limits.RamReserveGb:0.#} GB RAM and {limits.VramReserveGb:0.#} GB VRAM free; holds local work above {limits.CpuCeiling:0}% CPU."));
        foreach (var lease in governor.Active) panel.Children.Add(MissionNote($"Running: {lease.Label}{(lease.Local ? $" (local, {lease.VramGb:0.#} GB VRAM)" : "")} since {lease.At:HH:mm:ss}"));
        foreach (var need in governor.Queued) panel.Children.Add(MissionNote($"Waiting for resources: {need.Label}{(governor.Refusal(need) is { } why ? " · " + why : "")}"));

        MemoryPanel(owner, panel, family);
    }

    // Who leads, advises, reviews and works, with the same controls as chat ("switch the lead to Opus", "stop using Claude",
    // "go back to automatic"). Every change goes through ChangeLeadership, so a missing or stopped model is refused the same way.
    private void LeadershipPanel(Project owner, StackPanel panel, ObjectiveRun? run)
    {
        var policy = LeadershipFor(owner.Id);
        panel.Children.Add(Heading("Leadership"));
        panel.Children.Add(MissionNote(Leadership.Describe(policy, missionCatalog)));
        if (run is not null && (run.Leading != LeadershipMode.Automatic || run.Reviewer is not null || run.Stopped is { Length: > 0 } || run.PlanVersion > 0))
            panel.Children.Add(MissionNote("Latest run: " + DescribeRunLeadership(run, policy)));
        var actions = new WrapPanel();
        var leads = Leadership.Eligible(LeadRole.Lead, missionCatalog, policy).Select(c => c.Label).ToArray();
        if (leads.Length > 0)
        {
            var current = missionCatalog.FirstOrDefault(c => c.Choice == policy.Lead)?.Label;
            var pick = new ComboBox { ItemsSource = leads, SelectedItem = current, Width = 170, Margin = new Thickness(0, 0, 6, 4), ToolTip = "Lead: plans, reviews worker output and writes the answer" };
            pick.SelectionChanged += (_, _) => { if (pick.SelectedItem is string label && label != current) ChangeLeadership(owner, new OrchestrationDirective(false, Lead: label, KeepGoing: true), missionCatalog); };
            actions.Children.Add(MissionNote("Lead"));
            actions.Children.Add(pick);
        }
        if (Leadership.Eligible(LeadRole.Verifier, missionCatalog, policy).Where(c => c.Choice != policy.Lead).Select(c => c.Label).ToArray() is { Length: > 0 } checkers)
        {
            var current = missionCatalog.FirstOrDefault(c => c.Choice == policy.Reviewer)?.Label;
            var pick = new ComboBox { ItemsSource = checkers, SelectedItem = current, Width = 170, Margin = new Thickness(0, 0, 6, 4), ToolTip = "Reviewer: checks the finished answer, and never wrote it" };
            pick.SelectionChanged += (_, _) => { if (pick.SelectedItem is string label && label != current) ChangeLeadership(owner, new OrchestrationDirective(false, Reviewer: label, KeepGoing: true), missionCatalog); };
            actions.Children.Add(MissionNote("Reviewer"));
            actions.Children.Add(pick);
        }
        var places = new[] { "Local and cloud", "Local first", "Local only" };
        var where = new ComboBox { ItemsSource = places, SelectedIndex = (int)policy.Local, Width = 130, Margin = new Thickness(0, 0, 6, 4), ToolTip = "Where this project's work may run" };
        where.SelectionChanged += (_, _) => { if (where.SelectedIndex >= 0 && where.SelectedIndex != (int)policy.Local) ChangeLeadership(owner, new OrchestrationDirective(false, Local: (LocalPolicy)where.SelectedIndex), missionCatalog); };
        actions.Children.Add(MissionNote("Work runs"));
        actions.Children.Add(where);
        if (policy.Local == LocalPolicy.Prefer)
            foreach (var family in missionCatalog.Where(c => c.Cloud && !policy.Stops(c.Family) && c.Family is "claude" or "codex").Select(c => c.Family).Distinct())
            {
                var may = new CheckBox { Content = $"Lead may give tasks to {family}", IsChecked = policy.Escalate?.Contains(family) == true, Foreground = Res("Muted"), Margin = new Thickness(0, 4, 8, 4), ToolTip = "On your subscription, inside the cloud call limit. Never a model billed per call." };
                may.Click += (_, _) => ChangeLeadership(owner, new OrchestrationDirective(false, Escalate: [.. (policy.Escalate ?? []).Where(f => f != family), .. may.IsChecked == true ? new[] { family } : []]), missionCatalog);
                actions.Children.Add(may);
            }
        if (policy.Mode != LeadershipMode.Automatic || policy.Reviewer is not null || policy.Workers is not null)
            actions.Children.Add(Small("Back to automatic", () => ChangeLeadership(owner, new OrchestrationDirective(false, Revert: true), missionCatalog)));
        foreach (var family in missionCatalog.Where(c => c.Cloud).Select(c => c.Family).Distinct())
            actions.Children.Add(policy.Stops(family)
                ? Small($"Allow {family} again", () => ChangeLeadership(owner, new OrchestrationDirective(false, Allow: [family]), missionCatalog))
                : Small($"Stop {family}", () => ChangeLeadership(owner, new OrchestrationDirective(false, Stop: [family]), missionCatalog)));
        panel.Children.Add(actions);
        var budget = RunSettingsFor(owner.Id).MaxCloudCalls;
        var team = ProjectRoster(owner).Select(id => agentProfiles.FirstOrDefault(a => a.Id == id)).OfType<AgentProfile>().ToArray();
        if (policy.Local == LocalPolicy.Strict && (budget > 0 || team.Any(a => Thinker.Parse(a.Thinker)?.Agent is Agent.Claude or Agent.Codex)))
            panel.Children.Add(MissionNote($"Local only is on, so the {budget} allowed cloud calls are not used and agents on Claude or Codex sit out. Choose Local first to let them help."));
        if (team.Length > 0)
        {
            panel.Children.Add(MissionNote("What each agent really gets"));
            var kits = new WrapPanel();
            foreach (var a in team) kits.Children.Add(Small(a.Name, () => ShowKit(a, owner)));
            panel.Children.Add(kits);
        }
    }

    /// <summary>The instructions an agent really gets on this project, what was left out and why, and which tools it can be given.</summary>
    internal string KitText(AgentProfile a, Project owner)
    {
        var localOnly = IsLocalOnly(owner.Id) || LeadershipFor(owner.Id).Local == LocalPolicy.Strict;
        var auto = Thinker.Parse(a.Thinker) is { Auto: true };
        string? why = null;
        ObjectiveProvider? p = null;
        if (!auto) TryAgentProvider(a, localOnly, out p, out why);
        var engine = p?.Agent ?? Thinker.Parse(a.Thinker)?.Agent ?? Agent.Ollama;
        var leftOut = new List<string>();
        var room = TeamSkillRoom(engine);
        var persona = TeamScoped(owner.Id) ? TeamPersona(a, owner.Id, leftOut, room) : AgentPrelude(a with { Skills = null }, owner.Id) + TeamSkills(a, leftOut, room);
        var can = auto ? "decided by the model that is picked" : p is null ? "none, it cannot run now" : string.Join(", ", new (string Name, TaskNeeds Needs)[]
        {
            ("web pages", TextOnly with { Browser = true }), ("project files", TextOnly with { Files = true }), ("downloads", TextOnly with { Download = true }),
            ("terminal", TextOnly with { Terminal = true }), ("apps you connected", TextOnly with { Connector = true }),
        }.Where(t => TakesTools(p, t.Needs)).Select(t => t.Name)) is { Length: > 0 } some ? some : "none: this model works from text only";
        var screen = settings.ComputerUse == "never" ? "off for everyone in Settings" : a.UseComputer != true ? "off for this agent" : engine is Agent.Codex or Agent.Claude or Agent.Ollama ? "on, when a task has tools" : "set by its own switch";
        return $"""
            Model: {(auto ? "picked when the run starts" : p?.Model?.Name ?? (engine == Agent.Ultron ? "Watts on " + UltronFor(a).Model : p?.CloudModel ?? engine.ToString()))}
            Can run now: {(auto || why is null ? "yes" : "no, " + why)}
            Tools it can be given when a task needs them: {can}
            Mouse and keyboard: {screen}
            Skills: {(a.Skills ?? []).Length} assigned, room for {room:N0} characters
            Left out: {(leftOut.Count == 0 ? "nothing" : string.Join("; ", leftOut))}

            Instructions it gets, {persona.Length:N0} characters:

            {persona}
            """;
    }

    private void ShowKit(AgentProfile a, Project owner) => new Window
    {
        Title = a.Name + " on " + owner.Name, Owner = this, Width = 760, Height = 620, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Res("Panel"),
        Content = new TextBox { Text = Vault.Scrub(KitText(a, owner), Vault.Secrets(store)), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0), Background = Res("Panel"), Foreground = Res("Text"), Padding = new Thickness(16) },
    }.Show();

    /// <summary>The dependency graph as levels: each level runs after the one above it; tasks in a level can run at once.</summary>
    private FrameworkElement GraphView(ObjectiveRun run)
    {
        var level = new Dictionary<string, int>();
        int Depth(WorkTask task) => level.TryGetValue(task.Id, out var d) ? d
            : level[task.Id] = task.DependsOn.Length == 0 ? 0 : 1 + task.DependsOn.Max(id => Depth(run.Steps.First(s => s.Task.Id == id).Task));
        foreach (var step in run.Steps) Depth(step.Task);
        var stack = new StackPanel();
        foreach (var group in run.Steps.GroupBy(s => level[s.Task.Id]).OrderBy(g => g.Key))
        {
            if (group.Key > 0) stack.Children.Add(new TextBlock { Text = "↓", Foreground = Res("Muted"), Margin = new Thickness(12, 0, 0, 0) });
            var row = new WrapPanel();
            foreach (var step in group)
                row.Children.Add(new Border
                {
                    BorderBrush = StatusBrush(step.Task.Status), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(0, 2, 6, 2),
                    ToolTip = $"{step.Task.Title}\n{step.Task.Status}{(step.Assigned is { } who ? " · " + who : "")}",
                    Child = new TextBlock { Text = step.Task.Id, FontSize = 12, Foreground = StatusBrush(step.Task.Status) }
                });
            stack.Children.Add(row);
        }
        return stack;
    }

    private FrameworkElement TaskCard(Project owner, ObjectiveRun run, ObjectiveStep step, bool live)
    {
        var status = step.Task.Status;
        var card = new Border { BorderBrush = Res("GlassRim"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 0, 6) };
        var body = new StackPanel();
        body.Children.Add(new DockPanel { Children =
        {
            new TextBlock { Text = status, Foreground = StatusBrush(status), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 8, 0) },
            new TextBlock { Text = $"{step.Task.Id} · {step.Task.Title}", FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
        } });
        var elapsed = step.Started is { } start ? ((step.Finished ?? DateTimeOffset.Now) - start).TotalSeconds : (double?)null;
        var used = run.Events.Where(e => e.Stage == step.Task.Id).Sum(e => (e.InputTokens ?? 0) + (e.OutputTokens ?? 0));
        body.Children.Add(MissionNote($"{step.Role} · {(step.Assigned is { } who ? who : "not assigned yet")}{(step.Pinned is { } pin ? $" (you chose {pin})" : "")}" +
            $"{(step.Task.DependsOn.Length > 0 ? " · after " + string.Join(", ", step.Task.DependsOn) : "")} · attempt {step.Attempts}" +
            $"{(elapsed is { } s ? $" · {s:0}s" : "")}{(used > 0 ? $" · {used:N0} tokens" : "")}{(step.TriedNames is { Length: > 0 } tried ? " · replaced: " + string.Join(", ", tried) : "")}"));
        if (step.Tools is { } ran) body.Children.Add(MissionNote(ran == "none" ? "No tool ran: this result is what the model already knew or was given." : "Tools that ran: " + ran));
        if (step.Proof is { } proof) body.Children.Add(MissionNote(proof.Label));
        var actions = new WrapPanel();
        if (status is "Pending" or "Running") actions.Children.Add(Small("Cancel", () => ControlObjective(owner.Id, new("cancel", step.Task.Id))));
        if (status is "Failed" or "Cancelled" or "Blocked" or "Interrupted") actions.Children.Add(Small("Retry", () => ControlObjective(owner.Id, new("retry", step.Task.Id))));
        if (status != "Done" && missionProviders.Length > 0)
        {
            var pick = new ComboBox { ItemsSource = missionProviders, SelectedItem = step.Pinned ?? step.Assigned, Width = 150, Margin = new Thickness(0, 0, 6, 4), ToolTip = "Reassign this task" };
            pick.SelectionChanged += (_, _) => { if (pick.SelectedItem is string name && name != step.Pinned) ControlObjective(owner.Id, new("reassign", step.Task.Id, name)); };
            actions.Children.Add(pick);
        }
        var output = new TextBlock { Text = step.Task.Result ?? "", TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 0) };
        if (!string.IsNullOrWhiteSpace(step.Task.Result))
            actions.Children.Add(Small("Output", () => output.Visibility = output.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible));
        body.Children.Add(actions);
        body.Children.Add(output);
        card.Child = body;
        return card;
    }
}
