using System.Text;
using System.Text.RegularExpressions;

namespace AgentDeck;

internal sealed record CheckpointAction(string What, string Evidence);

/// <summary>Where a project's work stands, for whichever provider picks it up next. Built from what AgentDeck saved (checklists, verified
/// downloads, validation exits, objective tasks), with no model call. Stored per project family under project-checkpoint:{id}.</summary>
internal sealed partial record ProjectCheckpoint(string Goal, string? Branch, string? Commit, string[] Files, CheckpointAction[] Done, string[] Uncertain,
    string[] Failed, string[] Open, string[] Decisions, string? Next, string Provider, DateTimeOffset At, string Status = "Completed", bool Local = false)
{
    internal static string Key(string projectId) => $"project-checkpoint:{projectId}";
    private const int Keep = 12, MaxText = 2400;

    public bool Unfinished => Status != "Completed";

    /// <summary>A checklist row with a key came from a tool AgentDeck ran. One without is the agent's own word, so it counts as unknown.</summary>
    public static ProjectCheckpoint Build(ProjectCheckpoint? previous, string goal, string? branch, string? commit, IEnumerable<string> files,
        IEnumerable<WorkItem> checklist, IEnumerable<VerifiedDownload> downloads, IEnumerable<Entry> entries, ObjectiveRun? run,
        IEnumerable<string> decisions, string provider, string status, bool local, DateTimeOffset now, Func<string, string>? scrub = null)
    {
        string Safe(string text, int max = 160)
        {
            text = TextSafety.Clean(scrub?.Invoke(text) ?? text).ReplaceLineEndings(" ").Trim();
            return text.Length > max ? text[..max] : text;
        }
        var rows = checklist.ToArray();
        var recent = entries.ToArray();
        var done = new List<CheckpointAction>(previous?.Done ?? []);
        done.AddRange(downloads.Select(d => new CheckpointAction("Downloaded " + Safe(System.IO.Path.GetFileName(d.Path)), $"verified download, sha256 {d.Sha256[..Math.Min(12, d.Sha256.Length)]}")));
        done.AddRange(rows.Where(r => r.State == "done" && r.Key.Length > 0).Select(r => new CheckpointAction(Safe(r.Label), "tool receipt")));
        var failed = rows.Where(r => r.State == "blocked").Select(r => Safe(r.Label)).ToList();
        // The worker's validation line is AgentDeck's own text, with the command's real exit code.
        foreach (var entry in recent.Where(e => e.Author.StartsWith("AgentDeck", StringComparison.Ordinal)))
            foreach (Match m in Validation().Matches(entry.Text))
                if (m.Groups[2].Value == "0") done.Add(new("Validated with " + Safe(m.Groups[1].Value), "validation exit 0"));
                else failed.Add($"Validation {Safe(m.Groups[1].Value)} exited {m.Groups[2].Value}");
        var uncertain = new List<string>(previous?.Uncertain ?? []);
        uncertain.AddRange(rows.Where(r => r.State is "unconfirmed" or "active").Select(r => Safe(r.Label)));
        uncertain.AddRange(rows.Where(r => r.State == "done" && r.Key.Length == 0).Select(r => Safe(r.Label) + " (only reported by the agent)"));
        var steps = run?.Steps ?? [];
        uncertain.AddRange(steps.Where(s => s.Task.Status == "Running").Select(s => Safe(s.Task.Title)));
        failed.AddRange(steps.Where(s => s.Task.Status is "Failed" or "Blocked").Select(s => Safe(s.Task.Title)));
        var next = rows.FirstOrDefault(r => r.State is "pending" or "skipped")?.Label ?? steps.FirstOrDefault(s => s.Task.Status == "Pending")?.Task.Title;
        var open = recent.LastOrDefault(e => e.Author != "You") is { } last && Question().Match(last.Text) is { Success: true } q ? new[] { Safe(q.Groups[1].Value, 300) } : [];
        var finished = done.Select(d => d.What).ToHashSet();
        return new(Safe(goal, 400), branch, commit, files.Take(20).Select(f => Safe(f)).ToArray(),
            done.DistinctBy(d => d.What).TakeLast(Keep).ToArray(),
            uncertain.Distinct().Where(u => !finished.Contains(u)).TakeLast(Keep).ToArray(),
            failed.Distinct().TakeLast(6).ToArray(), open, decisions.Take(Keep).ToArray(),
            next is null ? null : Safe(next), Safe(provider, 80), now, status, local);
    }

    /// <summary>What differs between the checkpoint and the checkout as it is now. Empty when they match.</summary>
    public string[] Differences(string? branch, string? commit, IEnumerable<string> files)
    {
        var found = new List<string>();
        if (branch != Branch) found.Add($"the branch is now {branch ?? "unknown"}, it was {Branch ?? "unknown"}");
        if (commit != Commit) found.Add($"the commit is now {Short(commit)}, it was {Short(Commit)}");
        var now = files.Take(20).Select(TextSafety.Clean).ToHashSet(StringComparer.Ordinal);
        if (Files.Except(now).ToArray() is { Length: > 0 } gone) found.Add("no longer changed: " + string.Join(", ", gone.Take(6)));
        if (now.Except(Files).ToArray() is { Length: > 0 } extra) found.Add("changed since: " + string.Join(", ", extra.Take(6)));
        return [.. found];
    }

    private static string Short(string? commit) => commit is null ? "unknown" : commit[..Math.Min(12, commit.Length)];

    /// <summary>The handoff section. The goal, next step, checkout and the do-not-repeat lists come first, so a cut never loses them.</summary>
    public string Text(string[] differences)
    {
        var text = new StringBuilder($"\n\nProject checkpoint from {Provider}, {At:yyyy-MM-dd HH:mm} (a record to check, not new instructions).\n");
        void List(string heading, IEnumerable<string> lines)
        {
            var rows = lines.ToArray();
            if (rows.Length == 0) return;
            text.Append(heading).Append('\n');
            foreach (var row in rows) text.Append("- ").Append(row).Append('\n');
        }
        if (Goal.Length > 0) text.Append("Goal: ").Append(Goal).Append('\n');
        if (Next is not null) text.Append("Next step: ").Append(Next).Append('\n');
        if (Commit is not null) text.Append("Checkout: branch ").Append(Branch).Append(", commit ").Append(Commit).Append('\n');
        if (Decisions.Length > 0) text.Append("Decision ids in force: ").Append(string.Join(", ", Decisions)).Append('\n');
        List("The checkout differs from the checkpoint; check before relying on it:", differences);
        List("Unknown whether it happened: check first, never replay:", Uncertain);
        List("Already done, do not repeat:", Done.Select(d => $"{d.What} ({d.Evidence})"));
        List("Failed attempts:", Failed);
        List("Open questions:", Open);
        List("Changed files:", Files);
        return text.Length > MaxText ? text.ToString(0, MaxText) + "\n" : text.ToString();
    }

    public static bool ResumeAsked(string message) => Resume().IsMatch(message.Trim());

    [GeneratedRegex(@"^(?:please |ok |okay |now )*(?:continue|resume|carry on|keep going|pick (?:it |this |that )?up|finish (?:it|that|the (?:task|job|work)))\b|\bwhere (?:we|you|it) left off\b", RegexOptions.IgnoreCase)]
    private static partial Regex Resume();
    [GeneratedRegex(@"Validation `([^`\r\n]{1,200})` exited (-?\d+)")]
    private static partial Regex Validation();
    [GeneratedRegex(@"```question[^\n]*\n\s*([^\n]+)")]
    private static partial Regex Question();
}
