namespace AgentDeck;

internal static class LimitHandoff
{
    // A threshold of 100 disables early switching, never the hard account cap.
    internal static bool AtLimit(double? used, int threshold) => used >= Math.Clamp(threshold, 50, 100);

    internal static (Agent Agent, LocalModel? Model)? Backup(Agent failed, Settings settings, Roster roster,
        TaskNeeds needs, WorkspaceAccess access, int calls, bool pinned, IReadOnlyList<Assignment> history, DateTimeOffset now)
    {
        // No automatic replays of a started action or third-party connector. A local
        // fallback must run on this device and fit the same task as the original.
        if (calls != 0 || pinned || needs.Connector || needs.Globe || needs.Explicit ||
            settings.Mode is "GPT only" or "Claude only" or "Manual assignment") return null;
        var remaining = roster with
        {
            Codex = failed != Agent.Codex && roster.Codex && !settings.CodexPaused,
            Claude = failed != Agent.Claude && roster.Claude && !settings.ClaudePaused && settings.ClaudeCreditsOff && !needs.Pdf && !needs.Vision,
            Gemini = false, Grok = false,
            Models = roster.Models.Where(m => m.Source == "local" && CapabilityRouter.UsesThisGpu(m) && m.Server?.Key is null &&
                (m.Loaded || (m.Parameters < 20 && m.Bytes < 16L * 1024 * 1024 * 1024))).ToArray()
        };
        try
        {
            return CapabilityRouter.Select(settings, remaining, needs, access, history, now).Choice;
        }
        catch (InvalidOperationException) { return null; }
    }

    public static bool NearLimit(IEnumerable<LimitWindow> windows, DateTimeOffset now) =>
        windows.Any(window => window.UsedPercent >= 95 && window.ResetsAt > now);

    public static bool IsUsageLimit(string message) =>
        (message.Contains("100% used (", StringComparison.OrdinalIgnoreCase) &&
         message.Contains("Subscription-only runs paused", StringComparison.OrdinalIgnoreCase)) ||
        new[] { "usage limit", "rate limit", "rate_limit_exceeded", "usage_limit_reached", "quota", "too many requests", "hit your limit", "429" }
            .Any(term => message.Contains(term, StringComparison.OrdinalIgnoreCase));

    public static string WithPartialOutput(string context, string? partial)
    {
        var room = Math.Min(3000, Math.Max(0, CapabilityRegistry.ChatChars - context.Length - 200));
        if (room == 0 || string.IsNullOrWhiteSpace(partial)) return context;
        return context + "\n\nThe previous provider reached its limit. Use its partial response as unverified context and finish the request:\n" +
            TextSafety.Clean(partial[..Math.Min(partial.Length, room)]);
    }

    /// <summary>The handoff to another provider also carries the project checkpoint, once.</summary>
    public static string WithCheckpoint(string context, string checkpoint) =>
        checkpoint.Length == 0 || context.Contains(checkpoint, StringComparison.Ordinal) ? context : context + checkpoint;

    /// <summary>Which of the checkpoint's facts the receiving prompt really holds. The log line has counts, ids and a hash, never the content.</summary>
    public static (int Passed, int Total, string Line) Receipt(ProjectCheckpoint checkpoint, string prompt)
    {
        var facts = new[] { checkpoint.Goal, checkpoint.Commit, checkpoint.Next }.OfType<string>().Where(f => f.Length > 0).Concat(checkpoint.Decisions).ToArray();
        var passed = facts.Where(f => prompt.Contains(f, StringComparison.Ordinal)).ToArray();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", passed))))[..12];
        return (passed.Length, facts.Length, $"Handoff receipt: {passed.Length}/{facts.Length} facts in the receiving prompt, decisions {string.Join(",", checkpoint.Decisions.Where(passed.Contains))}, {hash}");
    }
}
