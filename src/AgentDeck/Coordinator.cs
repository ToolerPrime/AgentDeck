using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

internal enum Agent { Codex, Claude, Ollama, Droid, Hermes, Gemini, Grok, Ultron, Acp }
internal sealed record Roster(bool Codex, bool Claude, LocalModel[] Models, bool Gemini = false, bool Grok = false);
internal sealed record Assignment(DateTimeOffset At, Agent Agent, int Weight, bool Succeeded, int? Input, int? Output);
internal sealed record RunRecord(string Id, string Project, string Objective, string Status, DateTimeOffset Updated, string Agent = "", DateTimeOffset? Started = null, string Did = "", Proof? Proof = null);
internal sealed record RunEvent(Agent Agent, string Stage, string? Output = null, bool Final = false);
internal sealed record Handoff(string Objective, string Acceptance, string? ExactResponse);

internal static class Coordinator
{
    public static readonly string[] Modes =
        ["Automatic balanced", "Favor GPT", "Favor Claude", "Local-first", "Quality-first", "Subscription-saving", "GPT only", "Claude only", "Manual assignment", Smart.SmartMode, Smart.TokenMax];

    public static (Agent Agent, LocalModel? Model) Route(Settings settings, Roster roster, IReadOnlyList<Assignment> usage,
        bool vision, bool simple, bool delegateLocally, DateTimeOffset now)
    {
        var models = roster.Models.Where(m => m.Completion && (!vision || m.Vision)).ToArray();
        var local = settings.LocalPaused ? null : models.FirstOrDefault(m => (m.Id == settings.LocalModel || m.Name == settings.LocalModel)) ??
            models.FirstOrDefault(m => m.Name == "qwen3.5:9b") ?? models.FirstOrDefault();
        var codex = !settings.CodexPaused && roster.Codex;
        var claude = !settings.ClaudePaused && settings.ClaudeCreditsOff && roster.Claude && !vision;

        Agent[] candidates = settings.Mode switch
        {
            "GPT only" => [Agent.Codex],
            "Claude only" => [Agent.Claude],
            "Manual assignment" => [settings.ManualAgent],
            _ => [Agent.Codex, Agent.Claude, Agent.Ollama]
        };
        var recent = usage.Where(x => x.At >= now.AddDays(-7)).ToArray();
        var target = settings.Mode switch { "Favor GPT" => 0.75, "Favor Claude" => 0.25, _ => 0.5 };
        var frontier = candidates.Where(a => a switch
        {
            Agent.Codex => codex,
            Agent.Claude => claude,
            _ => false
        }).OrderBy(a => recent.Where(x => x.Agent == a).Sum(x => x.Weight) / (a == Agent.Codex ? target : 1 - target))
          .ThenBy(a => a == Agent.Claude && settings.Mode == "Favor Claude" ? 0 : 1)
          .ThenBy(a => recent.Where(x => x.Agent == a).Select(x => x.At).DefaultIfEmpty(DateTimeOffset.MinValue).Max())
          .Select(a => (Agent?)a).FirstOrDefault();
        var localAllowed = local is not null && candidates.Contains(Agent.Ollama);
        if (delegateLocally)
        {
            if (!localAllowed || frontier is null)
                throw new InvalidOperationException("Delegation needs an available senior agent and a compatible local model. Check routing and provider settings.");
            return (frontier.Value, local);
        }
        if (localAllowed && (frontier is null || simple || settings.Mode is "Local-first" or "Subscription-saving"))
            return (Agent.Ollama, local);
        if (frontier is not null)
            return (frontier.Value, null);
        throw new InvalidOperationException(vision
            ? "No available agent in the selected mode supports these images. Enable Codex or a local vision model."
            : "No available agent in the selected mode. Refresh health or change routing in Settings.");
    }

    /// <summary>The model that writes code: the saved one, else the most capable one that fits the GPU, smallest on a tie.</summary>
    internal static LocalModel? CodingWorker(Settings settings, IEnumerable<LocalModel> models, IEnumerable<LocalModel>? fitting = null) =>
        models.FirstOrDefault(m => m.Id == settings.LocalModel || m.Name == settings.LocalModel) ??
        models.OrderByDescending(m => fitting?.Any(f => f.Id == m.Id) ?? true).ThenByDescending(ModelCatalog.Score)
            .ThenBy(m => m.Bytes == 0 ? long.MaxValue : m.Bytes).FirstOrDefault();

