using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace AgentDeck;

internal sealed record ProjectRecall(string Answer, string Speak, MemoryItem? Source);

/// <summary>Project decisions in chat and Mission Control, and the checkpoint the next provider resumes from. No model is called here.</summary>
public partial class MainWindow
{
    private readonly Dictionary<string, string> recalled = [];       // chat: the decision last talked about, for "that"
    private readonly HashSet<string> justChanged = [];              // chats whose last message changed memory, for "undo that"
    private readonly Dictionary<string, string[]> memoryUsed = [];   // chat: memory ids in its last prompt

    /// <summary>Answers a typed or spoken question or change about this project's recorded decisions. False for anything else, which goes to
    /// the model as usual. Changes are made here, so call it once per message, and only with the person's own words.</summary>
    internal bool TryProjectRecall(string text, out ProjectRecall result)
    {
        result = new("", "", null);
        if (project is null || FamilyOf(project.Id) is not { } family) return false;
        var chat = project.Id;
        var intent = ProjectMemory.Parse(TextSafety.Clean(text));
        var changed = justChanged.Remove(chat);
        if (intent is null) return false;
        var secrets = Vault.Secrets(store);
        string? Hide(string? said) => said is null ? null : Vault.Scrub(said, secrets);
        intent = intent with { Subject = Hide(intent.Subject), Value = Hide(intent.Value), Reason = Hide(intent.Reason) };
        var items = ProjectMemory.All(store, family);
        var link = $"chat:{chat}@{DateTimeOffset.Now:O}";
        var local = ChatLocalOnly(chat);
        ProjectRecall Say(string answer, MemoryItem? source = null)
        {
            if (source is not null) recalled[chat] = source.Id;
            return new(answer, answer.ReplaceLineEndings(" "), source);
        }

        if (intent.Verb == "undo")
        {
            if (!changed && text.Contains("that", StringComparison.OrdinalIgnoreCase)) return false; // "undo that" after anything else is about that other thing
            result = Say(ProjectMemory.Undo(store, family) ? "Undid the last memory change." : "There is no memory change to undo.");
            return true;
        }
        if (intent.Verb == "record")
        {
            var added = ProjectMemory.Record(store, family, intent.Value!, "You", authority: "user", topic: intent.Subject, reason: intent.Reason, link: link, local: local);
            if (added is null) return false;
            justChanged.Add(chat);
            result = Say("Recorded. " + ProjectMemory.Explain(added, intent.Subject).Answer, added);
            return true;
        }

        MemoryItem[] found;
        if (intent.Subject is null || intent.Subject.ToLowerInvariant() is "that" or "it" or "this")
        {
            // "That" is only answered when this chat has one decision it can mean. Otherwise the model has the conversation and answers.
            var id = recalled.GetValueOrDefault(chat)
                ?? (memoryUsed.GetValueOrDefault(chat, []).Where(u => items.Any(i => i.Id == u && i.Kind == "decision")).ToArray() is [var only] ? only : null);
            found = items.Where(i => i.Id == id).ToArray();
            if (found.Length == 0) return false;
        }
        else found = ProjectMemory.Why(items, intent.Subject);
        // What is written here goes to the chat's model with the next message, so a decision from a local-only chat is named, not quoted.
        if (!local && found.FirstOrDefault() is { Local: true })
        {
            result = Say("That was decided in a chat kept on local models, so it is not repeated here. Ask in that chat, or look in Mission Control.");
            return true;
        }

        if (intent.Verb == "why")
        {
            var best = found.FirstOrDefault();
            if (best is null && intent.Subject is { } about && GoingDark.Effective(settings).BrainSearch && projects.FirstOrDefault(p => p.Id == family) is { } whole &&
                ProjectMemory.FromNotes(settings.LibraryPath, [whole.Name, Path.GetFileName(whole.Root?.TrimEnd('\\', '/'))], about) is { } noted)
            {
                noted = noted with { Text = Hide(noted.Text)!, Reason = Hide(noted.Reason) };
                var (written, aloud) = ProjectMemory.Explain(noted, about);
                result = new(written, aloud, noted); // not kept in the project's memory: the note stays the source
                return true;
            }
            var (answer, speak) = ProjectMemory.Explain(best, intent.Subject);
            if (best?.Supersedes is { } was && items.FirstOrDefault(i => i.Id == was) is { } earlier) answer += $"\nBefore that: {earlier.Text} ({earlier.At:yyyy-MM-dd}).";
            if (found.Count(i => i.Active) > 1) answer += $"\n{found.Count(i => i.Active) - 1} more recorded decisions match; Mission Control lists them.";
            if (best is not null) recalled[chat] = best.Id;
            result = new(answer, speak, best);
            return true;
        }

        var live = found.Where(i => i.Active || i.Status == "proposed").ToArray();
        var named = live.Where(i => string.Equals(i.Topic, intent.Subject, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (named.Length > 0) live = named;
        if (live.Length != 1)
        {
            result = Say(live.Length == 0
                ? ProjectMemory.Explain(null, intent.Subject).Answer + " Nothing was changed." + (intent.Verb == "change" ? $" To add it, say: record a decision about {intent.Subject}: {intent.Value}" : "")
                : "More than one decision matches, so nothing was changed. Name one more exactly:\n- " + string.Join("\n- ", live.Take(5).Select(i => i.Text)));
            return true;
        }
        var target = live[0];
        if (intent.Verb == "change" && intent.ThisRun)
        {
            ProjectMemory.JustThisRun(family, target.Id, intent.Value!);
            result = Say($"For the next run only: {intent.Value}. The recorded decision stays: {target.Text}", target);
        }
        else if (intent.Verb == "change")
        {
            var next = ProjectMemory.Record(store, family, intent.Value!, "You", authority: "user", topic: target.Topic ?? intent.Subject,
                reason: intent.Reason, link: link, local: local || target.Local, replaces: target.Id);
            if (next is null) return false;
            justChanged.Add(chat);
            result = Say("Changed. " + ProjectMemory.Explain(next, intent.Subject).Answer + $"\nBefore that: {target.Text}", next);
        }
        else
        {
            var forget = intent.Verb == "forget";
            if (forget) ProjectMemory.Forget(store, family, target.Id);
            else ProjectMemory.Pin(store, family, target.Id, intent.Verb == "pin");
            justChanged.Add(chat);
            result = Say(forget ? $"Forgotten: {target.Text}\nSay \"undo that\" to bring it back." : $"{(intent.Verb == "pin" ? "Pinned" : "Unpinned")}: {target.Text}",
                forget ? null : target);
        }
        return true;
    }

    /// <summary>The send path's own call: answers in the chat as a normal entry with a button to the source.</summary>
    private bool AnswerProjectRecall(string typed)
    {
        if (!TryProjectRecall(typed, out var recall)) return false;
        ShowRecall(typed, recall);
        ComposerStatus.Text = "";
        Prompt.Clear();
        return true;
    }

    /// <summary>The question and the recorded answer in the chat, with a button that opens where it was decided.</summary>
    private void ShowRecall(string asked, ProjectRecall recall)
    {
        AddEntry(new Entry("You", asked, []));
        AddEntry(new Entry("AgentDeck · Memory", recall.Answer, []));
        if (recall.Source is { Link: not null } source)
        {
            var open = Small(source.Link!.StartsWith("file:", StringComparison.Ordinal) ? "Open note" : "Go to source", () => OpenMemorySource(source));
            open.HorizontalAlignment = HorizontalAlignment.Left;
            Conversation.Children.Add(open);
            ConversationScroll.ScrollToEnd();
        }
    }

    /// <summary>Opens a memory item's source: the chat message it came from, or the note. Never a chat outside this project.</summary>
    internal void OpenMemorySource(MemoryItem item)
    {
        if (item.Link is not { } link || project is null) return;
        if (link.StartsWith("file:", StringComparison.Ordinal))
        {
            var path = link[5..];
            // Only text notes: a link must never start a program.
            if (Path.GetExtension(path).ToLowerInvariant() is ".md" or ".markdown" or ".txt" && File.Exists(path))
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            else ComposerStatus.Text = "The source note is not there any more.";
            return;
        }
        if (!link.StartsWith("chat:", StringComparison.Ordinal)) return;
        var cut = link.IndexOfAny(['/', '@']);
        if (cut < 0) return;
        var chat = link[5..cut];
        if (projects.FirstOrDefault(p => p.Id == chat) is not { } owner || FamilyOf(chat) != FamilyOf(project.Id)) { ComposerStatus.Text = "That chat was deleted."; return; }
        if (project.Id != chat) ProjectsList.SelectedItem = owner;
        if (project?.Id != chat) return;
        var target = link[cut] == '/' ? entries.FirstOrDefault(e => e.Id == link[(cut + 1)..])
            : DateTimeOffset.TryParse(link[(cut + 1)..], out var at) ? entries.LastOrDefault(e => e.At <= at.AddSeconds(2)) : null;
        if (target is null) { ComposerStatus.Text = "That message is no longer in this chat (compacted or cleared)."; return; }
        if (live.ContainsKey(chat)) { DeckBox.Show(this, $"{target.Author}:\n{target.Text}", "Source message", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        Conversation.Children.Clear();
        UIElement? row = null;
        foreach (var entry in entries)
        {
            RenderEntry(entry);
            if (entry == target && Conversation.Children.Count > 0) row = Conversation.Children[^1];
        }
        Conversation.UpdateLayout();
        (row as FrameworkElement)?.BringIntoView();
    }

    // ---------- Mission Control ----------

    private void MemoryPanel(Project owner, StackPanel panel, string family)
    {
        panel.Children.Add(Heading("Project memory"));
        var memory = ProjectMemory.All(store, family);
        if (memory.Count == 0) panel.Children.Add(MissionNote("Empty. Decisions, findings, open issues and results from runs land here, and agents in this project read them."));
        panel.Children.Add(Small("Undo last change", () => { ProjectMemory.Undo(store, family); RefreshMission(dynamicOnly: true); }));
        void Row(MemoryItem item)
        {
            var actions = new WrapPanel();
            if (item.Kind == "decision") actions.Children.Add(Small("Why", () =>
                DeckBox.Show(this, ProjectMemory.Explain(item, null).Answer, "Why", MessageBoxButton.OK, MessageBoxImage.Information)));
            if (item.Link is not null) actions.Children.Add(Small("Source", () => OpenMemorySource(item)));
            actions.Children.Add(Small(item.Pinned ? "Unpin" : "Pin", () => { ProjectMemory.Pin(store, family, item.Id, !item.Pinned); RefreshMission(dynamicOnly: true); }));
            actions.Children.Add(Small("Forget", () => { ProjectMemory.Forget(store, family, item.Id); RefreshMission(dynamicOnly: true); }));
            var state = (item.Pinned ? " · pinned" : "") + (item.Active ? "" : " · " + item.Status);
            panel.Children.Add(MissionNote($"[{item.Kind}{state}] {item.Text[..Math.Min(260, item.Text.Length)]}"));
            panel.Children.Add(actions);
        }
        var used = memoryUsed.GetValueOrDefault(owner.Id, []);
        if (memory.Where(i => used.Contains(i.Id)).ToArray() is { Length: > 0 } last)
        {
            panel.Children.Add(MissionNote("Memory used in the last answer"));
            foreach (var item in last) Row(item);
            panel.Children.Add(MissionNote("Everything recorded, newest first"));
        }
        foreach (var item in memory.TakeLast(15).Reverse()) Row(item);
    }

    // ---------- checkpoint ----------

    private static async Task<(string? Branch, string? Commit, string[] Files)> CheckoutAsync(string? root)
    {
        if (root is null || !Directory.Exists(root)) return (null, null, []);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var changes = await GitChanges.ReadAsync(root, false, limit.Token);
            var commit = await GitWorkspace.HeadCommitAsync(changes.Root, limit.Token);
            return (changes.Branch, commit, changes.Files.Select(f => f.Path).ToArray());
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return (null, null, []); // not a Git checkout, or Git is not installed
        }
    }

    /// <summary>Saves where the work stands. Null when the turn did nothing worth resuming, or the save failed.</summary>
    private async Task<ProjectCheckpoint?> SaveCheckpointAsync(Project owner, IEnumerable<Entry> said, WorkItem[]? checklist, VerifiedDownload[] downloads,
        string provider, string status, ObjectiveRun? run = null, string? goal = null)
    {
        try
        {
            // A hidden chat is sealed on disk, so none of its words go into the family's checkpoint.
            if (owner.Hidden || FamilyOf(owner.Id) is not { } family || status == "Completed" && checklist is null && downloads.Length == 0 && run is null) return null;
            var recent = said.TakeLast(30).ToArray();
            var local = ChatLocalOnly(owner.Id);
            var (branch, commit, files) = await CheckoutAsync(owner.Root);
            var previous = store.Load<ProjectCheckpoint?>(ProjectCheckpoint.Key(family), null);
            goal ??= TaskNeeds.PreviousTask(recent) ?? recent.LastOrDefault(e => e.Author == "You")?.Text ?? "";
            if (previous is not null && ProjectCheckpoint.ResumeAsked(goal)) goal = previous.Goal;
            var secrets = Vault.Secrets(store);
            var decisions = ProjectMemory.All(store, family).Where(i => i.Kind == "decision" && i.Active && (local || !i.Local)).OrderByDescending(i => i.Pinned).ThenByDescending(i => i.At).Select(i => i.Id);
            var checkpoint = ProjectCheckpoint.Build(null, goal, branch, commit, files, checklist ?? [], downloads, recent, run, decisions, provider, status, local,
                DateTimeOffset.Now, text => Vault.Scrub(text, secrets));
            // The same goal carries what was done and what is still unknown over from the last provider.
            if (previous?.Goal == checkpoint.Goal)
                checkpoint = ProjectCheckpoint.Build(previous, checkpoint.Goal, branch, commit, files, checklist ?? [], downloads, recent, run, checkpoint.Decisions, provider, status,
                    local || previous.Local, checkpoint.At, text => Vault.Scrub(text, secrets));
            store.Save(ProjectCheckpoint.Key(family), checkpoint);
            return checkpoint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log("Project checkpoint not saved: " + ShortError(ex));
            return null;
        }
    }

    /// <summary>The saved checkpoint for a turn that resumes: asked to continue, or the last run stopped unfinished within a day. The checkout is checked first.</summary>
    private async Task<string> ResumeNotesAsync(Project owner, string ask, bool cloud)
    {
        if (FamilyOf(owner.Id) is not { } family || store.Load<ProjectCheckpoint?>(ProjectCheckpoint.Key(family), null) is not { } saved ||
            cloud && saved.Local || !ProjectCheckpoint.ResumeAsked(ask) && !(saved.Unfinished && DateTimeOffset.Now - saved.At < TimeSpan.FromDays(1))) return "";
        var (branch, commit, files) = await CheckoutAsync(owner.Root);
        var text = saved.Text(saved.Commit is null ? [] : saved.Differences(branch, commit, files));
        Log(LimitHandoff.Receipt(saved, text).Line);
        return text;
    }
}
