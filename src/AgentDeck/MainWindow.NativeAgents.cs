using System.IO;
using System.Text;
using System.Text.Json;

namespace AgentDeck;

// Build and Full mode with Claude Code or Codex: the real program does the work itself in a copy of the project, and the chat keeps its conversation.
public partial class MainWindow
{
    private static string NativeKey(string chat) => "native-session:" + chat;

    /// <summary>The signed-in program that leads a code task nobody was picked for, or null when local models take it: none is signed in with room on its plan,
    /// or the person set routing to local models first and one can do it. A chat stays with the program it began with, because that one knows the work so far.</summary>
    private Agent? NativeLead()
    {
        if (settings.Mode is "Local-first" or "Subscription-saving" && EffectiveRoster().Models.Any(LocalWorker.Supports)) return null;
        Agent? With(bool codex, bool claude) => PickSenior(roster with { Codex = roster.Codex && codex, Claude = roster.Claude && claude }) is { } lead && NativeAgent.Takes(lead) ? lead : null;
        var (codexFits, claudeFits) = (!PlanExhausted("Codex"), !PlanExhausted("Claude"));
        var saved = project is null ? null : store.Load<NativeSession?>(NativeKey(project.Id), null)?.Agent;
        return (saved is null ? null : With(codexFits && saved == nameof(Agent.Codex), claudeFits && saved == nameof(Agent.Claude))) ?? With(codexFits, claudeFits);
    }

    /// <summary>The chat already works with Claude Code or Codex, so in Full mode "now the other one too" goes to it, not to a plain chat answer.</summary>
    private bool NativeOpen(string chat) => store.Load<NativeSession?>(NativeKey(chat), null) is { } saved &&
        (NativeLead() is not null || AddedAgent(AgentPick.SelectedItem as string) is { } added && saved.Agent == "Acp:" + added.Id);

    /// <summary>The other one of the two, when it may take work now.</summary>
    private Agent? NativeOther(Agent agent)
    {
        var other = agent == Agent.Claude ? Agent.Codex : Agent.Claude;
        return !PlanExhausted(other == Agent.Claude ? "Claude" : "Codex") && PickSenior(roster with { Codex = roster.Codex && other == Agent.Codex, Claude = roster.Claude && other == Agent.Claude }) == other ? other : null;
    }

    private static string ProgramName(Agent agent) => agent == Agent.Acp ? Watts.Shown(agent) : agent == Agent.Claude ? "Claude Code" : "Codex";
    /// <summary>Whose conversation a chat has. Every added agent has its own.</summary>
    private static string SessionOwner(Agent agent) => agent == Agent.Acp ? "Acp:" + AcpClient.Picked.Value?.Agent.Id : agent.ToString();

    /// <summary>What the person agrees to before a run in a copy of the project. worker is the local model that does it, or null when the program itself does.</summary>
    internal static string CopyQuestion(Agent agent, LocalModel? worker, string branch, string? validation) =>
        (worker is not null ? $"Create a new worktree from {branch} and let {worker.Name} edit files there?"
            : $"Let {ProgramName(agent)} work in its own copy of this project, made from {branch}?\n\n" +
                (agent == Agent.Acp ? AcpClient.Honest : "It uses its own tools, skills and connectors on your plan. Commands and anything outside the copy may ask you first.")) +
        $"\n\nValidation command: {validation ?? "none"}\n\n{(agent == Agent.Acp ? "It is told to leave your checkout alone." : "Your checkout is not changed.")} You review the diff before anything is kept.";

