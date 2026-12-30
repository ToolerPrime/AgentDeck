using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

/// <summary>How a background run ended. RunId is null when it never started: nothing was sent, so it may be tried again.</summary>
internal sealed record BackgroundResult(string Status, string Text, string? RunId);

// Runs nobody watches. A routine or a webhook works in a chat of its own while the person does something else: nothing here reads or changes the
// chat on screen, the composer or its picks. Changes are always asked first, as cards in the run's own chat, and no answer in time means No.
// A run that started is never sent again.
public partial class MainWindow
{
    private static readonly AsyncLocal<bool> unattended = new();
    private bool routineRunning => unattended.Value; // true only inside a background run, so it no longer holds up the other chats
    internal static TimeSpan UnattendedWait { get; set; } = TimeSpan.FromMinutes(30); // how long a card waits before it counts as No; shorter in tests

    internal static TimeSpan TurnWait { get; set; } = TimeSpan.FromMinutes(10); // how long a run waits for a place before it gives up for now; shorter in tests

    private const string UnattendedHint = "\nNobody is watching this run. It works in the background, so it cannot use the Browser tab, the mouse, the keyboard or the person's terminal window. " +
        "Read web pages with web_search or web_read when you have them. Commands, downloads, messages and other changes are shown to the person first, and no answer means No. " +
        "Never repeat an action that was refused or that may already have happened. If something is left for the person, say exactly what. " +
        "What earlier runs found is in the older messages: look there with recall, when you have it, before you call something new. " +
        "When the task is to watch for something, or to remind only if it is still needed, and there is nothing to tell the person, answer with only " + Silent + " and they are not disturbed. Never do that when something failed or was left undone.\n";
    private const string Silent = "NO_RESPONSE";

    internal static TimeSpan HeldModelWait { get; set; } = TimeSpan.FromMinutes(2); // the same for a run that holds the only model
    private static TimeSpan CardWait(WorkspaceSession? session) => session?.HoldsOnlyModel == true && HeldModelWait < UnattendedWait ? HeldModelWait : UnattendedWait;

    /// <summary>Answers a card of a background run with No once nobody has answered it in time.</summary>
    private static async void SayNoLater(WorkspaceSession? session, Action no)
    {
        if (session is not { Unattended: true }) return;
        try { await Task.Delay(CardWait(session), session.Stop); no(); }
        catch (OperationCanceledException) { } // the run ended first, which answers its cards No too
    }

    private string? BackgroundBlocker(string chatId) =>
        closed ? "AgentDeck is closing"
        : projects.FirstOrDefault(p => p.Id == chatId) is not { } chat ? "its chat no longer exists"
        : chat.Archived || !GoingDark.Shows(chat, settings) ? "its chat is archived or hidden"
        : live.ContainsKey(chatId) ? "its chat is already working on something"
        : preparing && project?.Id == chatId ? "a message is being sent from its chat"
        : IsCloud(chat.Team) && GoingDark.Turn.Dark(settings.GoingDark) ? "its chat is shared with teammates and Going Dark is on" : null;

    private static string? UnattendedBlocker(TaskNeeds needs, string ask) => needs.BlockedShell
        ?? (ModelCatalog.Explicit().IsMatch(ask) && ModelCatalog.Minor().IsMatch(ask) ? "AgentDeck does not make sexual content involving minors."
        : needs.Desktop ? "this task needs the mouse and keyboard, which a background run never uses. Ask for it in a chat."
        : needs.Target != ToolTarget.Embedded ? "this task needs your own browser or another computer, which a background run never uses. Ask for it in a chat." : null);

    // The line such a run starts with in its chat. It only repeats the task, so a search in old messages leaves it out.
    private static bool Opens(Entry e) => e.Author == "AgentDeck" && (e.Text.StartsWith("Background run\n\n", StringComparison.Ordinal) || e.Text.StartsWith("Follow-up\n\n", StringComparison.Ordinal));

    // The routine's own words. What a webhook sent comes after HookMark, and it never decides the tools, the goal, the title or what is remembered.
    private static string OwnWords(string prompt) => prompt.IndexOf("\n\n" + HookMark, StringComparison.Ordinal) is var at and >= 0 ? prompt[..at] : prompt;

