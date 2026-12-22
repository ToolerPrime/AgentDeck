using System.Text.RegularExpressions;

namespace AgentDeck;

// Family hints break ties only among eligible models. Outcomes belong to one runtime ID.
internal static class TaskFit
{
    public static bool GameBuild(string text) =>
        Regex.IsMatch(text, @"\b(build|create|make|implement|develop|code)\b.{0,50}\bgame\b", RegexOptions.IgnoreCase)
        && !Regex.IsMatch(text, @"\b(?:trailer|footage|logo|poster|cover|review|script|blog|image|illustration|mod|video (?!game\b)|animation|artwork|concept|clip|soundtrack)\b", RegexOptions.IgnoreCase);

    public static string Subject(string text)
    {
        bool Has(string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase);
        if (Has(@"\b(code|coding|debug|refactor|repository|repo|python|typescript|sql|unit tests?|video game|powershell)\b")) return "coding";
        if (Has(@"\b(blogs?|articles?|copywriting|ad copy|vsl|screenplay|story|poem|video script|newsletter|creative brief|dialogue)\b")) return "writing";
        if (Has(@"\b(extract|format|reformat|json|csv|classify)\b")) return "extraction";
        return "general";
    }

    public static bool Lookup(string text) => text.Length < 160 &&
        Regex.IsMatch(text, @"^(?:(?:please|can you|could you) )*(?:show|list|open|find|count|how many|look up)\b", RegexOptions.IgnoreCase) &&
        !Regex.IsMatch(text, @"\b(and|then|also|send|delete|update|write|create|move|edit|share|upload|compare|analyze|review|research|audit|summarize)\b|[;,\n]", RegexOptions.IgnoreCase);

    static bool Tested(LocalModel m) => m.Source == "local" && m.Name is "huihuiqwenvl:latest" or "agentdeck-qwen14-tools:latest";
    public static bool ProvenTool(LocalModel m, TaskNeeds n, RouteStats stats, DateTimeOffset now) =>
        Tested(m) || stats.Items.Any(o => o.Executor == m.Id && o.Capability == n.Primary && o.Verified && o.Completed && o.At >= now.AddDays(-stats.Policy.Days));

    public static double Score(LocalModel m, TaskNeeds n, RouteStats stats, DateTimeOffset now, bool quality)
    {
        var name = m.Name.ToLowerInvariant();
        var fit = n.Work switch
        {
            "coding" when name.Contains("coder") || name.Contains("ornith") => 5,
            "research" or "coding" when name.Contains("qwen4") || name.Contains("qwen3.8") || name.Contains("inkling") => 3,
            "vision" when name.Contains("qwen3-vl") || name.Contains("qwenvl") => 4,
            "writing" when name.Contains("gemma") || name.Contains("qwen3-14") || name.Contains("qwen14") => 4,
            "extraction" when name.Contains("nanbeige") => 3,
            _ => 0
        };
        var sample = stats.Items.Where(o => o.Executor == m.Id && o.Capability == n.Primary && o.Work == n.Work && o.At >= now.AddDays(-stats.Policy.Days)).ToArray();
        var wins = sample.Where(RouteStats.Succeeded).Select(o => o.Seconds).Order().ToArray();
        var losses = sample.Count(o => !o.Completed && RouteFailure.Blames(o.Failure));
        var reliability = RouteStats.Score(wins.Length, losses, stats.Policy.Prior) - .5;
        var latency = wins.Length >= 3 ? Math.Clamp(wins[wins.Length / 2] / 5, 0, 5) : 0;
        var gb = m.Bytes > 0 ? m.Bytes / 1073741824d : m.Parameters > 0 ? m.Parameters * .6 : 10;
        // After capacity and tool checks, favor capability on substantive work.
        // Simple lookups still prioritize a warm, small model.
        var demanding = quality || n.Tier == Tier.Heavy;
        var standard = n.Tier == Tier.Standard;
        return fit + (n.Tools && Tested(m) ? 4 : 0) + reliability * 28 + (stats.Score(m.Id, n.Primary, now) - .5) * 8
            + (demanding ? .55 : standard ? .36 : .04) * ModelCatalog.Score(m) + (m.Loaded ? 3 : 0)
            - (m.Source != "local" && quality ? 0 : gb * (demanding || m.Loaded ? .15 : standard ? .25 : .9))
            - Math.Clamp(m.LatencyMs / 500, 0, 6) - latency;
    }

    /// <summary>The cheapest paid API model able enough for the task, or the ablest there is when none is. Unknown prices come last; equal prices keep the ranked order.</summary>
    public static LocalModel? Cheapest(LocalModel[] ranked, Tier tier)
    {
        if (ranked.Length == 0) return null;
        var best = ranked.Max(m => ModelCatalog.Ability(m));
        var floor = tier < best ? tier : best;
        return ranked.Where(m => ModelCatalog.Ability(m) >= floor).OrderBy(m => m.UsdPerMillion ?? double.MaxValue).First();
    }
}
