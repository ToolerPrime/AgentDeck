using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentDeck;

public partial class MainWindow
{
    private Roster roster = new(false, false, []);
    private List<Assignment> usage = [];
    private List<RunRecord> runs = [];
    private List<WorkPlan> plans = [];
    private static readonly string[] RunModes = ["Ask", "Plan", "Build", "Full", "Orchestrate"];
    private (string Prompt, WorkTask[] Tasks)? approvedPlan;
    private string WorktreeStorage => Path.Combine(data, "worktrees");
    private CancellationTokenSource? activeRun;
    private int healthGeneration;
    private string Workspace => Path.Combine(data, "provider-workspace");

    private void InitializeRuntime()
    {
        usage = store.Load<List<Assignment>>("assignments", []);
        runs = store.Load<List<RunRecord>>("runs", []);
        for (var i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            if (run.Status != "Running") continue;
            runs[i] = run with { Status = "Interrupted", Updated = DateTimeOffset.Now };
            Log($"{run.Id[..8]} · Interrupted during a previous session.");
        }
        store.Save("runs", runs);
        plans = store.Load<List<WorkPlan>>("plans", []).Select(TaskGraph.Recover).ToList();
        store.Save("plans", plans);
        Closing += OnClosing;
        RefreshUsage();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (activeRun is null) return;
        e.Cancel = true;
        activeRun.Cancel();
        ExecutionStatus.Text = "Cancelling. Close again after the run stops.";
    }