    /// <summary>The callbacks of one full run, answered by this chat's own approval cards.</summary>
    private NativeRun NativeRunFor(Agent agent, string worktree, string? resume, WorkspaceSession session, Action<string>? started = null) => new((session.WriteRoot = worktree)!, resume)
    {
        Started = started ?? (_ => { }),
        // Anything it has to ask about is more than a read or a write in its copy.
        Approve = async (ask, ct) =>
        {
            session.Unsafe();
            var ok = (await Dispatcher.InvokeAsync(() => ApproveForAsync(session, ask.Title, TextSafety.Clean(ask.Detail), ask.Always || Approvals.AsksIn(session.Permission), ask.Phone, ask.Once, ct)).Task.Unwrap()).Ok;
            if (!ok) session.Refused();
            return ok;
        },
        // Its own connectors reach the person's accounts, not the copy of the project, so Full mode does not cover them.
        ApproveTool = (server, tool, input, ct) => Dispatcher.InvokeAsync(async () =>
        {
            session.Unsafe();
            if (!session.Active || session.IsReadOnly?.Invoke() == true) { session.Refused(); return false; }
            WorkspaceSession.Current.Value = session; RunChat.Value = session.ProjectId;
            var ok = await ConnectorApproval(session, ProgramName(agent), server, tool, input, ct);
            if (!ok) session.Refused();
            return ok;
        }).Task.Unwrap(),
        Question = (question, options, ct) => Dispatcher.InvokeAsync(async () =>
        {
            if (!session.Active) return null;
            WorkspaceSession.Current.Value = session; RunChat.Value = session.ProjectId;
            var (end, answer) = await AskCardAsync("question", AskText(question, 4000), options.Select(o => AskText(o, 200)).Take(5).ToArray(), "", false, session, ct);
            return end == AskEnd.Answered ? TextSafety.Clean(answer) : null;
        }).Task.Unwrap(),
    };

    private static async Task<AgentResult> RunNativeProgramAsync(Agent agent, NativeRun run, string prompt, Attachment[] images, Action<string> delta, CancellationToken ct)
    {
        if (agent == Agent.Acp) return await AcpClient.RunAsync(AcpClient.Picked.Value!.Agent, run, WorkspaceSession.Current.Value, prompt, images, delta, ct);
        if (agent == Agent.Claude)
            try { return await NativeAgent.RunClaudeAsync(run, prompt, images, delta, ct); }
            catch (InvalidOperationException ex) when (run.Resume is not null && ex.Message.Contains("No conversation found", StringComparison.OrdinalIgnoreCase))
            { return await NativeAgent.RunClaudeAsync(run with { Resume = null }, prompt, images, delta, ct); }
        using var codex = new CodexClient(run);
        await codex.InitializeAsync(ct);
        return await codex.RunAsync(TextSafety.Clean(prompt), images, null, delta, ct);
    }

    internal static string NativePrompt(string context, string worktree, string root, string? validation, WorkTask[]? approved)
    {
        var lead = $"""
            Do this work yourself with your own tools and skills. You are in your own copy of the user's project, a Git worktree at {worktree}. Change files only there.
            The user's own checkout is {root}; never change it. Do not commit, push, switch branches or create worktrees: when you finish, AgentDeck shows the user everything you changed for review.
            The user may be asked before a command runs. When something is refused, do not retry it.
            {(validation is null ? "Check your work the way this project is normally checked." : $"This project's check is `{validation}`. Run it before you finish.")}
            End with a short summary: what you changed, and what you checked and saw. Say plainly what you did not check.
            """;
        if (approved is { Length: > 0 }) lead += "\nThe user approved this plan. Follow it:\n" + PlanText(approved);
        return lead + "\n\n" + context.Replace(ContextLead + Environment.NewLine, "").Replace(ContextLead + "\n", "");
    }

    /// <summary>The chat's saved conversation, when this agent can go on with it.</summary>
    private async Task<NativeSession?> NativeSessionAsync(Project owner, Agent agent, CancellationToken ct) =>
        store.Load<NativeSession?>(NativeKey(owner.Id), null) is { } saved && saved.Agent == SessionOwner(agent) && await GitWorkspace.ContinuesAsync(owner.Root!, saved.Worktree, WorktreeStorage, ct) ? saved : null;
    private async Task<bool> NativeGoesOnAsync(Project owner, Agent agent, CancellationToken ct) => await NativeSessionAsync(owner, agent, ct) is not null;

