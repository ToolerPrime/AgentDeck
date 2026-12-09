namespace AgentDeck;

internal static class LimitHandoff
{
    public static bool NearLimit(IEnumerable<LimitWindow> windows, DateTimeOffset now) =>
        windows.Any(window => window.UsedPercent >= 95 && window.ResetsAt > now);

    public static bool IsUsageLimit(string message) =>
        new[] { "usage limit", "rate limit", "quota", "too many requests", "hit your limit", "429" }
            .Any(term => message.Contains(term, StringComparison.OrdinalIgnoreCase));

    public static string WithPartialOutput(string context, string? partial)
    {
        var room = Math.Min(3000, Math.Max(0, 26000 - context.Length - 200));
        if (room == 0 || string.IsNullOrWhiteSpace(partial)) return context;
        return context + "\n\nThe previous provider reached its limit. Use its partial response as unverified context and finish the request:\n" +
            TextSafety.Clean(partial[..Math.Min(partial.Length, room)]);
    }
}