    public static (Agent Agent, LocalModel? Model) RouteWorktree(Settings settings, Roster roster,
        IReadOnlyList<Assignment> usage, bool vision, DateTimeOffset now, Roster? fitting = null)
    {
        var name = settings.LocalModel ?? "qwen3.5:9b";
        var compatible = roster.Models.Where(m => LocalWorker.Supports(m) && (!vision || m.Vision) && settings.OffModels?.Contains(m.Id) != true && settings.OffModels?.Contains(m.Name) != true).ToArray();
        var worker = compatible.FirstOrDefault(m => m.Id == name || m.Name == name);
        if (worker is null && settings.Mode != "Manual assignment") worker = CodingWorker(settings, compatible, fitting?.Models);
        if (settings.LocalPaused || worker is null)
            throw new InvalidOperationException("Select an available Ollama model with the capabilities required by the worktree run.");
        var capable = roster with { Models = [worker] };
        var permitted = Route(settings, capable, usage, vision, false, false, now);
        return permitted.Agent == Agent.Ollama ? permitted : Route(settings, capable, usage, vision, false, true, now);
    }

    /// <summary>The provider's own filter stopped the message before the model answered (Claude Code's safeguards, a usage-policy block).</summary>
    public static bool IsSafeguardBlock(string message) => message.Contains("safeguards flagged", StringComparison.OrdinalIgnoreCase) || message.Contains("violate our Usage Policy", StringComparison.OrdinalIgnoreCase);