    /// <summary>One message to the chat's Claude Code or Codex. A later message goes on in the same conversation and the same copy of the project, until the
    /// project itself moved on or another agent takes over.</summary>
    private async Task<bool> RunNativeAsync(RunRecord run, Project owner, string branch, Agent agent, string context, Attachment[] images, WorkTask[]? approved,
        WorkspaceSession session, bool autoKeep, bool mayHandOver, Action<Agent> tookOver, Action<RunEvent> show, CancellationToken ct)
    {
        var root = owner.Root!;
        var key = NativeKey(owner.Id);
        var saved = await NativeSessionAsync(owner, agent, ct);
        var goesOn = saved is not null;
        if (!goesOn && store.Load<NativeSession?>(key, null) is { } old) await GitWorkspace.RemoveUnusedAsync(root, old.Worktree, WorktreeStorage); // one with work in it stays for the person
        var worktree = saved is not null ? saved.Worktree : await GitWorkspace.CreateAsync(root, branch, WorktreeStorage, ct);
        Log($"{run.Id[..8]} · {(goesOn ? "Going on in" : "Worktree")} {worktree}");
        var from = await GitWorkspace.HeadCommitAsync(worktree, ct);
        // Earlier turns left uncommitted files in the same copy: only what this turn changes is proof of this turn's work.
        var held = goesOn ? await GitWorkspace.CollectAsync(worktree, WorktreeStorage, from, ct) : [];
        var before = await Task.Run(() => ProofOfWork.Snapshot(worktree, held), ct); // hashing stays off the window's thread
        var resume = saved?.Id;
        if (agent == Agent.Acp) session.Unsafe(); // it may do more than it reports, so its work is never sent back
        var started = false;
        string? failed = null; // the program that failed this task before the one working now
        var takeover = "";
        // The other program, when the person allows a hand-over and it is signed in with room on its plan. Once per message.
        Agent? Next() => mayHandOver && failed is null && settings.AutoEscalation && settings.MaxTotalAttempts > 1 && NativeOther(agent) is { } other ? other : null;
        void HandOver(Agent next, string what, string why, bool teach)
        {
            AddEntry(new Entry("AgentDeck", $"{ProgramName(agent)} {what}. {ProgramName(next)} takes over in the same copy.\n\n{why[^Math.Min(1500, why.Length)..]}", []));
            takeover = $"\n\n{ProgramName(agent)} worked on this before you and {what}. What it changed so far is in your copy, not committed: look at it with git diff and git status, keep what is right and fix the rest." +
                (teach ? ModelLessons.Ask(ModelLessons.Key(agent, null), why) : "\nWhat happened: " + why);
            failed = teach ? ModelLessons.Key(agent, null) : "";
            Log($"{run.Id[..8]} · {agent} {what}, {next} takes over");
            agent = next;
            tookOver(next);
        }
        try
        {
            while (true)
            {
                var doing = agent;
                var said = new StringBuilder();
                show(new RunEvent(doing, "Response"));
                var native = NativeRunFor(doing, worktree, failed is null ? resume : null, session, id =>
                {
                    started = true;
                    resume = id;
                    store.Save(key, new NativeSession(SessionOwner(doing), id, worktree));
                });
                AgentResult result;
                var background = native.Resume is null ? LongHistory.Fit(context, doing, null) : context; // one that goes on has the conversation itself
                try
                {
                    result = await RunNativeProgramAsync(doing, native, ModelLessons.For(ModelLessons.Key(doing, null)) + NativePrompt(background, worktree, root, owner.Validation, approved) + takeover, images, chunk =>
                    {
                        said.Append(chunk);
                        show(new RunEvent(doing, "Response", TextSafety.Clean(said.ToString())));
                    }, ct);
                }
                catch (Exception ex)
                {
                    if (started) RecordAssignment(new Assignment(DateTimeOffset.Now, doing, 3, false, null, null));
                    var kind = RouteFailure.Classify(ex);
                    // A refusal or a stop by the person is never worked around with another program.
                    if (ct.IsCancellationRequested || kind is FailureKind.PermissionDenied or FailureKind.Cancelled || Next() is not { } next) throw;
                    show(new RunEvent(doing, "Response", said.Length > 0 ? TextSafety.Clean(said.ToString()) : "This run stopped before an answer.", true));
                    HandOver(next, kind == FailureKind.UsageLimit ? "ran out of plan usage" : "stopped with an error", TextSafety.Clean(ex.Message), RouteFailure.Blames(kind));
                    continue;
                }
                RecordAssignment(new Assignment(DateTimeOffset.Now, doing, 3, true, result.InputTokens, result.OutputTokens));
                var (answer, lesson) = failed is null ? (result.Text, null) : ModelLessons.Split(result.Text);
                show(new RunEvent(doing, "Response", answer.Length > 0 ? answer : "Done.", true));
                var changed = await GitWorkspace.CollectAsync(worktree, WorktreeStorage, from, ct);
                var turn = await Task.Run(() => ProofOfWork.ChangedSince(before, worktree, changed), ct);
                // True when the work was sent back: once, never after a hand-over, and never when that could repeat an action.
                async Task<bool> SendBackAsync(int? exit)
                {
                    var proof = turn is null ? new Proof(false, "a changed file could not be read")
                        : await ProofOfWork.CheckAsync(new(session.Needs, answer, session, turn, exit, owner.Validation), ct);
                    if (proof is null) runProofs.Remove(run.Id); else runProofs[run.Id] = proof;
                    if (proof is not { SendBack: true } || failed is not null || !ProofOfWork.MaySendBackCopy(session)) return false;
                    session.SentBack = true;
                    takeover = session.Checkpoint(proof.Text) + "\nFix it in this same copy, or say plainly why it cannot be done.";
                    Log($"{run.Id[..8]} · Sent back once: {proof.Text}");
                    return true;
                }
                if (changed.Length == 0)
                {
                    if (await SendBackAsync(null)) continue;
                    return true; // an answer, not a change: nothing to review
                }
                var box = new WorkerSandbox(worktree, WorktreeStorage, owner.Validation);
                box.Changed.AddRange(changed);
                var recipe = Approvals.AsksIn(session.Permission) ? changed.FirstOrDefault(WorkerSandbox.IsBuildDefinition) : null;
                (int Exit, string Output)? check = box.Validation is not null && recipe is null ? await box.ValidateAsync(ct) : null;
                if (check is { Exit: not 0 } bad && Next() is { } second)
                {
                    HandOver(second, $"finished, but the project's check `{box.Validation}` failed", TextSafety.Clean(bad.Output), teach: true);
                    continue;
                }
                if (await SendBackAsync(check?.Exit)) continue;
                if (failed is { Length: > 0 } && check is not { Exit: not 0 }) TeachModel(failed, lesson, ModelLessons.Key(doing, null), owner.Id, IsLocalOnly(owner.Id));
                return await FinishWorktreeAsync(run, worktree, box, true, new StringBuilder($"Changed {changed.Length} {(changed.Length == 1 ? "file" : "files")}: {string.Join(", ", changed.Take(30))}{(changed.Length > 30 ? ", …" : "")}"),
                    autoKeep, ct, recipe, check, judged: true, merge: (root, await GitWorkspace.HeadCommitAsync(root, ct), null, "native-review:" + owner.Id));
            }
        }
        catch
        {
            using var late = new CancellationTokenSource(TimeSpan.FromSeconds(30)); // the run's own token may be the reason we are here
            string[] partial = [];
            try { partial = await GitWorkspace.CollectAsync(worktree, WorktreeStorage, from, late.Token); }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or OperationCanceledException) { Log($"{run.Id[..8]} · {ShortError(ex)}"); }
            if (partial.Length > 0)
                AddReview(new Entry("AgentDeck · Review worker changes", $"The run stopped before it finished. These partial changes are in the worktree. Send another message to go on from here.\n\nWorktree: {worktree}", []), worktree, run.Objective, partial);
            else if (!started && !goesOn) await GitWorkspace.TryRemoveAsync(root, worktree, WorktreeStorage);
            throw;
        }
    }
}