    /// <summary>Runs one prompt in a chat without opening it. Call it on the UI thread; it never throws. started is told once, before anything is
    /// sent: save there what must not happen twice. StopRun(chatId) stops it. Text from outside goes after HookMark (see HookPrompt), or it would decide the tools. asked is what the person said, when an agent wrote the prompt.</summary>
    internal async Task<BackgroundResult> RunInBackgroundAsync(string chatId, string prompt, string agentId = "smart", Action<RunRecord>? started = null, CancellationToken stop = default, bool followUp = false, string? asked = null)
    {
        // Async locals set here end with this call: nothing of the caller's run, command or picks reaches this one.
        unattended.Value = true; RunChat.Value = chatId;
        WorkspaceSession.Current.Value = null; WorkspaceSession.SafetyOffCommand.Value = false;
        ClaudeClient.Model.Value = ClaudeClient.Effort.Value = CodexClient.Model.Value = CodexClient.Effort.Value = null; AcpClient.Picked.Value = null; LongHistory.Current.Value = null;
        using var turn = new GoingDark.Turn(chatId, settings.GoingDark); // LocalOnly, Effective and the rosters now follow this chat
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
        IDisposable? lease = null; WorkspaceSession? session = null;
        RunRecord run; ObjectiveProvider provider; TaskNeeds needs; AgentProfile? agent; string ask, context; Project owner;
        static void Refuse(string? why) { if (why is not null) throw new InvalidOperationException(why); }
        try
        {
            Refuse(BackgroundBlocker(chatId));
            agent = agentProfiles.FirstOrDefault(a => a.Id == agentId && !a.Archived);
            if (agent is null && agentId is not ("" or "smart")) Refuse("its agent no longer exists or is archived");
            prompt = TextSafety.Clean(prompt).Trim(); ask = OwnWords(prompt);
            needs = TaskNeeds.Analyze(ask, null, false);
            Refuse(UnattendedBlocker(needs, ask));
            owner = projects.First(p => p.Id == chatId);
            if (followUp && AgentEntries(chatId).Where(e => !IsCloud(owner.Team) || e.Origin == machine).ToArray() is var said && RecentConversation(said, prompt, 6000) is { Length: > 0 } history)
                LongHistory.Current.Value = new(history, room => RecentConversation(said, prompt, room, full: true), NotWhole(history, said.TakeLast(6), prompt).Length > 0);
            context = await BackgroundContextAsync(owner, agent, prompt, ask, needs, followUp);
            needs = needs with { ContextTokens = (context.Length + 3) / 4, LongChat = LongHistory.Current.Value?.Cut == true };
            hardware ??= await Task.Run(DetectHardware, cancellation.Token);
            var access = WorkspaceAccessFor(owner.Root);
            provider = BackgroundProvider(agent, needs, access);
            Smart.Current.Value = Smart.Decide(Smart.ForTurn(settings, ask), needs.Tier, needs.Work, false, stageFloor: false);
            if (provider.Agent == Agent.Claude) ClaudeClient.Model.Value = provider.CloudModel; // null leaves the size to Smart
            else if (provider.Agent == Agent.Codex) CodexClient.Model.Value = provider.CloudModel;
            using (var turnLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token))
            {
                turnLimit.CancelAfter(TurnWait);
                try { lease = await LeaseFor(provider, turnLimit.Token); } // waits here when enough is running already
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { Refuse($"no place came free in {TurnWait.TotalMinutes:0} minutes"); }
            }
            ResourceGovernor.Covered.Value = provider.Model is { Source: "local" } || provider.Agent == Agent.Ultron;
            // Settings, the chat and its rules can change while a run waits, so the last look comes after it.
            Refuse(BackgroundBlocker(chatId));
            if (LocalOnly) Refuse(LocalBlocker(provider));
            cancellation.Token.ThrowIfCancellationRequested();
            owner = projects.First(p => p.Id == chatId);
            run = new RunRecord(Guid.NewGuid().ToString("N"), chatId, ask[..Math.Min(180, ask.Length)], "Running", DateTimeOffset.Now, Agent: agent?.Name ?? "", Started: DateTimeOffset.Now);
            // With text from outside in the prompt, the run gets only the tools its own words call for: that text must not reach the rest.
            var kit = prompt != ask ? needs : provider.Agent == Agent.Ultron ? UltronClient.Kit(needs) : OpenKit(needs, (provider.Agent, provider.Model), access, VideoGeneration.LocalReady(), LocalOnly);
            if (kit != needs) context += "\nEvery workspace tool is attached for this run. Use one only when the request calls for it, and answer plain questions directly.";
            session = BackgroundSession(run, owner, agent, provider, needs, kit, ask, asked ?? ask, cancellation.Token);
            started?.Invoke(run); // saved as running, with its next time, before anything is sent: a crash from here on never repeats it
        }
        catch (Exception ex) // nothing was sent
        {
            session?.Dispose(); lease?.Dispose();
            var why = stop.IsCancellationRequested ? "you stopped it before it began" : ex.Message.StartsWith("No available agent", StringComparison.Ordinal) ? NoAgentReason() : ShortError(ex);
            return new("Not started: " + why, why, null);
        }
        var status = "Failed"; var text = ""; var proven = false; var quiet = false; Proof? proof = null; var failure = FailureKind.None; var clock = Stopwatch.StartNew();
        // Once the window has closed nothing more is saved: the next start finds the run still marked as running and says that it stopped part way.
        void Tell(string words)
        {
            try { if (!closed) AddEntry(new Entry("AgentDeck", words, [])); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"{run.Id[..8]} · Not saved in the chat: {ShortError(ex)}"); }
        }
        try
        {
            UpdateRun(run);
            var chat = BeginRun(owner, project?.Id == chatId ? entries : AgentEntries(chatId), cancellation, false);
            chat.Session = session;
            using var limit = new CardClock(chat, cancellation, RunLimit(false, session.ToolNeeds ?? needs));
            // shortcut: after a card the run goes on without its place, so one more local model can load beside it; take a new place if that ever slows this PC down
            chat.Waiting += asking => { if (asking) { lease?.Dispose(); lease = null; } if (!closed) RefreshOverview(); };
            WorkspaceSession.Current.Value = session;
            CodexClient.McpApproval.Value = (request, ct) => Dispatcher.InvokeAsync(() => CodexMcpApproval(session, request, ct)).Task.Unwrap();
            CodexClient.UserInput.Value = (request, ct) => Dispatcher.InvokeAsync(() => CodexCardInputAsync(session, request, ct)).Task.Unwrap();
            void Show() { if (project?.Id == chatId) DrawChecklist(chat); }
            chat.Checklist.Start(needs);
            WorkChecklist.ConnectorFinished.Value = (brand, ok) => Dispatcher.InvokeAsync(() => { if (session.Active && chat.Checklist.Update(brand, ok ? "done" : "blocked")) Show(); });
            WorkChecklist.Updates.Value = items => Dispatcher.InvokeAsync(() => { if (session.Active) { chat.Checklist.SetPlan(items); Show(); } });
            ToolProgress.Current.Value = step => Dispatcher.InvokeAsync(() => { if (session.Active) Track(chatId, step); });
            ActivityFeed.Current.Value = item => Dispatcher.InvokeAsync(() => { if (!item.Done && session.Active) Track(chatId, ToolProgress.Command(item.Command)); });
            WattsEvent("thinking", run.Id); RefreshOverview();
            AddEntry(new Entry("AgentDeck", (followUp ? "Follow-up" : "Background run") + "\n\n" + ask + (prompt == ask ? "" : "\n\nA webhook started it and sent text along. The agent gets that text as data, not as instructions."), []));
            var reply = await Coordinator.ExecuteAsync(provider.Agent, provider.Model, "Response", ChatContext(context, provider.Agent, ask, provider.Model), [], null, Workspace, _ => { }, RecordAssignment, cancellation.Token);
            text = WorkspaceSession.DisplayReply(reply.Text).Trim();
            var judged = await JudgeBackgroundAsync(session, needs, provider.Agent, ask, text);
            var whole = text;
            // Quiet only without text from outside: that must not decide whether the person is told.
            if (MemoryBlocks().Replace(LessonBlocks().Replace(text, ""), "").Trim().Trim('`', '*', '"', '.') == Silent) (text, quiet) = ("Nothing to report.", judged.Status == "Completed" && prompt == ask);
            if (text.Length > 0)
            {
                var used = ModelLabel(provider.Agent, provider.Model, agent, Smart.Current.Value, provider.Agent == Agent.Hermes ? session.Hermes?.Model : session.Ultron?.Model);
                AddEntry(new Entry((agent is null ? "" : agent.Name + " · ") + Watts.Shown(provider.Agent) + (used is { Length: > 0 } ? " / " + used : "") + " · Response", text, [],
                    Route: RouteStats.Key(provider.Agent, provider.Model) + "|" + needs.Primary, Steps: chat.Steps.Count == 0 ? null : chat.Steps.ToArray(), Checklist: chat.Checklist.Snapshot(), Proof: judged.Proof));
            }
            if (prompt == ask && text.Length > 0) // an answer to text from outside must not decide what later chats are told
                try { KeepFacts(agent, whole, chatId); Learn(whole, chatId); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Tell("The answer is saved, but a memory or notes file could not be written: " + ShortError(ex)); }
            (status, var note, proven, proof) = judged;
            if (note is not null) Tell(note);
        }
        catch (Exception) when (cancellation.IsCancellationRequested) // a provider that was cut off can report anything
        {
            var byHand = stoppedByHand.Remove(chatId) || stop.IsCancellationRequested;
            status = byHand ? "Stopped" : "Timed out";
            Tell(text = byHand ? "You stopped this run." : "The run reached its time limit and was stopped.");
        }
        catch (Exception ex) { failure = RouteFailure.Classify(ex); Tell(text = ShortError(ex)); }
        finally
        {
            session.Dispose(); lease?.Dispose(); cancellation.Cancel();
            if (closed) live.Remove(chatId);
            else
            {
                try
                {
                    if (status is not ("Stopped" or "Timed out")) RecordOutcome(RouteStats.Key(provider.Agent, provider.Model), needs.Primary, status == "Completed", proven, failure, clock.Elapsed.TotalSeconds, null, needs.Work);
                    UpdateRun(run with { Status = status, Updated = DateTimeOffset.Now, Did = BoardRules.Did(live.GetValueOrDefault(chatId)?.Used ?? []), Proof = proof });
                    WattsEvent(EndOf(status, proven), run.Id);
                    if (!quiet)
                    {
                        MarkUnread(chatId, null, status is "Failed" or "Timed out" && project?.Id != chatId); // only the chat: a click on the agent opens another one
                        Notify(status == "Completed" ? NotifyEvent.Response : NotifyEvent.Notification, $"{owner.Name}: {status}");
                    }
                    Log($"{run.Id[..8]} · {status}");
                }
                catch (Exception ex) { Log($"{run.Id[..8]} · The end of this run was not saved: {ShortError(ex)}"); }
                EndRun(chatId); // last: an entry added after it would have no chat to go to
                RefreshOverview();
            }
        }
        return new(status, text, run.Id);
    }

    /// <summary>What a background run is told: the same fixed rules, notes and memory as a message in its chat. Only a follow-up gets the earlier messages: it goes on with them.</summary>
    private async Task<string> BackgroundContextAsync(Project chat, AgentProfile? agent, string prompt, string ask, TaskNeeds needs, bool followUp)
    {
        var context = new StringBuilder(FixedHints()).Append(MainContext(chat.Id)).Append(TeamRules(chat.Id)).Append(ConnectorHint(agent));
        if (GitLinks.FirstOrDefault(r => r.Id == chat.Repository) is { } repository) context.Append(RepositoryHint(repository));
        if (FamilyOf(chat.Id) is { } family) context.Append(ProjectMemory.Context(store, family, ask, cloud: !LocalOnly));
        if (followUp) context.Append(LongHistory.Current.Value?.Short).AppendLine("The request below was scheduled in this chat for now. Your answer appears in it.");
        context.AppendLine(CopyFormat).AppendLine(Now()).AppendLine($"Current user request:\n{prompt}");
        var prelude = agent is null ? "" : AgentPrelude(agent, chat.Id);
        // shortcut: when an agent's own skills do not fit, all of them are left out; pick the ones that fit, as FitAgentSkills does, once that works without the chat on screen
        if (agent is not null && context.Length + prelude.Length > CapabilityRegistry.ChatChars) prelude = AgentPrelude(agent with { Skills = null }, chat.Id);
        var tail = "\nActive task capabilities: " + needs.Describe() + ". Tool target: " + needs.Target + ". Use only the tools supplied for this task.\n" + Intents.Hints(ask) + UnattendedHint;
        if (settings.AutoSkills) context.Append(await BackgroundSkillsAsync(chat.Root, ask, needs, agent, CapabilityRegistry.ChatChars - context.Length - prelude.Length - tail.Length));
        if (context.Length + prelude.Length + tail.Length > CapabilityRegistry.ChatChars)
            throw new InvalidOperationException($"the task with its notes and memory is too long ({context.Length + prelude.Length + tail.Length:N0} of {CapabilityRegistry.ChatChars:N0} characters). Shorten the task.");
        return prelude + context + tail;
    }

    private static string RepositoryHint(GitHubLink repository) => $"\nThis chat is linked to GitHub repository {repository.Repo}, account {repository.Account}, checkout {repository.Folder}. Use this checkout for the task. Credentials are managed by AgentDeck; never request or print them. GitHub sync is available in the GitHub panel.\n";
    private string TeamRules(string? chatId) => TeamFor(chatId) is not { } team ? ""
        : "Work only within this project. Other conversations and documents are background. Use only authorized tools." + Environment.NewLine + (team.Goal.Length > 0 ? "Project goal: " + team.Goal + Environment.NewLine : "");

    /// <summary>The default skills and the best matches for this task, as far as they fit.</summary>
    private async Task<string> BackgroundSkillsAsync(string? root, string ask, TaskNeeds needs, AgentProfile? agent, int room)
    {
        var hidden = HiddenSkillPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var catalog = (await AutoSkills.CatalogAsync(root, SkillVault)).Where(s => !hidden.Contains(s.Path) && s.Name != "ponytail").ToArray(); // that one is switched per chat
        var own = catalog.Where(s => agent?.Skills?.Contains(s.Path, StringComparer.OrdinalIgnoreCase) == true).ToArray(); // these come with the agent's profile
        var names = DefaultSkillNames;
        var defaults = AutoSkills.DefaultsFor(ask, needs, catalog.Where(s => s.Kind == "Skill" && s.Portable && names.Contains(s.Name) && !own.Any(o => o.Name == s.Name)).DistinctBy(s => s.Name));
        var text = new StringBuilder();
        foreach (var skill in defaults.Concat(AutoSkills.Pick(ask, catalog, own.Concat(defaults), settings.Mode == Smart.TokenMax ? 1 : 2)))
            try { if (CapabilityRegistry.Instructions(skill) is var words && text.Length + words.Length + 2 <= room) text.Append("\n\n").Append(words); }
            catch (InvalidOperationException) { } // changed or unreadable since it was found: the run goes on without it
        return text.ToString();
    }

    /// <summary>Who takes a background run: the agent's own model when it can do the task, else the best one Smart routing may use. Nobody is there
    /// to be told about a swap, so a Grok agent that cannot run is refused, and an agent on a private model is only ever replaced by another one on this PC.</summary>
    private ObjectiveProvider BackgroundProvider(AgentProfile? agent, TaskNeeds needs, WorkspaceAccess access)
    {
        CapabilityRouter.CheckAccess(needs, access);
        var rules = Effective();
        var pool = UsagePreference.ForAuto(rules, FittingRoster());
        if (needs.Connector)
        {
            bool Ready(string name) => needs.RequiredApps.Length == 0 ? Connectors.AvailableTo(name, agent?.Connections) : needs.RequiredApps.All(app => Connectors.AvailableTo(name, agent?.Connections, app));
            pool = pool with { Codex = pool.Codex && Ready("Codex"), Claude = pool.Claude && Ready("Claude") };
        }
        if (agent is not null && Thinker.Parse(agent.Thinker) is not { Auto: true } && !PlanExhausted(agent.Thinker))
        {
            if (!TryAgentProvider(agent, LocalOnly, out var own, out var why)) throw new InvalidOperationException($"{agent.Name} cannot run now: {why}");
            var able = settings.Mode is not ("GPT only" or "Claude only" or "Manual assignment") && own! switch
            {
                { Model: { } m } => CapabilityRouter.Exclusion(m, rules, needs) is null,
                { Agent: Agent.Codex } => pool.Codex && !needs.Explicit,
                { Agent: Agent.Claude } => pool.Claude && rules.ClaudeCreditsOff && needs is { Explicit: false, Vision: false, Pdf: false },
                { Agent: Agent.Gemini } => CapabilityRouter.ReadOnlyTask(needs),
                { Agent: Agent.Grok } => CapabilityRouter.ReadOnlyTask(needs) || CapabilityRouter.GrokCanTool(settings, needs),
                { Agent: Agent.Ultron } => UltronClient.Supports(needs, UltronFor(agent)),
                { Agent: Agent.Hermes } => needs is { Explicit: false, Pdf: false } && HermesClient.Supports(needs),
                _ => needs is { Tools: false, Vision: false, Explicit: false, Pdf: false },
            };
            if (able) return own!;
            if (agent.Thinker == "Grok Build" || agent.Thinker.StartsWith("Grok · ", StringComparison.Ordinal)) throw new InvalidOperationException($"{agent.Thinker} cannot take this task. Pick another agent for it.");
            if (LocalBlocker(own!) is null) pool = new(false, false, pool.Models.Where(GoingDark.OnPc).ToArray());
        }
        var pick = CapabilityRouter.Select(CapabilityRouter.ForSavedTools(rules, pool, needs, LocalOnly ? null : agent?.Thinker), pool, needs, access, usage, DateTimeOffset.Now);
        return new ObjectiveProvider(pick.Agent, agent?.Name ?? ModelLessons.Key(pick.Agent, pick.Model), pick.Model, null, null, agent?.Id);
    }

    // No Delegate and no DownloadsUnreviewed: a stored prompt cannot hand out work past the cards or skip the look at a download.
    private WorkspaceSession BackgroundSession(RunRecord run, Project owner, AgentProfile? agent, ObjectiveProvider provider, TaskNeeds needs, TaskNeeds kit, string ask, string goal, CancellationToken stop)
    {
        var rules = Effective();
        var ultron = provider.Agent == Agent.Ultron ? UltronFor(agent) : null;
        WorkspaceSession session = null!;
        return session = new WorkspaceSession
        {
            Unattended = true, HoldsOnlyModel = ultron is not null || provider.Agent == Agent.Hermes && HermesClient.OnThisPc(HermesFor(provider.CloudModel)), Permission = "Ask", RunId = run.Id, Trace = e => Record(run.Id, e), LocalOnly = LocalOnly, ToolPipe = taskToolPipe, Root = owner.Root, ProjectId = owner.Id, AgentId = agent?.Id,
            ConnectionIds = LocalOnly && GoingDark.Turn.Dark(settings.GoingDark) ? [] : agent?.Connections, Repository = GitLinks.FirstOrDefault(r => r.Id == owner.Repository), Goal = goal, Needs = needs, ToolNeeds = kit != needs ? kit : null,
            Hermes = provider.Agent == Agent.Hermes ? HermesFor(provider.CloudModel) : null, HermesHome = provider.Agent == Agent.Hermes ? HermesProfile(ScopedAgentId(agent?.Id, owner.Id), owner.Id) : null,
            Ultron = ultron, UltronHome = ultron is null ? null : UltronHome, UltronPicks = ultron is null ? null : UltronClient.Picks(ultron, rules, needs.Tier), InferenceDevice = PrivateRouting.PairedDevice(provider.Model),
            CompactMail = UseCompactMail(needs, ask, agent?.Connections), Communications = CommunicationSnapshot(agent), CodeMode = settings.CodeMode, Stop = stop, IsReadOnly = () => AgentReadOnly(session),
            Approve = (title, detail, asks, phone) => Dispatcher.InvokeAsync(() => ApproveForAsync(session, title, detail, asks, phone)).Task.Unwrap(),
            Invoke = (name, args, ct) => Dispatcher.InvokeAsync(() => WorkspaceTool(name, args, session, ct)).Task.Unwrap(),
        };
    }

    /// <summary>Did it really work? The rules of a run on screen, plus every refused card, because nobody watched. The work is never sent back.</summary>
    private static async Task<(string Status, string? Note, bool Proven, Proof? Proof)> JudgeBackgroundAsync(WorkspaceSession session, TaskNeeds needs, Agent agent, string ask, string answer)
    {
        var missing = needs.Download ? session.MissingArtifacts : [];
        var words = MemoryBlocks().Replace(LessonBlocks().Replace(answer, ""), ""); // notes can follow a question
        var proof = answer.Length == 0 ? null : await ProofOfWork.CheckAsync(new(needs, words, session), CancellationToken.None);
        (string, string?, bool, Proof?) Review(string why, string? note) => ("Needs review: " + why, note, false, proof is { Checked: true } ? new(false, "AgentDeck could not confirm the result") : proof);
        return session.NotAllowed.Value > 0 ? Review("an action was refused or not answered", "A card in this run was refused or not answered, so that part was not done. If the answer above says it is done, that is wrong.")
            : answer.Length == 0 ? Review("no answer", "No answer was returned.")
            : needs.ExecutionRequired && missing.Length > 0 ? Review("download not verified", $"Heads up: AgentDeck did not verify {(session.Downloads.Length == 0 ? "any download" : "every requested file (missing: " + string.Join(", ", missing.Select(m => m.ToString())) + ")")} in this run. If the answer above says a file was saved, check the folder before relying on it.")
            : needs.Blender && session.SuccessfulActions == 0 ? Review("no Blender action recorded", null)
            : session.NotDone(needs) is { } tried ? Review("the action did not go through", $"This was not done. AgentDeck refused the action or it failed ({tried}){(session.IsReadOnly?.Invoke() == true ? ", because this agent is set to read only" : "")}. If the answer above says it is done, that is wrong.")
            : session.DocumentMissing ? Review("document not verified", "I couldn't verify that the requested document was saved. Check the output before relying on it.")
            : needs.ImageGeneration && !session.ImageAttached && !(needs.VideoGeneration && session.VideoAttached) ? Review("no image attached", "No image was attached. A path in a reply is not proof that the renderer saved a picture.")
            : session.NoToolRan(needs, agent, words) ? Review("no tool ran", null)
            : session.Declined ? Review("an action was refused", "An action in this run was refused, so that part was not done. If the answer above says it is done, that is wrong.")
            : proof is { SendBack: true } ? Review("not proven", null)
            : ("Completed", null, proof?.Checked ?? (needs.ImageGeneration ? session.ImageAttached : needs.Download ? session.Downloads.Length > 0
                : needs.Tools && (WorkspaceSession.ChangesState(needs) && !(needs.SkillInstall && StoreCatalog.SearchOnly(ask)) ? session.SuccessfulActions : session.SuccessfulCalls) > 0), proof);
    }

    /// <summary>A question from Codex as cards in the run's own chat, where the usual window would open over whatever the person is doing.</summary>
    private async Task<JsonElement> CodexCardInputAsync(WorkspaceSession session, JsonElement request, CancellationToken ct)
    {
        var answers = new Dictionary<string, object>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Stop);
        foreach (var question in request.Get("questions").Items())
        {
            if (question.True("isSecret") || question.Str("id") is not { Length: > 0 } id) continue;
            var options = question.Get("options").Items().Select(o => AskText(o.Str("label") ?? "", 200)).Where(o => o.Length > 0).Take(5).ToArray();
            var (end, answer) = await AskCardAsync("question", AskText(question.Str("question") ?? "Codex needs your decision.", 1000), options, "", false, session, stop.Token);
            if (end != AskEnd.Answered) { answers.Clear(); break; }
            answers[id] = new { answers = new[] { answer } };
        }
        return JsonSerializer.SerializeToElement(new { answers });
    }

    /// <summary>terminal_run for a background run: a hidden shell of its own, because the Terminal tab's shell can hold a line the person is typing.</summary>
    private static async Task<string> RunHiddenCommandAsync(string command, string folder, TimeSpan timeout, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var file = Path.Combine(Path.GetTempPath(), $"agentdeck-{id}.txt");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            using var shell = new ProviderProcess("powershell", folder, ["-NoLogo", "-NonInteractive", "-Command", TerminalLine(command, id, file)], withoutConnectorSecrets: true); // closing it ends what the command started
            await shell.WriteAndCloseAsync("", limit.Token); // a command that asks for input ends instead of waiting for nobody
            await shell.ReadAllAsync(limit.Token);
            await shell.ExitAsync(limit.Token);
            return TerminalResult(File.Exists(file) ? (await File.ReadAllTextAsync(file, limit.Token)).Trim() : "", id);
        }
        catch (Exception ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested && ex is OperationCanceledException or IOException)
        {
            return $"Error: the command was still running after {timeout.TotalSeconds:0}s, so it was stopped. Part of it may already have happened, so do not run it again.";
        }
        finally { try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }
}