    private async void UpdateHealth()
    {
        var generation = ++healthGeneration;
        var snapshot = settings;
        CodexHealth.Text = HealthText("Codex", "codex", snapshot.CodexPaused);
        ClaudeHealth.Text = HealthText("Claude Code", "claude", snapshot.ClaudePaused);
        LocalHealth.Text = snapshot.LocalPaused ? "Local models · Paused" : "Local models · Checking availability";
        var results = await Task.WhenAll(CheckCodex(snapshot), CheckClaude(snapshot));
        LocalModel[] models = [];
        string? resident = null;
        try
        {
            if (!snapshot.LocalPaused)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
                models = await LocalInference.DiscoverAsync(timeout.Token);
                if (models.Any(model => model.GgufPath is null)) resident = await OllamaClient.ResidentStatusAsync(timeout.Token);
            }
        }
        catch (Exception) { /* Health display reports unavailability. */ }
        if (generation != healthGeneration)
            return;
        roster = new Roster(results[0].Ready, results[1].Ready, models);
        CodexHealth.Text = results[0].Label;
        ClaudeHealth.Text = results[1].Label;
        LocalHealth.Text = snapshot.LocalPaused ? "Local models · Paused" : models.Length == 0
            ? "No local models available" : $"{models.Length} local models ({models.Count(m => m.Vision)} vision)" +
                (resident is null ? "" : $"\n{resident}");
        localModelCount = models.Length;
        RenderUsage();
        if (activeRun is null)
            ComposerStatus.Text = "Read-only assistant runs · project folders are private unless you explicitly attach content.";
    }

    private async Task<(bool Ready, string Label)> CheckCodex(Settings snapshot)
    {
        if (snapshot.CodexPaused || ToolPath.Find("codex") is null)
            return (false, HealthText("Codex", "codex", snapshot.CodexPaused));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        try
        {
            using var codex = new CodexClient(Workspace);
            var plan = await codex.InitializeAsync(timeout.Token);
            var limits = await codex.GetLimitsAsync(timeout.Token);
            codexUsage = (plan, limits.Windows, DateTimeOffset.Now);
            return (limits.CanRun, $"Codex · {plan}\n{limits.Display}");
        }
        catch (Exception ex) { return (false, $"Codex · {ShortError(ex)}"); }
    }

    private async Task<(bool Ready, string Label)> CheckClaude(Settings snapshot)
    {
        if (snapshot.ClaudePaused || ToolPath.Find("claude") is null)
            return (false, HealthText("Claude Code", "claude", snapshot.ClaudePaused));
        if (!snapshot.ClaudeCreditsOff)
            return (false, "Claude Code · Confirm usage credits are off in Settings.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        try
        {
            await ClaudeClient.VerifyAsync(Workspace, timeout.Token);
            return (true, "Claude Code · Subscription CLI ready");
        }
        catch (Exception ex) { return (false, $"Claude Code · {ShortError(ex)}"); }
    }

    private async void Submit(object sender, RoutedEventArgs e)
    {
        if (project is null || activeRun is not null || string.IsNullOrWhiteSpace(Prompt.Text))
            return;
        var prompt = TextSafety.Clean(Prompt.Text.Trim());
        var images = draft.Where(x => x.IsImage).ToArray();
        var mode = RunMode.SelectedItem as string ?? "Ask";
        var orchestrate = mode == "Orchestrate";
        var planOnly = mode == "Plan";
        var worktreeRun = mode is "Build" or "Full";
        var delegated = DelegateTask.IsChecked == true || worktreeRun || planOnly;
        var approved = approvedPlan is { } pending && pending.Prompt == prompt ? pending.Tasks : null;
        approvedPlan = null;
        string? branch = null;
        var agent = ActiveAgent;
        (Agent Agent, LocalModel? Model) route;
        string context;
        try
        {
            if (images.Length > 6 || images.Sum(x => x.Bytes) > 24 * 1024 * 1024)
                throw new InvalidOperationException("A run can use up to six images totaling 24 MB.");
            if (images.Any(x => Path.GetExtension(x.Path).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg")))
                throw new InvalidOperationException("Model input supports PNG and JPEG. You can preview other image formats in AgentDeck.");
            var skillText = selectedSkills.Select(CapabilityRegistry.Instructions).ToArray();
            context = BuildContext(prompt, draft);
            freshContext = false;
            if (skillText.Length > 0)
                context += "\n\nUser-selected skills:\n" + string.Join("\n\n", skillText);
            if (context.Length > 30000)
                throw new InvalidOperationException("Selected skills and attachments exceed the context limit.");
            if (orchestrate)
            {
                if (images.Length > 0 || context.Length > 20000)
                    throw new InvalidOperationException("Orchestrate uses text only and supports up to 20,000 context characters.");
                await RunObjectiveAsync(project, context);
                return;
            }
            if (agent is not null)
            {
                route = AgentRoute(agent, worktreeRun || planOnly, ref delegated);
                ClaudeClient.Model.Value = ClaudeModel(agent);
                context = AgentPrelude(agent) + context;
            }
            else route = worktreeRun || planOnly
                ? Coordinator.RouteWorktree(settings, roster, usage, images.Length > 0, DateTimeOffset.Now)
                : Coordinator.Route(settings, roster, usage, images.Length > 0, Coordinator.IsSimple(prompt), delegated, DateTimeOffset.Now);
            if ((worktreeRun || planOnly) && project.Root is null)
                throw new InvalidOperationException("Set a project folder in Project tools before using Plan, Build, or Full mode.");
            if (planOnly)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                branch = await GitWorkspace.CurrentBranchAsync(project.Root!, timeout.Token);
            }
            if (worktreeRun)
            {
                if (route.Model is not LocalModel worker || !LocalWorker.Supports(worker))
                    throw new InvalidOperationException("Worktree runs need a local model with tool support. Choose one in Settings.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                branch = await GitWorkspace.CurrentBranchAsync(project.Root!, timeout.Token);
                if (mode == "Build" && MessageBox.Show(this, $"Create a new worktree from {branch} and let {worker.Name} edit files there?\n\n" +
                    $"Validation command: {project.Validation ?? "none"}\n\nYour checkout is not changed. You review the diff before anything is kept.",
                    "Approve worktree run", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                    return;
            }
        }
        catch (Exception ex) { ComposerStatus.Text = ShortError(ex); return; }

        var allowHandoff = mode == "Ask" && !delegated && agent is null && settings.LimitHandoff &&
            settings.Mode is not ("GPT only" or "Claude only" or "Manual assignment");
        var initialProvider = route.Agent;
        var backup = allowHandoff ? AlternateProvider(route.Agent, images.Length > 0) : null;
        if (backup is { } available && NearProviderLimit(route.Agent))
        {
            route = available;
            backup = null;
        }

        var run = new RunRecord(Guid.NewGuid().ToString("N"), project.Id, prompt[..Math.Min(180, prompt.Length)], "Running", DateTimeOffset.Now);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(worktreeRun ? 30 : 8));
        activeRun = cancellation;
        SetBusy(true);
        TextBox? streaming = null;
        var status = "Completed";
        try
        {
            UpdateRun(run);
            AddEntry(new Entry("You", prompt, draft.ToArray()));
            Prompt.Clear();
            selectedSkills = [];
            RefreshSkillsLabel();
            draft.Clear();
            RefreshDraft();
            if (planOnly)
            {
                var files = await GitWorkspace.ListFilesAsync(project.Root!, cancellation.Token);
                var tasks = await Coordinator.PlanAsync(Workspace, route.Agent, context, images, files, ShowEvent, RecordAssignment,
                    cancellation.Token, route.Agent == Agent.Ollama ? route.Model : null);
                AddPlanCard(prompt, tasks);
                status = "Plan ready for review";
            }
            else if (worktreeRun)
            {
                if (!await RunInWorktreeAsync(run, project, branch!, route, context, images, approved, mode == "Full", ShowEvent, cancellation.Token))
                    status = "Needs review: some tasks failed";
            }
            else
            {
                if (initialProvider != route.Agent)
                    Log($"{run.Id[..8]} · {initialProvider} is near its usage limit. {route.Agent} continued the request.");
                string? partial = null;
                try
                {
                    await Coordinator.RunAsync(Workspace, route, context, images, delegated, item =>
                    {
                        if (!item.Final && item.Output is not null) partial = item.Output;
                        ShowEvent(item);
                    }, RecordAssignment, cancellation.Token);
                }
                catch (InvalidOperationException ex) when (backup is not null &&
                    !cancellation.IsCancellationRequested && LimitHandoff.IsUsageLimit(ex.Message))
                {
                    var previous = route.Agent;
                    route = backup.Value;
                    Log($"{run.Id[..8]} · {previous} reached its usage limit. Handed off to {route.Agent}.");
                    var continuation = LimitHandoff.WithPartialOutput(context, partial);
                    await Coordinator.RunAsync(Workspace, route, continuation, images, false, ShowEvent, RecordAssignment, cancellation.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            status = "Cancelled or timed out";
            AddEntry(new Entry("AgentDeck", "The run was cancelled or reached its time limit.", []));
        }
        catch (Exception ex)
        {
            status = "Failed";
            AddEntry(new Entry("AgentDeck", ShortError(ex), []));
            Log($"{run.Id[..8]} · {ShortError(ex)}");
        }
        finally
        {
            try
            {
                if (streaming is not null && streaming.Text.Length == 0)
                    streaming.Text = status;
                UpdateRun(run with { Status = status, Updated = DateTimeOffset.Now });
                ExecutionStatus.Text = status;
                Log($"{run.Id[..8]} · {status}");
            }
            finally
            {
                activeRun = null;
                SetBusy(false);
            }
        }

        void ShowEvent(RunEvent item)
        {
            var label = item.Agent == Agent.Ollama && route.Model is LocalModel model ? model.Name : item.Agent.ToString();
            if (agent is not null) label = $"{agent.Name} · {label}";
            if (item.Output is null)
            {
                Log($"{run.Id[..8]} · {label} · {item.Stage}");
                ExecutionStatus.Text = item.Stage;
                ThinkingLabel.Text = item.Stage;
                if (!item.Final)
                {
                    streaming = RenderEntry(new Entry($"{label} · {item.Stage}", "", []));
                    Motion.Enter(Conversation.Children[^1]);
                }
                return;
            }
            if (streaming is null) return;
            Type(streaming, item.Output);
            if (!item.Final) return;
            entries.Add(new Entry($"{label} · {item.Stage}", item.Output, []));
            if (agent is not null) Remember(agent, item.Output);
            store.Save($"entries:{run.Project}", entries);
            streaming = null;
        }
    }

    private async Task<bool> RunInWorktreeAsync(RunRecord run, Project owner, string branch, (Agent Agent, LocalModel? Model) route,
        string context, Attachment[] images, WorkTask[]? approved, bool autoKeep, Action<RunEvent> show, CancellationToken ct)
    {
        var worktree = await GitWorkspace.CreateAsync(owner.Root!, branch, WorktreeStorage, ct);
        Log($"{run.Id[..8]} · Worktree {worktree}");
        var box = new WorkerSandbox(worktree, WorktreeStorage, owner.Validation);
        var tasks = approved ?? await Coordinator.PlanAsync(Workspace, route.Agent, context, images, box.List(""), show,
            RecordAssignment, ct, route.Agent == Agent.Ollama ? route.Model : null);
        var plan = new WorkPlan(run.Id, owner.Id, worktree, owner.Validation, tasks, DateTimeOffset.Now);
        SavePlan(plan);
        plan = await Coordinator.ExecutePlanAsync(plan, box, route.Model!, SavePlan, show, RecordAssignment, ct, PickSenior, Workspace);
        var complete = plan.Tasks.All(t => t.Status == "Done");
        var summary = new StringBuilder(string.Join("\n", plan.Tasks.Select(t => $"{t.Status} · {t.Id} · {t.Title}")));
        if (complete && box.Validation is not null)
        {
            var (exit, output) = await box.ValidateAsync(ct);
            complete = exit == 0;
            summary.Append($"\n\nValidation `{box.Validation}` exited {exit}\n{output[^Math.Min(1500, output.Length)..]}");
        }
        // Full mode keeps changes only when every task finished and a configured validation command passed.
        if (autoKeep && complete && box.Validation is not null && box.Changed.Count > 0)
        {
            var commit = await GitWorkspace.CommitAsync(worktree, WorktreeStorage, "agentdeck: " + run.Objective[..Math.Min(60, run.Objective.Length)], box.Changed, ct);
            AddEntry(new Entry("AgentDeck · Full mode", $"{summary}\n\nValidation passed, so the changes were kept: {commit}\nWorktree branch only. Your checkout is unchanged.\nWorktree: {worktree}", []));
            return true;
        }
        if (autoKeep)
            summary.Insert(0, box.Validation is null ? "Full mode needs a validation command before it keeps changes automatically. Review them here.\n\n"
                : "Validation or a task did not pass, so Full mode left the changes for review.\n\n");
        var review = await GitWorkspace.ReviewAsync(worktree, ct);
        summary.Append($"\n\nWorktree: {worktree}\n\n{review[..Math.Min(12000, review.Length)]}");
        AddReview(new Entry("AgentDeck · Review worker changes", summary.ToString(), []), worktree, run.Objective, box.Changed);
        return complete;
    }

    private void RunModeChanged(object sender, SelectionChangedEventArgs e)
    {
        var mode = RunMode.SelectedItem as string ?? "Ask";
        RunModeHint.Text = mode switch
        {
            "Orchestrate" => "Agents plan, delegate and review a text objective",
            "Plan" => "Plan tasks for your approval",
            "Build" => "Workers edit a worktree, you review",
            "Full" => "Workers edit, kept if validation passes",
            _ => "Answers only, no edits"
        };
        if (settings.PermissionMode == mode) return;
        settings = settings with { PermissionMode = mode };
        store.Save("settings", settings);
    }

    private void AddPlanCard(string prompt, WorkTask[] tasks)
    {
        var text = string.Join("\n\n", tasks.Select(t =>
            $"{t.Id}{(t.DependsOn.Length > 0 ? $" (after {string.Join(", ", t.DependsOn)})" : "")} · {t.Title}\n{t.Objective}\nDone when: {t.Acceptance}"));
        var entry = new Entry("AgentDeck · Plan for review", text, []);
        if (project is null) return;
        entries.Add(entry);
        store.Save($"entries:{project.Id}", entries);
        var card = (StackPanel)RenderEntry(entry).Parent;
        var build = new Button { Content = "Build this plan in a worktree" };
        build.Click += (_, _) =>
        {
            if (activeRun is not null) return;
            approvedPlan = (prompt, tasks);
            RunMode.SelectedItem = "Build";
            Prompt.Text = prompt;
            build.IsEnabled = false;
            Submit(build, new RoutedEventArgs());
        };
        card.Children.Add(build);
        ConversationScroll.ScrollToEnd();
    }

    /// <summary>Escalations go to whichever senior the balanced router picks now, so neither provider is the default fixer.</summary>
    private Agent? PickSenior()
    {
        try
        {
            var senior = Coordinator.Route(settings, roster with { Models = [] }, usage, false, false, false, DateTimeOffset.Now).Agent;
            return senior == Agent.Ollama ? null : senior;
        }
        catch (InvalidOperationException) { return null; }
    }

    private void SavePlan(WorkPlan plan)
    {
        plans.RemoveAll(x => x.RunId == plan.RunId);
        plans.Add(plan);
        if (plans.Count > 50) plans.RemoveRange(0, plans.Count - 50);
        store.Save("plans", plans);
    }

    private void AddReview(Entry entry, string worktree, string objective, IReadOnlyList<string> changed)
    {
        if (project is null) return;
        entries.Add(entry);
        store.Save($"entries:{project.Id}", entries);
        var card = (StackPanel)RenderEntry(entry).Parent;
        var keep = new Button { Content = "Keep changes (commit to worktree branch)" };
        var discard = new Button { Content = "Discard changes" };
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        actions.Children.Add(keep);
        actions.Children.Add(discard);
        card.Children.Add(actions);
        async Task Decide(bool commit)
        {
            if (!commit && MessageBox.Show(this, "Discard every uncommitted change in this worktree? Your main checkout is not affected.",
                "Discard worker changes", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            keep.IsEnabled = discard.IsEnabled = false;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try
            {
                string result;
                if (commit)
                    result = "Committed " + await GitWorkspace.CommitAsync(worktree, WorktreeStorage, "agentdeck: " + objective[..Math.Min(60, objective.Length)], changed, timeout.Token);
                else
                {
                    await GitWorkspace.DiscardAsync(worktree, WorktreeStorage, timeout.Token);
                    result = "Discarded worker changes.";
                }
                AddEntry(new Entry("AgentDeck", $"{result}\nWorktree: {worktree}", []));
                Log(result);
            }
            catch (Exception ex)
            {
                ComposerStatus.Text = ShortError(ex);
                keep.IsEnabled = discard.IsEnabled = true;
            }
        }
        keep.Click += async (_, _) => await Decide(true);
        discard.Click += async (_, _) => await Decide(false);
        ConversationScroll.ScrollToEnd();
    }

    // Lets any agent stop and ask; AgentDeck renders the block as a question card.
    internal const string QuestionFormat = "If a decision from the user would change the result, ask before guessing: end your reply with one block\n```question\n{\"question\": \"...\", \"options\": [\"...\", \"...\"], \"multi\": false}\n```\nGive 2 to 5 short options. The user may also write their own answer. Do not ask when a sensible default exists.";

    internal const string AdminFormat = "If the task needs an administrator PowerShell command on this Windows PC, put it in one ```powershell-admin block. It does not run automatically: the user reviews it and approves a Windows UAC prompt, then can send you the output.";
    internal const string TasksFormat = "For work with three or more steps, include a checklist block and keep it current:\n```tasks\n[{\"text\": \"Short imperative step\", \"status\": \"done\"}, {\"text\": \"...\", \"status\": \"active\"}, {\"text\": \"...\", \"status\": \"pending\"}]\n```";

    private bool freshContext;

    private void AnswerQuestion(string question, string answer, bool fresh)
    {
        if (activeRun is not null)
        {
            ComposerStatus.Text = "Wait for the current run to finish, then answer.";
            return;
        }
        Prompt.Text = $"Answer to your question \"{question}\": {answer}";
        freshContext = fresh;
        Submit(this, new RoutedEventArgs());
    }

    private string BuildContext(string prompt, List<Attachment> attachments)
    {
        var context = new StringBuilder("Use the supplied context. If a file operation is requested, explain what to change and return the proposed content.\n");
        context.AppendLine(QuestionFormat);
        context.AppendLine(AdminFormat);
        context.AppendLine(TasksFormat);
        foreach (var entry in entries.TakeLast(freshContext ? 0 : 4))
        {
            if (entry.Text.Length == 0) continue;
            context.AppendLine($"{entry.Author}: {entry.Text[..Math.Min(900, entry.Text.Length)]}");
        }
        context.AppendLine($"Current user request:\n{prompt}");
        foreach (var attachment in attachments.Where(x => !x.IsImage))
        {
            if (attachment.Bytes > 20000 || Path.GetExtension(attachment.Name).ToLowerInvariant() is not
                (".txt" or ".md" or ".log" or ".json" or ".xml" or ".cs" or ".cpp" or ".h" or ".psc" or ".ini" or ".yaml" or ".yml" or ".toml" or ".csv" or ".csproj" or ".sln" or ".xaml" or ".py" or ".js" or ".ts" or ".css" or ".html"))
                throw new InvalidOperationException($"{attachment.Name} is saved as an attachment. Model context requires a supported text file under 20 KB.");
            var text = File.ReadAllText(attachment.Path);
            if (text.Contains('\0') || TextSafety.Clean(text) != text)
                throw new InvalidOperationException($"{attachment.Name} appears to contain binary data or credentials. Attach a sanitized copy.");
            context.AppendLine($"\nAttached document {attachment.Name}:\n{text}");
        }
        if (context.Length > 26000)
            throw new InvalidOperationException("The combined context exceeds 26,000 characters. Shorten the prompt or remove attachments.");
        return context.ToString();
    }

    private (Agent Agent, LocalModel? Model)? AlternateProvider(Agent previous, bool vision)
    {
        if (previous == Agent.Ollama) return null;
        var alternatives = roster with
        {
            Codex = previous != Agent.Codex && roster.Codex && !NearProviderLimit(Agent.Codex),
            Claude = previous != Agent.Claude && roster.Claude && !NearProviderLimit(Agent.Claude)
        };
        try { return Coordinator.Route(settings, alternatives, usage, vision, false, false, DateTimeOffset.Now); }
        catch (InvalidOperationException) { return null; }
    }

    private bool NearProviderLimit(Agent agent)
    {
        var now = DateTimeOffset.Now;
        return agent switch
        {
            Agent.Codex => codexUsage is { } latest && now - latest.At < TimeSpan.FromMinutes(15) &&
                LimitHandoff.NearLimit(latest.Windows, now),
            Agent.Claude => LimitHandoff.NearLimit(ClaudeClient.Limits.Where(x => x.Key is "five_hour" or "seven_day")
                .Select(x => x.Value), now),
            _ => false
        };
    }

    private void SetBusy(bool busy)
    {
        ProjectsList.IsEnabled = !busy;
        RunButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        ResumeButton.IsEnabled = !busy;
        thinkingClock?.Stop();
        ThinkingRow.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!busy)
            return;
        var start = DateTime.Now;
        ThinkingLabel.Text = "Thinking";
        ThinkingTime.Text = "0s";
        thinkingClock = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => ThinkingTime.Text = $"{(int)(DateTime.Now - start).TotalSeconds}s", Dispatcher);
    }

    private System.Windows.Threading.DispatcherTimer? thinkingClock;

    private void CancelTask(object sender, RoutedEventArgs e) => activeRun?.Cancel();

    private void UpdateRun(RunRecord run)
    {
        runs.RemoveAll(x => x.Id == run.Id);
        runs.Add(run);
        if (runs.Count > 120) runs.RemoveRange(0, runs.Count - 120);
        store.Save("runs", runs);
    }

    private void RecordAssignment(Assignment item)
    {
        usage.Add(item);
        usage.RemoveAll(x => x.At < DateTimeOffset.Now.AddDays(-30));
        store.Save("assignments", usage);
        RefreshUsage();
    }

    private void RefreshUsage()
    {
        var cutoff = DateTimeOffset.Now.AddDays(-7);
        UsageText.Text = "7-day usage · input / output tokens\n" + string.Join("\n", Enum.GetValues<Agent>().Select(agent =>
        {
            var recent = usage.Where(x => x.Agent == agent && x.At >= cutoff).ToArray();
            var counted = recent.Where(x => x.Input.HasValue && x.Output.HasValue).ToArray();
            var tokens = counted.Length == 0 ? "unreported" : $"{counted.Sum(x => (long)x.Input!.Value):N0} / {counted.Sum(x => (long)x.Output!.Value):N0}";
            return $"{agent} · {recent.Count(x => x.Succeeded)}/{recent.Length} complete · {tokens}";
        })) + McpUsage(cutoff);
        RenderUsage();
    }

    private string McpUsage(DateTimeOffset cutoff)
    {
        try
        {
            var calls = store.Journal<Assignment>("mcp-delegation", 2000).Where(x => x.At >= cutoff).ToArray();
            return calls.Length == 0 ? "\nClaude/Codex → Ollama via MCP · none" :
                $"\nClaude/Codex → Ollama via MCP · {calls.Length} jobs · {calls.Sum(x => (long)(x.Input ?? 0)):N0} / {calls.Sum(x => (long)(x.Output ?? 0)):N0}";
        }
        catch (InvalidOperationException) { return ""; }
    }

    private void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {TextSafety.Clean(message)}";
        Activity.Children.Insert(0, new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0, 0, 0, 8) });
        if (Activity.Children.Count > 60) Activity.Children.RemoveAt(60);
        try { File.AppendAllText(Path.Combine(data, $"activity-{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string ShortError(Exception ex)
    {
        var message = TextSafety.Clean(ex.Message);
        return message[..Math.Min(450, message.Length)];
    }
}