    /// <summary>A short answer that opens by declining. Long answers and ones that merely mention limits are not refusals,
    /// and neither is one that names a limit of the setup (read only, no tool, not signed in, a failed build): another model would hit the same limit.</summary>
    public static bool LooksLikeRefusal(string? answer) => answer is { Length: > 0 and < 700 } &&
        System.Text.RegularExpressions.Regex.IsMatch(answer.TrimStart()[..Math.Min(220, answer.TrimStart().Length)],
            @"^(I'?m sorry|I am sorry|Sorry|I apologi[sz]e)?[,.! ]*(but )?(I|we)( (can'?t|cannot|won'?t|will not|am not able to|am unable to)|'?m (not able|unable) to) (help|assist|comply|do that|do this|provide|create|write|generate|continue|engage|produce|fulfil)".Replace("'", "['’]"),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
        !System.Text.RegularExpressions.Regex.IsMatch(answer,
            @"\bread[- ]only\b|\bsandbox|\bapproval\b|\b(ask|plan) mode\b|\b(don'?t|do not|doesn'?t|does not) have (\w+ ){0,2}(tools?|access|permission)\b|\bno (\w+ )?(tools?|access)\b|\b(permission|access)( was| is)? denied\b|\bnot (signed|logged) in\b|\b(needs?|have|has) to (sign|log) in\b|\b(was|were|is|are|been|got) (declined|denied|blocked|rejected)\b|\b(failed|timed out|crashed|errors?|unavailable|turned off)\b|\bnot (installed|connected|configured|available|found|supported|enabled)\b|\b(does not|doesn'?t) exist\b|\bbecause (the|this|that|your) (build|file|folder|workspace|project|repo|repository|directory|path|tool|command|tests?|server|session|app|page|model)\b".Replace("'", "['’]"),
            System.Text.RegularExpressions.RegexOptions.IgnoreCase) &&
        // What a plain text model cannot do (live data, the web, pictures, the person's files) is not declining either.
        !System.Text.RegularExpressions.Regex.IsMatch(answer,
            @"\b(real[- ]time|live|current|up[- ]to[- ]date) ((or|and) [\w-]+ )?((stock|market|weather|sports|news|financial|price|web) )?(data|information|prices?|quotes?|news|weather|scores?|updates?)\b|\b(browse|access|search) the (internet|web)\b|^[^.!?\n]*\b(generate|create|produce|provide) (an? |any )?(images?|pictures?|audio|videos?|music)( files?)?( directly| here| myself)?( ?[.,!;:]| *$| (because|as|since) )|\b(write|save|create|access|read|open|edit) (to )?(\w+ ){0,2}files? (directly )?(to|on) your (computer|pc|machine|device|disk)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static bool IsSimple(string prompt) =>
        new[] { "summarize", "extract", "format", "classify", "list", "explain", "translate" }
            .Any(verb => prompt.TrimStart().StartsWith(verb + " ", StringComparison.OrdinalIgnoreCase))
        && prompt.Length < 6000;

    public static async Task RunAsync(string workspace, (Agent Agent, LocalModel? Model) route, string prompt, Attachment[] images,
        bool delegateLocally, Action<RunEvent> notify, Action<Assignment> record, CancellationToken ct, string? workerPersona = null)
    {
        if (!delegateLocally)
        {
            await ExecuteAsync(route.Agent, route.Model, "Response", prompt, images, null, workspace, notify, record, ct);
            return;
        }

        var schema = new
        {
            type = "object",
            properties = new
            {
                objective = new { type = "string" },
                acceptance = new { type = "string" },
                exactResponse = new { type = new[] { "string", "null" } }
            },
            required = new[] { "objective", "acceptance", "exactResponse" },
            additionalProperties = false
        };
        var handoffRequest = """
            Convert the user request into one independently executable assignment for a local text/vision model.
            Preserve the actual request and include enough context, with concise measurable acceptance criteria.
            The worker has the same attachments as you. It can produce a text result only. It has no external tools.
            Return only a JSON object with objective, acceptance, and exactResponse. Set exactResponse to null unless
            the user explicitly requested a short literal answer. Do not perform the task yourself.
            """;
        // The planning JSON is a worker input. Keep it out of chat, streaming, and saved history.
        notify(new RunEvent(route.Agent, "Preparing worker assignment", Final: true));
        var plan = await ExecuteAsync(route.Agent, null, "Senior handoff", $"{handoffRequest}\n\n{prompt}", images,
            schema, workspace, _ => { }, record, ct);
        var handoff = JsonSerializer.Deserialize<Handoff>(plan.Text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (handoff is null || string.IsNullOrWhiteSpace(handoff.Objective) || handoff.Objective.Length > 12000 ||
            string.IsNullOrWhiteSpace(handoff.Acceptance) || handoff.Acceptance.Length > 3000)
            throw new InvalidOperationException("The senior response did not contain a valid bounded handoff.");

        // The worker writes the reply the user reads, so a saved agent's identity (soul, memory, how to save a fact) goes to it too.
        // A literal answer is checked character for character, so it gets no persona that could add to it.
        var workerPrompt = (handoff.ExactResponse is null ? workerPersona : null) + $"Objective:\n{handoff.Objective}\n\nAcceptance criteria:\n{handoff.Acceptance}";
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var answer = await ExecuteAsync(Agent.Ollama, route.Model, attempt == 1 ? "Delegated worker" : "Worker retry",
                workerPrompt, images, null, workspace, notify, record, ct);
            if (handoff.ExactResponse is null || answer.Text.Trim() == handoff.ExactResponse.Trim())
            {
                notify(new RunEvent(Agent.Ollama, handoff.ExactResponse is null
                    ? "Worker returned a result. Review against the handoff criteria."
                    : "Validation passed: exact response.", Final: true));
                return;
            }
            workerPrompt += "\n\nThe previous response failed exact-output validation. Return only the requested text.";
        }
        throw new InvalidOperationException("The local response failed exact-output validation twice. Review the worker output or assign the task to a senior agent.");
    }

    internal static string UnwrapJson(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : text;
    }

    private sealed record PlanReply(PlanTask[] Tasks);
    private sealed record PlanTask(string Id, string Title, string Objective, string Acceptance, string[] DependsOn);

    /// <summary>Asks the senior agent to split a coding request into dependent tasks for local workers.</summary>
    public static async Task<WorkTask[]> PlanAsync(string workspace, Agent senior, string prompt, Attachment[] images, string fileList,
        Action<RunEvent> notify, Action<Assignment> record, CancellationToken ct, LocalModel? plannerModel = null)
    {
        var text = new { type = "string" };
        var schema = new
        {
            type = "object",
            properties = new
            {
                tasks = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object",
                        properties = new { id = text, title = text, objective = text, acceptance = text, dependsOn = new { type = "array", items = text } },
                        required = new[] { "id", "title", "objective", "acceptance", "dependsOn" },
                        additionalProperties = false
                    }
                }
            },
            required = new[] { "tasks" },
            additionalProperties = false
        };
        var request = $"""
            Plan the user's coding request for small local models that work inside a Git worktree of the project.
            Each worker has only these tools: list_files, read_file, write_file (whole-file replacement), and run_validation.
            Workers do not see this conversation, so each objective must be self-contained and name the files to inspect or change.
            Return 1 to {TaskGraph.MaxTasks} tasks as JSON. Use short lowercase ids with hyphens. dependsOn lists ids that must finish first.
            Keep each task small enough for a 9B model. Acceptance criteria must be checkable from the files or validation output.
            Do not perform the work yourself: you plan, decide the design and review; workers implement.
            Give every file one owner: two tasks that can run at the same time must not change the same file. Chain them with dependsOn instead.
            If a file a task must change is over about 400 lines, add a task before it that splits that file, and make the edit depend on it.
            Follow DECISIONS.md, FIELD_GUIDE.md and the project rules (AGENTS.md, CLAUDE.md, GEMINI.md) when they are supplied, and restate any decision or rule a worker needs inside its objective.

            Project files:
            {fileList}
            """;
        var reply = await ExecuteAsync(senior, plannerModel, "Worktree plan", $"{request}\n\n{prompt}", images, schema, workspace, notify, record, ct);
        var plan = JsonSerializer.Deserialize<PlanReply>(reply.Text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("The senior response did not contain a plan.");
        var tasks = (plan.Tasks ?? []).Select(t => new WorkTask(t.Id?.Trim() ?? "", t.Title?.Trim() ?? "", t.Objective ?? "", t.Acceptance ?? "", t.DependsOn ?? []))
            .ToArray();
        TaskGraph.Validate(tasks);
        return tasks;
    }

    private sealed record Revision(string Objective, string Acceptance);

    /// <summary>Asks a senior to rewrite a task a local worker failed twice, using the failure details.</summary>
    public static async Task<WorkTask> ReviseAsync(string workspace, Agent senior, WorkTask task, string failure,
        Action<RunEvent> notify, Action<Assignment> record, CancellationToken ct)
    {
        var text = new { type = "string" };
        var schema = new
        {
            type = "object",
            properties = new { objective = text, acceptance = text },
            required = new[] { "objective", "acceptance" },
            additionalProperties = false
        };
        var request = $"""
            A small local coding model failed this task twice inside a Git worktree. Its only tools are list_files, read_file,
            write_file (whole-file replacement), and run_validation. Rewrite the task so the same model can succeed: make the
            objective more explicit, name exact files and the exact content or edits, and narrow scope if needed. Keep the same goal.
            Return JSON with objective and acceptance only. Do not perform the work yourself.

            Task: {task.Title}
            Objective:
            {task.Objective}
            Acceptance:
            {task.Acceptance}

            Last failure:
            {failure[..Math.Min(4000, failure.Length)]}
            """;
        var reply = await ExecuteAsync(senior, null, $"Senior escalation · {task.Id}", request, [], schema, workspace, notify, record, ct);
        var revision = JsonSerializer.Deserialize<Revision>(reply.Text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        var revised = task with { Objective = revision?.Objective ?? "", Acceptance = revision?.Acceptance ?? "" };
        TaskGraph.Validate([revised with { DependsOn = [] }]);
        return revised;
    }

    /// <summary>Runs pending tasks in dependency order with a local worker, saving the plan after every transition.
    /// A failed task is retried once with the error, then optionally rewritten by a senior chosen at that moment.</summary>
    public static async Task<WorkPlan> ExecutePlanAsync(WorkPlan plan, WorkerSandbox box, LocalModel model, Action<WorkPlan> save,
        Action<RunEvent> notify, Action<Assignment> record, CancellationToken ct, Func<Agent?>? pickSenior = null, string? workspace = null)
    {
        while (TaskGraph.Next(plan.Tasks) is WorkTask next)
        {
            plan = plan with { Tasks = TaskGraph.Set(plan.Tasks, next.Id, "Running"), Updated = DateTimeOffset.Now };
            save(plan);
            var task = next;
            string? failure = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                if (attempt == 2)
                    task = task with { Objective = $"{next.Objective}\n\nA previous attempt failed with: {failure}\nAvoid that failure." };
                if (attempt == 3)
                {
                    if (pickSenior?.Invoke() is not Agent senior || workspace is null) break;
                    try { task = await ReviseAsync(workspace, senior, next, failure!, notify, record, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failure += $"\nEscalation to {senior} failed: {TextSafety.Clean(ex.Message)}";
                        break;
                    }
                }
                var stage = attempt == 1 ? $"Task {task.Id} · {task.Title}" : $"Task {task.Id} · attempt {attempt}";
                notify(new RunEvent(Agent.Ollama, stage));
                var log = new StringBuilder();
                try
                {
                    var result = await LocalWorker.RunAsync(model, box, task, plan.Tasks.Where(t => t.Status == "Done"), line =>
                    {
                        log.AppendLine("· " + line);
                        notify(new RunEvent(Agent.Ollama, stage, log.ToString()));
                    }, ct);
                    record(new Assignment(DateTimeOffset.Now, Agent.Ollama, 2, true, result.InputTokens, result.OutputTokens));
                    notify(new RunEvent(Agent.Ollama, stage, $"{log}\n{result.Text}".Trim(), true));
                    failure = null;
                    plan = plan with { Tasks = TaskGraph.Set(plan.Tasks, next.Id, "Done", result.Text), Updated = DateTimeOffset.Now };
                    save(plan);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    record(new Assignment(DateTimeOffset.Now, Agent.Ollama, 2, false, null, null));
                    failure = TextSafety.Clean(ex.Message);
                    notify(new RunEvent(Agent.Ollama, stage, $"{log}\nFailed: {failure}".Trim(), true));
                    if (ex is UnauthorizedAccessException) break;
                }
            }
            if (failure is null) continue;
            plan = plan with { Tasks = TaskGraph.BlockRemaining(TaskGraph.Set(plan.Tasks, next.Id, "Failed", failure)), Updated = DateTimeOffset.Now };
            save(plan);
            break;
        }
        return plan;
    }

    /// <summary>Tests put a recording stand-in here, at the last step before a model is called. Null in the app.</summary>
    internal static Func<Agent, LocalModel?, string, object?, CancellationToken, Task<AgentResult>>? Transport { get; set; }

    internal static async Task<AgentResult> ExecuteAsync(Agent agent, LocalModel? model, string stage, string prompt,
        Attachment[] images, object? schema, string workspace, Action<RunEvent> notify, Action<Assignment> record, CancellationToken ct)
    {
        if (agent == Agent.Ollama && prompt.Length <= 20000)
        {
            var skills = LocalSkills.Select(prompt);
            if (skills.Length > 0) stage += " · " + string.Join(", ", skills.Select(x => x.Name));
        }
        if (schema is null && stage == "Response") prompt = LongHistory.Fit(prompt, agent, model); // first: what follows changes the text it looks for
        if (schema is null || stage.StartsWith("Objective · ", StringComparison.Ordinal)) prompt = ModelLessons.For(ModelLessons.Key(agent, model)) + prompt; // answers and team tasks, not plans or reviews
        if (Smart.Current.Value is { } smart)
        {
            prompt = Smart.Compact(prompt, aggressive: smart.Aggressive);
            if (schema is null && stage == "Response") prompt = Smart.WithStyle(prompt, smart.Style);
            // Planning, handoff and review stages never use the smallest model; Response stages follow the task tier.
            // By chosen size, not tier: Token-max gives a Standard task the smallest model too.
            var floor = stage != "Response" && smart.ClaudeModel == "haiku";
            if (floor) smart = Smart.Floor(smart);
            if (agent == Agent.Claude) ClaudeClient.Effort.Value = smart.CodexEffort;
            if (agent == Agent.Claude && ClaudeClient.Model.Value is null) ClaudeClient.Model.Value = smart.ClaudeModel;
            if (agent == Agent.Codex) { CodexClient.Effort.Value = smart.CodexEffort; CodexClient.Model.Value ??= smart.CodexModel; }
        }
        notify(new RunEvent(agent, stage));
        var partial = new StringBuilder();
        void Delta(string chunk)
        {
            partial.Append(chunk);
            notify(new RunEvent(agent, stage, TextSafety.Clean(partial.ToString())));
        }

        var plan = Smart.Current.Value;
        var weight = plan is null ? IsSimple(prompt) ? 1 : 2 : (int)plan.Tier + 1;
        var dispatched = false;
        try
        {
            AgentResult result;
            switch (agent)
            {
                case var _ when Transport is { } stand && agent != Agent.Acp: // in checks an added agent is a stand-in program already
                    dispatched = true;
                    result = await stand(agent, model, prompt, schema, ct);
                    break;
                case Agent.Codex:
                    using (var codex = new CodexClient(workspace))
                    {
                        await codex.InitializeAsync(ct);
                        dispatched = true;
                        result = await codex.RunAsync(TextSafety.Clean(prompt), images, schema, Delta, ct);
                    }
                    break;
                case Agent.Claude:
                    if (images.Length > 0)
                        throw new InvalidOperationException("This Claude Code adapter currently accepts text only.");
                    dispatched = true;
                    // The CLI adapter has no native schema option, so the schema travels in the prompt and the reply is unwrapped.
                    var claudePrompt = schema is null ? prompt :
                        $"{prompt}\n\nRespond with only one JSON object, no prose or code fences, matching this JSON schema:\n{JsonSerializer.Serialize(schema)}";
                    result = await ClaudeClient.RunAsync(workspace, TextSafety.Clean(claudePrompt), Delta, ct);
                    if (schema is not null)
                        result = result with { Text = UnwrapJson(result.Text) };
                    break;
                case Agent.Droid or Agent.Hermes or Agent.Gemini or Agent.Grok or Agent.Ultron or Agent.Acp:
                    dispatched = true;
                    var plain = schema is null ? prompt :
                        $"{prompt}\n\nRespond with only one JSON object, no prose or code fences, matching this JSON schema:\n{JsonSerializer.Serialize(schema)}";
                    result = agent switch
                    {
                        Agent.Droid => await DroidClient.RunAsync(workspace, TextSafety.Clean(plain), Delta, ct),
                        Agent.Gemini => await CliAgent.Gemini.RunAsync(workspace, TextSafety.Clean(plain), Delta, ct),
                        Agent.Grok => CliAgent.GrokTools && WorkspaceSession.Current.Value is { Offers: true }
                            ? await CliAgent.Grok.RunToolsAsync(TextSafety.Clean(plain), Delta, ct)
                            : await CliAgent.Grok.RunAsync(workspace, TextSafety.Clean(plain), Delta, ct),
                        Agent.Ultron => await UltronClient.RunAsync(TextSafety.Clean(plain), Delta, ct),
                        Agent.Acp => await AcpClient.AskAsync(plain, images, Delta, ct),
                        _ => await HermesClient.RunAsync(TextSafety.Clean(plain), Delta, ct),
                    };
                    if (schema is not null)
                        result = result with { Text = UnwrapJson(result.Text) };
                    break;
                default:
                    var localModel = model ?? throw new InvalidOperationException("No local model was selected.");
                    // Local-only is enforced here, where the request leaves, not only when the route was chosen: the endpoint is checked now.
                    if (DelegationChain.Current.LocalOnly && !(DelegationChain.RentalsAllowed.Value && PrivateRouting.AllowedDevice(localModel))
                        && await RuntimeAttestation.LocalDispatchBlockerAsync(localModel, OllamaClient.Address, ct) is { } leaves)
                        throw new InvalidOperationException(leaves);
                    dispatched = true;
                    result = localModel.Server is not null && schema is null && WorkspaceSession.Current.Value is { Offers: true }
                        ? await LocalWorkspace.RunAsync(localModel, TextSafety.Clean(prompt), images, Delta, ct, LocalServers.ToolChatAsync)
                        : localModel.GgufPath is not null && schema is null && images.Length == 0 && WorkspaceSession.Current.Value is { Offers: true }
                        ? await LocalWorkspace.RunAsync(localModel, TextSafety.Clean(prompt), images, Delta, ct, LocalInference.ToolChatAsync)
                        : !localModel.ViaOllama
                        ? await LocalInference.RunAsync(localModel, TextSafety.Clean(prompt), images, Delta, ct, schema, OpenRouter.AudioIn(localModel) ? AudioAttachments() : null)
                        : schema is null && WorkspaceSession.Current.Value is { Offers: true }
                        ? await LocalWorkspace.RunAsync(localModel, TextSafety.Clean(prompt), images, Delta, ct)
                        : schema is null && WorkspaceSession.Current.Value is null && images.Length == 0 && LocalBrowser.Applies(localModel)
                        ? await LocalBrowser.RunAsync(localModel, TextSafety.Clean(prompt), Delta, BrowserDriver.DataFolder, ct)
                        : await OllamaClient.RunAsync(localModel, TextSafety.Clean(prompt), images, Delta, ct, schema);
                    if (schema is null) WorkspaceSession.Current.Value?.CheckToolOutput(result.Text);
                    break;
            }
            record(new Assignment(DateTimeOffset.Now, agent, weight, true, result.InputTokens, result.OutputTokens));
            notify(new RunEvent(agent, stage, result.Text, true));
            return result;
        }
        catch
        {
            if (dispatched)
                record(new Assignment(DateTimeOffset.Now, agent, weight, false, null, null));
            throw;
        }
    }

    static Attachment[] AudioAttachments() =>
        WorkspaceSession.Current.Value?.Attachments.Where(a => MainWindow.AudioType(System.IO.Path.GetExtension(a.Name))).ToArray() ?? [];
}
