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
    private bool NativeOpen(string chat) => store.Load<NativeSession?>(NativeKey(chat), null) is not null && NativeLead() is not null;

    private static string ProgramName(Agent agent) => agent == Agent.Claude ? "Claude Code" : "Codex";

    /// <summary>The callbacks of one full run, answered by this chat's own approval cards.</summary>
    private NativeRun NativeRunFor(Agent agent, string worktree, string? resume, WorkspaceSession session, Action<string>? started = null) => new(worktree, resume)
    {
        Started = started ?? (_ => { }),
        Approve = async (ask, _) => (await Dispatcher.InvokeAsync(() => ApproveForAsync(session, ask.Title, TextSafety.Clean(ask.Detail), ask.Always || Approvals.AsksIn(session.Permission))).Task.Unwrap()).Ok,
        // Its own connectors reach the person's accounts, not the copy of the project, so Full mode does not cover them.
        ApproveTool = (server, tool, input, ct) => Dispatcher.InvokeAsync(async () =>
        {
            if (!session.Active || session.IsReadOnly?.Invoke() == true) return false;
            WorkspaceSession.Current.Value = session; RunChat.Value = session.ProjectId;
            return await ConnectorApproval(session, ProgramName(agent), server, tool, input, ct);
        }).Task.Unwrap(),
        Question = (question, options, ct) => Dispatcher.InvokeAsync(async () =>
        {
            if (!session.Active) return null;
            WorkspaceSession.Current.Value = session; RunChat.Value = session.ProjectId;
            var (end, answer) = await AskCardAsync("question", AskText(question, 1000), options.Select(o => AskText(o, 200)).Take(5).ToArray(), "", false, session, ct);
            return end == AskEnd.Answered ? TextSafety.Clean(answer) : null;
        }).Task.Unwrap(),
    };

    private static async Task<AgentResult> RunNativeProgramAsync(Agent agent, NativeRun run, string prompt, Attachment[] images, Action<string> delta, CancellationToken ct)
    {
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
        store.Load<NativeSession?>(NativeKey(owner.Id), null) is { } saved && saved.Agent == agent.ToString() && await GitWorkspace.ContinuesAsync(owner.Root!, saved.Worktree, WorktreeStorage, ct) ? saved : null;
    private async Task<bool> NativeGoesOnAsync(Project owner, Agent agent, CancellationToken ct) => await NativeSessionAsync(owner, agent, ct) is not null;

    /// <summary>One message to the chat's Claude Code or Codex. A later message goes on in the same conversation and the same copy of the project, until the
    /// project itself moved on or another agent takes over.</summary>
    private async Task<bool> RunNativeAsync(RunRecord run, Project owner, string branch, Agent agent, string context, Attachment[] images, WorkTask[]? approved,
        WorkspaceSession session, bool autoKeep, Action<RunEvent> show, CancellationToken ct)
    {
        var root = owner.Root!;
        var key = NativeKey(owner.Id);
        var saved = await NativeSessionAsync(owner, agent, ct);
        var goesOn = saved is not null;
        if (!goesOn && store.Load<NativeSession?>(key, null) is { } old) await GitWorkspace.RemoveUnusedAsync(root, old.Worktree, WorktreeStorage); // one with work in it stays for the person
        var worktree = saved is not null ? saved.Worktree : await GitWorkspace.CreateAsync(root, branch, WorktreeStorage, ct);
        Log($"{run.Id[..8]} · {(goesOn ? "Going on in" : "Worktree")} {worktree}");
        var from = await GitWorkspace.HeadCommitAsync(worktree, ct);
        var started = false;
        var said = new StringBuilder();
        void Delta(string chunk)
        {
            said.Append(chunk);
            show(new RunEvent(agent, "Response", TextSafety.Clean(said.ToString())));
        }
        try
        {
            show(new RunEvent(agent, "Response"));
            var native = NativeRunFor(agent, worktree, saved?.Id, session, id =>
            {
                started = true;
                store.Save(key, new NativeSession(agent.ToString(), id, worktree));
            });
            AgentResult result;
            try { result = await RunNativeProgramAsync(agent, native, NativePrompt(context, worktree, root, owner.Validation, approved), images, Delta, ct); }
            catch { if (started) RecordAssignment(new Assignment(DateTimeOffset.Now, agent, 3, false, null, null)); throw; }
            RecordAssignment(new Assignment(DateTimeOffset.Now, agent, 3, true, result.InputTokens, result.OutputTokens));
            show(new RunEvent(agent, "Response", result.Text, true));
            var changed = await GitWorkspace.CollectAsync(worktree, WorktreeStorage, from, ct);
            if (changed.Length == 0) return true; // an answer, not a change: nothing to review
            var box = new WorkerSandbox(worktree, WorktreeStorage, owner.Validation);
            box.Changed.AddRange(changed);
            return await FinishWorktreeAsync(run, worktree, box, true, new StringBuilder($"Changed {changed.Length} {(changed.Length == 1 ? "file" : "files")}: {string.Join(", ", changed.Take(30))}{(changed.Length > 30 ? ", …" : "")}"),
                autoKeep, ct, Approvals.AsksIn(session.Permission) ? changed.FirstOrDefault(WorkerSandbox.IsBuildDefinition) : null, (root, await GitWorkspace.HeadCommitAsync(root, ct), null, "native-review:" + owner.Id));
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
